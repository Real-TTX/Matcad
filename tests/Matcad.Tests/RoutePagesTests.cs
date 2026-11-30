using System.Net;
using System.Text.RegularExpressions;
using Matcad.Config;
using Matcad.Controls;
using Matcad.Pages.Routes;
using Matcad.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Matcad.Tests;

/// <summary>The messages of the route rules land at the field of the route editor they are about, and the short texts of the list.</summary>
public sealed class RouteFormErrorTests
{
    [Theory]
    [InlineData("Host is required.", "Host")]
    [InlineData("The host must be a plain domain name like app.example.com (no http://, path or port; write international names in their xn-- form).", "Host")]
    [InlineData("A route for 'a.example.com' already exists.", "Host")]
    [InlineData("A wildcard route requires a DNS provider (DNS-01 challenge).", "ProviderId")]
    [InlineData("The upstream must look like backend:8080 or http(s)://backend:8080.", "Upstream")]
    [InlineData("Upstream: port 2019 is Caddy's admin API.", "Upstream")]
    [InlineData("Upstream host: 'x y' must be a plain host name like app.example.com, optionally with :port (no http://, path or spaces).", "UpstreamHost")]
    [InlineData("The Host header and the headers for the upstream only apply to a reverse proxy route that has an upstream.", "UpstreamHost")]
    [InlineData("Upstream header 'X-A': the value is empty.", "HeaderNames")]
    [InlineData("Upstream headers: 'X-A' is listed twice.", "HeaderNames")]
    [InlineData("Upstream 'bad host': it must look like backend:8080 or http(s)://backend:8080.", "ExtraUpstreamsText")]
    [InlineData("Upstreams: all of them must be http or all https (one connection setting serves them all).", "ExtraUpstreamsText")]
    [InlineData("More upstreams: port 2019 is Caddy's admin API.", "ExtraUpstreamsText")]
    [InlineData("Health check: the path must start with / and contain no spaces, { or } (like /health).", "HealthPath")]
    [InlineData("Health check: the interval must be between 5 and 3600 seconds.", "HealthIntervalSeconds")]
    [InlineData("Health check: the expected status must be a code like 200 or a class like 2xx.", "HealthStatus")]
    [InlineData("Required header: the header name is empty.", "RequireName")]
    [InlineData("Required header: the value must be at least 16 characters, a shorter secret is not worth checking.", "RequireValue")]
    [InlineData("Required header 'X-A' is also listed as an upstream header. The required header is removed ...", "RequireName")]
    [InlineData("Allowed IPs: 'x' is not an IP address or CIDR range (like 203.0.113.7, 10.0.0.0/8 or fd00::/8).", "AllowedIpsText")]
    [InlineData("Blocked IPs: at most 500 entries.", "BlockedIpsText")]
    [InlineData("Countries: 'ZZ' is not a known country code (ISO 3166-1, like DE, AT or CH).", "RegionCountriesText")]
    [InlineData("Countries: the rule must be off, allow or block.", "RegionMode")]
    [InlineData("Response header 'X-A': enter a value (or remove the header).", "ResponseNames")]
    [InlineData("Location '/api/*': the path must look like /api or /static/img.", "LocationPaths")]
    [InlineData("Location /api: port 2019 is Caddy's admin API.", "LocationPaths")]
    [InlineData("Please enter the TLS upstream (host:port).", "PassthroughUpstream")]
    [InlineData("The HTTP upstream must look like backend:8080 or http://backend:8080.", "PassthroughHttpUpstream")]
    [InlineData("Another passthrough route already takes the names no route serves.", "PassthroughCatchAll")]
    [InlineData("The redirect target must be an http:// or https:// URL.", "FallbackUrl")]
    [InlineData("The redirect code must be 301, 302, 307 or 308.", "RedirectCode")]
    [InlineData("Something nobody expected.", "")]
    public void A_message_goes_to_the_field_it_names(string message, string field) => Assert.Equal(field, RouteFormErrors.FieldOf(message));

    [Fact]
    public void The_row_a_message_is_about_is_the_name_in_its_first_quotes()
    {
        Assert.Equal("/api/*", RouteFormErrors.QuotedName("Location '/api/*': the path must look like /api."));
        Assert.Null(RouteFormErrors.QuotedName("Locations: at most 50."));
    }

