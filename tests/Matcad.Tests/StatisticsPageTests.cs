using System.Net;
using System.Text.RegularExpressions;
using Matcad.Config;
using Matcad.Data;
using Matcad.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Matcad.Tests;

/// <summary>What the statistics page asks of the request log beyond the totals: the errors of each bar, one client.</summary>
public sealed class StatisticsQueryTests : IDisposable
{
    private readonly TempDatabase _database = new();
    private readonly MatcadDbContext _db;
    private readonly long _now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private const long Minute = 60_000, Hour = 3_600_000;

    public StatisticsQueryTests()
    {
        using (var db = _database.CreateContext())
            DatabaseBootstrapper.InitializeAsync(db, NullLogger.Instance).GetAwaiter().GetResult();
        _db = _database.CreateContext();
    }

    public void Dispose()
    {
        _db.Dispose();
        _database.Dispose();
    }

    private void Add(int status, long timestamp, string ip = "10.0.0.1") =>
        _db.RequestLogs.Add(new RequestLog { Host = "a.example.com", Status = status, Timestamp = timestamp, RemoteIp = ip, Path = "/", Method = "GET" });

    [Fact]
    public async Task Each_bar_counts_its_errors_and_one_client_can_be_chosen()
    {
        var hour = (_now / Hour - 3) * Hour; // the start of an hour three hours ago: its bar holds the first three
        Add(200, hour + 1 * Minute);
        Add(404, hour + 2 * Minute);
        Add(502, hour + 3 * Minute, ip: "10.0.0.2");
        Add(301, _now - 10 * Hour, ip: "10.0.0.2");
        Add(500, _now - 12 * Hour);
        await _db.SaveChangesAsync();
        var queries = new RequestLogQueries(_db);

        var stats = await queries.StatisticsAsync(new TrafficFilter("24h", null, null, null, null));

        Assert.Equal(5, stats.Series.Sum(b => b.Count));
        Assert.Equal(3, stats.Series.Sum(b => b.Errors)); // 404, 502 and 500: everything from 400 on
        Assert.All(stats.Series, b => Assert.InRange(b.Errors, 0, b.Count));
        var bar = stats.Series.Single(b => b.At == DateTimeOffset.FromUnixTimeMilliseconds(hour).UtcDateTime);
        Assert.Equal((3, 2), (bar.Count, bar.Errors));

        var client = await queries.StatisticsAsync(new TrafficFilter("24h", null, null, null, null, Client: " 10.0.0.2 "));
        Assert.Equal(2, client.Total);
        Assert.Equal(["10.0.0.2"], client.TopClients.Select(c => c.Key));
    }
}

/// <summary>The statistics page on a log with requests: the figures, the chart with its numbers, the drill-down links, the countries.</summary>
public sealed class StatisticsPageTests(MatcadFactory factory) : IClassFixture<MatcadFactory>
{
    private static readonly SemaphoreSlim Seeded = new(1, 1);
    private static bool _seeded;

