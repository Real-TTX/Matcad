using Matcad.Config;
using Matcad.Controls;
using Matcad.Services;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matcad.Pages;

/// <summary>
/// The dashboard: first what needs a look (the alerts, a strip of figures, the problems as a list), then the traffic of the last day and the
/// requests as they arrive. A fresh install (no route yet) gets the first steps instead of the problems. Everything comes from memory and one
/// short pass over the request log; nothing waits for Caddy.
/// </summary>
public class IndexModel : PageModel
{
    private readonly RequestLogQueries _log;
    private readonly ProxyStatusService _status;
    private readonly RouteProvider _routes;
    private readonly ConfigStore _store;
    private readonly ProxyMonitor _monitor;
    private readonly UpstreamHealthService _health;
    private readonly GeoIpDatabase _geo;

    public IndexModel(RequestLogQueries log, ProxyStatusService status, RouteProvider routes, ConfigStore store, ProxyMonitor monitor,
        UpstreamHealthService health, GeoIpDatabase geo)
    {
        _log = log;
        _status = status;
        _routes = routes;
        _store = store;
        _monitor = monitor;
        _health = health;
        _geo = geo;
    }

    /// <summary>A problem of the "Needs attention" list. <paramref name="Tone"/> is warn or error; <paramref name="Href"/> null = no page to go to
    /// (a user who may not open the settings).</summary>
    public sealed record Attention(string Tone, string Icon, string Title, string Text, string? Href);

    /// <summary>A first step of a fresh install.</summary>
    public sealed record SetupStep(bool Done, string Title, string Text, string? Href);

    /// <summary>The stored history is on (the traffic figures and the bars come from it).</summary>
    public bool RequestLogOn => _store.Settings.RequestLogEnabled;

    public bool IsAdmin => User.IsInRole("Admin");

    public ProxyStatus Status { get; private set; } = null!;

    /// <summary>The last push to Caddy when it failed (the routes are then not what Caddy serves); null when it worked or none ran yet.</summary>
    public CaddyApplyResult? FailedPush => Status.LastApply is { Ok: false } last ? last : null;

    public bool CaddyUnreachable => Status.CaddyReachable == false;

    /// <summary>The last 24 hours, one bar an hour (empty while the history is off).</summary>
    public IReadOnlyList<TrafficHour> Hours { get; private set; } = [];
    public int Requests24h => Hours.Sum(h => h.Count);
    public int ServerErrors24h => Hours.Sum(h => h.ServerErrors);
    public int PeakHour => Hours.Count == 0 ? 0 : Hours.Max(h => h.Count);

    /// <summary>Whole days until the certificate that expires first; null before the first check.</summary>
    public int? CertificateDaysLeft => Status.SoonestExpiry is { } end ? (int)Math.Floor((end - DateTimeOffset.Now).TotalDays) : null;

    /// <summary>No route of the user's own and none from Docker (the route of Matcad itself does not count): the first steps are shown.</summary>
    public bool FirstRun { get; private set; }

    public List<Attention> NeedsAttention { get; } = new();
    public List<SetupStep> GetStarted { get; } = new();

    public async Task OnGetAsync()
    {
        var ct = HttpContext.RequestAborted;
        Status = await _status.GetAsync(ct);
        if (RequestLogOn) Hours = await _log.Last24HoursAsync(ct);

        var routes = _routes.All();
        FirstRun = !routes.Any(r => r.Source != "system");
        if (FirstRun) FillGetStarted(routes);
        FillNeedsAttention(routes);
    }

    private void FillGetStarted(IReadOnlyList<RouteConfig> routes)
    {
        var settings = _store.Settings;
        var domain = settings.BaseDomain.Trim();
        GetStarted.Add(new SetupStep(domain.Length > 0, "Set the base domain",
            domain.Length > 0 ? $"Your routes live under {domain}." : "The domain your routes live under, such as example.com.",
            IsAdmin ? "/Settings" : null));
        GetStarted.Add(new SetupStep(_store.Providers.Count > 0, "Add a DNS provider",
            "Optional: one wildcard certificate for every subdomain, and names that are not reachable from the internet.",
            IsAdmin ? "/Providers/Edit" : null));
        GetStarted.Add(new SetupStep(false, "Add the first route", "A host name and the service behind it. Caddy gets the certificate.", "/Routes/Edit"));
        GetStarted.Add(new SetupStep(routes.Any(r => r.AuthenticationId != null), "Protect a route with a login",
            "An authentication asks for a sign-in before the service behind a route is shown.", "/Authentications"));
    }

