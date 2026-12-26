using System.Net;
using System.Text.RegularExpressions;
using Matcad.Auth;
using Matcad.Config;
using Matcad.Data;
using Matcad.Pages.Routes;
using Matcad.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Matcad.Tests;

/// <summary>The edit pages: they carry the name of the object and say what is wrong with it, the route editor folds what is rarely set without
/// losing it, a provider or an authentication names the routes that use it, the login portal names the site.</summary>
public sealed class UxEditorTests(QuietFactory factory) : IClassFixture<QuietFactory>
{
    private ConfigStore Store => factory.Store;

    private Task<Browser> AdminAsync() => factory.SignedInAsync("ux-editor-admin", UserRole.Admin);

    private RouteConfig Add(RouteConfig route)
    {
        Store.UpsertRoute(route, null);
        return Store.Routes.Single(r => r.Host == route.Host && r.ListenPort == route.ListenPort);
    }

    private AuthenticationConfig Add(AuthenticationConfig authentication)
    {
        Store.UpsertAuthentication(authentication, null);
        return Store.Authentications.Single(a => a.Name == authentication.Name);
    }

    private ProviderConfig Add(ProviderConfig provider)
    {
        Store.UpsertProvider(provider, null);
        return Store.Providers.Single(p => p.Name == provider.Name);
    }

    private static string H1(string html) => WebUtility.HtmlDecode(Regex.Match(html, "<h1>(.*?)</h1>").Groups[1].Value.Replace("<wbr>", ""));
    private static string Crumb(string html) => WebUtility.HtmlDecode(Regex.Match(html, "<li aria-current=\"page\">(.*?)</li>").Groups[1].Value);

    // ---- the name of the object, and what is wrong with it --------------------------------------------

    [Fact]
    public async Task An_edit_page_carries_the_name_of_what_is_saved()
    {
        var route = Add(new RouteConfig { Host = "named.example", Upstream = "a:80", Enabled = true });
        var port = Add(new RouteConfig { Host = "", ListenPort = 8171, Upstream = "http://p:80", Enabled = true });
        var auth = Add(new AuthenticationConfig { Name = "Named <login>", Type = AuthType.Matcad });
        var provider = Add(new ProviderConfig { Name = "Named dns", Type = "hetzner", Credentials = new() { ["api_token"] = "t" } });
        var browser = await AdminAsync();

        foreach (var (url, name) in new[]
                 {
                     ($"/Routes/Edit?id={route.Id}", "named.example"), ($"/Routes/Edit?id={port.Id}", ":8171"), ("/Routes/Edit", "New route"),
                     ($"/Authentications/Edit?id={auth.Id}", "Named <login>"), ("/Authentications/Edit", "New authentication"),
                     ($"/Providers/Edit?id={provider.Id}", "Named dns"), ("/Providers/Edit", "New provider"), ("/Settings/User", "New user"),
                 })
        {
            var (_, html) = await browser.GetAsync(url);
            Assert.Equal(name, H1(html));
            Assert.Equal(name, Crumb(html));
            Assert.DoesNotContain("<login>", html); // encoded
        }

        // A refused save keeps the saved name on top, whatever was typed.
        var refusedRoute = await (await browser.PostFormAsync($"/Routes/Edit?id={route.Id}", $"/Routes/Edit?id={route.Id}",
            new() { ["Host"] = "typed.example", ["RouteType"] = "single", ["Target"] = "proxy", ["Upstream"] = "not a host" })).Content.ReadAsStringAsync();
        var refusedAuth = await (await browser.PostFormAsync($"/Authentications/Edit?id={auth.Id}", $"/Authentications/Edit?id={auth.Id}",
            new() { ["Name"] = "", ["Type"] = "Matcad" })).Content.ReadAsStringAsync();
        Assert.Equal("named.example", H1(refusedRoute));
        Assert.Contains("value=\"typed.example\"", refusedRoute);
        Assert.Contains("Delete the route named.example?", refusedRoute);
        Assert.Equal("Named <login>", H1(refusedAuth));
    }

