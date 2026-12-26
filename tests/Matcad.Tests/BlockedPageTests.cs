using System.Net;
using System.Text.RegularExpressions;
using Matcad.Config;
using Matcad.Controls;
using Matcad.Data;
using Matcad.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Matcad.Tests;

/// <summary>What an address may say about the time, the status and the place in a list.</summary>
public sealed class LogFilterTests
{
    [Theory]
    [InlineData(null, null, null, "24h", false)]
    [InlineData("7d", null, null, "7d", false)]
    [InlineData("forever", null, null, "all", false)]
    [InlineData("7d", 1000L, 2000L, "7d", true)]
    [InlineData("7d", 2000L, 1000L, "7d", false)] // ends before it starts
    [InlineData("7d", 1000L, null, "7d", false)]
    [InlineData("7d", -5L, 1000L, "7d", false)]
    [InlineData("7d", 1000L, long.MaxValue, "7d", false)] // no time a page could show
    public void A_period_is_one_of_the_known_or_a_real_span(string? range, long? from, long? to, string expected, bool span)
    {
        var period = LogPeriod.Of(range, from, to);

        Assert.Equal((expected, span), (period.Range, period.IsSpan));
        if (span) Assert.Equal(from, period.Start(DateTimeOffset.UtcNow));
    }

    [Theory]
    [InlineData("", "", "")]
    [InlineData("5", "5", "5xx")]
    [InlineData("504, 502,504", "502,504", "502, 504")]
    [InlineData("404", "404", "404 Not found")]
    [InlineData("BLOCKED,4", "4,blocked", "4xx, Blocked")]
    [InlineData("x,9,42,1000", "", "")]
    public void A_status_filter_keeps_only_what_is_a_status(string text, string expected, string label)
    {
        var filter = StatusFilter.Parse(text);

        Assert.Equal((expected, label, expected.Length == 0), (filter.ToString(), filter.Label, filter.IsEmpty));
    }

    [Theory]
    [InlineData("17-3", 17L, 3L)]
    [InlineData("17", null, null)]
    [InlineData("-17-3", null, null)]
    [InlineData("17-x", null, null)]
    [InlineData(null, null, null)]
    public void A_place_in_the_list_is_a_time_and_an_id(string? text, long? at, long? id)
    {
        var cursor = LogCursor.Parse(text);

        Assert.Equal((at, id), (cursor?.Timestamp, cursor?.Id));
    }

    [Theory]
    [InlineData(" 203.0.113.7 ", "203.0.113.7")]
    [InlineData("2001:DB8::1", "2001:db8::1")]
    [InlineData("1.2", null)]
    [InlineData("/a:b", null)]
    [InlineData("example.com", null)]
    public void A_whole_address_in_the_search_is_a_client(string text, string? client) => Assert.Equal(client, PageAddress.ClientIn(text));
}

/// <summary>The page "Blocked": which country had how many requests refused, by which rule, and the ways from there.</summary>
public sealed class BlockedPageTests : IDisposable
{
    private readonly ShellFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private ConfigStore Store => _factory.Services.GetRequiredService<ConfigStore>();

