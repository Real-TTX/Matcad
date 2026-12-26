using System.Globalization;
using Matcad.Config;
using Matcad.Controls;
using Matcad.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matcad.Pages;

/// <summary>Request-log statistics with filtering (time range, host, status, method, path, country, client); the numbers come from <see cref="RequestLogQueries"/>.</summary>
public class StatisticsModel : PageModel
{
    private readonly RequestLogQueries _log;
    private readonly ConfigStore _store;
    private readonly RouteProvider _routes;
    private readonly GeoIpDatabase _geoIp;
    public StatisticsModel(RequestLogQueries log, ConfigStore store, RouteProvider routes, GeoIpDatabase geoIp)
    {
        _log = log;
        _store = store;
        _routes = routes;
        _geoIp = geoIp;
    }

    /// <summary>The stored history is off: the page shows what was stored before.</summary>
    public bool RequestLogOff => !_store.Settings.RequestLogEnabled;

    [BindProperty(SupportsGet = true)] public string Range { get; set; } = "24h";
    [BindProperty(SupportsGet = true)] public string Host { get; set; } = "";
    [BindProperty(SupportsGet = true)] public string Status { get; set; } = "";   // classes, codes and "blocked", comma separated (StatusFilter)
    [BindProperty(SupportsGet = true)] public string Method { get; set; } = "";
    [BindProperty(SupportsGet = true)] public string Q { get; set; } = "";        // path contains
    [BindProperty(SupportsGet = true)] public string Country { get; set; } = "";  // ISO code of the client's country
    [BindProperty(SupportsGet = true)] public string Client { get; set; } = "";   // one client address

    /// <summary>A span of its own (UTC unix milliseconds), opened from a bar of a chart; it wins over the period.</summary>
    [BindProperty(SupportsGet = true)] public long? From { get; set; }
    [BindProperty(SupportsGet = true)] public long? To { get; set; }

    /// <summary>The recent requests behind this place (<see cref="LogCursor"/>); empty = the newest.</summary>
    [BindProperty(SupportsGet = true)] public string Before { get; set; } = "";

    public LogPeriod Period { get; private set; } = new(LogPeriod.Default);
    public PeriodModel PeriodRow { get; private set; } = null!;

    /// <summary>The path search and the filters (rule LIST-03); everything is sent as one GET request.</summary>
    public ToolbarModel Toolbar { get; private set; } = null!;

    public TrafficStatistics Stats { get; private set; } = new();
    public long Total => Stats.Total;
    public long Errors => Stats.C4xx + Stats.C5xx;
    public double ErrorRate => Share(Errors);
    public double? AvgDurationMs => Stats.AvgDurationMs;
    public int DistinctHosts => Stats.DistinctHosts;
    public int DistinctClients => Stats.DistinctClients;
    public int C2xx => Stats.C2xx;
    public int C3xx => Stats.C3xx;
    public int C4xx => Stats.C4xx;
    public int C5xx => Stats.C5xx;
    public int Refused => Stats.Refused;
    public IReadOnlyList<TrafficStatus> Codes => Stats.Codes;
    public IReadOnlyList<TrafficBucket> Series => Stats.Series;
    public string SeriesUnit => Stats.SeriesUnit;
    public IReadOnlyList<TrafficTarget> TopHosts => Stats.TopHosts;
    public IReadOnlyList<TrafficTarget> TopPaths => Stats.TopPaths;
    public IReadOnlyList<TrafficCount> TopClients => Stats.TopClients;
    public IReadOnlyList<TrafficCount> TopCountries => Stats.TopCountries;
    /// <summary>The host filter: the hosts of the routes and the hosts in the log.</summary>
    public IReadOnlyList<string> HostOptions { get; private set; } = [];
    public IReadOnlyList<TrafficRequest> RecentRows => Stats.Recent;

    /// <summary>The page with the older requests, at their table; null when there are none.</summary>
    public string? OlderUrl => Stats.Older is { } older ? UrlWith("before", older.ToString()) + "#recent-title" : null;

    /// <summary>The first day in the log when it reaches back less than the chosen week or month; else null.</summary>
    public DateTime? LogStarts => !Period.IsSpan && Period.Range is "7d" or "30d" && Stats.StoredSince is { } since
        && since > DateTimeOffset.FromUnixTimeMilliseconds(Period.Start(DateTimeOffset.UtcNow)!.Value).UtcDateTime.AddHours(1) ? since : null;

    /// <summary>Anything is stored at all (the hosts in the log do not depend on the filters): tells "nothing yet" from "nothing matches" (LIST-11).</summary>
    public bool AnythingStored => Stats.Hosts.Count > 0;

