using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Matcad.Config;
using Matcad.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Matcad.Tests;

/// <summary>The rules of a country rule: modes, codes, the default and who takes it.</summary>
public sealed class RegionRuleTests
{
    private static RegionPolicy Policy(string mode, params string[] countries) => new() { Mode = mode, Countries = countries.ToList() };

    [Fact]
    public void Codes_are_trimmed_upper_cased_deduplicated_and_sorted()
    {
        var (region, error) = RouteGuards.NormalizeRegion(Policy("Allow ", " de", "at", "DE", "", "ch"));

        Assert.Null(error);
        Assert.Equal(RegionModes.Allow, region!.Mode);
        Assert.Equal(["AT", "CH", "DE"], region.Countries);
        Assert.True(region.AllowPrivate);
    }

    [Theory]
    [InlineData("ZZ", "not a known country code")]
    [InlineData("DEU", "not a country code")]
    [InlineData("d1", "not a country code")]
    [InlineData("dı", "not a country code")] // a dotless i upper-cases to I under the invariant culture: checked before
    [InlineData("ÄT", "not a country code")]
    public void An_unknown_or_malformed_code_is_refused_with_the_field(string code, string reason)
    {
        var (region, error) = RouteGuards.NormalizeRegion(Policy("block", "DE", code));

        Assert.Null(region);
        Assert.StartsWith("Countries:", error);
        Assert.Contains(reason, error);
    }

    [Theory]
    [InlineData("allow", "that may connect")]
    [InlineData("block", "to block")]
    public void A_rule_without_a_country_is_refused(string mode, string reason)
    {
        var (_, error) = RouteGuards.NormalizeRegion(Policy(mode, " ", ""));

        Assert.Contains(reason, error);
    }

    [Fact]
    public void Default_and_off_are_no_rule_of_their_own_and_other_modes_are_refused()
    {
        Assert.Equal((null, null), RouteGuards.NormalizeRegion(null));
        Assert.Equal((null, null), RouteGuards.NormalizeRegion(Policy("default", "DE")));
        Assert.Equal((null, null), RouteGuards.NormalizeRegion(Policy("", "DE")));
        var (off, offError) = RouteGuards.NormalizeRegion(Policy("OFF", "DE"));
        Assert.Null(offError);
        Assert.Equal(RegionModes.Off, off!.Mode);
        Assert.Empty(off.Countries);
        Assert.Contains("off, allow or block", RouteGuards.NormalizeRegion(Policy("deny", "DE")).Error);
    }

    [Fact]
    public void The_table_has_every_ISO_code_and_Kosovo()
    {
        Assert.Equal(250, Countries.Names.Count);
        Assert.Equal("Germany", Countries.NameOf("DE"));
        Assert.Equal("Kosovo", Countries.NameOf("XK"));
        Assert.All(Countries.Names.Keys, code => Assert.Matches("^[A-Z]{2}$", code));
    }

    [Fact]
    public void A_route_takes_its_own_rule_else_the_default_and_the_system_and_passthrough_routes_take_none()
    {
        var settings = new MatcadSettings { DefaultRegion = Policy("allow", "DE") };

        Assert.Equal(["DE"], RouteGuards.EffectiveRegion(new RouteConfig { Host = "a.example.com" }, settings)!.Countries);
        Assert.Equal(["RU"], RouteGuards.EffectiveRegion(new RouteConfig { Region = Policy("block", "RU") }, settings)!.Countries);
        Assert.Equal(["DE"], RouteGuards.EffectiveRegion(new RouteConfig { Region = Policy("default") }, settings)!.Countries);
        Assert.Null(RouteGuards.EffectiveRegion(new RouteConfig { Region = Policy("off") }, settings));
        Assert.Null(RouteGuards.EffectiveRegion(new RouteConfig { Source = "system" }, settings));
        Assert.Equal(["RU"], RouteGuards.EffectiveRegion(new RouteConfig { Source = "system", Region = Policy("block", "RU") }, settings)!.Countries);
        Assert.Equal(["DE"], RouteGuards.EffectiveRegion(new RouteConfig { Source = "docker" }, settings)!.Countries);
        Assert.Null(RouteGuards.EffectiveRegion(new RouteConfig { Host = "*.zone.example.com", PassthroughUpstream = "b:443", Region = Policy("block", "RU") }, settings));
        Assert.Null(RouteGuards.EffectiveRegion(new RouteConfig(), new MatcadSettings()));
    }

