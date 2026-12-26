using System.Text.Json;
using Matcad.Config;
using Matcad.Services;

namespace Matcad.Tests;

/// <summary>
/// The Caddyfile import fails closed. <c>CaddyfileImport.json</c> holds the Caddyfiles and what a real Caddy (2.11.9, the image matcad-caddy) makes of them:
/// <c>curl -H "Content-Type: text/caddyfile" --data-binary @Caddyfile http://caddy:2019/adapt</c>, the <c>result</c> of the answer.
/// </summary>
public sealed class CaddyfileImporterTests
{
    private const string OtherCondition = "It has a condition other than the host.";
    private const string Responds = "It answers by itself (respond), which a route does not have.";
    private const string Aborts = "It refuses requests (abort), which a route does not have.";
    private const string NoTarget = "It has no proxy and no redirect.";
    private const string NoCertificate = " It gets no certificate there, its DNS challenge is not kept.";
    private const string NoDns = " Without the DNS challenge: the name has to be reachable from the internet.";
    private const string WildcardAnswers = "In the Caddyfile *.example.com answers for it.";
    private const string EveryHost = "It would also answer for a block without a host, which is not imported as a route.";

    private static readonly Dictionary<string, JsonElement> Cases = Read();

    private static Dictionary<string, JsonElement> Read()
    {
        using var file = typeof(CaddyfileImporterTests).Assembly.GetManifestResourceStream("Matcad.Tests.CaddyfileImport.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(file)!;
    }

    private static CaddyfileImporter.Plan Analyze(string name, IReadOnlyList<RouteConfig>? existing = null, string? extraJson = null) =>
        new CaddyfileImporter().Analyze(Cases[name].GetProperty("adapted").GetRawText(), existing, extraJson);

    /// <summary>A plan in short lines: what each route is and what becomes of the other blocks.</summary>
    private static string[] Told(CaddyfileImporter.Plan plan) =>
    [
        .. plan.Routes.Select(e =>
        {
            var refused = CaddyfileImporter.BuildRoute(e, e.Provider is null ? null : 1, out _) != null;
            var r = e.Route;
            return $"{(refused ? "refused " : "")}{r.Host} -> {r.Upstream ?? $"{r.RedirectStatus} {r.FallbackUrl}{(r.RedirectKeepPath ? "/*" : "")}"}"
                + (e.LosesDns ? " without the DNS challenge" : "") + (r.InsecureSkipVerify ? " unverified" : "") + (e.BasicUsers.Count > 0 ? $" for {string.Join("+", e.BasicUsers.Select(u => u.Username))}" : "");
        }),
        .. plan.Kept.Select(k => $"{(k.AsExtraJson ? "kept" : "not imported")} {k.Hosts}: {k.Reason}"),
    ];

    [Theory]
    [InlineData("plain", "a.example.com -> http://a:80")]
    [InlineData("plainAuth", "a.example.com -> http://a:80 for bob")]
    [InlineData("two", "a.example.com -> http://a:80", "b.example.com -> http://a:80")]
    [InlineData("https", "a.example.com -> https://a:8443 unverified")]
    [InlineData("https2", "a.example.com -> https://a:8443")]
    [InlineData("redir", "a.example.com -> 302 https://b.example.com/*")]
    [InlineData("redirPerm", "a.example.com -> 301 https://b.example.com")]
    [InlineData("handles", "a.example.com -> http://a:80")]
    [InlineData("import1", "a.example.com -> http://a:80 for bob")]
    [InlineData("overlap", "a.example.com -> http://a:80", "refused *.example.com -> http://z:80")]
    [InlineData("wild", "a.example.com -> http://a:80", "b.example.com -> 302 https://x.example.com", "*.example.com -> http://z:80")]
    [InlineData("wildNo", "a.example.com -> http://a:80", "b.example.com -> http://b:80")]
    [InlineData("innerAuth", "a.example.com -> http://a:80 for bob")]
    [InlineData("httpRedir", "a.example.com -> http://a:80")] // http:// to https:// is what Matcad does anyway
    [InlineData("httpBoth", "a.example.com -> http://a:80")]
    public void A_simple_site_becomes_routes(string name, params string[] expected) => Assert.Equal(expected, Told(Analyze(name)));

    [Theory]
    [InlineData("siteAuth", "a.example.com -> http://a:80 for bob", "refused *.example.com -> http://b:80 for bob")]
    [InlineData("siteAuthOne", "a.example.com -> http://a:80 for bob", "refused *.example.com -> http://b:80")]
    [InlineData("twoLogins", "kept *.example.com: It asks for two logins.")]
    public void The_login_of_the_site_goes_to_the_routes_of_its_handle_blocks(string name, params string[] expected) => Assert.Equal(expected, Told(Analyze(name)));

    [Theory]
    [InlineData("nestedAbort", "*.example.com", OtherCondition)]
    [InlineData("nestedRespond", "*.example.com", OtherCondition)]
    [InlineData("nestedAllow", "*.example.com", OtherCondition)]
    [InlineData("handleAllow", "a.example.com", OtherCondition)]
    [InlineData("topAbort", "a.example.com", OtherCondition)]
    [InlineData("intercept", "a.example.com", OtherCondition)]
    [InlineData("redirPath", "a.example.com", OtherCondition)]
    [InlineData("respondThen", "a.example.com", Responds)]
    [InlineData("wildRespond200", "*.example.com", Responds)]
    [InlineData("wildNamedRespond", "*.example.com", Responds)]
    [InlineData("wildApexAbort", "example.com, *.example.com", Aborts)]
    [InlineData("wildOnlyAbort", "*.example.com", Aborts)]
    [InlineData("redirHtml", "a.example.com", Responds)]
    [InlineData("emptyHandle", "*.example.com", NoTarget + NoCertificate)]
    [InlineData("wildKeptDns", "*.example.com", "Its reverse_proxy has headers, which the import does not take over." + NoCertificate)]
    [InlineData("empty", "a.example.com", "It does nothing.")]
    [InlineData("encode", "a.example.com", "It uses encode, which a route does not have.")]
    [InlineData("fwd", "a.example.com", "Its sign-in is another service (forward_auth).")]
    [InlineData("realm", "a.example.com", "Its basic_auth has realm, which the import does not take over.")]
    [InlineData("proxyOpts", "a.example.com", "Its reverse_proxy has headers, which the import does not take over.")]
    [InlineData("proxyRewrite", "a.example.com", "Its reverse_proxy has rewrite, which the import does not take over.")]
    [InlineData("lb", "a.example.com", "Its reverse_proxy has health_checks, which the import does not take over.")]
    [InlineData("h2c", "a.example.com", "Its reverse_proxy has a transport of its own, which the import does not take over.")]
    [InlineData("twoUp", "a.example.com", "Its reverse_proxy has more than one target.")]
    [InlineData("keptAlone", "secure.example.com", "Its passwords are not bcrypt hashes.")]
    public void A_block_with_a_part_a_route_cannot_have_stays_whole(string name, string hosts, string reason)
    {
        var plan = Analyze(name);

        Assert.Equal([$"kept {hosts}: {reason}"], Told(plan));
        // The kept block is the block as Caddy had it, behind the redirect to https://.
        var before = Cases[name].GetProperty("adapted").GetProperty("apps").GetProperty("http").GetProperty("servers").GetProperty("srv0").GetProperty("routes");
        Assert.Equal(before.EnumerateArray().Select(r => r.GetRawText()), KeptRoutes(plan).EnumerateArray().Skip(1).Select(r => JsonSerializer.Serialize(r, Relaxed)));
    }

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [Theory]
    // The usual wildcard file: what its last handle refuses has no route, and gets the answer for unknown hosts.
    [InlineData("wildAbort", "a.example.com -> http://a:80")]
    [InlineData("wild404", "a.example.com -> http://a:80")]
    [InlineData("docsWild", "a.example.com -> http://a:80 without the DNS challenge", "b.example.com -> http://b:80 without the DNS challenge")]
    [InlineData("docsWild404", "a.example.com -> http://a:80 without the DNS challenge")]
    // ... but no other block may answer there.
    [InlineData("wildAbortBeside", "a.example.com -> http://a:80 without the DNS challenge", "not imported *.example.com: It would also answer for *.example.com, which is not imported as a route. The extra JSON would serve it on https:// too.")]
    public void The_refusal_for_the_rest_of_a_wildcard_does_not_stop_its_named_hosts(string name, params string[] expected) => Assert.Equal(expected, Told(Analyze(name)));

    [Theory]
    [InlineData("emptyAlone", "a.example.com -> http://a:80", "not imported b.example.com: " + NoTarget)]
    [InlineData("emptyAcross", "a.example.com -> http://a:80 without the DNS challenge", "not imported b.example.com: " + NoTarget,
        "not imported *.example.com: It would also answer for b.example.com, which is not imported as a route.")]
    [InlineData("emptyKept", "a.example.com -> http://a:80", "not imported b.example.com: " + NoTarget,
        "not imported *.example.com: It uses encode, which a route does not have. It would also answer for b.example.com, which is not imported as a route.")]
    public void A_named_host_without_a_target_is_told_and_nothing_else_answers_for_it(string name, params string[] expected) => Assert.Equal(expected, Told(Analyze(name)));

    [Theory]
    [InlineData("portBeside", "a.example.com -> http://a:80", "not imported a.example.com: It listens on :8443, a route always on :80 and :443.")]
    [InlineData("portBesideWild", "*.example.com -> http://z:80", "not imported nas.example.com: It listens on :8080, a route always on :80 and :443.",
        "not imported cam.example.com: It listens on :8443, a route always on :80 and :443.")]
    [InlineData("bindBeside", "a.example.com -> http://a:80", "not imported a.example.com: It listens on 127.0.0.1:9000, a route always on :80 and :443.")]
    // The same port on one address: the wildcard would open it on all.
    [InlineData("bindBesideWild", "not imported a.example.com: It listens on 127.0.0.1:443, a route always on :80 and :443.",
        "not imported *.example.com: It would also answer for a.example.com, which is not imported as a route.")]
    public void A_site_on_a_port_of_its_own_does_not_stop_the_site_on_443(string name, params string[] expected) =>
        Assert.Equal(expected.Order(), Told(Analyze(name)).Order());

    [Fact]
    public void A_kept_site_goes_to_https_before_it_asks_for_a_password()
    {
        var plan = Analyze("keptLogin");

        Assert.Equal(["kept secure.example.com: It uses encode, which a route does not have."], Told(plan));
        var routes = KeptRoutes(plan);
        Assert.Equal(2, routes.GetArrayLength());
        Assert.Equal("""{"match":[{"host":["secure.example.com"],"protocol":"http"}],"handle":[{"handler":"static_response","status_code":308,"headers":{"Location":["https://{http.request.host}{http.request.uri}"]}}],"terminal":true}""",
            JsonSerializer.Serialize(routes[0], Relaxed));
        Assert.Contains("http_basic", routes[1].GetRawText(), StringComparison.Ordinal);
    }

    [Theory]
    // Every kept block, also one for a path (Caddy redirects its whole host) and one for every host; b.example.com is a route, Matcad redirects it.
    [InlineData("keptMixed", """[{"host":["secure.example.com","a.example.com"],"protocol":"http"},{"protocol":"http"}]""")]
    [InlineData("keptEveryPath", """[{"path":["/admin*"],"protocol":"http"}]""")]
    public void The_redirect_is_for_every_kept_block(string name, string match) =>
        Assert.Equal(match, JsonSerializer.Serialize(KeptRoutes(Analyze(name))[0].GetProperty("match"), Relaxed));

    [Theory]
    [InlineData("redirAlone", "a.example.com -> http://a:80", "not imported old.example.com: Matcad redirects to https:// only for the hosts of its routes.")]
    [InlineData("redirEvery", "a.example.com -> http://a:80")]
    public void A_redirect_to_https_is_left_out_only_where_Matcad_has_one(string name, params string[] expected) => Assert.Equal(expected, Told(Analyze(name)));

    [Theory]
    // The site address that is every host as well takes the redirect for itself only; the other name goes to it on both ports.
    [InlineData("wwwApex", "www.example.com -> 301 https://example.com/*", "example.com -> http://a:80")]
    [InlineData("wwwWww", "www.example.com -> http://a:80", "example.com -> 302 https://www.example.com/*")]
    [InlineData("redirNoUri", "a.example.com -> http://a:80 for bob")]
    [InlineData("redirHostNoUri", "a.example.com -> http://a:80", "b.example.com -> http://a:80")]
    [InlineData("wwwAlone", "example.com -> 302 https://www.example.com/*", "not imported www.example.com: Matcad redirects to https:// only for the hosts of its routes.")]
    // www.example.com is a site on https:// and a redirect on http://: that is not the same.
    [InlineData("wwwDiffers", "not imported example.com, www.example.com: http:// and https:// of www.example.com do different things.",
        "not imported www.example.com: http:// and https:// of www.example.com do different things.")]
    public void A_redirect_of_a_host_to_itself_is_that_of_Matcad(string name, params string[] expected) => Assert.Equal(expected, Told(Analyze(name)));

    [Theory]
    // a.example.com, :443 { login } is one block for every host, before the wildcard: its login is for the names of the wildcard too.
    [InlineData("everyFirst", "not imported Every host: Its host a.example.com is only in Caddy's TLS settings.", "not imported *.example.com: " + EveryHost)]
    [InlineData("everyFirstNamed", "kept Every host: It names no host.", "kept *.example.com: " + EveryHost)]
    // Behind the others it only takes what they leave.
    [InlineData("everyLast", "*.example.com -> http://w:80", "kept Every host: It names no host.")]
    [InlineData("everyBesideHost", "example.com -> http://b:80", "not imported Every host: Its host www.example.com is only in Caddy's TLS settings.")]
    public void No_route_comes_before_a_block_for_every_host_that_Caddy_asks_first(string name, params string[] expected) => Assert.Equal(expected, Told(Analyze(name)));

    [Fact]
    public void A_stored_block_for_every_host_keeps_its_place_before_the_others()
    {
        Assert.Equal(["kept b.example.com: It would also answer for a block without a host, which is in the extra JSON."], Told(Analyze("plainB", null, Analyze("everyFirstNamed").RawRemainder)));
        Assert.Equal(["b.example.com -> http://b:80"], Told(Analyze("plainB", null, Analyze("everyLast").RawRemainder)));
    }

    [Theory]
    [InlineData("dnsHost", "nas.example.com -> http://a:80 without the DNS challenge")]
    [InlineData("dnsGlobal", "nas.example.com -> http://a:80 without the DNS challenge")]
    [InlineData("dnsKept", "kept nas.example.com: It uses encode, which a route does not have." + NoDns)]
    [InlineData("dnsBesideWild", "nas.example.com -> http://a:80", "*.example.com -> http://w:80")]
    // The wildcard is for one label and, when it is a route, for its domain.
    [InlineData("dnsApex", "example.com -> http://a:80", "*.example.com -> http://a:80", "x.sub.example.com -> http://a:80 without the DNS challenge")]
    [InlineData("dnsApexKept", "*.example.com -> http://w:80", "kept example.com: It uses encode, which a route does not have." + NoDns)]
    public void A_name_that_loses_the_DNS_challenge_is_told(string name, params string[] expected) => Assert.Equal(expected, Told(Analyze(name)));

    [Theory]
    [InlineData(true, 7L, true)]
    [InlineData(true, null, false)]
    [InlineData(false, 7L, false)]
    public void A_wildcard_route_that_Matcad_has_keeps_the_DNS_challenge(bool enabled, long? provider, bool keeps)
    {
        var wildcard = new RouteConfig { Host = "*.example.com", Wildcard = true, Upstream = "http://w:80", ProviderId = provider, Enabled = enabled };

        Assert.Equal([$"nas.example.com -> http://a:80{(keeps ? "" : " without the DNS challenge")}"], Told(Analyze("dnsHost", [wildcard])));
    }

    [Fact]
    public void A_block_for_a_host_and_for_every_host_counts_for_both()
    {
        var stored = Analyze("mixedHostless").RawRemainder;

        Assert.Equal(["kept b.example.com: It would also answer for a block without a host, which is in the extra JSON."], Told(Analyze("plainB", null, stored)));
    }

    [Theory]
    [InlineData("mtls", "b.example.com -> http://b:80", "not imported a.example.com: It asks for a client certificate.")]
    [InlineData("tlsproto", "b.example.com -> http://b:80", "not imported a.example.com: It has a TLS setting of its own (protocol_min).")]
    [InlineData("tlsFile", "not imported a.example.com: It has a TLS setting of its own (certificate_selection).")]
    [InlineData("tlsInternal", "not imported a.example.com: Its certificate is from the issuer internal, which a route does not have.")]
    [InlineData("bind", "b.example.com -> http://b:80", "not imported a.example.com: It listens on 127.0.0.1:443, a route always on :80 and :443.")]
    [InlineData("port", "not imported a.example.com: It listens on :8443, a route always on :80 and :443.")]
    [InlineData("httpPort", "not imported a.example.com: It listens on :8443, a route always on :80 and :443.")]
    [InlineData("errors", "not imported a.example.com: It has error pages (handle_errors), which a route does not have.")]
    [InlineData("strictSni", "not imported a.example.com: Its server has strict_sni_host, which Matcad does not have.")]
    [InlineData("wrappers", "not imported a.example.com: Its server has listener_wrappers, which Matcad does not have.")]
    [InlineData("global", "a.example.com -> http://a:80")] // e-mail, timeouts, logs, trusted proxies: nothing is open without them
    [InlineData("trustedKept", "b.example.com -> http://b:80", "not imported a.example.com: " + OtherCondition + " The extra JSON would lose its trusted proxies.")]
    [InlineData("localhost", "not imported Every host: It names no host. The extra JSON would serve it on https:// too.")]
    [InlineData("httpKept", "not imported a.example.com: It uses encode, which a route does not have. The extra JSON would serve it on https:// too.")]
    [InlineData("httpDiffers", "not imported a.example.com: http:// and https:// of a.example.com do different things.", "not imported a.example.com: http:// and https:// of a.example.com do different things.")]
    public void What_Caddy_keeps_at_the_server_is_not_lost_without_a_word(string name, params string[] expected)
    {
        var plan = Analyze(name);

        Assert.Equal(expected, Told(plan));
        Assert.Equal("", plan.RawRemainder); // it would be without its protection there too
    }

    [Theory]
    // The wildcard would answer for the kept host, without its login; the path is before its host in the kept JSON, as in Caddy.
    [InlineData("wildDns", "kept secure.example.com: Its passwords are not bcrypt hashes." + NoDns, "kept *.example.com: It would also answer for secure.example.com, which is not imported as a route." + NoCertificate)]
    [InlineData("pathAuth", "kept a.example.com: " + OtherCondition, "kept a.example.com: It would also answer for a.example.com, which is not imported as a route.")]
    [InlineData("wildPath", "a.example.com -> http://a:80", "kept *.example.com: " + OtherCondition)] // Caddy asks a.example.com first as well
    // The extra JSON would open the host as well as a route does.
    [InlineData("mtlsWild", "not imported a.example.com: It asks for a client certificate.", "not imported *.example.com: It would also answer for a.example.com, which is not imported as a route.")]
    [InlineData("mtlsKeptWild", "not imported a.example.com: It asks for a client certificate.", "not imported *.example.com: It uses encode, which a route does not have. It would also answer for a.example.com, which is not imported as a route.")]
    // Its login is in the block that has a.example.com only in the TLS settings.
    [InlineData("everyBesideHttp", "not imported Every host: Its host a.example.com is only in Caddy's TLS settings.",
        "not imported a.example.com: It would also answer for a.example.com, which is not imported as a route. The extra JSON would serve it on https:// too.")]
    // www.example.com, :443/x* is for a path of every host too: of a.example.com without its login.
    [InlineData("everyPathBeside", "not imported a.example.com: " + Responds + " It would also answer for a.example.com, which is not imported as a route.",
        "not imported www.example.com: " + OtherCondition + " It would also answer for a.example.com, which is not imported as a route.",
        "not imported a.example.com: It uses encode, which a route does not have. The extra JSON would serve it on https:// too.")]
    public void Nothing_answers_for_a_host_that_becomes_no_route(string name, params string[] expected) => Assert.Equal(expected, Told(Analyze(name)));

    [Fact]
    public void The_order_of_the_kept_blocks_is_that_of_Caddy()
    {
        var routes = KeptRoutes(Analyze("wildDns")).EnumerateArray().Skip(1).Select(r => r.GetProperty("match")[0].GetProperty("host")[0].GetString());

        Assert.Equal(["secure.example.com", "*.example.com"], routes);
    }

    [Theory]
    [InlineData("*.example.com", null, false, true, false)]
    [InlineData("secure.example.com", null, false, true, false)]
    [InlineData("*.example.com", null, false, false, true)] // switched off: it answers nothing
    [InlineData("*.other.example.com", null, false, true, true)]
    [InlineData("other.example.com", null, false, true, true)]
    [InlineData("*.example.com", "tunnel:443", false, true, false)] // TLS passthrough
    [InlineData("*.my.example.net", "tunnel:443", false, true, true)]
    [InlineData("*.my.example.net", "tunnel:443", true, true, false)] // takes every name no route has
    public void A_block_is_not_kept_behind_a_route_that_Matcad_has(string host, string? passthrough, bool catchAll, bool enabled, bool kept)
    {
        var route = new RouteConfig { Host = host, Wildcard = host[0] == '*', Upstream = "http://x:80", PassthroughUpstream = passthrough, PassthroughCatchAll = catchAll, Enabled = enabled };

        var plan = Analyze("keptAlone", [route]);

        Assert.Equal([kept ? "kept secure.example.com: Its passwords are not bcrypt hashes."
            : $"not imported secure.example.com: Its passwords are not bcrypt hashes. The route {host} would answer before it."], Told(plan));
        Assert.Equal(kept, plan.RawRemainder.Length > 0);
    }

    [Fact]
    public void A_wildcard_does_not_take_a_host_from_the_stored_extra_json_or_from_a_route_that_is_off()
    {
        var stored = Analyze("keptAlone").RawRemainder;

        Assert.Equal(["kept *.example.com: It would also answer for secure.example.com, which is in the extra JSON." + NoCertificate], Told(Analyze("wildAlone", null, stored)));
        // The redirect of the stored blocks is no block: a name below a stored wildcard comes before it in Caddy as well.
        Assert.Equal(["a.example.com -> http://a:80"], Told(Analyze("plain", null, Analyze("wildKeptDns").RawRemainder)));
        // A stored path of the wildcard was asked for every host below it until now.
        Assert.Equal(["kept a.example.com: It would also answer for *.example.com, which is in the extra JSON."], Told(Analyze("plain", null, Analyze("wildPath").RawRemainder)));
        Assert.Equal(["*.example.com -> http://z:80"], Told(Analyze("wildAlone", null, """{ "apps": { "http": { "servers": { "matcad": { "routes": [ { "match": [ { "host": [ "example.com" ] } ] } ] } } } } }""")));

        // a.example.com is skipped because its route exists; that one is off, so the wildcard beside it would answer.
        var off = new RouteConfig { Host = "a.example.com", Upstream = "http://a:80", Enabled = false };
        Assert.Equal(["kept *.example.com: It would also answer for a.example.com, which is not imported as a route." + NoCertificate], Told(Analyze("wild", [off])));
        off.Enabled = true;
        Assert.Equal(3, Analyze("wild", [off]).Routes.Count);
    }

    [Theory]
    // Caddy asks *.example.com, status.lab.example.com { login } before pub.example.com, *.pub.example.com: the name never reaches its own block.
    [InlineData("wildFirst", "*.example.com -> http://w:80 for bob", "status.lab.example.com -> http://w:80 without the DNS challenge for bob", "*.pub.example.com -> http://a:80", "not imported pub.example.com: " + WildcardAnswers)]
    [InlineData("wildFirstKept", "*.pub.example.com -> http://a:80",
        "kept *.example.com, status.lab.example.com: It uses encode, which a route does not have." + NoCertificate, "not imported pub.example.com: " + WildcardAnswers)]
    // The later block could be kept, but the route of the one before it is refused (no DNS provider): its login would be gone.
    [InlineData("wildFirstRefused", "refused *.example.com -> http://w:80 for bob", "status.lab.example.com -> http://w:80 for bob",
        "not imported pub.example.com, *.pub.example.com: It uses encode, which a route does not have. In the Caddyfile *.example.com answers before it, and that block is not kept.")]
    // The block that only goes to https://, where the wildcard asks for its login.
    [InlineData("wildFirstHttp", "*.example.com -> http://w:80 for bob", "refused *.pub.example.com -> http://a:80", "not imported pub.example.com: " + WildcardAnswers,
        "not imported status.lab.example.com: Matcad redirects to https:// only for the hosts of its routes.")]
    [InlineData("redirBeforeWild", "a.example.com -> http://a:80", "not imported b.example.com: In the Caddyfile an earlier block answers for it.")]
    // An exact host alone comes before the wildcard in Caddy as well.
    [InlineData("wildFirstExact", "pub.example.com -> http://a:80", "*.example.com -> http://w:80 for bob", "status.lab.example.com -> http://w:80 without the DNS challenge for bob")]
    public void A_host_that_a_wildcard_answers_first_becomes_no_open_route(string name, params string[] expected) => Assert.Equal(expected, Told(Analyze(name)));

    [Fact]
    public void Nothing_behind_a_redirect_of_every_host_becomes_a_route()
    {
        var plan = Analyze("redirFirst");

        Assert.Empty(plan.Routes);
        Assert.Contains("not imported pub.example.com, *.example.com: In the Caddyfile a redirect of every host to https:// answers before it.", Told(plan));
    }

    /// <summary>The wildcards of a plan with the provider each gets.</summary>
    private static string[] Challenges(CaddyfileImporter.Plan plan) =>
        [.. plan.Routes.Where(r => r.Route.Wildcard).Select(r => $"{r.Route.Host}: {r.Provider?.Name} {string.Join(",", r.Provider?.Credentials.Select(c => $"{c.Key}={c.Value}") ?? [])}")];

    [Theory]
    [InlineData("twoTokens", "*.example.com: Imported hetzner (example.com) auth_api_token=tokA", "*.example.org: Imported hetzner (example.org) auth_api_token=tokB")]
    [InlineData("twoTokensHost", "*.example.org: Imported hetzner (example.org) auth_api_token=tokB")]
    // acme_dns is for every wildcard without a provider of its own.
    [InlineData("dnsGlobalWild", "*.example.com: Imported hetzner auth_api_token=tok")]
    [InlineData("dnsGlobalOwn", "*.example.com: Imported hetzner auth_api_token=tokA", "*.example.org: Imported hetzner (example.org) auth_api_token=tokB")]
    public void Every_wildcard_gets_the_DNS_credentials_of_its_own_block(string name, params string[] expected)
    {
        var plan = Analyze(name);

        Assert.Equal(expected, Challenges(plan));
        Assert.Empty(plan.Kept);
        Assert.All(plan.Routes.Where(r => r.Route.Wildcard), r => Assert.Contains(r.Provider, plan.Providers));
    }

    [Fact]
    public void A_global_DNS_challenge_is_kept_by_the_wildcard_for_the_names_below_it() =>
        Assert.Equal(["a.example.com -> http://a:80", "example.com -> http://a:80", "*.example.com -> http://w:80"], Told(Analyze("dnsGlobalWild")));

    [Fact]
    public void A_DNS_provider_with_a_setting_that_is_no_text_is_not_taken_over()
    {
        var plan = Analyze("dnsNumber");

        Assert.Equal(["kept *.example.com: Its DNS provider has max_retries, which the import does not take over." + NoCertificate], Told(plan));
        Assert.Empty(plan.Providers);
    }

    private static JsonElement KeptRoutes(CaddyfileImporter.Plan plan) =>
        JsonDocument.Parse(plan.RawRemainder).RootElement.GetProperty("apps").GetProperty("http").GetProperty("servers").GetProperty("matcad").GetProperty("routes");
}
