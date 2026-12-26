using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Matcad.Config;

namespace Matcad.Services;

/// <summary>The certificate Caddy shows for one host, as <see cref="ProxyMonitor"/> saw it.</summary>
/// <param name="Host">The name that was asked for (SNI); for a wildcard certificate a name below it.</param>
/// <param name="NotAfter">When the certificate expires; null when none could be read.</param>
/// <param name="Error">What is wrong (no TLS answer, not trusted, wrong name, expired); null = fine.</param>
public sealed record CertificateCheck(string Host, DateTimeOffset? NotAfter, string? Error);

/// <summary>One certificate of the plan and the name the check asks Caddy for.</summary>
/// <param name="Certificate">The certificate as <see cref="CertificatePlanner"/> names it: a host, or <c>*.domain</c> (<c>WildcardHost</c>) for a wildcard.</param>
/// <param name="Host">The name in the handshake (SNI): the host, or for a wildcard a name below it.</param>
public sealed record ProbeTarget(string Certificate, string Host);

/// <summary>
/// Watches the proxy for the platform status (<c>/api/state</c>, <c>/api/health</c>), so that those answers are cheap and never wait for Caddy:
/// every ten seconds whether Caddy's admin API answers (one small request, <see cref="CaddyService.ProbeAsync"/>; and, when it runs the bootstrap config of its
/// image because it was started again, Matcad's config is pushed again: its routes would be gone until the next change otherwise), and every six hours (and on request) the certificates Caddy really serves - a TLS handshake
/// with Caddy for every certificate of <see cref="CertificatePlanner"/> (a short timeout each), reading the expiry and whether it is trusted.
/// When the plan gets a certificate the last check has no result for (a route added or changed: a page, the API, a binding, Docker), it is checked
/// once the plan has not changed for 30 seconds (Caddy fetches the new certificate meanwhile); a problem found then (or at the first check after the
/// start) is looked at again after 2, 10 and 30 minutes (a DNS challenge can take minutes). Hosts on Caddy's internal CA (localhost, IPs) and port-bound routes are left out. Caddy is reached at
/// <c>Matcad:Caddy:TlsAddress</c> (<c>host:port</c>), by default the host of the admin API on port 443.
/// </summary>
public sealed class ProxyMonitor : BackgroundService
{
    private static readonly TimeSpan CaddyInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CertificateInterval = TimeSpan.FromHours(6);
    /// <summary>A check that could not run at all (its address cannot be used, say) is tried again after this, not every ten seconds.</summary>
    internal static readonly TimeSpan CertificateRetry = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);
    /// <summary>How long the plan must stay the same before its new certificates are checked.</summary>
    internal static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(30);
    /// <summary>How long Caddy gets for the new orders of "Try again" before its certificates are looked at.</summary>
    internal static readonly TimeSpan RetryTime = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan[] FollowUps = [TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30)];

    private readonly CaddyService _caddy;
    private readonly RouteProvider _routes;
    private readonly ConfigStore _store;
    private readonly IConfiguration _cfg;
    private readonly ILogger<ProxyMonitor> _log;
    private readonly SemaphoreSlim _wake = new(0, 1);
    private volatile bool _certificatesRequested = true;
    private int _checking;
    // When the check after "Try again" is due (UTC ticks), 0 = none.
    private long _retryCheckAt;
    // The result of the last check per certificate of the plan (swapped whole).
    private volatile IReadOnlyDictionary<string, CertificateCheck> _byCertificate = new Dictionary<string, CertificateCheck>(StringComparer.OrdinalIgnoreCase);
    // The loop only: the certificates of the plan at its last look and since when, the plan its last check of new certificates was for, the follow-ups.
    private string? _plan;
    private DateTimeOffset _planSince;
    private string? _planChecked;
    private int _followUps;
    private DateTimeOffset? _followUpAt;

    public ProxyMonitor(CaddyService caddy, RouteProvider routes, ConfigStore store, IConfiguration cfg, ILogger<ProxyMonitor> log)
    {
        _caddy = caddy;
        _routes = routes;
        _store = store;
        _cfg = cfg;
        _log = log;
    }

    /// <summary>Whether Caddy's admin API answered at the last check; null = not checked yet.</summary>
    public bool? CaddyReachable { get; private set; }

    /// <summary>The certificates at the last check (empty before the first one).</summary>
    public IReadOnlyList<CertificateCheck> Certificates { get; private set; } = [];

    /// <summary>When the certificates were last checked; null = not yet.</summary>
    public DateTimeOffset? CertificatesCheckedAt { get; private set; }

    /// <summary>A check runs, or one is due after Caddy was asked to try again (<see cref="Retrying"/>).</summary>
    public bool CheckingCertificates => Volatile.Read(ref _checking) == 1 || Retrying;

    /// <summary>Caddy was asked to order the missing certificates again; the check follows in a moment.</summary>
    public bool Retrying => Interlocked.Read(ref _retryCheckAt) != 0;

    /// <summary>Caddy just started new orders: checks the certificates once it had <see cref="RetryTime"/> for them, and looks at a problem again later
    /// (<see cref="FollowUps"/>), as for a new route.</summary>
    public void CheckAfterRetry()
    {
        Interlocked.Exchange(ref _retryCheckAt, (DateTimeOffset.UtcNow + RetryTime).UtcTicks);
        Wake(); // the loop sleeps no longer than until then
    }

    /// <summary>How long the loop may sleep: until its next look at Caddy, or until the check after "Try again" is due.</summary>
    internal TimeSpan Pause(DateTimeOffset now)
    {
        var at = Interlocked.Read(ref _retryCheckAt);
        if (at == 0) return CaddyInterval;
        var left = TimeSpan.FromTicks(Math.Max(0, at - now.UtcTicks));
        return left < CaddyInterval ? left : CaddyInterval;
    }

    /// <summary>True when the check after "Try again" is due.</summary>
    internal bool RetryCheckDue(DateTimeOffset now) => Interlocked.Read(ref _retryCheckAt) is var at and not 0 && now.UtcTicks >= at;

    /// <summary>Checks the certificates now (in the background). False when a check is running already.</summary>
    public bool RequestCertificateCheck()
    {
        if (CheckingCertificates) return false;
        _certificatesRequested = true;
        Wake();
        return true;
    }

    /// <summary>
    /// The result of the last check for one certificate of the plan: a host, or <c>*.domain</c> for a wildcard certificate (<c>WildcardHost</c> of
    /// <see cref="CertificatePlanner"/>; its <c>Subjects</c> work too). Null when the last check did not cover it: added since, or no check yet.
    /// </summary>
    public CertificateCheck? CheckOf(string certificate)
    {
        var name = certificate.Split(',')[0].Trim();
        return name.Length > 0 && _byCertificate.TryGetValue(name, out var check) ? check : null;
    }

    /// <summary>
    /// The certificates among <paramref name="plannedHosts"/> (hosts, <c>*.domain</c> for a wildcard, as <see cref="CheckOf"/> takes them) that
    /// the last check has no result for: "not checked yet". The monitor checks them by itself once the change has settled.
    /// </summary>
    public IReadOnlyList<string> UncheckedCertificateHosts(IEnumerable<string> plannedHosts) =>
        plannedHosts.Where(h => CheckOf(h) == null).ToList();

    /// <summary>The certificates the monitor checks (its own plan of the routes now) that the last check has no result for.</summary>
    public IReadOnlyList<string> UncheckedCertificateHosts() =>
        UncheckedCertificateHosts(ProbeTargets(_routes.All(), _store.Providers).Select(t => t.Certificate));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Give Caddy a moment after a common start.
        try { await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken); } catch (OperationCanceledException) { return; }

        var nextCertificates = DateTimeOffset.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await WatchCaddyAsync(stoppingToken);
                var now = DateTimeOffset.Now;
                var first = CertificatesCheckedAt == null;
                var fresh = NewCertificatesDue(ProbeTargets(_routes.All(), _store.Providers), now);
                var followUp = _followUpAt <= now;
                var retry = RetryCheckDue(now);
                if (_certificatesRequested || now >= nextCertificates || fresh || followUp || retry)
                {
                    _certificatesRequested = false;
                    if (fresh || retry) _followUps = 0;
                    if (followUp) _followUpAt = null; // a check that throws is not repeated every ten seconds
                    nextCertificates = DateTimeOffset.Now + CertificateRetry; // the same when the check throws: it waits, then tries again
                    var check = CheckCertificatesAsync(stoppingToken);
                    if (retry) Interlocked.Exchange(ref _retryCheckAt, 0); // after the start of the check: the page sees no gap between the two
                    await check;
                    nextCertificates = DateTimeOffset.Now + CertificateInterval;
                    // A certificate just added (or one of a Caddy started together with Matcad) may not be issued yet: a problem is looked at again.
                    if (first || fresh || followUp || retry)
                        _followUpAt = Certificates.Any(c => c.Error != null) && _followUps < FollowUps.Length ? DateTimeOffset.Now + FollowUps[_followUps++] : null;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "The proxy check failed");
            }

            try { await _wake.WaitAsync(Pause(DateTimeOffset.UtcNow), stoppingToken); } catch (OperationCanceledException) { return; }
        }
    }

    private void Wake()
    {
        try { _wake.Release(); } catch (SemaphoreFullException) { }
    }

    /// <summary>Whether Caddy's admin API answers; a Caddy that runs the bootstrap config of its image (it was started again) gets the config again.</summary>
    internal async Task WatchCaddyAsync(CancellationToken ct)
    {
        // One small request answers both questions (CaddyService.ProbeAsync).
        var probe = await _caddy.ProbeAsync(ct);
        CaddyReachable = probe.Reachable;
        // Not while a file the config is built from could not be read (its routes would go); a failed sequences.json does not hold it back.
        if (probe.RunsBootstrapConfig && _store.ConfigFailureSummary() == null)
        {
            _log.LogInformation("Caddy runs the bootstrap config of its image (it was started again): pushing Matcad's config.");
            await _caddy.ApplyAsync(ct);
        }
    }

    /// <summary>
    /// True when the plan has a certificate the last check has no result for (a route was added or changed) and has stayed the same for
    /// <see cref="SettleTime"/>, so Caddy had a moment to fetch it; once per state of the plan (a check that fails is not repeated every ten seconds).
    /// </summary>
    internal bool NewCertificatesDue(IReadOnlyList<ProbeTarget> targets, DateTimeOffset now)
    {
        var plan = string.Join('\n', targets.Select(t => t.Certificate));
        if (plan != _plan)
        {
            _plan = plan;
            _planSince = now;
        }
        if (plan == _planChecked || now - _planSince < SettleTime || targets.All(t => CheckOf(t.Certificate) != null)) return false;
        _planChecked = plan;
        return true;
    }

    /// <summary>The names to ask Caddy for: one per certificate it manages.</summary>
    public static IReadOnlyList<string> ProbeHosts(IReadOnlyList<RouteConfig> routes, IReadOnlyList<ProviderConfig> providers) =>
        ProbeTargets(routes, providers).Select(t => t.Host).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>The certificates Caddy manages (by <see cref="CertificatePlanner"/>) and the name to ask for each.</summary>
    public static IReadOnlyList<ProbeTarget> ProbeTargets(IReadOnlyList<RouteConfig> routes, IReadOnlyList<ProviderConfig> providers)
    {
        var portBound = routes.Where(r => r.ListenPort > 0).Select(r => r.Host).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var plan = CertificatePlanner.Plan(routes.Where(r => !(r.ListenPort > 0)), providers);
        var targets = new List<ProbeTarget>();
        foreach (var w in plan.Wildcards)
        {
            // A name the wildcard certificate covers: a route below it, else a made-up one.
            targets.Add(new ProbeTarget(w.WildcardHost, w.CoveredHosts.FirstOrDefault(h => !portBound.Contains(h)) ?? "matcad-check." + w.WildcardHost[2..]));
        }
        targets.AddRange(plan.Individual.Where(h => !portBound.Contains(h)).Select(h => new ProbeTarget(h, h)));
        return targets;
    }

    /// <summary>Keeps the results of a check: the list, its time, and the result of each certificate of the plan by the name it was asked for
    /// (a target without a result - a host the check did not reach - stays "not checked").</summary>
    internal void RememberCheck(IReadOnlyList<ProbeTarget> targets, IReadOnlyList<CertificateCheck> results, DateTimeOffset? at)
    {
        var byHost = new Dictionary<string, CertificateCheck>(StringComparer.OrdinalIgnoreCase);
        foreach (var result in results) byHost[result.Host] = result;
        var byCertificate = new Dictionary<string, CertificateCheck>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in targets)
            if (byHost.TryGetValue(target.Host, out var result)) byCertificate[target.Certificate] = result;
        _byCertificate = byCertificate;
        Certificates = results;
        CertificatesCheckedAt = at;
    }

    internal async Task CheckCertificatesAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _checking, 1) == 1) return;
        try
        {
            var targets = ProbeTargets(_routes.All(), _store.Providers);
            var hosts = targets.Select(t => t.Host).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var (server, port) = TlsEndpoint();
            var results = new CertificateCheck[hosts.Count];
            using var limit = new SemaphoreSlim(4);
            await Task.WhenAll(hosts.Select(async (host, i) =>
            {
                await limit.WaitAsync(ct);
                try { results[i] = await ProbeAsync(server, port, host, ct); }
                finally { limit.Release(); }
            }));
            RememberCheck(targets, results, DateTimeOffset.Now);
            _log.LogInformation("Checked {Count} certificates at {Server}:{Port}, {Errors} with a problem",
                results.Length, server, port, results.Count(r => r.Error != null));
        }
        finally
        {
            Volatile.Write(ref _checking, 0);
        }
    }

    private (string Server, int Port) TlsEndpoint()
    {
        var configured = _cfg["Matcad:Caddy:TlsAddress"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var at = configured.LastIndexOf(':');
            return at > 0 && int.TryParse(configured[(at + 1)..], out var p) ? (configured[..at], p) : (configured.Trim(), 443);
        }

        return Uri.TryCreate(_caddy.AdminUrl, UriKind.Absolute, out var admin) ? (admin.Host, 443) : ("caddy", 443);
    }

    private static async Task<CertificateCheck> ProbeAsync(string server, int port, string host, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ProbeTimeout);
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(server, port, timeout.Token);
            var errors = SslPolicyErrors.None;
            X509Certificate2? certificate = null;
            await using var tls = new SslStream(tcp.GetStream(), false);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                // Read whatever Caddy shows; judge it below instead of failing the handshake.
                RemoteCertificateValidationCallback = (_, cert, _, policy) =>
                {
                    errors = policy;
                    if (cert != null) certificate = new X509Certificate2(cert);
                    return true;
                }
            }, timeout.Token);

            using (certificate)
            {
                if (certificate == null) return new CertificateCheck(host, null, "No certificate");
                var notAfter = new DateTimeOffset(certificate.NotAfter.ToUniversalTime(), TimeSpan.Zero).ToLocalTime();
                string? error = notAfter <= DateTimeOffset.Now ? "Expired"
                    : errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch) ? "Wrong name"
                    : errors != SslPolicyErrors.None ? "Not trusted"
                    : null;
                return new CertificateCheck(host, notAfter, error);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new CertificateCheck(host, null, "No answer");
        }
        catch (Exception ex) when (ex is SocketException or IOException or System.Security.Authentication.AuthenticationException)
        {
            return new CertificateCheck(host, null, "No TLS answer");
        }
    }

    public override void Dispose()
    {
        _wake.Dispose();
        base.Dispose();
    }
}