    [Fact]
    public void A_rule_reads_in_a_few_words()
    {
        Assert.Equal("Only AT, DE and private networks", Countries.Describe(Policy("allow", "de", "at")));
        Assert.Equal("All but CN, RU", Countries.Describe(Policy("block", "RU", "CN")));
        Assert.Equal("No rule", Countries.Describe(null));
        Assert.Equal("An invalid country rule", Countries.Describe(Policy("allow", "ZZ")));
    }

    [Fact]
    public void A_backup_with_an_invalid_default_is_refused_and_a_valid_one_is_normalised()
    {
        Assert.Contains("country rule", BackupRestore.CheckSettings(new MatcadSettings { DefaultRegion = Policy("allow", "XX") }));
        Assert.Contains("country rule", BackupRestore.CheckSettings(new MatcadSettings { DefaultRegion = Policy("allow") }));

        var settings = new MatcadSettings { DefaultRegion = Policy("block", "ru", "cn") };
        Assert.Null(BackupRestore.CheckSettings(settings));
        Assert.Equal(["CN", "RU"], settings.DefaultRegion!.Countries);
        Assert.Null(BackupRestore.CheckSettings(new MatcadSettings()));
    }
}

/// <summary>The editor, the bindings and passthrough: every writer keeps the rule a route has, and a passthrough route has none.</summary>
public sealed class RegionEditorTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "matcad-tests-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ConfigStore _store;

    public RegionEditorTests()
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Matcad:ConfigDir"] = _folder }).Build();
        _store = new ConfigStore(cfg, NullLogger<ConfigStore>.Instance);
    }

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { /* temp folder */ }
    }

    private static RouteForm Proxy(string host, RouteExtras? extras = null) =>
        new(host, false, false, "backend:80", false, null, false, null, null, null, true, null, false, null, Options: extras);

    private static RouteExtras With(RegionPolicy? region) => new(false, false, false, false, [], Region: region);

    [Fact]
    public void The_editor_normalises_the_rule_and_refuses_an_invalid_one_without_changing_the_route()
    {
        var route = new RouteConfig();
        Assert.Null(RouteEditor.Apply(Proxy("a.example.com", With(new RegionPolicy { Mode = "allow", Countries = ["de", " at", "DE"], AllowPrivate = false })), route));
        Assert.Equal(["AT", "DE"], route.Region!.Countries);
        Assert.False(route.Region.AllowPrivate);

        var error = RouteEditor.Apply(Proxy("b.example.com", With(new RegionPolicy { Mode = "allow", Countries = ["QQ"] })), route);

        Assert.Contains("Countries", error);
        Assert.Equal("a.example.com", route.Host);
        Assert.Equal(["AT", "DE"], route.Region!.Countries);
    }

    [Fact]
    public void Without_a_rule_in_the_form_the_route_keeps_its_own_and_default_gives_it_up()
    {
        var route = new RouteConfig { Region = new RegionPolicy { Mode = "block", Countries = ["RU"] } };

        Assert.Null(RouteEditor.Apply(Proxy("a.example.com"), route)); // no options at all: those of the route
        Assert.Equal(["RU"], route.Region!.Countries);
        Assert.Null(RouteEditor.Apply(Proxy("a.example.com", With(null)), route)); // options without a rule: the route's
        Assert.Equal(["RU"], route.Region!.Countries);
        Assert.Equal(["RU"], RouteEditor.OptionsOf(route).Region!.Countries);

        Assert.Null(RouteEditor.Apply(Proxy("a.example.com", With(new RegionPolicy { Mode = "default" })), route));
        Assert.Null(route.Region);
    }

    [Fact]
    public void A_route_that_becomes_a_passthrough_route_loses_its_rule()
    {
        var route = new RouteConfig { Host = "*.zone.example.com", Region = new RegionPolicy { Mode = "block", Countries = ["RU"] } };

        var error = RouteEditor.Apply(new RouteForm("*.zone.example.com", false, false, null, false, null, false, null, null, null, true, null, false, null,
            PassthroughUpstream: "backend:8443"), route);

        Assert.Null(error);
        Assert.True(route.IsPassthrough);
        Assert.Null(route.Region);
    }

    [Fact]
    public void A_binding_that_moves_its_route_keeps_the_rule_an_administrator_set()
    {
        var (bound, refusal) = RouteBindings.Bind(_store, new RouteBindInput("matdrive", "MatDrive", "drive.example.com", "http://drive:4810", "mattiverse"), "en", DateTime.UtcNow);
        Assert.Null(refusal);
        var stored = _store.Routes.Single(r => r.Id == bound!.Id);
        stored.Region = new RegionPolicy { Mode = "allow", Countries = ["DE"] };
        _store.UpsertRoute(stored, null);

        var (moved, again) = RouteBindings.Bind(_store, new RouteBindInput("matdrive", "MatDrive", "files.example.com", "http://drive:4811", "mattiverse"), "en", DateTime.UtcNow);

        Assert.Null(again);
        var route = _store.Routes.Single(r => r.Id == moved!.Id);
        Assert.Equal("files.example.com", route.Host);
        Assert.Equal(["DE"], route.Region!.Countries);
    }
}

