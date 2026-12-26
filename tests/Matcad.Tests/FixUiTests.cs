using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Matcad.Config;
using Matcad.Controls;
using Matcad.Data;
using Matcad.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Matcad.Tests;

/// <summary>
/// The whole app without its own background services (the proxy monitor, the GeoIP updater, Docker, the health checks): what the monitor saw is
/// set by the test, and nothing is downloaded. The web host is a hosted service of a type of its own and stays.
/// </summary>
public sealed class QuietFactory : WebApplicationFactory<Program>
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
        builder.ConfigureTestServices(services =>
        {
            foreach (var d in services.Where(d => d.ServiceType == typeof(IHostedService) && d.ImplementationFactory != null).ToList())
                services.Remove(d);
        });
    }

    public ConfigStore Store => Services.GetRequiredService<ConfigStore>();

    /// <summary>A browser signed in as a new account of <paramref name="role"/>, with the setup done.</summary>
    public async Task<Browser> SignedInAsync(string name, UserRole role)
    {
        var auth = Services.CreateScope().ServiceProvider.GetRequiredService<AuthService>();
        if (await auth.FindByLogin(name) == null)
            await auth.CreateUser(name, null, name + "-password", role, null);
        var settings = Store.Settings;
        settings.SetupCompleted = true;
        Store.SaveSettings(settings);
        var browser = new Browser(this);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.LoginAsync(name, name + "-password")).StatusCode);
        return browser;
    }

    /// <summary>What the proxy monitor saw at its last certificate check (its setters are its own).</summary>
    public void MonitorSaw(IReadOnlyList<CertificateCheck> checks, DateTimeOffset? at)
    {
        // As a check of the monitor would leave it: the certificates of the plan, each with the result of the name it asked for (if there is one).
        var monitor = Services.GetRequiredService<ProxyMonitor>();
        var targets = ProxyMonitor.ProbeTargets(Services.GetRequiredService<RouteProvider>().All(), Store.Providers);
        monitor.RememberCheck(targets, checks, at);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing) return;
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { /* temp folder */ }
    }
}

/// <summary>The fixes of the UI review: errors of the route editor, certificate figures, admin-only links, counts, names of the kinds of
/// authentication, routes that answer 503 because they fail closed.</summary>
public sealed class FixUiPageTests(QuietFactory factory) : IClassFixture<QuietFactory>
{
    private ConfigStore Store => factory.Store;

    private static string StatDelta(string html, string href) =>
        Regex.Match(html, $"(?s)<a class=\"mat-stat[^\"]*\" href=\"{Regex.Escape(href)}\">.*?<span class=\"mat-stat__delta\">([^<]*)</span>").Groups[1].Value;

    // ---- ui/route-editor-ghost-required ------------------------------------------------------------------

    [Fact]
    public async Task A_refused_route_shows_only_its_own_error_and_none_at_the_optional_name()
    {
        var browser = await factory.SignedInAsync("fix-route-admin", UserRole.Admin);

        var response = await browser.PostFormAsync("/Routes/Edit", "/Routes/Edit", new()
        {
            ["Name"] = "", ["Host"] = "bad host name", ["RouteType"] = "single", ["Target"] = "proxy", ["Upstream"] = "a:80", ["Enabled"] = "true",
        });
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Matches("id=\"Host-err\"[^>]*>The host must be", html);
        Assert.DoesNotMatch("<span class=\"mat-error\"[^>]*>[^<]*field is required", html); // only the page's own messages
        Assert.DoesNotMatch("<li>[^<]*field is required", html);
        Assert.Matches("<span class=\"mat-error\" id=\"Name-err\" aria-live=\"polite\"></span>", html);
        Assert.DoesNotMatch("<div class=\"mat-field is-invalid\">\\s*<label class=\"mat-label\" for=\"Name\">", html);
    }

    // ---- ui/cert-checked-but-not -------------------------------------------------------------------------

