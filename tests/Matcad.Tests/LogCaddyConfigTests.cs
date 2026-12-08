using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Matcad.Config;
using Matcad.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Matcad.Tests;

/// <summary>
/// How Caddy is told to log: the default logger (stderr) never repeats the access lines or the admin API, the access log keeps no header,
/// both switches off = no access log at all, and the routes marked "do not log" (and Matcad's own live stream) are skipped.
/// (The vars handler with log_skip, the filter deletes and the default logger's exclude were checked against a real caddy:2.)
/// </summary>
public sealed class LogCaddyConfigTests : IDisposable
{
    private const string Secret = "required-header-secret-1234";
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "matcad-tests-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly IConfiguration _cfg;
    private readonly ConfigStore _store;
    private readonly CaddyConfigGenerator _generator;

    public LogCaddyConfigTests()
    {
        _cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Matcad:ConfigDir"] = _folder }).Build();
        _store = new ConfigStore(_cfg, NullLogger<ConfigStore>.Instance);
        _generator = new CaddyConfigGenerator(_store, new RouteProvider(_store, new DockerRouteCache(), _cfg), _cfg);
    }

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { /* temp folder */ }
    }

    private JsonNode Build() => JsonSerializer.SerializeToNode(_generator.Build())!;

    private static JsonObject Servers(JsonNode config) => config["apps"]!["http"]!["servers"]!.AsObject();

    private static List<JsonNode> SiteRoutes(JsonNode config) =>
        Servers(config)["matcad"]!["routes"]!.AsArray().Where(r => r!["match"]?[0]?["protocol"] == null).Select(r => r!).ToList();

    private static List<string> Handlers(JsonNode route) => route["handle"]!.AsArray().Select(h => h!["handler"]!.GetValue<string>()).ToList();

    private static bool IsLogSkip(JsonNode? handler) => handler?["handler"]?.GetValue<string>() == "vars" && handler["log_skip"]?.GetValue<bool>() == true;

    private void Logs(bool history, bool live)
    {
        var settings = _store.Settings;
        settings.RequestLogEnabled = history;
        settings.LiveLogEnabled = live;
        _store.SaveSettings(settings);
    }

    [Fact]
    public void Both_logs_are_on_by_default_and_an_older_settings_file_keeps_them_on()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, "settings.json"), """{ "BaseDomain": "example.com", "LogRetentionDays": 7 }""");

        var settings = new ConfigStore(_cfg, NullLogger<ConfigStore>.Instance).Settings;

        Assert.True(settings.RequestLogEnabled);
        Assert.True(settings.LiveLogEnabled);
        Assert.Equal(7, settings.LogRetentionDays);
    }

    [Fact]
    public void The_access_log_drops_every_header_and_the_default_logger_repeats_nothing()
    {
        _store.UpsertRoute(new RouteConfig { Host = "a.example.com", Upstream = "a:1", RequireHeader = new HeaderPair { Name = "X-Edge", Value = Secret } }, null);
        _store.UpsertRoute(new RouteConfig { Name = "port 8100", ListenPort = 8100, Upstream = "http://app:80" }, null);

        var config = Build();
        var logs = config["logging"]!["logs"]!;

        Assert.Equal(["admin.api", "http.log.access.matcad"], logs["default"]!["exclude"]!.AsArray().Select(x => x!.GetValue<string>()));
        var access = logs["access"]!;
        Assert.Equal(1, access["writer"]!["roll_keep"]!.GetValue<int>());
        Assert.Equal(["http.log.access.matcad"], access["include"]!.AsArray().Select(x => x!.GetValue<string>()));
        var fields = access["encoder"]!["fields"]!.AsObject();
        Assert.Equal(["request>headers", "request>tls", "resp_headers"], fields.Select(f => f.Key)); // sorted: the same JSON every time
        Assert.All(fields, f => Assert.Equal("delete", f.Value!["filter"]!.GetValue<string>()));
        Assert.DoesNotContain(Secret, logs.ToJsonString());

        // Every server writes to the logger, the port servers too (they were never logged before).
        Assert.Equal("matcad", Servers(config)["matcad"]!["logs"]!["default_logger_name"]!.GetValue<string>());
        Assert.Equal("matcad", Servers(config)["port_8100"]!["logs"]!["default_logger_name"]!.GetValue<string>());
    }

    [Fact]
    public void With_both_logs_off_caddy_writes_no_access_log_at_all()
    {
        _store.UpsertRoute(new RouteConfig { Host = "a.example.com", Upstream = "a:1" }, null);
        _store.UpsertRoute(new RouteConfig { Name = "port 8100", ListenPort = 8100, Upstream = "http://app:80" }, null);
        Logs(history: false, live: false);

        var config = Build();

        var logs = config["logging"]!["logs"]!.AsObject();
        Assert.Equal(["default", "tls"], logs.Select(l => l.Key)); // stderr still leaves the admin API out; the TLS log stays (no requests in it)
        Assert.All(Servers(config), s => Assert.Null(s.Value!["logs"]));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void One_log_on_is_enough_for_caddy_to_write_it(bool history, bool live)
    {
        _store.UpsertRoute(new RouteConfig { Host = "a.example.com", Upstream = "a:1" }, null);
        Logs(history, live);

        var config = Build();

        Assert.NotNull(config["logging"]!["logs"]!["access"]);
        Assert.NotNull(Servers(config)["matcad"]!["logs"]);
    }

    [Fact]
    public void A_route_that_is_not_logged_skips_the_log_before_its_guard()
    {
        _store.UpsertAuthentication(new AuthenticationConfig { Name = "portal", Type = AuthType.Matcad }, null);
        _store.UpsertRoute(new RouteConfig
        {
            Host = "quiet.example.com", Upstream = "a:1", NoLog = true, AllowedIps = ["10.0.0.0/8"],
            AuthenticationId = _store.Authentications.Single().Id
        }, null);
        _store.UpsertRoute(new RouteConfig { Host = "loud.example.com", Upstream = "b:1" }, null);
        _store.UpsertRoute(new RouteConfig { Name = "port 8100", ListenPort = 8100, Upstream = "http://app:80", NoLog = true }, null);

        var config = Build();
        var routes = SiteRoutes(config);

        var login = routes.Single(r => r["match"]![0]!["host"]![0]!.GetValue<string>() == "quiet.example.com" && r["match"]![0]!["path"] != null);
        var site = routes.Single(r => r["match"]![0]!["host"]![0]!.GetValue<string>() == "quiet.example.com" && r["match"]![0]!["path"] == null);
        // log_skip first, then the guard (still the first handler of the route's own chain): a refusal is not logged either.
        Assert.Equal(["vars", "subroute", "reverse_proxy"], Handlers(login));
        Assert.Equal(["vars", "subroute", "reverse_proxy", "reverse_proxy"], Handlers(site));
        Assert.True(IsLogSkip(site["handle"]![0]));
        Assert.True(IsLogSkip(Servers(config)["port_8100"]!["routes"]![0]!["handle"]![0]));

        var loud = routes.Single(r => r["match"]![0]!["host"]![0]!.GetValue<string>() == "loud.example.com");
        Assert.Equal(["reverse_proxy"], Handlers(loud));
    }

    [Fact]
    public void The_redirect_to_https_of_a_route_that_is_not_logged_is_not_logged_either()
    {
        _store.UpsertRoute(new RouteConfig { Host = "*.quiet.example.com", Wildcard = true, Upstream = "a:1", NoLog = true }, null);
        _store.UpsertRoute(new RouteConfig { Host = "app.quiet.example.com", Upstream = "b:1" }, null);
        _store.UpsertRoute(new RouteConfig { Host = "loud.example.com", Upstream = "c:1" }, null);

        var routes = Servers(Build())["matcad"]!["routes"]!.AsArray();
        var skip = routes.Single(r => r!["match"]?[0]?["protocol"]?.GetValue<string>() == "http" && IsLogSkip(r["handle"]![0]));
        var redirect = routes.Single(r => r!["match"]?[0]?["protocol"]?.GetValue<string>() == "http" && r["handle"]![0]!["status_code"]?.GetValue<int>() == 308);

        // The mark comes first and is not terminal (the redirect still answers); a logged name below the quiet wildcard keeps its line.
        Assert.True(routes.IndexOf(skip) < routes.IndexOf(redirect));
        Assert.Null(skip!["terminal"]);
        Assert.Equal(["*.quiet.example.com"], skip["match"]![0]!["host"]!.AsArray().Select(h => h!.GetValue<string>()));
        Assert.Equal(["app.quiet.example.com", "loud.example.com"], skip["match"]![0]!["not"]![0]!["host"]!.AsArray().Select(h => h!.GetValue<string>()));
    }

    [Fact]
    public void Without_a_route_that_is_not_logged_there_is_no_mark_before_the_redirect()
    {
        _store.UpsertRoute(new RouteConfig { Host = "loud.example.com", Upstream = "c:1" }, null);

        var routes = Servers(Build())["matcad"]!["routes"]!.AsArray();

        Assert.DoesNotContain(routes, r => IsLogSkip(r!["handle"]![0]));
    }

    [Fact]
    public void The_plain_http_side_of_a_passthrough_route_that_is_not_logged_skips_the_log_too()
    {
        _store.UpsertRoute(new RouteConfig
        {
            Host = "*.my.example.com", PassthroughUpstream = "box:443", Upstream = "box:80", PassthroughCatchAll = true, NoLog = true
        }, null);
        var caddy = new CaddyService(new NoHttp(), _generator, _store, _cfg, NullLogger<CaddyService>.Instance);

        var routes = JsonNode.Parse(caddy.BuildJson())!["apps"]!["http"]!["servers"]!["matcad"]!["routes"]!.AsArray();

        var zone = routes.Single(r => r!["match"]?[0]?["vars_regexp"] != null)!;
        Assert.True(IsLogSkip(zone["handle"]![0]));
        var catchAll = routes.Single(r => r!["match"]?[0]?["protocol"]?.GetValue<string>() == "http" && r["match"]![0]!.AsObject().Count == 1)!;
        Assert.True(IsLogSkip(catchAll["handle"]![0]));
    }

    [Fact]
    public void Matcads_own_live_stream_is_never_logged()
    {
        var settings = _store.Settings;
        settings.MatcadHost = "matcad.example.com";
        _store.SaveSettings(settings);

        var routes = SiteRoutes(Build());

        var skip = routes.FindIndex(r => r["match"]![0]!["path"]?[0]?.GetValue<string>() == "/logs/stream");
        var system = routes.FindIndex(r => r["match"]![0]!["host"]![0]!.GetValue<string>() == "matcad.example.com" && r["match"]![0]!["path"] == null);
        Assert.True(skip >= 0 && skip == system - 1);
        Assert.Equal("matcad.example.com", routes[skip]["match"]![0]!["host"]![0]!.GetValue<string>());
        Assert.True(IsLogSkip(Assert.Single(routes[skip]["handle"]!.AsArray())));
        Assert.Null(routes[skip]["terminal"]); // marks the request and lets it go on to the system route
        Assert.Equal(["reverse_proxy"], Handlers(routes[system]));
    }

    [Fact]
    public void The_editor_keeps_do_not_log_like_the_other_options()
    {
        var route = new RouteConfig { NoLog = true };
        var form = new RouteForm("a.example.com", false, false, "a:80", false, null, false, null, null, null, true, null, false, null);

        Assert.Null(RouteEditor.Apply(form, route)); // no options: the route keeps its own
        Assert.True(route.NoLog);
        Assert.Null(RouteEditor.Apply(form with { Options = RouteEditor.OptionsOf(route) with { NoLog = false } }, route));
        Assert.False(route.NoLog);

        // A passthrough route keeps it for its plain-HTTP side.
        var passthrough = new RouteConfig { NoLog = true };
        Assert.Null(RouteEditor.Apply(new RouteForm("*.zone.example.com", false, false, "box:80", false, null, false, null, null, null, true, null, false, null,
            PassthroughUpstream: "box:443"), passthrough));
        Assert.True(passthrough.NoLog);
    }

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}