    [Fact]
    public async Task A_route_says_why_it_answers_503_and_leads_to_the_repair()
    {
        var nobody = Add(new AuthenticationConfig { Name = "Ux nobody", Type = AuthType.BasicAuth });
        var closed = Add(new RouteConfig { Host = "closed.ux.example", Upstream = "a:80", Enabled = true, AuthenticationId = nobody.Id });
        var region = Add(new RouteConfig { Host = "region.ux.example", Upstream = "a:80", Enabled = true, Region = new RegionPolicy { Mode = "allow", Countries = ["DE"] } });
        var off = Add(new RouteConfig { Host = "off.ux.example", Upstream = "a:80", Enabled = false, AuthenticationId = nobody.Id });
        var admin = await AdminAsync();
        var user = await factory.SignedInAsync("ux-editor-user", UserRole.User);

        var (_, html) = await admin.GetAsync($"/Routes/Edit?id={closed.Id}");
        Assert.Contains("<strong class=\"mat-alert__title\">This route answers 503.</strong>", html);
        Assert.Contains("The authentication &#x27;Ux nobody&#x27; has no users.", html);
        Assert.Matches($"href=\"/Authentications/Edit\\?id={nobody.Id}\">.*<span>Open the authentication</span>", html);
        Assert.Contains("href=\"https://closed.ux.example\" target=\"_blank\"", html);
        Assert.Contains("href=\"/Statistics?host=closed.ux.example\"", html);

        Assert.Contains("<span>Open the region settings</span>", (await admin.GetAsync($"/Routes/Edit?id={region.Id}")).Body);
        var (_, forUser) = await user.GetAsync($"/Routes/Edit?id={region.Id}");
        Assert.Contains("This route answers 503.", forUser);
        Assert.DoesNotContain("Open the region settings", forUser);

        Assert.DoesNotContain("answers 503.</strong>", (await admin.GetAsync($"/Routes/Edit?id={off.Id}")).Body); // not served at all
    }

    [Fact]
    public async Task An_authentication_that_closes_its_routes_says_so_on_its_page()
    {
        const string Harmless = "Without a user nobody gets in.";
        var nobody = Add(new AuthenticationConfig { Name = "Ux closing", Type = AuthType.BasicAuth });
        var browser = await AdminAsync();
        async Task<string> Page() => WebUtility.HtmlDecode((await browser.GetAsync($"/Authentications/Edit?id={nobody.Id}")).Body);

        var unused = await Page();
        Assert.Contains(Harmless, unused);
        Assert.DoesNotContain("answers 503", unused);

        Add(new RouteConfig { Host = "one.closing.example", Upstream = "a:80", Enabled = true, AuthenticationId = nobody.Id });
        var used = await Page();
        Assert.Matches("(?s)mat-alert--danger\" role=\"alert\">.*?'Ux closing' has no users: the route that uses it answers 503 until it has one\\.</div>", used);
        Assert.DoesNotContain(Harmless, used);

        nobody.Users = [new BasicAuthUser { Username = "anna", PasswordHash = "x" }];
        Store.UpsertAuthentication(nobody, null);
        Assert.DoesNotContain("answers 503", await Page());
    }

    [Fact]
    public async Task What_another_tool_manages_says_so_on_the_page_and_before_it_is_deleted()
    {
        var route = Add(new RouteConfig { Host = "managed.ux.example", Upstream = "a:80", Enabled = true, ManagedBy = "mattiverse" });
        var auth = Add(new AuthenticationConfig { Name = "Ux managed", Type = AuthType.Matcad, ManagedBy = "other <tool>" });
        var browser = await AdminAsync();

        var (_, routePage) = await browser.GetAsync($"/Routes/Edit?id={route.Id}");
        var (_, authPage) = await browser.GetAsync($"/Authentications/Edit?id={auth.Id}");
        var (_, newPage) = await browser.GetAsync("/Routes/Edit");

        Assert.Contains("<div class=\"mat-alert__body\">Mattiverse manages this route and may overwrite your changes.</div>", routePage);
        Assert.Contains("data-confirm=\"Delete the route managed.ux.example? This cannot be undone. Mattiverse manages this route and may overwrite your changes.\"", routePage);
        Assert.Contains("other &lt;tool&gt; manages this authentication and may overwrite your changes.", authPage);
        Assert.DoesNotContain("may overwrite your changes", newPage);
    }

    // ---- the route editor -----------------------------------------------------------------------------