    /// <summary>A filter or the search is in effect (the period is no filter: it always has a value).</summary>
    public bool ToolsActive => new[] { Host, Status, Method, Q, Country, Client }.Any(v => !string.IsNullOrWhiteSpace(v));

    /// <summary>Countries are a part of the page when they are looked up or some are stored (or one is filtered by).</summary>
    public bool ShowCountries => _store.Settings.LogCountries || TopCountries.Count > 0 || !string.IsNullOrWhiteSpace(Country)
        || Stats.Recent.Any(r => r.Country != null);

    /// <summary>The GeoIP database is there: without it no country is looked up.</summary>
    public bool GeoIpLoaded { get; private set; }

    /// <summary>The time the page covers, in words: "in the last 24 hours".</summary>
    public string RangeText => Period.Text;

    public static readonly string[] MethodOptions = { "GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS" };

    public async Task<IActionResult> OnGetAsync()
    {
        // An empty field of the form arrives as null, whatever the type says.
        (Host, Status, Method, Q) = (Host ?? "", Status ?? "", Method ?? "", Q ?? "");
        (Country, Client) = (Country ?? "", Client ?? "");
        // An address typed into the search is the client meant, not a part of a path.
        if (PageAddress.ClientIn(Q) is { } client)
        {
            Q = "";
            Period = LogPeriod.Of(Range, From, To);
            return Redirect(UrlWith("client", client));
        }

        Period = LogPeriod.Of(Range, From, To);
        Range = Period.Range;
        Status = StatusFilter.Parse(Status).ToString();
        var before = LogCursor.Parse(Before);
        Before = before?.ToString() ?? "";
        var routes = _routes.All();
        Stats = await _log.StatisticsAsync(new TrafficFilter(Range, Host, Status, Method, Q, Country, Client)
        {
            From = Period.From, To = Period.To, Before = before,
            ActiveHosts = routes.Where(r => r.Enabled && !string.IsNullOrWhiteSpace(r.Host)).Select(r => r.Host).ToList(),
        }, HttpContext.RequestAborted);
        HostOptions = routes.Where(r => !string.IsNullOrWhiteSpace(r.Host) && !r.IsPassthrough).Select(r => r.Host.ToLowerInvariant())
            .Concat(Stats.Hosts).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToList();
        GeoIpLoaded = _geoIp.Status.State != GeoIpState.Missing;
        Toolbar = BuildToolbar();
        PeriodRow = new PeriodModel(Period, UrlOf, Ways(routes));
        return Page();
    }

    /// <summary>The ways on from the chosen host, client or country: the route that serves the host, the live log, what was blocked.</summary>
    private List<PeriodAction> Ways(IReadOnlyList<RouteConfig> routes)
    {
        var ways = new List<PeriodAction>();
        // Also under a filter of 4xx or 403, which leaves them out. The page "Blocked" knows no method and no path: then the number would be another one.
        if (Math.Max(Refused, Stats.RefusedOutside) is > 0 and var refused)
            ways.Add(new PeriodAction("filter", Method.Length + Q.Length > 0 ? "Blocked" : $"Blocked ({refused.ToString("N0", CultureInfo.InvariantCulture)})",
                PageAddress.Of("/Blocked", [.. Period.Parameters, ("country", Country), ("host", Host), ("client", Client)])));
        if (Host.Length > 0)
        {
            if (_store.Settings.LiveLogEnabled && !Host.StartsWith("*.", StringComparison.Ordinal))
                ways.Add(new PeriodAction("activity", "Live", PageAddress.Of("/Logs", [("q", Host), ("show", Status is "4" or "5" or StatusFilter.BlockedValue ? Status : null)])));
            // Every route, not only the ones with a page: a name of Docker or of Matcad itself must not lead to the wildcard above it.
            if (RouteLookup.Of(routes, Host) is { } route)
                ways.Add(route.IsDerived ? new PeriodAction("route", "Show the route", PageAddress.Of("/Routes", [("q", route.Host)]))
                    : new PeriodAction("route", "Open the route", $"/Routes/Edit?id={route.Id}"));
            else if (Total > 0)
                ways.Add(new PeriodAction("plus", "Add a route", PageAddress.Of("/Routes/Edit", [("host", RouteLookup.WithoutPort(Host))])));
        }
        return ways;
    }

    /// <summary>The share of all matching requests in percent (0 without requests).</summary>
    public double Share(long count) => Total > 0 ? count * 100.0 / Total : 0;

    /// <summary>A percentage as the page writes it: "12.3 %", "&lt; 0.1 %" for a share too small to show, "0 %" for none.</summary>
    public static string Percent(double share) =>
        share <= 0 ? "0 %" : share < 0.1 ? "< 0.1 %" : share.ToString(share >= 99.95 ? "0" : "0.0", CultureInfo.InvariantCulture) + " %";

