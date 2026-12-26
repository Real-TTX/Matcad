using System.Text.RegularExpressions;
using Matcad.Auth;
using Matcad.Config;
using Matcad.Controls;
using Matcad.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matcad.Pages.Authentications;

public partial class EditModel : PageModel
{
    private const int MaxLogoBytes = 256 * 1024;
    private static readonly string[] LogoTypes = ["image/png", "image/jpeg", "image/gif", "image/webp", "image/svg+xml", "image/x-icon", "image/vnd.microsoft.icon"];

    private readonly ConfigStore _store;
    private readonly CaddyService _caddy;
    private readonly RouteProvider _routes;
    public EditModel(ConfigStore store, CaddyService caddy, RouteProvider routes)
    { _store = store; _caddy = caddy; _routes = routes; }

    [BindProperty(SupportsGet = true)] public long? Id { get; set; }
    [BindProperty] public string Name { get; set; } = "";
    [BindProperty] public AuthType Type { get; set; } = AuthType.BasicAuth;
    [BindProperty] public List<string> Usernames { get; set; } = new();
    [BindProperty] public List<string> Passwords { get; set; } = new();

    // Matcad login-portal branding.
    [BindProperty] public string BrandTitle { get; set; } = "";
    [BindProperty] public string BrandColor { get; set; } = "";
    [BindProperty] public string BrandText { get; set; } = "";
    [BindProperty] public string BrandLogo { get; set; } = "";
    [BindProperty] public string BrandLogoLayout { get; set; } = "left";
    [BindProperty] public IFormFile? LogoFile { get; set; }
    /// <summary>Where the logo comes from on the page (none, url or upload). Only the page uses it: the server reads <see cref="BrandLogo"/> and
    /// <see cref="LogoFile"/>, and the field of the other choices is disabled, so it posts nothing.</summary>
    [BindProperty] public string? LogoSource { get; set; }

    public bool IsNew => Id is null or 0;
    private AuthenticationConfig? Stored => IsNew ? null : _store.Authentications.FirstOrDefault(x => x.Id == Id);
    /// <summary>The name of the page: the authentication as it is saved, not what a refused form had in its field.</summary>
    public string Heading => Stored?.Name ?? "New authentication";
    /// <summary>The tool that manages the authentication (Mattiverse): a change by hand may be overwritten.</summary>
    public ManagedByModel Managed => new(Stored?.ManagedBy, "authentication");
    /// <summary>What the audit log knows about it (an administrator's page).</summary>
    public string? ChangesUrl => Stored is { } stored && User.IsAdmin() ? "/Settings/Audit?kind=Authentication&subject=" + Uri.EscapeDataString(stored.Name) : null;
    /// <summary>The routes that use it: while there is one it cannot be deleted.</summary>
    public UsedBy UsedBy => new(_routes.All().Where(r => !IsNew && r.AuthenticationId == Id));
    /// <summary>The rows of the users table. A row without a hash is not saved yet: its password has to be typed (again).</summary>
    public List<BasicAuthUser> ExistingUsers { get; private set; } = new();

    public IActionResult OnGet()
    {
        if (!IsNew)
        {
            var a = Stored;
            if (a == null) return Gone();
            Name = a.Name; Type = a.Type; ExistingUsers = a.Users;
            BrandTitle = a.BrandTitle; BrandColor = a.BrandColor; BrandText = a.BrandText; BrandLogo = a.BrandLogo;
            BrandLogoLayout = string.IsNullOrWhiteSpace(a.BrandLogoLayout) ? "left" : a.BrandLogoLayout;
        }
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var existing = Stored;
        if (!IsNew && existing == null) return Gone();

        // Both Basic Auth and Matcad keep their login accounts in Users. A blank password keeps the existing one.
        var previous = (existing?.Users ?? new()).ToDictionary(u => u.Username, u => u.PasswordHash, StringComparer.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(Name)) return Fail(previous, nameof(Name), "Please give the authentication a name.");
        // The form binds a number too: a type nobody knows would leave its routes without a login.
        if (!Enum.IsDefined(Type)) return Fail(previous, nameof(Type), "Choose Basic Auth or Matcad login.");

        var users = new List<BasicAuthUser>();
        var skipped = new List<string>();
        for (var i = 0; i < Usernames.Count; i++)
        {
            var name = Usernames[i]?.Trim();
            if (string.IsNullOrEmpty(name)) continue;
            if (users.Any(u => u.Username.Equals(name, StringComparison.OrdinalIgnoreCase)))
                return Fail(previous, UsersField, $"The username '{name}' is listed twice.");

            var password = i < Passwords.Count ? Passwords[i] : null;
            string hash;
            if (!string.IsNullOrEmpty(password)) hash = PasswordHashing.HashOrKeep(password, previous.GetValueOrDefault(name));
            else if (previous.TryGetValue(name, out var old)) hash = old;
            else { skipped.Add(name); continue; } // a new user without a password is skipped (the warning below says so)
            users.Add(new BasicAuthUser { Username = name, PasswordHash = hash });
        }

        // Work on a copy: a rejected form must not leave half-applied changes in the stored authentication.
        var auth = new AuthenticationConfig { Id = existing?.Id ?? 0, Name = Name.Trim(), Type = Type, Users = users, ManagedBy = existing?.ManagedBy };
        if (Type == AuthType.Matcad)
        {
            var (field, brandError) = await ApplyBranding(auth);
            if (brandError != null) return Fail(previous, field, brandError);
        }

        _store.UpsertAuthentication(auth, User.GetUserId());
        var warning = SaveWarning(auth, skipped);
        if (warning != null) TempData["FlashWarn"] = warning;
        await ApplyAndFlash($"Authentication {auth.Name} saved");
        return RedirectToPage("Index");
    }

