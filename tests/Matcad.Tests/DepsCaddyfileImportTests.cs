using System.Net;
using System.Text;
using Matcad.Config;
using Matcad.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Matcad.Tests;

/// <summary>A Caddy admin API for the tests: answers <c>POST /adapt</c> with a fixed answer and keeps what it was sent.</summary>
public sealed class FakeCaddyAdmin
{
    public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
    public string Answer { get; set; } = """{"result":{}}""";
    public List<(string Method, string Url, string? ContentType, string Body)> Requests { get; } = [];

    /// <summary>A new handler on the same state each time (the client factory disposes the ones it no longer needs).</summary>
    public HttpMessageHandler Handler() => new AdaptHandler(this);

    private sealed class AdaptHandler(FakeCaddyAdmin caddy) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (caddy.Requests) caddy.Requests.Add((request.Method.Method, request.RequestUri!.AbsoluteUri, request.Content?.Headers.ContentType?.MediaType, body));
            return new HttpResponseMessage(caddy.Status) { Content = new StringContent(caddy.Answer, Encoding.UTF8, "application/json") };
        }
    }
}

/// <summary>
/// The Caddyfile import asks the running Caddy to adapt (<c>POST /adapt</c>, no Caddy binary in Matcad's image): what it answers, what it
/// refuses, a Caddy that cannot be reached.
/// </summary>
public sealed class DepsCaddyfileAdapterTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "matcad-tests-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly IConfiguration _cfg;
    private readonly ConfigStore _store;

    public DepsCaddyfileAdapterTests()
    {
        _cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Matcad:ConfigDir"] = _folder }).Build();
        _store = new ConfigStore(_cfg, NullLogger<ConfigStore>.Instance);
        var settings = _store.Settings;
        settings.CaddyAdminUrl = "http://caddy-test:2019/";
        _store.SaveSettings(settings);
    }

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { /* temp folder */ }
    }

    [Fact]
    public async Task The_running_Caddy_adapts_the_Caddyfile()
    {
        var caddy = new FakeCaddyAdmin
        {
            Answer = """
                {"warnings":[{"file":"Caddyfile","line":2,"directive":"header_up","message":"Unnecessary header_up X-Forwarded-For"},{"message":"no location"}],
                 "result":{"apps":{"http":{"servers":{"srv0":{"listen":[":443"]}}}}}}
                """,
        };

        var result = await Adapter(caddy.Handler()).AdaptAsync("app.example.com {\n  reverse_proxy backend:8080\n}\n");

        Assert.Null(result.Error);
        Assert.Equal("""{"apps":{"http":{"servers":{"srv0":{"listen":[":443"]}}}}}""", result.Json);
        Assert.Equal("Caddyfile:2: header_up: Unnecessary header_up X-Forwarded-For\nno location", result.Warnings);
        var request = Assert.Single(caddy.Requests);
        Assert.Equal(("POST", "http://caddy-test:2019/adapt", "text/caddyfile"), (request.Method, request.Url, request.ContentType));
        Assert.Equal("app.example.com {\n  reverse_proxy backend:8080\n}\n", request.Body);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, """{"error":"adapting config using caddyfile: Caddyfile:3: unrecognized directive: revers_proxy"}""",
        "adapting config using caddyfile: Caddyfile:3: unrecognized directive: revers_proxy")]
    [InlineData(HttpStatusCode.InternalServerError, "something broke", "Caddy answered 500: something broke")]
    [InlineData(HttpStatusCode.NotFound, "", "Caddy answered 404.")]
    [InlineData(HttpStatusCode.OK, """{"warnings":[]}""", "Caddy's answer has no adapted config.")]
    [InlineData(HttpStatusCode.OK, "<html>", "Caddy's answer could not be read.")]
    public async Task What_Caddy_refuses_is_said(HttpStatusCode status, string answer, string expected)
    {
        var result = await Adapter(new FakeCaddyAdmin { Status = status, Answer = answer }.Handler()).AdaptAsync("x");

        Assert.Null(result.Json);
        Assert.Equal(expected, result.Error);
    }

    [Fact]
    public async Task A_Caddy_that_cannot_be_reached_is_said()
    {
        var down = await Adapter(new Throwing(new HttpRequestException("Connection refused"))).AdaptAsync("x");
        Assert.Null(down.Json);
        Assert.StartsWith("Caddy's admin API at http://caddy-test:2019 cannot be reached (Connection refused).", down.Error, StringComparison.Ordinal);

        // HttpClient's timeout arrives as a cancellation that the request did not ask for.
        var slow = await Adapter(new Throwing(new TaskCanceledException("timeout", new TimeoutException()))).AdaptAsync("x");
        Assert.Equal("Caddy did not answer within 15 seconds (http://caddy-test:2019).", slow.Error);
    }

    [Fact]
    public async Task An_aborted_request_stops_the_call()
    {
        // A Caddy that takes its time, and a browser that goes away meanwhile.
        using var aborted = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Adapter(new Hanging()).AdaptAsync("x", aborted.Token));
    }

    private sealed class Hanging : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private CaddyfileAdapter Adapter(HttpMessageHandler handler)
    {
        var factory = new Factory(handler);
        var caddy = new CaddyService(factory, new CaddyConfigGenerator(_store, new RouteProvider(_store, new DockerRouteCache(), _cfg), _cfg), _store, _cfg, NullLogger<CaddyService>.Instance);
        return new CaddyfileAdapter(factory, caddy, NullLogger<CaddyfileAdapter>.Instance);
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(CaddyfileAdapter.Client, name);
            return new HttpClient(handler, disposeHandler: false);
        }
    }

    private sealed class Throwing(Exception error) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => throw error;
    }
}

