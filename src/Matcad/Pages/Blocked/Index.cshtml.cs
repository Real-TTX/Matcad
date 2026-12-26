using System.Globalization;
using Matcad.Config;
using Matcad.Controls;
using Matcad.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matcad.Pages.Blocked;

/// <summary>What the rules of Matcad turned away: from which countries and addresses, by which rule, at which hosts. The numbers come from
/// <see cref="RefusalQueries"/>; which rule it was is read off the routes as they are now.</summary>
public class IndexModel(RefusalQueries log, ConfigStore store, RouteProvider routes, GeoIpDatabase geoIp) : PageModel
{
    [BindProperty(SupportsGet = true)] public string Range { get; set; } = LogPeriod.Default;
    [BindProperty(SupportsGet = true)] public long? From { get; set; }
    [BindProperty(SupportsGet = true)] public long? To { get; set; }
    [BindProperty(SupportsGet = true)] public string Country { get; set; } = "";
    [BindProperty(SupportsGet = true)] public string Reason { get; set; } = "";
    [BindProperty(SupportsGet = true)] public string Host { get; set; } = "";
    [BindProperty(SupportsGet = true)] public string Client { get; set; } = "";
    [BindProperty(SupportsGet = true)] public string Before { get; set; } = "";
    /// <summary>The search: an address, a country or a host. It becomes the filter it names.</summary>
    [BindProperty(SupportsGet = true)] public string Q { get; set; } = "";

    /// <summary>What the search found when it was not one thing only; and that it was a search without a filter to go to.</summary>
    public IReadOnlyList<(string Text, string Href)> SearchHits { get; private set; } = [];
    public bool SearchFailed { get; private set; }

    /// <summary>A rule with what it refused. <see cref="Href"/>: this page with only that, null when no filter shows exactly these requests; <see cref="RuleHref"/>: where the rule is set (null = nowhere
    /// this user can go).</summary>
    public sealed record RuleRow(string Text, string? Where, int Count, string? Href, string? RuleHref);

    public RefusalStatistics Stats { get; private set; } = new();
    public LogPeriod Period { get; private set; } = new(LogPeriod.Default);
    public PeriodModel PeriodRow { get; private set; } = null!;
    public ToolbarModel Toolbar { get; private set; } = null!;
    public IReadOnlyList<RuleRow> Rules { get; private set; } = [];

    /// <summary>Anything was ever refused and is still stored.</summary>
    public bool AnythingStored { get; private set; }

    /// <summary>A rule that can refuse is in effect on some route.</summary>
    public bool RulesInEffect { get; private set; }

    /// <summary>The active routes with a rule whose requests are not logged: what they refuse is missing here.</summary>
    public IReadOnlyList<RouteConfig> NotLogged { get; private set; } = [];

    /// <summary>No request gets a country, and this user can change that.</summary>
    public bool CountriesOff => IsAdmin && !RequestLogOff && !geoIp.Needed;

    public bool IsAdmin => User.IsInRole("Admin");
    public bool RequestLogOff => !store.Settings.RequestLogEnabled;
    public bool ToolsActive => new[] { Country, Reason, Host, Client }.Any(v => v.Length > 0);

    /// <summary>The log knows only the last days of the chosen time: the first of them.</summary>
    public DateTime? LogStarts => Period.IsSpan || Stats.StoredSince is not { } since ? null
        : Period.Start(DateTimeOffset.UtcNow) is { } start && since <= DateTimeOffset.FromUnixTimeMilliseconds(start).UtcDateTime.AddHours(1) ? null : since;

    public double Share(long count, long of) => of > 0 ? count * 100.0 / of : 0;

    public static string CountryName(string? code) => code == null ? "No country" : Countries.NameOf(code);

