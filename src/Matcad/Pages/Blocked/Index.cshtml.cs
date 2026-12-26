using System.Globalization;
using Matcad.Config;
using Matcad.Controls;
using Matcad.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matcad.Pages.Blocked;

/// <summary>What the rules of Matcad turned away: from which countries and addresses, by which rule, at which hosts. The numbers come from
/// <see cref="RefusalQueries"/>; which rule it was is read off the routes as they are now.</summary>
public class IndexModel(RefusalQueries log, ConfigStore store, RouteProvider routes) : PageModel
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

    /// <summary>A rule with what it refused. <see cref="Href"/>: this page with only that; <see cref="RuleHref"/>: where the rule is set (null = nowhere
    /// this user can go).</summary>
    public sealed record RuleRow(string Text, string? Where, int Count, string Href, string? RuleHref);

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
        if (!string.IsNullOrWhiteSpace(Q)) return Redirect(UrlOfSearch(Q.Trim()));

        var before = LogCursor.Parse(Before);
        Before = before?.ToString() ?? "";
        var all = routes.All();
        var active = all.Where(r => r.Enabled).ToList();
        Stats = await log.StatisticsAsync(new RefusalFilter(Range, Country, Reason, Host, Client)
        {
            From = Period.From, To = Period.To, Before = before,
            ActiveHosts = active.Where(r => !string.IsNullOrWhiteSpace(r.Host)).Select(r => r.Host).ToList(),
        }, ct);
        AnythingStored = Stats.Total > 0 || await log.AnyAsync(ct);
        var guarded = active.Where(HasRule).ToList();
        RulesInEffect = guarded.Count > 0;
        NotLogged = guarded.Where(r => r.NoLog).ToList();
        Rules = RulesOf(all);
        Toolbar = BuildToolbar();
        PeriodRow = new PeriodModel(Period, p => PageAddress.Of("/Blocked", [.. p.Parameters, .. Tools]), Ways(all));
        return Page();
    }

    private bool HasRule(RouteConfig r) => !r.IsPassthrough
        && (r.HasGuards || r.BlockedIps is { Count: > 0 } || r.BlockExploits || RouteGuards.EffectiveRegion(r, store.Settings) != null);

    /// <summary>The refusals by the rule behind them: the default country rule once for all its routes, every other rule with its route.</summary>
    private List<RuleRow> RulesOf(IReadOnlyList<RouteConfig> all)
    {
        var rows = new Dictionary<(string Reason, string Where), RuleRow>();
        foreach (var refused in Stats.Rules)
        {
            var route = RouteLookup.Of(all, refused.Host);
            var isDefault = refused.Reason == Refusals.Country && (route == null || RouteGuards.InheritsRegion(route));
            var where = isDefault ? "" : route is { ListenPort: > 0 and var port } ? $"port {port}" : route?.Host ?? refused.Host;
            var key = (refused.Reason, where);
            if (rows.TryGetValue(key, out var known)) { rows[key] = known with { Count = known.Count + refused.Count }; continue; }
            var ruleUrl = isDefault ? IsAdmin ? "/Settings?tab=region" : null
                : route is { IsDerived: false } ? $"/Routes/Edit?id={route.Id}#{Anchor(refused.Reason)}" : null;
            rows[key] = new RuleRow(isDefault ? "Default country rule" : Refusals.NameOf(refused.Reason), isDefault ? null : where, refused.Count,
                isDefault ? UrlWith(("reason", refused.Reason)) : UrlWith(("reason", refused.Reason), ("host", route is { ListenPort: > 0 } ? refused.Host : where)), ruleUrl);
        }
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
        var (rule, _) = RouteGuards.NormalizeRegion(store.Settings.DefaultRegion);
        if (Country.Length > 0 && Countries.IsKnown(Country))
        {
            // Only where the default is what refuses the country: a rule of a route is changed on its page, the list of the rules leads there.
            var refused = rule?.Mode == RegionModes.Allow ? !rule.Countries.Contains(Country) : rule?.Mode == RegionModes.Block && rule.Countries.Contains(Country);
            if (IsAdmin && refused) ways.Add(new PeriodAction("check", $"Allow {CountryName(Country)}", PageAddress.Of("/Settings", [("tab", "region"), ("country", Country)])));
        }
        else if (IsAdmin && !ToolsActive)
        {
            ways.Add(new PeriodAction("globe", rule == null ? "Set a country rule" : "Country rule", "/Settings?tab=region"));
        }
        if (!ToolsActive && store.Settings.LiveLogEnabled) ways.Add(new PeriodAction("activity", "Live", "/Logs?show=blocked"));
        if (Host.Length > 0 && RouteLookup.Of(all, Host) is { IsDerived: false } route) ways.Add(new PeriodAction("route", "Open the route", $"/Routes/Edit?id={route.Id}#route-access"));
        if (Host.Length + Client.Length > 0 || (Country.Length > 0 && Country != RefusalFilter.NoCountry))
            ways.Add(new PeriodAction("bar-chart", "All requests", PageAddress.Of("/Statistics", [.. Period.Parameters, ("host", Host), ("country", Country == RefusalFilter.NoCountry ? "" : Country), ("client", Client)])));
        return ways;
    }

    private (string Name, string? Value)[] Tools => [("country", Country), ("reason", Reason), ("host", Host), ("client", Client)];

    /// <summary>The page with these tools set (removed when empty) and the others kept; the list of the requests starts with the newest again.</summary>
    public string UrlWith(params (string Name, string? Value)[] changes) =>
        PageAddress.Of("/Blocked", [.. Period.Parameters, .. Tools.Select(t => changes.Any(c => c.Name == t.Name) ? changes.First(c => c.Name == t.Name) : t),
            .. changes.Where(c => c.Name == "before")]);

    public string UrlOfSpan(long from, long to) => PageAddress.Of("/Blocked", [.. new LogPeriod(Range, from, to).Parameters, .. Tools]);

    public string? OlderUrl => Stats.Older is { } older ? UrlWith(("before", older.ToString())) + "#recent-title" : null;

    private string UrlOfSearch(string text)
    {
        if (PageAddress.ClientIn(text) is { } client) return UrlWith(("client", client));
        var code = Countries.Names.FirstOrDefault(c => c.Value.Equals(text, StringComparison.OrdinalIgnoreCase) || c.Key.Equals(text, StringComparison.OrdinalIgnoreCase)).Key;
        return code != null ? UrlWith(("country", code)) : UrlWith(("host", text.ToLowerInvariant()));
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
