using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Nodes;
using Matcad.Config;
using Matcad.Data;
using Matcad.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Matcad.Tests;

/// <summary>
/// The start-up of the database never stops at what only helps (the switch to incremental auto-vacuum, the copy before the request log is
/// converted), the copy makes going back to an older image possible, and clearing or tidying the request log copes with a database that
/// did not get incremental auto-vacuum.
/// </summary>
public sealed class FixDataDatabaseTests
{
    private const string BackchannelLogout = "20261021165850_BackchannelLogout";

    /// <summary>A SQLite error for every statement that contains <paramref name="statement"/> (as a full disk would answer it).</summary>
    private sealed class Refuse(string statement) : DbCommandInterceptor
    {
        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            Check(command);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Check(command);
            return ValueTask.FromResult(result);
        }

        private void Check(DbCommand command)
        {
            if (command.CommandText.Contains(statement, StringComparison.Ordinal)) throw new SqliteException("SQLite Error 13: 'database or disk is full'.", 13);
        }
    }

    private sealed class ListLogger : ILogger
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Warnings.Add(formatter(state, exception));
        }
    }

    private static MatcadDbContext Refusing(TempDatabase database, string statement) =>
        new(new DbContextOptionsBuilder<MatcadDbContext>()
            .UseSqlite($"Data Source={database.FilePath};Pooling=False").AddInterceptors(new Refuse(statement)).Options);

    private static object? Scalar(string file, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={file};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static string CopyOf(TempDatabase database) => database.FilePath + DatabaseBootstrapper.PreLeanRequestLogSuffix;

    /// <summary>A database of the version before: the wide request log with one row, no incremental auto-vacuum.</summary>
    private static async Task<TempDatabase> DatabaseOfTheVersionBeforeAsync()
    {
        var database = new TempDatabase();
        await using (var db = database.CreateContext())
            await db.Database.MigrateAsync(BackchannelLogout);
        database.Execute("""
            INSERT INTO "RequestLog" ("Id", "Host", "Path", "Method", "Status", "RemoteIp", "DurationMs", "Timestamp", "CreateDate") VALUES
              (1, 'app.example.com', '/', 'GET', 200, '203.0.113.9', 1.5, '2026-01-02 10:00:00.1234567', '2026-01-02 10:00:00.1234567');
            """);
        return database;
    }

    // ---- the switch to incremental auto-vacuum ------------------------------------------------------

    [Fact]
    public async Task A_failed_switch_to_incremental_auto_vacuum_does_not_stop_the_start_and_is_tried_again_at_the_next()
    {
        using var database = new TempDatabase();
        await using (var db = database.CreateContext())
            await db.Database.MigrateAsync(); // the current schema, but a file without incremental auto-vacuum
        var log = new ListLogger();

        await using (var db = Refusing(database, "VACUUM;"))
            await DatabaseBootstrapper.InitializeAsync(db, log);

        Assert.Equal(0L, Scalar(database.FilePath, "PRAGMA auto_vacuum"));
        Assert.Contains(log.Warnings, w => w.Contains("could not be switched to incremental auto-vacuum") && w.Contains("next start"));

        await using (var db = database.CreateContext())
            await DatabaseBootstrapper.InitializeAsync(db, NullLogger.Instance);
        Assert.Equal(2L, Scalar(database.FilePath, "PRAGMA auto_vacuum"));
    }

    [Fact]
    public async Task Without_the_free_disk_space_for_it_the_switch_waits_for_a_later_start()
    {
        using var database = new TempDatabase();
        await using (var db = database.CreateContext())
            await db.Database.MigrateAsync();
        var log = new ListLogger();

        await using (var db = database.CreateContext())
            await DatabaseBootstrapper.InitializeAsync(db, log, _ => 0);

        Assert.Equal(0L, Scalar(database.FilePath, "PRAGMA auto_vacuum"));
        Assert.Contains(log.Warnings, w => w.Contains("not switched to incremental auto-vacuum yet") && w.Contains("0 MB are free"));

        // Space that cannot be told does not hold it back (the VACUUM itself is guarded).
        await using (var db = database.CreateContext())
            await DatabaseBootstrapper.InitializeAsync(db, NullLogger.Instance, _ => null);
        Assert.Equal(2L, Scalar(database.FilePath, "PRAGMA auto_vacuum"));
    }

    // ---- the copy before the request log is converted -----------------------------------------------

    [Fact]
    public async Task Before_the_request_log_is_converted_the_database_is_copied_for_going_back_to_an_older_version()
    {
        using var database = await DatabaseOfTheVersionBeforeAsync();
        var log = new ListLogger();

        await using (var db = database.CreateContext())
            await DatabaseBootstrapper.InitializeAsync(db, log);

        // The copy is the database as the older version knows it: the wide table with its row, LeanRequestLog not applied.
        var copy = CopyOf(database);
        Assert.True(File.Exists(copy));
        Assert.False(File.Exists(copy + ".part"));
        Assert.Equal("text", Scalar(copy, """SELECT typeof("Timestamp") FROM "RequestLog" """));
        Assert.Equal("2026-01-02 10:00:00.1234567", Scalar(copy, """SELECT "CreateDate" FROM "RequestLog" """));
        Assert.Equal(0L, Scalar(copy, """SELECT count(*) FROM "__EFMigrationsHistory" WHERE "MigrationId" LIKE '%LeanRequestLog'"""));
        Assert.Contains(log.Warnings, w => w.Contains(copy) && w.Contains("older Matcad image"));

        // The database itself is converted, and a later start makes no copy again.
        Assert.Equal("integer", Scalar(database.FilePath, """SELECT typeof("Timestamp") FROM "RequestLog" """));
        File.Delete(copy);
        await using (var db = database.CreateContext())
            await DatabaseBootstrapper.InitializeAsync(db, NullLogger.Instance);
        Assert.False(File.Exists(copy));
    }

    [Fact]
    public async Task A_new_database_gets_no_copy()
    {
        using var database = new TempDatabase();

        await using (var db = database.CreateContext())
            await DatabaseBootstrapper.InitializeAsync(db, NullLogger.Instance);

        Assert.False(File.Exists(CopyOf(database)));
    }

    [Fact]
    public async Task Without_the_free_disk_space_for_the_copy_the_conversion_runs_and_a_warning_says_how_to_go_back()
    {
        using var database = await DatabaseOfTheVersionBeforeAsync();
        var log = new ListLogger();

        await using (var db = database.CreateContext())
            await DatabaseBootstrapper.InitializeAsync(db, log, _ => 0);

        Assert.False(File.Exists(CopyOf(database)));
        Assert.Contains(log.Warnings, w => w.Contains("No copy of the database is made") && w.Contains("restore the data folder"));
        await using var check = database.CreateContext();
        Assert.Empty(await check.Database.GetPendingMigrationsAsync());
        Assert.Equal(1, await check.RequestLogs.CountAsync());
    }

    [Fact]
    public async Task A_copy_that_fails_does_not_stop_the_start_and_leaves_no_half_file()
    {
        using var database = await DatabaseOfTheVersionBeforeAsync();
        var log = new ListLogger();

        await using (var db = Refusing(database, "VACUUM INTO"))
            await DatabaseBootstrapper.InitializeAsync(db, log);

        Assert.False(File.Exists(CopyOf(database)));
        Assert.False(File.Exists(CopyOf(database) + ".part"));
        Assert.Contains(log.Warnings, w => w.Contains("No copy of the database could be made"));
        await using var check = database.CreateContext();
        Assert.Empty(await check.Database.GetPendingMigrationsAsync());
        Assert.Equal(2L, Scalar(database.FilePath, "PRAGMA auto_vacuum"));
    }

    [Fact]
    public async Task A_database_of_Matcad_0_5_is_copied_as_it_was_and_still_upgraded()
    {
        using var database = new TempDatabase();
        database.Execute("""
            CREATE TABLE "Users" ("Id" INTEGER NOT NULL CONSTRAINT "PK_Users" PRIMARY KEY AUTOINCREMENT, "Username" TEXT NOT NULL, "PasswordHash" TEXT NOT NULL,
                "Role" INTEGER NOT NULL, "CreateDate" TEXT NOT NULL, "CreateUserId" INTEGER NULL, "UpdateDate" TEXT NULL, "UpdateUserId" INTEGER NULL);
            CREATE TABLE "UserSessions" ("Id" INTEGER NOT NULL CONSTRAINT "PK_UserSessions" PRIMARY KEY AUTOINCREMENT, "Token" TEXT NOT NULL, "UserId" INTEGER NOT NULL,
                "ExpiryDate" TEXT NOT NULL, "CreateDate" TEXT NOT NULL, "CreateUserId" INTEGER NULL, "UpdateDate" TEXT NULL, "UpdateUserId" INTEGER NULL);
            CREATE TABLE "RequestLogs" ("Id" INTEGER NOT NULL CONSTRAINT "PK_RequestLogs" PRIMARY KEY AUTOINCREMENT, "Host" TEXT NOT NULL, "Path" TEXT NOT NULL,
                "Method" TEXT NOT NULL, "Status" INTEGER NOT NULL, "RemoteIp" TEXT NOT NULL, "DurationMs" REAL NOT NULL, "Timestamp" TEXT NOT NULL,
                "CreateDate" TEXT NOT NULL, "CreateUserId" INTEGER NULL, "UpdateDate" TEXT NULL, "UpdateUserId" INTEGER NULL);
            INSERT INTO "Users" (Id, Username, PasswordHash, Role, CreateDate) VALUES (1, 'admin', 'x', 1, '2026-01-01 00:00:00');
            INSERT INTO "RequestLogs" (Host, Path, Method, Status, RemoteIp, DurationMs, Timestamp, CreateDate)
              VALUES ('a.example.com', '/', 'GET', 200, '203.0.113.9', 1, '2026-01-02 10:00:00', '2026-01-02 10:00:00');
            """);

        await using (var db = database.CreateContext())
            await DatabaseBootstrapper.InitializeAsync(db, NullLogger.Instance);

        Assert.Equal(1L, Scalar(CopyOf(database), """SELECT count(*) FROM "RequestLogs" """));
        Assert.Equal("admin", Scalar(CopyOf(database), """SELECT "Username" FROM "Users" """));
        await using var check = database.CreateContext();
        Assert.Equal("admin", (await check.Users.SingleAsync()).Username);
        Assert.Equal(1, await check.RequestLogs.CountAsync());
        Assert.DoesNotContain(database.Schema(), s => s.Name.StartsWith("Legacy"));
    }

    // ---- clearing and tidying the request log --------------------------------------------------------

    private static void AddRequests(TempDatabase database, int count) => database.Execute($"""
        WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {count})
        INSERT INTO "RequestLog" ("Timestamp", "Host", "Method", "Path", "Status", "DurationMs", "RemoteIp")
        SELECT i, 'h' || (i % 7), 'GET', '/' || i, 200, 1, '10.0.0.1' FROM n;
        """);

    [Fact]
    public async Task Clearing_the_request_log_deletes_the_rows_when_the_VACUUM_fails()
    {
        using var database = new TempDatabase();
        await using (var db = database.CreateContext())
            await DatabaseBootstrapper.InitializeAsync(db, NullLogger.Instance);
        AddRequests(database, 5_000);

        await using var context = Refusing(database, "VACUUM;");
        Assert.Equal(5_000, await RequestLogMaintenance.ClearAsync(context));
        Assert.Equal(0, await context.RequestLogs.CountAsync());
    }

    [Fact]
    public async Task Clearing_the_request_log_finishes_a_switch_to_incremental_auto_vacuum_that_a_start_skipped()
    {
        using var database = new TempDatabase();
        await using (var db = database.CreateContext())
            await db.Database.MigrateAsync();
        AddRequests(database, 5_000);

        await using var context = database.CreateContext();
        Assert.Equal(5_000, await RequestLogMaintenance.ClearAsync(context));

        Assert.Equal(2L, Scalar(database.FilePath, "PRAGMA auto_vacuum"));
    }

    [Fact]
    public async Task Tidying_after_a_retention_run_copes_without_incremental_auto_vacuum()
    {
        using var database = new TempDatabase();
        await using (var db = database.CreateContext())
            await db.Database.MigrateAsync();
        AddRequests(database, 5_000);

        await using var context = database.CreateContext();
        Assert.Equal(4_000, await RequestLogMaintenance.DeleteAsync(context, r => r.Timestamp <= 4_000));
        await RequestLogMaintenance.TidyAsync(context);

        Assert.Equal(1_000, await context.RequestLogs.CountAsync());
        Assert.Equal(0L, Scalar(database.FilePath, "PRAGMA auto_vacuum"));
    }
}