    [Fact]
    public async Task The_login_stands_before_the_connection_and_what_is_rarely_set_is_folded_with_its_state()
    {
        var browser = await AdminAsync();
        var set = Add(new RouteConfig
        {
            Host = "folds.ux.example", Upstream = "a:80", Enabled = true, AllowedIps = ["10.0.0.0/8"], BlockedIps = ["203.0.113.7"],
            Region = new RegionPolicy { Mode = "block", Countries = ["AT", "DE"] },
        });

        var (_, fresh) = await browser.GetAsync("/Routes/Edit");
        var (_, html) = await browser.GetAsync($"/Routes/Edit?id={set.Id}");

        var order = new[] { "route-host", "route-target", "route-access", "route-upstream", "route-paths", "route-response", "route-logging" };
        Assert.Equal(order, Regex.Matches(fresh, "<section class=\"mat-card mat-anchor\" id=\"([^\"]+)\"").Select(m => m.Groups[1].Value));
        Assert.Contains("id=\"route-upstream-title\">Connection</h2>", fresh);

        static (bool Open, string State) Fold(string page, string id)
        {
            var m = Regex.Match(page, $"(?s)<details class=\"mat-collapse mc-fold(?: mat-anchor)?\"([^>]*?) id=\"{id}\">.*?data-fold-state>([^<]*)<");
            Assert.True(m.Success, id);
            return (m.Groups[1].Value.Contains("open"), m.Groups[2].Value);
        }
        Assert.Equal((false, "Default"), Fold(fresh, "route-region"));
        Assert.Equal((false, "None"), Fold(fresh, "route-ips"));
        Assert.Equal((false, "None"), Fold(fresh, "route-header"));
        Assert.Equal((false, "None"), Fold(fresh, "route-balancing"));
        Assert.Equal((true, "All but AT, DE"), Fold(html, "route-region"));
        Assert.Equal((true, "2 addresses"), Fold(html, "route-ips"));
        Assert.Equal((false, "None"), Fold(html, "route-header"));

        // A refused field opens its block.
        var refused = await (await browser.PostFormAsync("/Routes/Edit", "/Routes/Edit", new()
        {
            ["Host"] = "refused.ux.example", ["RouteType"] = "single", ["Target"] = "proxy", ["Upstream"] = "a:80", ["RequireValue"] = "a-value-without-a-name",
        })).Content.ReadAsStringAsync();
        Assert.True(Fold(refused, "route-header").Open);
        Assert.DoesNotContain("autofocus", refused); // the script goes to the field, not the browser to the host
        Assert.Contains("autofocus", fresh);
    }

    [Fact]
    public async Task Saving_the_editor_as_it_opened_keeps_every_folded_and_hidden_value()
    {
        var route = Add(new RouteConfig
        {
            Host = "keep.ux.example", Name = "Keep", Upstream = "https://a:8443", InsecureSkipVerify = true, Enabled = true, ExtraUpstreams = ["https://b:8443"],
            LoadBalancing = RouteBalancing.LeastConn, HealthPath = "/health", HealthIntervalSeconds = 45, HealthStatus = 204,
            AllowedIps = ["10.0.0.0/8"], BlockedIps = ["203.0.113.7"], RequireHeader = new HeaderPair { Name = "X-Edge-Secret", Value = "0123456789abcdef-secret" },
            Region = new RegionPolicy { Mode = "allow", Countries = ["DE"], AllowPrivate = false }, BlockExploits = true, NoLog = true, Hsts = true,
            UpstreamHost = "inner.example", UpstreamHeaders = [new HeaderPair { Name = "X-Up", Value = "up" }],
            Locations = [new RouteLocation { Path = "/api", Upstream = "https://api:8443" }],
        });
        var before = System.Text.Json.JsonSerializer.Serialize(Store.Routes.Single(r => r.Id == route.Id));
        var browser = await AdminAsync();
        var url = $"/Routes/Edit?id={route.Id}";
        var (_, html) = await browser.GetAsync(url);

        // Hidden or folded, never disabled: a disabled field would not be posted and lose its value.
        var form = html[html.IndexOf("id=\"route-form\"", StringComparison.Ordinal)..];
        Assert.DoesNotMatch("<(input|select|textarea)[^>]* disabled", form);
        Assert.Matches("<div class=\"mat-setting\" id=\"skip-verify\">", form); // shown: the switch is on

        var response = await browser.PostFormPairsAsync(url, url, PostedBy(form));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var after = Store.Routes.Single(r => r.Id == route.Id);
        static string Clean(string json) => Regex.Replace(json, "\"(Create|Update)[^\"]*\":[^,}]*,?", "");
        Assert.Equal(Clean(before), Clean(System.Text.Json.JsonSerializer.Serialize(after)));
    }

