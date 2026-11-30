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
    private readonly FailClosed _closed;
    private readonly Matcad.Services.RequestLogQueries _log;
    public IndexModel(ConfigStore store, Matcad.Services.RouteProvider routes, Matcad.Services.UpstreamHealthService health, Matcad.Services.GeoIpDatabase geo,
        Matcad.Services.RequestLogQueries log)
    { _store = store; _routes = routes; _health = health; _closed = FailClosed.For(store, geo); _log = log; }

    /// <summary>The last health check of a route with an active check (null: none, or not checked yet).</summary>
    public Matcad.Services.RouteHealth? Health(RouteConfig r) => r.IsDerived ? null : _health.For(r);

    /// <summary>Why an active route answers 503 instead of serving (fail closed), or null: the status says so in words, not "Active".</summary>
    public ClosedReason? Closed(RouteConfig r) => _closed.Of(r);

    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    /// <summary>"enabled", "disabled" or "closed" (active, but answers 503).</summary>
    [BindProperty(SupportsGet = true)] public string? Status { get; set; }
    /// <summary>The protection filter: "auth" (a login), "guard" (a header or IP guard), "geo" (a country rule, its own or the default).</summary>
    [BindProperty(SupportsGet = true)] public string? Guard { get; set; }

    /// <summary>The search and the filter of the list (rule LIST-03).</summary>
    public ToolbarModel Toolbar { get; private set; } = null!;

    public List<RouteTree.Group> Groups { get; private set; } = new();
    /// <summary>Port-bound routes (Caddy listens on a host port, no host matching). These don't fit the domain tree, so they are a group of
    /// their own at the end of the list. Mattiverse creates them for a machine without a domain, matOS for its embedded-apps mode.</summary>
    public List<RouteConfig> PortRoutes { get; private set; } = new();
    /// <summary>No route at all, whatever the tools say: the list shows the "nothing yet" state.</summary>
    public bool NoRoutes { get; private set; }
    private Dictionary<string, string> _wildcardParents = new();

    public string SubLabel(string host) => RouteTree.SubLabel(host);

    public string? AuthName(RouteConfig r) =>
        _store.Authentications.FirstOrDefault(a => a.Id == r.AuthenticationId)?.Name;

    /// <summary>Certificate coverage for a route (computed against all routes, not the filtered view).</summary>
    public CertificatePlanner.Coverage Cert(RouteConfig r) =>
        r.IsPassthrough ? CertificatePlanner.PassthroughCoverage : CertificatePlanner.ForHost(r.Host, _wildcardParents);

    /// <summary>The address a browser opens a port route under, when the broker named the machine (else null).</summary>
    public static string? PublicUrl(RouteConfig r) => RouteBindings.PublicUrlOf(r);

    /// <summary>The last request of each route host (UTC), from the request log and what the ingest saw since the start.</summary>
    public IReadOnlyDictionary<string, DateTime> LastAccess { get; private set; } = new Dictionary<string, DateTime>();

    /// <summary>When the route last got a request, or null: none yet, or a port binding (its requests carry no host of its own).</summary>
    public DateTime? LastRequest(RouteConfig r) =>
        !string.IsNullOrWhiteSpace(r.Host) && LastAccess.TryGetValue(r.Host, out var at) ? at : null;

    public async Task OnGetAsync()
    {
        var all = _routes.All();
        NoRoutes = all.Count == 0;
        LastAccess = await _log.LastAccessAsync(
            all.Where(r => !string.IsNullOrWhiteSpace(r.Host)).Select(r => r.Host).ToList(), HttpContext.RequestAborted);
        // Coverage is judged against the full route set, independent of the filter.
        _wildcardParents = all
            .Where(r => r.Enabled && r.Wildcard && r.Host.StartsWith("*."))
            .GroupBy(r => r.Host[2..], StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Host, StringComparer.OrdinalIgnoreCase);

        // Host-less port bindings don't belong in the host tree: they are filtered the same way and shown as a group of their own.
        IEnumerable<RouteConfig> ports = all.Where(IsPortRoute);
        var items = all.Where(r => !IsPortRoute(r));
        if (!string.IsNullOrWhiteSpace(Q))
        {
            items = items.Where(r =>
                r.Host.Contains(Q, StringComparison.OrdinalIgnoreCase) ||
                r.Name.Contains(Q, StringComparison.OrdinalIgnoreCase));
            ports = ports.Where(r =>
                r.Name.Contains(Q, StringComparison.OrdinalIgnoreCase) ||
                (r.Upstream ?? "").Contains(Q, StringComparison.OrdinalIgnoreCase) ||
                $":{r.ListenPort}".Contains(Q, StringComparison.Ordinal));
        }

        if (Status == "enabled") { items = items.Where(r => r.Enabled); ports = ports.Where(r => r.Enabled); }
        else if (Status == "disabled") { items = items.Where(r => !r.Enabled); ports = ports.Where(r => !r.Enabled); }
        else if (Status == "closed") { items = items.Where(r => Closed(r) != null); ports = ports.Where(r => Closed(r) != null); }

        if (Guard is "auth" or "guard" or "geo") { items = items.Where(Protected); ports = ports.Where(Protected); }

        var shown = items.ToList();
        PortRoutes = ports.OrderBy(r => r.ListenPort).ToList();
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
            Filters =
            [
                new FilterField("status", "Status", [new("enabled", "Active"), new("disabled", "Inactive"), new("closed", "Answers 503")], Status),
                new FilterField("guard", "Protection", [new("auth", "Login"), new("guard", "Guarded"), new("geo", "Country rule")], Guard) { AllLabel = "Any" },
            ],
        };
    }

    private static bool IsPortRoute(RouteConfig r) => r.ListenPort > 0 && string.IsNullOrWhiteSpace(r.Host);

    /// <summary>Whether a route has the protection the filter asks for.</summary>
    private bool Protected(RouteConfig r) => Guard switch
    {
        "auth" => r.AuthenticationId is > 0,
        "guard" => r.HasGuards,
        "geo" => RouteGuards.EffectiveRegion(r, _store.Settings) != null,
        _ => true,
    };
}