/// <summary>The sign-in throttle keeps a tripped account counter whatever floods the store, and counts an IPv6 /64 as one client.</summary>
public sealed class FixDataThrottleTests
{
    private sealed class FakeTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static string Address(int i) => $"10.{i / 65536 % 256}.{i / 256 % 256}.{i % 256}";

    [Fact]
    public void A_flood_from_fresh_addresses_never_resets_a_tripped_account()
    {
        var time = new FakeTime();
        var tracker = new LoginAttemptTracker(time, capacity: 1000);
        for (var i = 0; i <= LoginAttemptTracker.MaxPerAccount; i++) tracker.Begin("portal3", "alice", "203.0.113." + i);
        Assert.Null(tracker.Begin("portal3", "alice", "203.0.113.200"));

        // Every refused attempt from a fresh address books two new counters: ten times the capacity of them.
        for (var i = 0; i < 5_000; i++)
        {
            time.Now = time.Now.AddMilliseconds(1);
            Assert.Null(tracker.Begin("portal3", "alice", Address(i)));
        }

        Assert.InRange(tracker.Count, 1, 1000);
        Assert.Null(tracker.Begin("portal3", "alice", "198.51.100.1"));
    }

    [Fact]
    public void With_only_counters_left_that_hold_someone_back_a_new_client_is_refused_and_none_of_them_is_dropped()
    {
        var time = new FakeTime();
        var tracker = new LoginAttemptTracker(time, capacity: 10);
        // Four clients run into their own limits on alice and trip her account: nine counters, all over their limits.
        for (var c = 1; c <= 4; c++)
            for (var i = 0; i <= LoginAttemptTracker.MaxPerClient; i++)
                tracker.Begin("admin", "alice", "203.0.113." + c);
        Assert.Equal(9, tracker.Count);

        Assert.Null(tracker.Begin("admin", "bob", "198.51.100.1"));   // would need three new counters
        Assert.Null(tracker.Begin("admin", "alice", "198.51.100.2")); // would need two
        Assert.Equal(9, tracker.Count);

        // Once the window has passed, the counters go and new clients get in again.
        time.Now = time.Now.AddMinutes(11);
        Assert.NotNull(tracker.Begin("admin", "bob", "198.51.100.1"));
    }

