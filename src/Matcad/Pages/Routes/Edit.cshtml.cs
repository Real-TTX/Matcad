using Matcad.Auth;
using Matcad.Config;
using Matcad.Controls;
using Matcad.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matcad.Pages.Routes;

public class EditModel : PageModel
{
    private readonly ConfigStore _store;
    private readonly CaddyService _caddy;
    private readonly RouteProvider _routes;
    private readonly GeoIpDatabase _geo;
    private readonly GeoIpUpdateService _geoUpdate;
    private readonly ProxyMonitor _monitor;
    private readonly CertificateFailures _failures;
    private readonly UpstreamHealthService _health;
    private readonly TargetFailures _targets;
    private readonly RefusalQueries _refusals;
    private readonly RouteTester _tester;
    public EditModel(ConfigStore store, CaddyService caddy, RouteProvider routes, GeoIpDatabase geo, GeoIpUpdateService geoUpdate,
        ProxyMonitor monitor, CertificateFailures failures, UpstreamHealthService health, TargetFailures targets, RefusalQueries refusals, RouteTester tester)
    { _health = health; _targets = targets; _refusals = refusals; _tester = tester; _store = store; _caddy = caddy; _routes = routes; _geo = geo; _geoUpdate = geoUpdate; _monitor = monitor; _failures = failures; }

    [BindProperty(SupportsGet = true)] public long? Id { get; set; }
    /// <summary>Base domain to prefill when adding a subdomain from the Routes list
    /// ("+ Add subdomain"). Only used when creating a new route.</summary>
    [BindProperty(SupportsGet = true)] public string? Sub { get; set; }
    [BindProperty] public string Name { get; set; } = "";
    [BindProperty] public string Host { get; set; } = "";
    /// <summary>"single" or "wildcard" - chosen explicitly when creating a route.</summary>
    [BindProperty] public string RouteType { get; set; } = "single";
    /// <summary>"proxy" (reverse-proxy to an upstream), "redirect" (302/301 to a URL) or "passthrough" (TLS handed on by its server name).</summary>
    [BindProperty] public string Target { get; set; } = "proxy";
    [BindProperty] public string? Upstream { get; set; }
    /// <summary>Passthrough: where TLS for the names below the zone goes (host:port), and where their plain HTTP goes (optional).</summary>
    [BindProperty] public string? PassthroughUpstream { get; set; }
    [BindProperty] public string? PassthroughHttpUpstream { get; set; }
    /// <summary>Passthrough: also take every name no other route serves (on 443 and 80).</summary>
    [BindProperty] public bool PassthroughCatchAll { get; set; }
    [BindProperty] public bool InsecureSkipVerify { get; set; }
    // --- Several upstreams: one more per line, the policy, and the active health check (an empty path = none).
    [BindProperty] public string? ExtraUpstreamsText { get; set; }
    [BindProperty] public string LoadBalancing { get; set; } = RouteBalancing.RoundRobin;
    [BindProperty] public string? HealthPath { get; set; }
    [BindProperty] public int HealthIntervalSeconds { get; set; } = 30;
    [BindProperty] public string? HealthStatus { get; set; } = "2xx";
    [BindProperty] public bool AllowEmbedding { get; set; }
    [BindProperty] public string? FallbackUrl { get; set; }
    /// <summary>301, 302, 307 or 308.</summary>
    [BindProperty] public int RedirectCode { get; set; } = 302;
    [BindProperty] public bool RedirectKeepPath { get; set; }
    [BindProperty] public bool Hsts { get; set; }
    [BindProperty] public bool Compress { get; set; }
    [BindProperty] public bool BlockExploits { get; set; }
    /// <summary>The switch "Log the requests of this route" (the stored <see cref="RouteConfig.NoLog"/> turned round). A form without it logs.</summary>
    [BindProperty] public bool LogRequests { get; set; } = true;
    [BindProperty] public long? AuthenticationId { get; set; }
    [BindProperty] public long? ProviderId { get; set; }
    [BindProperty] public string? AcmeEmail { get; set; }
    [BindProperty] public bool Enabled { get; set; } = true;

    // --- Guards and upstream. The values of the headers are secrets: they are never sent back to the page. A value left empty
    // --- on the form keeps the saved one (the header is found by its name), as an empty password does on a user.
    [BindProperty] public string? UpstreamHost { get; set; }
    [BindProperty] public List<string> HeaderNames { get; set; } = new();
    [BindProperty] public List<string> HeaderValues { get; set; } = new();
    [BindProperty] public string? RequireName { get; set; }
    [BindProperty] public string? RequireValue { get; set; }
    /// <summary>One address or range per line.</summary>
    [BindProperty] public string? AllowedIpsText { get; set; }
    [BindProperty] public string? BlockedIpsText { get; set; }
    /// <summary>The country rule: "default" (the one of the settings), "off", "allow" or "block", the codes as typed (DE AT CH), and
    /// whether private networks always pass.</summary>
    [BindProperty] public string? RegionMode { get; set; } = "default";
    [BindProperty] public string? RegionCountriesText { get; set; }
    [BindProperty] public bool RegionAllowPrivate { get; set; } = true;
    /// <summary>The default rule of the settings in words, for the "Default" choice.</summary>
    public string DefaultRegionText { get; private set; } = "";