/// <summary>The whole app with a fake Caddy that adapts: what the Caddyfile import page makes of Caddy's answer.</summary>
public sealed class DepsImportFactory : PlatformFactory
{
    public FakeCaddyAdmin Caddy { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
            services.AddHttpClient(CaddyfileAdapter.Client).ConfigurePrimaryHttpMessageHandler(() => Caddy.Handler()));
    }
}

/// <summary>Imported routes are built by the rules of the route page (<see cref="RouteEditor.Apply"/>); what they refuse is listed and left out.</summary>
public sealed class DepsCaddyfileImportTests : IClassFixture<DepsImportFactory>
{
    // What Caddy answers for a Caddyfile with a good site, a redirect to ftp://, a host from a placeholder, a wildcard without a DNS provider
    // and a proxy to a unix socket (written the way `caddy adapt` writes site blocks).
    private const string Adapted = """
        {"result":{"apps":{"http":{"servers":{"srv0":{"listen":[":443"],"routes":[
          {"match":[{"host":["app.deps-import.test"]}],"handle":[{"handler":"subroute","routes":[{"handle":[{"handler":"reverse_proxy","upstreams":[{"dial":"backend:8080"}]}]}]}],"terminal":true},
          {"match":[{"host":["old.deps-import.test"]}],"handle":[{"handler":"subroute","routes":[{"handle":[{"handler":"static_response","headers":{"Location":["ftp://files.deps-import.test"]},"status_code":302}]}]}],"terminal":true},
          {"match":[{"host":["{env.SITE}"]}],"handle":[{"handler":"subroute","routes":[{"handle":[{"handler":"reverse_proxy","upstreams":[{"dial":"web:80"}]}]}]}],"terminal":true},
          {"match":[{"host":["*.wild.deps-import.test"]}],"handle":[{"handler":"subroute","routes":[{"handle":[{"handler":"reverse_proxy","upstreams":[{"dial":"w:80"}]}]}]}],"terminal":true},
          {"match":[{"host":["sock.deps-import.test"]}],"handle":[{"handler":"subroute","routes":[{"handle":[{"handler":"reverse_proxy","upstreams":[{"dial":"unix//run/app.sock"}]}]}]}],"terminal":true}
        ]}}}}}}
        """;

    private const string Caddyfile = "app.deps-import.test {\n  reverse_proxy backend:8080\n}\n";

    private readonly DepsImportFactory _site;

    public DepsCaddyfileImportTests(DepsImportFactory site)
    {
        _site = site;
        _site.Caddy.Answer = Adapted;
    }