    [Fact]
    public void A_country_rule_is_a_few_words_and_more_than_three_countries_are_counted()
    {
        Assert.Equal("Only AT, DE", RouteUi.CountryTag(new RegionPolicy { Mode = RegionModes.Allow, Countries = ["de", "AT"] }));
        Assert.Equal("All but CN", RouteUi.CountryTag(new RegionPolicy { Mode = RegionModes.Block, Countries = ["CN"] }));
        Assert.Equal("Only 4 countries", RouteUi.CountryTag(new RegionPolicy { Mode = RegionModes.Allow, Countries = ["AT", "CH", "DE", "LI"] }));
        Assert.Equal("Invalid country rule", RouteUi.CountryTag(new RegionPolicy { Mode = RegionModes.Allow, Countries = ["ZZ"] }));
    }

    [Fact]
    public void The_countries_of_the_picker_are_in_the_order_a_reader_expects()
    {
        var names = RouteUi.CountryOptions.Select(c => c.Value).ToList();
        Assert.Equal(Countries.Names.Count, names.Count);
        Assert.True(names.IndexOf("Åland Islands") < names.IndexOf("Albania"));
        Assert.True(names.IndexOf("Côte d'Ivoire") < names.IndexOf("Croatia"));
        Assert.True(names.IndexOf("Türkiye") < names.IndexOf("Tuvalu"));
    }
}

/// <summary>The routes list and the route editor in the whole app: the long form with its index, errors at the field, the list with its tags,
/// its protection filter and the port bindings as a group of their own. (RegionFactory: the GeoIP download goes to a stub, so the database stays missing.)</summary>
public sealed class RoutePagesTests(RegionFactory factory) : IClassFixture<RegionFactory>
{
    private ConfigStore Store => factory.Services.GetRequiredService<ConfigStore>();

