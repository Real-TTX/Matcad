using System.Globalization;
using System.Web;
using Matcad.Config;
using Matcad.Controls;
using Matcad.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matcad.Pages;

/// <summary>Request-log statistics with filtering (time range, host, status class, method, path, country, client); the numbers come from <see cref="RequestLogQueries"/>.</summary>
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
    [BindProperty(SupportsGet = true)] public string Status { get; set; } = "";   // "", "2","3","4","5"
    [BindProperty(SupportsGet = true)] public string Method { get; set; } = "";
    [BindProperty(SupportsGet = true)] public string Q { get; set; } = "";        // path contains
    [BindProperty(SupportsGet = true)] public string Country { get; set; } = "";  // ISO code of the client's country
    [BindProperty(SupportsGet = true)] public string Client { get; set; } = "";   // one client address

    /// <summary>The path search and the filters (rule LIST-03); everything is sent as one GET request.</summary>
    public ToolbarModel Toolbar { get; private set; } = null!;

    public TrafficStatistics Stats { get; private set; } = new();
    public long Total => Stats.Total;
    public long Errors => Stats.C4xx + Stats.C5xx;
    public double ErrorRate => Share(Errors);
    public double AvgDurationMs => Stats.AvgDurationMs;
    public int DistinctHosts => Stats.DistinctHosts;
    public int DistinctClients => Stats.DistinctClients;
    public int C2xx => Stats.C2xx;
    public int C3xx => Stats.C3xx;
    public int C4xx => Stats.C4xx;
    public int C5xx => Stats.C5xx;
    public IReadOnlyList<TrafficBucket> Series => Stats.Series;
    public string SeriesUnit => Stats.SeriesUnit;
    public IReadOnlyList<TrafficCount> TopHosts => Stats.TopHosts;
    public IReadOnlyList<TrafficCount> TopPaths => Stats.TopPaths;
    public IReadOnlyList<TrafficCount> TopClients => Stats.TopClients;
    public IReadOnlyList<TrafficCount> TopCountries => Stats.TopCountries;
    /// <summary>The host filter: the hosts of the routes and the hosts in the log.</summary>
    public IReadOnlyList<string> HostOptions { get; private set; } = [];
    public IReadOnlyList<TrafficRequest> RecentRows => Stats.Recent;

    /// <summary>Anything is stored at all (the hosts in the log do not depend on the filters): tells "nothing yet" from "nothing matches" (LIST-11).</summary>
    public bool AnythingStored => Stats.Hosts.Count > 0;

    /// <summary>A tool other than the defaults is in effect (the time or a filter or the search).</summary>
    public bool ToolsActive => Range != "24h" || new[] { Host, Status, Method, Q, Country, Client }.Any(v => !string.IsNullOrWhiteSpace(v));

    /// <summary>Countries are a part of the page when they are looked up or some are stored (or one is filtered by).</summary>
    public bool ShowCountries => _store.Settings.LogCountries || TopCountries.Count > 0 || !string.IsNullOrWhiteSpace(Country)
        || RecentRows.Any(r => r.Country != null);

    /// <summary>The GeoIP database is there: without it no country is looked up.</summary>
    public bool GeoIpLoaded { get; private set; }

    /// <summary>The busiest bar of the series (null when every bar is empty).</summary>
    public TrafficBucket? Peak { get; private set; }

    /// <summary>The time the page covers, in words: "in the last 24 hours".</summary>
    public string RangeText => Range switch
    {
        "1h" => "in the last hour",
        "7d" => "in the last 7 days",
        "30d" => "in the last 30 days",
        "24h" => "in the last 24 hours",
        _ => "in all stored requests",
    };

    public static readonly string[] MethodOptions = { "GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS" };

    public async Task OnGetAsync()
    {
        // The filter dialog sends an empty value for "Last 24 hours", the default.
        if (string.IsNullOrEmpty(Range)) Range = "24h";
        Stats = await _log.StatisticsAsync(new TrafficFilter(Range, Host, Status, Method, Q, Country, Client), HttpContext.RequestAborted);
        HostOptions = _routes.All().Where(r => !string.IsNullOrWhiteSpace(r.Host) && !r.Host.StartsWith("*.", StringComparison.Ordinal))
            .Select(r => r.Host.ToLowerInvariant()).Concat(Stats.Hosts)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToList();
        Peak = Series.Where(b => b.Count > 0).MaxBy(b => b.Count);
        GeoIpLoaded = _geoIp.Status.State != GeoIpState.Missing;
        Toolbar = BuildToolbar();
    }

    /// <summary>The share of all matching requests in percent (0 without requests).</summary>
    public double Share(long count) => Total > 0 ? count * 100.0 / Total : 0;

    /// <summary>A percentage as the page writes it: "12.3 %", "&lt; 0.1 %" for a share too small to show, "0 %" for none.</summary>
    public static string Percent(double share) =>
        share <= 0 ? "0 %" : share < 0.1 ? "< 0.1 %" : share.ToString(share >= 99.95 ? "0" : "0.0", CultureInfo.InvariantCulture) + " %";

    /// <summary>The value of a meter (data-value), with a visible sliver for a share above zero.</summary>
    public static string MeterValue(double share) =>
        (share <= 0 ? 0 : Math.Max(1, share)).ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>The address of the page with the tools in effect and <paramref name="name"/> set to <paramref name="value"/> (removed when empty).</summary>
    public string UrlWith(string name, string? value)
    {
        var tools = new List<(string Name, string Value)>
        {
            ("range", Range == "24h" ? "" : Range), ("host", Host), ("status", Status), ("method", Method), ("country", Country), ("client", Client), ("q", Q),
        };
        var pairs = tools.Select(t => t.Name == name ? (t.Name, value ?? "") : t).Where(t => !string.IsNullOrWhiteSpace(t.Item2))
            .Select(t => $"{t.Item1}={HttpUtility.UrlEncode(t.Item2)}");
        var query = string.Join("&", pairs);
        return query.Length == 0 ? "/Statistics" : "/Statistics?" + query;
    }

    /// <summary>The name of a country code for the page: "Germany".</summary>
    public static string CountryName(string code) => Countries.NameOf(code);

    private ToolbarModel BuildToolbar()
    {
        var filters = new List<FilterField>
        {
            new("range", "Time", [new("1h", "Last hour"), new("7d", "Last 7 days"), new("30d", "Last 30 days"), new("all", "All time")], Range == "24h" ? null : Range) { AllLabel = "Last 24 hours" },
            new("host", "Host", HostOptions.Select(h => new FilterOption(h, h)).ToList(), Selected(Host)) { AllLabel = "All hosts" },
            new("status", "Status", [new("2", "2xx successful"), new("3", "3xx redirected"), new("4", "4xx client error"), new("5", "5xx server error")], Selected(Status)) { AllLabel = "All status codes" },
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
            SearchPlaceholder = "Path contains",
            SearchField = true,
            Noun = "requests",
            Total = (int)Math.Min(Total, int.MaxValue),
            Matching = (int)Math.Min(Total, int.MaxValue),
            Filters = filters,
        };
    }

    private static string? Selected(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