    [Fact]
    public async Task The_certificate_figures_never_call_a_certificate_checked_that_the_last_check_did_not_include()
    {
        using var site = new QuietFactory();
        site.Store.UpsertRoute(new RouteConfig { Host = "one.tile.example", Upstream = "a:80", Enabled = true }, null);
        site.Store.UpsertRoute(new RouteConfig { Host = "two.tile.example", Upstream = "a:80", Enabled = true }, null);
        var browser = await site.SignedInAsync("fix-cert-user", UserRole.User);

        // A check ran before the routes came (a fresh install): it saw nothing.
        site.MonitorSaw([], DateTimeOffset.Now.AddMinutes(-5));
        var (_, dashboard) = await browser.GetAsync("/");
        var (_, certificates) = await browser.GetAsync("/Certificates");

        Assert.Equal("2 of 2", StatDelta(dashboard, "/Certificates"));
        Assert.Contains(", 2 certificates not included", certificates);

        // One of them is in the check now.
        site.MonitorSaw([new CertificateCheck("one.tile.example", DateTimeOffset.Now.AddDays(60), null)], DateTimeOffset.Now);
        (_, dashboard) = await browser.GetAsync("/");
        (_, certificates) = await browser.GetAsync("/Certificates");
        Assert.Equal("1 of 2", StatDelta(dashboard, "/Certificates"));
        Assert.Contains(", 1 certificate not included", certificates);

        // Both: the next end, and the time of the check is theirs.
        site.MonitorSaw([new CertificateCheck("one.tile.example", DateTimeOffset.Now.AddDays(60), null),
            new CertificateCheck("two.tile.example", DateTimeOffset.Now.AddDays(40), null)], DateTimeOffset.Now);
        (_, dashboard) = await browser.GetAsync("/");
        (_, certificates) = await browser.GetAsync("/Certificates");
        Assert.StartsWith("next expires in 3", StatDelta(dashboard, "/Certificates"));
        Assert.Contains("Last check <time data-local=\"ago\"", certificates);
        Assert.DoesNotContain("not included", certificates);
    }

    [Fact]
    public void The_certificate_line_of_the_dashboard_says_what_is_not_checked_and_never_just_checked()
    {
        ProxyStatus Status(int certificates, bool checkedAtAll, int errors = 0) =>
            new(certificates, 0, null, certificates, null, errors, checkedAtAll, 0, true, null);

        Assert.Equal(("None", "no HTTPS route yet", ""), Pages.IndexModel.CertificateFigure(Status(0, true), null, 0));
        Assert.Equal(("Not checked yet", "3 of 3", ""), Pages.IndexModel.CertificateFigure(Status(3, false), null, 3));
        Assert.Equal(("Not checked yet", "3 of 3", ""), Pages.IndexModel.CertificateFigure(Status(3, true), null, 3));
        Assert.Equal(("1 failed", "of 3", "danger"), Pages.IndexModel.CertificateFigure(Status(3, true, errors: 1), 40, 1));
        Assert.Equal(("Expires soon", "the first in 5 days", "warning"), Pages.IndexModel.CertificateFigure(Status(3, true), 5, 1)); // soon wins over unchecked
        Assert.Equal(("Not checked yet", "1 of 3", ""), Pages.IndexModel.CertificateFigure(Status(3, true), 40, 1));
        Assert.Equal(("All valid", "next expires in 40 days", ""), Pages.IndexModel.CertificateFigure(Status(3, true), 40, 0));
        Assert.Equal(("Not checked yet", "3 of 3", ""), Pages.IndexModel.CertificateFigure(Status(3, true), null, 0)); // never just "checked"
        // A failure Caddy's log knows counts before the first check too.
        Assert.Equal(("1 failed", "of 3", "danger"), Pages.IndexModel.CertificateFigure(
            Status(3, false) with { CertificateProblems = [new CertificateProblem("a.example", "HTTP challenge: refused", false)] }, null, 3));
    }

