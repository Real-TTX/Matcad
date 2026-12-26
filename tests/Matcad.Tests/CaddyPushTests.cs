using System.Net;
using System.Text;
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
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Matcad.Tests;

/// <summary>Caddy's admin API for the tests of the push: <see cref="Refuse"/> says for each config whether Caddy refuses it (and why).</summary>
internal sealed class PushedCaddy : IHttpClientFactory
{
    public Func<string, string?> Refuse { get; set; } = _ => null;
    public bool Down { get; set; }
    public string Adapted { get; set; } = "{}";
    public List<(string Body, string? CacheControl)> Loads { get; } = [];

    public HttpMessageHandler Handler() => new Answers(this);
    public HttpClient CreateClient(string name) => new(Handler());

    private sealed class Answers(PushedCaddy caddy) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (caddy.Down) throw new HttpRequestException("Connection refused");
            static HttpResponseMessage Json(HttpStatusCode status, string text) => new(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/adapt": return Json(HttpStatusCode.OK, "{\"result\":" + caddy.Adapted + "}");
                case "/load":
                    var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                    lock (caddy.Loads) caddy.Loads.Add((body, request.Headers.CacheControl?.ToString()));
                    return caddy.Refuse(body) is { } why
                        ? Json(HttpStatusCode.BadRequest, new JsonObject { ["error"] = "loading config: loading new config: " + why }.ToJsonString())
                        : Json(HttpStatusCode.OK, "");
                default: return Json(HttpStatusCode.OK, "[\":443\"]");
            }
        }
    }
}