    [Fact]
    public async Task The_preview_lists_what_the_route_rules_refuse()
    {
        var browser = await SignedInAsync();

        var html = WebUtility.HtmlDecode(await (await PostAsync(browser, "Preview")).Content.ReadAsStringAsync());

        // Every route of the Caddyfile is a row of the preview that says what becomes of it, the refused ones with the reason.
        Assert.Contains("Refused</span> <span class=\"mat-muted\">The redirect target must be an http:// or https:// URL.", Row(html, "old.deps-import.test"), StringComparison.Ordinal);
        Assert.Contains("Refused</span> <span class=\"mat-muted\">The host must be a plain domain name", Row(html, "{env.SITE}"), StringComparison.Ordinal);
        Assert.Contains("Refused</span> <span class=\"mat-muted\">A wildcard route requires a DNS provider", Row(html, "*.wild.deps-import.test"), StringComparison.Ordinal);
        Assert.DoesNotContain("Refused", Row(html, "app.deps-import.test"), StringComparison.Ordinal); // new, or skipped once the other test imported it
        Assert.Contains("3 refused", html, StringComparison.Ordinal);
        // The unix socket is no host:port: the block does not become a route, and its row says why.
        var socket = Row(html, "sock.deps-import.test");
        Assert.Matches("(Kept as extra JSON|Not imported)</span> <span class=\"mat-muted\">Its target unix//run/app\\.sock is no host and port\\.", socket);
        Assert.DoesNotContain("(s)", html, StringComparison.Ordinal);
        var adapt = _site.Caddy.Requests.Last();
        Assert.Equal(("POST", "http://127.0.0.1:9/adapt", "text/caddyfile", Caddyfile), adapt);
    }