    [Fact]
    public void The_rows_of_the_certificates_take_the_result_the_monitor_keeps_for_each_certificate()
    {
        var plan = CertificatePlanner.Plan(
        [
            new RouteConfig { Host = "*.rows.example", Wildcard = true, ProviderId = 1, Upstream = "a:80", Enabled = true },
            new RouteConfig { Host = "app.rows.example", Upstream = "a:80", Enabled = true },
            new RouteConfig { Host = "alone.example", Upstream = "a:80", Enabled = true },
        ], [new ProviderConfig { Id = 1, Name = "dns" }]);

        // As the monitor answers: a result per certificate of the plan (the wildcard under its *.domain name), none for one it did not check.
        var checks = new Dictionary<string, CertificateCheck>
        {
            ["*.rows.example"] = new("app.rows.example", DateTimeOffset.Now.AddDays(50), null),
        };
        var rows = Pages.Certificates.IndexModel.RowsOf(plan, name => checks.GetValueOrDefault(name));

        Assert.Equal(2, rows.Count);
        Assert.NotNull(rows.Single(r => r.Wildcard).Check);
        Assert.Null(rows.Single(r => r.Subject == "alone.example").Check);
    }

    // ---- ui/cert-covers-column ---------------------------------------------------------------------------

    [Fact]
    public async Task A_covered_host_breaks_only_after_a_dot()
    {
        Assert.Equal("cloud.<wbr>example.<wbr>com", HostText.Breakable("cloud.example.com").ToString());
        Assert.Equal("a&lt;b.<wbr>example", HostText.Breakable("a<b.example").ToString());

        var provider = new ProviderConfig { Name = "covers-dns", Type = "netcup", Credentials = new() { ["api_key"] = "k" } };
        Store.UpsertProvider(provider, null);
        Store.UpsertRoute(new RouteConfig { Host = "*.covers.example", Wildcard = true, ProviderId = provider.Id, Upstream = "a:80", Enabled = true }, null);
        Store.UpsertRoute(new RouteConfig { Host = "cloud.covers.example", Upstream = "a:80", Enabled = true }, null);
        var browser = await factory.SignedInAsync("fix-covers-user", UserRole.User);

        var (_, html) = await browser.GetAsync("/Certificates?q=covers");

        Assert.Contains("<ul class=\"mc-list mc-hosts\">", html);
        Assert.Matches("<li class=\"mat-mono\">\\s*<a href=\"/Routes/Edit\\?id=\\d+\">cloud\\.<wbr>covers\\.<wbr>example</a>\\s*</li>", html);
        Assert.DoesNotContain("mat-text-break\">cloud", html);
    }

    // ---- ui/admin-links-for-users, javascript/user-sees-admin-only-region-link ------------------------------

    [Fact]
    public async Task A_user_gets_words_where_an_administrator_gets_a_link_to_the_settings()
    {
        Store.UpsertAuthentication(new AuthenticationConfig { Name = "Links portal", Type = AuthType.Matcad }, null);
        var id = Store.Authentications.Single(a => a.Name == "Links portal").Id;
        var user = await factory.SignedInAsync("fix-links-user", UserRole.User);
        var admin = await factory.SignedInAsync("fix-links-admin", UserRole.Admin);

        // The GeoIP database is missing here: the route editor warns about it.
        var (_, routeUser) = await user.GetAsync("/Routes/Edit");
        var (_, routeAdmin) = await admin.GetAsync("/Routes/Edit");
        var (_, authUser) = await user.GetAsync($"/Authentications/Edit?id={id}");
        var (_, authAdmin) = await admin.GetAsync($"/Authentications/Edit?id={id}");

        Assert.Contains("No GeoIP database.", routeUser);
        Assert.DoesNotContain("href=\"/Settings", routeUser);
        Assert.Contains("An administrator loads it under Settings, Region.", routeUser);
        Assert.Contains("href=\"/Settings?tab=region\"", routeAdmin);
        Assert.DoesNotContain("href=\"/Settings", authUser);
        Assert.Contains("set by an administrator under Settings", authUser);
        Assert.Contains("href=\"/Settings\"", authAdmin);
    }

    // ---- ui/count-format ---------------------------------------------------------------------------------

    [Fact]
    public async Task The_count_of_a_list_has_the_thousands_separator_of_the_other_figures()
    {
        using var site = new QuietFactory();
        var browser = await site.SignedInAsync("fix-count-admin", UserRole.Admin);
        using (var scope = site.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MatcadDbContext>();
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            db.RequestLogs.AddRange(Enumerable.Range(0, 1357).Select(i => new RequestLog
            {
                Host = "count.example", Path = "/", Method = "GET", Status = 200, Timestamp = now - i * 1000L, RemoteIp = "10.0.0.1",
            }));
            await db.SaveChangesAsync();
        }

        var (_, html) = await browser.GetAsync("/Statistics");

        Assert.Contains("<span class=\"mat-toolbar__info\" aria-live=\"polite\">1,357 requests</span>", html);
    }