    /// <summary>What a browser posts for the form as it is on the page (the fields of a &lt;template&gt; are not part of it).</summary>
    private static List<KeyValuePair<string, string>> PostedBy(string form)
    {
        form = Regex.Replace(form[..form.IndexOf("</form>", StringComparison.Ordinal)], "(?s)<template.*?</template>", "");
        var fields = new List<KeyValuePair<string, string>>();
        static string Attr(string tag, string name) => WebUtility.HtmlDecode(Regex.Match(tag, $" {name}=\"([^\"]*)\"").Groups[1].Value);
        foreach (Match m in Regex.Matches(form, "(?s)<input[^>]*>|<textarea([^>]*)>(.*?)</textarea>|<select([^>]*)>(.*?)</select>"))
        {
            var tag = m.Value[..(m.Value.IndexOf('>') + 1)];
            var name = Attr(tag, "name");
            if (name.Length == 0 || name == "__RequestVerificationToken") continue;
            if (tag.StartsWith("<textarea", StringComparison.Ordinal)) fields.Add(new(name, WebUtility.HtmlDecode(m.Groups[2].Value).TrimStart('\r', '\n')));
            else if (tag.StartsWith("<select", StringComparison.Ordinal))
            {
                var options = Regex.Matches(m.Groups[4].Value, "<option[^>]*>").Select(o => o.Value).ToList();
                fields.Add(new(name, Attr(options.FirstOrDefault(o => o.Contains(" selected")) ?? options[0], "value")));
            }
            else if (Attr(tag, "type") is not ("checkbox" or "radio") || tag.Contains(" checked")) fields.Add(new(name, Attr(tag, "value")));
        }
        return fields;
    }

    [Fact]
    public async Task Skip_TLS_verification_is_only_asked_for_an_https_address()
    {
        var plain = Add(new RouteConfig { Host = "plain.ux.example", Upstream = "http://a:80", Enabled = true });
        var tls = Add(new RouteConfig { Host = "tls.ux.example", Upstream = "https://a:443", Enabled = true });
        var browser = await AdminAsync();

        Assert.Contains("id=\"skip-verify\" hidden=\"hidden\"", (await browser.GetAsync($"/Routes/Edit?id={plain.Id}")).Body);
        Assert.Contains("id=\"skip-verify\">", (await browser.GetAsync($"/Routes/Edit?id={tls.Id}")).Body);
        Assert.Equal("route-target", EditModel.SectionOf(nameof(EditModel.InsecureSkipVerify)));
        Assert.Equal("route-access", EditModel.SectionOf(nameof(EditModel.RequireValue)));
    }

    [Fact]
    public async Task A_wildcard_chooses_its_provider_and_a_single_host_is_saved_without_a_warning()
    {
        using var site = new QuietFactory();
        var admin = await site.SignedInAsync("ux-dns-admin", UserRole.Admin);
        var user = await site.SignedInAsync("ux-dns-user", UserRole.User);

        // None: the way to the first one, for those who may add it.
        var (_, none) = await admin.GetAsync("/Routes/Edit");
        var (_, noneForUser) = await user.GetAsync("/Routes/Edit");
        Assert.Contains("A wildcard needs a DNS provider.", none);
        Assert.Contains("<span>New provider</span>", none);
        Assert.DoesNotContain("name=\"ProviderId\"", none);
        Assert.Contains("An administrator adds one.", noneForUser);
        Assert.DoesNotContain("<span>New provider</span>", noneForUser);

        // One: it is the one. Two: a choice that has to be made.
        site.Store.UpsertProvider(new ProviderConfig { Name = "First dns", Type = "hetzner", Credentials = new() { ["api_token"] = "t" } }, null);
        var first = site.Store.Providers.Single().Id;
        var (_, one) = await admin.GetAsync("/Routes/Edit");
        Assert.Matches($"<option value=\"{first}\" selected=\"selected\">First dns</option>", one);
        site.Store.UpsertProvider(new ProviderConfig { Name = "Second dns", Type = "hetzner", Credentials = new() { ["api_token"] = "t" } }, null);
        var (_, two) = await admin.GetAsync("/Routes/Edit");
        Assert.Contains("<option value=\"\" selected=\"selected\">Choose a provider</option>", two);

        var saved = await admin.PostFormAsync("/Routes/Edit", "/Routes/Edit",
            new() { ["Host"] = "alone.ux.example", ["RouteType"] = "single", ["Target"] = "proxy", ["Upstream"] = "a:80", ["Enabled"] = "true" });
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        Assert.DoesNotContain("mat-alert--warning\" role=\"alert\"", (await admin.GetAsync("/Routes")).Body); // a certificate of its own is a good choice
    }

    [Fact]
    public async Task A_redirect_has_one_field_that_suggests_the_hosts_of_the_routes()
    {
        Add(new RouteConfig { Host = "suggested.ux.example", Upstream = "a:80", Enabled = true });
        var browser = await AdminAsync();

        var (_, html) = await browser.GetAsync("/Routes/Edit");

        Assert.Matches("<input[^>]*list=\"redirect-targets\"[^>]*required[^>]*name=\"FallbackUrl\"", html);
        Assert.Contains("<datalist id=\"redirect-targets\">", html);
        Assert.Contains("<option value=\"https://suggested.ux.example\"></option>", html);
    }

