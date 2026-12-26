using System.Net;
using System.Text.RegularExpressions;
using Matcad.Config;
using Matcad.Data;
using Matcad.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Matcad.Tests;

/// <summary>The app with folders of its own and GeoIP downloads off (a country rule must not reach the internet in a test).</summary>
public sealed class ShellFactory : WebApplicationFactory<Program>
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "matcad-tests-" + Guid.NewGuid().ToString("N")[..8]);

    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        builder.UseSetting(Microsoft.AspNetCore.Hosting.WebHostDefaults.EnvironmentKey, "Production");
        builder.UseSetting("Matcad:DataDir", _folder);
        builder.UseSetting("Matcad:ConfigDir", Path.Combine(_folder, "config"));
        builder.UseSetting("Matcad:CaddyLogDir", Path.Combine(_folder, "caddy-logs"));
        builder.UseSetting("Matcad:ApiKey", MatcadFactory.ApiKey);
        builder.UseSetting("Matcad:Caddy:AdminUrl", "http://127.0.0.1:1");
        builder.UseSetting("Matcad:GeoIpUrl", "");
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing) return;
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { /* temp folder */ }
    }
}

/// <summary>The frame of every page (menu, the Caddy button), the dashboard and the live log page.</summary>
public sealed class ShellTests(ShellFactory factory) : IClassFixture<ShellFactory>
{
    private ConfigStore Store => factory.Services.GetRequiredService<ConfigStore>();

