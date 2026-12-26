using Matcad.Config;
using Matcad.Data;
using Matcad.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;

namespace Matcad.Tests;

/// <summary>Requests that a rule of Matcad refused: the reason in the access log, the old rows that get one, and the numbers of the page "Blocked".</summary>
public sealed class RefusalTests : IDisposable
{
    private const long Minute = 60_000, Hour = 3_600_000, Day = 86_400_000;
    private readonly TempDatabase _database = new();
    private readonly MatcadDbContext _db;
    private readonly long _now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public RefusalTests()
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

    private void Add(string? refusal, string? country, long agoMs = Minute, string host = "a.example.com", string ip = "198.51.100.1", int status = 403,
        double durationMs = 0.1, string path = "/") =>
        _db.RequestLogs.Add(new RequestLog
        {
            Host = host, Status = status, Timestamp = _now - agoMs, DurationMs = durationMs, RemoteIp = ip, Path = path, Method = "GET", Country = country, Refusal = refusal
        });

    // A line as Caddy 2.11.9 writes it for a request the guard refused (the headers are filtered out).
    private static string Line(string uri, string extra) =>
        """{"level":"info","ts":1798322700.542108,"logger":"http.log.access.matcad","msg":"handled request","request":{"remote_ip":"198.51.100.7","client_ip":"198.51.100.7","proto":"HTTP/2.0","method":"GET","host":"a.example.com","uri":"URI"},"bytes_read":0,"user_id":"","duration":0.0005148,"size":0,"status":403EXTRA}"""
            .Replace("URI", uri, StringComparison.Ordinal).Replace("EXTRA", extra, StringComparison.Ordinal);

    [Fact]
    public void The_reason_comes_from_caddys_field_and_only_a_known_one_is_kept()
    {
        var (row, entry) = LogIngestService.Parse(Line("/", ",\"matcad_refused\":\"country\""))!.Value;
        Assert.Equal((Refusals.Country, Refusals.Country), (row.Refusal, entry.Refusal));

        Assert.Null(LogIngestService.Parse(Line("/", ",\"matcad_refused\":\"something\""))!.Value.Row.Refusal);
        Assert.Null(LogIngestService.Parse(Line("/", ",\"matcad_refused\":7"))!.Value.Row.Refusal);
        // A 403 of the service behind the route, and a visitor who writes the field into the address.
        Assert.Null(LogIngestService.Parse(Line("/?matcad_refused=country", ""))!.Value.Row.Refusal);
    }

    [Fact]
    public async Task Refused_requests_are_no_errors_in_the_statistics_and_have_a_filter_of_their_own()
    {
        Add(Refusals.Country, "US");
        Add(Refusals.Exploit, "DE");
        Add(null, "DE", status: 403); // the service's own
        Add(null, "DE", status: 200);
        Add(null, "DE", status: 502);
        await _db.SaveChangesAsync();
        var queries = new RequestLogQueries(_db);

        var all = await queries.StatisticsAsync(new TrafficFilter("24h", null, null, null, null));
        Assert.Equal((5L, 1, 1, 1, 2), (all.Total, all.C2xx, all.C4xx, all.C5xx, all.Refused));
        Assert.Equal((5, 2, 2), (all.Series.Sum(b => b.Count), all.Series.Sum(b => b.Errors), all.Series.Sum(b => b.Refused)));
        Assert.Equal(2, all.Recent.Count(r => r.Refusal != null));

        Assert.Equal(1, (await queries.StatisticsAsync(new TrafficFilter("24h", null, "4", null, null))).Total);
        Assert.Equal(2, (await queries.StatisticsAsync(new TrafficFilter("24h", null, "blocked", null, null))).Total);
    }

    [Fact]
    public async Task The_page_counts_countries_clients_and_what_was_let_through()
    {
        for (var i = 0; i < 3; i++) Add(Refusals.Country, "AD", ip: "198.51.100.9", host: "cloud.example.com", agoMs: (i + 1) * Hour);
        Add(Refusals.Country, "US", ip: "198.51.100.1");
        Add(Refusals.Address, "US", ip: "198.51.100.2", path: "/.env");
        Add(Refusals.Header, null, ip: "10.0.0.5");
        Add(null, "US", status: 200); // welcome on a host without the rule
        Add(Refusals.Country, "CN", agoMs: 3 * Day);
        await _db.SaveChangesAsync();
        var queries = new RefusalQueries(_db);

        var day = await queries.StatisticsAsync(new RefusalFilter("24h"));

        Assert.Equal((6, 7L, 4, 2), (day.Total, day.Requests, day.DistinctClients, day.DistinctHosts));
        Assert.Equal(new[] { ("AD", 3, 1, 0), ("US", 2, 2, 1), ("", 1, 1, 0) }, day.Countries.Select(c => (c.Code ?? "", c.Count, c.Clients, c.Passed)));
        Assert.Equal([("country", 4), ("address", 1), ("header", 1)],
            day.Rules.GroupBy(r => r.Reason).Select(g => (g.Key, Count: g.Sum(r => r.Count))).OrderByDescending(r => r.Count).ThenBy(r => r.Key, StringComparer.Ordinal));
        Assert.Equal(new RefusedByRule(Refusals.Country, "cloud.example.com", 3), day.Rules[0]);
        Assert.Equal(1, (await queries.StatisticsAsync(new RefusalFilter("24h", Country: RefusalFilter.NoCountry))).Total);
        Assert.Equal(("198.51.100.9", "AD", 3, 1), (day.TopClients[0].Address, day.TopClients[0].Country, day.TopClients[0].Count, day.TopClients[0].Hosts));
        Assert.Equal(6, day.Series.Sum(b => b.Count));
        Assert.Equal(6, day.Recent.Count);

        Assert.Equal(7, (await queries.StatisticsAsync(new RefusalFilter("all"))).Total);
        Assert.Equal(2, (await queries.StatisticsAsync(new RefusalFilter("24h", Country: "us"))).Total);
        Assert.Equal(1, (await queries.StatisticsAsync(new RefusalFilter("24h", Country: "US", Reason: Refusals.Address))).Total);
        Assert.Equal(3, (await queries.StatisticsAsync(new RefusalFilter("24h", Host: "Cloud.example.com", Client: "198.51.100.9"))).Total);
        var none = await queries.StatisticsAsync(new RefusalFilter("24h", Country: "FR"));
        Assert.Equal((0, 7L), (none.Total, none.Requests));

        var today = await queries.TodayAsync();
        Assert.Equal((6, "AD", 3), (today.Total, today.TopCountry!.Key, today.TopCountry.Value));
        Assert.True(await queries.AnyAsync());
        Assert.InRange(day.StoredSince!.Value, DateTime.UtcNow.AddDays(-3.1), DateTime.UtcNow.AddDays(-2.9));
    }