    // ---- who uses it ----------------------------------------------------------------------------------

    [Fact]
    public async Task An_authentication_names_its_users_its_routes_and_what_is_closed_by_it()
    {
        BasicAuthUser User(string name) => new() { Username = name, PasswordHash = "x" };
        var busy = Add(new AuthenticationConfig { Name = "Uses busy", Type = AuthType.BasicAuth, Users = [User("alex"), User("kim"), User("sam"), User("lee")] });
        var nobody = Add(new AuthenticationConfig { Name = "Uses nobody", Type = AuthType.BasicAuth });
        Add(new AuthenticationConfig { Name = "Uses free", Type = AuthType.Matcad });
        foreach (var n in new[] { "a", "b", "c", "d", "e" })
            Add(new RouteConfig { Host = $"{n}.uses.example", Upstream = "a:80", Enabled = true, AuthenticationId = busy.Id });
        Add(new RouteConfig { Host = "shut.uses.example", Upstream = "a:80", Enabled = true, AuthenticationId = nobody.Id });
        Add(new RouteConfig { Host = "off.uses.example", Upstream = "a:80", Enabled = false, AuthenticationId = nobody.Id });
        var browser = await AdminAsync();

        var (_, list) = await browser.GetAsync("/Authentications?q=Uses");
        string Row(string name) => Regex.Match(list, $"(?s)<tr>(?:(?!</tr>).)*>{name}</a>.*?</tr>").Value;
        Assert.Contains("alex, kim &#x2B;2", Row("Uses busy"));
        Assert.Matches("<a href=\"/Routes/Edit\\?id=\\d+\">c\\.<wbr>uses\\.<wbr>example</a>", Row("Uses busy"));
        Assert.DoesNotContain(">d.<wbr>uses", Row("Uses busy"));
        Assert.Matches("<span class=\"mat-muted\" title=\"d\\.uses\\.example, e\\.uses\\.example\">\\+2</span>", Row("Uses busy"));
        Assert.Contains("<span class=\"mat-pill mat-pill--error\">No users</span><span class=\"mat-muted\">1 route answers 503</span>", Row("Uses nobody"));
        Assert.Contains("<td data-label=\"Used by\"><span class=\"mat-muted\">\u2013</span></td>", Row("Uses free"));

        // The edit page says it before the click, and the server refuses with the names.
        var url = $"/Authentications/Edit?id={busy.Id}";
        var (_, edit) = await browser.GetAsync(url);
        Assert.Contains("Used by a.uses.example and 4 more.", edit);
        Assert.Matches("(?s)<button type=\"submit\" class=\"mat-btn mat-btn--danger\"[^>]*disabled=\"disabled\"", edit);
        await browser.PostFormAsync(url, $"{url}&handler=Delete", new() { ["Id"] = busy.Id.ToString() });
        Assert.Contains("The authentication is used by a.uses.example and 4 more and cannot be deleted.", (await browser.GetAsync(url)).Body);
        Assert.Contains(Store.Authentications, a => a.Id == busy.Id);
    }

    [Fact]
    public async Task A_new_authentication_starts_with_one_empty_user_that_is_not_saved()
    {
        var browser = await AdminAsync();

        var (_, html) = await browser.GetAsync("/Authentications/Edit");
        var rows = Regex.Match(html, "(?s)id=\"basic-users\".*?<tbody>(.*?)</tbody>").Groups[1].Value;
        Assert.Single(Regex.Matches(rows, "name=\"Usernames\""));

        await browser.PostFormAsync("/Authentications/Edit", "/Authentications/Edit", new() { ["Name"] = "Ux empty row", ["Type"] = "Matcad", ["Usernames"] = "", ["Passwords"] = "" });
        Assert.Empty(Store.Authentications.Single(a => a.Name == "Ux empty row").Users);
    }

