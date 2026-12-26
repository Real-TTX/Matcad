using Matcad.Auth;
using Matcad.Config;
using Matcad.Controls;
using Matcad.Data;
using Matcad.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matcad.Pages.Settings;

/// <summary>
/// The settings, one tab per address (<c>?tab=</c>; the tabs are links): only the tab that is shown is drawn and only its data is loaded, so
/// General never waits for Caddy. A form that is refused comes back with what was typed and the reasons at the fields (nothing is saved);
/// a form that is saved goes back to its tab. A field a form does not send keeps the stored value.
/// </summary>
public class IndexModel : PageModel
{
    private readonly ConfigStore _store;
    private readonly CaddyService _caddy;
    private readonly AuthService _auth;
    private readonly DockerService _docker;
    private readonly DockerRouteCache _dockerRoutes;
    private readonly RequestLogQueries _requestLog;
    private readonly AuditLog _audit;
    private readonly ProxyMonitor _monitor;
    private readonly IConfiguration _cfg;
    private readonly RouteProvider _routes;
    private readonly GeoIpDatabase _geo;
    private readonly RefusalQueries _refusals;

    public IndexModel(ConfigStore store, CaddyService caddy, AuthService auth, DockerService docker, DockerRouteCache dockerRoutes,
        RequestLogQueries requestLog, AuditLog audit, ProxyMonitor monitor, IConfiguration cfg, RouteProvider routes, GeoIpDatabase geo,
        RefusalQueries refusals)
    {
        _store = store; _caddy = caddy; _auth = auth; _docker = docker; _dockerRoutes = dockerRoutes;
        _requestLog = requestLog; _audit = audit; _monitor = monitor; _cfg = cfg;
        _routes = routes; _geo = geo; _refusals = refusals;
    }

    /// <summary>The tabs in their order: the value of <c>?tab=</c>, the title and the icon.</summary>
    public static readonly IReadOnlyList<(string Id, string Title, string Icon)> TabList =
    [
        ("general", "General", "settings"),
        ("caddy", "Caddy", "server"),
        ("logs", "Logs", "activity"),
        ("region", "Region", "globe"),
        ("docker", "Docker", "whale"),
        ("backup", "Backup", "archive"),
    ];

    /// <summary>The tab that is shown; after a save the page shows the tab it was saved from.</summary>
    [BindProperty(SupportsGet = true)] public string Tab { get; set; } = "general";

    [BindProperty] public string BaseDomain { get; set; } = "";
    [BindProperty] public string MatcadHost { get; set; } = "";
    [BindProperty] public bool SystemRouteEnabled { get; set; } = true;
    [BindProperty] public string PortalMode { get; set; } = "inline";
    [BindProperty] public string AuthPortalUrl { get; set; } = "";
    // Nullable: a form that does not send them keeps the stored values instead of the defaults.
    [BindProperty] public int? LogRetentionDays { get; set; }
    [BindProperty] public long? LogRetentionMaxRows { get; set; }
    [BindProperty] public bool RequestLogEnabled { get; set; } = true;
    [BindProperty] public bool LiveLogEnabled { get; set; } = true;
    [BindProperty] public string CaddyAdminUrl { get; set; } = "";
    [BindProperty] public string AcmeEmail { get; set; } = "";
    [BindProperty] public int AcmePropagationDelaySeconds { get; set; }
    [BindProperty] public int AcmePropagationTimeoutSeconds { get; set; }
    [BindProperty] public string RawCaddyJson { get; set; } = "";
    /// <summary>What a host without a route gets: "" (Caddy's own), "notfound", "redirect" or "drop".</summary>
    [BindProperty] public string UnknownHost { get; set; } = "";
    [BindProperty] public string UnknownHostRedirect { get; set; } = "";

    [BindProperty] public bool DockerEnabled { get; set; }
    [BindProperty] public string DockerEndpoint { get; set; } = "";
    [BindProperty] public string DockerBaseDomain { get; set; } = "";
    [BindProperty] public bool DockerRequireLabel { get; set; } = true;

    // --- Region: the default country rule ("off", "allow" or "block", the codes as typed) and the countries in the log.
    [BindProperty] public string? DefaultRegionMode { get; set; } = RegionModes.Off;
    [BindProperty] public string? DefaultRegionCountriesText { get; set; }
    [BindProperty] public bool DefaultRegionAllowPrivate { get; set; } = true;
    [BindProperty] public bool LogCountries { get; set; }

