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
    private readonly Matcad.Services.ProxyMonitor _monitor;
    private readonly Matcad.Services.CertificateFailures _failures;
    private readonly Matcad.Services.TargetFailures _targets;
    public IndexModel(ConfigStore store, Matcad.Services.RouteProvider routes, Matcad.Services.UpstreamHealthService health, Matcad.Services.GeoIpDatabase geo,
        Matcad.Services.RequestLogQueries log, Matcad.Services.ProxyMonitor monitor, Matcad.Services.CertificateFailures failures,
        Matcad.Services.TargetFailures targets)
    { _targets = targets; GeoIpMissing = geo.CaddyPath == null; _store = store; _routes = routes; _health = health; _closed = FailClosed.For(store, geo); _log = log; _monitor = monitor; _failures = failures; }

    /// <summary>The last health check of a route with an active check (null: none, or not checked yet).</summary>
    public Matcad.Services.RouteHealth? Health(RouteConfig r) => r.IsDerived ? null : _health.For(r);

    /// <summary>Why an active route answers 503 instead of serving (fail closed), or null: the status says so in words, not "Active".</summary>
    public ClosedReason? Closed(RouteConfig r) => _closed.Of(r);

    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    /// <summary>"enabled", "disabled", "closed" (active, but answers 503) or "failing" (active, but its target does not answer).</summary>
    [BindProperty(SupportsGet = true)] public string? Status { get; set; }
    /// <summary>The protection filter: "auth" (a login), "open" (active and forwards to a service without one), "guard" (a header or IP guard), "geo" (a
    /// country rule, its own or the default).</summary>
    [BindProperty(SupportsGet = true)] public string? Guard { get; set; }

    /// <summary>The search and the filter of the list (rule LIST-03).</summary>
    public ToolbarModel Toolbar { get; private set; } = null!;

    public List<RouteTree.Group> Groups { get; private set; } = new();
    /// <summary>Port-bound routes (Caddy listens on a host port, no host matching). These don't fit the domain tree, so they are a group of
    /// their own at the end of the list. Mattiverse creates them for a machine without a domain, matOS for its embedded-apps mode.</summary>
    public List<RouteConfig> PortRoutes { get; private set; } = new();
    /// <summary>No route at all, whatever the tools say: the list shows the "nothing yet" state.</summary>
    public bool NoRoutes { get; private set; }

    /// <summary>The country rule of the settings that holds for every route without one of its own (null: there is none): the list says it once.</summary>
    public RegionPolicy? DefaultRegion { get; private set; }
    /// <summary>A route with a country rule answers 503: the GeoIP database is not there (or Caddy refused it).</summary>
    public bool GeoIpMissing { get; }

    public string SubLabel(string host) => RouteTree.SubLabel(host);

    public string? AuthName(RouteConfig r) =>
        _store.Authentications.FirstOrDefault(a => a.Id == r.AuthenticationId)?.Name;

    /// <summary>The certificates of the routes (judged against all of them, not the filtered view).</summary>
    public RouteCertificates Certificates { get; private set; } = null!;

    /// <summary>The address a browser opens a port route under, when the broker named the machine (else null).</summary>
    public static string? PublicUrl(RouteConfig r) => RouteBindings.PublicUrlOf(r);

    private List<RouteConfig> _all = [];
    private IReadOnlyDictionary<RouteConfig, Matcad.Services.TargetFailure> _failing = new Dictionary<RouteConfig, Matcad.Services.TargetFailure>();

    /// <summary>The last request of an active route got a 502 or 504 (null: it did not, or nothing is known). A closed route answers 503 anyway.</summary>
    public Matcad.Services.TargetFailure? Failure(RouteConfig r) => Closed(r) == null ? _failing.GetValueOrDefault(r) : null;

    /// <summary>Which route answers for a route that is switched off, or null.</summary>
    public RouteConfig? AnsweredBy(RouteConfig r) => r.Enabled ? null : RouteAfter.AnsweredBy(r, _all);

    /// <summary>The last request of each route host (UTC), from the request log and what the ingest saw since the start.</summary>
    public IReadOnlyDictionary<string, DateTime> LastAccess { get; private set; } = new Dictionary<string, DateTime>();

    /// <summary>When the route last got a request, or null: none yet, or a port binding (its requests carry no host of its own).</summary>
    public DateTime? LastRequest(RouteConfig r) =>
        !string.IsNullOrWhiteSpace(r.Host) && LastAccess.TryGetValue(r.Host, out var at) ? at : null;

    public async Task OnGetAsync()
    {
        var all = _all = _routes.All();
        _failing = Matcad.Services.TargetFailures.ByRoute(all, await _targets.NowAsync(HttpContext.RequestAborted));
        DefaultRegion = RouteGuards.EffectiveRegion(new RouteConfig(), _store.Settings);
        NoRoutes = all.Count == 0;
        LastAccess = await _log.LastAccessAsync(
            all.Where(r => !string.IsNullOrWhiteSpace(r.Host)).Select(r => r.Host).ToList(), HttpContext.RequestAborted);
        Certificates = new RouteCertificates(all, _store.Providers, _monitor, _failures);

        // Host-less port bindings don't belong in the host tree: they are filtered the same way and shown as a group of their own.
        IEnumerable<RouteConfig> ports = all.Where(IsPortRoute);
        var items = all.Where(r => !IsPortRoute(r));
        if (!string.IsNullOrWhiteSpace(Q))
        {
            var text = Q.Trim();
            items = items.Where(r => Matches(r, AuthName(r), text));
            ports = ports.Where(r => Matches(r, AuthName(r), text));
        }

        if (Status == "enabled") { items = items.Where(r => r.Enabled); ports = ports.Where(r => r.Enabled); }
        else if (Status == "disabled") { items = items.Where(r => !r.Enabled); ports = ports.Where(r => !r.Enabled); }
        else if (Status == "closed") { items = items.Where(r => Closed(r) != null); ports = ports.Where(r => Closed(r) != null); }
        else if (Status == "failing") { items = items.Where(r => Failure(r) != null); ports = ports.Where(r => Failure(r) != null); }

        if (Guard is "auth" or "open" or "guard" or "geo") { items = items.Where(Protected); ports = ports.Where(Protected); }

        var shown = items.ToList();
        PortRoutes = ports.OrderBy(r => r.ListenPort).ToList();
        Groups = RouteTree.Build(shown);
        Toolbar = new ToolbarModel
        {
            Id = "routes",
            Action = "/Routes",
            Label = "Routes",
            Search = Q,
            SearchPlaceholder = "Host, target or login",
            SearchField = true,
            Noun = "routes",
            Total = all.Count,
            Matching = shown.Count + PortRoutes.Count,
            Filters =
            [
                new FilterField("status", "Status", [new("enabled", "Active"), new("disabled", "Disabled"), new("closed", "Answers 503"), new("failing", "Answers 502")], Status),
                new FilterField("guard", "Protection", [new("auth", "Login"), new("open", "No login"), new("guard", "Guarded"), new("geo", "Country rule")], Guard) { AllLabel = "Any" },
            ],
        };
    }

    private static bool IsPortRoute(RouteConfig r) => r.ListenPort > 0 && string.IsNullOrWhiteSpace(r.Host);

    /// <summary>Whether the search finds a route: by its host or port, its name, anything it sends requests to, or the name of its login.</summary>
    public static bool Matches(RouteConfig r, string? login, string text) =>
        new[] { r.Host, r.Name, r.ListenPort > 0 ? $":{r.ListenPort}" : null, r.PassthroughUpstream, r.FallbackUrl, login }
            .Concat(r.AllUpstreams)
            .Concat(r.Locations.SelectMany(l => new[] { l.Upstream, l.RedirectUrl }))
            .Any(value => value?.Contains(text, StringComparison.OrdinalIgnoreCase) == true);

    /// <summary>Whether a route has the protection the filter asks for.</summary>
    private bool Protected(RouteConfig r) => Guard switch
    {
        "auth" => r.AuthenticationId is > 0,
        "open" => r is { Enabled: true, AuthenticationId: not > 0, IsPassthrough: false } && r.AllUpstreams.Concat(r.Locations.Select(l => l.Upstream)).Any(u => !string.IsNullOrWhiteSpace(u)),
        "guard" => r.HasGuards,
        "geo" => RouteGuards.EffectiveRegion(r, _store.Settings) != null,
        _ => true,
    };
}