    [Fact]
    public void The_addresses_of_one_IPv6_64_network_are_one_client()
    {
        var tracker = new LoginAttemptTracker(new FakeTime());
        for (var i = 0; i < LoginAttemptTracker.MaxPerClient; i++)
            Assert.NotNull(tracker.Begin("admin", "user" + i, $"2001:db8:1:2::{i + 1:x}"));

        Assert.Null(tracker.Begin("admin", "someone", "2001:db8:1:2:ffff:ffff:ffff:fffe"));
        Assert.NotNull(tracker.Begin("admin", "someone", "2001:db8:1:3::1"));
    }

    [Theory]
    [InlineData("2001:db8:1:2:3:4:5:6", "2001:db8:1:2::/64")]
    [InlineData("2001:DB8:1:2::1", "2001:db8:1:2::/64")]
    [InlineData("::ffff:192.0.2.1", "192.0.2.1")]
    [InlineData("192.0.2.1", "192.0.2.1")]
    [InlineData("not an address", "not an address")]
    [InlineData(null, null)]
    public void A_client_is_counted_by_its_address_and_an_IPv6_one_by_its_64_network(string? address, string? expected) =>
        Assert.Equal(expected, LoginAttemptTracker.ClientOf(address));
}

/// <summary>While a Matcad authentication exists, no site behind Caddy gets its cookie - except Matcad itself, whose login portal reads it.</summary>
public sealed class FixDataCookieTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "matcad-tests-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ConfigStore _store;
    private readonly DockerRouteCache _docker = new();
    private readonly CaddyConfigGenerator _generator;

    public FixDataCookieTests()
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Matcad:ConfigDir"] = _folder }).Build();
        _store = new ConfigStore(cfg, NullLogger<ConfigStore>.Instance);
        _generator = new CaddyConfigGenerator(_store, new RouteProvider(_store, _docker, cfg), cfg);
    }

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { /* temp folder */ }
    }

    private static readonly string Strip = JsonSerializer.Serialize(CaddyConfigGenerator.AuthCookieStrip);

    private JsonNode Config() => JsonSerializer.SerializeToNode(_generator.Build())!;

    private long AddAuthentication(AuthType type)
    {
        var auth = new AuthenticationConfig { Name = type.ToString(), Type = type, Users = [new BasicAuthUser { Username = "u", PasswordHash = "x" }] };
        _store.UpsertAuthentication(auth, null);
        return auth.Id;
    }

    /// <summary>Every reverse_proxy below a node, with the address it dials.</summary>
    private static List<(string Dial, JsonNode Proxy)> Proxies(JsonNode? node)
    {
        var found = new List<(string, JsonNode)>();
        Walk(node);
        return found;

        void Walk(JsonNode? n)
        {
            switch (n)
            {
                case JsonObject o:
                    if (o["handler"]?.GetValue<string>() == "reverse_proxy")
                        found.Add((o["upstreams"]![0]!["dial"]!.GetValue<string>(), o));
                    foreach (var (_, child) in o) Walk(child);
                    break;
                case JsonArray a:
                    foreach (var child in a) Walk(child);
                    break;
            }
        }
    }

    private static string? CookieReplaceOf(JsonNode proxy) => proxy["headers"]?["request"]?["replace"]?["Cookie"]?.ToJsonString();

    [Fact]
    public void Every_proxy_to_a_site_removes_the_forward_auth_cookie_and_every_one_to_Matcad_keeps_it()
    {
        var matcad = AddAuthentication(AuthType.Matcad);
        var basic = AddAuthentication(AuthType.BasicAuth);
        _store.UpsertRoute(new RouteConfig { Host = "app.example.com", Upstream = "app:80", AuthenticationId = matcad, Enabled = true }, null);
        _store.UpsertRoute(new RouteConfig
        {
            Host = "open.example.com", Upstream = "open:80", Enabled = true, Locations = [new RouteLocation { Path = "/api", Upstream = "api:80" }]
        }, null);
        _store.UpsertRoute(new RouteConfig { Host = "basic.example.com", Upstream = "basic:80", AuthenticationId = basic, Enabled = true }, null);
        _store.UpsertRoute(new RouteConfig { ListenPort = 8150, Upstream = "portapp:80", Enabled = true }, null);
        _store.UpsertRoute(new RouteConfig
        {
            Name = "services", Host = "*.my.example.com", PassthroughUpstream = "matos-services:8443", Upstream = "http://matos-services:8081",
            PassthroughCatchAll = true, Enabled = true
        }, null);
        _docker.Set([new RouteConfig { Host = "docker.example.com", Upstream = "http://container:80", Enabled = true, Source = "docker" }]);

        var proxies = Proxies(Config());
        proxies.AddRange(Proxies(JsonSerializer.SerializeToNode(_generator.BuildCatchAllHttpRoute())));

        var sites = proxies.Where(p => p.Dial != "matcad:4433").ToList();
        Assert.Equal(
            ["api:80", "app:80", "basic:80", "container:80", "matos-services:8081", "matos-services:8081", "open:80", "portapp:80"],
            sites.Select(p => p.Dial).Order());
        Assert.All(sites, p => Assert.Equal(Strip, CookieReplaceOf(p.Proxy)));
        // The forward-auth check and the login pages of /auth/* go to Matcad: they need the cookie.
        var toMatcad = proxies.Where(p => p.Dial == "matcad:4433").ToList();
        Assert.Equal(2, toMatcad.Count);
        Assert.All(toMatcad, p => Assert.Null(CookieReplaceOf(p.Proxy)));
    }

    [Fact]
    public void The_system_route_and_a_route_to_Matcad_keep_the_cookie_for_the_login_portal()
    {
        AddAuthentication(AuthType.Matcad);
        var settings = _store.Settings.Clone();
        settings.MatcadHost = "matcad.example.com";
        _store.SaveSettings(settings);
        _store.UpsertRoute(new RouteConfig { Host = "login.example.com", Upstream = "http://matcad:4433", Enabled = true }, null);
        _store.UpsertRoute(new RouteConfig
        {
            Host = "site.example.com", Upstream = "site:80", Enabled = true, Locations = [new RouteLocation { Path = "/sso", Upstream = "matcad:4433" }]
        }, null);

        var proxies = Proxies(Config());

        Assert.Equal(3, proxies.Count(p => p.Dial == "matcad:4433"));
        Assert.All(proxies.Where(p => p.Dial == "matcad:4433"), p => Assert.Null(CookieReplaceOf(p.Proxy)));
        Assert.Equal(Strip, CookieReplaceOf(proxies.Single(p => p.Dial == "site:80").Proxy));
    }

    [Fact]
    public void Without_a_Matcad_authentication_no_proxy_changes_the_cookie()
    {
        AddAuthentication(AuthType.BasicAuth);
        _store.UpsertRoute(new RouteConfig { Host = "open.example.com", Upstream = "open:80", Enabled = true }, null);

        var proxy = Proxies(Config()).Single();

        Assert.Null(proxy.Proxy["headers"]);
    }
}