public sealed class CaddyPushTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "matcad-tests-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ConfigStore _store;
    private readonly CaddyConfigGenerator _generator;
    private readonly PushedCaddy _api = new();
    private readonly CaddyService _caddy;

    public CaddyPushTests()
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Matcad:ConfigDir"] = _folder }).Build();
        _store = new ConfigStore(cfg, NullLogger<ConfigStore>.Instance);
        _generator = new CaddyConfigGenerator(_store, new RouteProvider(_store, new DockerRouteCache(), cfg), cfg);
        _caddy = new CaddyService(_api, _generator, _store, cfg, NullLogger<CaddyService>.Instance);
    }

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { /* temp folder */ }
    }

    private void Settings(Action<MatcadSettings> change) => _store.SaveSettings(_store.Settings.Clone().With(change));

    private JsonArray? Policies() => JsonNode.Parse(_caddy.BuildJson())!["apps"]!["tls"]?["automation"]?["policies"]?.AsArray();

    // ---- the ACME e-mail address of single hosts ---------------------------------------------------------

    [Fact]
    public void The_acme_address_reaches_single_hosts_as_the_last_policy()
    {
        _store.UpsertProvider(new ProviderConfig { Name = "netcup", Type = "netcup" }, null);
        _store.UpsertRoute(new RouteConfig { Host = "*.example.org", Wildcard = true, Upstream = "a:1", ProviderId = _store.Providers.Single().Id }, null);
        _store.UpsertRoute(new RouteConfig { Host = "app.example.org", Upstream = "a:1" }, null);
        var before = _caddy.BuildJson();
        Settings(s => s.AcmeEmail = "certs@contoso.com");
        Assert.Single(Policies()!); // the wildcard covers everything: no policy without use

        _store.UpsertRoute(new RouteConfig { Host = "shop.example.net", Upstream = "a:1" }, null);

        Assert.Equal(2, Policies()!.Count);
        Assert.Equal(["*.example.org"], Policies()![0]!["subjects"]!.AsArray().Select(s => s!.GetValue<string>()));
        Assert.Equal("netcup", Policies()![0]!["issuers"]![0]!["challenges"]!["dns"]!["provider"]!["name"]!.GetValue<string>());
        Assert.Equal("""{"issuers":[{"module":"acme","email":"certs@contoso.com"}]}""", Policies()![1]!.ToJsonString());

        // Without an address, or with a placeholder that the authority refuses, nothing changes.
        _store.DeleteRoute(_store.Routes.Single(r => r.Host == "shop.example.net").Id);
        Settings(s => s.AcmeEmail = "");
        Assert.Equal(before, _caddy.BuildJson());
        _store.UpsertRoute(new RouteConfig { Host = "shop.example.net", Upstream = "a:1" }, null);
        var without = _caddy.BuildJson();
        Settings(s => s.AcmeEmail = "admin@example.com");
        Assert.Equal(without, _caddy.BuildJson());
    }

    [Theory]
    [InlineData("certs@contoso.com", true)]
    [InlineData(" first.last+tag@mail.contoso.com ", true)]
    [InlineData("admin@example.org", false)]
    [InlineData("admin@nas.local", false)]
    [InlineData("admin@home.lan", false)]
    [InlineData("admin@localhost", false)]
    [InlineData("admin@192.168.1.2", false)]
    [InlineData("a@b@contoso.com", false)]
    [InlineData("a b@contoso.com", false)]
    [InlineData("admin", false)]
    [InlineData("", false)]
    public void An_address_that_an_authority_refuses_never_reaches_caddy(string address, bool usable)
    {
        _store.UpsertRoute(new RouteConfig { Host = "shop.contoso.com", Upstream = "a:1" }, null);
        Settings(s => s.AcmeEmail = address);

        Assert.Equal(usable ? 1 : 0, Policies()?.Count ?? 0);
        Assert.Equal(usable, AcmeAddress.Usable(address) == address.Trim() && address.Length > 0);
        Assert.Equal(usable || address.Length == 0, AcmeAddress.MayStore(address, ""));
        Assert.True(AcmeAddress.MayStore(address, address)); // what is stored already does not block another change
    }

    [Fact]
    public void A_public_address_as_host_keeps_the_internal_ca()
    {
        _store.UpsertRoute(new RouteConfig { Host = "shop.contoso.com", Upstream = "a:1" }, null);
        _store.UpsertRoute(new RouteConfig { Host = "203.0.113.7", Upstream = "a:1" }, null);
        Settings(s => s.AcmeEmail = "certs@contoso.com");

        Assert.Equal("""{"subjects":["203.0.113.7"],"issuers":[{"module":"internal"}]}""", Policies()![0]!.ToJsonString());
        Assert.Equal(2, Policies()!.Count);

        Settings(s => s.RawCaddyJson = """{"apps":{"tls":{"automation":{"policies":[{"subjects":["203.0.113.7"],"issuers":[{"module":"acme"}]}]}}}}""");
        Assert.Equal(2, Policies()!.Count); // a name in two policies is refused by Caddy
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("nas.localhost")]
    [InlineData("192.168.1.2")]
    public void A_host_of_the_internal_ca_needs_no_policy(string host)
    {
        Settings(s => s.AcmeEmail = "certs@contoso.com");
        _store.UpsertRoute(new RouteConfig { Host = host, Upstream = "a:1" }, null);
        _store.UpsertRoute(new RouteConfig { ListenPort = 8100, Upstream = "http://a:1" }, null);

        Assert.Null(Policies());
    }

    [Fact]
    public void The_policies_of_the_extra_json_come_first_and_its_own_default_stays_the_only_one()
    {
        // Caddy takes the first policy that fits a name, and refuses a second one without names ("will never be used").
        _store.UpsertRoute(new RouteConfig { Host = "shop.example.net", Upstream = "a:1" }, null);
        Settings(s =>
        {
            s.AcmeEmail = "certs@contoso.com";
            s.RawCaddyJson = """{"apps":{"tls":{"automation":{"policies":[{"subjects":["shop.example.net"],"issuers":[{"module":"internal"}]}]}}}}""";
        });
        Assert.Equal(["internal", "acme"], Policies()!.Select(p => p!["issuers"]![0]!["module"]!.GetValue<string>()));

        Settings(s => s.RawCaddyJson = """{"apps":{"tls":{"automation":{"policies":[{"issuers":[{"module":"internal"}]}]}}}}""");
        Assert.Equal("internal", Assert.Single(Policies()!)!["issuers"]![0]!["module"]!.GetValue<string>());

        Settings(s => s.RawCaddyJson = """{"apps":{"tls":null}}""");
        Assert.Single(Policies()!);
    }

    // ---- a forced load -----------------------------------------------------------------------------------

    [Fact]
    public async Task Try_again_loads_the_same_config_by_force_at_most_once_a_minute()
    {
        await _caddy.ApplyAsync();
        Assert.Null(_api.Loads.Single().CacheControl);

        _api.Down = true;
        Assert.Equal(CaddyApplyFailure.Unreachable, (await _caddy.RetryCertificatesAsync())!.Value.Failure);
        _api.Down = false; // nothing was ordered, so the next try is not held back
        Assert.True((await _caddy.RetryCertificatesAsync())!.Value.Ok);
        Assert.Equal("must-revalidate", _api.Loads.Last().CacheControl);
        Assert.Equal(_api.Loads[0].Body, _api.Loads.Last().Body);

        Assert.Null(await _caddy.RetryCertificatesAsync());
        Assert.Equal(2, _api.Loads.Count);
    }

    [Fact]
    public void The_check_after_try_again_waits_for_caddy_and_the_loop_wakes_for_it()
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Matcad:ConfigDir"] = _folder }).Build();
        var monitor = new ProxyMonitor(_caddy, new RouteProvider(_store, new DockerRouteCache(), cfg), _store, cfg, NullLogger<ProxyMonitor>.Instance);
        var usual = monitor.Pause(DateTimeOffset.UtcNow);
        Assert.False(monitor.CheckingCertificates);
        Assert.False(monitor.RetryCheckDue(DateTimeOffset.UtcNow.AddDays(1)));

        monitor.CheckAfterRetry();

        var now = DateTimeOffset.UtcNow;
        Assert.True(monitor.Retrying);
        Assert.True(monitor.CheckingCertificates); // the page keeps updating itself until the result is there
        Assert.False(monitor.RetryCheckDue(now));
        Assert.True(monitor.RetryCheckDue(now + ProxyMonitor.RetryTime));
        Assert.Equal(usual, monitor.Pause(now));
        Assert.InRange(monitor.Pause(now + ProxyMonitor.RetryTime - TimeSpan.FromSeconds(2)), TimeSpan.Zero, TimeSpan.FromSeconds(2));
        Assert.Equal(TimeSpan.Zero, monitor.Pause(now + ProxyMonitor.RetryTime));
    }

    // ---- extra JSON ---------------------------------------------------------------------------------------

    [Fact]
    public async Task Extra_json_that_caddy_refuses_gives_way_to_the_old_text()
    {
        Settings(s => s.RawCaddyJson = """{"apps":{"broken":{}}}""");
        _api.Refuse = body => body.Contains("\"broken\"") ? "unknown module: broken" : null;

        var (push, refused) = await _caddy.ApplyExtraJsonAsync("{}");

        Assert.Equal("unknown module: broken", refused);
        Assert.True(push.Ok);
        Assert.Equal("{}", _store.Settings.RawCaddyJson);
        Assert.DoesNotContain("broken", _api.Loads.Last().Body);
    }

    [Fact]
    public async Task Extra_json_stays_when_it_is_not_the_reason_or_caddy_cannot_be_asked()
    {
        Settings(s => s.RawCaddyJson = "{\"x\":{}}");
        _api.Refuse = _ => "a route is wrong";
        var (push, refused) = await _caddy.ApplyExtraJsonAsync("");
        Assert.Null(refused);
        Assert.Equal(CaddyApplyFailure.Refused, push.Failure);
        Assert.Equal("{\"x\":{}}", _store.Settings.RawCaddyJson);

        _api.Down = true;
        (push, refused) = await _caddy.ApplyExtraJsonAsync("");
        Assert.Null(refused);
        Assert.Equal(CaddyApplyFailure.Unreachable, push.Failure);
        Assert.Equal("{\"x\":{}}", _store.Settings.RawCaddyJson);
    }

    [Theory]
    [InlineData("400: {\"error\":\"loading config: loading new config: loading http app module: bad\"}", "loading http app module: bad")]
    [InlineData("502: <html>{}", "502: <html>{}")]
    [InlineData("Connection refused", "Connection refused")]
    [InlineData(null, "")]
    public void Caddys_answer_is_shown_without_its_wrapping(string? error, string text) => Assert.Equal(text, CaddyApplyResult.Plain(error));

    // ---- certificates --------------------------------------------------------------------------------------

    [Theory]
    [InlineData("HTTP challenge: context canceled", "The last try was interrupted. Caddy tries again.")]
    [InlineData("ACME: urn:ietf:params:acme:error:rateLimited: too many certificates", "Too many attempts. Caddy tries again later.")]
    [InlineData("HTTP 400 urn:ietf:params:acme:error:invalidContact - Error validating contact(s) :: contact email has invalid domain", "The certificate authority does not accept the ACME e-mail address.")]
    public void A_reason_that_is_not_the_host_says_so(string stored, string text) => Assert.Equal(text, CertificateText.Short(stored, dnsChallenge: false));
}