    // --- Headers of the answer (not secrets: every visitor gets them, so they are shown again). Three parallel lists, one entry per row.
    [BindProperty] public List<string> ResponseNames { get; set; } = new();
    [BindProperty] public List<string> ResponseValues { get; set; } = new();
    /// <summary>"set" or "remove" per row.</summary>
    [BindProperty] public List<string> ResponseActions { get; set; } = new();
    public List<ResponseHeader> ResponseRows { get; private set; } = new();

    // --- Custom locations: three parallel lists, one entry per row. Kind: "proxy", "proxy-strip" or a redirect code ("301" ... "308").
    [BindProperty] public List<string> LocationPaths { get; set; } = new();
    [BindProperty] public List<string> LocationKinds { get; set; } = new();
    [BindProperty] public List<string> LocationTargets { get; set; } = new();
    public record LocationRow(string Path, string Kind, string Target);
    public static readonly (string Value, string Text)[] LocationKindOptions =
    [
        ("proxy", "Proxy"), ("proxy-strip", "Proxy, strip the path"),
        ("302", "Redirect 302"), ("301", "Redirect 301"), ("307", "Redirect 307"), ("308", "Redirect 308"),
    ];
    public List<LocationRow> LocationRows { get; private set; } = new();

    /// <summary>A row of the upstream headers on the page: the name, and whether a value is saved for it.</summary>
    public record HeaderRow(string Name, bool ValueSet);

    public List<HeaderRow> HeaderRows { get; private set; } = new();
    /// <summary>Whether the required header has a saved value (the field then says "set" instead of staying blank).</summary>
    public bool RequireSet { get; private set; }

    // --- The folded blocks: what is rarely set is folded away unless something in it is set or refused, and its summary says what is set.
    // --- (route-edit.js writes the same words while the form is edited.)
    private bool Refused(params string[] fields) => fields.Any(f => ErrorFor(f) != null);
    private static string Counted(int n, string one, string many) => $"{n} {(n == 1 ? one : many)}";

    public bool BalancingOpen => !string.IsNullOrWhiteSpace(ExtraUpstreamsText) || !string.IsNullOrWhiteSpace(HealthPath)
        || Refused(nameof(ExtraUpstreamsText), nameof(LoadBalancing), nameof(HealthPath), nameof(HealthIntervalSeconds), nameof(HealthStatus));
    public string BalancingState
    {
        get
        {
            var set = new List<string>();
            if (SplitLines(ExtraUpstreamsText).Length is > 0 and var more) set.Add($"{more} more");
            if (!string.IsNullOrWhiteSpace(HealthPath)) set.Add(HealthPath.Trim());
            return set.Count > 0 ? string.Join(", ", set) : "None";
        }
    }

    /// <summary>Also open while the default is a rule that lacks its database: the block has the way to load it.</summary>
    public bool RegionOpen => RegionMode is RegionModes.Off or RegionModes.Allow or RegionModes.Block || (DefaultHasRegion && GeoIpMissing)
        || Refused(nameof(RegionMode), nameof(RegionCountriesText));
    public string RegionState => RegionMode switch
    {
        RegionModes.Off => "No rule",
        RegionModes.Allow => ChosenCountries,
        RegionModes.Block => "All but " + ChosenCountries,
        _ => "Default",
    };
    private string ChosenCountries => string.IsNullOrWhiteSpace(RegionCountriesText) ? "none" : RegionCountriesText.Trim();

    public bool IpsOpen => AddressCount > 0 || Refused(nameof(AllowedIpsText), nameof(BlockedIpsText));
    public string IpsState => AddressCount > 0 ? Counted(AddressCount, "address", "addresses") : "None";
    private int AddressCount => SplitLines(AllowedIpsText).Length + SplitLines(BlockedIpsText).Length;

    public bool RequireOpen => !string.IsNullOrWhiteSpace(RequireName) || Refused(nameof(RequireName), nameof(RequireValue));
    public string RequireState => string.IsNullOrWhiteSpace(RequireName) ? "None" : RequireName.Trim();

    /// <summary>"Skip TLS verification" is only asked where TLS is spoken to a service (one of the addresses is https://), or while it is on.</summary>
    public bool AsksSkipVerify => InsecureSkipVerify || SplitLines(ExtraUpstreamsText).Append(Upstream)
        .Concat(LocationRows.Where(l => l.Kind.StartsWith("proxy", StringComparison.Ordinal)).Select(l => l.Target))
        .Any(u => u?.TrimStart().StartsWith("https://", StringComparison.OrdinalIgnoreCase) == true);

    /// <summary>Whether the default country rule of the settings is a rule (then "Default" needs the GeoIP database too).</summary>
    public bool DefaultHasRegion { get; private set; }
    /// <summary>The GeoIP database is not there (or Caddy refused it): a route with a country rule answers 503.</summary>
    public bool GeoIpMissing => _geo.CaddyPath == null;

    public bool IsNew => Id is null or 0;