    [Fact]
    public async Task The_questions_about_refusals_read_only_their_own_index()
    {
        var from = _now - Day;
        var sql = _db.RequestLogs.Where(r => r.Timestamp >= from && r.Refusal != null).GroupBy(r => r.Country)
            .Select(g => new { g.Key, C = g.Count() }).ToQueryString();
        var select = sql[sql.IndexOf("SELECT", StringComparison.Ordinal)..].Replace("@from", from.ToString(), StringComparison.Ordinal);
        await using var command = _db.Database.GetDbConnection().CreateCommand();
        await _db.Database.OpenConnectionAsync();
        command.CommandText = "EXPLAIN QUERY PLAN " + select;
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Contains("COVERING INDEX IxRequestLogRefused", reader.GetString(3));
    }

    [Fact]
    public async Task The_index_of_the_hosts_stays_out_of_the_questions_about_refusals()
    {
        var one = RequestLogQueries.OfHost(_db.RequestLogs.Where(r => r.Refusal != null), "a.example.com", [], [], rare: true).ToQueryString();
        await using var command = _db.Database.GetDbConnection().CreateCommand();
        await _db.Database.OpenConnectionAsync();
        command.CommandText = "EXPLAIN QUERY PLAN " + one[one.IndexOf("SELECT", StringComparison.Ordinal)..].Replace("@only", "'a.example.com'", StringComparison.Ordinal);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Contains("IxRequestLogRefused", reader.GetString(3));
    }

    [Fact]
    public async Task Old_rows_that_the_country_rule_must_have_refused_get_that_reason_once()
    {
        using var old = new TempDatabase();
        await using (var before = old.CreateContext())
        {
            Assert.False(await RefusalBackfill.IsDueAsync(before)); // a new database has no request log yet
            await before.GetService<IMigrator>().MigrateAsync("LeanRequestLog");
            Assert.True(await RefusalBackfill.IsDueAsync(before));
        }
        void Insert(string host, int status, double ms, string? country) => old.Execute(FormattableString.Invariant(
            $"INSERT INTO RequestLog (Timestamp, Host, Method, Path, Status, DurationMs, RemoteIp, Country) VALUES ({_now}, '{host}', 'GET', '/', {status}, {ms}, '198.51.100.1', {(country == null ? "NULL" : $"'{country}'")})"));
        Insert("a.example.com", 403, 0.05, "US");       // refused by the default
        Insert("a.example.com:8443", 403, 0.05, "US");  // the port the visitor sent does not count
        Insert("gone.example.com", 403, 0.05, "CN");    // its route was deleted: it had the default
        Insert("a.example.com", 403, 0.05, "DE");       // an allowed country: another reason
        Insert("a.example.com", 403, 35, "US");         // a service answered
        Insert("a.example.com", 200, 0.05, "US");
        Insert("a.example.com", 403, 0.05, null);
        Insert("open.example.com", 403, 0.05, "US");    // no rule on this route
        Insert("x.wild.example.org", 403, 0.05, "RU");  // the wildcard's own rule blocks RU only
        Insert("x.wild.example.org", 403, 0.05, "US");

        await using var db = old.CreateContext();
        await DatabaseBootstrapper.InitializeAsync(db, NullLogger.Instance);
        Assert.False(await RefusalBackfill.IsDueAsync(db));
        var routes = new List<RouteConfig>
        {
            new() { Host = "a.example.com" },
            new() { Host = "open.example.com", Region = new RegionPolicy { Mode = RegionModes.Off } },
            new() { Host = "*.wild.example.org", Region = new RegionPolicy { Mode = RegionModes.Block, Countries = ["RU"] } },
        };
        var settings = new MatcadSettings { DefaultRegion = new RegionPolicy { Mode = RegionModes.Allow, Countries = ["DE"] } };

        Assert.Equal(4, await RefusalBackfill.RunAsync(db, routes, settings));

        Assert.Equal(["CN gone.example.com", "RU x.wild.example.org", "US a.example.com", "US a.example.com:8443"],
            (await db.RequestLogs.Where(r => r.Refusal == Refusals.Country).Select(r => r.Country + " " + r.Host).ToListAsync()).Order(StringComparer.Ordinal));
        Assert.Equal(0, await RefusalBackfill.RunAsync(db, routes, new MatcadSettings())); // without a rule nothing is guessed
    }
}