/// <summary>The switch on the route page.</summary>
public sealed class LogRoutePageTests(MatcadFactory factory) : IClassFixture<MatcadFactory>
{
    [Fact]
    public async Task The_route_page_switches_the_log_of_a_route_off_and_shows_it()
    {
        var store = factory.Services.GetRequiredService<ConfigStore>();
        var auth = factory.Services.CreateScope().ServiceProvider.GetRequiredService<AuthService>();
        if (await auth.FindByLogin("log-route-user") == null)
            await auth.CreateUser("log-route-user", null, "log-route-user-password", Matcad.Data.UserRole.User, null);
        var settings = store.Settings;
        settings.SetupCompleted = true;
        store.SaveSettings(settings);
        var browser = new Browser(factory);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.LoginAsync("log-route-user", "log-route-user-password")).StatusCode);

        var response = await browser.PostFormAsync("/Routes/Edit", "/Routes/Edit", new()
        {
            ["Host"] = "quiet.example.com", ["RouteType"] = "single", ["Target"] = "proxy", ["Upstream"] = "a:80", ["Enabled"] = "true",
            ["LogRequests"] = "false",
        });

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var route = store.Routes.Single(r => r.Host == "quiet.example.com");
        Assert.True(route.NoLog);
        var (_, html) = await browser.GetAsync($"/Routes/Edit?id={route.Id}");
        Assert.Matches("<input(?=[^>]*id=\"LogRequests\")(?![^>]*checked)[^>]*>", html);

        // A form that does not carry the switch logs (the default of every route).
        await browser.PostFormAsync("/Routes/Edit", "/Routes/Edit", new()
        {
            ["Host"] = "loud.example.com", ["RouteType"] = "single", ["Target"] = "proxy", ["Upstream"] = "a:80", ["Enabled"] = "true",
        });
        Assert.False(store.Routes.Single(r => r.Host == "loud.example.com").NoLog);
    }
}
