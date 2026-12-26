using Matcad.Config;
using Matcad.Data;
using Microsoft.EntityFrameworkCore;

namespace Matcad.Services;

/// <summary>What the proxy looks like right now, in numbers (the tiles of the platform overview).
/// <see cref="UpstreamErrorHosts"/> is null when it is not known (both logs are off, so Caddy writes no access log).
/// <see cref="CertificateErrors"/> counts the certificates the last TLS check found a problem with; <see cref="CertificateProblems"/> names the
/// certificates of the plan that have a problem, each with its reason (added: null = none known).</summary>
public sealed record ProxyStatus(
    int Routes,
    int RoutesDisabled,
    int? UpstreamErrorHosts,
    int Certificates,
    DateTimeOffset? SoonestExpiry,
    int CertificateErrors,
    bool CertificatesChecked,
    int Providers,
    bool? CaddyReachable,
    CaddyApplyResult? LastApply,
    IReadOnlyList<CertificateProblem>? CertificateProblems = null)
{
    /// <summary>The certificate problems of <see cref="CertificateErrors"/> plus the known failures of planned certificates the TLS check has not seen yet.</summary>
    public int CertificateErrorsWithKnownFailures => CertificateErrors + (CertificateProblems?.Count(p => !p.Checked) ?? 0);
}

/// <summary>One certificate of the plan with a problem.</summary>
/// <param name="Certificate">The certificate as <see cref="CertificatePlanner"/> names it: a host, or <c>*.domain</c>.</param>
/// <param name="Reason">Why: what Caddy's TLS log said (<see cref="CertificateFailures"/>), else what the TLS check saw ("No TLS answer", ...).</param>
/// <param name="Checked">True when the TLS check found the problem; false for a failure from the log that the check has not seen yet.</param>
public sealed record CertificateProblem(string Certificate, string Reason, bool Checked);

/// <summary>
/// Puts the platform status together from the config, the request log and <see cref="ProxyMonitor"/>; all of it is cheap (no call to Caddy).
/// </summary>
public sealed class ProxyStatusService
{
    /// <summary>The window in which a host counts as failing when its upstream answered 502 or 504 through Caddy.</summary>
    public static readonly TimeSpan UpstreamErrorWindow = TimeSpan.FromHours(1);

    private readonly ConfigStore _store;
    private readonly RouteProvider _routes;
    private readonly ProxyMonitor _monitor;
    private readonly CaddyService _caddy;
    private readonly MatcadDbContext _db;
    private readonly RecentTraffic _recent;
    private readonly CertificateFailures? _failures;

    public ProxyStatusService(ConfigStore store, RouteProvider routes, ProxyMonitor monitor, CaddyService caddy, MatcadDbContext db, RecentTraffic recent,
        CertificateFailures? failures = null)
    {
        _store = store;
        _routes = routes;
        _monitor = monitor;
        _caddy = caddy;
        _db = db;
        _recent = recent;
        _failures = failures;
    }

    public async Task<ProxyStatus> GetAsync(CancellationToken ct = default)
    {
        var all = _routes.All();
        var plan = CertificatePlanner.Plan(all, _store.Providers);
        var checks = _monitor.Certificates;
        return new ProxyStatus(
            all.Count(r => r.Enabled),
            all.Count(r => !r.Enabled),
            await CountUpstreamErrorHostsAsync(ct),
            plan.Wildcards.Count + plan.Individual.Count,
            checks.Where(c => c.NotAfter != null).Select(c => c.NotAfter).Min(),
            checks.Count(c => c.Error != null),
            _monitor.CertificatesCheckedAt != null,
            _store.Providers.Count,
            _monitor.CaddyReachable,
            _caddy.LastApply,
            ProblemsOf(plan, _monitor.CheckOf, c => _failures?.OfCertificate(c)));
    }

    /// <summary>
    /// The certificates of <paramref name="plan"/> with a problem, in the order of the plan (the wildcards, then the hosts): a problem the TLS check
    /// found (its reason the one Caddy's log gave, if known, else the check's word), and a failure Caddy logged for a certificate the check has
    /// no result for yet. A failure of a certificate the check found fine (a renewal Caddy is still trying) is no problem here.
    /// </summary>
    public static IReadOnlyList<CertificateProblem> ProblemsOf(CertificatePlanner.CertPlan plan, Func<string, CertificateCheck?> checkOf,
        Func<string, CertificateFailure?> failureOf)
    {
        var problems = new List<CertificateProblem>();
        foreach (var (name, subjects) in plan.Wildcards.Select(w => (w.WildcardHost, w.Subjects)).Concat(plan.Individual.Select(h => (h, h))))
        {
            var check = checkOf(name);
            var failure = failureOf(subjects);
            if (check?.Error is { } error) problems.Add(new CertificateProblem(name, failure?.Error ?? error, true));
            else if (check == null && failure != null) problems.Add(new CertificateProblem(name, failure.Error, false));
        }
        return problems;
    }

    /// <summary>Hosts whose upstream could not be reached (Caddy answered 502 Bad Gateway or 504 Gateway Timeout) in the last hour, from the
    /// access log: what the ingest saw since Matcad started, and the stored rows (they reach back past a restart). Null when neither log
    /// is on: Caddy then writes no access log, and 0 would claim that all is well.</summary>
    public async Task<int?> CountUpstreamErrorHostsAsync(CancellationToken ct = default) => (await UpstreamErrorHostsAsync(ct))?.Count;

    /// <summary>The hosts of <see cref="CountUpstreamErrorHostsAsync"/> by name.</summary>
    public async Task<IReadOnlyList<string>?> UpstreamErrorHostsAsync(CancellationToken ct = default)
    {
        var settings = _store.Settings;
        if (!settings.RequestLogEnabled && !settings.LiveLogEnabled) return null;
        var since = DateTimeOffset.UtcNow.Add(-UpstreamErrorWindow).ToUnixTimeMilliseconds();
        var hosts = new HashSet<string>(_recent.UpstreamErrorHosts(since), StringComparer.Ordinal);
        if (settings.RequestLogEnabled)
            hosts.UnionWith(await _db.RequestLogs
                .Where(r => r.Timestamp >= since && (r.Status == 502 || r.Status == 504))
                .Select(r => r.Host)
                .Distinct()
                .ToListAsync(ct));
        return hosts.Order(StringComparer.Ordinal).ToList();
    }
}
