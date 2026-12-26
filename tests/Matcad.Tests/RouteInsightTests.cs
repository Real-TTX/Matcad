using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Matcad.Config;
using Matcad.Controls;
using Matcad.Data;
using Matcad.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Matcad.Tests;

/// <summary>Which answers say something about the target of a host, which route they belong to, and who answers for a route that is gone.</summary>
public sealed class RouteInsightRulesTests
{
    private static RouteConfig Route(string host, string? upstream = "a:80", string? redirect = null, bool enabled = true, long id = 0) =>
        new() { Id = id, Host = host, Wildcard = host.StartsWith("*."), Upstream = redirect == null ? upstream : null, FallbackUrl = redirect, Enabled = enabled };

    [Fact]
    public void The_last_answer_of_a_host_ignores_refusals_and_the_way_to_https()
    {
        var recent = new RecentTraffic();
        recent.Record("down.example.com", 1000, 502);
        recent.Record("down.example.com", 2000, 403, Refusals.Country);
        recent.Record("down.example.com", 3000, 308);
        recent.Record("back.example.com", 1000, 504);
        recent.Record("back.example.com", 2000, 200);
        recent.Record("late.example.com", 2000, 200);
        recent.Record("late.example.com", 1000, 502); // an older line that is read later

        var answers = recent.LastAnswers(0);
        Assert.Equal((1000, 502), answers["down.example.com"]);
        Assert.Equal((2000, 200), answers["back.example.com"]);
        Assert.Equal((2000, 200), answers["late.example.com"]);
        Assert.DoesNotContain("down.example.com", recent.LastAnswers(1500).Keys);
        Assert.Equal(3000, recent.LastAccess["down.example.com"]);
        // Every host with an error, the latest first, whether it is back or not.
        Assert.Equal(["back.example.com", "down.example.com", "late.example.com"], recent.UpstreamErrors(0).Select(e => e.Host).Order());
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1000).UtcDateTime, recent.UpstreamErrors(0)[0].At);
        Assert.Empty(recent.UpstreamErrors(1001));
    }

    [Fact]
    public void A_failure_belongs_to_the_route_that_serves_the_host_and_ends_with_its_next_save()
    {
        var at = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var app = Route("app.example.com");
        var wildcard = Route("*.example.com");
        var saved = Route("saved.example.com");
        saved.UpdateDate = at.AddMinutes(1);
        var off = Route("off.example.org", enabled: false);

        var byRoute = TargetFailures.ByRoute([app, wildcard, saved, off],
        [
            new("app.example.com", at, 502), new("foo.example.com", at.AddMinutes(-5), 502), new("bar.example.com:8443", at, 504),
            new("saved.example.com", at, 502), new("off.example.org", at, 502), new("a.b.example.com", at, 502),
        ]);

        Assert.Equal("app.example.com", byRoute[app].Host);
        Assert.Equal("bar.example.com:8443", byRoute[wildcard].Host);
        Assert.Equal(2, byRoute.Count);
    }

    /// <summary>What must not mark a route: the answer of another host of it that came later, one of a route that is gone, the login in front, a redirect.</summary>
    [Fact]
    public void Only_the_newest_answer_of_the_route_itself_decides()
    {
        var at = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var wildcard = Route("*.example.com");
        var redirect = Route("*.example.net", redirect: "https://home.example.com");
        var off = Route("off.example.com", enabled: false);
        off.UpdateDate = at.AddMinutes(1);
        var login = Route("login.example.org");
        login.AuthenticationId = 7;
        RouteConfig[] routes = [wildcard, redirect, off, login];
        bool Fails(RouteConfig route, params TargetAnswer[] answers) =>
            TargetFailures.ByRoute(routes, answers, new Dictionary<string, DateTime> { ["gone.example.com"] = at.AddMinutes(1) }).ContainsKey(route);

        Assert.True(Fails(wildcard, new TargetAnswer("a.example.com", at, 502), new("b.example.com", at.AddMinutes(-1), 200)));
        Assert.False(Fails(wildcard, new TargetAnswer("a.example.com", at, 502), new("b.example.com", at.AddMinutes(1), 200)));
        Assert.False(Fails(wildcard, new TargetAnswer("off.example.com", at, 502)));
        Assert.True(Fails(wildcard, new TargetAnswer("off.example.com", at.AddMinutes(2), 502))); // now it is the wildcard that answers
        Assert.False(Fails(wildcard, new TargetAnswer("gone.example.com", at, 502)));
        Assert.True(Fails(wildcard, new TargetAnswer("gone.example.com", at.AddMinutes(2), 502)));
        Assert.False(Fails(redirect, new TargetAnswer("x.example.net", at, 504)));
        Assert.True(Fails(login, new TargetAnswer("login.example.org", at, 502), new("login.example.org", at.AddMinutes(1), 302, MaybeLogin: true)));
        Assert.False(Fails(login, new TargetAnswer("login.example.org", at, 502), new("login.example.org", at.AddMinutes(1), 200)));
    }

    [Theory]
    [InlineData(302, "/", true)]
    [InlineData(401, "/x", true)]
    [InlineData(200, "/auth/login", true)]
    [InlineData(200, "/authors", false)]
    [InlineData(502, "/", false)]
    public void What_a_login_could_have_answered_says_nothing_about_the_target_behind_it(int status, string path, bool login)
    {
        var recent = new RecentTraffic();
        recent.Record("a.example.com", 1000, status, null, path);

        Assert.Equal(status, recent.LastAnswers(0)["a.example.com"].Status);
        Assert.Equal(login, !recent.LastAnswers(0, behindLogin: true).ContainsKey("a.example.com"));
    }

    [Fact]
    public void The_reason_of_a_failure_is_no_more_than_what_is_known()
    {
        var route = Route("app.example.com");
        var health = new RouteHealth([new UpstreamHealth("a:80", false, null, "unknown host")], DateTimeOffset.Now);
        var refused = new TargetFailure("app.example.com", DateTime.UtcNow, 502);

        Assert.Equal("The target does not answer.", RouteUi.FailureText(route, refused, null));
        Assert.Equal("The target did not answer in time.", RouteUi.FailureText(route, refused with { Status = 504 }, null));
        Assert.Equal("The target does not answer: unknown host.", RouteUi.FailureText(route, refused, health));
        Assert.Equal("foo.example.com: the target does not answer.", RouteUi.FailureText(Route("*.example.com"), refused with { Host = "foo.example.com" }, null));
    }

    [Fact]
    public void A_route_that_is_gone_is_answered_by_the_wildcard_then_the_zone_then_the_catch_all()
    {
        var home = Route("home.example.com");
        home.AuthenticationId = 3;
        var wildcard = Route("*.example.com");
        var zone = new RouteConfig { Host = "*.example.com", PassthroughUpstream = "b:443" };
        var inner = new RouteConfig { Host = "*.in.example.com", PassthroughUpstream = "b:443" };
        var everything = new RouteConfig { Host = "*.my.example", PassthroughUpstream = "c:443", PassthroughCatchAll = true };

        Assert.Same(wildcard, RouteAfter.AnsweredBy(home, [home, wildcard, everything]));
        Assert.Equal("*.example.com answers instead, without a login", RouteAfter.AnswerText(home, [home, wildcard]));
        wildcard.Enabled = false;
        Assert.Same(everything, RouteAfter.AnsweredBy(home, [home, wildcard, everything]));
        Assert.Same(zone, RouteAfter.AnsweredBy(home, [home, zone, everything]));
        Assert.Same(inner, RouteAfter.AnsweredBy(Route("a.b.in.example.com"), [zone, inner, everything]));
        Assert.Null(RouteAfter.AnsweredBy(home, [home, wildcard]));
        Assert.Null(RouteAfter.AnsweredBy(Route("*.example.org"), [Route("any.example.org")])); // one name of many is not who takes them all
        Assert.Equal("Matcad's own page answers instead", RouteAfter.AnswerText(home, [new RouteConfig { Host = home.Host, Enabled = true, Upstream = "a:1", Source = "system" }]));
        Assert.Equal("Docker container web answers instead, without a login", RouteAfter.AnswerText(home, [new RouteConfig { Host = home.Host, Enabled = true, Upstream = "a:1", Source = "docker", SourceDetail = "web" }]));
        Assert.Null(RouteAfter.AnswerText(home, [home]));
        // A wildcard takes one level only, and a port binding has no host.
        wildcard.Enabled = true;
        Assert.Null(RouteAfter.AnsweredBy(Route("a.b.example.com"), [wildcard]));
        Assert.Null(RouteAfter.AnsweredBy(new RouteConfig { ListenPort = 8101, Upstream = "a:80" }, [wildcard, everything]));
    }

    [Fact]
    public void What_redirects_to_a_route_is_named()
    {
        var www = Route("www.example.org", id: 1);
        var apex = Route("example.org", redirect: "https://www.example.org/start", id: 2);
        var wildcard = Route("*.example.org", redirect: "https://www.example.org", id: 3);
        var path = Route("app.example.org", id: 4);
        path.Locations = [new RouteLocation { Path = "/old", RedirectUrl = "https://WWW.example.org/new" }];
        var off = Route("off.example.org", redirect: "https://www.example.org", enabled: false, id: 5);
        List<RouteConfig> all = [www, apex, wildcard, path, off];

        var names = RouteAfter.PointingTo(www, all, new MatcadSettings { UnknownHost = "redirect", UnknownHostRedirect = "https://www.example.org" });

        Assert.Equal(["*.example.org", "app.example.org", "example.org", "every host without a route"], names);
        Assert.Equal("*.example.org, app.example.org and 2 more redirect to it", RouteAfter.PointingText(names));
        Assert.Equal("example.org redirects to it", RouteAfter.PointingText(["example.org"]));
        Assert.Equal("a.example and b.example still redirect to it", RouteAfter.PointingText(["a.example", "b.example"], still: true));
        Assert.Equal("Every host without a route redirects to it", RouteAfter.PointingText(["every host without a route"]));
        Assert.Null(RouteAfter.PointingText([]));
        Assert.Empty(RouteAfter.PointingTo(apex, all, new MatcadSettings()));
    }

    [Fact]
    public void A_list_marks_a_country_rule_only_where_it_differs_from_the_default()
    {
        RegionPolicy Allow(params string[] codes) => new() { Mode = RegionModes.Allow, Countries = [.. codes] };
        var settings = new MatcadSettings { DefaultRegion = Allow("AT", "DE") };
        RouteConfig With(RegionPolicy? region) { var r = Route("a.example.com"); r.Region = region; return r; }

        Assert.Null(RouteUi.OwnRegion(With(null), settings));
        Assert.Null(RouteUi.OwnRegion(With(Allow("DE", "AT")), settings)); // the same rule again
        Assert.Equal("Only DE", RouteUi.CountryTag(RouteUi.OwnRegion(With(Allow("DE")), settings)!));
        Assert.Equal(RegionModes.Off, RouteUi.OwnRegion(With(new RegionPolicy { Mode = RegionModes.Off }), settings)!.Mode);
        Assert.Null(RouteUi.OwnRegion(With(new RegionPolicy { Mode = RegionModes.Off }), new MatcadSettings())); // nothing to switch off
        Assert.Equal("Austria, Germany", RouteUi.CountryNames(Allow("DE", "AT")));
        Assert.Null(RouteUi.CountryNames(Allow("ZZ")));
    }
}

