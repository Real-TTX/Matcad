using System.Net;
using System.Text.RegularExpressions;
using Matcad.Config;
using Matcad.Controls;
using Matcad.Data;
using Matcad.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Matcad.Tests;

/// <summary>What the lists, the menu and the dashboard say: the reason of a certificate in one sentence, times, badges, the search of the routes.</summary>
public sealed class UxListTests
{
    private const string Authority = "The certificate authority does not issue certificates for this name.";
    private const string Limited = "Too many attempts. Caddy tries again later.";
    private const string Caa = "A CAA record forbids it.";
    private const string Dns = "The DNS record could not be set or found. Check the DNS provider.";
    private const string Http = "The host cannot be reached from the internet on port 80.";
    private const string Offline = "Caddy cannot reach the certificate authority.";

    [Theory]
    [InlineData("ACME: HTTP 400 urn:ietf:params:acme:error:rejectedIdentifier - Cannot issue for \"a.example\"", false, Authority)]
    [InlineData("DNS challenge: HTTP 400 urn:ietf:params:acme:error:rejectedIdentifier - no", true, Authority)]
    [InlineData("ACME: HTTP 429 urn:ietf:params:acme:error:rateLimited - too many failed authorizations", false, Limited)]
    [InlineData("HTTP challenge: HTTP 403 urn:ietf:params:acme:error:caa - CAA record for a.example prevents issuance", false, Caa)]
    [InlineData("DNS challenge: timed out waiting for record to fully propagate", true, Dns)]
    [InlineData("ACME: HTTP 403 urn:ietf:params:acme:error:unauthorized - No TXT record found", true, Dns)]
    [InlineData("ACME: HTTP 400 urn:ietf:params:acme:error:dns - NXDOMAIN looking up A", false, Http)]
    [InlineData("HTTP challenge: HTTP 400 urn:ietf:params:acme:error:connection - Timeout during connect", false, Http)]
    [InlineData("HTTP challenge: connection refused", false, Http)]
    [InlineData("ACME: Get \"https://ca.example/dir\": dial tcp: lookup ca.example: no such host", false, Offline)]
    [InlineData("No answer", false, "Caddy did not answer the check.")]
    [InlineData("No TLS answer", false, "Caddy does not answer HTTPS for this name.")]
    [InlineData("Expired", false, "The certificate has expired.")]
    [InlineData("Wrong name", false, "Caddy shows a certificate for another name.")]
    [InlineData("Not trusted", false, "Browsers do not trust this certificate.")]
    [InlineData("ACME: solving challenge: a.example :: something nobody knows", false, "something nobody knows")]
    [InlineData("ACME: something nobody knows", false, "something nobody knows")]
    public void A_stored_reason_becomes_one_sentence(string stored, bool wildcard, string sentence)
    {
        Assert.Equal(sentence, CertificateText.Short(stored, wildcard));
        Assert.DoesNotContain("Let's Encrypt", CertificateText.Short(stored, wildcard)); // it can be another authority
    }

    [Fact]
    public void A_time_says_utc_until_the_script_shows_it_in_the_local_zone()
    {
        var at = new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc);