    // ---- ui/auth-type-labels -----------------------------------------------------------------------------

    [Fact]
    public async Task The_kinds_of_authentication_have_the_same_names_everywhere()
    {
        Store.UpsertAuthentication(new AuthenticationConfig { Name = "Labels family", Type = AuthType.BasicAuth }, null);
        Store.UpsertAuthentication(new AuthenticationConfig { Name = "Labels portal", Type = AuthType.Matcad }, null);
        var browser = await factory.SignedInAsync("fix-labels-admin", UserRole.Admin);

        var (_, editor) = await browser.GetAsync("/Routes/Edit");
        var (_, list) = await browser.GetAsync("/Authentications?q=Labels");
        var (_, edit) = await browser.GetAsync("/Authentications/Edit");

        Assert.Contains(">Labels family (Basic Auth)</option>", editor);
        Assert.Contains(">Labels portal (Matcad login)</option>", editor);
        Assert.DoesNotContain("(BasicAuth)", editor);
        Assert.Contains("<span class=\"mat-tag\">Basic Auth</span>", list);
        Assert.Contains("<span class=\"mat-tag\">Matcad login</span>", list);
        Assert.Contains("<option value=\"BasicAuth\">Basic Auth</option>", list); // the filter
        Assert.Contains("<option value=\"Matcad\">Matcad login</option>", list);
        Assert.Matches("<option value=\"BasicAuth\"[^>]*>Basic Auth \\(the browser&#x27;s own dialog\\)</option>", edit);
        Assert.Matches("<option value=\"Matcad\"[^>]*>Matcad login \\(a login page, then back\\)</option>", edit);
    }

    // ---- ui/ux-1-fail-closed-routes-invisible --------------------------------------------------------------

    [Fact]
    public async Task A_route_that_fails_closed_says_so_in_the_list_and_on_the_dashboard()
    {
        using var site = new QuietFactory();
        site.Store.UpsertAuthentication(new AuthenticationConfig { Name = "Nobody", Type = AuthType.BasicAuth }, null);
        var authId = site.Store.Authentications.Single(a => a.Name == "Nobody").Id;
        site.Store.UpsertRoute(new RouteConfig { Host = "closed.example", Upstream = "a:80", Enabled = true, AuthenticationId = authId }, null);
        site.Store.UpsertRoute(new RouteConfig { Host = "open.example", Upstream = "a:80", Enabled = true }, null);
        site.Store.UpsertRoute(new RouteConfig { Host = "off.example", Upstream = "a:80", Enabled = false, AuthenticationId = authId }, null);
        var browser = await site.SignedInAsync("fix-closed-user", UserRole.User);

        var (_, list) = await browser.GetAsync("/Routes");
        var (_, filtered) = await browser.GetAsync("/Routes?status=closed");
        var (_, dashboard) = await browser.GetAsync("/");

        var closedRow = Regex.Match(list, "(?s)<tr class=\"mat-group__item[^\"]*\">(?:(?!</tr>).)*closed\\.example(?:(?!</tr>).)*</tr>").Value;
        Assert.Contains("<span class=\"mat-pill mat-pill--error\">Answers 503</span><span class=\"mc-route__why\">The authentication &#x27;Nobody&#x27; has no users.</span>", closedRow);
        var openRow = Regex.Match(list, "(?s)<tr class=\"mat-group__item[^\"]*\">(?:(?!</tr>).)*open\\.example(?:(?!</tr>).)*</tr>").Value;
        Assert.Contains("<span class=\"mat-pill mat-pill--ok\">Active</span>", openRow);
        var offRow = Regex.Match(list, "(?s)<tr class=\"mat-group__item[^\"]*\">(?:(?!</tr>).)*off\\.example(?:(?!</tr>).)*</tr>").Value;
        Assert.Contains("<span class=\"mat-pill\">Disabled</span>", offRow); // not served at all: no 503

        Assert.Contains("closed.example", filtered);
        Assert.DoesNotContain("open.example", filtered);
        Assert.Contains("<option value=\"closed\" selected=\"selected\">Answers 503</option>", filtered);

        Assert.Contains("closed.example answers 503", dashboard);
        var closedId = site.Store.Routes.Single(r => r.Host == "closed.example").Id;
        Assert.Contains($"href=\"/Routes/Edit?id={closedId}\"", dashboard); // one route: to where it is repaired
        Assert.DoesNotContain("Nothing needs your attention", dashboard);
    }