    public async Task<IActionResult> OnGetAsync()
    {
        var ct = HttpContext.RequestAborted;
        Period = LogPeriod.Of(Range, From, To);
        Range = Period.Range;
        Reason = Refusals.Of(Reason) ?? "";
        // An empty field of the form arrives as null, whatever the type says.
        Country = Country?.Trim() ?? "";
        if (Country.Length > 0 && Country != RefusalFilter.NoCountry) Country = Country.ToUpperInvariant();
        (Host, Client) = (Host?.Trim().ToLowerInvariant() ?? "", Client?.Trim() ?? "");
        var all = routes.All();
        Q = Q?.Trim() ?? "";
        if (Q.Length > 0)
        {
            SearchHits = Search(Q, [.. await log.LoggedHostsAsync(ct), .. all.Where(r => !string.IsNullOrWhiteSpace(r.Host)).Select(r => r.Host.ToLowerInvariant())]);
            if (SearchHits.Count == 1) return Redirect(SearchHits[0].Href);
            SearchFailed = true;
        }

        var before = LogCursor.Parse(Before);
        Before = before?.ToString() ?? "";
        var active = all.Where(r => r.Enabled).ToList();
        var activeHosts = active.Where(r => !string.IsNullOrWhiteSpace(r.Host)).Select(r => r.Host).ToList();
        Stats = await log.StatisticsAsync(new RefusalFilter(Range, Country, Reason, Host, Client)
        {
            From = Period.From, To = Period.To, Before = before,
            ActiveHosts = activeHosts,
        }, ct);
        AnythingStored = Stats.Total > 0 || await log.AnyAsync(ct);
        var guarded = active.Where(HasRule).ToList();
        RulesInEffect = guarded.Count > 0;
        NotLogged = guarded.Where(r => r.NoLog).ToList();
        Rules = RulesOf(all, active, activeHosts);
        Toolbar = BuildToolbar();
        PeriodRow = new PeriodModel(Period, p => PageAddress.Of("/Blocked", [.. p.Parameters, .. Tools]), Ways(all));
        return Page();
    }

    private bool HasRule(RouteConfig r) => !r.IsPassthrough
        && (r.HasGuards || r.BlockedIps is { Count: > 0 } || r.BlockExploits || RouteGuards.EffectiveRegion(r, store.Settings) != null);

    /// <summary>The refusals by the rule behind them: the default country rule once for all its routes, every other rule with its route.</summary>
    private List<RuleRow> RulesOf(IReadOnlyList<RouteConfig> all, IReadOnlyList<RouteConfig> active, IReadOnlyCollection<string> activeHosts)
    {
        var rows = new Dictionary<(string Reason, string Where), RuleRow>();
        var hostOf = new Dictionary<(string Reason, string Where), string>();
        foreach (var refused in Stats.Rules)
        {
            // A route that is off answers nothing: its name belongs to the wildcard above it, if there is one.
            var route = RouteLookup.Of(active, refused.Host) ?? RouteLookup.Of(all, refused.Host);
            var isDefault = refused.Reason == Refusals.Country && (route == null || RouteGuards.InheritsRegion(route));
            var where = isDefault ? "" : route is { ListenPort: > 0 and var port } ? $"port {port}" : route?.Host ?? refused.Host;
            var key = (refused.Reason, where);
            if (rows.TryGetValue(key, out var known)) { rows[key] = known with { Count = known.Count + refused.Count }; continue; }
            var ruleUrl = isDefault ? IsAdmin ? "/Settings?tab=region" : null
                : route is { IsDerived: false } ? $"/Routes/Edit?id={route.Id}#{Anchor(refused.Reason)}" : null;
            rows[key] = new RuleRow(isDefault ? "Default country rule" : Refusals.NameOf(refused.Reason), isDefault ? null : where, refused.Count, null, ruleUrl);
            hostOf[key] = isDefault ? "" : route is { ListenPort: > 0 } ? refused.Host : where.ToLowerInvariant();
        }
        // The link only where the filter shows exactly the requests of the row: the default beside a country rule of a route has none.
        foreach (var (key, host) in hostOf)
            if (Stats.Rules.Where(r => r.Reason == key.Reason && (host.Length == 0 || RequestLogQueries.IsOfHost(host, r.Host, activeHosts))).Sum(r => r.Count) == rows[key].Count)
                rows[key] = rows[key] with { Href = host.Length == 0 ? UrlWith(("reason", key.Reason)) : UrlWith(("reason", key.Reason), ("host", host)) };
        return rows.Values.OrderByDescending(r => r.Count).ThenBy(r => r.Where, StringComparer.Ordinal).ToList();
    }