/// <summary>The test of the route editor against real sockets on this machine.</summary>
public sealed class RouteTesterTests
{
    private sealed class PlainClients : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new HttpClientHandler { AllowAutoRedirect = false });
    }

    /// <summary>A tiny web server that answers every connection with <paramref name="status"/> and keeps the head of the request.</summary>
    internal sealed class Answering : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        public List<string> Requests { get; } = [];
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public Answering(string status)
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    try
                    {
                        using var client = await _listener.AcceptTcpClientAsync();
                        var buffer = new byte[4096];
                        var read = await client.GetStream().ReadAsync(buffer);
                        if (read == 0) continue;
                        lock (Requests) Requests.Add(Encoding.ASCII.GetString(buffer, 0, read));
                        await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nLocation: http://127.0.0.1:1/\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
                    }
                    catch (ObjectDisposedException) { return; }
                    catch (SocketException) { return; }
                    catch (IOException) { /* the client went away */ }
                }
            });
        }

        public void Dispose() => _listener.Dispose();
    }

    private static readonly IReadOnlySet<int> AdminPorts = CaddyAdminAddress.Ports(null);

    private static Task<IReadOnlyList<RouteCheck>> Run(RouteTest test, IReadOnlySet<int>? ports = null) =>
        new RouteTester(new UpstreamProbe(new PlainClients())).RunAsync(test, ports ?? AdminPorts, CancellationToken.None);

    private static int ClosedPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    [Fact]
    public async Task Every_target_is_asked_once_with_the_host_of_the_route_and_no_redirect_is_followed()
    {
        using var ok = new Answering("302 Found");
        using var broken = new Answering("500 Oops");
        var closed = ClosedPort();

        var checks = await Run(new RouteTest("localhost", [$"http://127.0.0.1:{ok.Port}", $"127.0.0.1:{broken.Port}", $"127.0.0.1:{closed}", $"http://127.0.0.1:{ok.Port}"]));

        Assert.Equal(new RouteCheck(RouteCheckResult.Ok, $"http://127.0.0.1:{ok.Port} answered 302."), checks[0]);
        Assert.Equal(new RouteCheck(RouteCheckResult.Warning, $"127.0.0.1:{broken.Port} answered 500."), checks[1]);
        Assert.Equal(new RouteCheck(RouteCheckResult.Failed, $"127.0.0.1:{closed}: unreachable."), checks[2]);
        Assert.StartsWith("localhost points to ", checks[3].Text);
        Assert.Equal(4, checks.Count);
        Assert.Contains("Host: localhost\r\n", Assert.Single(ok.Requests));
    }

    [Fact]
    public async Task The_Host_header_of_the_route_is_sent()
    {
        using var ok = new Answering("200 OK");
        await Run(new RouteTest(null, [$"127.0.0.1:{ok.Port}"], UpstreamHost: "inner.example"));
        // The target of a path never gets the Host header of the route, as Caddy does it.
        using var path = new Answering("200 OK");
        await Run(new RouteTest("localhost", [], UpstreamHost: "inner.example", PathTargets: [$"127.0.0.1:{path.Port}"]));
        Assert.DoesNotContain("inner.example", string.Concat(path.Requests));
        Assert.Contains("localhost", string.Concat(path.Requests));
        Assert.Contains("Host: inner.example\r\n", Assert.Single(ok.Requests));
    }

    [Fact]
    public async Task The_admin_port_and_what_is_no_address_are_refused_without_a_connection()
    {
        using var admin = new Answering("200 OK");
        var ports = new HashSet<int> { admin.Port };

        var checks = await Run(new RouteTest(null, [$"http://127.0.0.1:{admin.Port}/config", "ftp://a:21"], TlsUpstream: $"127.0.0.1:{admin.Port}"), ports);
        var path = await Run(new RouteTest(null, [], TlsUpstream: "https://a"), ports);

        Assert.All(checks.Concat(path), c => Assert.Equal(RouteCheckResult.Failed, c.Result));
        Assert.Contains("is Caddy's admin API", checks[0].Text);
        Assert.Contains("is Caddy's admin API", checks[1].Text);
        Assert.Contains("must look like", checks[2].Text);
        Assert.Empty(admin.Requests);
    }

    [Fact]
    public async Task A_passthrough_target_only_gets_a_connection_and_a_name_without_DNS_is_a_warning()
    {
        using var tls = new Answering("200 OK");
        var checks = await Run(new RouteTest(null, [], TlsUpstream: $"127.0.0.1:{tls.Port}"));
        Assert.Equal(new RouteCheck(RouteCheckResult.Ok, $"127.0.0.1:{tls.Port} takes connections."), Assert.Single(checks));
        Assert.Equal(RouteCheckResult.Failed, Assert.Single(await Run(new RouteTest(null, [], TlsUpstream: $"127.0.0.1:{ClosedPort()}"))).Result);

        var name = Assert.Single(await Run(new RouteTest("no-such-name.invalid", [])));
        Assert.Equal(RouteCheckResult.Warning, name.Result);
        Assert.Empty(await Run(new RouteTest("10.0.0.1", []))); // an address needs no DNS
        Assert.Empty(await Run(new RouteTest("not a host", [])));
        Assert.Empty(await Run(new RouteTest(string.Join('.', Enumerable.Repeat("abcdefghi", 30)), []))); // longer than a name can be
    }
}