    [Fact]
    public async Task Saving_a_basic_auth_without_users_that_routes_use_warns_that_they_answer_503()
    {
        Store.UpsertAuthentication(new AuthenticationConfig { Name = "Warn family", Type = AuthType.BasicAuth }, null);
        var id = Store.Authentications.Single(a => a.Name == "Warn family").Id;
        Store.UpsertRoute(new RouteConfig { Host = "warn.example", Upstream = "a:80", Enabled = true, AuthenticationId = id }, null);
        var browser = await factory.SignedInAsync("fix-warn-admin", UserRole.Admin);
        var url = $"/Authentications/Edit?id={id}";

        // A new user without a password is left out, so nobody is left.
        var response = await browser.PostFormPairsAsync(url, url, [
            new("Id", id.ToString()), new("Name", "Warn family"), new("Type", "BasicAuth"), new("Usernames", "anna"), new("Passwords", ""),
        ]);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var (_, page) = await browser.GetAsync("/Authentications");

        Assert.Contains("The new user &#x27;anna&#x27; has no password, so it was not saved.", page);
        Assert.Contains("&#x27;Warn family&#x27; has no users: the route that uses it answers 503 until it has one.", page);
        Assert.Contains("mat-alert--warning", page);
    }
}

/// <summary>The words of the pages say exactly what Caddy answers: for each way a route fails closed (and some that do not) the config is built
/// and the 503 compared with <see cref="FailClosed"/>.</summary>
public sealed class FailClosedTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "matcad-tests-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ConfigStore _store;
    private readonly GeoIpDatabase _geo;
    private readonly CaddyConfigGenerator _generator;

    public FailClosedTests()
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Matcad:ConfigDir"] = Path.Combine(_folder, "config"),
            ["Matcad:CaddyLogDir"] = Path.Combine(_folder, "caddy-logs"),
        }).Build();
        _store = new ConfigStore(cfg, NullLogger<ConfigStore>.Instance);
        var routes = new RouteProvider(_store, new DockerRouteCache(), cfg);
        _geo = new GeoIpDatabase(cfg, _store, routes, NullLogger<GeoIpDatabase>.Instance);
        _generator = new CaddyConfigGenerator(_store, routes, cfg, _geo);
    }

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { /* temp folder */ }
    }

    private static readonly string LongSecret = new('s', 24);

    /// <summary>Host, how the route is set up, whether it fails closed (and only for the GeoIP database).</summary>
    private void AddCases(long nobody, long people, long portal)
    {
        void Route(string host, Action<RouteConfig> setup)
        {
            var r = new RouteConfig { Host = host, Upstream = "http://app:80", Enabled = true };
            setup(r);
            _store.UpsertRoute(r, null);
        }

        Route("plain.fc.example", _ => { });
        Route("redirect.fc.example", r => { r.Upstream = null; r.FallbackUrl = "https://elsewhere.example"; });
        Route("nothing.fc.example", r => r.Upstream = null);
        Route("nobody.fc.example", r => r.AuthenticationId = nobody);
        Route("people.fc.example", r => r.AuthenticationId = people);
        Route("portal.fc.example", r => r.AuthenticationId = portal); // a Matcad login without users is no 503
        Route("gone.fc.example", r => r.AuthenticationId = 9999);
        Route("ips-bad.fc.example", r => r.AllowedIps = ["not an address"]);
        Route("ips-ok.fc.example", r => r.AllowedIps = ["10.0.0.0/8"]);
        Route("blocked-bad.fc.example", r => r.BlockedIps = ["300.1.1.1"]);
        Route("secret-short.fc.example", r => r.RequireHeader = new HeaderPair { Name = "X-Edge", Value = "short" });
        Route("secret-ok.fc.example", r => r.RequireHeader = new HeaderPair { Name = "X-Edge", Value = LongSecret });
        Route("clash.fc.example", r =>
        {
            r.RequireHeader = new HeaderPair { Name = "X-Edge", Value = LongSecret };
            r.UpstreamHeaders = [new HeaderPair { Name = "x-edge", Value = "v" }];
        });
        Route("response-bad.fc.example", r => r.ResponseHeaders = [new ResponseHeader { Name = "X-Bad", Value = "{env.SECRET}" }]);
        Route("location-bad.fc.example", r => r.Locations = [new RouteLocation { Path = "/api/*", Upstream = "api:80" }]);
        Route("admin.fc.example", r => r.Upstream = "caddy:2019");
        Route("geo.fc.example", r => r.Region = new RegionPolicy { Mode = RegionModes.Allow, Countries = ["DE"] });
        Route("geo-bad.fc.example", r => r.Region = new RegionPolicy { Mode = RegionModes.Allow, Countries = ["ZZ"] });
        Route("geo-off.fc.example", r => r.Region = new RegionPolicy { Mode = RegionModes.Off });
        Route("disabled.fc.example", r => { r.Enabled = false; r.AuthenticationId = nobody; });
        _store.UpsertRoute(new RouteConfig { Host = "", ListenPort = 8231, Upstream = "http://app:80", Enabled = true, AuthenticationId = nobody }, null);
    }

    private static bool Answers503(JsonArray handlers) =>
        handlers.Any(h => h!["handler"]?.GetValue<string>() == "static_response" && h["status_code"]?.GetValue<int>() == 503);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_pages_name_exactly_the_routes_that_Caddy_closes_with_503(bool geoIpLoaded)
    {
        if (geoIpLoaded)
        {
            Directory.CreateDirectory(_geo.Folder);
            File.WriteAllBytes(Path.Combine(_geo.Folder, "country-2026-11.mmdb"), TestMmdb.Countries());
            _geo.Refresh();
            Assert.NotNull(_geo.CaddyPath);
        }
        _store.UpsertAuthentication(new AuthenticationConfig { Name = "fc nobody", Type = AuthType.BasicAuth }, null);
        _store.UpsertAuthentication(new AuthenticationConfig { Name = "fc people", Type = AuthType.BasicAuth, Users = [new BasicAuthUser { Username = "a", PasswordHash = "$2a$10$abcdefghijklmnopqrstuv" }] }, null);
        _store.UpsertAuthentication(new AuthenticationConfig { Name = "fc portal", Type = AuthType.Matcad }, null);
        long Auth(string name) => _store.Authentications.Single(a => a.Name == name).Id;
        AddCases(Auth("fc nobody"), Auth("fc people"), Auth("fc portal"));

        var config = JsonSerializer.SerializeToNode(_generator.Build())!;
        var servers = config["apps"]!["http"]!["servers"]!;
        var hostRoutes = servers["matcad"]!["routes"]!.AsArray()
            .Where(r => r!["match"]?[0]?["protocol"] == null && r["match"]?[0]?["host"] != null && r["match"]![0]!["path"] == null)
            .ToDictionary(r => r!["match"]![0]!["host"]![0]!.GetValue<string>(), r => r!["handle"]!.AsArray());
        var check = FailClosed.For(_store, _geo);

        foreach (var route in _store.Routes)
        {
            var reason = check.Of(route);
            JsonArray? handlers = route.ListenPort > 0
                ? servers[$"port_{route.ListenPort}"]?["routes"]?.AsArray().Last()!["handle"]!.AsArray()
                : hostRoutes.GetValueOrDefault(route.Host);
            var name = route.ListenPort > 0 ? $":{route.ListenPort}" : route.Host;
            if (handlers == null)
            {
                Assert.True(reason == null, $"{name} is not served, yet the page says: {reason?.Text}");
                continue;
            }
            Assert.True(Answers503(handlers) == (reason != null), $"{name}: Caddy {(Answers503(handlers) ? "answers 503" : "serves it")}, the page says {reason?.Text ?? "served"}");
        }

        // A few by name, so the cases above are what they say.
        Assert.Equal("The authentication 'fc nobody' has no users.", check.Of(_store.Routes.Single(r => r.Host == "nobody.fc.example"))?.Text);
        Assert.Null(check.Of(_store.Routes.Single(r => r.Host == "people.fc.example")));
        Assert.Null(check.Of(_store.Routes.Single(r => r.Host == "portal.fc.example")));
        Assert.Equal("Its authentication no longer exists.", check.Of(_store.Routes.Single(r => r.Host == "gone.fc.example"))?.Text);
        Assert.Equal("Its access guard is not valid.", check.Of(_store.Routes.Single(r => r.Host == "ips-bad.fc.example"))?.Text);
        Assert.StartsWith("A stored setting is not valid: Response header", check.Of(_store.Routes.Single(r => r.Host == "response-bad.fc.example"))?.Text);
        Assert.Equal("An upstream is on the port of Caddy's admin API.", check.Of(_store.Routes.Single(r => r.Host == "admin.fc.example"))?.Text);
        Assert.Equal("Its country rule is not valid.", check.Of(_store.Routes.Single(r => r.Host == "geo-bad.fc.example"))?.Text);
        Assert.Null(check.Of(_store.Routes.Single(r => r.Host == "disabled.fc.example")));
        var geo = check.Of(_store.Routes.Single(r => r.Host == "geo.fc.example"));
        if (geoIpLoaded) Assert.Null(geo);
        else Assert.True(geo is { NeedsGeoIp: true });
        Assert.DoesNotContain(LongSecret, string.Join(" ", _store.Routes.Select(r => check.Of(r)?.Text)));
    }

    [Fact]
    public void An_invalid_default_country_rule_closes_the_routes_that_take_it()
    {
        var settings = _store.Settings;
        settings.DefaultRegion = new RegionPolicy { Mode = "sometimes" };
        _store.SaveSettings(settings);
        _store.UpsertRoute(new RouteConfig { Host = "default.fc.example", Upstream = "http://app:80", Enabled = true }, null);

        var reason = FailClosed.For(_store, _geo).Of(_store.Routes.Single());

        Assert.Equal("The default country rule (Settings, Region) is not valid.", reason?.Text);
        var config = JsonSerializer.SerializeToNode(_generator.Build())!;
        var route = config["apps"]!["http"]!["servers"]!["matcad"]!["routes"]!.AsArray()
            .Single(r => r!["match"]?[0]?["protocol"] == null && r["match"]?[0]?["host"]?[0]?.GetValue<string>() == "default.fc.example");
        Assert.True(Answers503(route!["handle"]!.AsArray()));
    }
}