    [Fact]
    public async Task A_provider_shows_its_domains_and_a_certificate_that_failed()
    {
        using var site = new QuietFactory();
        var browser = await site.SignedInAsync("ux-provider-admin", UserRole.Admin);
        site.Store.UpsertProvider(new ProviderConfig { Name = "Domains dns", Type = "hetzner", Credentials = new() { ["api_token"] = "t" } }, null);
        var id = site.Store.Providers.Single().Id;
        site.Store.UpsertRoute(new RouteConfig { Host = "*.domains.example", Wildcard = true, Upstream = "a:80", Enabled = true, ProviderId = id }, null);

        var (_, fine) = await browser.GetAsync("/Providers");
        Assert.Contains("*.<wbr>domains.<wbr>example", fine);
        Assert.DoesNotContain("api_token", fine);
        Assert.DoesNotContain(">Failed</a>", fine);

        site.Services.GetRequiredService<CertificateFailures>().ApplyAll([TlsLog.Parse(
            """{"level":"error","ts":1765180000,"logger":"tls.obtain","msg":"could not get certificate from issuer","identifier":"*.domains.example","issuer":"x","error":"timed out waiting for record to fully propagate"}""")!]);
        var (_, failed) = await browser.GetAsync("/Providers");
        Assert.Matches("<a class=\"mat-pill mat-pill--error\" href=\"/Certificates\\?q=[^\"]+\"[^>]*>Failed</a>", failed);

        var (_, edit) = await browser.GetAsync($"/Providers/Edit?id={id}");
        Assert.Contains("Used by *.domains.example.", edit);
        Assert.Contains("<span>Test connection</span>", edit);
    }

    // ---- the Caddyfile import -------------------------------------------------------------------------

    [Theory]
    [InlineData("$2a$14$Zkx19XLiW6VYouLHR5NmfOFU0z2GTNmpkT/5qqR7hx4IjWJPDhjvG", "$2a$14$Zkx19XLiW6VYouLHR5NmfOFU0z2GTNmpkT/5qqR7hx4IjWJPDhjvG")]
    [InlineData("JDJhJDE0JFpreDE5WExpVzZWWW91TEhSNU5tZk9GVTB6MkdUTm1wa1QvNXFxUjdoeDRJaldKUERoanZH", "$2a$14$Zkx19XLiW6VYouLHR5NmfOFU0z2GTNmpkT/5qqR7hx4IjWJPDhjvG")]
    [InlineData("no base64!", null)]
    [InlineData("$argon2id$v=19$m=47104,t=1,p=1$c2FsdHNhbHRzYWx0$aGFzaGhhc2hoYXNoaGFzaA", null)] // a route writes bcrypt: nobody could sign in
    [InlineData("JGFyZ29uMmlkJHY9MTkkYWJj", null)] // the same in Base64
    [InlineData("", null)]
    public void The_import_takes_a_bcrypt_hash_as_it_is_or_in_base64_and_keeps_any_other_block(string password, string? hash)
    {
        var adapted = """
            { "apps": { "http": { "servers": { "srv0": { "listen": [":443"], "routes": [ { "match": [ { "host": [ "a.example.com" ] } ], "terminal": true,
              "handle": [ { "handler": "authentication", "providers": { "http_basic": { "accounts": [ { "username": "bob", "password": "PASSWORD" } ] } } },
                          { "handler": "reverse_proxy", "upstreams": [ { "dial": "b:80" } ] } ] } ] } } } } }
            """.Replace("PASSWORD", password);

        var plan = new CaddyfileImporter().Analyze(adapted);

        if (hash == null)
        {
            Assert.Empty(plan.Routes); // kept as extra JSON, never imported without its login
            Assert.Contains("http_basic", plan.RawRemainder);
            return;
        }
        var user = Assert.Single(Assert.Single(plan.Routes).BasicUsers);
        Assert.Equal(("bob", hash), (user.Username, user.PasswordHash));
    }

    [Theory]
    [InlineData("""{ "http_basic": { "hash": { "algorithm": "bcrypt" }, "accounts": [ ACCOUNT ] } }""", null)]
    [InlineData("""{ "http_basic": { "hash": { "algorithm": "argon2id" }, "accounts": [ ACCOUNT ] } }""", "Its passwords are not bcrypt hashes.")]
    [InlineData("""{ "http_basic": { "accounts": [] } }""", "Its basic_auth has no users.")]
    [InlineData("""{ "jwt": {} }""", "Its sign-in is not basic_auth.")]
    [InlineData("""{ "http_basic": { "accounts": [ ACCOUNT ] }, "jwt": {} }""", "Its sign-in is not basic_auth.")]
    public void The_import_never_opens_a_site_whose_login_a_route_cannot_have(string providers, string? reason)
    {
        var adapted = """
            { "apps": { "http": { "servers": { "srv0": { "listen": [":443"], "routes": [ { "match": [ { "host": [ "a.example.com" ] } ], "terminal": true,
              "handle": [ { "handler": "authentication", "providers": PROVIDERS }, { "handler": "reverse_proxy", "upstreams": [ { "dial": "b:80" } ] } ] } ] } } } } }
            """.Replace("PROVIDERS", providers)
            .Replace("ACCOUNT", """{ "username": "bob", "password": "$2a$14$Zkx19XLiW6VYouLHR5NmfOFU0z2GTNmpkT/5qqR7hx4IjWJPDhjvG" }""");

        var plan = new CaddyfileImporter().Analyze(adapted);

        if (reason == null)
        {
            Assert.Single(Assert.Single(plan.Routes).BasicUsers);
            Assert.Empty(plan.Kept);
            return;
        }
        Assert.Empty(plan.Routes);
        Assert.Equal(("a.example.com", reason), (Assert.Single(plan.Kept).Hosts, plan.Kept[0].Reason));
        Assert.Contains("authentication", plan.RawRemainder);
    }