/// <summary>The routes list and the route page with what the log, the certificates and the other routes say about a route.</summary>
public sealed class RouteInsightPageTests
{
    private static string RowOf(QuietFactory site, string html, string host)
    {
        var id = site.Store.Routes.Single(r => r.Host == host).Id;
        return Regex.Matches(html, "(?s)<tr class=\"mat-group__item[^\"]*\">.*?</tr>").Select(m => m.Value).Single(row => row.Contains($"/Routes/Edit?id={id}\"", StringComparison.Ordinal));
    }

    private static string Text(string html) => WebUtility.HtmlDecode(Regex.Replace(Regex.Replace(html, "<[^>]+>", " "), @"\s+", " ")).Trim();

    private static async Task LogAsync(QuietFactory site, params (string Host, int Status, double MinutesAgo, string? Refusal)[] requests)
    {
        using var scope = site.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MatcadDbContext>();
        foreach (var (host, status, ago, refusal) in requests)
            db.RequestLogs.Add(new RequestLog
            {
                Host = host, Path = "/", Method = "GET", Status = status, RemoteIp = "203.0.113.9", Refusal = refusal,
                Timestamp = DateTimeOffset.UtcNow.AddMinutes(-ago).ToUnixTimeMilliseconds()
            });
        await db.SaveChangesAsync();
    }