    /// <summary>The address of "Check an address" (Region, <c>?ip=</c>).</summary>
    [BindProperty(SupportsGet = true)] public string? Ip { get; set; }

    private const long MaxBackupBytes = 20 * 1024 * 1024;

    [BindProperty] public IFormFile? BackupFile { get; set; }

    // --- What the tab shows besides its form (loaded for that tab only).

    /// <summary>How many requests are stored (Logs; also for the question before they are deleted).</summary>
    public int StoredRequests { get; private set; }

    /// <summary>The time of the oldest stored request (UTC, Logs); null without any.</summary>
    public DateTime? OldestRequest { get; private set; }

    /// <summary>The whole days the stored requests reach back.</summary>
    public int DaysStored => OldestRequest is { } oldest ? (int)(DateTime.UtcNow - oldest).TotalDays : 0;

    /// <summary>The limit on the requests cuts the log before the days are over (the cleanup runs once an hour and leaves exactly that many).</summary>
    public bool CutByLimit => _store.Settings is { LogRetentionMaxRows: > 0 } s && StoredRequests >= s.LogRetentionMaxRows && DaysStored < s.LogRetentionDays;

    /// <summary>The size of the database file with its write-ahead log (Logs); null when it cannot be read.</summary>
    public long? DatabaseBytes { get; private set; }

    /// <summary>Whether Caddy's admin API answered at the last check of the monitor (every 10 s); null = not checked yet.</summary>
    public bool? CaddyReachable => _monitor.CaddyReachable;

    /// <summary>The address Matcad really uses (the field, else the configuration, else http://caddy:2019).</summary>
    public string AdminUrlInUse => _caddy.AdminUrl;

    /// <summary>The last push of the configuration to Caddy; null = none since the start.</summary>
    public CaddyApplyResult? LastPush => _caddy.LastApply;

    /// <summary>The configuration Matcad generates (Caddy tab, secrets hidden).</summary>
    public string CaddyConfigJson { get; private set; } = "";

    /// <summary>The configuration running in Caddy (Caddy tab, secrets hidden); null when Caddy did not answer.</summary>
    public string? CaddyLiveJson { get; private set; }

    public IReadOnlyList<RouteConfig> DockerDiscovered => _dockerRoutes.Routes;
    public IReadOnlyList<DockerContainerInfo> DockerContainers => _docker.Containers;
    public string? DockerError => _docker.LastError;

    /// <summary>Whether Docker discovery is on as saved (the empty state of the containers follows the stored switch, not one that was just refused).</summary>
    public bool DockerOn => _store.Settings.Docker.Enabled;

    /// <summary>The example data writes over the settings: only while there is nothing to lose.</summary>
    public bool CanLoadExample => ExampleData.IsEmpty(_store);

    /// <summary>The requests the country rules refused in the last 7 days (Region).</summary>
    public int BlockedByCountry { get; private set; }

    /// <summary>What "Check an address" found; null = nothing was asked.</summary>
    public AddressCheck? Address { get; private set; }

    /// <summary>What a link to let a country in (<c>?country=BE</c>, from the page "Blocked") changed in the form. Nothing is saved.</summary>
    public string? CountryNote { get; private set; }

    /// <summary>A country rule exists, so the countries are looked up and logged whatever the switch says (<see cref="GeoIpDatabase.RuleExists"/>).</summary>
    public bool CountriesNeeded => _geo.RuleExists;

    /// <summary>The names of the chosen countries in the order of the picker.</summary>
    public IReadOnlyList<string> ChosenCountries
    {
        get
        {
            var codes = RouteGuards.SplitCountries(DefaultRegionCountriesText).Select(c => c.ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);
            return RouteUi.CountryOptions.Where(c => codes.Contains(c.Key)).Select(c => c.Value).ToList();
        }
    }

    /// <summary>Routes with a country rule of their own: the default does not apply to them.</summary>
    public int RoutesWithOwnRule => _store.Routes.Count(r => r.Region?.Mode is RegionModes.Allow or RegionModes.Block);