    private static async Task<Browser> SignedInAsync(WebApplicationFactory<Program> site, string user = "routes-page-user")
    {
        var auth = site.Services.CreateScope().ServiceProvider.GetRequiredService<AuthService>();
        if (await auth.FindByLogin(user) == null)
            await auth.CreateUser(user, null, user + "-password", Matcad.Data.UserRole.User, null);
        var store = site.Services.GetRequiredService<ConfigStore>();
        var settings = store.Settings;
        settings.SetupCompleted = true;
        store.SaveSettings(settings);
        var browser = new Browser(site);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.LoginAsync(user, user + "-password")).StatusCode);
        return browser;
    }

    private static Dictionary<string, string> Proxy(string host, string upstream = "a:80") => new()
    {
        ["Host"] = host, ["RouteType"] = "single", ["Target"] = "proxy", ["Upstream"] = upstream, ["Enabled"] = "true", ["Name"] = "Typed name",
    };

    [Fact]
    public async Task The_editor_is_a_long_form_with_an_index_beside_it_and_in_the_top_bar()
    {
        var browser = await SignedInAsync(factory);

        var (response, html) = await browser.GetAsync("/Routes/Edit");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("<li><a href=\"/Routes\">Routes</a></li>", html); // the breadcrumb
        Assert.DoesNotContain("mat-page--narrow", html); // the default width: the index stands beside the form
        foreach (var section in new[] { "route-host", "route-target", "route-upstream", "route-paths", "route-access", "route-response", "route-logging" })
        {
            Assert.Matches($"<section class=\"mat-card mat-anchor\" id=\"{section}\"", html);
            Assert.Equal(2, Regex.Matches(html, $"class=\"mat-toc__link\" href=\"#{section}\"").Count); // beside the form and in the dialog
        }
        Assert.Contains("<nav class=\"mat-toc\" aria-label=\"On this page\" data-scrollspy>", html);
        // In the top bar after the Caddy state of the layout: the index is the last thing of the actions (SHELL-16).
        var actions = html[html.IndexOf("<div class=\"mat-topbar__actions\">", StringComparison.Ordinal)..html.IndexOf("</header>", StringComparison.Ordinal)];
        Assert.Matches("<button type=\"button\" class=\"mat-btn mat-btn--ghost mat-btn--icon mat-topbar__index\" data-dialog-open=\"route-index\"", actions);
        Assert.True(actions.IndexOf("id=\"caddy-status\"", StringComparison.Ordinal) < actions.IndexOf("mat-topbar__index", StringComparison.Ordinal));
        Assert.Contains("<dialog class=\"mat-dialog mat-dialog--sm\" id=\"route-index\"", html);
        Assert.Contains("class=\"mat-btn-row mat-btn-row--sticky\"", html);
        // "Route active" is the first thing of the Host section
        var host = html[html.IndexOf("id=\"route-host\"", StringComparison.Ordinal)..html.IndexOf("id=\"route-target\"", StringComparison.Ordinal)];
        Assert.True(host.IndexOf("for=\"Enabled\"", StringComparison.Ordinal) < host.IndexOf("name=\"RouteType\"", StringComparison.Ordinal));
        // the countries are a picker with the English names, the code of each one is found by the search
        Assert.Contains("data-picker=\"select\" data-multiple data-search data-clearable", html);
        Assert.Contains("data-value=\"DE\" data-keywords=\"DE\">Germany</button>", html);
        Assert.Contains("An administrator loads it under Settings, Region.", html); // the database is missing in the tests; a user gets no link to the settings
        Assert.Contains("data-validation-summary hidden=\"hidden\"", html); // no error yet
    }

    [Fact]
    public async Task A_port_binding_has_no_index_and_can_only_be_deleted()
    {
        Store.UpsertRoute(new RouteConfig { Host = "", ListenPort = 8161, Name = "port page", Upstream = "http://p:80", Enabled = true }, null);
        var route = Store.Routes.Single(r => r.ListenPort == 8161);
        var browser = await SignedInAsync(factory);

        var (_, html) = await browser.GetAsync($"/Routes/Edit?id={route.Id}");

        Assert.DoesNotContain("mat-topbar__index", html);
        Assert.Contains("mat-page--narrow", html);
        Assert.Contains("Port bindings are managed through the API", html);
        Store.DeleteRoute(route.Id);
    }

    [Fact]
    public async Task A_refused_save_puts_the_message_at_its_field_and_keeps_what_was_typed()
    {
        var browser = await SignedInAsync(factory);
        var form = Proxy("refused-upstream.example.com", "not a host");
        form["AllowedIpsText"] = "10.0.0.0/8";

        var response = await browser.PostFormAsync("/Routes/Edit", "/Routes/Edit", form);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Matches("<div class=\"mat-field is-invalid\">\\s*<label class=\"mat-label\" for=\"Upstream\">", html);
        Assert.Matches("id=\"Upstream-err\"[^>]*>The upstream must look like", html);
        Assert.Contains("role=\"alert\" data-validation-summary>", html);
        Assert.Contains("<li><a href=\"#Upstream\">The upstream must look like", html);
        // the index marks the section with the error
        Assert.Matches("href=\"#route-target\"><span>Target</span><span class=\"mat-nav__badge mat-nav__badge--error\">1", html);
        // what was typed is still there
        Assert.Contains("value=\"not a host\"", html);
        Assert.Contains("value=\"Typed name\"", html);
        Assert.Contains("10.0.0.0/8</textarea>", html);
        Assert.DoesNotContain(Store.Routes, r => r.Host == "refused-upstream.example.com");
    }

    [Fact]
    public async Task A_refused_row_of_a_table_is_linked_and_marked()
    {
        var browser = await SignedInAsync(factory);
        var fields = Proxy("refused-path.example.com").Select(f => KeyValuePair.Create(f.Key, f.Value)).ToList();
        fields.AddRange([new("LocationPaths", "/fine"), new("LocationKinds", "proxy"), new("LocationTargets", "b:80"),
            new("LocationPaths", "/bad/*"), new("LocationKinds", "proxy"), new("LocationTargets", "c:80")]);

        var response = await browser.PostFormPairsAsync("/Routes/Edit", "/Routes/Edit", fields);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("<li><a href=\"#LocationPaths_1\">Location &#x27;/bad/*&#x27;", html);
        Assert.Matches("<input id=\"LocationPaths_1\" name=\"LocationPaths\" value=\"/bad/\\*\"[^>]*aria-invalid=\"true\"", html);
        Assert.DoesNotMatch("<input id=\"LocationPaths_0\"[^>]*aria-invalid", html);
        Assert.Contains("value=\"c:80\"", html);
    }

    [Fact]
    public async Task The_countries_of_the_picker_are_saved_and_shown_as_the_picker_holds_them()
    {
        var browser = await SignedInAsync(factory);
        var form = Proxy("picker.example.com");
        form["RegionMode"] = "block";
        form["RegionCountriesText"] = "RU, CN";

        Assert.Equal(HttpStatusCode.Redirect, (await browser.PostFormAsync("/Routes/Edit", "/Routes/Edit", form)).StatusCode);

        var route = Store.Routes.Single(r => r.Host == "picker.example.com");
        Assert.Equal(["CN", "RU"], route.Region!.Countries);
        var (_, html) = await browser.GetAsync($"/Routes/Edit?id={route.Id}");
        Assert.Contains("value=\"CN, RU\"", html);
        var (_, list) = await browser.GetAsync("/Routes?q=picker");
        Assert.Contains("All but CN, RU: no GeoIP database", list);
    }

    [Fact]
    public async Task The_logging_switch_holds_for_a_passthrough_route_too()
    {
        var browser = await SignedInAsync(factory);

        var response = await browser.PostFormAsync("/Routes/Edit", "/Routes/Edit", new()
        {
            ["Host"] = "*.quiet-pass.example", ["Target"] = "passthrough", ["Enabled"] = "true", ["PassthroughUpstream"] = "box:8443", ["LogRequests"] = "false",
        });

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var route = Store.Routes.Single(r => r.Host == "*.quiet-pass.example");
        Assert.True(route.NoLog);
        Store.DeleteRoute(route.Id);
    }

    [Fact]
    public async Task The_list_shows_what_protects_a_route_and_filters_by_it()
    {
        var auth = new AuthenticationConfig { Name = "Tag login", Type = AuthType.BasicAuth };
        Store.UpsertAuthentication(auth, null);
        var authId = Store.Authentications.Single(a => a.Name == "Tag login").Id;
        Store.UpsertRoute(new RouteConfig { Host = "tag-login.example.net", Upstream = "a:80", Enabled = true, AuthenticationId = authId }, null);
        Store.UpsertRoute(new RouteConfig { Host = "tag-guard.example.net", Upstream = "a:80", Enabled = true, AllowedIps = ["10.0.0.0/8"] }, null);
        Store.UpsertRoute(new RouteConfig { Host = "tag-geo.example.net", Upstream = "a:80", Enabled = true, Region = new RegionPolicy { Mode = RegionModes.Allow, Countries = ["DE"] } }, null);
        Store.UpsertRoute(new RouteConfig { Host = "tag-quiet.example.net", Upstream = "a:80", Enabled = true, NoLog = true }, null);
        Store.UpsertRoute(new RouteConfig { Host = "tag-away.example.net", FallbackUrl = "https://elsewhere.example.net", Enabled = true }, null);
        var browser = await SignedInAsync(factory);

        var (_, all) = await browser.GetAsync("/Routes?q=tag-");
        Assert.Contains("Only DE: no GeoIP database", all);
        Assert.Contains(">Not logged</span>", all);
        Assert.Contains(">Guarded</span>", all);
        Assert.Contains("<span class=\"mat-tag\">Tag login</span>", all);
        Assert.Contains("#mat-i-arrow-right", all); // the redirect target with the icon, not a character
        Assert.DoesNotContain("↪", all);

        var (_, login) = await browser.GetAsync("/Routes?q=tag-&guard=auth");
        Assert.Contains("tag-login", login);
        Assert.DoesNotContain("tag-guard", login);
        Assert.Contains("Protection: Login", login);
        var (_, guard) = await browser.GetAsync("/Routes?q=tag-&guard=guard");
        Assert.Contains("tag-guard", guard);
        Assert.DoesNotContain("tag-geo", guard);
        var (_, geo) = await browser.GetAsync("/Routes?q=tag-&guard=geo");
        Assert.Contains("tag-geo", geo);
        Assert.DoesNotContain("tag-quiet", geo);
    }

    [Fact]
    public async Task An_empty_list_offers_the_first_route_once_and_port_bindings_are_a_group_of_the_list()
    {
        using var site = new RegionFactory(); // a factory of its own: no route at all, and no GeoIP download from the internet
        var browser = await SignedInAsync(site, "routes-empty-user");

        var (_, empty) = await browser.GetAsync("/Routes");
        Assert.Contains("<div class=\"mat-empty mat-empty--first\">", empty);
        Assert.Contains("No routes yet", empty);
        Assert.Contains("0 routes", empty);

        var store = site.Services.GetRequiredService<ConfigStore>();
        store.UpsertRoute(new RouteConfig { Host = "", ListenPort = 8125, Name = "only port", Upstream = "http://p:80", Enabled = true, Binding = new RouteBinding { Consumer = "app", PublicHost = "nas.local" } }, null);
        var (_, ports) = await browser.GetAsync("/Routes");
        Assert.DoesNotContain("No routes yet", ports);
        Assert.Contains("1 route<", ports); // one, not "1 routes"
        var table = Regex.Match(ports, "(?s)<div class=\"mat-list\">.*?<div class=\"mat-actions\">").Value;
        Assert.Contains("<tbody class=\"mat-group\" data-group=\":ports\"", table); // inside the list, before its actions
        Assert.Contains("<span class=\"mat-group__title\">Port bindings</span>", table);
        Assert.Matches("<span class=\"mat-muted\">nas.local</span><a href=\"/Routes/Edit\\?id=\\d+\">:8125</a>", table);
        Assert.Contains("href=\"http://nas.local:8125\"", table);
    }
}