    private async Task<Browser> SignedInAsync(UserRole role = UserRole.Admin)
    {
        Change(s => s.SetupCompleted = true);
        using var scope = _factory.Services.CreateScope();
        var auth = scope.ServiceProvider.GetRequiredService<AuthService>();
        var name = "blocked-" + role.ToString().ToLowerInvariant();
        if (await auth.FindByLogin(name) == null) await auth.CreateUser(name, null, name + "-password", role, null);
        var browser = new Browser(_factory);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.LoginAsync(name, name + "-password")).StatusCode);
        return browser;
    }

    private void Change(Action<MatcadSettings> change)
    {
        var settings = Store.Settings.Clone();
        change(settings);
        Store.SaveSettings(settings);
    }

    private async Task StoreAsync(params (string? Refusal, string? Country, string Host, string Ip, int Count)[] requests)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MatcadDbContext>();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var i = 0;
        foreach (var r in requests)
            for (var n = 0; n < r.Count; n++)
                db.RequestLogs.Add(new RequestLog
                {
                    Host = r.Host, Path = "/x", Method = "GET", Status = r.Refusal == null ? 200 : 403, Timestamp = now - ++i * 1000, RemoteIp = r.Ip, Country = r.Country, Refusal = r.Refusal,
                });
        await db.SaveChangesAsync();
    }

    private static string Table(string html, string id) => Regex.Match(html, $"(?s)<table[^>]*id=\"{id}\".*?</table>").Value;

    private static List<string> Rows(string table) => Regex.Matches(table, "(?s)<tr>(.*?)</tr>").Skip(1)
        .Select(m => WebUtility.HtmlDecode(Regex.Replace(Regex.Replace(m.Groups[1].Value, "<[^>]+>", " "), "\\s+", " ")).Trim()).ToList();

    [Fact]
    public async Task Every_country_stands_with_what_was_blocked_and_what_was_let_through()
    {
        Change(s => s.DefaultRegion = new RegionPolicy { Mode = RegionModes.Allow, Countries = ["DE"] });
        Store.UpsertRoute(new RouteConfig { Host = "a.example.com", Upstream = "a:80", Enabled = true }, null);
        Store.UpsertRoute(new RouteConfig { Host = "b.example.com", Upstream = "b:80", Enabled = true, Region = new RegionPolicy { Mode = RegionModes.Block, Countries = ["BE"] }, BlockedIps = ["10.9.9.9"] }, null);
        var own = Store.Routes.Single(r => r.Host == "b.example.com").Id;
        await StoreAsync((Refusals.Country, "US", "a.example.com", "198.51.100.1", 6), (null, "US", "b.example.com", "198.51.100.2", 2), (Refusals.Country, "BE", "b.example.com", "198.51.100.3", 3),
            (Refusals.Address, null, "b.example.com", "10.9.9.9", 1), (null, "DE", "a.example.com", "198.51.100.4", 8));
        var browser = await SignedInAsync();

        var (response, body) = await browser.GetAsync("/Blocked");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Matches("<span class=\"mat-stat__label\">Blocked</span><span class=\"mat-stat__value\">10</span><span class=\"mat-stat__delta\">50\\.0 % of all requests</span>", body);
        var countries = Rows(Table(body, "countries-table"));
        Assert.Collection(countries, r => Assert.StartsWith("United States US 6 60.0 % 2 1 ", r), r => Assert.StartsWith("Belgium BE 3 30.0 % 0 1 ", r), r => Assert.StartsWith("No country 1 10.0 % – 1 ", r));
        Assert.Contains("href=\"/Blocked?country=BE\"", body);
        Assert.Contains("href=\"/Blocked?country=none\"", body);
        Assert.Contains("IP geolocation by DB-IP", body);
        Assert.All(Regex.Matches(body, "<td\\b[^>]*>").Select(m => m.Value), cell => Assert.Contains("data-label=", cell));

        // The rule behind it: the default once, a rule of a route with its place in the editor.
        var rules = Table(body, "rules-table");
        Assert.Collection(Rows(rules), r => Assert.StartsWith("Default country rule 6", r), r => Assert.StartsWith("Country rule b.example.com 3", r), r => Assert.StartsWith("Blocked address b.example.com 1", r));
        Assert.Contains("href=\"/Settings?tab=region\"", rules);
        Assert.Contains($"href=\"/Routes/Edit?id={own}#route-region\"", rules);
        Assert.Contains($"href=\"/Routes/Edit?id={own}#route-ips\"", rules);
    }

    [Fact]
    public async Task A_country_offers_to_be_allowed_only_while_the_default_rule_refuses_it_and_only_to_an_administrator()
    {
        Change(s => s.DefaultRegion = new RegionPolicy { Mode = RegionModes.Allow, Countries = ["DE"] });
        await StoreAsync((Refusals.Country, "US", "a.example.com", "198.51.100.1", 2), (Refusals.Country, "DE", "a.example.com", "198.51.100.2", 1));
        var admin = await SignedInAsync();
        var user = await SignedInAsync(UserRole.User);

        var (_, us) = await admin.GetAsync("/Blocked?country=us");
        var (_, de) = await admin.GetAsync("/Blocked?country=DE");
        var (_, seen) = await user.GetAsync("/Blocked?country=US");

        Assert.Contains("Country: United States", us);
        Assert.Matches("href=\"/Settings\\?tab=region&amp;country=US\">.*?Allow United States", us);
        Assert.Contains("href=\"/Statistics?country=US\"", us);
        Assert.DoesNotContain("Allow Germany", de);
        Assert.DoesNotContain("Allow United States", seen);
        Assert.DoesNotContain("href=\"/Settings", seen);
    }

    [Theory]
    [InlineData("united states", "/Blocked?country=US")]
    [InlineData("be", "/Blocked?country=BE")]
    [InlineData("198.51.100.1", "/Blocked?client=198.51.100.1")]
    [InlineData("A.example.com", "/Blocked?host=a.example.com")]
    [InlineData("https://a.example.com:8443/x?y=1", "/Blocked?host=a.example.com")]
    [InlineData("shop", "/Blocked?host=shop.example.net")]
    [InlineData("belg", "/Blocked?country=BE")]
    [InlineData("UK", "/Blocked?country=GB")]
    public async Task The_search_becomes_the_filter_it_names(string text, string expected)
    {
        await StoreAsync((null, null, "a.example.com", "10.0.0.1", 1), (null, null, "shop.example.net", "10.0.0.1", 1));
        var browser = await SignedInAsync();

        var (response, _) = await browser.GetAsync("/Blocked?q=" + Uri.EscapeDataString(text) + "&country=&reason=&host=&client="); // as the form sends it

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(expected, response.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task A_search_that_names_no_single_thing_keeps_its_text_and_offers_what_it_found()
    {
        await StoreAsync((Refusals.Country, "US", "a.example.com", "198.51.100.1", 1));
        var browser = await SignedInAsync();

        var (_, several) = await browser.GetAsync("/Blocked?q=united");
        var (_, nothing) = await browser.GetAsync("/Blocked?q=%3Cb%3Enowhere");

        Assert.Contains("Which one?", several);
        Assert.Contains("href=\"/Blocked?country=GB\"", several);
        Assert.Contains("href=\"/Blocked?country=US\"", several);
        Assert.Contains("No country, address or host \"&lt;b&gt;nowhere\"", nothing);
        Assert.Contains("value=\"&lt;b&gt;nowhere\"", nothing);
        Assert.Contains("id=\"countries-table\"", nothing); // the numbers stay
    }

    /// <summary>The number of a rule and the page behind it are the same requests, else the rule is no link.</summary>
    [Fact]
    public async Task The_link_of_a_rule_opens_exactly_what_the_rule_counted()
    {
        Change(s => s.DefaultRegion = new RegionPolicy { Mode = RegionModes.Allow, Countries = ["DE"] });
        Store.UpsertRoute(new RouteConfig { Host = "app.example.org", Upstream = "a:80", Enabled = true, BlockExploits = true }, null);
        Store.UpsertRoute(new RouteConfig { Host = "own.example.org", Upstream = "a:80", Enabled = true, Region = new RegionPolicy { Mode = RegionModes.Allow, Countries = ["FR"] } }, null);
        Store.UpsertRoute(new RouteConfig { Host = "*.wild.example.org", Wildcard = true, Upstream = "a:80", Enabled = true, BlockExploits = true }, null);
        Store.UpsertRoute(new RouteConfig { Host = "off.wild.example.org", Upstream = "a:80", Enabled = false }, null);
        await StoreAsync((Refusals.Country, "US", "app.example.org", "198.51.100.1", 4), (Refusals.Country, "US", "own.example.org", "198.51.100.1", 3),
            (Refusals.Exploit, "US", "app.example.org", "198.51.100.1", 5), (Refusals.Exploit, "US", "app.example.org:443", "198.51.100.1", 2),
            (Refusals.Exploit, "US", "x.wild.example.org", "198.51.100.1", 1), (Refusals.Exploit, "US", "off.wild.example.org", "198.51.100.1", 8));
        var browser = await SignedInAsync();

        var (_, body) = await browser.GetAsync("/Blocked");
        var rules = Table(body, "rules-table");

        Assert.Equal(["Exploit attempt *.wild.example.org 9", "Exploit attempt app.example.org 7", "Default country rule 4", "Country rule own.example.org 3"],
            Rows(rules).Select(r => r.Replace(" Open the rule", "")).Order(StringComparer.Ordinal).OrderByDescending(r => int.Parse(r.Split(' ')[^1])));
        Assert.DoesNotContain("Default country rule</a>", rules); // the filter "Country rule" would show 7
        var links = Regex.Matches(rules, "(?s)<a href=\"(/Blocked[^\"]+)\">.*?mat-table__keep-label\">([0-9]+)<").Select(m => (WebUtility.HtmlDecode(m.Groups[1].Value), m.Groups[2].Value)).ToList();
        Assert.Equal(3, links.Count);
        foreach (var (href, count) in links)
            Assert.Contains($"<span class=\"mat-stat__label\">Blocked</span><span class=\"mat-stat__value\">{count}</span>", (await browser.GetAsync(href)).Body);
    }

    [Theory]
    [InlineData("/Blocked", "Blocked")]
    [InlineData("/Statistics", "Requests")]
    public async Task The_first_bar_opens_what_it_counts_and_a_day_is_named_in_utc(string page, string figure)
    {
        await StoreAsync((Refusals.Country, "US", "a.example.com", "198.51.100.1", 3));
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MatcadDbContext>();
            var weekAgo = DateTimeOffset.UtcNow.AddDays(-7).ToUnixTimeMilliseconds();
            foreach (var at in new[] { weekAgo - 60_000, weekAgo + 60_000, weekAgo + 61_000 }) // the first one is out of the week
                db.RequestLogs.Add(new RequestLog { Host = "a.example.com", Path = "/x", Method = "GET", Status = 403, Timestamp = at, RemoteIp = "198.51.100.1", Country = "US", Refusal = Refusals.Country });
            await db.SaveChangesAsync();
        }
        var browser = await SignedInAsync();

        var (_, week) = await browser.GetAsync(page + "?range=7d");
        var first = WebUtility.HtmlDecode(Regex.Match(week, "class=\"mc-bars__bar\" tabindex=\"-1\" href=\"([^\"]+)\"").Groups[1].Value);
        var (_, bar) = await browser.GetAsync(first);
        var (_, day) = await browser.GetAsync(page + "?from=1798243200000&to=1798329600000");

        Assert.Contains($"<span class=\"mat-stat__label\">{figure}</span><span class=\"mat-stat__value\">2</span>", bar);
        Assert.Matches("<span class=\"mat-chip\"><time data-local=\"day\"[^>]*>2026-12-26</time>\\s*\\(UTC\\)", day);
    }

    [Fact]
    public async Task The_statistics_lead_to_the_refusals_also_where_their_filter_leaves_them_out()
    {
        await StoreAsync((Refusals.Country, "US", "a.example.com", "198.51.100.1", 3), (null, "US", "a.example.com", "198.51.100.2", 1));
        var browser = await SignedInAsync();

        var (_, all) = await browser.GetAsync("/Statistics");
        var (_, forbidden) = await browser.GetAsync("/Statistics?status=403");
        var (_, get) = await browser.GetAsync("/Statistics?method=GET");
        var (_, only) = await browser.GetAsync("/Statistics?status=blocked&host=a.example.com");
        var (_, ok) = await browser.GetAsync("/Statistics?status=200");

        Assert.Matches("href=\"/Blocked\">.*?<span>Blocked \\(3\\)</span>", all);
        Assert.Contains("Nothing matches", forbidden);
        Assert.Contains("<span>Blocked (3)</span>", forbidden);
        Assert.Matches("href=\"/Statistics\\?range=all&amp;status=403\">.*?Show all time", forbidden);
        Assert.Contains("<span>Blocked</span></a>", get); // the page Blocked knows no method, so no number is promised
        Assert.Contains("nothing to measure", only);
        Assert.Contains("href=\"/Logs?q=a.example.com&amp;show=blocked\"", only);
        Assert.DoesNotContain("<span>Blocked (", ok);
    }

    [Fact]
    public async Task A_client_stands_once_with_its_newest_country()
    {
        await StoreAsync((Refusals.Country, "BE", "a.example.com", "198.51.100.1", 2), (Refusals.Country, null, "a.example.com", "198.51.100.1", 1), (Refusals.Country, "US", "a.example.com", "198.51.100.1", 1));
        var browser = await SignedInAsync();

        var (_, body) = await browser.GetAsync("/Blocked");

        Assert.Single(Rows(Regex.Match(body, "(?s)<h2[^>]*>Top clients.*?</table>").Value), r => r.StartsWith("198.51.100.1", StringComparison.Ordinal) && r.Contains("BE") && r.Contains(" 4 "));
    }

    [Fact]
    public async Task Countries_can_be_turned_on_where_none_is_known_and_a_rule_of_the_route_is_changed_on_its_page()
    {
        Store.UpsertRoute(new RouteConfig { Host = "own.example.org", Upstream = "a:80", Enabled = true, BlockedIps = ["10.9.9.9"] }, null);
        await StoreAsync((Refusals.Address, null, "own.example.org", "10.9.9.9", 1));
        var browser = await SignedInAsync();

        var (_, unknown) = await browser.GetAsync("/Blocked");
        Change(s => s.DefaultRegion = new RegionPolicy { Mode = RegionModes.Allow, Countries = ["DE"] });
        Store.UpsertRoute(new RouteConfig { Id = Store.Routes.Single(r => r.Host == "own.example.org").Id, Host = "own.example.org", Upstream = "a:80", Enabled = true, Region = new RegionPolicy { Mode = RegionModes.Allow, Countries = ["FR"] } }, null);
        await StoreAsync((Refusals.Country, "US", "own.example.org", "198.51.100.1", 1));
        var (_, known) = await browser.GetAsync("/Blocked?country=US&host=own.example.org");

        Assert.Contains("Turn on countries in the log", unknown);
        Assert.DoesNotContain("Turn on countries in the log", known);
        Assert.DoesNotContain("Allow United States", known);
        Assert.Matches("href=\"/Routes/Edit\\?id=\\d+#route-region\">", known);
    }

    [Fact]
    public async Task An_empty_page_says_why_and_names_the_routes_that_are_not_logged()
    {
        var browser = await SignedInAsync();

        var (_, none) = await browser.GetAsync("/Blocked");
        Change(s => s.DefaultRegion = new RegionPolicy { Mode = RegionModes.Block, Countries = ["RU"] });
        Store.UpsertRoute(new RouteConfig { Host = "quiet.example.com", Upstream = "q:80", Enabled = true, NoLog = true }, null);
        var (_, quiet) = await browser.GetAsync("/Blocked");
        Change(s => s.RequestLogEnabled = false);
        var (_, off) = await browser.GetAsync("/Blocked");
        await StoreAsync((Refusals.Country, "RU", "a.example.com", "198.51.100.1", 1));
        var (_, old) = await browser.GetAsync("/Blocked");
        var (_, dashboard) = await browser.GetAsync("/");

        Assert.Contains("No rule blocks anything", none);
        Assert.Contains("href=\"/Settings?tab=region\"", none);
        Assert.Contains("Nothing blocked yet", quiet);
        Assert.Matches("not logged for:\\s*<a href=\"/Routes/Edit\\?id=\\d+#route-logging\">quiet\\.example\\.com</a>", quiet);
        Assert.Contains("Turn it on", off);
        Assert.Contains("What you see here was stored before.", old);
        Assert.Contains("Russia", old);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/Blocked?range=&q=&country=&reason=&host=&client=&before=")).Response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/Statistics?range=&q=&country=&status=&method=&host=&client=&before=")).Response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/Blocked?from=1&to=9223372036854775807&before=x&reason=y&country=%27")).Response.StatusCode);
        Assert.Contains("href=\"/Blocked\"", dashboard);
    }
}