/// <summary>The live log ends with a word of its own when the session ends, so the page loads again instead of showing "Off".</summary>
public sealed class FixUiStreamTests(LiveLogFactory factory) : IClassFixture<LiveLogFactory>
{
    [Fact]
    public async Task Signing_out_ends_an_open_stream_with_the_signedout_event()
    {
        var store = factory.Services.GetRequiredService<ConfigStore>();
        var settings = store.Settings;
        settings.SetupCompleted = true;
        settings.LiveLogEnabled = true;
        store.SaveSettings(settings);
        var auth = factory.Services.CreateScope().ServiceProvider.GetRequiredService<AuthService>();
        if (await auth.FindByLogin("stream-signout") == null)
            await auth.CreateUser("stream-signout", null, "stream-signout-password", UserRole.User, null);
        var browser = new Browser(factory);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.LoginAsync("stream-signout", "stream-signout-password")).StatusCode);
        var response = await browser.Client.GetAsync("/logs/stream", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // Signed out (in another tab of the same browser): the session is gone.
        Assert.Equal(HttpStatusCode.Redirect, (await browser.PostFormAsync("/Logs", "/Logout", new())).StatusCode);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var stream = await response.Content.ReadAsStreamAsync(cts.Token);
        var text = new System.Text.StringBuilder();
        var buffer = new byte[4096];
        int read;
        while ((read = await stream.ReadAsync(buffer, cts.Token)) > 0) text.Append(System.Text.Encoding.UTF8.GetString(buffer, 0, read));

        Assert.EndsWith("event: signedout\ndata: signedout\n\n", text.ToString());
        Assert.DoesNotContain("event: off", text.ToString());
    }
}
