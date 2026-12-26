using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Matcad.Config;
using Matcad.Data;
using Matcad.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Matcad.Tests;

/// <summary>"Check an address": the decision has to be the one of the matcher in Caddy's config, whatever the rule and the address.</summary>
public sealed class RegionDecisionTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "matcad-tests-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ConfigStore _store;
    private readonly GeoIpDatabase _geo;
    private readonly CaddyConfigGenerator _generator;

    public RegionDecisionTests()
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Matcad:ConfigDir"] = Path.Combine(_folder, "config"), ["Matcad:CaddyLogDir"] = Path.Combine(_folder, "caddy-logs"),
        }).Build();
        _store = new ConfigStore(cfg, NullLogger<ConfigStore>.Instance);
        var routes = new RouteProvider(_store, new DockerRouteCache(), cfg);
        _geo = new GeoIpDatabase(cfg, _store, routes, NullLogger<GeoIpDatabase>.Instance);
        _generator = new CaddyConfigGenerator(_store, routes, cfg, _geo);
        _store.UpsertRoute(new RouteConfig { Host = "app.example.com", Upstream = "http://app:80", Enabled = true }, null);
        Directory.CreateDirectory(_geo.Folder);
        File.WriteAllBytes(Path.Combine(_geo.Folder, "country-2026-11.mmdb"), TestMmdb.Build([("81.169.0.0/16", "DE"), ("8.8.8.0/24", "US")]));
        _geo.Refresh();
    }

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { /* temp folder */ }
    }

    /// <summary>The guard of the generated config, read as Caddy does: refused = the "not" of the country refusal matches.</summary>
    private RegionVerdict AsCaddy(RegionPolicy? rule, IPAddress address)
    {
        _store.SaveSettings(_store.Settings.Clone().With(s => s.DefaultRegion = rule));
        var route = JsonSerializer.SerializeToNode(_generator.Build())!["apps"]!["http"]!["servers"]!["matcad"]!["routes"]!.AsArray()
            .Single(r => r!["match"]![0]!["protocol"] == null)!;
        if (route["handle"]!.AsArray().FirstOrDefault(h => h!["status_code"]?.GetValue<int>() == 503) is { } closed)
            return closed["body"]!.GetValue<string>() == CaddyConfigGenerator.RegionUnavailable ? RegionVerdict.NoDatabase : RegionVerdict.InvalidRule;
        var refusal = route["handle"]!.AsArray().SingleOrDefault(h => h!["handler"]!.GetValue<string>() == "subroute")?["routes"]!.AsArray().Single();
        if (refusal == null) return RegionVerdict.Allowed;
        var answer = _geo.Look(address);
        var let = refusal["match"]![0]!["not"]!.AsArray().Any(set =>
        {
            if (set!["client_ip"] is { } peer) return peer["ranges"]!.AsArray().Any(r => IPNetwork.Parse(r!.GetValue<string>()).Contains(address));
            // The module: an error matches nothing, no country is "UNK", then the list.
            if (answer.Failed) return false;
            var geo = set["maxmind_geolocation"]!;
            bool In(string list) => geo[list]!.AsArray().Any(c => c!.GetValue<string>() == (answer.Code ?? "UNK"));
            return geo["allow_countries"] != null ? In("allow_countries") : !In("deny_countries");
        });
        return let ? RegionVerdict.Allowed : RegionVerdict.Blocked;
    }

    private RegionVerdict Decide(RegionPolicy? rule, IPAddress address) => RouteGuards.DecideRegion(rule, address, _geo.Look(address), _geo.CaddyPath != null);

    [Fact]
    public void The_decision_is_the_one_of_the_generated_matcher()
    {
        string[] addresses = ["81.169.145.1", "8.8.8.8", "198.51.100.1", "192.168.1.5", "100.64.0.9", "127.0.0.1", "2001:db8::1", "fd00::5", "fe80::1"];
        RegionPolicy?[] rules =
        [
            null,
            new() { Mode = "allow", Countries = ["DE"] }, new() { Mode = "allow", Countries = ["DE"], AllowPrivate = false },
            new() { Mode = "block", Countries = ["US"] }, new() { Mode = "block", Countries = ["US"], AllowPrivate = false },
            new() { Mode = "allow", Countries = ["XX"] }, new() { Mode = "allow" },
        ];
        foreach (var database in new[] { true, false })
        {
            if (!database) _geo.MarkRefusedByCaddy("no module");
            foreach (var rule in rules)
                foreach (var address in addresses.Select(IPAddress.Parse))
                    Assert.True(AsCaddy(rule, address) == Decide(rule, address), $"{database} {JsonSerializer.Serialize(rule)} {address}: {AsCaddy(rule, address)}, not {Decide(rule, address)}");
        }
    }

    [Fact]
    public void A_known_an_unknown_and_a_private_address_get_what_the_rule_says()
    {
        var allow = new RegionPolicy { Mode = "allow", Countries = ["DE"] };
        var block = new RegionPolicy { Mode = "block", Countries = ["US"] };
        var unknown = IPAddress.Parse("198.51.100.1");

        Assert.Equal(RegionVerdict.Allowed, Decide(allow, IPAddress.Parse("81.169.145.1")));
        Assert.Equal(RegionVerdict.Allowed, Decide(allow, IPAddress.Parse("::ffff:81.169.145.1"))); // the IPv4 address
        Assert.Equal(RegionVerdict.Blocked, Decide(allow, IPAddress.Parse("8.8.8.8")));
        Assert.Equal(RegionVerdict.Blocked, Decide(allow, unknown));
        Assert.Equal(RegionVerdict.Allowed, Decide(block, unknown));
        Assert.Equal(RegionVerdict.Allowed, Decide(allow, IPAddress.Parse("10.0.0.7")));
        // An address the database cannot be asked for is refused in both modes.
        Assert.Equal(RegionVerdict.Blocked, RouteGuards.DecideRegion(block, unknown, new CountryAnswer(null, Failed: true), database: true));
        Assert.Equal(RegionVerdict.NoDatabase, RouteGuards.DecideRegion(allow, IPAddress.Parse("10.0.0.7"), default, database: false));
    }

    [Theory]
    [InlineData(" 81.169.145.1 ", "81.169.145.1")]
    [InlineData("2001:DB8::1", "2001:db8::1")]
    [InlineData("::ffff:10.0.0.1", "10.0.0.1")]
    [InlineData("10.1", null)]
    [InlineData("10.0.0.0/8", null)]
    [InlineData("example.com", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Only_a_whole_address_is_taken(string? typed, string? address) => Assert.Equal(address, RouteGuards.ParseAddress(typed)?.ToString());

    [Fact]
    public void A_rule_needs_the_countries_whatever_the_switch_of_the_log_says()
    {
        Assert.False(_geo.RuleExists);
        Assert.False(_geo.Needed);
        _store.SaveSettings(_store.Settings.Clone().With(s => s.LogCountries = true));
        Assert.False(_geo.RuleExists);
        Assert.True(_geo.Needed);
        _store.SaveSettings(_store.Settings.Clone().With(s => { s.LogCountries = false; s.DefaultRegion = new RegionPolicy { Mode = "block", Countries = ["US"] }; }));
        Assert.True(_geo.RuleExists);
        Assert.Equal("DE", _geo.CountryOf("81.169.145.1"));
    }
}

/// <summary>The Region tab: the names of the countries, the link that lets a country in, the switch of the log, the blocked requests and the check.</summary>
public sealed class RegionTabTests(MatcadFactory factory) : IClassFixture<MatcadFactory>
{
    private ConfigStore Store => factory.Services.GetRequiredService<ConfigStore>();

    private async Task<Browser> AdminAsync(Action<MatcadSettings>? change = null)
    {
        const string name = "region-tab-admin";
        using (var scope = factory.Services.CreateScope())
        {
            var auth = scope.ServiceProvider.GetRequiredService<AuthService>();
            if (await auth.FindByLogin(name) == null) await auth.CreateUser(name, $"{name}@example.org", name + "-password", UserRole.Admin, null);
        }
        Store.SaveSettings(Store.Settings.Clone().With(s => { s.SetupCompleted = true; s.DefaultRegion = null; s.LogCountries = false; change?.Invoke(s); }));
        var browser = new Browser(factory);
        await browser.LoginAsync(name, name + "-password");
        return browser;
    }

    private static RegionPolicy Rule(string mode, params string[] codes) => new() { Mode = mode, Countries = [.. codes] };

    private static async Task<string> PageAsync(Browser browser, string query = "") =>
        WebUtility.HtmlDecode((await browser.GetAsync("/Settings?tab=region" + query)).Body);

    private void LoadDatabase()
    {
        var geo = factory.Services.GetRequiredService<GeoIpDatabase>();
        Directory.CreateDirectory(geo.Folder);
        File.WriteAllBytes(Path.Combine(geo.Folder, "country-2026-11.mmdb"), TestMmdb.Build([("81.169.0.0/16", "DE"), ("8.8.8.0/24", "US")]));
        geo.ClearRefusal();
        geo.Refresh();
    }

    [Fact]
    public async Task The_chosen_countries_stand_under_the_picker_by_name()
    {
        var browser = await AdminAsync(s => s.DefaultRegion = Rule("allow", "AT", "CH", "DE", "FR", "NL"));
        Assert.Contains(">Austria, France, Germany, Netherlands, Switzerland</span>", await PageAsync(browser));

        Store.SaveSettings(Store.Settings.Clone().With(s => s.DefaultRegion = Rule("allow", [.. Countries.Names.Keys.Order().Take(14)])));
        Assert.Matches("id=\"region-chosen\"[^>]*>[^<]* and 2 more</span>", await PageAsync(browser));

        // One or two are named by the picker itself.
        Store.SaveSettings(Store.Settings.Clone().With(s => s.DefaultRegion = Rule("allow", "AT", "DE")));
        Assert.Matches("id=\"region-chosen\"[^>]* hidden=\"hidden\"></span>", await PageAsync(browser));
    }

    [Theory]
    [InlineData("allow", "AT DE", "BE", "allow", "AT BE DE", "Belgium added. Save to let it in.")]
    [InlineData("allow", "AT DE", "be", "allow", "AT BE DE", "Belgium added. Save to let it in.")]
    [InlineData("allow", "AT DE", "DE", "allow", "AT DE", "The default rule already lets Germany in.")]
    [InlineData("block", "BE CN", "BE", "block", "CN", "Belgium removed. Save to let it in.")]
    [InlineData("block", "BE", "BE", "off", "", "Belgium was the only country, so there is no rule left. Save to let it in.")]
    [InlineData("block", "CN", "BE", "block", "CN", "The default rule already lets Belgium in.")]
    [InlineData("allow", "AT DE", "ZZ", "allow", "AT DE", null)]
    [InlineData("allow", "AT DE", "<b>", "allow", "AT DE", null)]
    public async Task A_link_opens_the_form_with_a_country_let_in_and_saves_nothing(string mode, string stored, string country, string shownMode, string shown, string? note)
    {
        var browser = await AdminAsync(s => s.DefaultRegion = Rule(mode, stored.Split(' ')));

        var html = await PageAsync(browser, "&country=" + Uri.EscapeDataString(country));

        Assert.Matches($"<input(?=[^>]*id=\"DefaultRegionCountriesText\")(?=[^>]*value=\"{shown}\")", html);
        Assert.Matches($"<input(?=[^>]*id=\"default-region-{shownMode}\")(?=[^>]*checked)", html);
        if (note != null) Assert.Contains(note, html);
        else Assert.DoesNotContain("mat-alert--info", html);
        Assert.Equal(mode, Store.Settings.DefaultRegion!.Mode);
        Assert.Equal(stored.Split(' '), Store.Settings.DefaultRegion.Countries);
    }

    [Fact]
    public async Task The_countries_in_the_log_are_on_while_a_rule_needs_them_and_the_choice_survives()
    {
        var browser = await AdminAsync(s => { s.LogCountries = true; s.DefaultRegion = Rule("block", "CN"); });
        var html = await PageAsync(browser);
        Assert.Matches("<input type=\"checkbox\" id=\"LogCountries\" checked[^>]* disabled[^>]*>", html);
        Assert.DoesNotContain("name=\"LogCountries\"", html);
        Assert.Contains("On, because a country rule needs it.", html);

        // The browser sends no switch then: what was chosen stays.
        await browser.PostFormAsync("/Settings?tab=region", "/Settings?handler=Region", new() { ["DefaultRegionMode"] = "off" });
        Assert.Null(Store.Settings.DefaultRegion);
        Assert.True(Store.Settings.LogCountries);
        Assert.Contains("name=\"LogCountries\"", await PageAsync(browser));
    }

    [Fact]
    public async Task The_blocked_requests_of_the_last_7_days_lead_to_their_page()
    {
        var browser = await AdminAsync();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MatcadDbContext>();
        RequestLog Row(double daysAgo, string? refusal) => new()
        {
            Timestamp = DateTimeOffset.UtcNow.AddDays(-daysAgo).ToUnixTimeMilliseconds(), Host = "a.example.com", Method = "GET", Path = "/", Status = 403, RemoteIp = "8.8.8.8", Refusal = refusal,
        };
        Assert.DoesNotContain("in the last 7 days", await PageAsync(browser));
        db.RequestLogs.AddRange(Row(1, Refusals.Country), Row(6, Refusals.Country), Row(8, Refusals.Country), Row(1, Refusals.Header), Row(1, null));
        await db.SaveChangesAsync();

        Assert.Contains("<a href=\"/Blocked?reason=country&range=7d\">2 requests blocked</a> in the last 7 days", await PageAsync(browser));
        var plan = await db.Database.SqlQueryRaw<Plan>("EXPLAIN QUERY PLAN SELECT COUNT(*) FROM \"RequestLog\" AS \"r\" WHERE \"r\".\"Refusal\" = 'country' AND \"r\".\"Timestamp\" >= {0}", 1L)
            .ToListAsync();
        Assert.Contains("IxRequestLogRefused", string.Join(' ', plan.Select(p => p.Detail)));
    }

    private sealed class Plan
    {
        public int Id { get; set; }
        public int Parent { get; set; }
        public int Notused { get; set; }
        public string Detail { get; set; } = "";
    }

    [Fact]
    public async Task An_address_is_checked_against_the_default_and_the_routes_with_a_rule_of_their_own()
    {
        LoadDatabase();
        var browser = await AdminAsync(s => s.DefaultRegion = Rule("allow", "DE"));
        Store.UpsertRoute(new RouteConfig { Host = "open.region-tab.test", Upstream = "a:1", Enabled = true, Region = Rule("off") }, null);
        Store.UpsertRoute(new RouteConfig { Host = "same.region-tab.test", Upstream = "a:1", Enabled = true, Region = Rule("allow", "AT") }, null);
        Store.UpsertRoute(new RouteConfig { Host = "off.region-tab.test", Upstream = "a:1", Enabled = false, Region = Rule("off") }, null);
        factory.Services.GetRequiredService<GeoIpDatabase>().ClearRefusal();

        var blocked = await PageAsync(browser, "&ip=8.8.8.8");
        Assert.Contains("United States: blocked by the default rule.", blocked);
        Assert.Contains("1 route decides differently:", blocked);
        Assert.Contains("open.<wbr>region-tab.<wbr>test</a>", blocked);
        Assert.DoesNotContain("same.<wbr>", blocked);
        Assert.DoesNotContain("off.<wbr>", blocked);

        var allowed = await PageAsync(browser, "&ip=81.169.145.1");
        Assert.Contains("Germany: allowed.", allowed);
        Assert.Contains("same.<wbr>region-tab.<wbr>test</a>", allowed);
        Assert.Contains("Private network: allowed.", await PageAsync(browser, "&ip=192.168.1.1"));
        Assert.Contains("No country known: blocked by the default rule.", await PageAsync(browser, "&ip=198.51.100.1"));

        var wrong = await PageAsync(browser, "&ip=" + Uri.EscapeDataString("\"><b>"));
        Assert.Contains("An IP address like 203.0.113.7.</span>", wrong);
        Assert.DoesNotContain("<li><a href=\"#Ip\"", wrong); // not a refused settings form
    }
}
