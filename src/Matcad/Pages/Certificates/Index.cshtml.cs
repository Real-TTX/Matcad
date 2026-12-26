using Matcad.Config;
using Matcad.Controls;
using Matcad.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matcad.Pages.Certificates;

/// <summary>
/// The certificates Caddy manages for the active routes, with what the last check saw (<see cref="ProxyMonitor"/>: a TLS handshake with
/// Caddy per certificate, every six hours and on request). Caddy renews on its own a month before the end; the page shows whether it did.
/// </summary>
public class IndexModel : PageModel
{
    /// <summary>Under this many days left a certificate is shown as a warning (Caddy renews at about 30).</summary>
    public const int WarnDays = 14;

    private readonly ConfigStore _store;
    private readonly RouteProvider _routes;
    private readonly ProxyMonitor _monitor;
    private readonly CertificateFailures _failures;
    private readonly CaddyService _caddy;
    private readonly AuditLog _audit;
    public IndexModel(ConfigStore store, RouteProvider routes, ProxyMonitor monitor, CertificateFailures failures, CaddyService caddy, AuditLog audit)
    { _store = store; _routes = routes; _monitor = monitor; _failures = failures; _caddy = caddy; _audit = audit; }

    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    [BindProperty(SupportsGet = true)] public string? State { get; set; }

    /// <summary>One certificate: what it is for, how the last check found it, and why Caddy could not get it the last time it tried
    /// (<see cref="Failure"/>, from Caddy's TLS log; null when nothing failed, or a later success cleared it).</summary>
    public sealed record Row(string Subject, bool Wildcard, IReadOnlyList<string> Covers, CertificateCheck? Check,
        CertificateFailure? Failure = null)
    {
        /// <summary>The name it is known by: the host, or <c>*.domain</c> of a wildcard (whose subjects can include the domain itself).</summary>
        public string Name => Subject.Split(',')[0];
        public int? DaysLeft => Check?.NotAfter is { } end ? (int)Math.Floor((end - DateTimeOffset.Now).TotalDays) : null;
        /// <summary>Why it needs a look, in one sentence (null: it does not).</summary>
        public string? Why => (Failure?.Error ?? Check?.Error) is { } reason ? CertificateText.Short(reason, Wildcard)
            : Tone == "warn" ? $"Expires {Pages.IndexModel.Days(DaysLeft!.Value)}." : null;
        /// <summary>ok, warn, error or unknown (not checked yet). A certificate the check has not seen but Caddy failed to get is an error.</summary>
        public string Tone => Check == null ? (Failure != null ? "error" : "unknown") : Check.Error != null ? "error" : DaysLeft < WarnDays ? "warn" : "ok";
    }

    public List<Row> Rows { get; private set; } = new();
    public List<string> Internal { get; private set; } = new();
    public DateTimeOffset? CheckedAt => _monitor.CertificatesCheckedAt;
    /// <summary>The certificates (all of them, not only the shown ones) that the last check did not include: planned after it ran.</summary>
    public int UncheckedCount { get; private set; }
    /// <summary>A check runs, or was just asked for on this page (the monitor starts it a moment later).</summary>
    public bool Checking => _monitor.CheckingCertificates || _requested;
    private bool _requested;
    /// <summary>Caddy was asked to order the failed certificates again and has not been looked at since.</summary>
    public bool Retrying => _monitor.Retrying;
    /// <summary>A certificate failed (a shown one or not) for a reason another try can solve: not when the authority wants no more tries for now.</summary>
    public bool CanRetry { get; private set; }
    public ToolbarModel Toolbar { get; private set; } = null!;

    public bool IsAdmin => User.IsInRole("Admin");

    private Dictionary<string, RouteConfig> _routeOf = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The id of the route a certificate is for, where its problem is solved: the host's own route or the wildcard route. Null for a route
    /// without an editor (Matcad's own, Docker).</summary>
    public long? RouteOf(Row row) => RouteOf(row.Name);

    /// <summary>The id of the route of a host that a wildcard certificate covers, as above.</summary>
    public long? RouteOf(string host) => _routeOf.TryGetValue(host, out var route) && !route.IsDerived ? route.Id : null;

    /// <summary>The DNS provider that proves a wildcard certificate, or null when its route names none (or one that is gone).</summary>
    public ProviderConfig? ProviderOf(Row row) =>
        _routeOf.TryGetValue(row.Name, out var route) ? _store.Providers.FirstOrDefault(p => p.Id == route.ProviderId) : null;