    /// <summary>A route saved an hour ago: what the log says since then is about it.</summary>
    private static RouteConfig Add(QuietFactory site, string host, Action<RouteConfig>? set = null)
    {
        var route = new RouteConfig { Host = host, Name = host, Wildcard = host.StartsWith("*."), Upstream = "a:80", Enabled = true };
        set?.Invoke(route);
        site.Store.UpsertRoute(route, null);
        route.CreateDate = DateTime.UtcNow.AddHours(-2);
        return route;
    }

    [Fact]
    public async Task A_route_whose_target_does_not_answer_is_not_active()
    {
        using var site = new QuietFactory();
        var down = Add(site, "down.example.net");
        Add(site, "back.example.net");
        Add(site, "*.example.org", r => r.ProviderId = 1);
        Add(site, "refused.example.net");
        await LogAsync(site, ("down.example.net", 502, 3, null), ("down.example.net", 403, 1, Refusals.Country), ("down.example.net", 308, 1, null),
            ("back.example.net", 502, 3, null), ("back.example.net", 200, 1, null), ("foo.example.org", 504, 2, null), ("refused.example.net", 502, 90, null));
        var admin = await site.SignedInAsync("insight-admin", UserRole.Admin);

        var (_, list) = await admin.GetAsync("/Routes");
        var (_, failing) = await admin.GetAsync("/Routes?status=failing");
        var (_, page) = await admin.GetAsync($"/Routes/Edit?id={down.Id}");

        var row = RowOf(site, list, "down.example.net");
        Assert.Contains("href=\"/Statistics?host=down.example.net&amp;status=502,504&amp;range=24h\">Answers 502</a>", row);
        Assert.Contains("The target does not answer.", row);
        Assert.Contains("foo.example.org: the target did not answer in time.", RowOf(site, list, "*.example.org"));
        Assert.Contains("Active", RowOf(site, list, "back.example.net"));
        Assert.Contains("Active", RowOf(site, list, "refused.example.net")); // more than an hour ago
        Assert.Contains("2 of 4 routes", failing);
        Assert.Contains("This route answers 502.", page);
        Assert.Contains("<span>Show the requests</span>", page);

        // One good answer clears it, also when only the ingest has seen it.
        site.Services.GetRequiredService<RecentTraffic>().Record("down.example.net", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 200);
        Assert.Contains("Active", RowOf(site, (await admin.GetAsync("/Routes")).Body, "down.example.net"));
        // With both logs off nothing is claimed.
        site.Services.GetRequiredService<RecentTraffic>().Record("down.example.net", DateTimeOffset.UtcNow.AddSeconds(1).ToUnixTimeMilliseconds(), 502);
        Assert.Contains("Answers 502", (await admin.GetAsync("/Routes")).Body.Split("<table")[1]);
        var settings = site.Store.Settings.Clone();
        settings.RequestLogEnabled = settings.LiveLogEnabled = false;
        site.Store.SaveSettings(settings);
        Assert.DoesNotContain("Answers 502", (await admin.GetAsync("/Routes")).Body.Split("<table")[1]);
    }

