using Matcad.Config;
using Matcad.Controls;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matcad.Pages.Routes;

public class IndexModel : PageModel
{
    private readonly ConfigStore _store;
    private readonly Matcad.Services.RouteProvider _routes;
    private readonly Matcad.Services.UpstreamHealthService _health;
    public IndexModel(ConfigStore store, Matcad.Services.RouteProvider routes, Matcad.Services.UpstreamHealthService health)
    { _store = store; _routes = routes; _health = health; }

    /// <summary>The last health check of a route with an active check (null: none, or not checked yet).</summary>
    public Matcad.Services.RouteHealth? Health(RouteConfig r) => r.IsDerived ? null : _health.For(r);

    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    [BindProperty(SupportsGet = true)] public string? Status { get; set; }

    /// <summary>The search and the filter of the list (rule LIST-03).</summary>
    public ToolbarModel Toolbar { get; private set; } = null!;

    public List<RouteTree.Group> Groups { get; private set; } = new();
    /// <summary>Port-bound routes (Caddy listens on a host port, no host matching). These don't fit the
    /// domain tree, so they're listed separately. matOS creates these for its embedded-apps mode.</summary>
    public List<RouteConfig> PortRoutes { get; private set; } = new();
    private Dictionary<string, string> _wildcardParents = new();

    public string SubLabel(string host) => RouteTree.SubLabel(host);

    public string? AuthName(RouteConfig r) =>
        _store.Authentications.FirstOrDefault(a => a.Id == r.AuthenticationId)?.Name;

    /// <summary>Certificate coverage for a route (computed against all routes, not the filtered view).</summary>
    public CertificatePlanner.Coverage Cert(RouteConfig r) =>
        r.IsPassthrough ? CertificatePlanner.PassthroughCoverage : CertificatePlanner.ForHost(r.Host, _wildcardParents);

    public void OnGet()
    {
        var all = _routes.All();
        // Coverage is judged against the full route set, independent of the filter.
        _wildcardParents = all
            .Where(r => r.Enabled && r.Wildcard && r.Host.StartsWith("*."))
            .GroupBy(r => r.Host[2..], StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Host, StringComparer.OrdinalIgnoreCase);

        // Host-less port bindings don't belong in the host tree — pull them out and list separately.
        PortRoutes = all.Where(r => r.ListenPort > 0 && string.IsNullOrWhiteSpace(r.Host))
                        .OrderBy(r => r.ListenPort).ToList();
        var items = all.Where(r => !(r.ListenPort > 0 && string.IsNullOrWhiteSpace(r.Host)));
        if (!string.IsNullOrWhiteSpace(Q))
        {
            items = items.Where(r =>
                r.Host.Contains(Q, StringComparison.OrdinalIgnoreCase) ||
                r.Name.Contains(Q, StringComparison.OrdinalIgnoreCase));
            PortRoutes = PortRoutes.Where(r =>
                r.Name.Contains(Q, StringComparison.OrdinalIgnoreCase) ||
                (r.Upstream ?? "").Contains(Q, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        if (Status == "enabled") { items = items.Where(r => r.Enabled); PortRoutes = PortRoutes.Where(r => r.Enabled).ToList(); }
        else if (Status == "disabled") { items = items.Where(r => !r.Enabled); PortRoutes = PortRoutes.Where(r => !r.Enabled).ToList(); }

        var shown = items.ToList();
        Groups = RouteTree.Build(shown);
        Toolbar = new ToolbarModel
        {
            Id = "routes",
            Action = "/Routes",
            Label = "Routes",
            Search = Q,
            SearchPlaceholder = "Search routes",
            SearchField = true,
            Noun = "routes",
            Total = all.Count,
            Matching = shown.Count + PortRoutes.Count,
            Filters = [new FilterField("status", "Status", [new("enabled", "Active"), new("disabled", "Inactive")], Status)],
        };
    }
}