    private async Task<Browser> SignedInAsync()
    {
        var store = factory.Services.GetRequiredService<ConfigStore>();
        var settings = store.Settings.Clone();
        settings.SetupCompleted = true;
        store.SaveSettings(settings);
        var auth = factory.Services.CreateScope().ServiceProvider.GetRequiredService<AuthService>();
        if (await auth.FindByLogin("stats-admin") == null)
            await auth.CreateUser("stats-admin", null, "stats-admin-password", UserRole.Admin, null);

        await Seeded.WaitAsync();
        try
        {
            if (!_seeded)
            {
                using var scope = factory.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<MatcadDbContext>();
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                for (var i = 0; i < 40; i++)
                    db.RequestLogs.Add(new RequestLog
                    {
                        Host = i % 4 == 0 ? "b.example.com" : "a.example.com", Path = i % 3 == 0 ? "/api" : "/", Method = "GET",
                        Status = i % 10 == 0 ? 502 : i % 7 == 0 ? 404 : 200, DurationMs = 12, Timestamp = now - i * 600_000,
                        RemoteIp = i % 2 == 0 ? "10.0.0.1" : "203.0.113.7", Country = i % 2 == 0 ? null : "DE",
                    });
                await db.SaveChangesAsync();
                _seeded = true;
            }
        }
        finally { Seeded.Release(); }

        var browser = new Browser(factory);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.LoginAsync("stats-admin", "stats-admin-password")).StatusCode);
        return browser;
    }

    [Fact]
    public async Task The_page_shows_the_figures_the_chart_with_its_numbers_and_the_shares()
    {
        var browser = await SignedInAsync();

        var (response, body) = await browser.GetAsync("/Statistics");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("aria-label=\"Breadcrumb\"", body);
        Assert.Contains("class=\"mat-stats mc-stats5\"", body);
        Assert.DoesNotContain("No requests stored yet", body);
        // The chart: errors stacked in the bars, the busiest hour in its name and caption, the numbers as a table (matcad.js repeats them as tooltips).
        var chart = Regex.Match(body, "(?s)<div class=\"mc-bars[^\"]*\" role=\"img\" aria-label=\"([^\"]+)\"(.*?)</div>\\s*</div>");
        Assert.True(chart.Success);
        Assert.Contains("Busiest hour", chart.Groups[1].Value);
        Assert.Contains("data-mc-err=", chart.Groups[2].Value);
        Assert.DoesNotContain("data-mc-err=\"\"", chart.Groups[2].Value); // a bar without errors has no stripe at all
        Assert.Matches("data-mc-at=\"[^\"]+Z\" data-mc-kind=\"(clock|datetime)\" data-mc-tip=\"6 requests, \\d errors?\"", chart.Groups[2].Value);
        Assert.Contains("<figcaption class=\"mc-chart__caption\">", body);
        Assert.Matches("<time data-local=\"(clock|datetime)\" datetime=\"\\d{4}-\\d\\d-\\d\\dT\\d\\d:00:00Z\">", body);
        Assert.Contains("<details class=\"mat-collapse\">", body);
        Assert.Contains("Show the numbers", body);
        // Status codes: one stacked meter of the total, told in words too.
        Assert.Contains("mat-meter--stack", body);
        Assert.Contains("Server error", body);
        Assert.Contains("href=\"/Statistics?status=5\"", body);
        // The tables are flush in their cards and every cell has a label for the phone.
        Assert.Contains("class=\"mat-card mat-card--flush\"", body);
        Assert.All(Regex.Matches(body, "<td\\b[^>]*>").Select(m => m.Value), cell => Assert.Contains("data-label=", cell));
        Assert.Contains("<script src=\"/js/statistics.js?v=", body);
    }

    [Fact]
    public async Task Hosts_clients_and_countries_link_to_their_filter_and_the_countries_say_where_they_come_from()
    {
        var browser = await SignedInAsync();

        var (_, body) = await browser.GetAsync("/Statistics?range=7d");

        Assert.Contains("href=\"/Statistics?range=7d&amp;host=a.example.com\"", body);
        Assert.Contains("href=\"/Statistics?range=7d&amp;client=203.0.113.7\"", body);
        Assert.Contains("href=\"/Statistics?range=7d&amp;country=DE\"", body);
        Assert.Contains("Germany", body);
        Assert.Contains("IP geolocation by DB-IP", body);
        Assert.Contains("<th scope=\"col\">Country</th>", body);
        Assert.Matches("<select class=\"mat-select\" id=\"stats-f-country\" name=\"country\"", body);
        Assert.Contains("<option value=\"DE\">Germany</option>", body);

        var (_, client) = await browser.GetAsync("/Statistics?client=203.0.113.7");
        Assert.Contains("Client: 203.0.113.7", client); // the chip that removes it
        Assert.Contains("20 requests", client);
        var (_, country) = await browser.GetAsync("/Statistics?country=de");
        Assert.Contains("Country: Germany", country);
        Assert.Contains("20 requests", country);
    }

    [Fact]
    public async Task A_filter_that_matches_nothing_offers_to_reset_the_tools()
    {
        var browser = await SignedInAsync();

        var (_, body) = await browser.GetAsync("/Statistics?host=nobody.example.com");

        Assert.Contains("Nothing matches", body);
        Assert.Contains("mat-empty mat-empty--framed", body);
        Assert.Contains("Clear search and filter", body);
        Assert.Contains("href=\"/Statistics?range=all&amp;host=nobody.example.com\"", body);
        Assert.DoesNotContain("No requests stored yet", body);
        Assert.DoesNotContain("class=\"mat-stats\"", body);
    }

    [Fact]
    public async Task The_period_is_chosen_with_one_click_and_stays_with_the_search_and_the_filters()
    {
        var browser = await SignedInAsync();

        var (_, day) = await browser.GetAsync("/Statistics?host=a.example.com");
        var (_, week) = await browser.GetAsync("/Statistics?host=a.example.com&range=7d");
        var (_, unknown) = await browser.GetAsync("/Statistics?range=forever");

        Assert.Contains("<nav class=\"mat-seg\" aria-label=\"Period\">", day);
        Assert.Matches("<a class=\"mat-seg__btn is-active\" href=\"/Statistics\\?host=a\\.example\\.com\" title=\"Last 24 hours\" aria-current=\"true\">24 h</a>", day);
        Assert.Contains("href=\"/Statistics?range=30d&amp;host=a.example.com\"", day);
        Assert.Matches("<a class=\"mat-seg__btn is-active\"[^>]*>7 d</a>", week);
        Assert.Matches("<a class=\"mat-seg__btn is-active\"[^>]*>All</a>", unknown);
        // The period is no filter: no field in the dialog, no chip; the search and the chips keep it.
        Assert.DoesNotContain("name=\"range\"", day);
        Assert.Contains("<input type=\"hidden\" name=\"range\" value=\"7d\" />", week);
        Assert.DoesNotContain("<select class=\"mat-select\" id=\"stats-f-range\"", week);
        Assert.Contains("href=\"/Statistics?range=7d\"", week); // the chip that removes the host
        var (_, nothing) = await browser.GetAsync("/Statistics?host=nobody.example.com&range=7d");
        Assert.Matches("href=\"/Statistics\\?range=7d\">Clear search and filter</a>", nothing);
    }

    [Fact]
    public async Task The_recent_requests_go_on_page_by_page_to_the_oldest()
    {
        var browser = await SignedInAsync();

        var (_, newest) = await browser.GetAsync("/Statistics?range=7d");
        var older = Regex.Match(newest, "href=\"(/Statistics\\?range=7d&amp;before=\\d+-\\d+)#recent-title\"");
        Assert.True(older.Success);
        var (_, rest) = await browser.GetAsync(WebUtility.HtmlDecode(older.Groups[1].Value));

        Assert.Equal(25, RecentRows(newest));
        Assert.Equal(15, RecentRows(rest));
        Assert.DoesNotMatch("before=\\d+-\\d+#recent-title", rest); // nothing older
        Assert.Contains("href=\"/Statistics?range=7d#recent-title\"", rest); // back to the newest
        Assert.Contains("40 requests", rest); // only the list turns its page, the figures stay
    }

    [Fact]
    public async Task An_exact_code_an_address_in_the_search_and_a_bar_are_filters_of_their_own()
    {
        var browser = await SignedInAsync();

        var (_, body) = await browser.GetAsync("/Statistics?range=7d");
        Assert.Contains("id=\"status-codes\"", body);
        Assert.Contains("href=\"/Statistics?range=7d&amp;status=502\"", body);

        var (_, bad) = await browser.GetAsync("/Statistics?status=502,504");
        Assert.Contains("Status: 502, 504", bad);
        Assert.Contains("4 requests", bad);

        var (search, _) = await browser.GetAsync("/Statistics?q=203.0.113.7");
        Assert.Equal(HttpStatusCode.Redirect, search.StatusCode);
        Assert.Equal("/Statistics?client=203.0.113.7", search.Headers.Location!.OriginalString);

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var (_, span) = await browser.GetAsync($"/Statistics?from={now - 3_300_000}&to={now + 60_000}");
        Assert.Contains("6 requests", span); // the seeded requests are ten minutes apart
        Assert.Contains($"name=\"from\" value=\"{now - 3_300_000}\"", span); // the filters keep the time
    }

    private static int RecentRows(string html) => Regex.Matches(html[html.IndexOf("id=\"recent-title\"", StringComparison.Ordinal)..], "<td data-label=\"Time\"").Count;

    [Fact]
    public async Task A_path_filters_except_the_root_and_a_chosen_host_leads_to_its_route()
    {
        var store = factory.Services.GetRequiredService<ConfigStore>();
        store.UpsertRoute(new RouteConfig { Host = "*.example.com", Wildcard = true, Upstream = "w:80", Enabled = true }, null);
        store.UpsertRoute(new RouteConfig { Host = "a.example.com", Upstream = "a:80", Enabled = true }, null);
        var (wildcard, own) = (store.Routes.Single(r => r.Host == "*.example.com").Id, store.Routes.Single(r => r.Host == "a.example.com").Id);
        var browser = await SignedInAsync();

        var (_, everything) = await browser.GetAsync("/Statistics");
        var (_, a) = await browser.GetAsync("/Statistics?host=a.example.com");
        var (_, b) = await browser.GetAsync("/Statistics?host=b.example.com");
        var (_, other) = await browser.GetAsync("/Statistics?host=other.example.org");

        Assert.Contains("<a href=\"/Statistics?q=%2fapi\">/api</a>", everything);
        Assert.DoesNotContain("href=\"/Statistics?q=%2f\"", everything); // "contains /" is every request
        Assert.DoesNotContain("Open the route", everything);
        Assert.Matches($"href=\"/Routes/Edit\\?id={own}\">.*?Open the route", a);
        Assert.Matches($"href=\"/Routes/Edit\\?id={wildcard}\">.*?Open the route", b);
        Assert.DoesNotContain("Open the route", other);
    }
}