    /// <summary>Where the editor of a route has the rule.</summary>
    private static string Anchor(string reason) => reason switch
    {
        Refusals.Country => "route-region",
        Refusals.Address or Refusals.NotAllowed => "route-ips",
        Refusals.Header => "route-header",
        _ => "route-access",
    };

    private List<PeriodAction> Ways(IReadOnlyList<RouteConfig> all)
    {
        var ways = new List<PeriodAction>();
        var served = Host.Length > 0 ? RouteLookup.Of(all, Host) : null;
        var (rule, _) = RouteGuards.NormalizeRegion(store.Settings.DefaultRegion);
        if (Country.Length > 0 && Countries.IsKnown(Country))
        {
            // Only where the default is what refuses the country: a rule of a route is changed on its page, the list of the rules leads there.
            var refused = rule?.Mode == RegionModes.Allow ? !rule.Countries.Contains(Country) : rule?.Mode == RegionModes.Block && rule.Countries.Contains(Country);
            if (IsAdmin && refused && (served == null || RouteGuards.InheritsRegion(served))) ways.Add(new PeriodAction("check", $"Allow {CountryName(Country)}", PageAddress.Of("/Settings", [("tab", "region"), ("country", Country)])));
        }
        else if (IsAdmin && !ToolsActive)
        {
            ways.Add(new PeriodAction("globe", rule == null ? "Set a country rule" : "Country rule", "/Settings?tab=region"));
        }
        if (store.Settings.LiveLogEnabled && LiveSearch is { } live) ways.Add(new PeriodAction("activity", "Live", PageAddress.Of("/Logs", [("q", live), ("show", "blocked")])));
        if (served is { IsDerived: false }) ways.Add(new PeriodAction("route", "Open the route", $"/Routes/Edit?id={served.Id}#{(Country.Length > 0 ? "route-region" : "route-access")}"));
        if (Host.Length + Client.Length > 0 || (Country.Length > 0 && Country != RefusalFilter.NoCountry))
            ways.Add(new PeriodAction("bar-chart", "All requests", PageAddress.Of("/Statistics", [.. Period.Parameters, ("host", Host), ("country", Country == RefusalFilter.NoCountry ? "" : Country), ("client", Client)])));
        return ways;
    }

    /// <summary>What the live log would search for to show the same; null when one word cannot say it.</summary>
    private string? LiveSearch => (Country, Reason, Host, Client) switch
    {
        ("", "", "", "") => "",
        ("", "", var host, "") when !host.StartsWith("*.", StringComparison.Ordinal) => host,
        ("", "", "", var client) => client,
        (var country, "", "", "") when Countries.IsKnown(country) => CountryName(country), // its code would be found inside many paths
        _ => null,
    };

    private (string Name, string? Value)[] Tools => [("country", Country), ("reason", Reason), ("host", Host), ("client", Client)];

    /// <summary>The page with these tools set (removed when empty) and the others kept; the list of the requests starts with the newest again.</summary>
    public string UrlWith(params (string Name, string? Value)[] changes) =>
        PageAddress.Of("/Blocked", [.. Period.Parameters, .. Tools.Select(t => changes.Any(c => c.Name == t.Name) ? changes.First(c => c.Name == t.Name) : t),
            .. changes.Where(c => c.Name == "before")]);

    public string UrlOfSpan(long from, long to) => PageAddress.Of("/Blocked", [.. new LogPeriod(Range, from, to).Parameters, .. Tools]);

    public string? OlderUrl => Stats.Older is { } older ? UrlWith(("before", older.ToString())) + "#recent-title" : null;