    /// <summary>What the save did that nobody would guess: a new user without a password was left out, and a Basic Auth without users closes
    /// every route that uses it (they answer 503, fail closed: CaddyConfigGenerator). Null when there is nothing to say.</summary>
    private string? SaveWarning(AuthenticationConfig auth, List<string> skipped)
    {
        var parts = new List<string>();
        if (skipped.Count > 0)
            parts.Add(skipped.Count == 1
                ? $"The new user '{skipped[0]}' has no password, so it was not saved."
                : $"The new users {string.Join(", ", skipped.Select(s => $"'{s}'"))} have no password, so they were not saved.");
        if (ClosedBy(auth) is { } closed) parts.Add(closed);
        return parts.Count == 0 ? null : string.Join(" ", parts);
    }

    /// <summary>What is wrong with the authentication as it is saved: it has no users, so its routes answer 503. Null when nothing is.</summary>
    public string? ClosedRoutes => Stored is { } saved ? ClosedBy(saved) : null;

    private string? ClosedBy(AuthenticationConfig auth)
    {
        if (auth.Type != AuthType.BasicAuth || auth.Users.Count > 0) return null;
        return _routes.All().Count(r => r.Enabled && r.AuthenticationId == auth.Id) switch
        {
            0 => null,
            1 => $"'{auth.Name}' has no users: the route that uses it answers 503 until it has one.",
            var routes => $"'{auth.Name}' has no users: the {routes} routes that use it answer 503 until it has one.",
        };
    }

    /// <summary>The key of an error about the users table as a whole (a name listed twice).</summary>
    public const string UsersField = nameof(Usernames);

    /// <summary>Checks and copies the branding of the login page; an error names the field it is about.</summary>
    private async Task<(string Field, string? Error)> ApplyBranding(AuthenticationConfig auth)
    {
        var color = BrandColor?.Trim() ?? "";
        if (color.Length > 0 && !HexColor().IsMatch(color)) return (nameof(BrandColor), "The accent colour must look like #2f6feb.");

        auth.BrandTitle = BrandTitle?.Trim() ?? "";
        auth.BrandText = BrandText?.Trim() ?? "";
        auth.BrandColor = color;
        auth.BrandLogoLayout = BrandLogoLayout == "top" ? "top" : "left";

        if (LogoFile is not { Length: > 0 })
        {
            var logo = BrandLogo?.Trim() ?? ""; // a URL, or the kept data URI (a hidden field carries it)
            if (!IsLogoAddress(logo)) return (nameof(BrandLogo), "The logo must be an http(s) address, a path on this site or an uploaded image.");
            auth.BrandLogo = logo;
            return (nameof(BrandLogo), null);
        }
        if (LogoFile.Length > MaxLogoBytes) return (nameof(LogoFile), "Logo is too large (max 256 KB).");
        if (!LogoTypes.Contains(LogoFile.ContentType, StringComparer.OrdinalIgnoreCase)) return (nameof(LogoFile), "The logo must be a PNG, JPEG, GIF, WebP, SVG or ICO image.");

        using var memory = new MemoryStream();
        await LogoFile.CopyToAsync(memory);
        auth.BrandLogo = $"data:{LogoFile.ContentType};base64,{Convert.ToBase64String(memory.ToArray())}";
        return (nameof(LogoFile), null);
    }

    /// <summary>Shows the form again with what was typed and the error at its field. The rows of the users table come back; a password
    /// has to be typed again (it is never sent back), and a row that is not saved yet says so.</summary>
    private IActionResult Fail(Dictionary<string, string> previous, string field, string message)
    {
        // Only the error of this page: the implicit "field is required" of an empty optional text (a nullable-unaware binder) is no error here.
        ModelState.Clear();
        ModelState.AddModelError(field, message);
        ExistingUsers = Usernames.Where(u => !string.IsNullOrWhiteSpace(u))
            .Select(u => new BasicAuthUser { Username = u.Trim(), PasswordHash = previous.GetValueOrDefault(u.Trim()) ?? "" }).ToList();
        return Page();
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        if (Id is > 0)
        {
            if (UsedBy is { Any: true } used)
            {
                TempData["FlashError"] = $"The authentication is used by {used.Names} and cannot be deleted.";
                return RedirectToPage("Edit", new { id = Id });
            }
            var name = Stored?.Name;
            if (name == null) return Gone();
            _store.DeleteAuthentication(Id.Value);
            await ApplyAndFlash($"Authentication {name} deleted");
        }
        return RedirectToPage("Index");
    }

    private IActionResult Gone()
    {
        TempData["FlashError"] = "This authentication no longer exists.";
        return RedirectToPage("Index");
    }

    private async Task ApplyAndFlash(string success)
    {
        var (ok, error) = await _caddy.ApplyAsync();
        if (ok) TempData["Flash"] = success + ".";
        else TempData["FlashError"] = $"{success}, but Caddy did not take the configuration: {error}";
    }

    /// <summary>What the login page may put into the src of its logo: an http(s) address, a path, or an image this page embedded.</summary>
    public static bool IsLogoAddress(string value)
    {
        if (value.Length == 0) return true;
        if (value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))) return false;
        if (value.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            return LogoTypes.Any(t => value.StartsWith($"data:{t};base64,", StringComparison.OrdinalIgnoreCase));
        if (value.StartsWith('/')) return !value.StartsWith("//") && !value.StartsWith("/\\");
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";
    }

    [GeneratedRegex("^#([0-9a-fA-F]{3}|[0-9a-fA-F]{6})$")]
    private static partial Regex HexColor();
}
