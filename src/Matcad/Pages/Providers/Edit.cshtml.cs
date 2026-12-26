using Matcad.Auth;
using Matcad.Config;
using Matcad.Controls;
using Matcad.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matcad.Pages.Providers;

public class EditModel : PageModel
{
    private readonly ConfigStore _store;
    private readonly RouteProvider _routes;
    private readonly DnsCredentialTester _tester;
    private readonly CaddyService _caddy;
    public EditModel(ConfigStore store, RouteProvider routes, DnsCredentialTester tester, CaddyService caddy)
    { _store = store; _routes = routes; _tester = tester; _caddy = caddy; }

    [BindProperty(SupportsGet = true)] public long? Id { get; set; }
    [BindProperty] public string Name { get; set; } = "";
    /// <summary>Dropdown value: a known type id or "custom".</summary>
    [BindProperty] public string Type { get; set; } = "netcup";

    public bool IsNew => Id is null or 0;
    /// <summary>The name of the page: the provider as it is saved, not what a refused form had in its field.</summary>
    public string Heading => Stored?.Name ?? "New provider";
    /// <summary>The tool that manages the provider (Mattiverse), shown on the page: a change by hand may be overwritten.</summary>
    public ManagedByModel Managed => new(Stored?.ManagedBy, "provider");
    /// <summary>The routes that use it: while there is one it cannot be deleted.</summary>
    public UsedBy UsedBy => new(_routes.All().Where(r => !IsNew && r.ProviderId == Id));
    /// <summary>Result of a "Test connection" run (Ok = true/false, or null = no test for this type).</summary>
    public DnsTestResult? TestResult { get; private set; }
    /// <summary>The type picker and the credential fields (stored secrets are never put into the page).</summary>
    public ProviderFieldsModel Fields { get; private set; } = new() { TypeFieldName = nameof(Type), Type = "netcup" };

    private ProviderConfig? Stored => IsNew ? null : _store.Providers.FirstOrDefault(x => x.Id == Id);

    public IActionResult OnGet()
    {
        if (!IsNew)
        {
            var p = Stored;
            if (p == null) return Gone();
            Name = p.Name;
            Fields = ProviderFieldsModel.ForStored(nameof(Type), p, Type);
            Type = Fields.Type;
        }
        return Page();
    }

    /// <summary>The module and the credentials of the form; a blank secret keeps the stored value. A refused form comes back with what was
    /// typed and the error at its field (the errors are this page's own: the binder's "field is required" of an empty text is dropped).</summary>
    private (string Module, Dictionary<string, string> Credentials, bool Ok) ReadForm(ProviderConfig? stored)
    {
        ModelState.Clear();
        var (module, posted, error) = ProviderFieldsModel.Read(Request.Form, Type);
        Fields = ProviderFieldsModel.ForPosted(nameof(Type), Type, module, posted, stored);
        if (error != null) Fields.AddReadError(error, module);
        return (module, ProviderRules.KeepStored(module, posted, stored), error == null);
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var stored = Stored;
        if (!IsNew && stored == null) return Gone();
        var (module, credentials, valid) = ReadForm(stored);
        if (string.IsNullOrWhiteSpace(Name))
        {
            ModelState.AddModelError(nameof(Name), "Please give the provider a name.");
            valid = false;
        }
        if (!valid) return Page();

        // A provider that another tool (Mattiverse) writes keeps its mark when it is edited by hand.
        var provider = new ProviderConfig { Id = Id ?? 0, Name = Name.Trim(), Type = module, Credentials = credentials, ManagedBy = stored?.ManagedBy };
        _store.UpsertProvider(provider, User.GetUserId());

        // A wildcard route that uses the provider needs the new credentials in Caddy.
        var (ok, applyError) = await _caddy.ApplyAsync();
        if (ok) TempData["Flash"] = $"Provider {provider.Name} saved.";
        else TempData["FlashError"] = $"Provider {provider.Name} saved, but Caddy did not take the configuration: {applyError}";
        return RedirectToPage("Index");
    }

    /// <summary>Tests the entered credentials (a field left empty uses the stored value) against the provider's API, where there is a test.</summary>
    public async Task<IActionResult> OnPostTestAsync()
    {
        var (module, credentials, ok) = ReadForm(Stored);
        if (!ok) return Page();
        TestResult = await _tester.TestAsync(module, credentials);
        return Page();
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        if (Id is > 0)
        {
            var name = Stored?.Name;
            if (UsedBy is { Any: true } used)
            {
                TempData["FlashError"] = $"The provider is used by {used.Names} and cannot be deleted.";
                return RedirectToPage("Edit", new { id = Id });
            }
            if (name == null) return Gone();
            _store.DeleteProvider(Id.Value);
            await _caddy.ApplyAsync();
            TempData["Flash"] = $"Provider {name} deleted.";
        }
        return RedirectToPage("Index");
    }

    private IActionResult Gone()
    {
        TempData["FlashError"] = "This provider no longer exists.";
        return RedirectToPage("Index");
    }
}