    // ---- setup: the DNS timings -----------------------------------------------------------------------

    [Theory]
    [InlineData("hetzner", 0, 0, 0, 0)]
    [InlineData("netcup", 0, 0, 120, -1)]
    [InlineData("netcup", 30, 0, 30, 0)]
    public async Task The_setup_sets_the_dns_timings_only_for_netcup_and_only_once(string type, int delay, int timeout, int delayAfter, int timeoutAfter)
    {
        using var site = new QuietFactory();
        var browser = await site.SignedInAsync("ux-setup-admin", UserRole.Admin);
        var settings = site.Store.Settings.Clone();
        (settings.AcmePropagationDelaySeconds, settings.AcmePropagationTimeoutSeconds) = (delay, timeout);
        site.Store.SaveSettings(settings);
        Assert.DoesNotContain("ropagation", (await browser.GetAsync("/Setup?step=provider")).Body);

        var fields = new Dictionary<string, string> { ["ProviderName"] = "Setup dns", ["ProviderType"] = type };
        foreach (var f in ProviderTypes.All.Single(t => t.Id == type).Fields) fields[$"cred_{type}_{f.Key}"] = "1";
        var response = await browser.PostFormAsync("/Setup?step=provider", "/Setup?handler=ProviderSave", fields);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal((delayAfter, timeoutAfter), (site.Store.Settings.AcmePropagationDelaySeconds, site.Store.Settings.AcmePropagationTimeoutSeconds));
    }

    // ---- settings: the address of Caddy ---------------------------------------------------------------

    [Theory]
    [InlineData("", "")]
    [InlineData("  ", "")]
    [InlineData(" http://caddy:2019 ", "http://caddy:2019")]
    [InlineData("https://proxy.example/", "https://proxy.example/")]
    [InlineData("caddy:2019", "http://caddy:2019")]
    [InlineData("127.0.0.1:80", "http://127.0.0.1:80")]
    [InlineData("[::1]:2019", "http://[::1]:2019")]
    [InlineData("caddy", null)]
    [InlineData("caddy:", null)]
    [InlineData("caddy:99999", null)]
    [InlineData("caddy:2019/path", null)]
    [InlineData("http//caddy:2019", null)]
    [InlineData("ftp://caddy:2019", null)]
    [InlineData("http://", null)]
    [InlineData("not an address", null)]
    public void The_admin_address_is_checked_before_it_is_stored(string typed, string? stored) =>
        Assert.Equal(stored, CaddyAdminAddress.Normalize(typed));