/// <summary>The pages that push: extra JSON at its field, the last step of the setup, "Try again" of the certificates, the Caddyfile import.</summary>
public sealed class CaddyPushPageTests : IDisposable
{
    private readonly MatcadFactory _factory = new();
    private readonly WebApplicationFactory<Program> _app;
    private readonly PushedCaddy _api = new();

    public CaddyPushPageTests() => _app = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
    {
        foreach (var client in new[] { Options.DefaultName, CaddyfileAdapter.Client }) s.AddHttpClient(client).ConfigurePrimaryHttpMessageHandler(_api.Handler);
    }));

    public void Dispose()
    {
        _app.Dispose();
        _factory.Dispose();
    }

    private ConfigStore Store => _app.Services.GetRequiredService<ConfigStore>();

    private async Task<Browser> AdminAsync()
    {
        const string name = "push-admin";
        using (var scope = _app.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AuthService>().CreateUser(name, $"{name}@contoso.com", name + "-password", UserRole.Admin, null);
        Store.SaveSettings(Store.Settings.Clone().With(s => s.SetupCompleted = true));
        var browser = new Browser(_app);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.LoginAsync(name, name + "-password")).StatusCode);
        return browser;
    }

    private static async Task<string> TextOf(HttpResponseMessage response) => WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

    private static Task<HttpResponseMessage> SaveCaddyAsync(Browser browser, string raw, string email = "") =>
        browser.PostFormAsync("/Settings?tab=caddy", "/Settings?handler=Caddy", new()
        {
            ["CaddyAdminUrl"] = "", ["AcmeEmail"] = email, ["AcmePropagationDelaySeconds"] = "0", ["AcmePropagationTimeoutSeconds"] = "0", ["RawCaddyJson"] = raw,
        });

    [Theory]
    [InlineData("[1]")]
    [InlineData("\"x\"")]
    [InlineData("null")]
    public async Task Extra_json_that_is_no_object_is_refused(string raw)
    {
        var browser = await AdminAsync();

        var html = await TextOf(await SaveCaddyAsync(browser, raw));

        Assert.Contains("Extra JSON: This must be a JSON object: { ... }.", html);
        Assert.Contains("Nothing was saved.", html);
        Assert.Equal("", Store.Settings.RawCaddyJson);
    }

    [Fact]
    public async Task Extra_json_that_caddy_refuses_stays_in_the_field_and_the_old_one_in_use()
    {
        var browser = await AdminAsync();
        Assert.Equal(HttpStatusCode.Redirect, (await SaveCaddyAsync(browser, "{\"apps\":{}}")).StatusCode);
        _api.Refuse = body => body.Contains("\"broken\"") ? "unknown module: broken" : null;

        var response = await SaveCaddyAsync(browser, "{\"broken\":{}}", "certs@contoso.com");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await TextOf(response);
        Assert.Contains("Saved without the extra JSON.", html);
        Assert.Contains("Caddy refused this, the old text is still in use: unknown module: broken", html);
        Assert.Contains("{\"broken\":{}}</textarea>", html);
        Assert.Equal("{\"apps\":{}}", Store.Settings.RawCaddyJson);
        Assert.Equal("certs@contoso.com", Store.Settings.AcmeEmail);
        Assert.True(_app.Services.GetRequiredService<CaddyService>().LastApply!.Ok);
    }

    [Fact]
    public async Task Extra_json_is_saved_while_caddy_cannot_be_reached()
    {
        var browser = await AdminAsync();
        _api.Down = true;

        Assert.Equal(HttpStatusCode.Redirect, (await SaveCaddyAsync(browser, "{\"later\":{}}")).StatusCode);

        Assert.Equal("{\"later\":{}}", Store.Settings.RawCaddyJson);
    }

    [Fact]
    public async Task The_import_leaves_out_the_blocks_that_caddy_refuses()
    {
        var browser = await AdminAsync();
        // A block with a handler Matcad has no route for: it would be kept as extra JSON.
        _api.Adapted = """{"apps":{"http":{"servers":{"srv0":{"listen":[":443"],"routes":[{"match":[{"host":["files.push.test"]}],"handle":[{"handler":"subroute","routes":[{"handle":[{"handler":"file_server"}]}]}],"terminal":true}]}}}}}""";
        _api.Refuse = body => body.Contains("file_server") ? "no such folder" : null;

        var response = await browser.PostFormAsync("/Settings/Import", "/Settings/Import?handler=Apply", new() { ["Caddyfile"] = "files.push.test { file_server }" });

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("", Store.Settings.RawCaddyJson);
        var html = WebUtility.HtmlDecode((await browser.GetAsync("/Routes")).Body);
        Assert.Contains("Not imported, Caddy refused the extra JSON for files.push.test: no such folder", html);
        Assert.DoesNotContain("kept as extra JSON", html);
    }

    [Fact]
    public async Task The_last_step_of_the_setup_says_whether_caddy_took_the_configuration()
    {
        var browser = await AdminAsync();
        await browser.PostFormAsync("/Setup?step=provider", "/Setup?handler=SkipProvider", new());
        var done = (await browser.GetAsync("/Setup?step=done")).Body;
        Assert.Contains("Caddy is connected.", done);
        Assert.Matches("<a class=\"mat-btn mat-btn--primary\" href=\"/Routes/Edit\">", done);
        Assert.Matches("<a class=\"mat-btn mat-btn--secondary\" href=\"/Settings/Import\">", done);
        Assert.Contains("Go to the dashboard", done);
        Assert.Single(Regex.Matches(done, "mat-btn--primary"));

        _api.Down = true;
        await browser.PostFormAsync("/Setup?step=done", "/Setup?handler=TryAgain", new());
        done = (await browser.GetAsync("/Setup?step=done")).Body;
        Assert.Contains("Caddy cannot be reached", done);
        Assert.Contains("http://127.0.0.1:1", done);
        Assert.Matches("<a class=\"mat-btn mat-btn--primary\" href=\"/Settings\\?tab=caddy\">", done);
        Assert.Single(Regex.Matches(done, "mat-btn--primary"));
        Assert.Contains("Go to the dashboard", done);
        Assert.True(Store.Settings.SetupCompleted);

        _api.Down = false;
        _api.Refuse = _ => "unknown module";
        Assert.Equal("/Setup?step=done", (await browser.PostFormAsync("/Setup?step=done", "/Setup?handler=TryAgain", new())).Headers.Location!.OriginalString);
        done = (await browser.GetAsync("/Setup?step=done")).Body;
        Assert.Contains("Caddy did not take the configuration", done);
        Assert.Contains("unknown module", done);
    }

    [Fact]
    public async Task Failed_certificates_can_be_tried_again()
    {
        var browser = await AdminAsync();
        var provider = new ProviderConfig { Name = "push-dns", Type = "netcup" };
        Store.UpsertProvider(provider, null);
        Store.UpsertRoute(new RouteConfig { Host = "*.push.test", Wildcard = true, Upstream = "a:1", ProviderId = provider.Id, Enabled = true }, null);
        Store.UpsertRoute(new RouteConfig { Host = "app.push.test", Upstream = "a:1", Enabled = true }, null);
        var covered = Store.Routes.Single(r => r.Host == "app.push.test").Id;
        Assert.DoesNotContain("Try again", (await browser.GetAsync("/Certificates")).Body);

        void Fail(string error) => _app.Services.GetRequiredService<CertificateFailures>()
            .Apply(new TlsLogEvent(TlsLogKind.Failure, "*.push.test", "dns-01", error, DateTimeOffset.UtcNow));
        Fail("urn:ietf:params:acme:error:rateLimited: too many failed authorizations");
        Assert.DoesNotContain("Try again", (await browser.GetAsync("/Certificates")).Body); // another try only makes it longer

        Fail("no such zone");
        var html = (await browser.GetAsync("/Certificates")).Body;
        Assert.Contains("Try again", html);
        // The sites it stands for, also on a phone, each with the way to its route.
        Assert.Matches($"<td data-label=\"Covers\" class=\"mc-cert-line\">\\s*<ul class=\"mc-list mc-hosts\">\\s*<li class=\"mat-mono\">\\s*<a href=\"/Routes/Edit\\?id={covered}\">app\\.<wbr>push\\.<wbr>test</a>", html);
        Assert.Contains("<td data-label=\"Challenge\" class=\"mc-cert-line\">", html);

        await browser.PostFormAsync("/Certificates", "/Certificates?handler=Retry", new());
        Assert.Equal("must-revalidate", _api.Loads.Last().CacheControl);
        Assert.True(_app.Services.GetRequiredService<ProxyMonitor>().Retrying);
        Assert.Contains("Caddy tries again. The page updates by itself.", (await browser.GetAsync("/Certificates")).Body);
        Assert.Contains("tried again", (await browser.GetAsync("/Settings/Audit")).Body);

        var loads = _api.Loads.Count;
        await browser.PostFormAsync("/Certificates", "/Certificates?handler=Retry", new());
        Assert.Equal(loads, _api.Loads.Count);
        Assert.Contains("Caddy tried again less than a minute ago.", (await browser.GetAsync("/Certificates")).Body);
    }

    [Fact]
    public async Task The_logs_tab_says_how_far_the_log_reaches_back_and_which_limit_cut_it()
    {
        var browser = await AdminAsync();
        Assert.DoesNotContain("Reaches back to", (await browser.GetAsync("/Settings?tab=logs")).Body);
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MatcadDbContext>();
            foreach (var days in new[] { 0.1, 3.2 })
                db.RequestLogs.Add(new RequestLog { Timestamp = DateTimeOffset.UtcNow.AddDays(-days).ToUnixTimeMilliseconds(), Host = "a.push.test", Method = "GET", Path = "/", Status = 200, RemoteIp = "10.0.0.1" });
            await db.SaveChangesAsync();
        }

        var html = (await browser.GetAsync("/Settings?tab=logs")).Body;
        Assert.Contains("Reaches back to", html);
        Assert.Contains("(3 days)", html);
        Assert.DoesNotContain("Cut by the request limit", html);

        Store.SaveSettings(Store.Settings.Clone().With(s => s.LogRetentionMaxRows = 2));
        Assert.Contains("Cut by the request limit", (await browser.GetAsync("/Settings?tab=logs")).Body);
        Store.SaveSettings(Store.Settings.Clone().With(s => s.LogRetentionDays = 3)); // the days cut it as well
        Assert.DoesNotContain("Cut by the request limit", (await browser.GetAsync("/Settings?tab=logs")).Body);
    }
}