/// <summary>The statistics page before anything is stored, with the request log off, and with nothing in the last day.</summary>
public sealed class StatisticsEmptyPageTests(MatcadFactory factory) : IClassFixture<MatcadFactory>
{
    private void Settings(Action<MatcadSettings> change)
    {
        var store = factory.Services.GetRequiredService<ConfigStore>();
        var settings = store.Settings.Clone();
        settings.SetupCompleted = true;
        change(settings);
        store.SaveSettings(settings);
    }

    [Fact]
    public async Task Nothing_stored_yet_is_told_apart_from_nothing_in_the_last_day()
    {
        Settings(_ => { });
        var auth = factory.Services.CreateScope().ServiceProvider.GetRequiredService<AuthService>();
        await auth.CreateUser("stats-empty", null, "stats-empty-password", UserRole.Admin, null);
        var browser = new Browser(factory);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.LoginAsync("stats-empty", "stats-empty-password")).StatusCode);

        var (_, fresh) = await browser.GetAsync("/Statistics");
        Settings(s => s.RequestLogEnabled = false);
        var (_, off) = await browser.GetAsync("/Statistics");
        Settings(s => s.RequestLogEnabled = true);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MatcadDbContext>();
            db.RequestLogs.Add(new RequestLog
            {
                Host = "old.example.com", Path = "/", Method = "GET", Status = 200, RemoteIp = "10.0.0.1",
                Timestamp = DateTimeOffset.UtcNow.AddDays(-3).ToUnixTimeMilliseconds(),
            });
            await db.SaveChangesAsync();
        }
        var (_, older) = await browser.GetAsync("/Statistics");

        Assert.Contains("No requests stored yet", fresh);
        Assert.Contains("mat-empty mat-empty--framed", fresh);
        Assert.DoesNotContain("class=\"mat-toolbar\"", fresh); // no tools for an empty log
        Assert.DoesNotContain("Nothing matches", fresh);

        Assert.Contains("The request history is off, so no request is stored", off);
        Assert.Contains("href=\"/Settings?tab=logs\"", off);

        Assert.Contains("No requests in the last 24 hours", older);
        Assert.DoesNotContain("Nothing matches", older); // no filter is in effect, only the period
        Assert.DoesNotContain("Clear search and filter", older);
        Assert.Contains("href=\"/Statistics?range=all\"", older);
        Assert.Contains("class=\"mat-toolbar\"", older);
    }
}