    /// <summary>The route as it is saved (null for a new one): what the page says about it does not follow what a refused form had in its fields.</summary>
    private RouteConfig? _stored;
    /// <summary>The name of the page: the host, or the port of a port-bound route.</summary>
    public string Heading => _stored switch
    {
        null => "New route",
        { ListenPort: > 0 and var port } => $":{port}",
        _ => _stored.Host,
    };
    public ManagedByModel Managed => new(_stored?.ManagedBy, "route");
    /// <summary>Why the saved route answers 503, or null.</summary>
    public ClosedReason? Closed { get; private set; }
    /// <summary>The certificate of the saved route when it failed or expires soon (as the routes list marks it), or null.</summary>
    public Certificates.IndexModel.Row? CertificateProblem { get; private set; }
    /// <summary>The address of the site; null for a route that has none of its own (a wildcard, a passthrough zone, a port of an unknown machine).</summary>
    public string? OpenUrl => _stored is null ? null
        : _stored.ListenPort > 0 ? RouteBindings.PublicUrlOf(_stored)
        : IsOneHost(_stored) ? $"https://{_stored.Host}" : null;
    /// <summary>The requests of the host (of a wildcard: of the names it takes) in the statistics.</summary>
    public string? RequestsUrl => _stored is null ? null : RouteUi.RequestsUrl(_stored);
    /// <summary>What the audit log knows about the route (an administrator's page).</summary>
    public string? ChangesUrl => _stored is null || !User.IsAdmin() ? null : "/Settings/Audit?kind=Route&subject=" + Uri.EscapeDataString(ConfigStore.SubjectOf(_stored));
    /// <summary>The last request of the saved route got a 502 or 504, or null.</summary>
    public TargetFailure? Failure { get; private set; }
    /// <summary>Why, as far as it is known.</summary>
    public string FailureText => Failure is null || _stored is null ? "" : RouteUi.FailureText(_stored, Failure, _health.For(_stored));
    /// <summary>How many requests to the host its rules (or the default) refused in the last 7 days.</summary>
    public int Blocked { get; private set; }
    public string BlockedUrl => $"/Blocked?host={Uri.EscapeDataString(_stored?.Host ?? "")}&range=7d";
    /// <summary>What the switch does to the saved route: another route may answer for its host.</summary>
    public string OffHint { get; private set; } = "Off: Caddy does not serve the host; the route stays saved.";
    /// <summary>The question before the route is deleted: who answers for its host then and what still leads there.</summary>
    public string DeleteQuestion { get; private set; } = "";
    /// <summary>The result of a "Test connection" (null: none was run).</summary>
    public IReadOnlyList<RouteCheck>? Checks { get; private set; }
    private static bool IsOneHost(RouteConfig r) => r is { Wildcard: false, IsPassthrough: false, ListenPort: not > 0 } && !string.IsNullOrWhiteSpace(r.Host);
    /// <summary>The message of a refused save (also at its field and in <see cref="Problems"/>).</summary>
    public string? Error { get; private set; }

