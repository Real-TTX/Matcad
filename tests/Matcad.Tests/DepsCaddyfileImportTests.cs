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
        // The unix socket is no host:port: the block stays raw passthrough instead of becoming a route.
        Assert.Contains("1 route block(s) could not be fully mapped", html, StringComparison.Ordinal);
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
        Assert.Contains("Imported 1 route(s), skipped 0 (host already exists). Not imported (the route rules refuse them): old.deps-import.test: ", page, StringComparison.Ordinal);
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