    public async Task<IActionResult> OnGetAsync(string? country = null)
    {
        switch (Tab?.Trim().ToLowerInvariant())
        {
            // The certificates were a tab here once; links (and the platform button of older Mattiverse versions) still point there.
            case "certificates": return RedirectToPage("/Certificates/Index");
            // The users have a list page of their own now.
            case "users": return RedirectToPage("Users");
        }
        Tab = Known(Tab);
        ModelState.Clear(); // a page that is only shown has no errors (the binder would note the fields of the forms that a GET does not send)
        LoadForms();
        if (Tab == "region")
        {
            LetIn(Countries.CodeOf(country));
            CheckAddress();
        }
        await LoadTabAsync();
        return Page();
    }

    /// <summary>Changes the country rule in the form (not the stored one) so that it lets a country in, and says so; an unknown code changes nothing.</summary>
    private void LetIn(string? code)
    {
        if (code == null) return;
        var name = Countries.NameOf(code);
        var codes = RouteGuards.SplitCountries(DefaultRegionCountriesText);
        var listed = codes.RemoveAll(c => c.Equals(code, StringComparison.OrdinalIgnoreCase)) > 0;
        switch (DefaultRegionMode)
        {
            case RegionModes.Allow when !listed:
                codes.Add(code);
                CountryNote = $"{name} added. Save to let it in.";
                break;
            case RegionModes.Block when listed && codes.Count == 0:
                // A rule that blocks nobody cannot be saved.
                DefaultRegionMode = RegionModes.Off;
                CountryNote = $"{name} was the only country, so there is no rule left. Save to let it in.";
                break;
            case RegionModes.Block when listed:
                CountryNote = $"{name} removed. Save to let it in.";
                break;
            default:
                CountryNote = $"The default rule already lets {name} in.";
                return;
        }
        codes.Sort(StringComparer.Ordinal);
        DefaultRegionCountriesText = string.Join(' ', codes);
    }

    private void CheckAddress()
    {
        if (string.IsNullOrWhiteSpace(Ip)) return;
        if (RouteGuards.ParseAddress(Ip) is { } address) Address = new AddressCheck(address, _store.Settings, _routes.All(), _geo);
        else ModelState.AddModelError(nameof(Ip), "An IP address like 203.0.113.7.");
    }

    /// <summary>The tab of an address: "system" is the old name of Backup, anything unknown is General.</summary>
    private static string Known(string? tab)
    {
        var id = tab?.Trim().ToLowerInvariant() ?? "";
        if (id == "system") return "backup";
        return TabList.Any(t => t.Id == id) ? id : "general";
    }

    /// <summary>
    /// Fills the forms from the stored settings. After a refused post (<paramref name="keepPosted"/>) a field the form sent keeps what was
    /// typed; only what it did not send comes from the store.
    /// </summary>
    private void LoadForms(bool keepPosted = false)
    {
        var s = _store.Settings;
        bool Load(string name) => !keepPosted || !Posted(name);

        if (Load(nameof(BaseDomain))) BaseDomain = s.BaseDomain;
        if (Load(nameof(MatcadHost))) MatcadHost = s.MatcadHost;
        if (Load(nameof(SystemRouteEnabled))) SystemRouteEnabled = s.SystemRouteEnabled;
        if (Load(nameof(PortalMode))) PortalMode = string.IsNullOrWhiteSpace(s.PortalMode) ? "inline" : s.PortalMode;
        if (Load(nameof(AuthPortalUrl))) AuthPortalUrl = s.AuthPortalUrl;
        if (Load(nameof(UnknownHost))) UnknownHost = s.UnknownHost ?? "";
        if (Load(nameof(UnknownHostRedirect))) UnknownHostRedirect = s.UnknownHostRedirect ?? "";
        if (Load(nameof(LogRetentionDays))) LogRetentionDays = s.LogRetentionDays;
        if (Load(nameof(LogRetentionMaxRows))) LogRetentionMaxRows = s.LogRetentionMaxRows;
        if (Load(nameof(RequestLogEnabled))) RequestLogEnabled = s.RequestLogEnabled;
        if (Load(nameof(LiveLogEnabled))) LiveLogEnabled = s.LiveLogEnabled;
        if (Load(nameof(CaddyAdminUrl))) CaddyAdminUrl = s.CaddyAdminUrl;
        if (Load(nameof(AcmeEmail))) AcmeEmail = s.AcmeEmail;
        if (Load(nameof(AcmePropagationDelaySeconds))) AcmePropagationDelaySeconds = s.AcmePropagationDelaySeconds;
        if (Load(nameof(AcmePropagationTimeoutSeconds))) AcmePropagationTimeoutSeconds = s.AcmePropagationTimeoutSeconds;
        if (Load(nameof(RawCaddyJson))) RawCaddyJson = s.RawCaddyJson;
        if (Load(nameof(DockerEnabled))) DockerEnabled = s.Docker.Enabled;
        if (Load(nameof(DockerEndpoint))) DockerEndpoint = s.Docker.Endpoint;
        if (Load(nameof(DockerBaseDomain))) DockerBaseDomain = s.Docker.BaseDomain;
        if (Load(nameof(DockerRequireLabel))) DockerRequireLabel = s.Docker.RequireEnableLabel;

        var region = RouteGuards.EffectiveRegion(new RouteConfig(), s);
        if (Load(nameof(DefaultRegionMode))) DefaultRegionMode = region?.Mode ?? RegionModes.Off;
        if (Load(nameof(DefaultRegionCountriesText))) DefaultRegionCountriesText = string.Join(' ', region?.Countries ?? []);
        if (Load(nameof(DefaultRegionAllowPrivate))) DefaultRegionAllowPrivate = region?.AllowPrivate ?? true;
        if (Load(nameof(LogCountries))) LogCountries = s.LogCountries;
    }

