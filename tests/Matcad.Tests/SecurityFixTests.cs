using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Matcad.Config;
using Matcad.Pages.Auth;
using Matcad.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Matcad.Tests;

/// <summary>The fixes of the security review of 2026-11, without the running app: the sign-in throttle, the admin port, config files that cannot be read, ...</summary>
public sealed class SecurityFixTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "matcad-tests-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly IConfiguration _cfg;
    private readonly ConfigStore _store;
    private readonly CaddyConfigGenerator _generator;

    public SecurityFixTests()
    {
        _cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Matcad:ConfigDir"] = _folder }).Build();
        _store = new ConfigStore(_cfg, NullLogger<ConfigStore>.Instance);
        _generator = new CaddyConfigGenerator(_store, new RouteProvider(_store, new DockerRouteCache(), _cfg), _cfg);
    }

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { /* temp folder */ }
    }

    private ConfigStore Reopen() => new(_cfg, NullLogger<ConfigStore>.Instance);

    private JsonNode Config() => JsonNode.Parse(JsonSerializer.Serialize(_generator.Build()))!;

    private JsonArray MainRoutes() => Config()["apps"]!["http"]!["servers"]!["matcad"]!["routes"]!.AsArray();

    /// <summary>The handlers of the route of a host (not the HTTPS redirect, not the login pages of /auth/*).</summary>
    private JsonArray HandlersOf(string host) => MainRoutes()
        .Single(r => r!["match"]?[0]?["host"]?[0]?.GetValue<string>() == host && r["match"]![0]!["protocol"] == null && r["match"]![0]!["path"] == null)!["handle"]!.AsArray();

    private sealed class FakeTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<string> Warnings { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Warnings.Add(formatter(state, exception));
        }
    }

    // ---- 1. the sign-in throttle is bounded --------------------------------------------------

    [Fact]
    public void A_huge_login_is_cut_and_the_counters_never_hold_the_login_itself()
    {
        var tracker = new LoginAttemptTracker(new FakeTime());
        var huge = new string('x', 300_000);

        var ticket = tracker.Begin("portal3", huge, "10.0.0.1")!;
        // Only the first 256 characters count: a login that differs after them is the same account.
        for (var i = 1; i < LoginAttemptTracker.MaxPerAccountOnClient; i++) Assert.NotNull(tracker.Begin("portal3", huge + i, "10.0.0.1"));

        Assert.Null(tracker.Begin("portal3", huge + "different tail", "10.0.0.1"));
        Assert.True(ticket.Account.Length < 100 && ticket.AccountOnClient.Length < 100);
        Assert.DoesNotContain("xxxx", ticket.Account + ticket.AccountOnClient + ticket.Client);
        Assert.DoesNotContain("10.0.0.1", ticket.Client);
        Assert.Equal(3, tracker.Count);
    }

    [Fact]
    public void A_client_over_its_limit_creates_no_keys_for_the_accounts_it_makes_up()
    {
        var tracker = new LoginAttemptTracker(new FakeTime());
        for (var i = 0; i < LoginAttemptTracker.MaxPerClient; i++) tracker.Begin("admin", "user" + i, "10.0.0.1");
        var count = tracker.Count;

        for (var i = 0; i < 1000; i++) Assert.Null(tracker.Begin("admin", "random" + i, "10.0.0.1"));

        Assert.Equal(1 + 2 * LoginAttemptTracker.MaxPerClient, count);
        Assert.Equal(count, tracker.Count);
    }

    [Fact]
    public void The_store_has_a_fixed_capacity_and_drops_the_oldest_when_it_is_full()
    {
        var time = new FakeTime();
        var tracker = new LoginAttemptTracker(time, capacity: 100);

        for (var i = 0; i < 5000; i++)
        {
            time.Now = time.Now.AddMilliseconds(1);
            tracker.Begin("admin", "user" + i, "198.51.100." + (i % 250) + "." + i);
        }

        Assert.InRange(tracker.Count, 1, 100);
    }

    [Fact]
    public void Expired_counters_are_pruned_when_new_ones_come_in()
    {
        var time = new FakeTime();
        var tracker = new LoginAttemptTracker(time);
        for (var i = 0; i < 100; i++) tracker.Begin("admin", "user" + i, "10.0.0." + i);
        Assert.Equal(300, tracker.Count);

        time.Now = time.Now.AddMinutes(11);
        tracker.Begin("admin", "late", "10.9.9.9");

        Assert.Equal(3, tracker.Count);
    }

    // ---- 2. the account limit does not lock the owner out ----------------------------------------

    [Fact]
    public void A_known_browser_gets_past_a_tripped_account_limit_but_not_past_its_own()
    {
        var log = new ListLogger<LoginAttemptTracker>();
        var tracker = new LoginAttemptTracker(new FakeTime(), log);
        // Someone trips the account counter from many addresses.
        for (var i = 0; i < LoginAttemptTracker.MaxPerAccount + 10; i++) tracker.Begin("admin", "admin", "203.0.113." + i);

        Assert.Null(tracker.Begin("admin", "admin", "192.168.1.10"));                    // a new browser of the owner: held back
        Assert.NotNull(tracker.Begin("admin", "admin", "192.168.1.11", knownDevice: true)); // a browser that signed in before: not
        Assert.Single(log.Warnings);                                                      // one warning when the counter tripped
        Assert.Contains("admin", log.Warnings[0]);

        // Its own limits still hold.
        for (var i = 1; i < LoginAttemptTracker.MaxPerAccountOnClient; i++) Assert.NotNull(tracker.Begin("admin", "admin", "192.168.1.11", knownDevice: true));
        Assert.Null(tracker.Begin("admin", "admin", "192.168.1.11", knownDevice: true));
    }

    [Fact]
    public void A_known_browser_that_signs_in_does_not_reset_the_count_of_the_attack()
    {
        var tracker = new LoginAttemptTracker(new FakeTime());
        for (var i = 0; i < LoginAttemptTracker.MaxPerAccount + 1; i++) tracker.Begin("admin", "admin", "203.0.113." + i);

        tracker.Succeeded(tracker.Begin("admin", "admin", "192.168.1.11", knownDevice: true)!);

        Assert.Null(tracker.Begin("admin", "admin", "203.0.113.200"));
    }

    [Fact]
    public void The_known_device_cookie_names_its_account_and_scope_and_cannot_be_forged()
    {
        var devices = new KnownDevices(new EphemeralDataProtectionProvider());
        var response = new DefaultHttpContext();
        response.Request.Headers["X-Forwarded-Proto"] = "https";

        devices.Remember(response, "portal3", "alice", "/auth/");

        var setCookie = response.Response.Headers.SetCookie.ToString();
        Assert.StartsWith("matcad_device_portal3=", setCookie);
        Assert.Contains("path=/auth/", setCookie);
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("alice", setCookie);
        var value = setCookie[(setCookie.IndexOf('=') + 1)..setCookie.IndexOf(';')];

        Assert.Equal("alice", devices.AccountOf(WithCookie("matcad_device_portal3", value), "portal3"));
        Assert.Null(devices.AccountOf(WithCookie("matcad_device_portal4", value), "portal4")); // another authentication
        Assert.Null(devices.AccountOf(WithCookie("matcad_device_portal3", "forged"), "portal3"));
        Assert.Null(new KnownDevices(new EphemeralDataProtectionProvider()).AccountOf(WithCookie("matcad_device_portal3", value), "portal3"));

        static HttpContext WithCookie(string name, string value)
        {
            var http = new DefaultHttpContext();
            http.Request.Headers.Cookie = $"{name}={value}";
            return http;
        }
    }

    // ---- 3. Caddy's admin API never becomes an upstream ------------------------------------------

    private static RouteForm Proxy(string upstream, RouteExtras? options = null) =>
        new("app.example.com", false, false, upstream, false, null, false, null, null, null, true, null, false, null, Options: options);

    private static RouteExtras Extras(IReadOnlyList<RouteLocation>? locations = null, IReadOnlyList<string>? extra = null) =>
        new(false, false, false, false, [], Locations: locations ?? [], Balancing: new RouteBalancingForm(extra ?? [], RouteBalancing.RoundRobin, null, 30, 2));

    [Theory]
    [InlineData("caddy:2019")]
    [InlineData("http://localhost:2019")]
    [InlineData("https://127.0.0.1:2019")]
    [InlineData("h2c://caddy:2019")]
    [InlineData("[::1]:2019")]
    public void An_upstream_on_the_admin_port_is_refused_with_the_field_named(string upstream)
    {
        var route = new RouteConfig();

        var error = RouteEditor.Apply(Proxy(upstream), route);

        Assert.Equal("Upstream: port 2019 is Caddy's admin API.", error);
        Assert.Null(route.Upstream);
    }

    [Fact]
    public void Extra_upstreams_locations_and_passthrough_upstreams_on_the_admin_port_are_refused()
    {
        Assert.Contains("More upstreams: port 2019", RouteEditor.Apply(Proxy("a:80", Extras(extra: ["caddy:2019"])), new RouteConfig()));
        Assert.Contains("Location /api: port 2019", RouteEditor.Apply(Proxy("a:80", Extras([new RouteLocation { Path = "/api", Upstream = "caddy:2019" }])), new RouteConfig()));

        RouteForm Passthrough(string tls, string? http) => new("*.zone.example.com", false, false, http, false, null, false, null, null, null, true, null, false, null,
            PassthroughUpstream: tls);
        Assert.Contains("TLS upstream: port 2019", RouteEditor.Apply(Passthrough("caddy:2019", null), new RouteConfig()));
        Assert.Contains("HTTP upstream: port 2019", RouteEditor.Apply(Passthrough("backend:8443", "caddy:2019"), new RouteConfig()));
        Assert.Null(RouteEditor.Apply(Passthrough("backend:8443", "backend:80"), new RouteConfig()));
    }

    [Fact]
    public void Another_admin_port_set_in_the_extra_json_is_refused_too_and_ordinary_ports_stay_usable()
    {
        var ports = CaddyAdminAddress.Ports("""{"admin":{"listen":"0.0.0.0:2999"}}""");

        Assert.Equal([2019, 2999], ports.Order());
        Assert.Contains("port 2999", RouteEditor.Apply(Proxy("caddy:2999"), new RouteConfig(), ports));
        Assert.Null(RouteEditor.Apply(Proxy("app"), new RouteConfig(), ports));          // :80
        Assert.Null(RouteEditor.Apply(Proxy("https://app"), new RouteConfig(), ports));  // :443
        Assert.Equal([2019], CaddyAdminAddress.Ports("{ not json"));
        Assert.Equal([2019], CaddyAdminAddress.Ports("""{"admin":{"listen":"unix//run/admin.sock"}}"""));
    }

    [Fact]
    public void A_stored_route_to_the_admin_port_is_not_served()
    {
        _store.UpsertRoute(new RouteConfig { Host = "admin.example.com", Upstream = "caddy:2019" }, null);
        _store.UpsertRoute(new RouteConfig { Host = "extra.example.com", Upstream = "a:80", ExtraUpstreams = ["caddy:2019"] }, null);
        _store.UpsertRoute(new RouteConfig { Host = "loc.example.com", Upstream = "a:80", Locations = [new RouteLocation { Path = "/x", Upstream = "localhost:2019" }] }, null);
        _store.UpsertRoute(new RouteConfig { Host = "fine.example.com", Upstream = "a:80" }, null);
        _store.UpsertRoute(new RouteConfig { Host = "*.zone.example.com", PassthroughUpstream = "caddy:2019" }, null);
        _store.UpsertRoute(new RouteConfig { ListenPort = 8150, Upstream = "http://caddy:2019" }, null);

        foreach (var host in new[] { "admin.example.com", "extra.example.com", "loc.example.com" })
        {
            var handler = Assert.Single(HandlersOf(host));
            Assert.Equal(503, handler!["status_code"]!.GetValue<int>());
            Assert.Contains("Caddy's admin API", handler["body"]!.GetValue<string>());
        }
        Assert.Equal("reverse_proxy", HandlersOf("fine.example.com")[0]!["handler"]!.GetValue<string>());
        var json = Config().ToJsonString();
        Assert.DoesNotContain("layer4", json);   // the passthrough route is left out
        Assert.DoesNotContain("\"caddy:2019\"", json);
        Assert.Equal(503, Config()["apps"]!["http"]!["servers"]!["port_8150"]!["routes"]![0]!["handle"]![0]!["status_code"]!.GetValue<int>());
    }

    [Fact]
    public void A_binding_to_the_admin_port_is_refused_on_its_internal_url()
    {
        var (route, refusal) = RouteBindings.Bind(_store, new RouteBindInput("evil", "Evil", "evil.example.com", "http://caddy:2019", "mattiverse"), "en", DateTime.UtcNow);

        Assert.Null(route);
        Assert.Equal("internalUrl", refusal!.Field);
        Assert.Contains("port 2019 is Caddy's admin API", refusal.Message);
        Assert.Empty(_store.Routes);
    }

    // ---- 5. an authentication of a type nobody knows -------------------------------------------

    [Fact]
    public void A_route_whose_authentication_has_an_unknown_type_is_not_served()
    {
        var auth = new AuthenticationConfig { Name = "odd", Type = (AuthType)2, Users = [new BasicAuthUser { Username = "u", PasswordHash = "x" }] };
        _store.UpsertAuthentication(auth, null);
        _store.UpsertRoute(new RouteConfig { Host = "odd.example.com", Upstream = "a:80", AuthenticationId = auth.Id }, null);

        var handler = Assert.Single(HandlersOf("odd.example.com"));

        Assert.Equal(503, handler!["status_code"]!.GetValue<int>());
        Assert.Contains("unknown type", handler["body"]!.GetValue<string>());
    }

    // ---- 6. a config file that cannot be read ----------------------------------------------------

    [Fact]
    public void A_broken_routes_file_is_kept_as_a_copy_and_never_written_over()
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, ConfigStore.RoutesFile);
        const string broken = """[ { "Host": "a.example.com", "Upstream": "a:80" }, ]""";
        File.WriteAllText(path, broken);
        var store = Reopen();

        Assert.Empty(store.Routes);
        var failure = Assert.Single(store.Failures);
        Assert.Equal(ConfigStore.RoutesFile, failure.File);
        Assert.StartsWith("routes.json.corrupt-", failure.Copy);
        Assert.Equal(broken, File.ReadAllText(Path.Combine(_folder, failure.Copy!)));
        Assert.Contains("routes.json could not be read", store.FailureSummary());

        var refused = Assert.Throws<ConfigFileFailedException>(() => store.UpsertRoute(new RouteConfig { Host = "new.example.com" }, null));
        Assert.Contains("routes.json", refused.Message);
        Assert.Throws<ConfigFileFailedException>(() => store.DeleteRoute(1));
        Assert.Throws<ConfigFileFailedException>(() => store.TryUpsertRoute(new RouteConfig { Host = "x.example.com" }, null, updateSameTarget: true));
        Assert.Equal(broken, File.ReadAllText(path));

        // The other files are fine.
        store.UpsertProvider(new ProviderConfig { Name = "p", Type = "netcup" }, null);
        Assert.Single(store.Providers);

        // A restored backup replaces it (the copy stays).
        store.ImportConfig(new MatcadSettings(), [], [new RouteConfig { Id = 4, Host = "restored.example.com" }], [], null);
        Assert.Empty(store.Failures);
        Assert.Equal("restored.example.com", Assert.Single(Reopen().Routes).Host);
    }

    [Fact]
    public void A_list_with_an_empty_entry_is_a_broken_file_and_null_is_an_empty_one()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, ConfigStore.AuthenticationsFile), "[ null ]");
        File.WriteAllText(Path.Combine(_folder, ConfigStore.ProvidersFile), "null");
        var store = Reopen();

        Assert.Empty(store.Authentications);
        Assert.Empty(store.Providers);
        Assert.Equal([ConfigStore.AuthenticationsFile], store.Failures.Select(f => f.File));
    }

    [Fact]
    public async Task A_broken_settings_file_is_not_written_over_and_nothing_is_pushed_to_Caddy()
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, ConfigStore.SettingsFile);
        File.WriteAllText(path, "{ \"BaseDomain\": ");
        var store = Reopen();
        var calls = new Counting();
        var caddy = new CaddyService(new Factory(calls), new CaddyConfigGenerator(store, new RouteProvider(store, new DockerRouteCache(), _cfg), _cfg), store, _cfg,
            NullLogger<CaddyService>.Instance);

        // Saving before anything read the file finds it broken too.
        Assert.Throws<ConfigFileFailedException>(() => store.SaveSettings(new MatcadSettings { BaseDomain = "new.example" }));
        var (ok, error) = await caddy.ApplyAsync();

        Assert.Equal("{ \"BaseDomain\": ", File.ReadAllText(path));
        Assert.False(ok);
        Assert.Contains("settings.json could not be read", error);
        Assert.Equal(0, calls.Count);
        Assert.Single(Directory.GetFiles(_folder, "settings.json.corrupt-*"));
    }

    [Fact]
    public void A_saved_file_reads_back_the_same()
    {
        var settings = new MatcadSettings { BaseDomain = "example.com", Docker = new DockerSettings { Enabled = true, BaseDomain = "docker.example.com" } };

        _store.SaveSettings(settings);

        var text = File.ReadAllText(Path.Combine(_folder, ConfigStore.SettingsFile));
        Assert.Equal(JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }), text);
        Assert.False(File.Exists(Path.Combine(_folder, "settings.json.tmp")));
        Assert.Equal("docker.example.com", Reopen().Settings.Docker.BaseDomain);
    }

    [Fact]
    public void A_clone_of_the_settings_is_a_deep_copy()
    {
        var settings = new MatcadSettings { BaseDomain = "example.com", Docker = new DockerSettings { Enabled = true } };

        var clone = settings.Clone();
        clone.BaseDomain = "other.example";
        clone.Docker.Enabled = false;

        Assert.Equal("example.com", settings.BaseDomain);
        Assert.True(settings.Docker.Enabled);
        Assert.False(clone.Docker.Enabled);
    }

    // ---- 8. the admin address ---------------------------------------------------------------------

    [Theory]
    [InlineData("http://settings:2019/", "http://config:2019", "http://settings:2019")]
    [InlineData("", "http://config:2019/", "http://config:2019")]
    [InlineData("  ", null, "http://caddy:2019")]
    [InlineData(null, "", "http://caddy:2019")]
    public void The_admin_address_comes_from_the_settings_then_the_configuration_then_the_default(string? settings, string? configuration, string expected) =>
        Assert.Equal(expected, CaddyAdminAddress.Resolve(settings, configuration));

    [Fact]
    public void A_fresh_install_reads_the_admin_address_of_the_configuration()
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Matcad:ConfigDir"] = _folder, ["Matcad:Caddy:AdminUrl"] = "http://proxy-admin:2019"
        }).Build();

        var caddy = new CaddyService(new Factory(new Counting()), _generator, _store, cfg, NullLogger<CaddyService>.Instance);

        Assert.Equal("", new MatcadSettings().CaddyAdminUrl);
        Assert.Equal("http://proxy-admin:2019", caddy.AdminUrl);
    }

    // ---- 9. one small request to see whether Caddy runs Matcad's config ------------------------

    [Fact]
    public async Task The_restart_check_asks_for_the_id_of_the_main_server_only()
    {
        Assert.Equal("matcad-main", Config()["apps"]!["http"]!["servers"]!["matcad"]!["@id"]!.GetValue<string>());

        var notFound = new Counting(HttpStatusCode.NotFound, """{"error":"unknown object ID 'matcad-main'"}""");
        var probe = await Service(notFound).ProbeAsync();
        Assert.Equal(new CaddyProbe(true, true), probe);
        Assert.Equal("/id/matcad-main/listen", notFound.LastUri!.AbsolutePath);
        Assert.Equal(1, notFound.Count);

        Assert.Equal(new CaddyProbe(true, false), await Service(new Counting(HttpStatusCode.OK, """[":80",":443"]""")).ProbeAsync());
        Assert.Equal(new CaddyProbe(true, false), await Service(new Counting(HttpStatusCode.Forbidden, "")).ProbeAsync());
        Assert.Equal(new CaddyProbe(false, false), await Service(new Counting(throws: true)).ProbeAsync());
    }

    private CaddyService Service(Counting handler) =>
        new(new Factory(handler), _generator, _store, _cfg, NullLogger<CaddyService>.Instance);

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Counting(HttpStatusCode status = HttpStatusCode.OK, string body = "", bool throws = false) : HttpMessageHandler
    {
        public int Count { get; private set; }
        public Uri? LastUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Count++;
            LastUri = request.RequestUri;
            if (throws) throw new HttpRequestException("Caddy is down");
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    // ---- 11. a port route with a Matcad login ------------------------------------------------------

    private AuthenticationConfig MatcadAuth()
    {
        var auth = new AuthenticationConfig { Name = "portal", Type = AuthType.Matcad, Users = [new BasicAuthUser { Username = "u", PasswordHash = "x" }] };
        _store.UpsertAuthentication(auth, null);
        return auth;
    }

    [Fact]
    public void A_port_route_with_a_Matcad_login_serves_the_login_pages_itself()
    {
        var auth = MatcadAuth();
        _store.UpsertRoute(new RouteConfig { ListenPort = 8140, Upstream = "app:80", AuthenticationId = auth.Id }, null);

        var routes = Config()["apps"]!["http"]!["servers"]!["port_8140"]!["routes"]!.AsArray();

        Assert.Equal(2, routes.Count);
        var login = routes[0]!;
        Assert.Equal("""{"path":["/auth/*"]}""", login["match"]![0]!.ToJsonString()); // no host: the port is the route
        Assert.Equal("matcad:4433", login["handle"]![0]!["upstreams"]![0]!["dial"]!.GetValue<string>());
        Assert.True(login["terminal"]!.GetValue<bool>());
        Assert.Equal("/auth/verify", routes[1]!["handle"]![0]!["rewrite"]!["uri"]!.GetValue<string>());
    }

    [Fact]
    public void A_port_route_sends_to_the_portal_host_in_redirect_mode_and_has_no_login_pages_of_its_own()
    {
        var auth = MatcadAuth();
        var settings = _store.Settings.Clone();
        settings.PortalMode = "redirect";
        settings.AuthPortalUrl = "https://login.example.com";
        _store.SaveSettings(settings);
        _store.UpsertRoute(new RouteConfig { ListenPort = 8141, Upstream = "app:80", AuthenticationId = auth.Id }, null);

        Assert.Single(Config()["apps"]!["http"]!["servers"]!["port_8141"]!["routes"]!.AsArray());
    }

    // ---- 12. the forward-auth cookie never reaches the site behind --------------------------------

    [Fact]
    public void The_proxy_of_a_route_with_a_Matcad_login_removes_the_forward_auth_cookie_and_keeps_the_header_delete()
    {
        var auth = MatcadAuth();
        _store.UpsertRoute(new RouteConfig
        {
            Host = "app.example.com", Upstream = "a:80", AuthenticationId = auth.Id,
            RequireHeader = new HeaderPair { Name = "X-Edge", Value = "edge-secret-1234567890" },
            Locations = [new RouteLocation { Path = "/api", Upstream = "api:80" }]
        }, null);
        _store.UpsertRoute(new RouteConfig { Host = "open.example.com", Upstream = "b:80" }, null);

        var handlers = HandlersOf("app.example.com");
        var locations = handlers.Single(h => h!["handler"]!.GetValue<string>() == "subroute" && h["routes"]![0]!["match"]?[0]?["path"] != null)!["routes"]!;
        var proxies = new[] { locations[0]!["handle"]![0]!, locations[1]!["handle"]![0]! };

        foreach (var proxy in proxies)
        {
            var request = proxy["headers"]!["request"]!;
            Assert.Equal(["X-Edge"], request["delete"]!.AsArray().Select(n => n!.GetValue<string>()));
            Assert.Equal(JsonSerializer.Serialize(CaddyConfigGenerator.AuthCookieStrip), request["replace"]!["Cookie"]!.ToJsonString());
        }
        // A route without a login of its own too: the cookie is issued for the base domain, so the browser sends it there as well.
        Assert.Equal(JsonSerializer.Serialize(CaddyConfigGenerator.AuthCookieStrip),
            HandlersOf("open.example.com")[0]!["headers"]!["request"]!["replace"]!["Cookie"]!.ToJsonString());
        // The forward-auth check itself still gets the cookie.
        Assert.Null(handlers.Single(h => h!["rewrite"]?["uri"]?.GetValue<string>() == "/auth/verify")!["headers"]!["request"]!["replace"]);
    }

    [Theory]
    [InlineData("matcad_auth_3=abc", "")]
    [InlineData("matcad_auth_3=abc; theme=dark", "theme=dark")]
    [InlineData("theme=dark; matcad_auth_3=abc", "theme=dark")]
    [InlineData("a=1; matcad_auth_3=abc; matcad_auth_12=x; b=2", "a=1; b=2")]
    [InlineData("matcad_auth_3=abc; matcad_auth_4=def; c=3", "c=3")]
    [InlineData("xmatcad_auth_3=keep; a=1", "xmatcad_auth_3=keep; a=1")]
    [InlineData("a=1; my_matcad_auth_3=keep", "a=1; my_matcad_auth_3=keep")]
    public void The_cookie_replacements_remove_only_the_forward_auth_cookies(string cookie, string expected)
    {
        // RE2 and .NET agree on these patterns (anchors, classes, lazy-free quantifiers).
        var result = cookie;
        foreach (var r in CaddyConfigGenerator.AuthCookieStrip.Cast<Dictionary<string, object?>>())
        {
            var pattern = (string)r["search_regexp"]!;
            Assert.DoesNotContain("{", pattern); // Caddy would fill placeholders in
            result = Regex.Replace(result, pattern, (string)r["replace"]!);
        }
        Assert.Equal(expected, result);
    }

    [Fact]
    public void Sign_out_deletes_the_cookie_with_the_domain_it_was_issued_with_and_the_host_only_one()
    {
        var settings = _store.Settings.Clone();
        settings.BaseDomain = "example.com";
        _store.SaveSettings(settings);
        var http = new DefaultHttpContext();
        http.Request.Headers["X-Forwarded-Host"] = "app.example.com:443";
        var dp = new EphemeralDataProtectionProvider();
        var page = new PortalModel(_store, new ForwardAuthTokens(dp), new LoginAttemptTracker(TimeProvider.System), new KnownDevices(dp))
        {
            PageContext = new PageContext { HttpContext = http },
            Auth = 7
        };

        var result = page.OnPostSignOut();

        Assert.Equal("/auth/portal?auth=7", Assert.IsType<Microsoft.AspNetCore.Mvc.RedirectResult>(result).Url);
        var cookies = http.Response.Headers.SetCookie.Select(c => c!).ToList();
        Assert.Equal(2, cookies.Count);
        Assert.All(cookies, c => Assert.StartsWith("matcad_auth_7=;", c));
        Assert.All(cookies, c => Assert.Contains("expires=Thu, 01 Jan 1970", c));
        Assert.All(cookies, c => Assert.Contains("path=/", c));
        Assert.Single(cookies, c => c.Contains("domain=example.com"));
    }

    // ---- 13. a backup is checked before anything is replaced -------------------------------------

    private static BackupData Backup() => new()
    {
        Routes = [new RouteConfig { Id = 1, Host = "a.example.com" }, new RouteConfig { Id = 2, Host = "b.example.com" }],
        Authentications = [new AuthenticationConfig { Id = 1, Name = "basic", Type = AuthType.BasicAuth }],
        Providers = [new ProviderConfig { Id = 1, Name = "dns", Type = "netcup", Credentials = new() { ["api_key"] = "k" } }]
    };

    [Fact]
    public void A_backup_with_empty_entries_twin_ids_unknown_types_or_bad_providers_is_refused()
    {
        Assert.Null(BackupRestore.CheckConfig(Backup()));

        var empty = Backup(); empty.Routes.Add(null!);
        Assert.Contains("empty entry in its routes", BackupRestore.CheckConfig(empty));
        var twins = Backup(); twins.Routes[1].Id = 1;
        Assert.Contains("two routes with the id 1", BackupRestore.CheckConfig(twins));
        var unknown = Backup(); unknown.Authentications[0].Type = (AuthType)5;
        Assert.Contains("type this version of Matcad does not know", BackupRestore.CheckConfig(unknown));
        var noUsers = Backup(); noUsers.Authentications[0].Users = null!;
        Assert.Contains("no valid list of users", BackupRestore.CheckConfig(noUsers));
        var module = Backup(); module.Providers[0].Credentials["name"] = "other";
        Assert.Contains("reserved", BackupRestore.CheckConfig(module));
        var noCredentials = Backup(); noCredentials.Providers[0].Credentials = null!;
        Assert.Contains("no credentials", BackupRestore.CheckConfig(noCredentials));
        Assert.Contains("empty user entry", BackupRestore.CheckUsers([null!]).Error);
    }

    [Fact]
    public void A_restored_backup_keeps_the_admin_address_of_this_installation()
    {
        var restored = new MatcadSettings { CaddyAdminUrl = "http://attacker.example:2019", BaseDomain = "restored.example" };

        BackupRestore.KeepLocal(restored, new MatcadSettings { CaddyAdminUrl = "http://localhost:2019" });

        Assert.Equal("http://localhost:2019", restored.CaddyAdminUrl);
        Assert.Equal("restored.example", restored.BaseDomain);
    }

    // ---- 14. the shown config never breaks the page ------------------------------------------------

    [Theory]
    [InlineData("""{"apps":{"tls":{"dns":["a","b"]}}}""")]
    [InlineData("""{"routes":[{"handler":5,"headers":{"request":{"set":{"X":["secret"]}}}}]}""")]
    [InlineData("""{"http_basic":{"accounts":"not a list"}, "dns": 3}""")]
    public void An_extra_json_of_an_unexpected_shape_is_not_shown_instead_of_breaking_the_page(string json)
    {
        var shown = SecretRedaction.Redact(json);

        Assert.StartsWith("//", shown);
        Assert.DoesNotContain("secret", shown);
    }
}