    /// <summary>The value of a meter (data-value), with a visible sliver for a share above zero.</summary>
    public static string MeterValue(double share) =>
        (share <= 0 ? 0 : Math.Max(1, share)).ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>A duration as the pages write it: "0.1 ms", "84 ms", "1.4 s".</summary>
    public static string Duration(double ms) => ms switch
    {
        < 10 => ms.ToString("0.0", CultureInfo.InvariantCulture) + "\u00a0ms",
        < 1000 => ms.ToString("0", CultureInfo.InvariantCulture) + "\u00a0ms",
        _ => (ms / 1000).ToString("#,0.0", CultureInfo.InvariantCulture) + "\u00a0s",
    };

    private (string Name, string? Value)[] Tools =>
        [("host", Host), ("status", Status), ("method", Method), ("country", Country), ("client", Client), ("q", Q)];

    /// <summary>The address of the page with the tools in effect and <paramref name="name"/> set to <paramref name="value"/> (removed when empty).
    /// The recent requests start with the newest again, unless it is <c>before</c> that is set.</summary>
    public string UrlWith(string name, string? value) =>
        PageAddress.Of("/Statistics", [.. Period.Parameters, .. Tools.Select(t => t.Name == name ? (t.Name, value) : t), ("before", name == "before" ? value : null)]);

    /// <summary>The page with another time and the tools in effect.</summary>
    public string UrlOf(LogPeriod period) => PageAddress.Of("/Statistics", [.. period.Parameters, .. Tools]);

    public string UrlOfSpan(long from, long to) => UrlOf(new LogPeriod(Range, from, to));

    /// <summary>The name of a country code for the page: "Germany".</summary>
    public static string CountryName(string code) => Countries.NameOf(code);

    private ToolbarModel BuildToolbar()
    {
        var filters = new List<FilterField>
        {
            new("host", "Host", HostOptions.Select(h => new FilterOption(h, h)).ToList(), Selected(Host)) { AllLabel = "All hosts" },
            new("status", "Status", StatusOptions(), Selected(Status)) { AllLabel = "All status codes" },
            new("method", "Method", MethodOptions.Select(m => new FilterOption(m, m)).ToList(), Selected(Method)) { AllLabel = "All methods" },
        };
        if (ShowCountries)
        {
            // Every country of the table: a filter that offers only the countries of this result would lose the others once one is chosen.
            var countries = Countries.Names.OrderBy(c => c.Value, StringComparer.Ordinal).Select(c => new FilterOption(c.Key, c.Value)).ToList();
            var selected = Selected(Country)?.Trim().ToUpperInvariant();
            if (selected != null && !Countries.IsKnown(selected)) countries.Insert(0, new FilterOption(selected, selected));
            filters.Add(new FilterField("country", "Country", countries, selected) { AllLabel = "All countries" });
        }
        var clients = TopClients.Select(c => c.Key).Where(k => k.Length > 0).ToList();
        if (!string.IsNullOrWhiteSpace(Client) && !clients.Contains(Client.Trim(), StringComparer.Ordinal)) clients.Insert(0, Client.Trim());
        if (clients.Count > 0)
            filters.Add(new FilterField("client", "Client", clients.Select(c => new FilterOption(c, c)).ToList(), Selected(Client)?.Trim()) { AllLabel = "All clients" });

        return new ToolbarModel
        {
            Id = "stats",
            Action = "/Statistics",
            Label = "Statistics",
            Search = Q,
            SearchPlaceholder = "Path or client address",
            SearchField = true,
            Noun = "requests",
            Total = (int)Math.Min(Total, int.MaxValue),
            Matching = (int)Math.Min(Total, int.MaxValue),
            Filters = filters,
            Keep = Period.Parameters,
        };
    }

    /// <summary>The classes, what the rules refused and the codes of the result; a filter of another shape ("502,504") as an option of its own.</summary>
    private List<FilterOption> StatusOptions()
    {
        var options = new List<FilterOption>
        {
            new("2", "2xx successful"), new("3", "3xx redirected"), new("4", "4xx client error"), new("5", "5xx server error"), new(StatusFilter.BlockedValue, "Blocked by a rule"),
        };
        options.AddRange(Codes.OrderBy(c => c.Code).Select(c => c.Code.ToString(CultureInfo.InvariantCulture)).Select(c => new FilterOption(c, StatusFilter.Parse(c).Label)));
        if (Status.Length > 0 && options.All(o => o.Value != Status)) options.Add(new FilterOption(Status, StatusFilter.Parse(Status).Label));
        return options;
    }

    private static string? Selected(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
