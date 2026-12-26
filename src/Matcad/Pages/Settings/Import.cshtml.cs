using Matcad.Auth;
using Matcad.Config;
using Matcad.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matcad.Pages.Settings;

/// <summary>
/// Imports an existing Caddyfile: adapts it to JSON (Caddy's own adapter), maps
/// the blocks it understands as a whole to Matcad routes/providers/basic-auth, and keeps
/// the others as extra JSON where that does not open them. Preview first, then apply.
/// </summary>
public class ImportModel : PageModel
{
    private readonly CaddyfileAdapter _adapter;
    private readonly CaddyfileImporter _importer;
    private readonly ConfigStore _store;
    private readonly RouteProvider _routes;
    private readonly CaddyService _caddy;
    public ImportModel(CaddyfileAdapter adapter, CaddyfileImporter importer, ConfigStore store, RouteProvider routes, CaddyService caddy)
    { _adapter = adapter; _importer = importer; _store = store; _routes = routes; _caddy = caddy; }

    [BindProperty] public string Caddyfile { get; set; } = "";
    public string? Error { get; private set; }
    public string? Warnings { get; private set; }
    public CaddyfileImporter.Plan? Preview { get; private set; }

    /// <summary>A route of the preview and what the import will do with it: refused (the reason), skipped (its host exists) or imported.</summary>
    public sealed record PreviewRow(CaddyfileImporter.ImportRoute Entry, string? Refusal, bool Exists);

    public List<PreviewRow> Rows { get; } = [];

    /// <summary>How many routes the import adds.</summary>
    public int NewRoutes => Rows.Count(r => r is { Refusal: null, Exists: false });

    /// <summary>The extra JSON is free for the blocks that become no route; what is in it is never written over.</summary>
    public bool ExtraJsonFree => string.IsNullOrWhiteSpace(_store.Settings.RawCaddyJson);

    public void OnGet() { }

    /// <summary>The preview and the import decide the same way, with the routes and the extra JSON of this moment.</summary>
    private CaddyfileImporter.Plan Analyze(string json) => _importer.Analyze(json, _routes.All(), _store.Settings.RawCaddyJson);

