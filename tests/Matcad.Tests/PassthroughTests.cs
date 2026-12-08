using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Matcad.Config;
using Matcad.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Matcad.Tests;

/// <summary>TLS passthrough routes in the generated Caddy config: the layer4 listener wrapper on the main server, any depth below the zone,
/// no certificate and no redirect for those names, and every other route exactly as without them.</summary>
public sealed class PassthroughConfigTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "matcad-tests-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ConfigStore _store;
    private readonly CaddyConfigGenerator _generator;
    private readonly CaddyService _caddy;

    public PassthroughConfigTests()
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Matcad:ConfigDir"] = _folder }).Build();
        _store = new ConfigStore(cfg, NullLogger<ConfigStore>.Instance);
        _generator = new CaddyConfigGenerator(_store, new RouteProvider(_store, new DockerRouteCache(), cfg), cfg);
        _caddy = new CaddyService(new NoHttp(), _generator, _store, cfg, NullLogger<CaddyService>.Instance);
    }

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { /* temp folder */ }
    }

    private JsonNode Build() => JsonSerializer.SerializeToNode(_generator.Build())!;
    private static JsonNode MainServer(JsonNode config) => config["apps"]!["http"]!["servers"]!["matcad"]!;

    private static RouteConfig Passthrough(string host = "*.my.example.com", string tls = "matos-services:8443", string? http = "http://matos-services:8081") =>
        new() { Name = host, Host = host, PassthroughUpstream = tls, Upstream = http, Enabled = true };

    private void AddNormalSites()
    {
        _store.UpsertRoute(new RouteConfig { Host = "app.example.com", Upstream = "http://app:80", Hsts = true, Enabled = true }, null);
        _store.UpsertRoute(new RouteConfig { Host = "go.example.com", FallbackUrl = "https://app.example.com", Enabled = true }, null);
        _store.UpsertRoute(new RouteConfig { Host = "*.example.org", Wildcard = true, ProviderId = 1, Upstream = "web:80", Enabled = true }, null);
        _store.UpsertProvider(new ProviderConfig { Id = 1, Name = "dns", Type = "netcup", Credentials = new() { ["api_key"] = "k" } }, null);
    }

    [Fact]
    public void Without_a_passthrough_route_the_server_has_no_listener_wrapper()
    {
        AddNormalSites();

        var main = MainServer(Build());

        Assert.Null(main["listener_wrappers"]);
        Assert.Equal([":80", ":443"], main["listen"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.DoesNotContain(main["routes"]!.AsArray(), r => r!["match"]?[0]?["vars_regexp"] != null);
    }

    [Fact]
    public void A_passthrough_route_adds_layer4_before_tls_and_hands_the_zone_to_its_upstream()
    {
        _store.UpsertRoute(Passthrough(), null);

        var wrappers = MainServer(Build())["listener_wrappers"]!.AsArray();

        Assert.Equal(["layer4", "tls"], wrappers.Select(w => w!["wrapper"]!.GetValue<string>()));
        var route = wrappers[0]!["routes"]!.AsArray().Single()!;
        Assert.Equal(CaddyConfigGenerator.PassthroughPattern("my.example.com"), route["match"]![0]!["tls"]!["sni_regexp"]!["pattern"]!.GetValue<string>());
        Assert.Null(route["match"]![0]!["not"]);
        var proxy = route["handle"]!.AsArray().Single()!;
        Assert.Equal("proxy", proxy["handler"]!.GetValue<string>());
        Assert.Equal(["matos-services:8443"], proxy["upstreams"]![0]!["dial"]!.AsArray().Select(x => x!.GetValue<string>()));
    }

    [Theory]
    [InlineData("anna.my.example.com", true)]
    [InlineData("matnote.anna.my.example.com", true)]
    [InlineData("a.b.c.d.anna.my.example.com", true)]
    [InlineData("ANNA.My.Example.COM", true)]
    [InlineData("my.example.com", false)]                   // the zone itself is not below it
    [InlineData("anna.evilmy.example.com", false)]
    [InlineData("anna.my.example.com.attacker.net", false)]
    [InlineData("anna-my.example.com", false)]
    [InlineData("example.com", false)]
    public void The_pattern_covers_any_depth_below_the_zone_and_nothing_else(string name, bool matches)
    {
        // RE2 (Caddy) and .NET agree on this pattern: anchors, a group, a character class, (?i).
        Assert.Equal(matches, Regex.IsMatch(name, CaddyConfigGenerator.PassthroughPattern("my.example.com")));
    }

    [Fact]
    public void Caddy_gets_no_host_matcher_redirect_or_certificate_policy_for_the_zone()
    {
        AddNormalSites();
        _store.UpsertRoute(Passthrough(), null);

        var config = Build();
        var json = config.ToJsonString();

        // Automatic HTTPS takes its names from host matchers: none of the passthrough names appears in one.
        foreach (var route in MainServer(config)["routes"]!.AsArray())
            foreach (var host in route!["match"]?[0]?["host"]?.AsArray() ?? [])
                Assert.DoesNotContain("my.example.com", host!.GetValue<string>());
        // The HTTP -> HTTPS redirect lists the normal hosts only.
        var redirect = MainServer(config)["routes"]![0]!;
        Assert.Equal(["*.example.org", "app.example.com", "go.example.com"],
            redirect["match"]![0]!["host"]!.AsArray().Select(x => x!.GetValue<string>()).OrderBy(x => x, StringComparer.Ordinal));
        // No certificate policy names the zone, and the certificate plan leaves it out.
        Assert.DoesNotContain("my.example.com", config["apps"]!["tls"]!.ToJsonString());
        var plan = CertificatePlanner.Plan(_store.Routes, _store.Providers);
        Assert.DoesNotContain(plan.Individual.Concat(plan.Internal).Concat(plan.Wildcards.Select(w => w.WildcardHost)), h => h.Contains("my.example.com"));
        Assert.Equal(CertificatePlanner.CertKind.Passthrough, CertificatePlanner.ForRoute(_store.Routes.Single(r => r.IsPassthrough), _store.Routes).Kind);
        Assert.Contains("sni_regexp", json);
    }

    [Fact]
    public void Plain_http_for_the_zone_goes_to_the_http_upstream_after_the_host_routes()
    {
        AddNormalSites();
        _store.UpsertRoute(Passthrough(), null);

        var routes = MainServer(Build())["routes"]!.AsArray();

        var http = routes.Last()!;
        var match = http["match"]![0]!;
        Assert.Equal("http", match["protocol"]!.GetValue<string>());
        Assert.Null(match["host"]);
        Assert.Equal(CaddyConfigGenerator.PassthroughPattern("my.example.com"), match["vars_regexp"]!["{http.request.host}"]!["pattern"]!.GetValue<string>());
        Assert.Equal(["headers", "reverse_proxy"], http["handle"]!.AsArray().Select(h => h!["handler"]!.GetValue<string>()));
        Assert.Equal(["Alt-Svc"], http["handle"]![0]!["response"]!["delete"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal("matos-services:8081", http["handle"]![1]!["upstreams"]![0]!["dial"]!.GetValue<string>());
        Assert.True(http["terminal"]!.GetValue<bool>());
    }

    [Fact]
    public void Without_an_http_upstream_there_is_no_http_route()
    {
        _store.UpsertRoute(Passthrough(http: null), null);

        var main = MainServer(Build());

        Assert.NotNull(main["listener_wrappers"]);
        Assert.DoesNotContain(main["routes"]!.AsArray(), r => r!["match"]?[0]?["vars_regexp"] != null);
    }

    [Fact]
    public void The_other_routes_are_exactly_what_they_were_without_it()
    {
        AddNormalSites();
        var before = Build();

        _store.UpsertRoute(Passthrough(), null);
        var after = Build();

        Assert.Equal(before["apps"]!["tls"]!.ToJsonString(), after["apps"]!["tls"]!.ToJsonString());
        var beforeRoutes = MainServer(before)["routes"]!.AsArray().Select(r => r!.ToJsonString()).ToList();
        var afterRoutes = MainServer(after)["routes"]!.AsArray().Select(r => r!.ToJsonString()).ToList();
        Assert.Equal(beforeRoutes, afterRoutes.Take(beforeRoutes.Count));
        Assert.Single(afterRoutes.Skip(beforeRoutes.Count)); // only the plain-HTTP route of the zone is added
        Assert.Equal(before["logging"]!.ToJsonString(), after["logging"]!.ToJsonString());
    }

    [Fact]
    public void A_host_route_below_the_zone_keeps_its_name_on_443_and_the_innermost_zone_wins()
    {
        _store.UpsertRoute(new RouteConfig { Host = "own.my.example.com", Upstream = "own:80", Enabled = true }, null);
        _store.UpsertRoute(new RouteConfig { Host = "other.example.com", Upstream = "other:80", Enabled = true }, null);
        _store.UpsertRoute(Passthrough(), null);
        _store.UpsertRoute(Passthrough("*.inner.my.example.com", "inner:8443", null), null);

        var l4 = MainServer(Build())["listener_wrappers"]![0]!["routes"]!.AsArray();

        Assert.Equal(2, l4.Count);
        Assert.Equal(CaddyConfigGenerator.PassthroughPattern("inner.my.example.com"), l4[0]!["match"]![0]!["tls"]!["sni_regexp"]!["pattern"]!.GetValue<string>());
        Assert.Null(l4[0]!["match"]![0]!["not"]);
        Assert.Equal(["own.my.example.com"], l4[1]!["match"]![0]!["not"]![0]!["tls"]!["sni"]!.AsArray().Select(x => x!.GetValue<string>()));
    }

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private RouteConfig CatchAllRoute()
    {
        var route = Passthrough();
        route.PassthroughCatchAll = true;
        return route;
    }

    [Fact]
    public void A_catch_all_takes_every_named_tls_connection_no_route_serves_after_the_zones()
    {
        AddNormalSites();
        _store.UpsertRoute(new RouteConfig { Host = "matcad.example.net", Upstream = "matcad:4433", Enabled = true }, null);
        _store.UpsertRoute(CatchAllRoute(), null);
        _store.UpsertRoute(Passthrough("*.inner.example.net", "inner:8443", null), null);

        var l4 = MainServer(Build())["listener_wrappers"]![0]!["routes"]!.AsArray();

        Assert.Equal(3, l4.Count); // the two zones, then the catch-all last
        var last = l4[2]!["match"]![0]!;
        Assert.Equal(CaddyConfigGenerator.AnyServerName, last["tls"]!["sni_regexp"]!["pattern"]!.GetValue<string>());
        // Every host route of Matcad wins: exact names and its wildcards (the sni matcher reads *.example.org as the host matcher does).
        Assert.Equal(["*.example.org", "app.example.com", "go.example.com", "matcad.example.net"],
            last["not"]![0]!["tls"]!["sni"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal(["matos-services:8443"], l4[2]!["handle"]![0]!["upstreams"]![0]!["dial"]!.AsArray().Select(x => x!.GetValue<string>()));
        // A ClientHello without a name never matches ^.+$ and goes on to Caddy as today.
        Assert.DoesNotMatch(CaddyConfigGenerator.AnyServerName, "");
        Assert.Matches(CaddyConfigGenerator.AnyServerName, "shop.anna-domain.de");
    }

    [Fact]
    public void Without_a_catch_all_there_is_no_any_name_entry_and_no_http_catch_all()
    {
        _store.UpsertRoute(Passthrough(), null);

        Assert.DoesNotContain(MainServer(Build())["listener_wrappers"]![0]!["routes"]!.AsArray(),
            r => r!["match"]![0]!["tls"]!["sni_regexp"]!["pattern"]!.GetValue<string>() == CaddyConfigGenerator.AnyServerName);
        Assert.Null(_generator.BuildCatchAllHttpRoute());
    }

    [Fact]
    public void Plain_http_for_any_host_no_route_has_goes_last_but_before_the_unknown_host_answer_and_after_the_extra_json()
    {
        AddNormalSites();
        _store.UpsertRoute(CatchAllRoute(), null);
        var settings = _store.Settings;
        settings.UnknownHost = "notfound";
        settings.RawCaddyJson = """{ "apps": { "http": { "servers": { "matcad": { "routes": [ { "match": [ { "host": ["raw.example.com"] } ], "handle": [ { "handler": "static_response", "body": "raw" } ] } ] } } } } }""";
        _store.SaveSettings(settings);

        var routes = JsonNode.Parse(_caddy.BuildJson())!["apps"]!["http"]!["servers"]!["matcad"]!["routes"]!.AsArray();

        var n = routes.Count;
        Assert.Equal("raw.example.com", routes[n - 3]!["match"]![0]!["host"]![0]!.GetValue<string>());
        var catchAll = routes[n - 2]!;
        Assert.Equal("""[{"protocol":"http"}]""", catchAll["match"]!.ToJsonString()); // no host matcher: no certificate, no redirect
        Assert.Equal(["headers", "reverse_proxy"], catchAll["handle"]!.AsArray().Select(h => h!["handler"]!.GetValue<string>()));
        Assert.Equal("matos-services:8081", catchAll["handle"]![1]!["upstreams"]![0]!["dial"]!.GetValue<string>());
        Assert.Equal(404, routes[n - 1]!["handle"]![0]!["status_code"]!.GetValue<int>()); // the unknown-host answer stays last (HTTPS with a certificate)
        // The known hosts still go to HTTPS first.
        Assert.Equal("http", routes[0]!["match"]![0]!["protocol"]!.GetValue<string>());
        Assert.Equal(308, routes[0]!["handle"]![0]!["status_code"]!.GetValue<int>());
    }

    [Fact]
    public void A_catch_all_without_an_http_upstream_takes_only_tls()
    {
        var route = CatchAllRoute();
        route.Upstream = null;
        _store.UpsertRoute(route, null);

        Assert.Null(_generator.BuildCatchAllHttpRoute());
        var l4 = MainServer(Build())["listener_wrappers"]![0]!["routes"]!.AsArray();
        Assert.Equal(CaddyConfigGenerator.AnyServerName, l4.Last()!["match"]![0]!["tls"]!["sni_regexp"]!["pattern"]!.GetValue<string>());
    }

    [Fact]
    public void A_disabled_or_broken_passthrough_route_is_left_out()
    {
        var disabled = Passthrough();
        disabled.Enabled = false;
        _store.UpsertRoute(disabled, null);
        _store.UpsertRoute(Passthrough("*.bad.example.com", "https://x:8443"), null);
        _store.UpsertRoute(Passthrough("nostar.example.com"), null);

        Assert.Null(MainServer(Build())["listener_wrappers"]);
    }
}

/// <summary>The rules of a passthrough route (the page and the API share them).</summary>
public sealed class PassthroughEditorTests
{
    private static RouteForm Form(string host, string? tls = "matos-services:8443", string? http = "http://matos-services:8081", long? auth = null,
        IReadOnlyList<string>? allowedIps = null) =>
        new(host, false, false, http, false, null, false, auth, null, null, true, null, false, null, AllowedIps: allowedIps, PassthroughUpstream: tls);

    [Theory]
    [InlineData("*.my.example.com")]
    [InlineData("my.example.com")]
    [InlineData("  *.My.Example.COM. ")]
    public void The_host_becomes_star_dot_zone(string host)
    {
        var route = new RouteConfig { Hsts = true, ResponseHeaders = [new ResponseHeader { Name = "X-A", Value = "b" }], ProviderId = 3, Wildcard = true };

        Assert.Null(RouteEditor.Apply(Form(host), route));

        Assert.Equal("*.my.example.com", route.Host);
        Assert.True(route.IsPassthrough);
        Assert.Equal("matos-services:8443", route.PassthroughUpstream);
        Assert.Equal("http://matos-services:8081", route.Upstream);
        Assert.False(route.Wildcard); // no DNS-01 certificate
        Assert.Null(route.ProviderId);
        Assert.False(route.Hsts);
        Assert.Empty(route.ResponseHeaders);
    }

    [Theory]
    [InlineData("*.com", "matos-services:8443", "domain")]
    [InlineData("", "matos-services:8443", "Host is required")]
    [InlineData("*.a b.com", "matos-services:8443", "domain")]
    [InlineData("*.my.example.com", "https://matos-services:8443", "host:port")]
    [InlineData("*.my.example.com", "matos-services", "host:port")]
    [InlineData("*.my.example.com", "matos-services:0", "host:port")]
    [InlineData("*.my.example.com", "matos-services:8443/x", "host:port")]
    public void Bad_hosts_and_upstreams_are_refused(string host, string tls, string message)
    {
        var route = new RouteConfig();

        var error = RouteEditor.Apply(Form(host, tls), route);

        Assert.Contains(message, error);
        Assert.Equal("", route.Host); // nothing applied
    }

    [Fact]
    public void Authentication_and_guards_are_refused_because_caddy_does_not_see_the_requests()
    {
        Assert.Contains("authentication", RouteEditor.Apply(Form("*.my.example.com", auth: 2), new RouteConfig()));
        Assert.Contains("guards", RouteEditor.Apply(Form("*.my.example.com", allowedIps: ["10.0.0.0/8"]), new RouteConfig()));
    }

    [Fact]
    public void A_route_that_stops_being_passthrough_loses_the_mark()
    {
        var route = new RouteConfig();
        Assert.Null(RouteEditor.Apply(Form("*.my.example.com"), route));

        Assert.Null(RouteEditor.Apply(new RouteForm("app.example.com", false, false, "app:80", false, null, false, null, null, null, true, null, false, null), route));

        Assert.False(route.IsPassthrough);
        Assert.Null(route.PassthroughUpstream);
    }
}

/// <summary>The REST API: target "passthrough" with passthroughUpstream, and responseHeaders on every route.</summary>
public sealed class PassthroughApiTests(MatcadFactory factory) : IClassFixture<MatcadFactory>
{
    private ConfigStore Store => factory.Services.GetRequiredService<ConfigStore>();

    private HttpClient Api()
    {
        var api = factory.CreateClient();
        api.DefaultRequestHeaders.Add("X-Api-Key", MatcadFactory.ApiKey);
        return api;
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private async Task<(HttpStatusCode Status, JsonNode Body)> PostAsync(string json)
    {
        var response = await Api().PostAsync("/api/v1/routes", Json(json));
        return (response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync())!);
    }

    [Fact]
    public async Task A_passthrough_route_is_created_returned_and_kept_with_its_managedBy()
    {
        var (status, body) = await PostAsync("""
            { "host": "*.my.api-pass.example", "target": "passthrough", "passthroughUpstream": "matos-services:8443",
              "upstream": "http://matos-services:8081", "enabled": true, "managedBy": "matos" }
            """);

        Assert.Equal(HttpStatusCode.OK, status);
        var route = body["route"]!;
        Assert.Equal("passthrough", route["target"]!.GetValue<string>());
        Assert.Equal("*.my.api-pass.example", route["host"]!.GetValue<string>());
        Assert.Equal("matos-services:8443", route["passthroughUpstream"]!.GetValue<string>());
        Assert.Equal("http://matos-services:8081", route["upstream"]!.GetValue<string>());
        Assert.Equal("matos", route["managedBy"]!.GetValue<string>());
        Assert.False(route["wildcard"]!.GetValue<bool>());
        var id = route["id"]!.GetValue<long>();

        // GET /routes shows it with its certificate kind; GET /routes/{id} the same shape as the POST.
        var list = JsonNode.Parse(await Api().GetStringAsync("/api/v1/routes"))!.AsArray();
        var listed = list.Single(r => r!["id"]!.GetValue<long>() == id)!;
        Assert.Equal("passthrough", listed["target"]!.GetValue<string>());
        Assert.Equal("Passthrough", listed["certKind"]!.GetValue<string>());
        var one = JsonNode.Parse(await Api().GetStringAsync($"/api/v1/routes/{id}"))!;
        Assert.Equal("matos-services:8443", one["passthroughUpstream"]!.GetValue<string>());

        // The same host again without managedBy: same route, the mark stays.
        (status, body) = await PostAsync("""
            { "host": "*.my.api-pass.example", "target": "passthrough", "passthroughUpstream": "matos-services:9443", "enabled": true }
            """);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(id, body["route"]!["id"]!.GetValue<long>());
        Assert.Equal("matos", body["route"]!["managedBy"]!.GetValue<string>());
        Assert.Equal("matos-services:9443", Store.Routes.Single(r => r.Id == id).PassthroughUpstream);
        Assert.Null(Store.Routes.Single(r => r.Id == id).Upstream);
    }

    [Theory]
    [InlineData("""{ "host": "*.x.api-bad.example", "target": "passthrough", "enabled": true }""", "passthroughUpstream")]
    [InlineData("""{ "host": "*.x.api-bad.example", "target": "proxy", "upstream": "a:80", "passthroughUpstream": "a:8443", "enabled": true }""", "passthroughUpstream")]
    [InlineData("""{ "host": "*.x.api-bad.example", "target": "passthrough", "passthroughUpstream": "tcp://a:8443", "enabled": true }""", "host:port")]
    [InlineData("""{ "host": "*.example", "target": "passthrough", "passthroughUpstream": "a:8443", "enabled": true }""", "domain")]
    [InlineData("""{ "host": "*.x.api-bad.example", "target": "passthrough", "passthroughUpstream": "a:8443", "enabled": true, "authenticationId": 5 }""", "authentication")]
    [InlineData("""{ "host": "*.x.api-bad.example", "target": "passthrough", "passthroughUpstream": "a:8443", "enabled": true, "allowedIps": ["10.0.0.1"] }""", "guards")]
    [InlineData("""{ "host": "*.x.api-bad.example", "target": "passthrough", "passthroughUpstream": "a:8443", "enabled": true, "responseHeaders": [{ "name": "X-A", "value": "b" }] }""", "responseHeaders")]
    public async Task Invalid_passthrough_calls_answer_400_and_save_nothing(string json, string message)
    {
        var (status, body) = await PostAsync(json);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains(message, body["error"]!.GetValue<string>());
        Assert.DoesNotContain(Store.Routes, r => r.Host.Contains("api-bad"));
    }

    [Fact]
    public async Task Response_headers_are_set_removed_returned_kept_and_cleared()
    {
        var (status, body) = await PostAsync("""
            { "host": "frame.api-headers.example", "target": "proxy", "upstream": "app:80", "enabled": true, "managedBy": "matos",
              "responseHeaders": [ { "name": "x-frame-options", "value": "" },
                                   { "name": "Content-Security-Policy", "value": "frame-ancestors 'self' https://matos.example.com" } ] }
            """);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(
            [("x-frame-options", ""), ("Content-Security-Policy", "frame-ancestors 'self' https://matos.example.com")],
            body["route"]!["responseHeaders"]!.AsArray().Select(h => (h!["name"]!.GetValue<string>(), h["value"]!.GetValue<string>())));
        var stored = Store.Routes.Single(r => r.Host == "frame.api-headers.example");
        Assert.True(stored.ResponseHeaders[0].Remove);
        Assert.False(stored.ResponseHeaders[1].Remove);

        // Missing: kept. (A client that does not know the field cannot wipe them.)
        (status, body) = await PostAsync("""{ "host": "frame.api-headers.example", "target": "proxy", "upstream": "app:81", "enabled": true }""");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(2, body["route"]!["responseHeaders"]!.AsArray().Count);

        // null: all removed.
        (status, body) = await PostAsync("""{ "host": "frame.api-headers.example", "target": "proxy", "upstream": "app:81", "enabled": true, "responseHeaders": null }""");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Empty(body["route"]!["responseHeaders"]!.AsArray());
        Assert.Empty(Store.Routes.Single(r => r.Host == "frame.api-headers.example").ResponseHeaders);
    }

    [Theory]
    [InlineData("""[{ "name": "X-Bad\r\nSet-Cookie", "value": "a" }]""", "not a usable header name")]
    [InlineData("""[{ "name": "X Bad", "value": "a" }]""", "not a usable header name")]
    [InlineData("""[{ "name": "X-Star*", "value": "" }]""", "not a usable header name")]
    [InlineData("""[{ "name": "X-Test", "value": "a\r\nSet-Cookie: x=1" }]""", "line breaks")]
    [InlineData("""[{ "name": "X-Test", "value": "a\nb" }]""", "line breaks")]
    [InlineData("""[{ "name": "X-Test", "value": "{env.SECRET}" }]""", "placeholder")]
    [InlineData("""[{ "name": "Content-Length", "value": "1" }]""", "HTTP message itself")]
    [InlineData("""[{ "name": "X-A", "value": "1" }, { "name": "x-a", "value": "2" }]""", "twice")]
    [InlineData("""[{ "value": "1" }]""", "name")]
    [InlineData("""[{ "name": "X-A", "value": 5 }]""", "string")]
    [InlineData("""{ "name": "X-A" }""", "array")]
    public async Task Invalid_response_headers_answer_400_and_save_nothing(string headers, string message)
    {
        var (status, body) = await PostAsync($$"""{ "host": "bad.api-headers.example", "upstream": "app:80", "enabled": true, "responseHeaders": {{headers}} }""");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains(message, body["error"]!.GetValue<string>());
        Assert.DoesNotContain(Store.Routes, r => r.Host == "bad.api-headers.example");
    }

    [Fact]
    public async Task CatchAll_is_set_returned_kept_and_only_one_route_has_it()
    {
        var (status, body) = await PostAsync("""
            { "host": "*.my.catch.example", "target": "passthrough", "passthroughUpstream": "matos-services:8443",
              "upstream": "http://matos-services:8081", "catchAll": true, "enabled": true, "managedBy": "matos" }
            """);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body["route"]!["catchAll"]!.GetValue<bool>());

        // Missing keeps it.
        (status, body) = await PostAsync("""{ "host": "*.my.catch.example", "target": "passthrough", "passthroughUpstream": "matos-services:9443", "enabled": true }""");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body["route"]!["catchAll"]!.GetValue<bool>());

        // A second route cannot take the unmatched names too.
        (status, body) = await PostAsync("""{ "host": "*.other.catch.example", "target": "passthrough", "passthroughUpstream": "x:8443", "catchAll": true, "enabled": true }""");
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("catchAll", body["error"]!.GetValue<string>());
        Assert.DoesNotContain(Store.Routes, r => r.Host == "*.other.catch.example");

        // Only a passthrough route has it.
        (status, body) = await PostAsync("""{ "host": "plain.catch.example", "target": "proxy", "upstream": "a:80", "catchAll": true, "enabled": true }""");
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("catchAll", body["error"]!.GetValue<string>());

        // false turns it off; other routes answer false.
        (status, body) = await PostAsync("""{ "host": "*.my.catch.example", "target": "passthrough", "passthroughUpstream": "matos-services:9443", "catchAll": false, "enabled": true }""");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(body["route"]!["catchAll"]!.GetValue<bool>());
        Assert.DoesNotContain(Store.Routes, r => r.PassthroughCatchAll);
    }

    [Fact]
    public async Task Status_lists_the_new_capabilities()
    {
        var status = JsonNode.Parse(await Api().GetStringAsync("/api/v1/status"))!;

        Assert.Equal(["routeGuards", "responseHeaders", "passthrough", "passthroughCatchAll", "certificateReasons", "providerTestReason"], status["capabilities"]!.AsArray().Select(x => x!.GetValue<string>()));
    }

    [Fact]
    public async Task The_route_page_shows_and_saves_a_passthrough_route()
    {
        var auth = factory.Services.CreateScope().ServiceProvider.GetRequiredService<AuthService>();
        if (await auth.FindByLogin("pt-user") == null)
            await auth.CreateUser("pt-user", null, "pt-user-password", Matcad.Data.UserRole.User, null);
        var settings = Store.Settings;
        settings.SetupCompleted = true;
        Store.SaveSettings(settings);
        var browser = new Browser(factory);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.LoginAsync("pt-user", "pt-user-password")).StatusCode);

        var response = await browser.PostFormAsync("/Routes/Edit", "/Routes/Edit", new()
        {
            ["Host"] = "*.my.page-pass.example", ["RouteType"] = "single", ["Target"] = "passthrough", ["Enabled"] = "true",
            ["PassthroughUpstream"] = "matos-services:8443", ["PassthroughHttpUpstream"] = "http://matos-services:8081", ["PassthroughCatchAll"] = "true",
        });

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var route = Store.Routes.Single(r => r.Host == "*.my.page-pass.example");
        Assert.Equal("matos-services:8443", route.PassthroughUpstream);
        Assert.Equal("http://matos-services:8081", route.Upstream);
        var (_, html) = await browser.GetAsync($"/Routes/Edit?id={route.Id}");
        Assert.Matches("id=\"target-passthrough\"[^>]*checked|checked[^>]*id=\"target-passthrough\"", html);
        Assert.Contains("value=\"matos-services:8443\"", html);
        var (_, list) = await browser.GetAsync("/Routes?q=page-pass");
        Assert.Contains(">Passthrough</span>", list);
        Assert.Contains("TLS matos-services:8443", list);
        Assert.True(route.PassthroughCatchAll);
        Assert.Contains(">Catch-all</span>", list);

        // Without the TLS upstream the page refuses and saves nothing.
        response = await browser.PostFormAsync("/Routes/Edit", "/Routes/Edit", new()
        {
            ["Host"] = "*.my.page-pass2.example", ["Target"] = "passthrough", ["Enabled"] = "true", ["PassthroughUpstream"] = "",
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("TLS upstream", await response.Content.ReadAsStringAsync());
        Assert.DoesNotContain(Store.Routes, r => r.Host.Contains("page-pass2"));
        Store.DeleteRoute(route.Id); // the catch-all is one per Matcad: leave none behind for the other tests of the fixture
    }
}
