using System.Globalization;
using Matcad.Config;
using Matcad.Controls;
using Matcad.Services;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matcad.Pages;

/// <summary>
/// The dashboard: first what needs a look (the alerts, a strip of figures, the problems as a list), then the traffic of the last day and the
/// requests as they arrive. A fresh install (no route yet) gets the first steps instead of the traffic. Everything comes from memory and a
/// short pass over the last day of the request log (a second one while it has server errors); nothing waits for Caddy.
/// </summary>
public class IndexModel : PageModel
{
    private readonly RequestLogQueries _log;
    private readonly RefusalQueries _refusals;
    private readonly ProxyStatusService _status;
    private readonly RouteProvider _routes;
    private readonly ConfigStore _store;
    private readonly ProxyMonitor _monitor;
    private readonly UpstreamHealthService _health;
    private readonly GeoIpDatabase _geo;

    public IndexModel(RequestLogQueries log, RefusalQueries refusals, ProxyStatusService status, RouteProvider routes, ConfigStore store, ProxyMonitor monitor,
        UpstreamHealthService health, GeoIpDatabase geo)
    {
        _log = log;
        _refusals = refusals;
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
    /// <summary>The host with the most 5xx answers of these hours and how many; null without any.</summary>
    public TrafficCount? TopErrorHost { get; private set; }
    /// <summary>What the rules of Matcad refused in these hours, and the country with the most.</summary>
    public RefusalsToday Blocked { get; private set; } = new(0, null);
    public int PeakHour => Hours.Count == 0 ? 0 : Hours.Max(h => h.Count);

    /// <summary>Whole days until the certificate that expires first; null before the first check.</summary>
    public int? CertificateDaysLeft => Status.SoonestExpiry is { } end ? (int)Math.Floor((end - DateTimeOffset.Now).TotalDays) : null;

    /// <summary>The planned certificates the last check did not include (planned after it ran): they have no result yet.</summary>
    public int UncheckedCertificates { get; private set; }

    /// <summary>The figure of the certificates: what failed first, then one that expires soon, then what is not checked yet, and only when nothing of
    /// that is left "All valid" (every certificate a check includes has an end or an error: a check without either did not include it).</summary>
    public static (string Value, string Delta, string Tone) CertificateFigure(ProxyStatus s, int? daysLeft, int uncheckedCount)
    {
        static string N(int n) => n.ToString("N0", CultureInfo.InvariantCulture);
        var failed = s.CertificateProblems?.Count ?? s.CertificateErrors;
        if (s.Certificates == 0) return ("None", "no HTTPS route yet", "");
        if (failed > 0) return ($"{N(failed)} failed", $"of {N(s.Certificates)}", "danger");
        if (daysLeft is { } soon && soon < ShellStatus.CertificateWarnDays) return ("Expires soon", $"the first {Days(soon)}", "warning");
        if (!s.CertificatesChecked || uncheckedCount > 0 || daysLeft is null)
            return ("Not checked yet", $"{N(uncheckedCount > 0 ? uncheckedCount : s.Certificates)} of {N(s.Certificates)}", "");
        return ("All valid", $"next expires {Days(daysLeft.Value)}", "");
    }

    /// <summary>No route of the user's own and none from Docker (the route of Matcad itself does not count): the first steps are shown.</summary>
    public bool FirstRun { get; private set; }

    private IReadOnlyList<string> _failingHosts = [];

    public List<Attention> NeedsAttention { get; } = new();
    public List<SetupStep> GetStarted { get; } = new();

    public async Task OnGetAsync()
    {
        var ct = HttpContext.RequestAborted;
        Status = await _status.GetAsync(ct);
        if (RequestLogOn) Hours = await _log.Last24HoursAsync(ct);
        if (Hours.Any(h => h.Refused > 0)) Blocked = await _refusals.TodayAsync(ct);
        _failingHosts = await _status.UpstreamErrorHostsAsync(ct) ?? [];
        if (ServerErrors24h > 0) TopErrorHost = await _log.TopServerErrorHostAsync(ct);

        var routes = _routes.All();
        // The same rows the certificates page shows (its plan matched with the monitor's results), so the two never disagree.
        UncheckedCertificates = Certificates.IndexModel.RowsOf(CertificatePlanner.Plan(routes, _store.Providers), _monitor.CheckOf)
            .Count(r => r.Check == null);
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
                IsAdmin ? "/Settings?tab=region" : null));
        }

        // Active routes Matcad closes (fail closed: Caddy answers 503) for anything but the GeoIP database, which has its entry above: an
        // authentication without users or gone, a stored setting the editor would refuse, an upstream on the admin port. The routes list says why.
        var closedCheck = FailClosed.For(_store, _geo);
        var closed = routes.Select(r => (Route: r, Why: closedCheck.Of(r))).Where(c => c.Why is { NeedsGeoIp: false }).ToList();
        if (closed.Count > 0)
        {
            var (first, why) = closed[0];
            var name = string.IsNullOrWhiteSpace(first.Host) ? $"Port {first.ListenPort}" : first.Host;
            errors.Add(new Attention("error", "x-circle",
                closed.Count == 1 ? $"{name} answers 503" : $"{closed.Count} routes answer 503",
                closed.Count == 1 ? why!.Text : $"{name}: {why!.Text}",
                // One leads to where it is repaired; a route without an editor (Matcad's own, Docker) and several to the list.
                closed.Count == 1 && !first.IsDerived ? $"/Routes/Edit?id={first.Id}" : "/Routes?status=closed"));
        }

        // The planned certificates with a problem, one entry per cause: five names the authority refuses are one thing to understand.
        foreach (var cause in (Status.CertificateProblems ?? []).GroupBy(p => CertificateText.Short(p.Reason, p.Certificate.StartsWith("*.", StringComparison.Ordinal))))
        {
            var names = cause.Select(p => p.Certificate).ToList();
            errors.Add(new Attention("error", "shield", names.Count == 1 ? $"The certificate of {names[0]} failed" : $"{names.Count} certificates failed",
                cause.Key, names.Count == 1 ? $"/Certificates?q={Uri.EscapeDataString(names[0])}" : "/Certificates?state=error"));
        }
        var now = DateTimeOffset.Now;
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
        if (_failingHosts.Count is > 0 and <= 3)
        {
            foreach (var host in _failingHosts)
            {
                var route = RouteLookup.Of(routes, host);
                warnings.Add(new Attention("warn", "alert", $"{host} could not reach its upstream",
                    route?.Upstream is { Length: > 0 } upstream ? $"{upstream} did not answer in the last hour (502 or 504)." : "Caddy answered 502 or 504 in the last hour.",
                    PageAddress.Of("/Statistics", [("range", "1h"), ("host", host), ("status", UpstreamErrors)])));
            }
        }
        else if (_failingHosts.Count > 3)
        {
            warnings.Add(new Attention("warn", "alert", $"{_failingHosts.Count} hosts could not reach their upstream",
                $"{string.Join(", ", _failingHosts.Take(3))} and {_failingHosts.Count - 3} more: 502 or 504 in the last hour.", UpstreamErrorsUrl));
        }

        NeedsAttention.AddRange(errors);
        NeedsAttention.AddRange(warnings);
    }

    private const string UpstreamErrors = "502,504";
    public static readonly string UpstreamErrorsUrl = PageAddress.Of("/Statistics", [("range", "1h"), ("status", UpstreamErrors)]);

    /// <summary>The statistics of one bar.</summary>
    public static string HourUrl(TrafficHour hour)
    {
        var from = new DateTimeOffset(hour.At).ToUnixTimeMilliseconds();
        return PageAddress.Of("/Statistics", new LogPeriod(LogPeriod.Default, from, from + 3_600_000).Parameters.Select(p => (p.Name, (string?)p.Value)));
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