    [Fact]
    public async Task Apply_imports_only_what_the_route_rules_accept()
    {
        var browser = await SignedInAsync();

        var response = await PostAsync(browser, "Apply");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var routes = _site.Services.GetRequiredService<ConfigStore>().Routes.Where(r => r.Host.Contains("deps-import", StringComparison.Ordinal) || r.Host.Contains('{')).ToList();
        var route = Assert.Single(routes);
        Assert.Equal(("app.deps-import.test", "app.deps-import.test", "http://backend:8080", true), (route.Host, route.Name, route.Upstream, route.Enabled));
        var page = WebUtility.HtmlDecode(await browser.GetStringAsync(response.Headers.Location!.OriginalString));
        Assert.Contains("1 route imported. 1 block is kept as extra JSON. Refused: old.deps-import.test: ", page, StringComparison.Ordinal);
        Assert.Matches("mat-alert--warning[^>]*>(?:(?!mat-alert__body).)*mat-alert__body\">(?:(?!</div>).)*1 route imported", page.ReplaceLineEndings(" ")); // to be read, not a toast

        // A second time: nothing is new, and what the extra JSON already holds is not written over.
        var stored = _site.Services.GetRequiredService<ConfigStore>().Settings.RawCaddyJson;
        var again = WebUtility.HtmlDecode(await (await PostAsync(browser, "Preview")).Content.ReadAsStringAsync());
        Assert.Contains("Skipped", Row(again, "app.deps-import.test"), StringComparison.Ordinal);
        Assert.Contains("The extra JSON is already in use.", Row(again, "sock.deps-import.test"), StringComparison.Ordinal);
        Assert.DoesNotContain("handler=Apply", again, StringComparison.Ordinal);
        await PostAsync(browser, "Apply");
        Assert.Equal(stored, _site.Services.GetRequiredService<ConfigStore>().Settings.RawCaddyJson);
        Assert.Contains("sock.deps-import.test", stored, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_button_says_how_many_routes_come_and_a_remark_about_the_format_is_left_out()
    {
        const string two = """
            {"warnings":[{"file":"Caddyfile","line":2,"message":"Caddyfile input is not formatted; run 'caddy fmt --overwrite' to fix inconsistencies"}],
             "result":{"apps":{"http":{"servers":{"srv0":{"listen":[":443"],"routes":[
              {"match":[{"host":["one.deps-count.test","two.deps-count.test"]}],"handle":[{"handler":"subroute","routes":[{"handle":[{"handler":"reverse_proxy","upstreams":[{"dial":"b:80"}]}]}]}],"terminal":true}
            ]}}}}}}
            """;
        _site.Caddy.Answer = two;
        var browser = await SignedInAsync();

        var html = await (await PostAsync(browser, "Preview")).Content.ReadAsStringAsync();

        Assert.Contains("<span>Import 2 routes</span>", html, StringComparison.Ordinal);
        Assert.Contains("mat-pill--info\">New</span>", Row(html, "one.deps-count.test"), StringComparison.Ordinal);
        Assert.DoesNotContain("not formatted", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Caddy has a remark.", html, StringComparison.Ordinal);
        Assert.True(html.IndexOf("id=\"preview-title\"", StringComparison.Ordinal) < html.IndexOf("Change the Caddyfile", StringComparison.Ordinal));
    }

    [Fact]
    public async Task What_would_lose_its_protection_is_not_imported_and_the_page_says_so()
    {
        // A site with a client certificate, and one whose login a route cannot have: the wildcard route of Matcad would answer for it.
        using var site = new DepsImportFactory();
        var page = new DepsCaddyfileImportTests(site);
        site.Caddy.Answer = """
            {"result":{"apps":{"http":{"servers":{"srv0":{"listen":[":443"],"routes":[
              {"match":[{"host":["secure.deps-closed.test"]}],"handle":[{"handler":"subroute","routes":[{"handle":[{"handler":"authentication","providers":{"http_basic":{"accounts":[{"password":"$argon2id$v=19$m=47104,t=1,p=1$c2FsdHNhbHRzYWx0$aGFzaGhhc2hoYXNoaGFzaA","username":"bob"}],"hash":{"algorithm":"argon2id"},"hash_cache":{}}}},{"handler":"reverse_proxy","upstreams":[{"dial":"a:80"}]}]}]}],"terminal":true},
              {"match":[{"host":["cert.deps-closed.test"]}],"handle":[{"handler":"subroute","routes":[{"handle":[{"handler":"reverse_proxy","upstreams":[{"dial":"a:80"}]}]}]}],"terminal":true}],
              "tls_connection_policies":[{"match":{"sni":["cert.deps-closed.test"]},"client_authentication":{"mode":"require_and_verify"}},{}]}}}}}}
            """;
        var store = site.Services.GetRequiredService<ConfigStore>();
        store.UpsertRoute(new RouteConfig { Host = "*.deps-closed.test", Name = "wildcard", Wildcard = true, Upstream = "http://z:80", Enabled = true }, null);
        var browser = await page.SignedInAsync();

        var html = WebUtility.HtmlDecode(await (await PostAsync(browser, "Preview")).Content.ReadAsStringAsync());

        Assert.Contains("Not imported</span> <span class=\"mat-muted\">Its passwords are not bcrypt hashes. The route *.deps-closed.test would answer before it.</span>", Row(html, "secure.deps-closed.test"), StringComparison.Ordinal);
        Assert.Contains("Not imported</span> <span class=\"mat-muted\">It asks for a client certificate.</span>", Row(html, "cert.deps-closed.test"), StringComparison.Ordinal);
        Assert.Contains("0 new routes · 2 not imported", html, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=Apply", html, StringComparison.Ordinal);

        // Also when the form is sent all the same.
        var response = await PostAsync(browser, "Apply");
        Assert.Equal("*.deps-closed.test", Assert.Single(store.Routes).Host);
        Assert.True(string.IsNullOrEmpty(store.Settings.RawCaddyJson));
        var after = WebUtility.HtmlDecode(await browser.GetStringAsync(response.Headers.Location!.OriginalString));
        Assert.Contains("0 routes imported. Not imported: secure.deps-closed.test: Its passwords are not bcrypt hashes.", after, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_new_route_that_loses_the_DNS_challenge_says_so()
    {
        _site.Caddy.Answer = """
            {"result":{"apps":{"http":{"servers":{"srv0":{"listen":[":443"],"routes":[
              {"match":[{"host":["nas.deps-dns.test"]}],"handle":[{"handler":"subroute","routes":[{"handle":[{"handler":"reverse_proxy","upstreams":[{"dial":"a:80"}]}]}]}],"terminal":true},
              {"match":[{"host":["www.deps-other.test"]}],"handle":[{"handler":"subroute","routes":[{"handle":[{"handler":"reverse_proxy","upstreams":[{"dial":"a:80"}]}]}]}],"terminal":true}]}}},
              "tls":{"automation":{"policies":[{"subjects":["nas.deps-dns.test"],"issuers":[{"challenges":{"dns":{"provider":{"auth_api_token":"tok","name":"hetzner"}}},"module":"acme"}]}]}}}}}
            """;

        var html = await (await PostAsync(await SignedInAsync(), "Preview")).Content.ReadAsStringAsync();

        Assert.Matches("New</span>\\s*<span class=\"mat-muted\">Without the DNS challenge: the name has to be reachable from the internet\\.</span>", Row(html, "nas.deps-dns.test"));
        Assert.DoesNotContain("DNS challenge", Row(html, "www.deps-other.test"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Every_wildcard_is_stored_with_the_provider_of_its_own_credentials()
    {
        using var site = new DepsImportFactory();
        var page = new DepsCaddyfileImportTests(site);
        site.Caddy.Answer = """
            {"result":{"apps":{"http":{"servers":{"srv0":{"listen":[":443"],"routes":[
              {"match":[{"host":["*.deps-one.test"]}],"handle":[{"handler":"subroute","routes":[{"handle":[{"handler":"reverse_proxy","upstreams":[{"dial":"a:80"}]}]}]}],"terminal":true},
              {"match":[{"host":["*.deps-two.test"]}],"handle":[{"handler":"subroute","routes":[{"handle":[{"handler":"reverse_proxy","upstreams":[{"dial":"b:80"}]}]}]}],"terminal":true}]}}},
              "tls":{"automation":{"policies":[
                {"subjects":["*.deps-one.test"],"issuers":[{"challenges":{"dns":{"provider":{"auth_api_token":"tokA","name":"hetzner"}}},"module":"acme"}]},
                {"subjects":["*.deps-two.test"],"issuers":[{"challenges":{"dns":{"provider":{"auth_api_token":"tokB","name":"hetzner"}}},"module":"acme"}]}]}}}}}
            """;
        var store = site.Services.GetRequiredService<ConfigStore>();
        store.UpsertProvider(new ProviderConfig { Name = "other account", Type = "hetzner", Credentials = new() { ["auth_api_token"] = "tokC" } }, null);
        var mine = new ProviderConfig { Name = "my hetzner", Type = "hetzner", Credentials = new() { ["auth_api_token"] = "tokB" } };
        store.UpsertProvider(mine, null);
        var browser = await page.SignedInAsync();

        var html = WebUtility.HtmlDecode(await (await PostAsync(browser, "Preview")).Content.ReadAsStringAsync());
        Assert.Contains(">Imported hetzner (deps-one.test)<", Row(html, "*.deps-one.test"), StringComparison.Ordinal);
        Assert.Contains(">my hetzner<", Row(html, "*.deps-two.test"), StringComparison.Ordinal); // stored already, with the same credentials

        await PostAsync(browser, "Apply");

        ProviderConfig Of(string host) => store.Providers.Single(p => p.Id == store.Routes.Single(r => r.Host == host).ProviderId);
        Assert.Equal(("Imported hetzner (deps-one.test)", "tokA"), (Of("*.deps-one.test").Name, Of("*.deps-one.test").Credentials["auth_api_token"]));
        Assert.Equal(mine.Id, Of("*.deps-two.test").Id);
        Assert.Equal(3, store.Providers.Count);
    }

    [Theory]
    [InlineData("""{"match":[{"host":["x.test"],"path":["/a/*"]}],"handle":[]}""", "x.test", "It has a condition other than the host.")]
    [InlineData("""{"handle":[{"handler":"subroute","routes":[]}]}""", "Every host", "It names no host.")]
    [InlineData("""{"match":[{"host":["x.test","y.test"]}],"handle":[{"handler":"subroute","routes":[{"handle":[{"handler":"file_server"}]}]}]}""", "x.test, y.test", "It uses file_server, which a route does not have.")]
    [InlineData("""{"match":[{"host":["x.test"]}],"handle":[{"handler":"subroute","routes":[{"handle":[{"handler":"reverse_proxy","upstreams":[{"dial":"auth:9091"}],"handle_response":[]}]}]}]}""", "x.test", "Its sign-in is another service (forward_auth).")]
    public void A_block_that_becomes_no_route_says_why(string route, string hosts, string reason)
    {
        var plan = new CaddyfileImporter().Analyze($"{{\"apps\":{{\"http\":{{\"servers\":{{\"srv0\":{{\"routes\":[{route}]}}}}}}}}}}");

        Assert.Empty(plan.Routes);
        Assert.Equal(new CaddyfileImporter.KeptBlock(hosts, reason), Assert.Single(plan.Kept));
    }

    /// <summary>The row of the preview table for a host.</summary>
    private static string Row(string html, string host)
    {
        var row = System.Text.RegularExpressions.Regex.Matches(html, "<tr[ >].*?</tr>", System.Text.RegularExpressions.RegexOptions.Singleline)
            .Select(m => m.Value).FirstOrDefault(r => r.Contains(">" + host + "<", StringComparison.Ordinal));
        Assert.NotNull(row);
        return row;
    }

    private async Task<HttpClient> SignedInAsync()
    {
        var browser = _site.Browser();
        var signIn = await PlatformFactory.SignInLocallyAsync(browser, "admin", PlatformFactory.AdminPassword);
        Assert.Equal(HttpStatusCode.Redirect, signIn.StatusCode);
        return browser;
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient browser, string handler)
    {
        var page = await browser.GetStringAsync("/Settings/Import");
        return await browser.PostAsync($"/Settings/Import?handler={handler}", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = PlatformFactory.Token(page),
            ["Caddyfile"] = Caddyfile,
        }));
    }
}