    private async Task<Browser> SignedInAsync(string name, UserRole role)
    {
        var settings = Store.Settings.Clone();
        settings.SetupCompleted = true;
        Store.SaveSettings(settings);
        var auth = factory.Services.CreateScope().ServiceProvider.GetRequiredService<AuthService>();
        if (await auth.FindByLogin(name) == null)
            await auth.CreateUser(name, null, name + "-password", role, null);
        var browser = new Browser(factory);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.LoginAsync(name, name + "-password")).StatusCode);
        return browser;
    }

    private void LiveLog(bool on)
    {
        var settings = Store.Settings.Clone();
        settings.LiveLogEnabled = on;
        Store.SaveSettings(settings);
    }

    private static string Menu(string body) => Regex.Match(body, "(?s)<ul class=\"mat-nav__list\">(.*?)</ul>").Groups[1].Value;

    [Fact]
    public async Task The_menu_starts_with_the_new_route_and_groups_the_rest()
    {
        var browser = await SignedInAsync("shell-admin", UserRole.Admin);

        var (_, body) = await browser.GetAsync("/Statistics");

        Assert.Contains("<html lang=\"en\" data-app=\"matcad\" data-look=\"airy\" data-density=\"compact\"", body);
        var menu = Menu(body);
        Assert.Matches("^\\s*<li><a class=\"mat-nav__item mat-nav__item--primary\" href=\"/Routes/Edit\">", menu);
        var groups = Regex.Matches(menu, "<li class=\"mat-nav__group\" role=\"presentation\">([^<]+)</li>").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(["Proxy", "Administration"], groups);
        var links = Regex.Matches(menu, "<a class=\"mat-nav__item[^\"]*\" href=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(["/Routes/Edit", "/", "/Statistics", "/Blocked", "/Logs", "/Routes", "/Authentications", "/Certificates", "/Providers",
            "/Settings", "/Settings/Users", "/Settings/Connections", "/Settings/Audit"], links);
    }

    [Theory]
    [InlineData("/Logs", "/Logs")]
    [InlineData("/Blocked", "/Blocked")]
    [InlineData("/Settings", "/Settings")]
    [InlineData("/Settings/User", "/Settings/Users")]
    [InlineData("/Settings/Audit", "/Settings/Audit")]
    [InlineData("/Routes/Edit", "/Routes")]
    [InlineData("/", "/")]
    public async Task A_page_highlights_its_own_item_and_only_that(string url, string item)
    {
        var browser = await SignedInAsync("shell-admin", UserRole.Admin);

        var (response, body) = await browser.GetAsync(url);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var current = Regex.Matches(Menu(body), "class=\"mat-nav__item is-active\" href=\"([^\"]+)\" aria-current=\"page\"").Select(m => m.Groups[1].Value);
        Assert.Equal([item], current);
    }

    [Fact]
    public async Task A_user_gets_no_system_group_and_the_caddy_state_without_a_link()
    {
        var browser = await SignedInAsync("shell-user", UserRole.User);

        var (_, body) = await browser.GetAsync("/");

        var menu = Menu(body);
        Assert.DoesNotContain("Administration", menu);
        Assert.DoesNotContain("/Settings", menu);
        Assert.DoesNotContain("/Providers", menu);
        Assert.Contains("href=\"/Logs\"", menu);
        Assert.Matches("<span class=\"[^\"]*mc-status-icon\" id=\"caddy-status\" role=\"img\" aria-label=\"Caddy [^\"]+\"", body);
        Assert.DoesNotContain("href=\"/Settings?tab=caddy\"", body);
    }

    [Fact]
    public async Task The_caddy_button_carries_a_dot_when_the_last_push_failed()
    {
        var browser = await SignedInAsync("shell-admin", UserRole.Admin);
        // Nothing listens at the admin address of the test: the push fails.
        await factory.Services.GetRequiredService<CaddyService>().ApplyAsync();

        var (_, body) = await browser.GetAsync("/Routes");

        var button = Regex.Match(body, "(?s)<a class=\"mat-btn mat-btn--ghost mat-btn--icon\" id=\"caddy-status\" href=\"/Settings\\?tab=caddy\" aria-label=\"([^\"]+)\"[^>]*>(.*?)</a>");
        Assert.True(button.Success);
        Assert.Matches("^Caddy (did not take the last configuration|cannot be reached)$", button.Groups[1].Value);
        Assert.Contains("mat-topbar__badge mat-topbar__badge--dot mat-topbar__badge--warn", button.Groups[2].Value);
        // before the page's own buttons
        Assert.True(body.IndexOf("id=\"caddy-status\"", StringComparison.Ordinal) > body.IndexOf("class=\"mat-topbar__actions\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_live_log_page_has_the_full_log_or_says_that_it_is_off()
    {
        var admin = await SignedInAsync("shell-admin", UserRole.Admin);
        var user = await SignedInAsync("shell-user", UserRole.User);

        LiveLog(true);
        var (response, on) = await admin.GetAsync("/Logs");
        LiveLog(false);
        var (_, off) = await admin.GetAsync("/Logs");
        var (_, offUser) = await user.GetAsync("/Logs");
        var (_, dashboardOff) = await user.GetAsync("/");
        LiveLog(true);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("<li aria-current=\"page\">Live log</li>", on);
        Assert.Contains("<h1>Live log</h1>", on);
        Assert.DoesNotContain("class=\"mat-page__sub\"", on); // the title says it
        Assert.Contains("id=\"log-stream\"", on);
        Assert.Contains("id=\"log-q\"", on); // the text filter of the full page
        Assert.Contains("id=\"log-pause\" aria-pressed=\"false\"", on);
        Assert.Contains("data-log-filter=\"4\"", on);
        Assert.Contains("data-log-filter=\"5\"", on);
        Assert.Contains("data-log-filter=\"blocked\"", on);
        Assert.Contains("href=\"https://db-ip.com\"", on);
        Assert.Matches("<script src=\"/js/live-log\\.js\\?v=[^\"]+\"></script>", on);

        Assert.DoesNotContain("id=\"log-stream\"", off);
        Assert.Contains("The live log is off", off);
        Assert.Contains("href=\"/Settings?tab=logs\"", off);
        Assert.Contains("The live log is off", offUser);
        Assert.DoesNotContain("href=\"/Settings?tab=logs\"", offUser);
        Assert.DoesNotContain("id=\"log-stream\"", dashboardOff);
    }

    [Fact]
    public async Task The_dashboard_guides_a_fresh_install_then_lists_what_needs_attention()
    {
        foreach (var route in Store.Routes.ToList()) Store.DeleteRoute(route.Id);
        var browser = await SignedInAsync("shell-admin", UserRole.Admin);

        var (_, fresh) = await browser.GetAsync("/");

        Assert.Contains("<div class=\"mat-stats mc-stats7\"", fresh);
        Assert.Contains("href=\"/Statistics?status=5\"", fresh);
        Assert.Contains("href=\"/Blocked\"", fresh);
        Assert.Contains("Get started", fresh);
        Assert.Contains("mat-itemlist mat-itemlist--tasks", fresh);
        Assert.Contains("Add the first route", fresh);
        Assert.DoesNotContain("Traffic, last 24 hours", fresh);
        Assert.Contains("id=\"log-stream\"", fresh); // the compact live log
        Assert.Contains("href=\"/Logs\"", fresh);
        Assert.DoesNotContain("id=\"log-q\"", fresh); // the text filter is the full page's

        // A route with a country rule while there is no GeoIP database: it answers 503, the dashboard says so.
        Store.UpsertRoute(new RouteConfig
        {
            Host = "geo.example.com", Name = "geo", Upstream = "http://geo:8080", Enabled = true,
            Region = new RegionPolicy { Mode = RegionModes.Allow, Countries = ["DE"] },
        }, null);
        var (_, used) = await browser.GetAsync("/");

        Assert.DoesNotContain("Get started", used);
        Assert.Contains("Traffic, last 24 hours", used);
        Assert.Contains("Needs attention", used);
        Assert.Contains("A route with a country rule answers 503", used);
        Assert.Contains("href=\"/Settings?tab=region\"", used);
        Assert.DoesNotContain("Nothing needs your attention", used);
    }
}

/// <summary>The bars of the dashboard: the last 24 hours, one an hour, counted back from now.</summary>
public sealed class LastDayTests : IDisposable
{
    private readonly TempDatabase _database = new();
    private readonly MatcadDbContext _db;
    private readonly long _now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private const long Minute = 60_000, Hour = 3_600_000;

    public LastDayTests()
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

    private void Add(int status, long agoMs, string? refusal = null) =>
        _db.RequestLogs.Add(new RequestLog { Host = "a.example.com", Path = "/", Method = "GET", Status = status, Timestamp = _now - agoMs, RemoteIp = "10.0.0.1", Refusal = refusal });

    [Fact]
    public async Task The_last_day_is_24_hours_with_their_server_errors()
    {
        Add(200, 5 * Minute);
        Add(502, 10 * Minute);
        Add(404, 30 * Minute); // a client error is no server error
        Add(403, 3 * Hour + 5 * Minute, Refusals.Country);
        Add(500, 23 * Hour + 50 * Minute); // the first hour
        Add(200, 25 * Hour); // older than a day
        Add(200, -2000); // stamped a moment after now: the last hour
        await _db.SaveChangesAsync();

        var hours = await new RequestLogQueries(_db).Last24HoursAsync();

        Assert.Equal(24, hours.Count);
        Assert.Equal(6, hours.Sum(h => h.Count));
        Assert.Equal(2, hours.Sum(h => h.ServerErrors));
        Assert.Equal(4, hours[23].Count);
        Assert.Equal(1, hours[23].ServerErrors);
        Assert.Equal(1, hours[20].Count);
        Assert.Equal((0, 1), (hours[23].Refused, hours[20].Refused));
        Assert.Equal(1, hours[0].ServerErrors);
        Assert.True(hours.Zip(hours.Skip(1)).All(p => p.Second.At - p.First.At == TimeSpan.FromHours(1)));
        Assert.Equal(DateTimeKind.Utc, hours[0].At.Kind);
    }
}