    [Fact]
    public async Task A_certificate_nobody_has_checked_yet_is_pending_once_there_was_a_check()
    {
        using var site = new QuietFactory();
        Add(site, "old.example.net");
        var admin = await site.SignedInAsync("pending-admin", UserRole.Admin);
        Assert.DoesNotContain(">Pending</a>", (await admin.GetAsync("/Routes")).Body); // nothing is known of any certificate after a start

        site.MonitorSaw([new CertificateCheck("old.example.net", DateTimeOffset.Now.AddDays(60), null)], DateTimeOffset.Now);
        Add(site, "new.example.net");

        var (_, list) = await admin.GetAsync("/Routes");
        Assert.Contains("<a class=\"mat-pill\" href=\"/Certificates?q=new.example.net\"", RowOf(site, list, "new.example.net"));
        Assert.DoesNotContain("Pending", RowOf(site, list, "old.example.net"));
    }

    [Fact]
    public async Task The_list_says_the_default_country_rule_once_and_marks_the_other_routes()
    {
        using var site = new QuietFactory();
        var settings = site.Store.Settings.Clone();
        settings.DefaultRegion = new RegionPolicy { Mode = RegionModes.Allow, Countries = ["AT", "DE"] };
        site.Store.SaveSettings(settings);
        Add(site, "same.example.net");
        Add(site, "own.example.net", r => r.Region = new RegionPolicy { Mode = RegionModes.Block, Countries = ["CN"] });
        Add(site, "free.example.net", r => r.Region = new RegionPolicy { Mode = RegionModes.Off });
        var admin = await site.SignedInAsync("region-list-admin", UserRole.Admin);
        var user = await site.SignedInAsync("region-list-user", UserRole.User);

        var (_, list) = await admin.GetAsync("/Routes");
        var (_, listUser) = await user.GetAsync("/Routes");

        Assert.Contains("<a href=\"/Settings?tab=region\" title=\"Austria, Germany\">Default country rule: only AT, DE</a>", list);
        Assert.Contains(">No GeoIP database</span>", list); // the warning stays in sight
        Assert.Contains("<span title=\"Austria, Germany\">Default country rule: only AT, DE</span>", listUser);
        Assert.DoesNotContain("(default)", list);
        Assert.Contains("needs the GeoIP database, which is not loaded", RowOf(site, list, "same.example.net"));
        Assert.DoesNotContain("Only AT, DE", RowOf(site, list, "same.example.net"));
        Assert.Contains("All but CN: no GeoIP database", RowOf(site, list, "own.example.net"));
        Assert.Contains("No country rule", RowOf(site, list, "free.example.net"));
    }