/// <summary>The country rule in the Caddy config: the refusal after the other guards, 503 without the database, the default, and what it does not cover.</summary>
public sealed class RegionConfigTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "matcad-tests-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly IConfiguration _cfg;
    private readonly ConfigStore _store;
    private readonly RouteProvider _routes;
    private readonly GeoIpDatabase _geo;
    private readonly CaddyConfigGenerator _generator;

    public RegionConfigTests()
    {
        _cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Matcad:ConfigDir"] = Path.Combine(_folder, "config"),
            ["Matcad:CaddyLogDir"] = Path.Combine(_folder, "caddy-logs"),
        }).Build();
        _store = new ConfigStore(_cfg, NullLogger<ConfigStore>.Instance);
        _routes = new RouteProvider(_store, new DockerRouteCache(), _cfg);
        _geo = new GeoIpDatabase(_cfg, _store, _routes, NullLogger<GeoIpDatabase>.Instance);
        _generator = new CaddyConfigGenerator(_store, _routes, _cfg, _geo);
    }

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { /* temp folder */ }
    }

    private string LoadDatabase()
    {
        Directory.CreateDirectory(_geo.Folder);
        File.WriteAllBytes(Path.Combine(_geo.Folder, "country-2026-11.mmdb"), TestMmdb.Countries());
        _geo.Refresh();
        return _geo.CaddyPath!;
    }

    private JsonNode Build(CaddyConfigGenerator? generator = null) => JsonSerializer.SerializeToNode((generator ?? _generator).Build())!;

    private static JsonArray Routes(JsonNode config) => config["apps"]!["http"]!["servers"]!["matcad"]!["routes"]!.AsArray();

    private JsonArray HandlersOf(string host, CaddyConfigGenerator? generator = null) =>
        Routes(Build(generator)).Where(r => r!["match"]?[0]?["protocol"] == null)
            .Single(r => r!["match"]![0]!["host"]![0]!.GetValue<string>() == host && r["match"]![0]!["path"] == null)!["handle"]!.AsArray();

    private static List<string> Names(JsonArray handlers) => handlers.Select(h => h!["handler"]!.GetValue<string>()).ToList();

    private void Route(string host, RegionPolicy? region, Action<RouteConfig>? more = null)
    {
        var route = new RouteConfig { Host = host, Upstream = "http://app:80", Enabled = true, Region = region };
        more?.Invoke(route);
        _store.UpsertRoute(route, null);
    }

    private void Default(RegionPolicy? region)
    {
        var settings = _store.Settings;
        settings.DefaultRegion = region;
        _store.SaveSettings(settings);
    }

    private static string Message(JsonNode handler) => handler["body"]!.GetValue<string>();

    [Fact]
    public void An_allow_rule_refuses_every_address_that_is_neither_private_nor_from_a_listed_country()
    {
        var db = LoadDatabase();
        Route("a.example.com", new RegionPolicy { Mode = "allow", Countries = ["DE", "at"] });

        var handlers = HandlersOf("a.example.com");

        Assert.Equal(["subroute", "reverse_proxy"], Names(handlers));
        var expected = JsonNode.Parse($$$"""
            {"match":[{"not":[
              {"client_ip":{"ranges":["127.0.0.0/8","10.0.0.0/8","172.16.0.0/12","192.168.0.0/16","100.64.0.0/10","169.254.0.0/16","::1/128","fc00::/7","fe80::/10"]}},
              {"maxmind_geolocation":{"db_path":{{{JsonSerializer.Serialize(db)}}},"allow_countries":["AT","DE"]}}]}],
             "handle":[{"handler":"log_append","key":"matcad_refused","value":"country"},{"handler":"static_response","status_code":403}],"terminal":true}
            """);
        Assert.True(JsonNode.DeepEquals(expected, Assert.Single(handlers[0]!["routes"]!.AsArray())), handlers[0]!.ToJsonString());
        Assert.DoesNotContain("private_ranges", Build().ToJsonString()); // Caddy expands that shortcut in a Caddyfile only
    }

    [Fact]
    public void A_block_rule_names_the_denied_countries_and_without_private_networks_only_the_lookup_decides()
    {
        LoadDatabase();
        Route("b.example.com", new RegionPolicy { Mode = "block", Countries = ["RU", "CN"], AllowPrivate = false });

        var refusal = HandlersOf("b.example.com")[0]!["routes"]![0]!;

        var sets = refusal["match"]![0]!["not"]!.AsArray();
        var geo = Assert.Single(sets)!["maxmind_geolocation"]!;
        Assert.Equal(["CN", "RU"], geo["deny_countries"]!.AsArray().Select(c => c!.GetValue<string>()));
        Assert.Null(geo["allow_countries"]);
    }

    [Fact]
    public void The_country_refusal_comes_after_the_address_and_header_refusals()
    {
        LoadDatabase();
        Route("all.example.com", new RegionPolicy { Mode = "allow", Countries = ["DE"] }, r =>
        {
            r.AllowedIps = ["10.0.0.0/8"];
            r.BlockedIps = ["10.9.0.0/16"];
            r.RequireHeader = new HeaderPair { Name = "X-Edge", Value = "edge-secret-1234567890" };
        });

        var refusals = HandlersOf("all.example.com")[0]!["routes"]!.AsArray();

        Assert.Equal(4, refusals.Count);
        Assert.NotNull(refusals[0]!["match"]![0]!["not"]![0]!["remote_ip"]);
        Assert.NotNull(refusals[1]!["match"]![0]!["remote_ip"]);
        Assert.NotNull(refusals[2]!["match"]![0]!["not"]![0]!["header"]);
        Assert.NotNull(refusals[3]!["match"]![0]!["not"]![1]!["maxmind_geolocation"]);
    }

    [Fact]
    public void Without_the_database_a_route_with_a_rule_answers_503_and_its_other_guards_still_come_first()
    {
        Route("c.example.com", new RegionPolicy { Mode = "allow", Countries = ["DE"] });
        Route("d.example.com", new RegionPolicy { Mode = "allow", Countries = ["DE"] }, r => r.AllowedIps = ["10.0.0.0/8"]);
        Route("e.example.com", null);

        var plain = HandlersOf("c.example.com");
        Assert.Equal(503, Assert.Single(plain)!["status_code"]!.GetValue<int>());
        Assert.Equal(CaddyConfigGenerator.RegionUnavailable, Message(plain[0]!));
        var guarded = HandlersOf("d.example.com");
        Assert.Equal(["subroute", "static_response"], Names(guarded));
        Assert.Equal(503, guarded[1]!["status_code"]!.GetValue<int>());
        Assert.DoesNotContain("maxmind_geolocation", guarded.ToJsonString());
        Assert.Equal(["reverse_proxy"], Names(HandlersOf("e.example.com"))); // no rule: served as always

        // A generator without a database service at all (the tests' default) closes the route the same way.
        var bare = new CaddyConfigGenerator(_store, _routes, _cfg);
        Assert.Equal(CaddyConfigGenerator.RegionUnavailable, Message(Assert.Single(HandlersOf("c.example.com", bare))!));
    }

    [Fact]
    public void The_login_pages_of_a_host_with_a_rule_are_closed_too()
    {
        _store.UpsertAuthentication(new AuthenticationConfig { Name = "portal", Type = AuthType.Matcad }, null);
        var auth = _store.Authentications.Single();
        Route("login.example.com", new RegionPolicy { Mode = "allow", Countries = ["DE"] }, r => r.AuthenticationId = auth.Id);

        JsonArray AuthRoute() => Routes(Build()).Single(r => r!["match"]?[0]?["path"]?[0]?.GetValue<string>() == "/auth/*")!["handle"]!.AsArray();

        Assert.Equal(CaddyConfigGenerator.RegionUnavailable, Message(Assert.Single(AuthRoute())!));
        LoadDatabase();
        var handlers = AuthRoute();
        Assert.Equal(["subroute", "reverse_proxy"], Names(handlers));
        Assert.Contains("maxmind_geolocation", handlers[0]!.ToJsonString());
    }

    [Fact]
    public void A_port_route_takes_the_rule_too()
    {
        _store.UpsertRoute(new RouteConfig { Name = "port", ListenPort = 8191, Upstream = "http://c:80", Enabled = true, Region = new RegionPolicy { Mode = "block", Countries = ["RU"] } }, null);

        JsonArray PortHandlers() => Build()["apps"]!["http"]!["servers"]!["port_8191"]!["routes"]![0]!["handle"]!.AsArray();

        Assert.Equal(CaddyConfigGenerator.RegionUnavailable, Message(Assert.Single(PortHandlers())!));
        LoadDatabase();
        Assert.Equal(["subroute", "reverse_proxy"], Names(PortHandlers()));
    }

    [Fact]
    public void The_default_holds_for_every_route_without_its_own_rule_but_not_for_the_system_route()
    {
        LoadDatabase();
        Default(new RegionPolicy { Mode = "allow", Countries = ["DE"] });
        var settings = _store.Settings;
        settings.MatcadHost = "matcad.example.com";
        _store.SaveSettings(settings);
        Route("inherits.example.com", null);
        Route("own.example.com", new RegionPolicy { Mode = "block", Countries = ["RU"] });
        Route("none.example.com", new RegionPolicy { Mode = "off" });

        Assert.Contains("\"allow_countries\":[\"DE\"]", HandlersOf("inherits.example.com").ToJsonString());
        Assert.Contains("\"deny_countries\":[\"RU\"]", HandlersOf("own.example.com").ToJsonString());
        Assert.Equal(["reverse_proxy"], Names(HandlersOf("none.example.com")));
        Assert.Equal(["reverse_proxy"], Names(HandlersOf("matcad.example.com"))); // the Matcad UI: an administrator cannot lock himself out
    }

    [Fact]
    public void An_invalid_default_or_stored_rule_closes_the_routes_that_have_it()
    {
        LoadDatabase();
        Default(new RegionPolicy { Mode = "allow", Countries = ["XX"] });
        Route("inherits.example.com", null);
        Route("none.example.com", new RegionPolicy { Mode = "off" });
        Route("broken.example.com", new RegionPolicy { Mode = "allow", Countries = [] });

        Assert.Contains("guard of this route is invalid", Message(Assert.Single(HandlersOf("inherits.example.com"))!));
        Assert.Contains("guard of this route is invalid", Message(Assert.Single(HandlersOf("broken.example.com"))!));
        Assert.Equal(["reverse_proxy"], Names(HandlersOf("none.example.com")));
    }

    [Fact]
    public void Passthrough_routes_and_their_plain_HTTP_are_not_covered()
    {
        LoadDatabase();
        Default(new RegionPolicy { Mode = "allow", Countries = ["DE"] });
        _store.UpsertRoute(new RouteConfig
        {
            Name = "zone", Host = "*.my.example.com", PassthroughUpstream = "services:8443", Upstream = "http://services:8081", PassthroughCatchAll = true,
            Enabled = true, Region = new RegionPolicy { Mode = "block", Countries = ["RU"] }
        }, null);
        var caddy = new CaddyService(new NoAnswer(), _generator, _store, _cfg, NullLogger<CaddyService>.Instance, _geo);

        var json = caddy.BuildJson();

        Assert.DoesNotContain("maxmind_geolocation", json);
        Assert.DoesNotContain("503", json);
        Assert.Contains("services:8443", json);
    }

    private sealed class NoAnswer : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("no Caddy in this test");
    }
}

