using Matcad.Data;
using Matcad.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Matcad.Tests;

/// <summary>The numbers of the dashboard and the statistics from the lean request log (integer times, one pass for the totals).</summary>
public sealed class LogQueryTests : IDisposable
{
    private readonly TempDatabase _database = new();
    private readonly MatcadDbContext _db;
    private readonly long _now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public LogQueryTests()
    {
        using (var db = _database.CreateContext())
            DatabaseBootstrapper.InitializeAsync(db, NullLogger.Instance).GetAwaiter().GetResult();
        _db = _database.CreateContext();
    }

    public void Dispose()
    {
        _db.Dispose();
        _database.Dispose();
    }

    private void Add(string host, int status, long agoMs, double durationMs = 10, string ip = "10.0.0.1", string path = "/", string? country = null) =>
        _db.RequestLogs.Add(new RequestLog
        {
            Host = host, Status = status, Timestamp = _now - agoMs, DurationMs = durationMs, RemoteIp = ip, Path = path, Method = "GET", Country = country
        });

    private const long Minute = 60_000, Hour = 3_600_000, Day = 86_400_000;

    [Fact]
    public async Task The_dashboard_counts_the_last_day_and_finds_the_last_access_of_each_route()
    {
        Add("a.example.com", 200, 5 * Minute);
        Add("a.example.com", 404, 2 * Hour);
        Add("b.example.com", 503, 3 * Hour);
        Add("c.example.com", 200, 2 * Day); // only in the total
        Add("x.wild.example.com", 200, 1 * Minute);
        Add("y.wild.example.com:8443", 200, 30 * 1000); // the port the visitor sent does not count
        Add("deep.x.wild.example.com", 200, 1000); // two labels below: not the wildcard's (Caddy matches one)
        Add("own.wild.example.com", 200, 500); // has a route of its own
        await _db.SaveChangesAsync();
        var recent = new RecentTraffic();
        recent.Record("c.example.com", _now - 10 * 1000, 200); // seen by the ingest since the start, e.g. with the history off

        var traffic = await new RequestLogQueries(_db, recent).DashboardAsync(
            ["a.example.com", "c.example.com", "*.wild.example.com", "own.wild.example.com", "none.example.com"]);

        Assert.Equal(8, traffic.Total);
        Assert.Equal(7, traffic.Last24h);
        Assert.Equal(1, traffic.ClientErrors24h);
        Assert.Equal(1, traffic.ServerErrors24h);
        DateTime At(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;
        Assert.Equal(At(_now - 5 * Minute), traffic.LastAccessByHost["a.example.com"]);
        Assert.Equal(At(_now - 10 * 1000), traffic.LastAccessByHost["c.example.com"]);
        Assert.Equal(At(_now - 30 * 1000), traffic.LastAccessByHost["*.wild.example.com"]);
        Assert.Equal(At(_now - 500), traffic.LastAccessByHost["own.wild.example.com"]);
        Assert.False(traffic.LastAccessByHost.ContainsKey("none.example.com"));
        Assert.Equal(DateTimeKind.Utc, traffic.LastAccessByHost["a.example.com"].Kind);
    }

    [Fact]
    public async Task The_statistics_come_in_one_pass_without_websockets_in_the_average()
    {
        Add("a.example.com", 200, 1 * Minute, durationMs: 10, ip: "10.0.0.1", path: "/x", country: "DE");
        Add("a.example.com", 302, 2 * Minute, durationMs: 30, ip: "10.0.0.2", path: "/x", country: "DE");
        Add("b.example.com", 404, 3 * Minute, durationMs: 20, ip: "10.0.0.2", path: "/y", country: "FR");
        Add("b.example.com", 500, 4 * Minute, durationMs: 40, ip: "10.0.0.3", path: "/z");
        Add("b.example.com", 101, 5 * Minute, durationMs: 3_600_000, ip: "10.0.0.3", path: "/ws"); // a WebSocket, logged when it closed
        Add("old.example.com", 200, 3 * Day);
        await _db.SaveChangesAsync();
        var queries = new RequestLogQueries(_db);

        var stats = await queries.StatisticsAsync(new TrafficFilter("24h", null, null, null, null));

        Assert.Equal(5, stats.Total);
        Assert.Equal((1, 1, 1, 1), (stats.C2xx, stats.C3xx, stats.C4xx, stats.C5xx));
        Assert.Equal(25, stats.AvgDurationMs, precision: 6);
        Assert.Equal(2, stats.DistinctHosts);
        Assert.Equal(3, stats.DistinctClients);
        Assert.Equal(["DE", "FR"], stats.TopCountries.Select(c => c.Key));
        Assert.Equal(2, stats.TopCountries[0].Value);
        Assert.Equal("b.example.com", stats.TopHosts[0].Key);
        Assert.Equal(["a.example.com", "b.example.com", "old.example.com"], stats.Hosts);
        Assert.Equal(5, stats.Recent.Count);
        Assert.Equal("DE", stats.Recent[0].Country);

        // Hours over the last day: each bar starts at its UTC hour, the requests sit in the right one.
        Assert.Equal("hour", stats.SeriesUnit);
        Assert.Equal(5, stats.Series.Sum(b => b.Count));
        Assert.All(stats.Series, b => Assert.Equal(DateTimeKind.Utc, b.At.Kind));
        Assert.All(stats.Series, b => Assert.Equal(0, b.At.Minute));
        var last = stats.Series[^1];
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(_now / Hour * Hour).UtcDateTime, last.At);
    }

    [Fact]
    public async Task The_statistics_filter_by_country_host_and_status_and_the_series_follows_the_range()
    {
        Add("a.example.com", 200, 1 * Minute, country: "DE");
        Add("A.example.com".ToLowerInvariant(), 404, 2 * Minute, country: "FR");
        Add("b.example.com", 200, 3 * Minute, country: "DE");
        Add("b.example.com", 200, 10 * Day, country: "DE");
        await _db.SaveChangesAsync();
        var queries = new RequestLogQueries(_db);

        Assert.Equal(2, (await queries.StatisticsAsync(new TrafficFilter("24h", null, null, null, null, Country: "de"))).Total);
        Assert.Equal(2, (await queries.StatisticsAsync(new TrafficFilter("24h", "A.Example.com", null, null, null))).Total);
        Assert.Equal(1, (await queries.StatisticsAsync(new TrafficFilter("24h", null, "4", null, null))).Total);

        var hour = await queries.StatisticsAsync(new TrafficFilter("1h", null, null, null, null));
        Assert.Equal("minute", hour.SeriesUnit);
        Assert.Equal(3, hour.Total);

        var all = await queries.StatisticsAsync(new TrafficFilter("all", null, null, null, null));
        Assert.Equal("day", all.SeriesUnit);
        Assert.Equal(4, all.Series.Sum(b => b.Count));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds((_now - 10 * Day) / Day * Day).UtcDateTime, all.Series[0].At);

        Assert.Equal(0, (await queries.StatisticsAsync(new TrafficFilter("24h", "nobody.example.com", null, null, null))).Total);
    }

    [Fact]
    public async Task An_empty_log_answers_with_nothing()
    {
        var queries = new RequestLogQueries(_db);

        var stats = await queries.StatisticsAsync(new TrafficFilter("all", null, null, null, null));
        var traffic = await queries.DashboardAsync(["a.example.com"]);

        Assert.Equal(0, stats.Total);
        Assert.Empty(stats.Hosts);
        Assert.Equal(0, traffic.Total);
        Assert.Empty(traffic.LastAccessByHost);
    }
}