    [Fact]
    public async Task A_wrong_admin_address_is_refused_and_the_message_tells_a_silent_caddy_from_one_that_refuses()
    {
        using var site = new QuietFactory();
        var browser = await site.SignedInAsync("ux-caddy-admin", UserRole.Admin);
        async Task<HttpResponseMessage> Save(Browser b, string address) =>
            await b.PostFormAsync("/Settings?tab=caddy", "/Settings?handler=Caddy", new() { ["CaddyAdminUrl"] = address });

        var refused = await Save(browser, "htp:/caddy");
        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        Assert.Matches("id=\"CaddyAdminUrl-err\"[^>]*>An address like http://caddy:2019\\.<", await refused.Content.ReadAsStringAsync());
        Assert.Equal("", site.Store.Settings.CaddyAdminUrl);

        Assert.Equal(HttpStatusCode.Redirect, (await Save(browser, "127.0.0.1:1")).StatusCode);
        Assert.Equal("http://127.0.0.1:1", site.Store.Settings.CaddyAdminUrl);
        Assert.Contains("Settings saved, but Caddy could not be reached at http://127.0.0.1:1.", (await browser.GetAsync("/Settings?tab=caddy")).Body);

        var caddy = new FakeCaddyAdmin { Status = HttpStatusCode.BadRequest, Answer = "loading config: no" };
        using var answering = new QuietFactory();
        using var host = answering.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddHttpClient(Options.DefaultName).ConfigurePrimaryHttpMessageHandler(caddy.Handler)));
        await host.Services.CreateScope().ServiceProvider.GetRequiredService<AuthService>().CreateUser("ux-refused-admin", null, "ux-refused-password", UserRole.Admin, null);
        var store = host.Services.GetRequiredService<ConfigStore>();
        var settings = store.Settings.Clone();
        settings.SetupCompleted = true;
        store.SaveSettings(settings);
        var other = new Browser(host);
        await other.LoginAsync("ux-refused-admin", "ux-refused-password");
        await Save(other, "caddy-test:2019");
        Assert.Contains("Settings saved, but Caddy refused the configuration: 400: loading config: no", (await other.GetAsync("/Settings?tab=caddy")).Body);
    }

    // ---- the login portal -----------------------------------------------------------------------------

    [Fact]
    public async Task The_portal_names_the_site_the_visitor_wants_to_open()
    {
        var plain = Add(new AuthenticationConfig { Name = "Portal plain", Type = AuthType.Matcad }).Id;
        var branded = Add(new AuthenticationConfig { Name = "Portal branded", Type = AuthType.Matcad, BrandTitle = "Tom & Co" }).Id;
        var settings = Store.Settings.Clone();
        (settings.BaseDomain, settings.MatcadHost) = ("portal.example", "matcad.portal.example");
        Store.SaveSettings(settings);
        var browser = new Browser(factory);
        async Task<string> Open(string url, string? host = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (host != null) request.Headers.TryAddWithoutValidation("X-Forwarded-Host", host);
            var response = await browser.Client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadAsStringAsync();
        }

        // Inline: the login is shown on the site itself.
        var inline = await Open($"/auth/portal?auth={plain}", "photos.portal.example");
        Assert.Equal("photos.portal.example", H1(inline));
        Assert.Contains("<title>Sign in - photos.portal.example</title>", inline);
        Assert.Contains("Please sign in to continue.", inline);
        Assert.Contains("<link rel=\"icon\" href=\"/auth/img/logo.svg\"", inline);

        // On the Matcad host: the site it goes back to, but only one the portal would really go back to.
        Assert.Equal("wiki.portal.example", H1(await Open($"/auth/portal?auth={plain}&rd=https%3A%2F%2Fwiki.portal.example%2Fa", "matcad.portal.example")));
        var foreign = await Open($"/auth/portal?auth={plain}&rd=https%3A%2F%2Fbank.example%2F", "matcad.portal.example");
        Assert.Equal("Sign in", H1(foreign));
        Assert.Contains("<title>Sign in</title>", foreign);
        Assert.DoesNotContain("<h1>bank", foreign);

        // The title of the authentication wins, encoded.
        var title = await Open($"/auth/portal?auth={branded}", "photos.portal.example");
        Assert.Contains("<h1>Tom &amp; Co</h1>", title);
        Assert.Contains("<title>Sign in - Tom &amp; Co</title>", title);

        // A host with markup is no host: nothing of it gets into the page.
        var markup = await Open($"/auth/portal?auth={plain}", "a<img src=x>.example");
        Assert.Equal("Sign in", H1(markup));
        Assert.DoesNotContain("<img src=x>", markup);
    }

    [Fact]
    public async Task An_unknown_portal_link_has_no_form_and_a_wrong_password_puts_the_cursor_there()
    {
        var auth = Add(new AuthenticationConfig { Name = "Portal known", Type = AuthType.Matcad }).Id;
        var browser = new Browser(factory);

        var (unknown, html) = await browser.GetAsync("/auth/portal?auth=987654");
        Assert.Equal(HttpStatusCode.OK, unknown.StatusCode);
        Assert.Contains("This sign-in link is no longer valid.", html);
        Assert.DoesNotContain("<form", html);
        Assert.DoesNotContain("type=\"password\"", html);

        var url = $"/auth/portal?auth={auth}";
        var (_, first) = await browser.GetAsync(url);
        var again = await (await browser.PostFormAsync(url, url, new() { ["Auth"] = auth.ToString(), ["Username"] = "kunde", ["Password"] = "no" })).Content.ReadAsStringAsync();
        static string Focused(string page) => Regex.Match(Regex.Match(page, "<input[^>]*autofocus[^>]*>").Value, " name=\"([^\"]+)\"").Groups[1].Value;
        Assert.Equal("Username", Focused(first));
        Assert.Equal("Password", Focused(again));
        Assert.Contains("Incorrect username or password.", again);

        var login = await (await browser.LoginAsync("ux-nobody", "wrong-password")).Content.ReadAsStringAsync();
        Assert.Equal("Password", Focused(login));
    }
}