/// <summary>A Caddy that refuses the country matcher (an image without the module, a file it cannot see): the rest of the config still deploys.</summary>
public sealed class RegionCaddyFallbackTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "matcad-tests-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly IConfiguration _cfg;
    private readonly ConfigStore _store;
    private readonly GeoIpDatabase _geo;
    private readonly FakeCaddy _admin = new();
    private readonly CaddyService _caddy;

    public RegionCaddyFallbackTests()
    {
        _cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Matcad:ConfigDir"] = Path.Combine(_folder, "config"),
            ["Matcad:CaddyLogDir"] = Path.Combine(_folder, "caddy-logs"),
        }).Build();
        _store = new ConfigStore(_cfg, NullLogger<ConfigStore>.Instance);
        var routes = new RouteProvider(_store, new DockerRouteCache(), _cfg);
        _geo = new GeoIpDatabase(_cfg, _store, routes, NullLogger<GeoIpDatabase>.Instance);
        _caddy = new CaddyService(new Factory(_admin), new CaddyConfigGenerator(_store, routes, _cfg, _geo), _store, _cfg, NullLogger<CaddyService>.Instance, _geo);
        Directory.CreateDirectory(_geo.Folder);
        File.WriteAllBytes(Path.Combine(_geo.Folder, "country-2026-11.mmdb"), TestMmdb.Countries());
        _geo.Refresh();
        _store.UpsertRoute(new RouteConfig { Host = "geo.example.com", Upstream = "http://a:80", Enabled = true, Region = new RegionPolicy { Mode = "allow", Countries = ["DE"] } }, null);
        _store.UpsertRoute(new RouteConfig { Host = "new.example.com", Upstream = "http://b:80", Enabled = true }, null);
    }

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { /* temp folder */ }
    }

    [Fact]
    public async Task A_refused_country_matcher_is_left_out_and_the_rest_is_pushed_again()
    {
        _admin.Refusals.Enqueue("loading module 'maxmind_geolocation': unknown module: http.matchers.maxmind_geolocation");

        var (ok, error) = await _caddy.ApplyAsync();

        Assert.True(ok, error);
        Assert.Equal(2, _admin.Loads.Count);
        Assert.Contains("maxmind_geolocation", _admin.Loads[0]);
        Assert.DoesNotContain("maxmind_geolocation", _admin.Loads[1]);
        Assert.Contains(CaddyConfigGenerator.RegionUnavailable, _admin.Loads[1]);
        Assert.Contains("new.example.com", _admin.Loads[1]);
        Assert.Equal(GeoIpState.Refused, _geo.Status.State);
        Assert.Contains("unknown module", _geo.Status.Refusal);

        // Caddy fixed (a current image): the next push tries the rule again, and it holds.
        var (again, _) = await _caddy.ApplyAsync();
        Assert.True(again);
        Assert.Equal(3, _admin.Loads.Count);
        Assert.Contains("maxmind_geolocation", _admin.Loads[2]);
        Assert.Equal(GeoIpState.Loaded, _geo.Status.State);
    }

    [Fact]
    public async Task Another_refusal_is_reported_as_it_is_and_not_pushed_twice()
    {
        _admin.Refusals.Enqueue("loading new config: some other problem");

        var (ok, error) = await _caddy.ApplyAsync();

        Assert.False(ok);
        Assert.Contains("some other problem", error);
        Assert.Single(_admin.Loads);
        Assert.Equal(GeoIpState.Loaded, _geo.Status.State);
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    /// <summary>Caddy's admin API: refuses the next loads with the queued messages (400), then takes them.</summary>
    private sealed class FakeCaddy : HttpMessageHandler
    {
        public Queue<string> Refusals { get; } = new();
        public List<string> Loads { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Loads.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return Refusals.TryDequeue(out var message)
                ? new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent($"{{\"error\":\"{message}\"}}") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("") };
        }
    }
}