    /// <summary>What only the tab that is shown needs: the configurations for Caddy, the size of the log for Logs.</summary>
    private async Task LoadTabAsync()
    {
        switch (Tab)
        {
            case "caddy":
                CaddyConfigJson = SecretRedaction.Redact(_caddy.BuildJson());
                // Asked only when the monitor did not find Caddy unreachable: a Caddy that does not answer would hold the page for the timeout.
                if (_monitor.CaddyReachable != false && await _caddy.GetRunningConfigAsync(HttpContext.RequestAborted) is { } running)
                    CaddyLiveJson = SecretRedaction.Redact(running);
                break;
            case "logs":
                StoredRequests = await _requestLog.CountAsync(HttpContext.RequestAborted);
                OldestRequest = await _requestLog.StoredSinceAsync(HttpContext.RequestAborted);
                DatabaseBytes = DatabaseSize();
                break;
            case "region":
                BlockedByCountry = await _refusals.CountOfWeekAsync(Refusals.Country, ct: HttpContext.RequestAborted);
                break;
        }
    }

    /// <summary>The database file and its write-ahead log (users, sessions and the request log).</summary>
    private long? DatabaseSize()
    {
        try
        {
            var file = new FileInfo(Path.Combine(_cfg["Matcad:DataDir"] ?? "/data", "matcad.db"));
            if (!file.Exists) return null;
            var wal = new FileInfo(file.FullName + "-wal");
            return file.Length + (wal.Exists ? wal.Length : 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private bool Posted(string name) => Request.HasFormContentType && Request.Form.ContainsKey(name);

    private bool HasError(string name) => ModelState.TryGetValue(name, out var entry) && entry.Errors.Count > 0;

    /// <summary>The page again, on the tab of the form that was refused: the form keeps what was typed, its errors are at the fields.</summary>
    private async Task<IActionResult> RefusedAsync(string tab)
    {
        Tab = tab;
        LoadForms(keepPosted: true);
        await LoadTabAsync();
        return Page();
    }

    private static readonly string[] NumberFields =
        [nameof(LogRetentionDays), nameof(LogRetentionMaxRows), nameof(AcmePropagationDelaySeconds), nameof(AcmePropagationTimeoutSeconds)];

    /// <summary>
    /// Starts the check of a post: only a number that is not a number stays of what the binder noted (its "required" for a non-nullable
    /// string means nothing here: empty is a value), with a sentence of ours. True when such an error is left.
    /// </summary>
    private bool KeepOnlyNumberErrors()
    {
        var bad = NumberFields.Where(n => Posted(n) && ModelState.TryGetValue(n, out var entry) && entry.Errors.Count > 0).ToList();
        foreach (var key in ModelState.Keys.Where(k => !bad.Contains(k)).ToList()) ModelState.Remove(key);
        foreach (var name in bad)
        {
            var entry = ModelState[name]!;
            entry.Errors.Clear();
            entry.Errors.Add("Please enter a whole number.");
        }
        return bad.Count > 0;
    }

    /// <summary>The General form (domains, login portal, unknown hosts). It also takes the fields of the Caddy and Logs forms when they are sent.</summary>
    public Task<IActionResult> OnPostAsync() => SaveAsync("general");

    /// <summary>The Caddy form: admin address, ACME and the extra JSON.</summary>
    public Task<IActionResult> OnPostCaddyAsync() => SaveAsync("caddy");

    /// <summary>The extra JSON alone (the name of the form before the Caddy tab had one form).</summary>
    public Task<IActionResult> OnPostRawAsync() => SaveAsync("caddy");

    /// <summary>The Logs form: the two switches and the retention.</summary>
    public Task<IActionResult> OnPostLogsAsync() => SaveAsync("logs");

    /// <summary>
    /// Checks every settings field that was sent, then saves them all and pushes the configuration - or, when one is wrong, saves nothing and
    /// shows the form again with the reasons at the fields.
    /// </summary>
    private async Task<IActionResult> SaveAsync(string tab)
    {
        var failed = KeepOnlyNumberErrors();
        void Fail(string field, string message) { ModelState.AddModelError(field, message); failed = true; }

        var s = _store.Settings.Clone();

        if (Posted(nameof(BaseDomain)))
        {
            var baseDomain = BaseDomain?.Trim().ToLowerInvariant() ?? "";
            if (baseDomain.Length > 0 && !RouteEditor.IsHostName(baseDomain)) Fail(nameof(BaseDomain), "A plain name like example.com: no http://, path or port.");
            s.BaseDomain = baseDomain;
        }
        if (Posted(nameof(MatcadHost)))
        {
            var matcadHost = MatcadHost?.Trim().ToLowerInvariant() ?? "";
            if (matcadHost.Length > 0 && !RouteEditor.IsHostName(matcadHost)) Fail(nameof(MatcadHost), "A plain name like matcad.example.com: no http://, path or port.");
            s.MatcadHost = matcadHost;
        }
        if (Posted(nameof(SystemRouteEnabled))) s.SystemRouteEnabled = SystemRouteEnabled;
        if (Posted(nameof(PortalMode))) s.PortalMode = PortalMode is "inline" or "redirect" or "unauthorized" ? PortalMode : "inline";
        if (Posted(nameof(AuthPortalUrl)))
        {
            var portalUrl = AuthPortalUrl?.Trim() ?? "";
            if (portalUrl.Length > 0 && !(Uri.TryCreate(portalUrl, UriKind.Absolute, out var portal) && portal.Scheme is "http" or "https"
                                          && portal.PathAndQuery == "/" && !portalUrl.Any(char.IsWhiteSpace)))
                Fail(nameof(AuthPortalUrl), "An http(s) address without a path, like https://login.example.com.");
            s.AuthPortalUrl = portalUrl;
        }
        if (Posted(nameof(UnknownHost)) || Posted(nameof(UnknownHostRedirect)))
        {
            var unknownHost = Posted(nameof(UnknownHost)) ? UnknownHost?.Trim().ToLowerInvariant() ?? "" : s.UnknownHost ?? "";
            var unknownRedirect = Posted(nameof(UnknownHostRedirect)) ? UnknownHostRedirect?.Trim() ?? "" : s.UnknownHostRedirect ?? "";
            if (!MatcadSettings.UnknownHostModes.Contains(unknownHost))
                Fail(nameof(UnknownHost), "Please choose one of the offered answers.");
            else if ((unknownRedirect.Length > 0 || unknownHost == "redirect") && RouteEditor.CheckRedirectTarget(unknownRedirect) is { } redirectError)
                Fail(nameof(UnknownHostRedirect), redirectError);
            s.UnknownHost = unknownHost;
            s.UnknownHostRedirect = unknownRedirect;
        }

        // An empty retention field is refused, not quietly kept: what is shown after the save is what was stored.
        if (Posted(nameof(LogRetentionDays)) && !HasError(nameof(LogRetentionDays)))
        {
            if (LogRetentionDays is { } days) s.LogRetentionDays = days < 1 ? 1 : days;
            else Fail(nameof(LogRetentionDays), "Please enter a number of days.");
        }
        if (Posted(nameof(LogRetentionMaxRows)) && !HasError(nameof(LogRetentionMaxRows)))
        {
            if (LogRetentionMaxRows is { } rows) s.LogRetentionMaxRows = rows < 0 ? 0 : rows;
            else Fail(nameof(LogRetentionMaxRows), "Please enter a number of requests (0 = no limit).");
        }
        // Caddy's logging follows these two (the push below): with both off it writes no access log.
        if (Posted(nameof(RequestLogEnabled))) s.RequestLogEnabled = RequestLogEnabled;
        if (Posted(nameof(LiveLogEnabled))) s.LiveLogEnabled = LiveLogEnabled;

        // Blank: the address of the configuration (Matcad__Caddy__AdminUrl), else http://caddy:2019 (CaddyService.AdminUrl).
        if (Posted(nameof(CaddyAdminUrl)))
        {
            if (CaddyAdminAddress.Normalize(CaddyAdminUrl) is { } adminUrl) s.CaddyAdminUrl = adminUrl;
            else Fail(nameof(CaddyAdminUrl), "An address like http://caddy:2019.");
        }
        if (Posted(nameof(AcmeEmail)))
        {
            if (AcmeAddress.MayStore(AcmeEmail, s.AcmeEmail)) s.AcmeEmail = AcmeEmail?.Trim() ?? "";
            else Fail(nameof(AcmeEmail), AcmeAddress.Refused);
        }
        if (Posted(nameof(AcmePropagationDelaySeconds))) s.AcmePropagationDelaySeconds = AcmePropagationDelaySeconds < 0 ? 0 : AcmePropagationDelaySeconds;
        if (Posted(nameof(AcmePropagationTimeoutSeconds))) s.AcmePropagationTimeoutSeconds = AcmePropagationTimeoutSeconds < 0 ? -1 : AcmePropagationTimeoutSeconds;
        if (Posted(nameof(RawCaddyJson)))
        {
            var raw = RawCaddyJson?.Trim() ?? "";
            if (raw.Length > 0)
            {
                try
                {
                    if (System.Text.Json.Nodes.JsonNode.Parse(raw) is not System.Text.Json.Nodes.JsonObject)
                        Fail(nameof(RawCaddyJson), "This must be a JSON object: { ... }.");
                }
                catch (Exception ex) { Fail(nameof(RawCaddyJson), "This is not valid JSON: " + ex.Message); }
            }
            s.RawCaddyJson = raw;
        }

        if (failed) return await RefusedAsync(tab);

        var extraJson = _store.Settings.RawCaddyJson;
        _store.SaveSettings(s); // the Docker part and the region rule are kept (their own forms)
        var push = await _caddy.ApplyExtraJsonAsync(extraJson);
        if (push.Refused != null)
        {
            ExtraJsonRefused = true;
            ModelState.AddModelError(nameof(RawCaddyJson), $"Caddy refused this, {(extraJson.Length > 0 ? "the old text is still in use" : "it is not in use")}: {push.Refused}");
            return await RefusedAsync("caddy");
        }
        var (ok, error, failure) = push.Push;
        TempData[ok ? "Flash" : "FlashError"] = ok ? "Settings saved." : failure switch
        {
            CaddyApplyFailure.Unreachable => $"Settings saved, but Caddy could not be reached at {_caddy.AdminUrl}.",
            CaddyApplyFailure.Refused => $"Settings saved, but Caddy refused the configuration: {error}",
            _ => $"Settings saved, but Caddy did not take the configuration: {error}",
        };
        return BackTo(tab);
    }

    /// <summary>Everything of the form was saved but the extra JSON, which Caddy refused (the summary says so).</summary>
    public bool ExtraJsonRefused { get; private set; }

    /// <summary>The tab after a post (General is the page itself).</summary>
    private RedirectToPageResult BackTo(string tab) => tab == "general" ? RedirectToPage("Index") : RedirectToPage("Index", new { tab });

    /// <summary>Deletes every stored request and shrinks the database file (the live log and the settings stay as they are).</summary>
    public async Task<IActionResult> OnPostClearRequestLogAsync()
    {
        var deleted = await _requestLog.ClearAsync(HttpContext.RequestAborted);
        _audit.Record("Request log", "cleared", $"{deleted} stored requests");
        TempData["Flash"] = $"{deleted:N0} stored requests deleted.";
        return BackTo("logs");
    }

    public async Task<IActionResult> OnPostDockerAsync()
    {
        KeepOnlyNumberErrors();
        var dockerDomain = DockerBaseDomain?.Trim().ToLowerInvariant() ?? "";
        if (dockerDomain.Length > 0 && !RouteEditor.IsHostName(dockerDomain))
        {
            ModelState.AddModelError(nameof(DockerBaseDomain), "A plain name like example.com: no http://, path or port.");
            return await RefusedAsync("docker");
        }
        var s = _store.Settings.Clone();
        s.Docker.Enabled = DockerEnabled;
        s.Docker.Endpoint = string.IsNullOrWhiteSpace(DockerEndpoint) ? "unix:///var/run/docker.sock" : DockerEndpoint.Trim();
        s.Docker.BaseDomain = dockerDomain;
        s.Docker.RequireEnableLabel = DockerRequireLabel;
        _store.SaveSettings(s);

        _docker.RequestRefresh(); // pick up the change immediately
        TempData["Flash"] = "Docker settings saved. Containers are being re-scanned.";
        return BackTo("docker");
    }

    public async Task<IActionResult> OnPostLoadExampleAsync()
    {
        if (!CanLoadExample)
        {
            TempData["FlashError"] = "The example data is only for an empty Matcad. Nothing was changed.";
            return BackTo("backup");
        }
        ExampleData.Seed(_store, User.GetUserId());
        var (ok, error) = await _caddy.ApplyAsync();
        TempData[ok ? "Flash" : "FlashError"] = ok
            ? "Example data loaded (routes are disabled)."
            : $"Example data loaded. Caddy push failed: {error}";
        return BackTo("backup");
    }

    public IActionResult OnPostRerunSetup()
    {
        var s = _store.Settings.Clone();
        s.SetupCompleted = false;
        _store.SaveSettings(s);
        return Redirect("/Setup");
    }

    public async Task<IActionResult> OnPostRepushAsync()
    {
        var (ok, error) = await _caddy.ApplyAsync();
        TempData[ok ? "Flash" : "FlashError"] = ok
            ? "Caddy configuration re-pushed."
            : $"Caddy push failed: {error}";
        return BackTo("caddy");
    }

    public async Task<IActionResult> OnGetExportAsync()
    {
        var backup = new BackupData
        {
            ExportedAt = DateTime.UtcNow,
            Settings = _store.Settings,
            Providers = _store.Providers.ToList(),
            Routes = _store.Routes.ToList(),
            Authentications = _store.Authentications.ToList(),
            Sequences = _store.SequenceSnapshot(),
            Users = (await _auth.ListUsers())
                .Select(u => new BackupUser { Username = u.Username, Email = u.Email, PasswordHash = u.PasswordHash, Role = u.Role.ToString(), MustChangePassword = u.MustChangePassword, ExternalSubject = u.ExternalSubject })
                .ToList()
        };
        var json = System.Text.Json.JsonSerializer.Serialize(backup,
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        var name = $"matcad-backup-{DateTime.UtcNow:yyyyMMdd-HHmmss}.json";
        return File(System.Text.Encoding.UTF8.GetBytes(json), "application/json", name);
    }

    /// <summary>Replaces everything with a backup. A refused file goes back to the Backup tab with the reason at the top (a chosen file cannot be kept anyway).</summary>
    public async Task<IActionResult> OnPostRestoreAsync([FromServices] GeoIpDatabase geo, [FromServices] GeoIpUpdateService geoUpdate)
    {
        IActionResult Fail(string message)
        {
            TempData["FlashError"] = message;
            return BackTo("backup");
        }

        if (BackupFile is not { Length: > 0 }) return Fail("Please choose a backup file.");
        if (BackupFile.Length > MaxBackupBytes) return Fail("The backup file is too large.");

        BackupData? backup;
        try
        {
            using var reader = new StreamReader(BackupFile.OpenReadStream());
            backup = System.Text.Json.JsonSerializer.Deserialize<BackupData>(await reader.ReadToEndAsync(),
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (Exception ex)
        {
            return Fail("Invalid backup file: " + ex.Message);
        }
        if (backup is not { Version: >= 1, Settings: not null, Providers: not null, Routes: not null, Authentications: not null, Users: not null })
            return Fail("Unrecognized backup format.");

        // Everything is checked before anything is replaced.
        var (users, usersError) = BackupRestore.CheckUsers(backup.Users);
        if (usersError != null) return Fail(usersError);
        if (BackupRestore.CheckConfig(backup) is { } configError) return Fail(configError + " Nothing was restored.");
        if (BackupRestore.CheckSettings(backup.Settings) is { } settingsError) return Fail(settingsError);
        BackupRestore.SanitizeSettings(backup.Settings);
        BackupRestore.KeepLocal(backup.Settings, _store.Settings);

        _store.ImportConfig(backup.Settings, backup.Providers, backup.Routes, backup.Authentications, backup.Sequences);
        if (users.Count > 0)
            await _auth.ReplaceAllUsers(users, User.GetUserId());

        var (ok, error) = await _caddy.ApplyAsync();
        TempData[ok ? "Flash" : "FlashError"] =
            $"Backup restored ({backup.Providers.Count} providers, {backup.Routes.Count} routes, " +
            $"{backup.Authentications.Count} authentications, {users.Count} users)." +
            (ok ? "" : $" Caddy push failed: {error}");
        // A backup moved to a new machine brings its country rules but not the database (it is no part of a backup): it is fetched now, and
        // until it is there those routes answer 503.
        if (geo.Needed && geo.CaddyPath == null)
        {
            geoUpdate.RequestCheck();
            TempData["FlashWarn"] = geoUpdate.DownloadsEnabled
                ? "The restored config needs the GeoIP database, which is not loaded yet: routes with a country rule answer 503 until it is. The download has started."
                : "The restored config needs the GeoIP database, which is not loaded: routes with a country rule answer 503 until it is. Downloads are off: place the file in the folder shown under Settings, Region.";
        }
        return BackTo("backup");
    }

    /// <summary>Saves the default country rule and the countries switch of the log. An invalid rule changes nothing and comes back at the field.</summary>
    public async Task<IActionResult> OnPostRegionAsync([FromServices] GeoIpDatabase geo, [FromServices] GeoIpUpdateService geoUpdate)
    {
        KeepOnlyNumberErrors();
        var mode = DefaultRegionMode?.Trim().ToLowerInvariant() ?? "";
        // "Off" is stored as no default at all; anything else must be a valid rule.
        var (region, regionError) = mode is "" or RegionModes.Off
            ? (null, null)
            : RouteGuards.NormalizeRegion(new RegionPolicy { Mode = mode, Countries = RouteGuards.SplitCountries(DefaultRegionCountriesText), AllowPrivate = DefaultRegionAllowPrivate });
        if (regionError != null)
        {
            var field = mode is RegionModes.Allow or RegionModes.Block ? nameof(DefaultRegionCountriesText) : nameof(DefaultRegionMode);
            ModelState.AddModelError(field, regionError);
            return await RefusedAsync("region");
        }

        var s = _store.Settings.Clone();
        s.DefaultRegion = region;
        if (Posted(nameof(LogCountries))) s.LogCountries = LogCountries; // the switch is off the form while a rule decides it: the choice stays
        _store.SaveSettings(s);

        var (ok, error) = await _caddy.ApplyAsync();
        TempData[ok ? "Flash" : "FlashError"] = ok
            ? "Settings saved."
            : $"Settings saved, but Caddy did not take the configuration: {error}";
        // The database is fetched as soon as something needs it; until then a route with a country rule answers 503.
        if (geo.Needed && geo.CaddyPath == null)
        {
            geoUpdate.RequestCheck();
            TempData["FlashWarn"] = geoUpdate.DownloadsEnabled
                ? "The GeoIP database is not loaded yet: routes with a country rule answer 503 until it is. The download has started."
                : "The GeoIP database is not loaded: routes with a country rule answer 503 until it is. Downloads are off: place the file in the folder below.";
        }
        return BackTo("region");
    }

    /// <summary>"Update now": fetches the database of this month when it is missing or older (also when nothing needs it yet).</summary>
    public async Task<IActionResult> OnPostGeoIpUpdateAsync([FromServices] GeoIpUpdateService geoUpdate)
    {
        var (ok, message) = await geoUpdate.UpdateNowAsync(HttpContext.RequestAborted);
        TempData[ok ? "Flash" : "FlashError"] = message;
        return BackTo("region");
    }
}