    /// <summary>Every certificate of the plan with what the last check found for it (null: the check did not include it), as the monitor
    /// keeps it per certificate (<see cref="ProxyMonitor.CheckOf"/>: it knows which name it asked for a wildcard, the apex too). The dashboard
    /// counts the same rows, so the two pages never disagree about what was checked.</summary>
    public static List<Row> RowsOf(CertificatePlanner.CertPlan plan, Func<string, CertificateCheck?> checkOf,
        Func<string, CertificateFailure?>? failureOf = null)
    {
        var all = new List<Row>();
        foreach (var w in plan.Wildcards)
            all.Add(new Row(w.Subjects, true, w.CoveredHosts, checkOf(w.WildcardHost), failureOf?.Invoke(w.Subjects)));
        foreach (var host in plan.Individual)
            all.Add(new Row(host, false, [], checkOf(host), failureOf?.Invoke(host)));
        return all;
    }

    private static bool Retryable(IEnumerable<Row> rows) => rows.Any(r => r.Tone == "error" && !CertificateText.IsRateLimit(r.Failure?.Error));

    public void OnGet()
    {
        _requested = TempData[CheckRequested] as string == "1";
        var routes = _routes.All();
        var plan = CertificatePlanner.Plan(routes, _store.Providers);
        // The active route of a host (a switched-off one of the same name has no certificate).
        _routeOf = routes.Where(r => r.Enabled && !string.IsNullOrWhiteSpace(r.Host)).GroupBy(r => r.Host, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var all = RowsOf(plan, _monitor.CheckOf, _failures.OfCertificate);
        CanRetry = Retryable(all);
        UncheckedCount = all.Count(r => r.Check == null);
        Internal = plan.Internal;

        IEnumerable<Row> shown = all;
        if (!string.IsNullOrWhiteSpace(Q))
            shown = shown.Where(r => r.Subject.Contains(Q, StringComparison.OrdinalIgnoreCase) || r.Covers.Any(h => h.Contains(Q, StringComparison.OrdinalIgnoreCase)));
        if (State is "ok" or "warn" or "error" or "unknown") shown = shown.Where(r => r.Tone == State);
        Rows = shown.OrderBy(r => r.Tone switch { "error" => 0, "warn" => 1, "unknown" => 2, _ => 3 }).ThenBy(r => r.DaysLeft ?? int.MaxValue).ThenBy(r => r.Subject).ToList();

        Toolbar = new ToolbarModel
        {
            Id = "certificates",
            Action = "/Certificates",
            Label = "Certificates",
            Search = Q,
            SearchPlaceholder = "Search certificates",
            SearchField = true,
            Noun = "certificates",
            Total = all.Count,
            Matching = Rows.Count,
            Filters = [new FilterField("state", "Status", [new("error", "Failed"), new("warn", "Expires soon"), new("ok", "Valid"), new("unknown", "Not checked yet")], State)],
        };
    }

    /// <summary>Starts a check. The page that follows shows it as running even before the monitor has picked it up (it starts in the
    /// background), and loads itself again until the check is done (certificates.js).</summary>
    public IActionResult OnPostCheck()
    {
        _monitor.RequestCertificateCheck(); // false: one is running already, which the page shows the same way
        TempData[CheckRequested] = "1";
        return RedirectToPage();
    }

    /// <summary>"Try again": Caddy orders the certificates it does not have anew; the check follows once it had a moment for that.</summary>
    public async Task<IActionResult> OnPostRetryAsync()
    {
        // The page offers it only then; a second press on an old page must not cost a try at the authority.
        if (!Retryable(RowsOf(CertificatePlanner.Plan(_routes.All(), _store.Providers), _monitor.CheckOf, _failures.OfCertificate))) return RedirectToPage();
        if (await _caddy.RetryCertificatesAsync() is not { } push)
        {
            TempData["FlashWarn"] = "Caddy tried again less than a minute ago.";
            return RedirectToPage();
        }
        if (!push.Ok)
        {
            TempData["FlashError"] = push.Failure == CaddyApplyFailure.Unreachable ? $"Caddy could not be reached at {_caddy.AdminUrl}." : $"Caddy did not try again: {push.Reason}";
            return RedirectToPage();
        }
        _audit.Record("Certificates", "tried again", "every certificate Caddy does not have");
        _monitor.CheckAfterRetry();
        return RedirectToPage();
    }

    private const string CheckRequested = "CertificateCheckRequested";
}