    private void FillNeedsAttention(IReadOnlyList<RouteConfig> routes)
    {
        var settings = _store.Settings;
        var errors = new List<Attention>();
        var warnings = new List<Attention>();

        // Upstreams that fail the route's own health check (UpstreamHealthService asks them like Caddy does).
        foreach (var route in _store.Routes.Where(r => r.Enabled))
        {
            if (_health.For(route) is not { } health || health.HealthyCount == health.Upstreams.Count) continue;
            var down = health.Upstreams.Where(u => !u.Healthy).ToList();
            var why = string.Join(", ", down.Take(2).Select(u => $"{u.Upstream}: {(u.Status is { } status ? $"answered {status}" : u.Error)}"))
                      + (down.Count > 2 ? $" and {down.Count - 2} more" : "");
            var name = string.IsNullOrWhiteSpace(route.Host) ? $"Port {route.ListenPort}" : route.Host;
            if (health.HealthyCount == 0)
                errors.Add(new Attention("error", "x-circle", $"{name}: no upstream answers the health check", why, $"/Routes/Edit?id={route.Id}"));
            else
                warnings.Add(new Attention("warn", "alert", $"{name}: {health.HealthyCount} of {health.Upstreams.Count} upstreams healthy", why, $"/Routes/Edit?id={route.Id}"));
        }

        // A country rule without a database Caddy can use: those routes answer 503 (fail closed).
        if (_geo.RulesInEffect && _geo.Status is { State: not GeoIpState.Loaded } geo)
        {
            var count = routes.Count(r => r.Enabled && RouteGuards.EffectiveRegion(r, settings) != null);
            errors.Add(new Attention("error", "globe",
                count == 1 ? "A route with a country rule answers 503" : $"{count} routes with a country rule answer 503",
                geo.State == GeoIpState.Missing ? "There is no GeoIP database yet: the rule cannot be checked." : $"Caddy refused the country rules: {geo.Refusal}",
                IsAdmin ? "/Settings?tab=security" : null));
        }

        // The certificates as the monitor saw them (a TLS handshake with Caddy for each).
        var now = DateTimeOffset.Now;
        var failed = _monitor.Certificates.Where(c => c.Error != null).ToList();
        if (failed.Count > 0)
        {
            var reasons = string.Join(", ", failed.GroupBy(c => c.Error).Select(g => g.Count() == 1 ? $"{CertificateName(g.First().Host)}: {g.Key}" : $"{g.Key} ({g.Count()})"));
            errors.Add(new Attention("error", "shield",
                failed.Count == 1 ? $"The certificate of {CertificateName(failed[0].Host)} has a problem" : $"{failed.Count} certificates have a problem",
                reasons, "/Certificates?state=error"));
        }
        var expiring = _monitor.Certificates
            .Where(c => c.Error == null && c.NotAfter is { } end && end - now < TimeSpan.FromDays(ShellStatus.CertificateWarnDays))
            .OrderBy(c => c.NotAfter).ToList();
        if (expiring.Count > 0)
        {
            var first = expiring[0];
            var days = Days((int)Math.Floor((first.NotAfter!.Value - now).TotalDays));
            warnings.Add(new Attention("warn", "clock",
                expiring.Count == 1 ? $"The certificate of {CertificateName(first.Host)} expires {days}" : $"{expiring.Count} certificates expire within {ShellStatus.CertificateWarnDays} days",
                expiring.Count == 1 ? "Caddy renews a certificate about 30 days before its end; this one was not renewed." : $"The first {days}: {CertificateName(first.Host)}.",
                "/Certificates?state=warn"));
        }

        // Hosts whose upstream could not be reached through Caddy (502, 504) in the last hour.
        if (Status.UpstreamErrorHosts is > 0 and var hosts)
        {
            warnings.Add(new Attention("warn", "alert",
                hosts == 1 ? "A host could not reach its upstream" : $"{hosts} hosts could not reach their upstream",
                "Caddy answered 502 or 504 in the last hour.", "/Statistics?status=5&range=1h"));
        }

        NeedsAttention.AddRange(errors);
        NeedsAttention.AddRange(warnings);
    }

    /// <summary>The monitor asks a wildcard certificate for a made-up name below it: shown as the wildcard.</summary>
    private static string CertificateName(string host) =>
        host.StartsWith("matcad-check.", StringComparison.OrdinalIgnoreCase) ? "*." + host["matcad-check.".Length..] : host;

    public static string Days(int days) => days switch
    {
        < 0 => "now",
        0 => "today",
        1 => "tomorrow",
        _ => $"in {days} days",
    };
}