    // How people write them; the table of the countries has the names of the standard.
    private static readonly Dictionary<string, string> ShortNames = new(StringComparer.OrdinalIgnoreCase)
        { ["UK"] = "GB", ["Great Britain"] = "GB", ["England"] = "GB", ["USA"] = "US", ["America"] = "US", ["Holland"] = "NL" };

    /// <summary>The filters a search text can mean: the one it names exactly, else the countries and hosts that contain it (at most 12).</summary>
    private List<(string Text, string Href)> Search(string text, IReadOnlyCollection<string> hosts)
    {
        (string, string) OfCountry(string code) => (CountryName(code), UrlWith(("country", code)));
        (string, string) OfHost(string host) => (host, UrlWith(("host", host)));

        if (PageAddress.ClientIn(text) is { } client) return [(client, UrlWith(("client", client)))];
        var code = ShortNames.GetValueOrDefault(text)
            ?? Countries.Names.FirstOrDefault(c => c.Value.Equals(text, StringComparison.OrdinalIgnoreCase) || c.Key.Equals(text, StringComparison.OrdinalIgnoreCase)).Key;
        if (code != null) return [OfCountry(code)];

        // An address copied from the browser is its host.
        var host = text.ToLowerInvariant();
        if (host.IndexOf("://", StringComparison.Ordinal) is var scheme and > 0) host = host[(scheme + 3)..];
        if (host.IndexOf('/') is var slash and > 0) host = host[..slash];
        foreach (var name in new[] { host, RouteLookup.WithoutPort(host) })
            if (hosts.Any(h => h == name || RouteLookup.WithoutPort(h) == name)) return [OfHost(name)];

        return Countries.Names.Where(c => c.Value.Contains(text, StringComparison.OrdinalIgnoreCase)).OrderBy(c => c.Value, StringComparer.Ordinal).Select(c => OfCountry(c.Key))
            .Concat(hosts.Where(h => h.Contains(host, StringComparison.Ordinal)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(OfHost))
            .Take(12).ToList();
    }

    private ToolbarModel BuildToolbar()
    {
        static List<FilterOption> With(List<FilterOption> options, string value, string label)
        {
            if (value.Length > 0 && options.All(o => o.Value != value)) options.Insert(0, new FilterOption(value, label));
            return options;
        }
        static string? Selected(string value) => value.Length > 0 ? value : null;

        var countries = Stats.Countries.Select(c => new FilterOption(c.Code ?? RefusalFilter.NoCountry, CountryName(c.Code))).OrderBy(o => o.Label, StringComparer.Ordinal).ToList();
        var countryLabel = Country == RefusalFilter.NoCountry ? CountryName(null) : Countries.IsKnown(Country) ? CountryName(Country) : Country;
        var hosts = Stats.Rules.Select(r => r.Host).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(300).Select(h => new FilterOption(h, h)).ToList();
        var clients = Stats.TopClients.Select(c => c.Address).Where(a => a.Length > 0).Distinct(StringComparer.Ordinal).Select(a => new FilterOption(a, a)).ToList();
        return new ToolbarModel
        {
            Id = "blocked",
            Action = "/Blocked",
            Label = "Blocked requests",
            SearchField = true,
            Search = SearchFailed ? Q : null,
            SearchPlaceholder = "Country, address or host",
            Noun = "requests",
            Total = Stats.Total,
            Matching = Stats.Total,
            Filters =
            [
                new("country", "Country", With(countries, Country, countryLabel), Selected(Country)) { AllLabel = "All countries" },
                new("reason", "Rule", Refusals.All.Select(r => new FilterOption(r.Code, r.Name)).ToList(), Selected(Reason)) { AllLabel = "All rules" },
                new("host", "Host", With(hosts, Host, Host), Selected(Host)) { AllLabel = "All hosts" },
                new("client", "Client", With(clients, Client, Client), Selected(Client)) { AllLabel = "All clients" },
            ],
            Keep = Period.Parameters,
        };
    }

    public static string N(long value) => value.ToString("N0", CultureInfo.InvariantCulture);
}