    [Fact]
    public async Task The_login_stands_at_the_name_and_the_routes_without_one_can_be_listed()
    {
        using var site = new QuietFactory();
        site.Store.UpsertAuthentication(new AuthenticationConfig { Name = "Family", Type = AuthType.BasicAuth, Users = [new() { Username = "kim", PasswordHash = "x" }] }, null);
        var family = site.Store.Authentications.Single().Id;
        Add(site, "home.example.net", r => r.AuthenticationId = family);
        Add(site, "open.example.net");
        Add(site, "off.example.net", r => r.Enabled = false);
        Add(site, "away.example.net", r => { r.Upstream = null; r.FallbackUrl = "https://open.example.net"; });
        Add(site, "*.zone.example.net", r => { r.Wildcard = false; r.PassthroughUpstream = "b:443"; });
        var user = await site.SignedInAsync("login-user", UserRole.User);

        var (_, list) = await user.GetAsync("/Routes");
        var (_, open) = await user.GetAsync("/Routes?guard=open");

        Assert.Matches("(?s)<td data-label=\"Host\">.*?<span class=\"mat-tag mc-route__login\">.*?Family</span>.*?</td>", RowOf(site, list, "home.example.net"));
        Assert.DoesNotContain("mc-route__login", RowOf(site, list, "open.example.net"));
        Assert.Contains("1 of 5 routes", open);
        Assert.Contains("open.example.net", RowOf(site, open, "open.example.net"));
        Assert.Contains("Protection: No login", open);
    }

    [Fact]
    public async Task A_wildcard_leads_to_the_requests_of_its_names()
    {
        using var site = new QuietFactory();
        var wildcard = Add(site, "*.example.net", r => r.ProviderId = 1);
        var zone = Add(site, "*.zone.example.org", r => { r.Wildcard = false; r.PassthroughUpstream = "b:443"; });
        var user = await site.SignedInAsync("wildcard-user", UserRole.User);

        var (_, list) = await user.GetAsync("/Routes");

        Assert.Contains("href=\"/Statistics?host=%2A.example.net\"", RowOf(site, list, "*.example.net"));
        Assert.DoesNotContain("data-tip=\"Open\"", RowOf(site, list, "*.example.net"));
        Assert.DoesNotContain("/Statistics?host=", RowOf(site, list, "*.zone.example.org"));
        Assert.Contains("href=\"/Statistics?host=%2A.example.net\"", (await user.GetAsync($"/Routes/Edit?id={wildcard.Id}")).Body);
        var (_, page) = await user.GetAsync($"/Routes/Edit?id={zone.Id}");
        Assert.DoesNotContain("/Statistics?host=", page);
        Assert.DoesNotContain("<span>Changes</span>", page); // the audit log is an administrator's
    }

    [Theory]
    [InlineData("App.Example.org:8443", "app.example.org", "single")]
    [InlineData("*.example.org", "*.example.org", "wildcard")]
    [InlineData("not a host", "", "single")]
    [InlineData("\"><script>", "", "single")]
    public async Task A_link_can_name_the_host_of_a_new_route(string asked, string host, string type)
    {
        using var site = new QuietFactory();
        var user = await site.SignedInAsync("prefill-user", UserRole.User);

        var (_, page) = await user.GetAsync("/Routes/Edit?host=" + Uri.EscapeDataString(asked));

        Assert.Equal(host, Regex.Match(Regex.Match(page, "<input[^>]*id=\"Host\"[^>]*>").Value, "value=\"([^\"]*)\"").Groups[1].Value);
        Assert.Matches($"<input(?=[^>]*id=\"route-type-{type}\")(?=[^>]*checked)", page);
    }

