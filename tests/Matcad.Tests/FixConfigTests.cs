using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Matcad.Config;
using Matcad.Data;
using Matcad.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Matcad.Tests;

/// <summary>
/// The fixes of the review of 2026-11 around the config files and the GeoIP updater, without the running app: a failed sequences.json no longer stops
/// the pushes, the download of the database has a time limit over its body, a config change that needs the database starts its download, and the
/// certificates are checked after a change of the plan.
/// </summary>
public sealed class FixConfigTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "matcad-tests-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { /* temp folder */ }
    }

    private IConfiguration Config(params (string Key, string Value)[] more)
    {
        var values = new Dictionary<string, string?>
        {
            ["Matcad:ConfigDir"] = Path.Combine(_folder, "config"),
            ["Matcad:CaddyLogDir"] = Path.Combine(_folder, "caddy-logs"),
            ["Matcad:Caddy:AdminUrl"] = "http://caddy.test:2019",
        };
        foreach (var (key, value) in more) values[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static ConfigStore Store(IConfiguration cfg) => new(cfg, NullLogger<ConfigStore>.Instance);

    private static CaddyService Caddy(ConfigStore store, IConfiguration cfg, HttpMessageHandler handler, GeoIpDatabase? geo = null)
    {
        var routes = new RouteProvider(store, new DockerRouteCache(), cfg);
        return new CaddyService(new Factory(handler), new CaddyConfigGenerator(store, routes, cfg, geo), store, cfg, NullLogger<CaddyService>.Instance, geo);
    }

    private static ProxyMonitor Monitor(ConfigStore store, IConfiguration cfg, CaddyService caddy) =>
        new(caddy, new RouteProvider(store, new DockerRouteCache(), cfg), store, cfg, NullLogger<ProxyMonitor>.Instance);

    private static async Task WaitUntil(Func<bool> condition, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "Timed out waiting: " + what);
            await Task.Delay(50);
        }
    }

    // ---- contracts/sequences-json-blocks-everything ------------------------------------------------

    [Fact]
    public async Task A_broken_sequences_file_refuses_new_items_but_the_routes_still_reach_Caddy()
    {
        var cfg = Config();
        var first = Store(cfg);
        first.UpsertRoute(new RouteConfig { Host = "a.example.com", Upstream = "a:80", Enabled = true }, null);
        var sequences = Path.Combine(_folder, "config", ConfigStore.SequencesFile);
        File.WriteAllText(sequences, ""); // what a power cut left of it
        var store = Store(cfg);
        var caddy = new Recording();

        var (ok, error) = await Caddy(store, cfg, caddy).ApplyAsync();

        Assert.True(ok, error);
        Assert.Equal(1, caddy.Loads);
        // Health and the administrators still learn of it, with what it means.
        var failure = Assert.Single(store.Failures);
        Assert.Equal(ConfigStore.SequencesFile, failure.File);
        Assert.Contains("existing routes still reach Caddy", store.FailureSummary());
        Assert.Null(store.ConfigFailureSummary());
        // New ids could repeat deleted ones: a new item is refused, a change of an existing one is not.
        Assert.Throws<ConfigFileFailedException>(() => store.UpsertRoute(new RouteConfig { Host = "new.example.com", Upstream = "n:80" }, null));
        var existing = store.Routes.Single();
        store.UpsertRoute(new RouteConfig { Id = existing.Id, Host = existing.Host, Upstream = "b:80", Enabled = true }, null);
        Assert.Equal("b:80", store.Routes.Single().Upstream);
        Assert.Equal("", File.ReadAllText(sequences));

        // A restarted Caddy (bootstrap config) gets the config again.
        var restarted = new Recording { Bootstrap = true };
        await Monitor(store, cfg, Caddy(store, cfg, restarted)).WatchCaddyAsync(CancellationToken.None);
        Assert.Equal(1, restarted.Loads);
    }

    [Fact]
    public async Task A_broken_routes_file_still_holds_every_push_back()
    {
        var cfg = Config();
        Directory.CreateDirectory(Path.Combine(_folder, "config"));
        File.WriteAllText(Path.Combine(_folder, "config", ConfigStore.RoutesFile), """[ { "Host": "a.example.com" }, ]""");
        var store = Store(cfg);
        var caddy = new Recording { Bootstrap = true };

        var (ok, error, failure) = await Caddy(store, cfg, caddy).ApplyAsync();
        await Monitor(store, cfg, Caddy(store, cfg, caddy)).WatchCaddyAsync(CancellationToken.None);

        Assert.False(ok);
        Assert.Contains("routes.json could not be read", error);
        Assert.Equal(CaddyApplyFailure.Other, failure); // neither unreachable nor refused: nothing was sent
        Assert.Contains("routes.json could not be read", store.ConfigFailureSummary());
        Assert.Equal(0, caddy.Loads);
    }

    // ---- backend/geoip-download-body-no-timeout --------------------------------------------------------

    [Fact]
    public async Task A_download_whose_body_stalls_is_stopped_at_the_limit_and_the_next_check_runs()
    {
        await using var server = new StallingServer();
        var cfg = Config(("Matcad:GeoIpUrl", $"http://127.0.0.1:{server.Port}/country-{GeoIpUpdateService.MonthPlaceholder}.mmdb.gz"));
        var store = Store(cfg);
        var time = new FixedTime(new DateTimeOffset(2026, 12, 1, 3, 0, 0, TimeSpan.Zero));
        var geo = new GeoIpDatabase(cfg, store, new RouteProvider(store, new DockerRouteCache(), cfg), NullLogger<GeoIpDatabase>.Instance, time);
        var settings = store.Settings.Clone();
        settings.DefaultRegion = new RegionPolicy { Mode = RegionModes.Allow, Countries = ["DE"] };
        store.SaveSettings(settings);
        // A real HttpClient as in Program.cs: its Timeout ends at the headers, which do arrive.
        using var handler = new SocketsHttpHandler();
        var updater = new GeoIpUpdateService(geo, store, new Factory(handler, TimeSpan.FromMinutes(2)), Caddy(store, cfg, new Recording(), geo), cfg,
            NullLogger<GeoIpUpdateService>.Instance, time) { DownloadTimeout = TimeSpan.FromSeconds(2) };

        var (ok, message) = await updater.RunAsync(force: false, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(ok);
        Assert.Contains("did not finish within 2 seconds", message);
        Assert.Equal(message, geo.Status.LastError);
        Assert.Null(geo.FilePath);
        // The check let go of its lock: "Update now" runs (and is stopped the same way) instead of waiting forever.
        (ok, message) = await updater.UpdateNowAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(ok);
        Assert.Contains("did not finish within", message);
        Assert.Equal(2, server.Accepted);
        Assert.Empty(Directory.GetFiles(geo.Folder)); // no temporary file left
    }

    // ---- backend/restore-does-not-fetch-geoip (the updater half) -------------------------------------

    [Fact]
    public async Task A_change_of_the_config_that_needs_the_database_starts_the_download_at_once()
    {
        var cfg = Config(("Matcad:GeoIpUrl", "http://geoip.test/country-" + GeoIpUpdateService.MonthPlaceholder + ".mmdb.gz"));
        var store = Store(cfg);
        var geo = new GeoIpDatabase(cfg, store, new RouteProvider(store, new DockerRouteCache(), cfg), NullLogger<GeoIpDatabase>.Instance);
        var downloads = new ServeAll();
        using var updater = new GeoIpUpdateService(geo, store, new Factory(downloads), Caddy(store, cfg, new Recording(), geo), cfg,
            NullLogger<GeoIpUpdateService>.Instance, TimeProvider.System);
        await updater.StartAsync(CancellationToken.None);
        try
        {
            await Task.Delay(300); // the check of the start is over: nothing needed the database
            store.UpsertRoute(new RouteConfig { Host = "plain.example.com", Upstream = "a:80", Enabled = true }, null);
            await Task.Delay(300);
            Assert.Equal(0, downloads.Asked); // a change that does not need it fetches nothing

            // A route with a country rule that came in by the API or a restored backup, not through the route page (which asks itself).
            store.UpsertRoute(new RouteConfig { Host = "geo.example.com", Upstream = "a:80", Enabled = true,
                Region = new RegionPolicy { Mode = RegionModes.Allow, Countries = ["DE"] } }, null);

            await WaitUntil(() => geo.FilePath != null, "the GeoIP database after the change");
            Assert.True(downloads.Asked > 0);
        }
        finally
        {
            await updater.StopAsync(CancellationToken.None);
        }
    }

    // ---- ui/cert-checked-but-not (the monitor half) --------------------------------------------------

    [Fact]
    public async Task New_certificates_are_checked_once_the_plan_has_settled_and_the_results_are_known_per_certificate()
    {
        await using var tls = new ClosingServer();
        var cfg = Config(("Matcad:Caddy:TlsAddress", $"127.0.0.1:{tls.Port}"));
        var store = Store(cfg);
        store.UpsertProvider(new ProviderConfig { Name = "dns", Type = "netcup" }, null);
        var provider = store.Providers.Single().Id;
        store.UpsertRoute(new RouteConfig { Host = "a.example.com", Upstream = "a:80", Enabled = true }, null);
        var monitor = Monitor(store, cfg, Caddy(store, cfg, new Recording()));
        var routes = new RouteProvider(store, new DockerRouteCache(), cfg);
        IReadOnlyList<ProbeTarget> Targets() => ProxyMonitor.ProbeTargets(routes.All(), store.Providers);

        Assert.Equal(["a.example.com"], monitor.UncheckedCertificateHosts(["a.example.com"])); // no check yet
        await monitor.CheckCertificatesAsync(CancellationToken.None);
        Assert.Equal("No TLS answer", monitor.CheckOf("a.example.com")!.Error);
        Assert.Empty(monitor.UncheckedCertificateHosts());
        var start = DateTimeOffset.Now;
        Assert.False(monitor.NewCertificatesDue(Targets(), start)); // nothing new

        // Routes come in (a wildcard whose apex is the name the check asks for, and a host of its own).
        store.UpsertRoute(new RouteConfig { Host = "*.apps.example.com", Wildcard = true, ProviderId = provider, Enabled = true }, null);
        store.UpsertRoute(new RouteConfig { Host = "apps.example.com", Upstream = "w:80", Enabled = true }, null);
        store.UpsertRoute(new RouteConfig { Host = "x.apps.example.com", Upstream = "x:80", Enabled = true }, null);
        store.UpsertRoute(new RouteConfig { Host = "b.example.com", Upstream = "b:80", Enabled = true }, null);
        var changed = start.AddSeconds(5);
        Assert.Equal(["*.apps.example.com", "b.example.com"], monitor.UncheckedCertificateHosts(["*.apps.example.com", "a.example.com", "b.example.com"]));
        Assert.False(monitor.NewCertificatesDue(Targets(), changed));
        Assert.False(monitor.NewCertificatesDue(Targets(), changed + ProxyMonitor.SettleTime - TimeSpan.FromSeconds(1))); // Caddy fetches them meanwhile
        Assert.True(monitor.NewCertificatesDue(Targets(), changed + ProxyMonitor.SettleTime));
        Assert.False(monitor.NewCertificatesDue(Targets(), changed + ProxyMonitor.SettleTime + TimeSpan.FromSeconds(10))); // once per plan

        await monitor.CheckCertificatesAsync(CancellationToken.None);

        Assert.Empty(monitor.UncheckedCertificateHosts(["*.apps.example.com", "a.example.com", "b.example.com"]));
        Assert.Empty(monitor.UncheckedCertificateHosts());
        Assert.Equal("apps.example.com", monitor.CheckOf("*.apps.example.com")!.Host); // the apex was asked for, the wildcard has its result
        Assert.NotNull(monitor.CheckOf("*.apps.example.com, apps.example.com")); // the Subjects of the plan work too
        Assert.Null(monitor.CheckOf("c.example.com"));

        // A route removed: nothing new to check.
        store.DeleteRoute(store.Routes.Single(r => r.Host == "b.example.com").Id);
        var removed = changed.AddMinutes(2);
        Assert.False(monitor.NewCertificatesDue(Targets(), removed));
        Assert.False(monitor.NewCertificatesDue(Targets(), removed + ProxyMonitor.SettleTime));

        // A covered host that gets a certificate of its own (the wildcard route went) is new, although its name was asked for before.
        store.DeleteRoute(store.Routes.Single(r => r.Host == "*.apps.example.com").Id);
        var unwrapped = removed.AddMinutes(1);
        Assert.Contains("apps.example.com", monitor.UncheckedCertificateHosts());
        Assert.False(monitor.NewCertificatesDue(Targets(), unwrapped));
        Assert.True(monitor.NewCertificatesDue(Targets(), unwrapped + ProxyMonitor.SettleTime));
    }

    private sealed class Factory(HttpMessageHandler handler, TimeSpan? timeout = null) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            var client = new HttpClient(handler, disposeHandler: false);
            if (timeout is { } t) client.Timeout = t;
            return client;
        }
    }

    /// <summary>Caddy's admin API: takes every config (counted); <see cref="Bootstrap"/> = it runs the bootstrap config of its image.</summary>
    private sealed class Recording : HttpMessageHandler
    {
        private int _loads;
        public bool Bootstrap { get; init; }
        public int Loads => Volatile.Read(ref _loads);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/load") Interlocked.Increment(ref _loads);
            else if (Bootstrap) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[\":443\"]") });
        }
    }

    /// <summary>A download server that has the gzipped test database at every address.</summary>
    private sealed class ServeAll : HttpMessageHandler
    {
        private int _asked;
        public int Asked => Volatile.Read(ref _asked);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _asked);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(TestMmdb.Gzip(TestMmdb.Countries())) });
        }
    }

    /// <summary>A real HTTP server whose answer stops after the headers and the first bytes of the body, with the connection left open
    /// (a NAT or firewall that dropped the flow without a word).</summary>
    private sealed class StallingServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly List<TcpClient> _open = new();
        private readonly Task _loop;
        private int _accepted;

        public StallingServer()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(ServeAsync);
        }

        public int Port { get; }
        public int Accepted => Volatile.Read(ref _accepted);

        private async Task ServeAsync()
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    Interlocked.Increment(ref _accepted);
                    lock (_open) _open.Add(client);
                    var stream = client.GetStream();
                    var head = new StringBuilder();
                    var buffer = new byte[4096];
                    while (!head.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        var read = await stream.ReadAsync(buffer, _stop.Token);
                        if (read == 0) break;
                        head.Append(Encoding.ASCII.GetString(buffer, 0, read));
                    }
                    await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: 2000000\r\n\r\n"u8.ToArray(), _stop.Token);
                    await stream.WriteAsync(new byte[100], _stop.Token);
                    await stream.FlushAsync(_stop.Token);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException or IOException)
            {
                // stopped
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            lock (_open) foreach (var client in _open) client.Dispose();
            await _loop;
            _stop.Dispose();
        }
    }

    /// <summary>A TLS port that closes every connection at once: each certificate is checked fast, as "No TLS answer".</summary>
    private sealed class ClosingServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        public ClosingServer()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(async () =>
            {
                try
                {
                    while (true) (await _listener.AcceptTcpClientAsync(_stop.Token)).Dispose();
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
                {
                    // stopped
                }
            });
        }

        public int Port { get; }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _loop;
            _stop.Dispose();
        }
    }
}