/// <summary>The app with a download server of its own for the GeoIP database (serves it only when the test says so) and its own folders.</summary>
public sealed class RegionFactory : WebApplicationFactory<Program>
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "matcad-tests-" + Guid.NewGuid().ToString("N")[..8]);

    public GeoIpDownloads Downloads { get; } = new();

    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        builder.UseSetting(Microsoft.AspNetCore.Hosting.WebHostDefaults.EnvironmentKey, "Production");
        builder.UseSetting("Matcad:DataDir", _folder);
        builder.UseSetting("Matcad:ConfigDir", Path.Combine(_folder, "config"));
        builder.UseSetting("Matcad:CaddyLogDir", Path.Combine(_folder, "caddy-logs"));
        builder.UseSetting("Matcad:ApiKey", MatcadFactory.ApiKey);
        builder.UseSetting("Matcad:Caddy:AdminUrl", "http://127.0.0.1:1");
        builder.UseSetting("Matcad:GeoIpUrl", "http://geoip.test/dbip-country-lite-{yyyy-MM}.mmdb.gz");
        builder.ConfigureTestServices(services =>
            services.AddHttpClient(GeoIpUpdateService.Client).ConfigurePrimaryHttpMessageHandler(() => Downloads));
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing) return;
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { /* temp folder */ }
    }
}