        Assert.Equal("2026-03-04 05:06 UTC", Ui.UtcText(at));
        Assert.Equal("2026-03-04", Ui.UtcText(at, "date"));
        Assert.Equal("05:06 UTC", Ui.UtcText(at, "clock"));
        Assert.Equal("<time data-local=\"ago\" datetime=\"2026-03-04T05:06:07Z\">2026-03-04 05:06 UTC</time>", Ui.LocalTime(at, "ago").ToString());
    }

    [Theory]
    [InlineData("http://nas.example.org:8123", "http://<wbr>nas.<wbr>example.<wbr>org:8123")]
    [InlineData("services:8443", "services:8443")]
    [InlineData("https://a.example/<b>/", "https://<wbr>a.<wbr>example/<wbr>&lt;b&gt;/")]
    [InlineData(null, "")]
    public void An_address_breaks_after_a_dot_or_a_slash_and_keeps_its_port(string? url, string html) =>
        Assert.Equal(html, HostText.BreakableUrl(url).ToString());

    [Fact]
    public void The_search_of_the_routes_finds_where_a_route_leads_and_its_login()
    {
        var route = new RouteConfig
        {
            Host = "cloud.example.org", Name = "Files", Upstream = "http://nextcloud:80", ExtraUpstreams = ["http://spare:81"],
            Locations = [new RouteLocation { Path = "/docs", Upstream = "http://wiki:3000" }],
        };
        bool Finds(string text) => Pages.Routes.IndexModel.Matches(route, "Team login", text);

        Assert.All(["CLOUD.example", "files", "nextcloud", ":80", "spare", "wiki:3000", "team"], text => Assert.True(Finds(text), text));
        Assert.False(Finds("grafana"));
        Assert.True(Pages.Routes.IndexModel.Matches(new RouteConfig { ListenPort = 8101, Upstream = "http://a:1" }, null, ":8101"));
    }

    [Fact]
    public async Task A_failed_certificate_shows_at_its_routes_in_the_menu_and_on_the_dashboard()
    {
        using var site = new QuietFactory();
        var provider = new ProviderConfig { Name = "ux-dns", Type = "netcup", Credentials = new() { ["api_key"] = "k" } };
        site.Store.UpsertProvider(provider, null);
        site.Store.UpsertRoute(new RouteConfig { Host = "*.bad.example", Wildcard = true, ProviderId = provider.Id, Upstream = "a:80", Enabled = true }, null);
        site.Store.UpsertRoute(new RouteConfig { Host = "app.bad.example", Upstream = "a:80", Enabled = true }, null);
        site.Store.UpsertRoute(new RouteConfig { Host = "fine.good.example", Upstream = "a:80", Enabled = true }, null);
        site.Store.UpsertRoute(new RouteConfig { Host = "off.other.example", Upstream = "a:80", Enabled = false }, null);
        site.Services.GetRequiredService<CertificateFailures>().Apply(new TlsLogEvent(TlsLogKind.Failure, "*.bad.example", "dns-01",
            "HTTP 400 urn:ietf:params:acme:error:rejectedIdentifier - Cannot issue", DateTimeOffset.Now));
        site.MonitorSaw([new CertificateCheck("fine.good.example", DateTimeOffset.Now.AddDays(60), null)], DateTimeOffset.Now);
        var admin = await site.SignedInAsync("ux-cert-admin", UserRole.Admin);
        var user = await site.SignedInAsync("ux-cert-user", UserRole.User);

        var (_, list) = await admin.GetAsync("/Routes");
        var (_, certificates) = await admin.GetAsync("/Certificates");
        var (_, certificatesUser) = await user.GetAsync("/Certificates");
        var (_, dashboard) = await admin.GetAsync("/");

        // The routes: a pill that leads to the certificate, at the wildcard and at the host it covers; the healthy and the disabled one say nothing.
        string CertificateOf(string host) => Regex.Match(RowOf(list, host), "(?s)<td data-label=\"Certificate\".*?</td>").Value;
        foreach (var host in new[] { "https://app.bad.example", "id=1\"" })
            Assert.Contains($"<a class=\"mat-pill mat-pill--error\" href=\"/Certificates?q=%2A.bad.example\" title=\"{Authority}\">Failed</a>", CertificateOf(host));
        Assert.Contains("Own certificate", CertificateOf("https://fine.good.example"));
        Assert.DoesNotContain("mat-pill", CertificateOf("https://fine.good.example"));
        Assert.Equal("–", Regex.Replace(CertificateOf("https://off.other.example"), "<[^>]+>", "").Trim());

        // The page of the route says the same, with the way to the certificate; not for the healthy and the disabled one.
        async Task<string> PageOf(string host) => (await admin.GetAsync($"/Routes/Edit?id={site.Store.Routes.Single(r => r.Host == host).Id}")).Body;
        foreach (var host in new[] { "*.bad.example", "app.bad.example" })
        {
            var page = await PageOf(host);
            Assert.Contains("<strong class=\"mat-alert__title\">The certificate *.bad.example failed.</strong>", page);
            Assert.Contains(Authority, page);
            Assert.Matches("href=\"/Certificates\\?q=%2A\\.bad\\.example\">.*<span>Open the certificate</span>", page);
        }
        Assert.DoesNotContain("Open the certificate", await PageOf("fine.good.example"));
        Assert.DoesNotContain("Open the certificate", await PageOf("off.other.example"));
        site.MonitorSaw([new CertificateCheck("fine.good.example", DateTimeOffset.Now.AddDays(5), null)], DateTimeOffset.Now);
        Assert.Matches("(?s)mat-alert--warning\" role=\"alert\">.*?The certificate expires soon\\.</strong>\\s*Expires ", await PageOf("fine.good.example"));

        // The certificates: the sentence, Caddy's own words below it, the way to the route and (administrators only) to the provider.
        Assert.Contains($"<span>{Authority}</span>", certificates);
        Assert.Matches("(?s)<summary>Message from Caddy<svg.*?data-mc-reason>DNS challenge: HTTP 400", certificates);
        Assert.Matches("<a class=\"mat-mono mc-wrap\" href=\"/Routes/Edit\\?id=\\d+\">\\*\\.<wbr>bad\\.<wbr>example", certificates);
        Assert.Contains($"<a href=\"/Providers/Edit?id={provider.Id}\">ux-dns</a><span>)</span>", certificates);
        Assert.Contains("DNS (ux-dns)", certificatesUser);
        Assert.DoesNotContain("/Providers/Edit", certificatesUser);

        Assert.Matches("(?s)href=\"/Certificates\"[^>]*>.{0,400}?<span class=\"mat-nav__badge mat-nav__badge--error\">1<span class=\"mat-sr-only\"> certificate failed</span>", dashboard);
        Assert.Contains("The certificate of *.bad.example failed", dashboard);
        Assert.Contains(Authority, dashboard);
        Assert.Contains("<span class=\"mat-stat__delta\">of 2</span>", dashboard);
        Assert.Contains("3 active, 1 disabled", dashboard);
    }

    [Fact]
    public void The_badge_of_the_certificates_is_red_for_a_failure_and_a_warning_for_the_next_end()
    {
        Pages.Certificates.IndexModel.Row Row(int days, string? error = null) =>
            new("a.example", false, [], new CertificateCheck("a.example", DateTimeOffset.Now.AddDays(days), error));

        Assert.Equal(new NavBadge(1, "error", "certificate failed"), ShellStatus.Certificates([Row(60, "Expired"), Row(3), Row(60)]));
        Assert.Equal(new NavBadge(2, "warn", "certificates expire soon"), ShellStatus.Certificates([Row(3), Row(4), Row(60)]));
        Assert.Equal(0, ShellStatus.Certificates([Row(60)]).Count);
    }

    [Fact]
    public async Task A_closed_route_is_a_red_badge_in_the_menu()
    {
        using var site = new QuietFactory();
        site.Store.UpsertRoute(new RouteConfig { Host = "shut.example", Upstream = "a:80", Enabled = true, AuthenticationId = 4711 }, null);
        var browser = await site.SignedInAsync("ux-badge-user", UserRole.User);

        var (_, page) = await browser.GetAsync("/Statistics");

        Assert.Contains("<span class=\"mat-nav__badge mat-nav__badge--error\">1<span class=\"mat-sr-only\"> route answers 503</span></span>", page);
    }

    [Fact]
    public async Task A_route_that_is_gone_leads_back_to_the_list_with_a_word()
    {
        using var site = new QuietFactory();
        var browser = await site.SignedInAsync("ux-gone-admin", UserRole.Admin);

        var (response, _) = await browser.GetAsync("/Routes/Edit?id=4711");
        var (_, list) = await browser.GetAsync("/Routes");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("This route no longer exists.", list);
    }

    [Fact]
    public async Task The_dashboard_names_the_host_with_the_most_server_errors()
    {
        using var site = new QuietFactory();
        site.Store.UpsertRoute(new RouteConfig { Host = "some.example", Upstream = "a:80", Enabled = true }, null);
        var browser = await site.SignedInAsync("ux-errors-user", UserRole.User);
        using (var scope = site.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MatcadDbContext>();
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            void Add(string host, int status, int count, long age = 60_000) => db.RequestLogs.AddRange(Enumerable.Range(0, count).Select(i =>
                new RequestLog { Host = host, Path = "/", Method = "GET", Status = status, Timestamp = now - age - i, RemoteIp = "10.0.0.1" }));
            Add("fine.example", 200, 95);
            Add("broken.example", 502, 4);
            Add("other.example", 500, 1);
            Add("yesterday.example", 500, 50, 30 * 3_600_000L); // older than a day
            await db.SaveChangesAsync();
        }

        var (_, dashboard) = await browser.GetAsync("/");

        Assert.Contains("5.0 % of requests, 4 from broken.<wbr>example", dashboard);
        Assert.Matches("<a class=\"mat-stat mat-stat--danger\" href=\"/Statistics\\?status=5\"", dashboard);
    }

    /// <summary>The row of the routes list that contains <paramref name="text"/>.</summary>
    private static string RowOf(string html, string text) =>
        Regex.Matches(html, "(?s)<tr class=\"mat-group__item[^\"]*\">.*?</tr>").Select(m => m.Value).First(row => row.Contains(text, StringComparison.Ordinal));
}