/// <summary>The same fixes through the running app: the status of a refused change under <c>/api</c>, an unbind while routes.json is unreadable,
/// and a restored backup that needs the GeoIP database.</summary>
public sealed class FixConfigAppTests(BrokenConfigFactory broken) : IClassFixture<BrokenConfigFactory>
{
    // ---- contracts/unbind-404-on-broken-routes, contracts/api-503-ambiguity --------------------------

    [Fact]
    public async Task An_unbind_while_routes_json_is_unreadable_is_refused_not_answered_as_gone()
    {
        var api = broken.CreateClient();
        api.DefaultRequestHeaders.Add("X-Api-Key", MatcadFactory.ApiKey);

        var response = await api.DeleteAsync("/api/bindings/web.route/matdrive?managedBy=matos");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode); // not 404 "no such binding": the route may still be in the file
        Assert.Contains("routes.json could not be read", await response.Content.ReadAsStringAsync());
        Assert.Equal(BrokenConfigFactory.BrokenRoutes, File.ReadAllText(Path.Combine(broken.ConfigDir, ConfigStore.RoutesFile)));

        // The engine API answers a refused change the same way; 503 stays "no API key" for its clients.
        var delete = await api.DeleteAsync("/api/v1/routes/1");
        Assert.Equal(HttpStatusCode.Conflict, delete.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await api.GetAsync("/api/v1/status")).StatusCode);
    }

    // ---- backend/restore-does-not-fetch-geoip (the page half) ----------------------------------------

    [Fact]
    public async Task A_restored_backup_that_needs_the_GeoIP_database_starts_its_download_and_says_so()
    {
        using var site = new RegionFactory(); // its download server answers 404: the database stays missing, the warning stays
        var store = site.Services.GetRequiredService<ConfigStore>();
        var auth = site.Services.CreateScope().ServiceProvider.GetRequiredService<AuthService>();
        await auth.CreateUser("restore-geo", null, "restore-geo-password", UserRole.Admin, null);
        var settings = store.Settings.Clone();
        settings.SetupCompleted = true;
        store.SaveSettings(settings);
        var browser = new Browser(site);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.LoginAsync("restore-geo", "restore-geo-password")).StatusCode);
        var (_, backup) = await browser.GetAsync("/Settings?handler=Export");
        var node = JsonNode.Parse(backup)!;
        node["Settings"]!["DefaultRegion"] = JsonNode.Parse("""{ "Mode": "allow", "Countries": ["DE"], "AllowPrivate": true }""");
        node["Users"] = new JsonArray(); // the accounts stay as they are (and this session with them)

        var (_, page) = await browser.GetAsync("/Settings?tab=backup");
        var token = Regex.Match(page, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        var response = await browser.Client.PostAsync("/Settings?handler=Restore", new MultipartFormDataContent
        {
            { new StringContent(token), "__RequestVerificationToken" },
            { new ByteArrayContent(Encoding.UTF8.GetBytes(node.ToJsonString())), "BackupFile", "backup.json" },
        });

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(["DE"], store.Settings.DefaultRegion!.Countries);
        var (_, after) = await browser.GetAsync(response.Headers.Location!.OriginalString);
        Assert.Contains("The restored config needs the GeoIP database", after);
        var until = DateTime.UtcNow.AddSeconds(20);
        while (Volatile.Read(ref site.Downloads.Asked) == 0)
        {
            Assert.True(DateTime.UtcNow < until, "no GeoIP download was started after the restore");
            await Task.Delay(50);
        }
    }
}