    /// <summary>A refused save: the field (a bound property, "" for the form as a whole), the id of the control the summary links to, the message.</summary>
    public sealed record Problem(string Field, string? Anchor, string Message);
    /// <summary>The errors of a refused save, for the summary at the top of the form (FORM-03).</summary>
    public List<Problem> Problems { get; } = new();
    /// <summary>The row of an editable table that an error is about (its index on the page), or -1.</summary>
    public int ProblemRow(string field) => Problems.FirstOrDefault(p => p.Field == field)?.Anchor is { } a && a.StartsWith(field + "_", StringComparison.Ordinal)
        && int.TryParse(a[(field.Length + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var i) ? i : -1;
    /// <summary>The error of a field, for the fields that are not a <c>mat-field</c> of their own (the tables).</summary>
    public string? ErrorFor(string field) => ModelState.TryGetValue(field, out var entry) && entry.Errors.Count > 0 ? entry.Errors[0].ErrorMessage : null;
    /// <summary>How many errors of a refused save are in a section of the page (its id), for the mark in the index.</summary>
    public int ProblemsIn(string section) => Problems.Count(p => SectionOf(p.Field) == section);

    /// <summary>The section of the page (the id of its card) that holds a field.</summary>
    public static string? SectionOf(string field) => field switch
    {
        nameof(Host) or nameof(Name) or nameof(RouteType) or nameof(ProviderId) or nameof(AcmeEmail) or nameof(Enabled) => "route-host",
        nameof(Target) or nameof(Upstream) or nameof(InsecureSkipVerify) or nameof(FallbackUrl) or nameof(RedirectCode) or nameof(RedirectKeepPath)
            or nameof(PassthroughUpstream) or nameof(PassthroughHttpUpstream) or nameof(PassthroughCatchAll) => "route-target",
        nameof(ExtraUpstreamsText) or nameof(LoadBalancing) or nameof(HealthPath) or nameof(HealthIntervalSeconds) or nameof(HealthStatus)
            or nameof(UpstreamHost) or nameof(HeaderNames) => "route-upstream",
        nameof(LocationPaths) => "route-paths",
        nameof(AuthenticationId) or nameof(RegionMode) or nameof(RegionCountriesText) or nameof(AllowedIpsText) or nameof(BlockedIpsText)
            or nameof(RequireName) or nameof(RequireValue) or nameof(BlockExploits) => "route-access",
        nameof(ResponseNames) or nameof(Hsts) or nameof(Compress) or nameof(AllowEmbedding) => "route-response",
        nameof(LogRequests) => "route-logging",
        _ => null,
    };
    /// <summary>The port of a port-bound route. Those are managed through the API; here they can only be deleted.</summary>
    public int? PortBinding { get; private set; }

    public List<(string Value, string Text)> AuthOptions { get; private set; } = new();
    public List<(string Value, string Text)> ProviderOptions { get; private set; } = new();
    /// <summary>Whether there is a provider to choose (the first option is "Choose a provider").</summary>
    public bool HasProviders => ProviderOptions.Count > 1;
    /// <summary>Existing route hosts offered as redirect targets (as full URLs).</summary>
    public List<string> RedirectTargets { get; private set; } = new();

    /// <summary>Enabled wildcard parent domains (e.g. "example.com" for *.example.com),
    /// used by the form to say where the certificate of a single host comes from.</summary>
    public List<string> WildcardParents { get; private set; } = new();
    public string WildcardParentsJson => System.Text.Json.JsonSerializer.Serialize(WildcardParents);

    /// <summary>What the page says about the saved route from the log, whichever handler shows it (also after a refused save or a test).</summary>
    public override async Task OnPageHandlerExecutionAsync(PageHandlerExecutingContext context, PageHandlerExecutionDelegate next)
    {
        var done = await next();
        if (done.Result is not PageResult || _stored is not { } route) return;
        if (route.Enabled && Closed is null)
            Failure = (await _targets.NowAsync(_routes.All(), HttpContext.RequestAborted)).GetValueOrDefault(route);
        if (IsOneHost(route)) Blocked = await _refusals.CountOfWeekAsync(host: route.Host, ct: HttpContext.RequestAborted);
    }

    public IActionResult OnGet()
    {
        if (!IsNew)
        {
            var r = _store.Routes.FirstOrDefault(x => x.Id == Id);
            if (r == null) return Gone();
            Name = r.Name; Host = r.Host;
            PortBinding = r.ListenPort > 0 ? r.ListenPort : null;
            RouteType = r.Wildcard ? "wildcard" : "single";
            ExtraUpstreamsText = string.Join('\n', r.ExtraUpstreams); LoadBalancing = r.LoadBalancing; HealthPath = r.HealthPath;
            HealthIntervalSeconds = r.HealthIntervalSeconds; HealthStatus = RouteBalancing.FormatStatus(r.HealthStatus);
            Upstream = r.Upstream; InsecureSkipVerify = r.InsecureSkipVerify; AllowEmbedding = r.AllowEmbedding;
            FallbackUrl = r.FallbackUrl; RedirectCode = r.RedirectStatus; RedirectKeepPath = r.RedirectKeepPath;
            Hsts = r.Hsts; Compress = r.Compress; BlockExploits = r.BlockExploits; LogRequests = !r.NoLog;
            BlockedIpsText = string.Join('\n', r.BlockedIps);
            RegionMode = RouteGuards.InheritsRegion(r) ? "default" : r.Region!.Mode;
            // The codes as the picker of the page holds them (joined by its separator); SplitCountries reads that as well as spaces.
            RegionCountriesText = string.Join(", ", r.Region?.Countries ?? []);
            RegionAllowPrivate = r.Region?.AllowPrivate ?? true;
            // A route with a redirect target and no upstream is a redirect.
            Target = string.IsNullOrWhiteSpace(r.Upstream) && !string.IsNullOrWhiteSpace(r.FallbackUrl)
                ? "redirect" : "proxy";
            AuthenticationId = r.AuthenticationId; ProviderId = r.ProviderId; Enabled = r.Enabled;
            AcmeEmail = r.AcmeEmail;
            UpstreamHost = r.UpstreamHost;
            HeaderRows = r.UpstreamHeaders.Select(h => new HeaderRow(h.Name, ValueSet: true)).ToList();
            RequireName = r.RequireHeader?.Name; RequireSet = r.RequireHeader != null;
            AllowedIpsText = string.Join('\n', r.AllowedIps);
            ResponseRows = r.ResponseHeaders.Select(h => new ResponseHeader { Name = h.Name, Value = h.Value, Remove = h.Remove }).ToList();
            LocationRows = r.Locations.Select(l => new LocationRow(l.Path,
                l.Upstream != null ? (l.StripPath ? "proxy-strip" : "proxy") : l.RedirectCode.ToString(System.Globalization.CultureInfo.InvariantCulture),
                l.Upstream ?? l.RedirectUrl ?? "")).ToList();
            if (r.IsPassthrough)
            {
                Target = RouteEditor.PassthroughTarget;
                PassthroughUpstream = r.PassthroughUpstream; PassthroughHttpUpstream = r.Upstream; Upstream = null;
                PassthroughCatchAll = r.PassthroughCatchAll;
            }
        }
        else if (!string.IsNullOrWhiteSpace(Sub))
        {
            // Prefill ".<base>" so the user just types the subdomain label in front.
            Host = "." + Sub.Trim().TrimStart('.');
        }
        else if (RequestedHost(Request.Query["host"]) is { } wanted)
        {
            // A host that was asked for and has no route yet (a link of the statistics); one that has got its route meanwhile leads there.
            if (_store.Routes.FirstOrDefault(r => r.ListenPort is not > 0 && wanted.Equals(r.Host, StringComparison.OrdinalIgnoreCase)) is { } known)
                return RedirectToPage(new { id = known.Id });
            Host = wanted;
            if (wanted.StartsWith("*.", StringComparison.Ordinal)) RouteType = "wildcard";
        }
        BuildOptions();
        return Page();
    }

    /// <summary>The host of a link to a new route as the form takes it (no port, lower case), or null when it cannot be one.</summary>
    private static string? RequestedHost(string? text)
    {
        var host = RouteLookup.WithoutPort((text ?? "").Trim()).ToLowerInvariant();
        return host.Length is > 0 and <= 253 && RouteEditor.IsHostName(host.StartsWith("*.", StringComparison.Ordinal) ? host[2..] : host) ? host : null;
    }

    /// <summary>Tests the target and the host of the form as they were typed, and saves nothing. The values of the headers have to be typed again
    /// (as after a refused save); they are not part of the test.</summary>
    public async Task<IActionResult> OnPostTestAsync()
    {
        var existing = IsNew ? null : _store.Routes.FirstOrDefault(x => x.Id == Id);
        if (!IsNew && existing == null) return Gone();
        if (existing?.ListenPort > 0) return Fail("Port bindings are managed through the API. Here they can only be deleted.", existing.ListenPort);

        var passthrough = Target == RouteEditor.PassthroughTarget;
        // Hidden fields of another target are posted too: only what this target uses is asked.
        static List<string> Filled(IEnumerable<string?> list) => list.Select(u => u?.Trim() ?? "").Where(u => u.Length > 0).ToList();
        var upstreams = Filled(passthrough ? [PassthroughHttpUpstream] : Target == "redirect" ? [] : SplitLines(ExtraUpstreamsText).Prepend(Upstream));
        var paths = passthrough ? [] : Filled(PostedLocationRows().Where(l => l.Kind.StartsWith("proxy", StringComparison.Ordinal)).Select(l => l.Target));
        var host = passthrough || RouteType == "wildcard" || Host?.Contains('*') == true ? null : Host;
        // No more than a route can have: the test is no way to scan a network.
        Checks = upstreams.Count > RouteBalancing.MaxUpstreams ? [new RouteCheck(RouteCheckResult.Failed, $"Upstreams: at most {RouteBalancing.MaxUpstreams}.")]
            : paths.Count > RouteLocations.MaxLocations ? [new RouteCheck(RouteCheckResult.Failed, $"Locations: at most {RouteLocations.MaxLocations}.")]
            : await _tester.RunAsync(new RouteTest(host, upstreams, InsecureSkipVerify, passthrough || Target == "redirect" ? null : UpstreamHost,
                passthrough ? PassthroughUpstream : null, paths), _caddy.AdminPorts, HttpContext.RequestAborted);
        if (Checks.Count == 0) Checks = [new RouteCheck(RouteCheckResult.Warning, "Enter a host or a target first.")];
        // The script of the page keeps the form as it is and takes only the result. Without it the page comes back, and a secret never does.
        if (Request.Headers.XRequestedWith != "fetch" && (!string.IsNullOrEmpty(RequireValue) || HeaderValues.Any(v => !string.IsNullOrEmpty(v))))
            Checks = [.. Checks, new RouteCheck(RouteCheckResult.Warning, "Type the new header values again before you save.")];

        ShowPosted();
        ModelState.Clear();
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var existing = IsNew ? null : _store.Routes.FirstOrDefault(x => x.Id == Id);
        if (!IsNew && existing == null) return Gone();
        if (existing?.ListenPort > 0) return Fail("Port bindings are managed through the API. Here they can only be deleted.", existing.ListenPort);
        if (!User.IsAdmin() && IsMatcadHost(existing?.Host)) return Fail(MatcadHostRefused);

        // Work on a copy: a rejected form must not leave half-applied changes in the stored route.
        // A route that another tool (Mattiverse) writes keeps its mark when it is edited by hand, and so does the route of a binding (web.route).
        var route = new RouteConfig { Id = existing?.Id ?? 0, ManagedBy = existing?.ManagedBy, Binding = existing?.Binding };
        var passthrough = Target == RouteEditor.PassthroughTarget;
        // The switch of the Logging section holds for the plain-HTTP side of a passthrough route (Caddy never sees its HTTPS).
        if (passthrough) { route.NoLog = !LogRequests; return await SavePassthroughAsync(route); }
        var (access, accessError) = ReadAccess(existing);
        if (accessError != null) return Fail(accessError);
        var healthStatus = RouteBalancing.ParseStatus(HealthStatus);
        if (healthStatus is null && !string.IsNullOrWhiteSpace(HealthPath) && Target != "redirect")
            return Fail("Health check: the expected status must be a code like 200 or a class like 2xx.");
        var balancing = new RouteBalancingForm(
            SplitLines(ExtraUpstreamsText), LoadBalancing, HealthPath, HealthIntervalSeconds, healthStatus ?? 2);
        var (locations, locationError) = ReadLocations();
        if (locationError != null) return Fail(locationError);
        if (!RouteEditor.TrySplitRedirectCode(RedirectCode, out var permanent, out var keepMethod) && Target == "redirect")
            return Fail("The redirect code must be 301, 302, 307 or 308.");
        var form = new RouteForm(Host, RouteType == "wildcard", Target == "redirect", Upstream, InsecureSkipVerify,
            FallbackUrl, permanent, AuthenticationId, ProviderId, AcmeEmail, Enabled, Name, AllowEmbedding, ListenPort: null,
            // What is said to the upstream belongs to a reverse proxy; the fields are still on the page when the type is switched to a redirect.
            UpstreamHost: Target == "redirect" ? null : UpstreamHost, UpstreamHeaders: Target == "redirect" ? null : access.UpstreamHeaders,
            RequireHeader: access.RequireHeader, AllowedIps: RouteGuards.SplitIps(AllowedIpsText),
            Options: new RouteExtras(RedirectKeepPath, Hsts, Compress, BlockExploits, RouteGuards.SplitIps(BlockedIpsText), keepMethod, ReadResponseHeaders(), locations, balancing,
                NoLog: !LogRequests,
                Region: new RegionPolicy { Mode = RegionMode ?? "default", Countries = RouteGuards.SplitCountries(RegionCountriesText), AllowPrivate = RegionAllowPrivate }));
        var error = RouteEditor.Apply(form, route, _caddy.AdminPorts);
        if (error != null) return Fail(error);
        if (!User.IsAdmin() && IsMatcadHost(route.Host)) return Fail(MatcadHostRefused);
        var before = _routes.All();
        if (!_store.TryUpsertRoute(route, User.GetUserId(), updateSameTarget: false))
            return Fail($"A route for '{route.Host}' already exists.");

        var warnings = new List<string>();
        if (FormerHostText(existing, route, before) is { } former) warnings.Add(former);

        // Matcad forward-auth needs a reachable login portal, otherwise the login
        // page can't load for the protected host.
        if (route.AuthenticationId is > 0)
        {
            var a = _store.Authentications.FirstOrDefault(x => x.Id == route.AuthenticationId);
            if (a?.Type == AuthType.Matcad && string.IsNullOrWhiteSpace(_store.Settings.EffectivePortalUrl()))
                warnings.Add("This route uses Matcad authentication but no login portal is configured - " +
                    "set 'Matcad host' (or a portal URL) under Settings, otherwise the login page won't load.");
        }

        // A country rule needs the GeoIP database; without it the route answers 503 (fail closed): say so, and fetch it now.
        if (RouteGuards.EffectiveRegion(route, _store.Settings) != null && _geo.CaddyPath == null)
        {
            _geoUpdate.RequestCheck();
            warnings.Add(_geoUpdate.DownloadsEnabled
                ? "The country rule needs the GeoIP database, which is not loaded yet: the route answers 503 until it is. The download has started (Settings -> Region)."
                : "The country rule needs the GeoIP database, which is not loaded: the route answers 503 until it is. Downloads are off, see Settings -> Region.");
        }

        if (warnings.Count > 0) TempData["FlashWarn"] = string.Join(" ", warnings);

        await ApplyAndFlash($"Route {route.Host} saved");
        return RedirectToPage("Index");
    }

    /// <summary>A passthrough route: host, the two upstreams and the switch. Caddy never sees its requests on HTTPS, so the rest of the form
    /// (authentication, guards, headers, locations, options; hidden for this target) is left out.</summary>
    private async Task<IActionResult> SavePassthroughAsync(RouteConfig route)
    {
        if (string.IsNullOrWhiteSpace(PassthroughUpstream)) return Fail("Please enter the TLS upstream (host:port).");
        var form = new RouteForm(Host, false, false, PassthroughHttpUpstream, false, null, false, null, null, null, Enabled, Name, false, ListenPort: null,
            PassthroughUpstream: PassthroughUpstream, PassthroughCatchAll: PassthroughCatchAll);
        if (PassthroughCatchAll && _store.Routes.Any(r => r.PassthroughCatchAll && r.IsPassthrough && r.Id != route.Id))
            return Fail("Another passthrough route already takes the names no route serves.");
        var error = RouteEditor.Apply(form, route, _caddy.AdminPorts);
        if (error != null) return Fail(error);
        var before = _routes.All();
        if (!_store.TryUpsertRoute(route, User.GetUserId(), updateSameTarget: false))
            return Fail($"A route for '{route.Host}' already exists.");
        if (FormerHostText(before.FirstOrDefault(r => r.Id != 0 && r.Id == route.Id), route, before) is { } former) TempData["FlashWarn"] = former;
        await ApplyAndFlash($"Route {route.Host} saved");
        return RedirectToPage("Index");
    }

    // A manual route of Matcad's own host wins over the system route: whoever sets one up decides what the administrators' sign-in page is.
    private const string MatcadHostRefused = "Only an administrator can set up a route for Matcad's own host.";

    private bool IsMatcadHost(string? host) =>
        !string.IsNullOrWhiteSpace(host) && string.Equals(host.Trim(), _store.Settings.MatcadHost?.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>What a save that gave an active route another host means for the old one: who answers it now and what still leads there. Null when the
    /// host stayed (or nobody could reach it).</summary>
    private string? FormerHostText(RouteConfig? old, RouteConfig saved, IReadOnlyList<RouteConfig> before)
    {
        if (old is not { Enabled: true } || string.IsNullOrWhiteSpace(old.Host) || old.Host.Equals(saved.Host, StringComparison.OrdinalIgnoreCase)) return null;
        // The old host as a route of its own that is gone: the saved one may be the wildcard that takes it now.
        var gone = new RouteConfig { Host = old.Host, AuthenticationId = old.AuthenticationId };
        var text = RouteAfter.AnswerText(gone, _routes.All()) is { } answer ? $"{old.Host} is not a route any more: {answer}." : $"{old.Host} is no longer served.";
        return RouteAfter.PointingText(RouteAfter.PointingTo(old, before, _store.Settings), still: true) is { } pointing ? $"{text} {pointing}." : text;
    }

    /// <summary>The form as it was posted (without the values of the headers), and everything around it.</summary>
    private void ShowPosted()
    {
        ShowPostedAccess();
        ResponseRows = ReadResponseHeaders();
        LocationRows = PostedLocationRows();
        BuildOptions();
    }

    /// <summary>Shows the form again with what was typed and the message at its field (and in the summary at the top).</summary>
    private IActionResult Fail(string message, int? portBinding = null)
    {
        Error = message;
        PortBinding = portBinding;
        ShowPosted();
        var field = portBinding is null ? RouteFormErrors.FieldOf(message) : "";
        // Only the error of this page: the binder's own notes (the implicit "field is required" of an empty optional text such as Name) are no
        // error here - every real check comes back as a message of RouteEditor or RouteGuards.
        ModelState.Clear();
        ModelState.AddModelError(field, message);
        Problems.Add(new Problem(field, AnchorOf(field, message), message));
        return Page();
    }

    /// <summary>The id of the control the summary links to: the field itself, the first input of the row of a table that the message names,
    /// or the button the picker draws for its hidden input.</summary>
    private string? AnchorOf(string field, string message)
    {
        int Row(IEnumerable<string> names)
        {
            var quoted = RouteFormErrors.QuotedName(message);
            var index = quoted == null ? -1 : names.ToList().FindIndex(n => n.Equals(quoted, StringComparison.OrdinalIgnoreCase));
            return Math.Max(index, 0);
        }

        return field switch
        {
            "" => null,
            nameof(HeaderNames) => HeaderRows.Count > 0 ? $"{field}_{Row(HeaderRows.Select(h => h.Name))}" : "add-upstream-header",
            nameof(ResponseNames) => ResponseRows.Count > 0 ? $"{field}_{Row(ResponseRows.Select(h => h.Name))}" : "add-response-header",
            nameof(LocationPaths) => LocationRows.Count > 0 ? $"{field}_{Row(LocationRows.Select(l => l.Path))}" : "add-location",
            nameof(ProviderId) when !HasProviders => "route-type-wildcard",
            nameof(RegionCountriesText) => field + "-trigger",
            nameof(RegionMode) => "region-mode-" + (RegionMode is "off" or "allow" or "block" ? RegionMode : "default"),
            _ => field,
        };
    }

    /// <summary>The header rows and the required header the form posted. A row without a value keeps the saved one (matched by name);
    /// an entirely empty row is dropped, and so is the required header when its name is empty (that is how it is removed).</summary>
    private (PostedAccess Access, string? Error) ReadAccess(RouteConfig? existing)
    {
        var headers = new List<HeaderPair>();
        for (var i = 0; i < HeaderNames.Count; i++)
        {
            var name = HeaderNames[i]?.Trim() ?? "";
            var value = i < HeaderValues.Count ? HeaderValues[i] ?? "" : "";
            if (name.Length == 0 && value.Length == 0) continue;
            headers.Add(new HeaderPair { Name = name, Value = value });
        }
        var keep = RouteGuards.KeepStoredValues(headers.Where(h => h.Name.Length > 0), existing?.UpstreamHeaders, "Upstream header");
        if (keep != null) return (new PostedAccess(headers, null), keep);

        HeaderPair? require = null;
        var requireName = RequireName?.Trim() ?? "";
        if (requireName.Length > 0 || !string.IsNullOrEmpty(RequireValue))
        {
            require = new HeaderPair { Name = requireName, Value = RequireValue ?? "" };
            // Without a value the saved one stays, if the header is the one that is saved. (A value without a name is left for Apply to refuse.)
            var kept = requireName.Length == 0 ? null
                : RouteGuards.KeepStoredValues([require], existing?.RequireHeader is { } saved ? new[] { saved } : null, "Required header");
            if (kept != null) return (new PostedAccess(headers, require), kept);
        }
        return (new PostedAccess(headers, require), null);
    }

    /// <summary>One entry per line, blank lines dropped.</summary>
    private static string[] SplitLines(string? text) =>
        (text ?? "").Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>The location rows as posted (an entirely empty row is dropped).</summary>
    private List<LocationRow> PostedLocationRows()
    {
        var rows = new List<LocationRow>();
        for (var i = 0; i < LocationPaths.Count; i++)
        {
            var path = LocationPaths[i]?.Trim() ?? "";
            var kind = i < LocationKinds.Count ? LocationKinds[i] ?? "proxy" : "proxy";
            var target = i < LocationTargets.Count ? LocationTargets[i]?.Trim() ?? "" : "";
            if (path.Length == 0 && target.Length == 0) continue;
            rows.Add(new LocationRow(path, kind, target));
        }
        return rows;
    }

    /// <summary>The posted rows as locations; the kind says whether the target is an upstream (stripped or not) or a redirect with its code.</summary>
    private (List<RouteLocation> Locations, string? Error) ReadLocations()
    {
        var locations = new List<RouteLocation>();
        foreach (var row in PostedLocationRows())
        {
            if (row.Kind is "proxy" or "proxy-strip")
                locations.Add(new RouteLocation { Path = row.Path, Upstream = row.Target, StripPath = row.Kind == "proxy-strip" });
            else if (int.TryParse(row.Kind, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var code))
                locations.Add(new RouteLocation { Path = row.Path, RedirectUrl = row.Target, RedirectCode = code });
            else
                return (locations, $"Location '{row.Path}': choose what happens to its requests.");
        }
        return (locations, null);
    }

    /// <summary>The rows of the response headers the form posted; an entirely empty row is dropped, a removed header has no value.</summary>
    private List<ResponseHeader> ReadResponseHeaders()
    {
        var rows = new List<ResponseHeader>();
        for (var i = 0; i < ResponseNames.Count; i++)
        {
            var name = ResponseNames[i]?.Trim() ?? "";
            var remove = i < ResponseActions.Count && ResponseActions[i] == "remove";
            var value = remove || i >= ResponseValues.Count ? "" : ResponseValues[i] ?? "";
            if (name.Length == 0 && value.Length == 0) continue;
            rows.Add(new ResponseHeader { Name = name, Value = value, Remove = remove });
        }
        return rows;
    }

    private record PostedAccess(List<HeaderPair> UpstreamHeaders, HeaderPair? RequireHeader);

    /// <summary>Shows the rows the user had after a refused save. The values are not sent back: a header whose name is saved
    /// shows "set" (and stays as it is when the value is left empty), a new one has to be typed again.</summary>
    private void ShowPostedAccess()
    {
        var existing = IsNew ? null : _store.Routes.FirstOrDefault(x => x.Id == Id);
        HeaderRows = HeaderNames.Select((n, i) => (Name: n?.Trim() ?? "", Value: i < HeaderValues.Count ? HeaderValues[i] : null))
            .Where(r => r.Name.Length > 0 || !string.IsNullOrEmpty(r.Value))
            .Select(r => new HeaderRow(r.Name, existing?.UpstreamHeaders.Any(h => h.Name.Equals(r.Name, StringComparison.OrdinalIgnoreCase)) == true))
            .ToList();
        RequireSet = existing?.RequireHeader is { } h && h.Name.Equals(RequireName?.Trim(), StringComparison.OrdinalIgnoreCase);
        HeaderValues = new();
        RequireValue = null;
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        if (Id is > 0)
        {
            var route = _store.Routes.FirstOrDefault(x => x.Id == Id);
            if (route == null) return Gone();
            _store.DeleteRoute(Id.Value);
            await ApplyAndFlash(route.ListenPort > 0 ? $"Port binding :{route.ListenPort} deleted" : $"Route {route.Host} deleted");
        }
        return RedirectToPage("Index");
    }

    private IActionResult Gone()
    {
        TempData["FlashError"] = "This route no longer exists.";
        return RedirectToPage("Index");
    }

    private async Task ApplyAndFlash(string success)
    {
        var (ok, error) = await _caddy.ApplyAsync();
        if (ok) TempData["Flash"] = success + ".";
        else TempData["FlashError"] = $"{success}, but Caddy did not take the configuration: {error}";
    }

    private void BuildOptions()
    {
        _stored = IsNew ? null : _store.Routes.FirstOrDefault(x => x.Id == Id);
        Closed = _stored is null ? null : FailClosed.For(_store, _geo).Of(_stored);
        var all = _routes.All();
        CertificateProblem = _stored is null ? null : new RouteCertificates(all, _store.Providers, _monitor, _failures).ProblemOf(_stored);
        if (_stored is { ListenPort: not > 0 } route)
        {
            // Switched off, the route still keeps its host; deleted, a container or Matcad's own page may take it again.
            if (RouteAfter.AnswerText(route, all) is { } off) OffHint = $"Off: {off}.";
            var without = _routes.AllWithout(route.Id);
            // Of a route that is off, only what its deletion changes.
            var (now, then) = (route.Enabled ? null : RouteAfter.AnsweredBy(route, all), RouteAfter.AnsweredBy(route, without));
            var after = new[]
            {
                route.Enabled || (then != null && (now?.Host, now?.Source) != (then.Host, then.Source)) ? RouteAfter.AnswerText(route, without) : null,
                RouteAfter.PointingText(RouteAfter.PointingTo(route, all, _store.Settings)),
            };
            DeleteQuestion = $"Delete the route {route.Host}? {string.Concat(after.Where(t => t != null).Select(t => t + ". "))}This cannot be undone.";
        }

        AuthOptions.Add(("", "None"));
        foreach (var a in _store.Authentications.OrderBy(a => a.Name))
            AuthOptions.Add((a.Id.ToString(), $"{a.Name} ({AuthTypes.DisplayName(a.Type)})"));

        DefaultRegionText = Countries.Describe(_store.Settings.DefaultRegion);
        DefaultHasRegion = RouteGuards.EffectiveRegion(new RouteConfig(), _store.Settings) != null;

        ProviderOptions.Add(("", "Choose a provider"));
        foreach (var p in _store.Providers.OrderBy(p => p.Name))
            ProviderOptions.Add((p.Id.ToString(), p.Name));
        // Nothing to choose with one provider (the field only counts for a wildcard).
        if (ProviderId is null && _store.Providers is [var only]) ProviderId = only.Id;

        WildcardParents = _routes.All()
            .Where(r => r.Enabled && r.Wildcard && r.Host.StartsWith("*.") && (IsNew || r.Id != Id))
            .Select(r => r.Host[2..])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Existing non-wildcard hosts (other than this route) as ready-made
        // redirect targets; the field takes any other address too.
        var current = (Host ?? "").Trim().ToLowerInvariant();
        RedirectTargets = _routes.All()
            .Where(r => !string.IsNullOrWhiteSpace(r.Host) && !r.Host.StartsWith("*.")
                        && !r.Host.Equals(current, StringComparison.OrdinalIgnoreCase))
            .Select(r => $"https://{r.Host}")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(u => u, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