/// <summary>The download server of <see cref="RegionFactory"/>: the gzipped test database for every month while <see cref="Serve"/> is on, 404 otherwise.</summary>
public sealed class GeoIpDownloads : HttpMessageHandler
{
    public bool Serve { get; set; }
    public int Asked;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Asked);
        return Task.FromResult(Serve && request.RequestUri!.Host == "geoip.test"
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(TestMmdb.Gzip(TestMmdb.Countries())) }
            : new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}

/// <summary>The route page, the routes list, Settings -> Region, the backup and the health while the GeoIP database is missing.</summary>
public sealed class RegionPageTests(RegionFactory factory) : IClassFixture<RegionFactory>
{
    private ConfigStore Store => factory.Services.GetRequiredService<ConfigStore>();

    private async Task<Browser> AdminAsync()
    {
        var auth = factory.Services.CreateScope().ServiceProvider.GetRequiredService<AuthService>();
        if (await auth.FindByLogin("region-admin") == null)
            await auth.CreateUser("region-admin", null, "region-admin-password", Matcad.Data.UserRole.Admin, null);
        var settings = Store.Settings;
        settings.SetupCompleted = true;
        Store.SaveSettings(settings);
        var browser = new Browser(factory);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.LoginAsync("region-admin", "region-admin-password")).StatusCode);
        return browser;
    }

    private static Dictionary<string, string> RouteForm(string host, string mode, string countries) => new()
    {
        ["Host"] = host, ["RouteType"] = "single", ["Target"] = "proxy", ["Upstream"] = "a:80", ["Enabled"] = "true",
        ["RegionMode"] = mode, ["RegionCountriesText"] = countries, ["RegionAllowPrivate"] = "true",
    };

    [Fact]
    public async Task The_route_page_saves_a_rule_warns_without_the_database_and_shows_it_again()
    {
        var browser = await AdminAsync();

        var response = await browser.PostFormAsync("/Routes/Edit", "/Routes/Edit", RouteForm("countries.example.com", "allow", "de, at ch"));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var route = Store.Routes.Single(r => r.Host == "countries.example.com");
        Assert.Equal(RegionModes.Allow, route.Region!.Mode);
        Assert.Equal(["AT", "CH", "DE"], route.Region.Countries);
        var (_, list) = await browser.GetAsync("/Routes");
        Assert.Contains("answers 503 until it is", list); // the warning of the save
        Assert.Contains("Only AT, CH, DE: no GeoIP database", list); // the rule as a visible tag, a warning while the database is missing

        var (_, html) = await browser.GetAsync($"/Routes/Edit?id={route.Id}");
        Assert.Matches("<input(?=[^>]*id=\"region-mode-allow\")(?=[^>]*checked)", html);
        Assert.Contains("value=\"AT, CH, DE\"", html);
        Assert.Contains("https://db-ip.com", html);
        Assert.Contains("data-picker=\"select\" data-multiple", html); // the countries are a picker in the Access section, not folded away
        Assert.Contains("id=\"route-access\"", html);
        Assert.Contains("No GeoIP database.", html);
    }

    [Fact]
    public async Task The_route_page_refuses_an_unknown_country_and_keeps_the_route()
    {
        var browser = await AdminAsync();
        Assert.Equal(HttpStatusCode.Redirect, (await browser.PostFormAsync("/Routes/Edit", "/Routes/Edit", RouteForm("refused.example.com", "block", "RU"))).StatusCode);
        var route = Store.Routes.Single(r => r.Host == "refused.example.com");

        var response = await browser.PostFormAsync($"/Routes/Edit?id={route.Id}", $"/Routes/Edit?id={route.Id}", RouteForm("refused.example.com", "block", "RU ZZ"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("not a known country code", await response.Content.ReadAsStringAsync());
        Assert.Equal(["RU"], Store.Routes.Single(r => r.Id == route.Id).Region!.Countries);

        // "Default" gives the route's own rule up.
        Assert.Equal(HttpStatusCode.Redirect, (await browser.PostFormAsync($"/Routes/Edit?id={route.Id}", $"/Routes/Edit?id={route.Id}", RouteForm("refused.example.com", "default", ""))).StatusCode);
        Assert.Null(Store.Routes.Single(r => r.Id == route.Id).Region);
    }

    [Fact]
    public async Task Settings_saves_the_default_and_the_countries_of_the_log_and_refuses_an_invalid_default()
    {
        var browser = await AdminAsync();

        var response = await browser.PostFormAsync("/Settings?tab=region", "/Settings?handler=Region", new()
        {
            ["DefaultRegionMode"] = "block", ["DefaultRegionCountriesText"] = "ru cn", ["DefaultRegionAllowPrivate"] = "true", ["LogCountries"] = "true",
        });

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(["CN", "RU"], Store.Settings.DefaultRegion!.Countries);
        Assert.True(Store.Settings.LogCountries);
        var (_, page) = await browser.GetAsync("/Settings?tab=region");
        Assert.Contains("answer 503 until it is", page); // the database is missing
        Assert.Contains("value=\"CN RU\"", page);
        Assert.Matches("<input(?=[^>]*id=\"default-region-block\")(?=[^>]*checked)", page);
        Assert.Contains("Missing", page);
        Assert.Contains("https://db-ip.com", page);

        await browser.PostFormAsync("/Settings?tab=region", "/Settings?handler=Region", new()
        {
            ["DefaultRegionMode"] = "allow", ["DefaultRegionCountriesText"] = "", ["LogCountries"] = "false",
        });
        Assert.Equal(["CN", "RU"], Store.Settings.DefaultRegion!.Countries); // nothing was saved
        Assert.True(Store.Settings.LogCountries);

        await browser.PostFormAsync("/Settings?tab=region", "/Settings?handler=Region", new() { ["DefaultRegionMode"] = "off", ["LogCountries"] = "false" });
        Assert.Null(Store.Settings.DefaultRegion);
        Assert.False(Store.Settings.LogCountries);
    }

    [Fact]
    public async Task A_backup_with_an_invalid_default_is_not_restored()
    {
        var browser = await AdminAsync();
        var (_, backup) = await browser.GetAsync("/Settings?handler=Export");
        var node = JsonNode.Parse(backup)!;
        node["Settings"]!["DefaultRegion"] = JsonNode.Parse("""{ "Mode": "allow", "Countries": ["XX"], "AllowPrivate": true }""");
        Store.UpsertRoute(new RouteConfig { Host = "after-export.example.com", Upstream = "a:80" }, null);

        var (_, page) = await browser.GetAsync("/Settings?tab=system");
        var token = Regex.Match(page, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        var content = new MultipartFormDataContent
        {
            { new StringContent(token), "__RequestVerificationToken" },
            { new ByteArrayContent(Encoding.UTF8.GetBytes(node.ToJsonString())), "BackupFile", "backup.json" },
        };
        var response = await browser.Client.PostAsync("/Settings?handler=Restore", content);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains(Store.Routes, r => r.Host == "after-export.example.com"); // nothing was replaced
        var (_, after) = await browser.GetAsync("/Settings?tab=system");
        Assert.Contains("default country rule is invalid", after);
    }

    [Fact]
    public async Task The_health_is_degraded_while_a_rule_has_no_database()
    {
        Store.UpsertRoute(new RouteConfig { Host = "health.example.com", Upstream = "a:80", Enabled = true, Region = new RegionPolicy { Mode = "block", Countries = ["RU"] } }, null);

        var body = await factory.CreateClient().GetStringAsync("/api/health");

        using var doc = JsonDocument.Parse(body);
        Assert.Contains(doc.RootElement.GetProperty("checks").EnumerateArray(),
            c => c.GetProperty("name").GetString() == "geoip" && c.GetProperty("status").GetString() == "degraded");
    }
}

/// <summary>"Update now" on Settings -> Region: the download, then the rules are in the config and the list shows them as working.</summary>
public sealed class RegionUpdatePageTests(RegionFactory factory) : IClassFixture<RegionFactory>
{
    [Fact]
    public async Task Update_now_loads_the_database_and_the_rules_reach_the_config()
    {
        var store = factory.Services.GetRequiredService<ConfigStore>();
        var auth = factory.Services.CreateScope().ServiceProvider.GetRequiredService<AuthService>();
        await auth.CreateUser("geo-admin", null, "geo-admin-password", Matcad.Data.UserRole.Admin, null);
        var settings = store.Settings;
        settings.SetupCompleted = true;
        store.SaveSettings(settings);
        store.UpsertRoute(new RouteConfig { Host = "update.example.com", Upstream = "a:80", Enabled = true, Region = new RegionPolicy { Mode = "allow", Countries = ["DE"] } }, null);
        var browser = new Browser(factory);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.LoginAsync("geo-admin", "geo-admin-password")).StatusCode);
        factory.Downloads.Serve = true;

        var response = await browser.PostFormAsync("/Settings?tab=region", "/Settings?handler=GeoIpUpdate", new());

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var geo = factory.Services.GetRequiredService<GeoIpDatabase>();
        Assert.NotNull(geo.FilePath);
        Assert.True(factory.Downloads.Asked > 0);
        var (_, page) = await browser.GetAsync("/Settings?tab=region");
        Assert.Contains("Loaded", page);
        Assert.Contains("DBIP-Country-Lite", page);
        Assert.Contains("maxmind_geolocation", factory.Services.GetRequiredService<CaddyService>().BuildJson());
        var (_, list) = await browser.GetAsync("/Routes");
        Assert.DoesNotContain("no GeoIP database", list);
        Assert.Contains("Only DE</span>", list);
        Assert.Equal("DE", factory.Services.GetRequiredService<ICountryLookup>().CountryOf("81.169.145.1"));
    }
}