    [Fact]
    public async Task A_link_for_a_host_that_has_its_route_leads_there()
    {
        using var site = new QuietFactory();
        var known = Add(site, "known.example.org");
        var user = await site.SignedInAsync("known-user", UserRole.User);

        var (response, _) = await user.GetAsync("/Routes/Edit?host=known.example.org");

        Assert.Equal($"/Routes/Edit?id={known.Id}", response.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task The_route_page_counts_what_its_rules_refused_in_the_last_week()
    {
        using var site = new QuietFactory();
        var busy = Add(site, "busy.example.org");
        var quiet = Add(site, "quiet.example.org");
        await LogAsync(site, ("busy.example.org", 403, 5, Refusals.Country), ("busy.example.org", 403, 60 * 24 * 6, Refusals.Address),
            ("busy.example.org", 403, 60 * 24 * 8, Refusals.Country), ("busy.example.org", 403, 5, null), ("other.example.org", 403, 5, Refusals.Country));
        var user = await site.SignedInAsync("blocked-user", UserRole.User);

        var (_, page) = await user.GetAsync($"/Routes/Edit?id={busy.Id}");

        Assert.Matches("(?s)id=\"route-access-title\">Access</h2>\\s*<a class=\"mc-route__blocked\" href=\"/Blocked\\?host=busy.example.org&amp;range=7d\">2 blocked in the last 7 days</a>", page);
        Assert.DoesNotContain("blocked in the last", (await user.GetAsync($"/Routes/Edit?id={quiet.Id}")).Body);
    }

    [Fact]
    public async Task Who_answers_after_a_route_is_said_before_and_after()
    {
        using var site = new QuietFactory();
        var provider = new ProviderConfig { Name = "dns", Type = "netcup", Credentials = new() { ["api_key"] = "k" } };
        site.Store.UpsertProvider(provider, null);
        site.Store.UpsertAuthentication(new AuthenticationConfig { Name = "Family", Type = AuthType.BasicAuth, Users = [new() { Username = "kim", PasswordHash = "x" }] }, null);
        Add(site, "*.example.org", r => r.ProviderId = provider.Id);
        Add(site, "example.org", r => { r.Upstream = null; r.FallbackUrl = "https://www.example.org"; });
        var www = Add(site, "www.example.org", r => r.AuthenticationId = site.Store.Authentications.Single().Id);
        Add(site, "off.example.org", r => r.Enabled = false);
        var lonely = Add(site, "lonely.example.net");
        var user = await site.SignedInAsync("after-user", UserRole.User);

        var (_, page) = await user.GetAsync($"/Routes/Edit?id={www.Id}");
        Assert.Contains("<small>Off: *.example.org answers instead, without a login.</small>", page);
        Assert.Contains("data-confirm=\"Delete the route www.example.org? *.example.org answers instead, without a login. example.org redirects to it. This cannot be undone.\"", page);
        var (_, alone) = await user.GetAsync($"/Routes/Edit?id={lonely.Id}");
        Assert.Contains("<small>Off: Caddy does not serve the host; the route stays saved.</small>", alone);
        Assert.Contains("data-confirm=\"Delete the route lonely.example.net? This cannot be undone.\"", alone);
        Assert.Contains("answers</span>", RowOf(site, (await user.GetAsync("/Routes")).Body, "off.example.org"));

        Dictionary<string, string> Form(string host) => new()
        {
            ["Host"] = host, ["RouteType"] = "single", ["Target"] = "proxy", ["Upstream"] = "a:80", ["Enabled"] = "true", ["LogRequests"] = "true",
        };
        Assert.Equal(HttpStatusCode.Redirect, (await user.PostFormAsync($"/Routes/Edit?id={www.Id}", $"/Routes/Edit?id={www.Id}", Form("new.example.net"))).StatusCode);
        Assert.Contains("www.example.org is not a route any more: *.example.org answers instead, without a login. example.org still redirects to it.", Text((await user.GetAsync("/Routes")).Body));
        await user.PostFormAsync($"/Routes/Edit?id={lonely.Id}", $"/Routes/Edit?id={lonely.Id}", Form("moved.example.net"));
        Assert.Contains("lonely.example.net is no longer served.", Text((await user.GetAsync("/Routes")).Body));
        await user.PostFormAsync($"/Routes/Edit?id={lonely.Id}", $"/Routes/Edit?id={lonely.Id}", Form("moved.example.net"));
        Assert.DoesNotContain("no longer served", (await user.GetAsync("/Routes")).Body);
    }

    /// <summary>What no address can be is a failed line of the result, never an error page.</summary>
    [Theory]
    [InlineData("ghost:99999", "", "must look like")]
    [InlineData("a..b:80", "", "not a valid address")]
    [InlineData("127.0.0.1:1", "app:abc", "Host header to the upstream is not valid")]
    [InlineData("127.0.0.1:1", "app:99999", "Host header to the upstream is not valid")]
    public async Task The_test_refuses_what_is_no_address(string upstream, string upstreamHost, string expected)
    {
        using var site = new QuietFactory();
        var user = await site.SignedInAsync("test-user", UserRole.User);

        var response = await user.PostFormAsync("/Routes/Edit", "/Routes/Edit?handler=Test", new()
            { ["Host"] = "10.0.0.1", ["RouteType"] = "single", ["Target"] = "proxy", ["Upstream"] = upstream, ["UpstreamHost"] = upstreamHost });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(expected, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task After_a_test_save_saves_and_a_test_asks_no_more_targets_than_a_route_can_have()
    {
        using var site = new QuietFactory();
        var route = Add(site, "saved.example.org", r => r.UpstreamHeaders = [new HeaderPair { Name = "X-Secret", Value = "stored-secret-value" }]);
        var user = await site.SignedInAsync("test-user", UserRole.User);
        var url = $"/Routes/Edit?id={route.Id}";
        Dictionary<string, string> Form(string upstream) => new()
        {
            ["Host"] = "saved.example.org", ["RouteType"] = "single", ["Target"] = "proxy", ["Upstream"] = upstream, ["Enabled"] = "true", ["LogRequests"] = "true",
            ["HeaderNames"] = "X-Secret", ["HeaderValues"] = "typed-secret-value",
        };

        var tested = await (await user.PostFormAsync(url, $"/Routes/Edit?handler=Test&id={route.Id}", Form("127.0.0.1:1"))).Content.ReadAsStringAsync();
        var save = Regex.Match(tested, "<button type=\"submit\" class=\"mat-btn mat-btn--primary\" formaction=\"([^\"]+)\"").Groups[1].Value;
        var saved = await user.PostFormAsync(url, save, Form("127.0.0.1:2"));

        Assert.Equal(url, save);
        Assert.Contains("Type the new header values again before you save.", tested); // without the script the page has lost them
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        Assert.Equal("127.0.0.1:2", site.Store.Routes.Single().Upstream);

        var many = Form("127.0.0.1:1");
        many["ExtraUpstreamsText"] = string.Join('\n', Enumerable.Range(2, 40).Select(p => $"127.0.0.1:{p}"));
        var refused = await (await user.PostFormAsync(url, $"/Routes/Edit?handler=Test&id={route.Id}", many)).Content.ReadAsStringAsync();
        Assert.Contains("Upstreams: at most 10.", refused);
        Assert.DoesNotContain("<li>127.0.0.1:1", refused);
    }

    [Fact]
    public async Task The_test_shows_its_result_keeps_the_form_and_saves_nothing()
    {
        using var site = new QuietFactory();
        using var target = new RouteTesterTests.Answering("200 OK");
        var route = Add(site, "tested.example.org", r => r.UpstreamHeaders = [new HeaderPair { Name = "X-Secret", Value = "stored-secret-value" }]);
        var user = await site.SignedInAsync("test-user", UserRole.User);
        var url = $"/Routes/Edit?id={route.Id}";

        var response = await user.PostFormAsync(url, $"/Routes/Edit?handler=Test&id={route.Id}", new()
        {
            ["Host"] = "10.0.0.1", ["RouteType"] = "single", ["Target"] = "proxy", ["Upstream"] = $"http://127.0.0.1:{target.Port}", ["Enabled"] = "true",
            ["HeaderNames"] = "X-Secret", ["HeaderValues"] = "typed-secret-value", ["LocationPaths"] = "/admin", ["LocationKinds"] = "proxy", ["LocationTargets"] = "caddy:2019",
        });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Matches("(?s)mat-alert--danger mat-anchor\" role=\"status\" id=\"route-test\".*?The test failed\\.", body);
        Assert.Contains($"<li>http://127.0.0.1:{target.Port} answered 200.</li>", body);
        Assert.Contains("is Caddy&#x27;s admin API.", body);
        Assert.Contains($"value=\"http://127.0.0.1:{target.Port}\"", body);
        Assert.Contains("value=\"caddy:2019\"", body);
        Assert.DoesNotContain("secret-value", body);
        Assert.DoesNotContain("secret-value", string.Concat(target.Requests));
        Assert.Equal("a:80", site.Store.Routes.Single().Upstream);

        var empty = await user.PostFormAsync("/Routes/Edit", "/Routes/Edit?handler=Test", new() { ["Host"] = "", ["RouteType"] = "single", ["Target"] = "proxy" });
        Assert.Contains("Enter a host or a target first.", await empty.Content.ReadAsStringAsync());
        Assert.Single(site.Store.Routes);
    }
}
