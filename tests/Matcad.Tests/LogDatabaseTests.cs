using Matcad.Data;
using Matcad.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Matcad.Tests;

/// <summary>The lean request log: the migration that converts the old rows, the settings of each connection, the incremental auto-vacuum.</summary>
public sealed class LogDatabaseTests
{
    private const string BackchannelLogout = "20261021165850_BackchannelLogout";

    private static long Ms(int year, int month, int day, int hour, int minute, int second, int millisecond = 0) =>
        new DateTimeOffset(year, month, day, hour, minute, second, millisecond, TimeSpan.Zero).ToUnixTimeMilliseconds();

    private static object? Scalar(TempDatabase database, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={database.FilePath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    [Fact]
    public async Task The_rows_of_the_old_request_log_are_converted_exactly()
    {
        using var database = new TempDatabase();
        await using (var db = database.CreateContext())
            await db.Database.MigrateAsync(BackchannelLogout);
        // As EF wrote them before: the time as TEXT with seven decimals, audit columns, the whole URI.
        database.Execute("""
            INSERT INTO "RequestLog" ("Id", "Host", "Path", "Method", "Status", "RemoteIp", "DurationMs", "Timestamp", "CreateDate") VALUES
              (1, 'App.Example.COM', '/reset?token=abc&x=1', 'GET', 200, '203.0.113.9', 1.25, '2026-01-02 10:00:00.1234567', '2026-01-02 10:00:01'),
              (2, 'b.example.com', '/plain', 'POST', 502, '2001:db8::1', 30000, '2026-03-29 01:30:00', '2026-03-29 01:30:00'),
              (3, 'c.example.com', '/', 'GET', 404, '198.51.100.1', 0, 'not a time', '2026-03-29 01:30:00');
            """);

        await using (var db = database.CreateContext())
            await DatabaseBootstrapper.InitializeAsync(db, NullLogger.Instance);

        await using var check = database.CreateContext();
        var rows = await check.RequestLogs.OrderBy(r => r.Id).ToListAsync();
        Assert.Equal([1L, 2L], rows.Select(r => r.Id)); // a time that cannot be read is dropped
        Assert.Equal(Ms(2026, 1, 2, 10, 0, 0, 123), rows[0].Timestamp);
        Assert.Equal(Ms(2026, 3, 29, 1, 30, 0), rows[1].Timestamp);
        Assert.Equal("app.example.com", rows[0].Host);
        Assert.Equal("/reset", rows[0].Path);
        Assert.Equal("/plain", rows[1].Path);
        Assert.Equal(("GET", 200, "203.0.113.9", 1.25), (rows[0].Method, rows[0].Status, rows[0].RemoteIp, rows[0].DurationMs));
        Assert.Equal(("2001:db8::1", 30000.0), (rows[1].RemoteIp, rows[1].DurationMs));
        Assert.All(rows, r => Assert.Null(r.Country));
        // Stored as integers, not as text that only looks like a number.
        Assert.Equal("integer", Scalar(database, """SELECT typeof("Timestamp") FROM "RequestLog" WHERE "Id" = 1"""));

        var schema = database.Schema();
        var table = schema.Single(s => s.Name == "RequestLog").Sql;
        Assert.DoesNotContain("CreateDate", table);
        Assert.Contains("\"Timestamp\" INTEGER NOT NULL", table);
        Assert.Contains(schema, s => s.Name == "IxRequestLogTimestampStatus");
        Assert.Contains(schema, s => s.Name == "IxRequestLogHostTimestamp");
        Assert.DoesNotContain(schema, s => s.Name is "IxRequestLogTimestamp" or "RequestLogLean");
        Assert.Empty(await check.Database.GetPendingMigrationsAsync());

        // New rows get the next Id (the row cap relies on it).
        check.RequestLogs.Add(new RequestLog { Host = "d.example.com", Path = "/", Method = "GET", Timestamp = Ms(2026, 4, 1, 0, 0, 0) });
        await check.SaveChangesAsync();
        Assert.Equal(3, await check.RequestLogs.MaxAsync(r => r.Id));
    }

    [Fact]
    public async Task The_migration_can_be_undone()
    {
        using var database = new TempDatabase();
        await using (var db = database.CreateContext())
            await DatabaseBootstrapper.InitializeAsync(db, NullLogger.Instance);
        database.Execute($"""
            INSERT INTO "RequestLog" ("Timestamp", "Host", "Method", "Path", "Status", "DurationMs", "RemoteIp", "Country")
            VALUES ({Ms(2026, 1, 2, 10, 0, 0, 123)}, 'a.example.com', 'GET', '/x', 200, 1.5, '203.0.113.9', 'DE');
            """);

        await using (var db = database.CreateContext())
            await db.Database.MigrateAsync(BackchannelLogout);

        Assert.Equal("2026-01-02 10:00:00.123", Scalar(database, """SELECT "Timestamp" FROM "RequestLog" """));
        Assert.Equal("2026-01-02 10:00:00.123", Scalar(database, """SELECT "CreateDate" FROM "RequestLog" """));
        Assert.Contains(database.Schema(), s => s.Name == "IxRequestLogTimestamp");

        // And forward again.
        await using (var db = database.CreateContext())
            await db.Database.MigrateAsync();
        Assert.Equal(Ms(2026, 1, 2, 10, 0, 0, 123), Scalar(database, """SELECT "Timestamp" FROM "RequestLog" """));
    }

    [Fact]
    public async Task The_database_uses_incremental_auto_vacuum_and_each_connection_its_settings()
    {
        using var database = new TempDatabase();
        // A file of an older version: no auto-vacuum yet.
        await using (var db = database.CreateContext())
            await db.Database.MigrateAsync(BackchannelLogout);
        Assert.Equal(0L, Scalar(database, "PRAGMA auto_vacuum"));

        await using (var db = database.CreateContext())
            await DatabaseBootstrapper.InitializeAsync(db, NullLogger.Instance);
        Assert.Equal(2L, Scalar(database, "PRAGMA auto_vacuum"));

        var options = new DbContextOptionsBuilder<MatcadDbContext>()
            .UseSqlite($"Data Source={database.FilePath};Pooling=False").AddInterceptors(new SqlitePragmas()).Options;
        await using var context = new MatcadDbContext(options);
        await context.Database.OpenConnectionAsync();
        var connection = context.Database.GetDbConnection();
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA synchronous";
        Assert.Equal(1L, await command.ExecuteScalarAsync()); // NORMAL
        command.CommandText = "PRAGMA journal_size_limit";
        Assert.Equal(67108864L, await command.ExecuteScalarAsync());
        command.CommandText = "PRAGMA journal_mode";
        Assert.Equal("wal", await command.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Deleting_in_batches_removes_exactly_what_matches_and_clearing_shrinks_the_file()
    {
        using var database = new TempDatabase();
        await using (var db = database.CreateContext())
            await DatabaseBootstrapper.InitializeAsync(db, NullLogger.Instance);
        // 45 000 rows, the first 30 000 older: more than one batch.
        database.Execute("""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 45000)
            INSERT INTO "RequestLog" ("Timestamp", "Host", "Method", "Path", "Status", "DurationMs", "RemoteIp")
            SELECT CASE WHEN i <= 30000 THEN 1000 ELSE 5000 END, 'h' || (i % 7), 'GET', '/' || i, 200, 1, '10.0.0.1' FROM n;
            """);

        await using var context = database.CreateContext();
        Assert.Equal(30_000, await RequestLogMaintenance.DeleteAsync(context, r => r.Timestamp < 2000));
        Assert.Equal(15_000, await context.RequestLogs.CountAsync());
        Assert.Equal(15_000, await context.RequestLogs.CountAsync(r => r.Timestamp == 5000));
        await RequestLogMaintenance.TidyAsync(context);

        var before = new FileInfo(database.FilePath).Length;
        Assert.Equal(15_000, await RequestLogMaintenance.ClearAsync(context));
        Assert.Equal(0, await context.RequestLogs.CountAsync());
        Assert.True(new FileInfo(database.FilePath).Length < before);
    }
}
