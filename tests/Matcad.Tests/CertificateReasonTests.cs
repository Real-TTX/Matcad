using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Matcad.Api;
using Matcad.Config;
using Matcad.Data;
using Matcad.Platform;
using Matcad.Services;
using MatPlatform;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Matcad.Tests;

/// <summary>
/// Package 3 of the contract with MatOS: the reason of a provider test, the secrets of the providers hidden in the API, and why a certificate
/// could not be made (Caddy's TLS log: the parser, the failures kept per name, <c>problems</c> of <c>/certificates</c>, the platform state, the page).
/// </summary>
public sealed class CertificateReasonTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "matcad-tests-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { /* temp folder */ }
    }

    private IConfiguration Config() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Matcad:DataDir"] = _folder,
        ["Matcad:ConfigDir"] = Path.Combine(_folder, "config"),
        ["Matcad:CaddyLogDir"] = Path.Combine(_folder, "caddy-logs"),
    }).Build();

    private CertificateFailures Failures() => new(Config(), NullLogger<CertificateFailures>.Instance);

    // ---- the reason of the provider test -----------------------------------------------------------------

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(answer(request));
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static DnsCredentialTester Tester(FakeHandler handler) => new(new Factory(handler), NullLogger<DnsCredentialTester>.Instance);

    private static FakeHandler Answer(string body, HttpStatusCode status = HttpStatusCode.OK, string type = "application/json") =>
        new(_ => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, type) });

    private static readonly Dictionary<string, string> Netcup = new() { ["customer_number"] = "12345", ["api_key"] = "nc-key", ["api_password"] = "nc-pass" };

    [Theory]
    [InlineData("""{ "status": "success", "responsedata": { "apisessionid": "s1" } }""", HttpStatusCode.OK, true, null)]
    [InlineData("""{ "status": "error", "statuscode": 4013, "shortmessage": "Validation Error.", "longmessage": "Api key or password not valid." }""", HttpStatusCode.OK, false, "credentials")]
    [InlineData("""{ "status": "error", "statuscode": 4001, "longmessage": "The API is in maintenance. Please try again later." }""", HttpStatusCode.OK, false, "unreachable")]
    [InlineData("""{ "status": "error", "longmessage": "Too many requests" }""", HttpStatusCode.OK, false, "unreachable")]
    [InlineData("<html>Wartungsarbeiten</html>", HttpStatusCode.ServiceUnavailable, false, "unreachable")]
    [InlineData("<html>maintenance</html>", HttpStatusCode.OK, false, "unreachable")]
    [InlineData("{}", HttpStatusCode.TooManyRequests, false, "unreachable")]
    public async Task The_netcup_test_says_whether_the_account_or_the_provider_is_the_trouble(string body, HttpStatusCode status, bool ok, string? reason)
    {
        var result = await Tester(Answer(body, status)).TestAsync("netcup", Netcup);

        Assert.Equal(ok, result.Ok);
        Assert.Equal(reason, result.Reason);
        Assert.DoesNotContain("nc-pass", result.Message);
    }

    [Fact]
    public async Task A_provider_that_cannot_be_reached_is_unreachable_and_a_missing_field_is_the_account()
    {
        var down = new FakeHandler(_ => throw new HttpRequestException("Connection refused"));
        Assert.Equal("unreachable", (await Tester(down).TestAsync("netcup", Netcup)).Reason);
        Assert.Equal("unreachable", (await Tester(down).TestAsync("cloudflare", new Dictionary<string, string> { ["api_token"] = "t" })).Reason);

        var never = Answer("{}");
        var missing = await Tester(never).TestAsync("netcup", new Dictionary<string, string> { ["customer_number"] = "1" });
        Assert.Equal((false, "credentials"), (missing.Ok, missing.Reason));
        Assert.Equal(0, never.Calls);
    }

    [Theory]
    [InlineData("""{ "success": false, "errors": [ { "code": 1000, "message": "Invalid API Token" } ] }""", HttpStatusCode.Unauthorized, false, "credentials")]
    [InlineData("""{ "success": true, "result": { "status": "expired" } }""", HttpStatusCode.OK, false, "credentials")]
    [InlineData("""{ "success": true, "result": { "status": "active" } }""", HttpStatusCode.OK, true, null)]
    [InlineData("upstream connect error", HttpStatusCode.BadGateway, false, "unreachable")]
    public async Task The_cloudflare_test_has_its_reason_too(string body, HttpStatusCode status, bool ok, string? reason)
    {
        var result = await Tester(Answer(body, status)).TestAsync("cloudflare", new Dictionary<string, string> { ["api_token"] = "cf-token" });

        Assert.Equal((ok, reason), (result.Ok, result.Reason));
    }

    [Fact]
    public async Task A_type_without_a_test_is_untested()
    {
        var result = await Tester(Answer("{}")).TestAsync("hetzner", new Dictionary<string, string> { ["api_token"] = "x" });

        Assert.Null(result.Ok);
        Assert.Equal("untested", result.Reason);
        var (ok, message) = result; // the two values the pages read
        Assert.Null(ok);
        Assert.Contains("hetzner", message);
    }

    // ---- the TLS log ---------------------------------------------------------------------------------------

    // Lines as Caddy 2.11 writes them (certmagic and acmez in its JSON encoder).
    internal const string CouldNotGet = """{"level":"error","ts":1765180000.25,"logger":"tls.obtain","msg":"could not get certificate from issuer","identifier":"*.example.org","issuer":"acme-v02.api.letsencrypt.org-directory","error":"[*.example.org] solving challenges: waiting for solver certmagic.solverWrapper to be ready: timed out waiting for record to fully propagate; last error: <nil> (order=https://acme-v02.api.letsencrypt.org/acme/order/1/2) (ca=https://acme-v02.api.letsencrypt.org/directory)"}""";
    internal const string WillRetry = """{"level":"error","ts":1765180001.5,"logger":"tls.obtain","msg":"will retry","error":"[app.example.org] Obtain: [app.example.org] solving challenge: app.example.org: [app.example.org] authorization failed: HTTP 403 urn:ietf:params:acme:error:unauthorized - 203.0.113.7: Invalid response from http://app.example.org/.well-known/acme-challenge/abc: 404 (ca=https://acme-v02.api.letsencrypt.org/directory)","attempt":1,"retrying_in":60,"elapsed":2.5,"max_duration":2592000}""";
    internal const string ChallengeFailed = """{"level":"error","ts":1765180002,"logger":"tls.issuance.acme.acme_client","msg":"challenge failed","identifier":"*.other.org","challenge_type":"dns-01","problem":{"type":"urn:ietf:params:acme:error:dns","title":"","detail":"DNS problem: NXDOMAIN looking up TXT for _acme-challenge.other.org - check that a DNS record exists for this domain","instance":"","subproblems":[]}}""";
    internal const string Trying = """{"level":"info","ts":1765180000,"logger":"tls.issuance.acme.acme_client","msg":"trying to solve challenge","identifier":"rate.example.org","challenge_type":"tls-alpn-01","ca":"https://acme-v02.api.letsencrypt.org/directory"}""";
    internal const string Obtained = """{"level":"info","ts":1765190000,"logger":"tls.obtain","msg":"certificate obtained successfully","identifier":"*.example.org","issuer":"acme-v02.api.letsencrypt.org-directory"}""";

    [Fact]
    public void The_parser_reads_the_lines_of_caddy_and_skips_everything_else()
    {
        var failed = TlsLog.Parse(CouldNotGet)!;
        Assert.Equal((TlsLogKind.Failure, "*.example.org"), (failed.Kind, failed.Identifier));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1765180000250), failed.At);

        var retry = TlsLog.Parse(WillRetry)!;
        Assert.Equal((TlsLogKind.Failure, "app.example.org"), (retry.Kind, retry.Identifier)); // the name from "[name] Obtain: ..."

        var challenge = TlsLog.Parse(ChallengeFailed)!;
        Assert.Equal((TlsLogKind.Failure, "*.other.org", "dns-01"), (challenge.Kind, challenge.Identifier, challenge.ChallengeType));
        Assert.StartsWith("DNS problem: NXDOMAIN", challenge.Error);

        Assert.Equal(TlsLogKind.Attempt, TlsLog.Parse(Trying)!.Kind);
        Assert.Equal((TlsLogKind.Success, "*.example.org"), (TlsLog.Parse(Obtained)!.Kind, TlsLog.Parse(Obtained)!.Identifier));
        Assert.Equal(TlsLogKind.Success, TlsLog.Parse("""{"level":"info","ts":1,"logger":"tls.renew","msg":"certificate renewed successfully","identifier":"a.example.org"}""")!.Kind);

        foreach (var line in new[]
        {
            "", "not json", "{", "[1,2]", "null",
            """{"level":"info","ts":1,"logger":"http.log.access.matcad","msg":"handled request","request":{"host":"a"}}""",
            """{"level":"info","ts":1,"logger":"tls.obtain","msg":"obtaining certificate","identifier":"a.example.org"}""",
            """{"level":"error","ts":1,"logger":"tls.obtain","msg":"could not get certificate from issuer","identifier":"a.example.org"}""",
            """{"level":"error","ts":1,"logger":"tls.obtain","msg":"could not get certificate from issuer","identifier":42,"error":"x"}""",
            """{"level":"error","ts":"yesterday","logger":"tls.obtain","msg":"will retry","error":"no name in front"}""",
            """{"level":"error","logger":"tls.issuance.acme.acme_client","msg":"challenge failed","identifier":"a.example.org","problem":"text"}""",
            """{"level":"error","logger":"tls.issuance.acme.acme_client","msg":"cleaning up solver","identifier":"a.example.org","error":"x"}""",
        })
            Assert.Null(TlsLog.Parse(line));
    }

    [Fact]
    public void A_reason_is_in_plain_words_without_the_repeated_names_urls_and_credentials()
    {
        var dns = TlsLog.Plain("*.example.org", null, TlsLog.Parse(CouldNotGet)!.Error!);
        Assert.Equal("DNS challenge: timed out waiting for record to fully propagate; last error: <nil>", dns);

        var http = TlsLog.Plain("app.example.org", null, TlsLog.Parse(WillRetry)!.Error!);
        Assert.StartsWith("HTTP challenge: app.example.org: [app.example.org] authorization failed: HTTP 403", http);
        Assert.DoesNotContain("(ca=", http);

        Assert.Equal("HTTP challenge: x", TlsLog.Plain("a.example.org", "tls-alpn-01", "x"));
        Assert.StartsWith("ACME: HTTP 429 urn:ietf:params:acme:error:rateLimited",
            TlsLog.Plain("*.example.org", null, "HTTP 429 urn:ietf:params:acme:error:rateLimited - too many certificates already issued"));
        Assert.StartsWith("DNS challenge: HTTP 403 urn:ietf:params:acme:error:unauthorized",
            TlsLog.Plain("*.example.org", null, "HTTP 403 urn:ietf:params:acme:error:unauthorized - Incorrect TXT record"));

        var secret = TlsLog.Plain("*.example.org", "dns-01",
            "presenting for challenge: netcup: login failed for apikey=abc123def with password: nc-secret-pass, Bearer eyJhbGciOiJIUzI1NiJ9.x.y",
            ["nc-secret-pass"]);
        Assert.DoesNotContain("nc-secret-pass", secret);
        Assert.DoesNotContain("abc123def", secret);
        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9", secret);
        Assert.Contains(SecretRedaction.Hidden, secret);

        var longOne = TlsLog.Plain("a.example.org", "http-01", new string('x', 1000));
        Assert.True(longOne.Length <= TlsLog.MaxReason);
        Assert.EndsWith("…", longOne);
    }

    [Fact]
    public void A_failure_is_kept_per_name_across_a_restart_and_a_later_success_clears_it()
    {
        var failures = Failures();
        // The kind of the challenge Caddy tried before tells the kind of a failure that does not say it.
        failures.ApplyAll([TlsLog.Parse(Trying)!, TlsLog.Parse("""{"level":"error","ts":1765180005,"logger":"tls.obtain","msg":"could not get certificate from issuer","identifier":"rate.example.org","error":"connection refused"}""")!]);
        failures.ApplyAll([TlsLog.Parse(CouldNotGet)!, TlsLog.Parse(ChallengeFailed)!]);

        Assert.Equal("HTTP challenge: connection refused", failures.Of("rate.example.org")!.Error);
        Assert.StartsWith("DNS challenge: timed out", failures.Of("*.EXAMPLE.org")!.Error);
        Assert.StartsWith("DNS challenge: DNS problem: NXDOMAIN", failures.Of("*.other.org")!.Error);

        // Read again by a new instance (a restart): the same three.
        var again = Failures();
        Assert.Equal(3, again.All.Count);
        Assert.True(File.Exists(Path.Combine(_folder, CertificateFailures.FileName)));

        // An older line read late does not overwrite a newer failure; a success clears the name, not the others.
        Assert.False(again.Apply(TlsLog.Parse(CouldNotGet.Replace("1765180000.25", "1765100000"))!));
        Assert.True(again.Apply(TlsLog.Parse(Obtained)!));
        Assert.Null(again.Of("*.example.org"));
        Assert.NotNull(again.Of("*.other.org"));
        Assert.Null(Failures().Of("*.example.org"));

        // A wildcard of the plan is "*.domain, domain": the failure of either name counts.
        Assert.NotNull(again.OfCertificate("*.other.org, other.org"));
    }

    [Fact]
    public async Task The_ingest_tails_the_tls_log_and_never_keeps_a_credential()
    {
        var cfg = Config();
        var store = new ConfigStore(cfg, NullLogger<ConfigStore>.Instance);
        store.UpsertProvider(new ProviderConfig { Name = "dns", Type = "netcup", Credentials = new() { ["customer_number"] = "12345", ["api_key"] = "nc-key-0815", ["api_password"] = "nc-pass-4711" } }, null);
        var failures = new CertificateFailures(cfg, NullLogger<CertificateFailures>.Instance);
        var ingest = new TlsLogIngestService(failures, store, cfg, NullLogger<TlsLogIngestService>.Instance);
        var path = TlsLogIngestService.PathOf(cfg);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        var leaky = """{"level":"error","ts":1765180010,"logger":"tls.obtain","msg":"could not get certificate from issuer","identifier":"*.leak.org","error":"presenting for challenge: netcup: key nc-key-0815 and nc-pass-4711 refused"}""";
        await File.WriteAllTextAsync(path, "garbage\n" + CouldNotGet + "\n" + leaky + "\n" + """{"level":"error","logger":"tls.obtain","msg":"will retry","error":"[half""");
        await ingest.TailOnce(CancellationToken.None);

        Assert.NotNull(failures.Of("*.example.org"));
        var reason = failures.Of("*.leak.org")!.Error;
        Assert.DoesNotContain("nc-key-0815", reason);
        Assert.DoesNotContain("nc-pass-4711", reason);
        Assert.DoesNotContain("nc-key-0815", await File.ReadAllTextAsync(Path.Combine(_folder, CertificateFailures.FileName)));

        // The half line is read once it is whole; a success later clears the name.
        await File.AppendAllTextAsync(path, "\n" + Obtained + "\n");
        await ingest.TailOnce(CancellationToken.None);
        Assert.Null(failures.Of("*.example.org"));
    }

    [Fact]
    public void Caddy_writes_the_tls_log_beside_the_access_log_whatever_the_log_switches_say()
    {
        var cfg = Config();
        var store = new ConfigStore(cfg, NullLogger<ConfigStore>.Instance);
        var settings = store.Settings.Clone();
        settings.RequestLogEnabled = false;
        settings.LiveLogEnabled = false;
        store.SaveSettings(settings);
        var generator = new CaddyConfigGenerator(store, new RouteProvider(store, new DockerRouteCache(), cfg), cfg);

        var logs = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(generator.Build()))!["logging"]!["logs"]!;
        var tls = logs["tls"]!;

        Assert.Equal(generator.TlsLogPath, tls["writer"]!["filename"]!.GetValue<string>());
        Assert.Equal(Path.GetDirectoryName(generator.AccessLogPath), Path.GetDirectoryName(generator.TlsLogPath));
        Assert.Equal("json", tls["encoder"]!["format"]!.GetValue<string>());
        Assert.Equal("INFO", tls["level"]!.GetValue<string>());
        Assert.Equal(["tls.obtain", "tls.renew", "tls.issuance.acme", "tls.issuance.acme.acme_client", "http.acme_client"],
            tls["include"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Null(tls["exclude"]);
    }

    // ---- the platform state ----------------------------------------------------------------------------------

    private static readonly MatPlatformCall English = new(new DefaultHttpContext(), "en", "test");

    private static ProxyStatus Status(int checkErrors, bool checkedAtAll, params CertificateProblem[] problems) =>
        new(3, 0, null, 3, null, checkErrors, checkedAtAll, 1, true, null, problems);

    [Fact]
    public void The_state_names_the_first_problem_with_its_reason_and_counts_a_failure_the_check_has_not_seen()
    {
        var dns = new CertificateProblem("*.example.org", "DNS challenge: timed out waiting for record to fully propagate", true);
        var fresh = new CertificateProblem("new.example.org", "HTTP challenge: connection refused", false);

        var both = MatcadPlatform.CertificateErrors(Status(1, true, dns, fresh), English);
        Assert.Equal(2, both.Value);
        Assert.Equal("error", both.Level);
        Assert.Equal("*.example.org: DNS challenge: timed out waiting for record to fully propagate (and 1 more)", both.Text);

        // No check yet, but Caddy already said why: counted, named.
        var early = MatcadPlatform.CertificateErrors(Status(0, false, fresh), English);
        Assert.Equal(1, early.Value);
        Assert.Equal("error", early.Level);
        Assert.Equal("new.example.org: HTTP challenge: connection refused", early.Text);

        // As before: nothing checked and nothing known; all fine.
        var none = MatcadPlatform.CertificateErrors(Status(0, false), English);
        Assert.Null(none.Value);
        Assert.Null(none.Level);
        Assert.Equal("Not checked yet", none.Text);
        var fine = MatcadPlatform.CertificateErrors(Status(0, true), English);
        Assert.Equal(0, fine.Value);
        Assert.Equal("ok", fine.Level);
        Assert.Null(fine.Text);
        Assert.Equal(" (und 1 weitere)", MatcadPlatform.CertificateErrors(Status(1, true, dns, fresh), new MatPlatformCall(new DefaultHttpContext(), "de", "test")).Text![^16..]);
    }

    [Fact]
    public void The_problems_are_the_planned_certificates_with_a_check_error_or_a_failure_the_check_has_not_seen()
    {
        var plan = CertificatePlanner.Plan(
        [
            new RouteConfig { Host = "*.example.org", Wildcard = true, ProviderId = 1, Upstream = "a:1", Enabled = true },
            new RouteConfig { Host = "example.org", Upstream = "a:1", Enabled = true },
            new RouteConfig { Host = "fine.other.org", Upstream = "a:1", Enabled = true },
            new RouteConfig { Host = "new.other.org", Upstream = "a:1", Enabled = true },
            new RouteConfig { Host = "renew.other.org", Upstream = "a:1", Enabled = true },
        ], [new ProviderConfig { Id = 1, Name = "dns" }]);
        var checks = new Dictionary<string, CertificateCheck>
        {
            ["*.example.org"] = new("x.example.org", null, "No TLS answer"),
            ["fine.other.org"] = new("fine.other.org", DateTimeOffset.Now.AddDays(60), null),
            ["renew.other.org"] = new("renew.other.org", DateTimeOffset.Now.AddDays(20), null),
        };
        var failures = new Dictionary<string, CertificateFailure>
        {
            ["example.org"] = new("example.org", "DNS challenge: apex failed", DateTimeOffset.Now),
            ["new.other.org"] = new("new.other.org", "HTTP challenge: refused", DateTimeOffset.Now),
            ["renew.other.org"] = new("renew.other.org", "HTTP challenge: still trying", DateTimeOffset.Now),
        };

        var problems = ProxyStatusService.ProblemsOf(plan, c => checks.GetValueOrDefault(c),
            subjects => subjects.Split(", ").Select(n => failures.GetValueOrDefault(n)).FirstOrDefault(f => f != null));

        Assert.Equal(
        [
            new CertificateProblem("*.example.org", "DNS challenge: apex failed", true), // the reason of the log wins over the check's word
            new CertificateProblem("new.other.org", "HTTP challenge: refused", false),
        ], problems);
    }

    // ---- the API -------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_status_names_the_new_capabilities()
    {
        using var site = new MatcadFactory();
        var api = Api(site);

        var status = (await api.GetFromJsonAsync<JsonObject>("/api/v1/status"))!;
        var capabilities = status["capabilities"]!.AsArray().Select(c => c!.GetValue<string>()).ToList();

        Assert.Contains("certificateReasons", capabilities);
        Assert.Contains("providerTestReason", capabilities);
        Assert.Equal(capabilities, MatcadApi.Capabilities);
    }

    private static HttpClient Api(MatcadFactory site)
    {
        var api = site.CreateClient();
        api.DefaultRequestHeaders.Add("X-Api-Key", MatcadFactory.ApiKey);
        return api;
    }

    [Fact]
    public async Task Secrets_come_out_hidden_and_hidden_sent_back_keeps_the_stored_value()
    {
        using var site = new MatcadFactory();
        var api = Api(site);
        var store = site.Services.GetRequiredService<ConfigStore>();

        var created = await api.PostAsJsonAsync("/api/v1/providers", new
        {
            name = "hidden-dns", type = "netcup",
            credentials = new Dictionary<string, string> { ["customer_number"] = "12345", ["api_key"] = "nc-key-0815", ["api_password"] = "nc-pass-4711" },
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var createdBody = await created.Content.ReadAsStringAsync();
        Assert.DoesNotContain("nc-pass-4711", createdBody);
        var id = JsonNode.Parse(createdBody)!["id"]!.GetValue<long>();

        var listedText = await api.GetStringAsync("/api/v1/providers");
        Assert.DoesNotContain("nc-key-0815", listedText);
        Assert.DoesNotContain("nc-pass-4711", listedText);
        var listed = JsonNode.Parse(listedText)!.AsArray().Single(p => p!["id"]!.GetValue<long>() == id)!["credentials"]!;
        Assert.Equal("12345", listed["customer_number"]!.GetValue<string>()); // not a secret of the type
        Assert.Equal(SecretRedaction.Hidden, listed["api_key"]!.GetValue<string>());
        Assert.Equal(SecretRedaction.Hidden, listed["api_password"]!.GetValue<string>());

        // What GET gave, sent back with one new value: the hidden ones keep what is stored.
        var update = await api.PostAsJsonAsync("/api/v1/providers", new
        {
            id, name = "hidden-dns", type = "netcup",
            credentials = new Dictionary<string, string> { ["customer_number"] = "12345", ["api_key"] = SecretRedaction.Hidden, ["api_password"] = "nc-pass-new" },
        });
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        var stored = store.Providers.Single(p => p.Id == id).Credentials;
        Assert.Equal("nc-key-0815", stored["api_key"]);
        Assert.Equal("nc-pass-new", stored["api_password"]);

        // A key the provider never had, and a new provider: "(hidden)" is refused, nothing stored.
        var unknownKey = await api.PostAsJsonAsync("/api/v1/providers", new
        {
            id, name = "hidden-dns", type = "netcup",
            credentials = new Dictionary<string, string> { ["api_key"] = SecretRedaction.Hidden, ["api_secret"] = SecretRedaction.Hidden },
        });
        Assert.Equal(HttpStatusCode.BadRequest, unknownKey.StatusCode);
        Assert.Equal("nc-pass-new", store.Providers.Single(p => p.Id == id).Credentials["api_password"]);

        var count = store.Providers.Count;
        var fresh = await api.PostAsJsonAsync("/api/v1/providers", new
        {
            name = "fresh-dns", type = "netcup", credentials = new Dictionary<string, string> { ["api_key"] = SecretRedaction.Hidden },
        });
        Assert.Equal(HttpStatusCode.BadRequest, fresh.StatusCode);
        Assert.Contains("api_key", JsonNode.Parse(await fresh.Content.ReadAsStringAsync())!["error"]!.GetValue<string>());
        Assert.Equal(count, store.Providers.Count);
        Assert.DoesNotContain(store.Providers, p => p.Credentials.Values.Contains(SecretRedaction.Hidden));
    }

    [Fact]
    public void An_unknown_type_hides_every_key_that_sounds_like_a_secret()
    {
        Assert.True(ProviderTypes.IsSecretField("mymodule", "auth_token"));
        Assert.True(ProviderTypes.IsSecretField("mymodule", "API_KEY"));
        Assert.True(ProviderTypes.IsSecretField("mymodule", "client_secret"));
        Assert.True(ProviderTypes.IsSecretField("mymodule", "password"));
        Assert.False(ProviderTypes.IsSecretField("mymodule", "endpoint"));
        // A known type says it itself, and a key it does not list falls back to the words.
        Assert.False(ProviderTypes.IsSecretField("route53", "access_key_id"));
        Assert.True(ProviderTypes.IsSecretField("route53", "secret_access_key"));
        Assert.True(ProviderTypes.IsSecretField("route53", "session_token"));
        Assert.False(ProviderTypes.IsSecretField("netcup", "customer_number"));
    }

    [Fact]
    public async Task The_provider_test_answers_its_reason()
    {
        using var site = new MatcadFactory();
        var api = Api(site);

        var untested = JsonNode.Parse(await (await api.PostAsJsonAsync("/api/v1/providers/test", new { type = "hetzner", credentials = new { api_token = "x" } })).Content.ReadAsStringAsync())!;
        Assert.Null(untested["ok"]);
        Assert.Equal("untested", untested["reason"]!.GetValue<string>());
        Assert.NotNull(untested["message"]);

        // A missing field is said before any call to netcup.
        var missing = JsonNode.Parse(await (await api.PostAsJsonAsync("/api/v1/providers/test", new { type = "netcup", credentials = new { api_key = "x" } })).Content.ReadAsStringAsync())!;
        Assert.False(missing["ok"]!.GetValue<bool>());
        Assert.Equal("credentials", missing["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_problems_of_the_certificates_are_those_of_the_current_plan_only()
    {
        using var site = new MatcadFactory();
        var api = Api(site);
        var store = site.Services.GetRequiredService<ConfigStore>();
        store.UpsertRoute(new RouteConfig { Host = "planned.reason.example", Upstream = "a:80", Enabled = true }, null);
        store.UpsertRoute(new RouteConfig { Host = "off.reason.example", Upstream = "a:80", Enabled = false }, null);
        var failures = site.Services.GetRequiredService<CertificateFailures>();
        failures.ApplyAll(
        [
            new TlsLogEvent(TlsLogKind.Failure, "planned.reason.example", "http-01", "connection refused", DateTimeOffset.FromUnixTimeSeconds(1765180000)),
            new TlsLogEvent(TlsLogKind.Failure, "off.reason.example", "http-01", "connection refused", DateTimeOffset.FromUnixTimeSeconds(1765180000)),
            new TlsLogEvent(TlsLogKind.Failure, "gone.reason.example", "http-01", "connection refused", DateTimeOffset.FromUnixTimeSeconds(1765180000)),
        ]);

        var body = (await api.GetFromJsonAsync<JsonObject>("/api/v1/certificates"))!;
        var problems = body["problems"]!.AsArray();

        var problem = Assert.Single(problems)!;
        Assert.Equal(["host", "error", "at"], problem.AsObject().Select(p => p.Key));
        Assert.Equal("planned.reason.example", problem["host"]!.GetValue<string>());
        Assert.Equal("HTTP challenge: connection refused", problem["error"]!.GetValue<string>());
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1765180000), problem["at"]!.GetValue<DateTimeOffset>());
    }

    [Fact]
    public async Task The_certificates_page_shows_the_reason_on_the_row()
    {
        using var site = new QuietFactory();
        site.Store.UpsertRoute(new RouteConfig { Host = "why.page.example", Upstream = "a:80", Enabled = true }, null);
        site.Store.UpsertRoute(new RouteConfig { Host = "fine.page.example", Upstream = "a:80", Enabled = true }, null);
        site.Services.GetRequiredService<CertificateFailures>().Apply(
            new TlsLogEvent(TlsLogKind.Failure, "why.page.example", "http-01", "HTTP 403 urn:ietf:params:acme:error:unauthorized - Invalid response", DateTimeOffset.Now));
        var browser = await site.SignedInAsync("reason-user", UserRole.User);

        var (_, page) = await browser.GetAsync("/Certificates");

        Assert.Contains("HTTP challenge: HTTP 403 urn:ietf:params:acme:error:unauthorized - Invalid response", page);
        Assert.Matches("(?s)why\\.<wbr>page\\.<wbr>example.*?mat-pill--error\">Failed</span>.*?data-mc-reason>HTTP challenge:", page);
    }

    [Fact]
    public void The_acme_client_as_a_real_Caddy_names_it_and_lines_of_other_loggers()
    {
        // Caddy 2.11.9 logs acmez's client as http.acme_client (seen in a real Caddy); the challenge failed there is read like the other name.
        var real = TlsLog.Parse("""{"level":"error","ts":1765180002,"logger":"http.acme_client","msg":"challenge failed","identifier":"*.files.example.org","challenge_type":"dns-01","problem":{"type":"urn:ietf:params:acme:error:dns","title":"","detail":"No TXT record found at _acme-challenge.files.example.org"}}""");
        Assert.NotNull(real);
        Assert.Equal(TlsLogKind.Failure, real!.Kind);
        Assert.Equal("*.files.example.org", real.Identifier);

        // A real line of tls.obtain as Caddy 2.11.9 wrote it without internet.
        var obtain = TlsLog.Parse("""{"level":"error","ts":1796734168.7083464,"logger":"tls.obtain","msg":"will retry","error":"[*.files.example.org] Obtain: registering account [] with server: provisioning client: performing request: Get \"https://acme-staging-v02.api.letsencrypt.org/directory\": dial tcp: lookup acme-staging-v02.api.letsencrypt.org on 127.0.0.11:53: server misbehaving","attempt":2,"retrying_in":120}""");
        Assert.Equal("*.files.example.org", obtain!.Identifier);

        // Other loggers of the http app (the access log, a lookalike name) are not read.
        Assert.Null(TlsLog.Parse("""{"level":"error","ts":1,"logger":"http.log.access.matcad","msg":"challenge failed","identifier":"a.example.org","error":"x"}"""));
        Assert.Null(TlsLog.Parse("""{"level":"error","ts":1,"logger":"http.acme_clientx","msg":"challenge failed","identifier":"a.example.org","error":"x"}"""));
    }
}