    public async Task<IActionResult> OnPostPreviewAsync()
    {
        ModelState.Clear(); // the check below is the one that counts (the binder calls a non-nullable string required, in its own words)
        if (string.IsNullOrWhiteSpace(Caddyfile)) { ModelState.AddModelError(nameof(Caddyfile), "Please paste a Caddyfile."); return Page(); }
        var res = await _adapter.AdaptAsync(Caddyfile, HttpContext.RequestAborted);
        if (res.Json == null) { Error = res.Error; return Page(); }
        Warnings = res.Warnings;
        Preview = Analyze(res.Json);
        var existingHosts = _store.Routes.Select(r => r.Host).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var ir in Preview.Routes)
        {
            // Any id stands for the provider: it is known only once the import stored it.
            var error = CaddyfileImporter.BuildRoute(ir, ir.Provider is null ? null : long.MaxValue, out var route);
            Rows.Add(new PreviewRow(ir, error, error == null && existingHosts.Contains(route.Host)));
        }
        return Page();
    }

    public async Task<IActionResult> OnPostApplyAsync()
    {
        var res = await _adapter.AdaptAsync(Caddyfile, HttpContext.RequestAborted);
        if (res.Json == null) { Error = res.Error; return Page(); }
        var plan = Analyze(res.Json);
        var actor = User.GetUserId();

        // Providers: reuse an existing provider only when its type AND credentials
        // match; otherwise import the one from the Caddyfile (it carries the real
        // credentials). This prevents silently attaching imported wildcard routes
        // to the seeded example provider - or any same-type provider whose secrets
        // differ - which would break the DNS-01 challenge and thus HTTPS.
        var providerIds = new Dictionary<ProviderConfig, long>();
        foreach (var p in plan.Providers)
        {
            var stored = Stored(p);
            if (stored == null) _store.UpsertProvider(p, actor);
            providerIds[p] = (stored ?? p).Id;
        }

        var existingHosts = _store.Routes.Select(r => r.Host).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var refused = new List<string>();
        int imported = 0, skipped = 0;
        foreach (var ir in plan.Routes)
        {
            long? providerId = ir.Provider != null ? providerIds[ir.Provider] : null;
            var error = CaddyfileImporter.BuildRoute(ir, providerId, out var route);
            if (error != null) { refused.Add($"{ir.Route.Host}: {error}"); continue; }
            if (existingHosts.Contains(route.Host)) { skipped++; continue; }

            // The authentication only for a route that is imported (the rules above do not look at it).
            if (ir.BasicUsers.Count > 0)
            {
                var auth = new AuthenticationConfig
                {
                    Name = $"Import: {route.Host}", Type = AuthType.BasicAuth, Users = ir.BasicUsers
                };
                _store.UpsertAuthentication(auth, actor);
                route.AuthenticationId = auth.Id;
            }

            _store.UpsertRoute(route, actor);
            existingHosts.Add(route.Host);
            imported++;
        }

        var said = new List<string> { $"{Routes(imported)} imported." };
        if (skipped > 0) said.Add($"{Routes(skipped)} skipped, the host already has one.");

        // What becomes no route goes into the extra JSON, but only while that is empty - and only when Caddy takes it.
        var lost = false;
        var before = _store.Settings.RawCaddyJson;
        string? keptText = null;
        if (!string.IsNullOrWhiteSpace(plan.RawRemainder))
        {
            lost = !ExtraJsonFree;
            if (!lost)
            {
                var s = _store.Settings.Clone();
                s.RawCaddyJson = plan.RawRemainder;
                _store.SaveSettings(s);
            }
            var kept = plan.Kept.Where(k => k.AsExtraJson).ToList();
            keptText = lost
                ? $"Not imported, the extra JSON is already in use: {string.Join("; ", kept.Select(k => k.Hosts))}."
                : $"{(kept.Count == 1 ? "1 block is" : $"{kept.Count} blocks are")} kept as extra JSON.";
        }
        var (push, refusedJson) = await _caddy.ApplyExtraJsonAsync(before);
        if (refusedJson != null)
        {
            // Caddy runs the imported routes without these blocks; kept, they would have blocked every later change.
            lost = true;
            keptText = $"Not imported, Caddy refused the extra JSON for {string.Join("; ", plan.Kept.Where(k => k.AsExtraJson).Select(k => k.Hosts))}: {refusedJson}";
        }
        if (keptText != null) said.Add(keptText);
        var left = plan.Kept.Where(k => !k.AsExtraJson).ToList();
        if (left.Count > 0) said.Add($"Not imported: {string.Join(" ", left.Select(k => $"{k.Hosts}: {k.Reason}"))}");
        if (refused.Count > 0) said.Add($"Refused: {string.Join(" ", refused)}");

        var (ok, pushError) = push;
        if (!ok) said.Add($"Caddy did not take the configuration: {pushError}");
        // Something is missing or not in effect: that has to be read, a toast is gone after a moment.
        TempData[ok && !lost && left.Count == 0 && refused.Count == 0 ? "Flash" : "FlashWarn"] = string.Join(" ", said);
        return RedirectToPage("/Routes/Index");
    }

    private static string Routes(int count) => count == 1 ? "1 route" : $"{count} routes";

    private ProviderConfig? Stored(ProviderConfig p) => _store.Providers.FirstOrDefault(e => CaddyfileImporter.SameProvider(e, p));

    /// <summary>The name of the DNS provider a route gets: the stored one with these credentials, else the one the import adds.</summary>
    public string? ProviderName(CaddyfileImporter.ImportRoute entry) => entry.Provider is { } p ? (Stored(p) ?? p).Name : null;
}
