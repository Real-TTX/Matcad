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
    public async Task The_search_becomes_the_filter_it_names(string text, string expected)
    {
        var browser = await SignedInAsync();

        var (response, _) = await browser.GetAsync("/Blocked?q=" + Uri.EscapeDataString(text) + "&country=&reason=&host=&client="); // as the form sends it

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(expected, response.Headers.Location!.OriginalString);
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
        Assert.Matches("not logged:\\s*<a href=\"/Routes/Edit\\?id=\\d+#route-logging\">quiet\\.example\\.com</a>", quiet);
        Assert.Contains("Turn it on", off);
        Assert.Contains("What you see here was stored before.", old);
        Assert.Contains("Russia", old);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/Blocked?range=&q=&country=&reason=&host=&client=&before=")).Response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/Statistics?range=&q=&country=&status=&method=&host=&client=&before=")).Response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/Blocked?from=1&to=9223372036854775807&before=x&reason=y&country=%27")).Response.StatusCode);
        Assert.Contains("href=\"/Blocked\"", dashboard);
    }
}
