using System.Text;
using Matcad.Config;
using Matcad.Data;
using Matcad.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Matcad.Tests;

/// <summary>The ingest follows the two switches (stored history, live log), cleans what it keeps and reads a backlog in chunks.</summary>
public sealed class LogIngestSwitchTests : IDisposable
{
    private readonly TempDatabase _database = new();
    private readonly string _logFile;
    private readonly IConfiguration _cfg;
    private readonly ConfigStore _store;
    private readonly ServiceProvider _services;
    private readonly LogBroadcaster _broadcaster = new();
    private readonly RecentTraffic _recent = new();

    public LogIngestSwitchTests()
    {
        var logDir = Path.Combine(_database.Folder, "logs");
        Directory.CreateDirectory(logDir);
        _logFile = Path.Combine(logDir, "access.log");
        _cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Matcad:CaddyLogDir"] = logDir, ["Matcad:DataDir"] = _database.Folder, ["Matcad:ConfigDir"] = Path.Combine(_database.Folder, "config")
        }).Build();
        _store = new ConfigStore(_cfg, NullLogger<ConfigStore>.Instance);
        using (var db = _database.CreateContext())
            DatabaseBootstrapper.InitializeAsync(db, NullLogger.Instance).GetAwaiter().GetResult();
        _services = new ServiceCollection().AddScoped(_ => _database.CreateContext()).BuildServiceProvider();
    }

    public void Dispose()
    {
        _services.Dispose();
        _database.Dispose();
    }

    private LogIngestService Ingest(ICountryLookup? countries = null) =>
        new(_services.GetRequiredService<IServiceScopeFactory>(), _broadcaster, _store, _cfg, NullLogger<LogIngestService>.Instance, _recent, countries);

    private void Logs(bool history, bool live)
    {
        var settings = _store.Settings;
        settings.RequestLogEnabled = history;
        settings.LiveLogEnabled = live;
        _store.SaveSettings(settings);
    }

    private static string Line(string host, string uri, int status = 200, string ip = "203.0.113.9", double ts = 1_760_000_000.5) =>
        "{\"ts\":" + ts.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"status\":" + status +
        ",\"duration\":0.004,\"request\":{\"client_ip\":\"" + ip + "\",\"host\":\"" + host + "\",\"method\":\"GET\",\"uri\":\"" + uri + "\"}}";

    private async Task<List<RequestLog>> RowsAsync()
    {
        await using var db = _database.CreateContext();
        return await db.RequestLogs.OrderBy(r => r.Id).ToListAsync();
    }

    [Fact]
    public void The_query_string_is_cut_off_the_host_is_lower_case_and_long_values_are_capped()
    {
        var longPath = "/" + new string('a', 600) + "?token=secret";
        var (row, entry) = LogIngestService.Parse(Line("App.Example.COM", longPath))!.Value;

        Assert.Equal("app.example.com", row.Host);
        Assert.Equal(512, row.Path.Length);
        Assert.DoesNotContain("token", row.Path);
        Assert.Equal(row.Path, entry.Path); // the live log never sees the query either
        Assert.Equal("app.example.com", entry.Host);
        Assert.Equal("/a", LogIngestService.Parse(Line("a", "/a?b=c#d"))!.Value.Row.Path);
    }

    [Fact]
    public void The_country_comes_from_the_lookup_and_only_a_country_code_is_kept()
    {
        Assert.Equal("DE", LogIngestService.Parse(Line("a", "/", ip: "198.51.100.7"), new Countries("de"))!.Value.Row.Country);
        Assert.Equal("DE", LogIngestService.Parse(Line("a", "/", ip: "198.51.100.7"), new Countries("de"))!.Value.Entry.Country);
        Assert.Null(LogIngestService.Parse(Line("a", "/"), new Countries("Germany"))!.Value.Row.Country);
        Assert.Null(LogIngestService.Parse(Line("a", "/"), new Countries(null))!.Value.Row.Country);
        Assert.Null(LogIngestService.Parse(Line("a", "/"), new Countries(throws: true))!.Value.Row.Country); // the line still counts
        Assert.Null(LogIngestService.Parse(Line("a", "/"))!.Value.Row.Country);
    }

    [Fact]
    public async Task Stored_rows_carry_the_country()
    {
        await File.WriteAllTextAsync(_logFile, Line("a.example.com", "/", ip: "198.51.100.7") + "\n");

        await Ingest(new Countries("NL")).TailOnce(default);

        Assert.Equal("NL", Assert.Single(await RowsAsync()).Country);
    }

    [Fact]
    public async Task With_both_logs_off_the_file_is_passed_over_and_nothing_comes_back_later()
    {
        Logs(history: false, live: false);
        var (reader, lease) = _broadcaster.Subscribe();
        using (lease)
        {
            await File.WriteAllTextAsync(_logFile, Line("a.example.com", "/while-off") + "\n");
            var ingest = Ingest();
            await ingest.TailOnce(default);

            Assert.Empty(await RowsAsync());
            Assert.Empty(_recent.LastAccess);
            Assert.True(reader.Completion.IsCompleted); // the live streams were ended

            Logs(history: true, live: true);
            await File.AppendAllTextAsync(_logFile, Line("a.example.com", "/after") + "\n");
            await ingest.TailOnce(default);

            Assert.Equal(["/after"], (await RowsAsync()).Select(r => r.Path));
        }
    }

    [Fact]
    public async Task With_the_history_off_nothing_is_stored_but_the_live_log_and_the_last_access_go_on()
    {
        Logs(history: false, live: true);
        var (reader, lease) = _broadcaster.Subscribe();
        using (lease)
        {
            await File.WriteAllTextAsync(_logFile, Line("a.example.com", "/live", 502) + "\n");

            await Ingest().TailOnce(default);

            Assert.Empty(await RowsAsync());
            Assert.True(reader.TryRead(out var entry));
            Assert.Equal("/live", entry.Path);
            Assert.Equal(1_760_000_000_500, _recent.LastAccess["a.example.com"]);
            Assert.Equal(["a.example.com"], _recent.UpstreamErrorHosts(0));
        }
    }

    [Fact]
    public async Task After_a_start_the_live_log_begins_with_the_last_stored_requests()
    {
        await using (var db = _database.CreateContext())
        {
            for (var i = 0; i < 60; i++)
                db.RequestLogs.Add(new RequestLog { Host = "a.example.com", Path = "/" + i, Method = "GET", Status = 403, RemoteIp = "198.51.100.1", Timestamp = 1_760_000_000_000 + i, Country = "US", Refusal = Refusals.Country });
            await db.SaveChangesAsync();
        }
        Logs(history: true, live: false);
        await Ingest().FillLiveLogAsync(default);
        Assert.Empty(_broadcaster.Recent()); // switched off: nothing is kept

        Logs(history: true, live: true);
        _broadcaster.Enable();
        await Ingest().FillLiveLogAsync(default);
        await Ingest().FillLiveLogAsync(default); // never twice

        var recent = _broadcaster.Recent();
        Assert.Equal((50, "/59", "/10"), (recent.Count, recent[0].Path, recent[^1].Path));
        Assert.Equal(("United States", "Country rule"), (recent[0].CountryName, recent[0].RefusalName));
    }

    [Fact]
    public async Task With_the_live_log_off_rows_are_stored_and_nothing_is_published()
    {
        _broadcaster.Publish(new LogEntry(DateTime.UtcNow, "old.example.com", "GET", "/", 200, "", 1));
        Logs(history: true, live: false);
        var (reader, lease) = _broadcaster.Subscribe();
        using (lease)
        {
            await File.WriteAllTextAsync(_logFile, Line("a.example.com", "/stored") + "\n");

            await Ingest().TailOnce(default);

            Assert.Equal(["/stored"], (await RowsAsync()).Select(r => r.Path));
            Assert.False(reader.TryRead(out _));
            Assert.True(reader.Completion.IsCompleted);
            Assert.Empty(_broadcaster.Recent()); // what the ring kept is forgotten too
        }
    }

    [Fact]
    public async Task A_backlog_larger_than_a_chunk_is_read_completely_and_a_line_without_end_is_skipped()
    {
        var lines = new StringBuilder();
        for (var i = 0; i < 10_000; i++) lines.Append(Line("a.example.com", "/" + i)).Append('\n'); // about 1.4 MB
        await File.WriteAllTextAsync(_logFile, lines.ToString());
        Assert.True(new FileInfo(_logFile).Length > LogIngestService.ChunkBytes);

        var ingest = Ingest();
        await ingest.TailOnce(default);
        Assert.Equal(10_000, (await RowsAsync()).Count);

        // A "line" of more than a chunk without a break is no line of Caddy's: it is passed over, the next one counts.
        await File.AppendAllTextAsync(_logFile, new string('x', LogIngestService.ChunkBytes + 10) + "\n" + Line("a.example.com", "/next") + "\n");
        await ingest.TailOnce(default);
        await ingest.TailOnce(default);
        var rows = await RowsAsync();
        Assert.Equal(10_001, rows.Count);
        Assert.Equal("/next", rows[^1].Path);
    }

    [Fact]
    public async Task Retention_goes_on_with_the_history_off()
    {
        await using (var db = _database.CreateContext())
        {
            db.RequestLogs.Add(new RequestLog { Host = "h", Path = "/new", Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
            db.RequestLogs.Add(new RequestLog { Host = "h", Path = "/ancient", Timestamp = DateTimeOffset.UtcNow.AddDays(-90).ToUnixTimeMilliseconds() });
            await db.SaveChangesAsync();
        }
        Logs(history: false, live: false);

        await Ingest().ApplyRetention(default);

        Assert.Equal(["/new"], (await RowsAsync()).Select(r => r.Path));
    }

    [Fact]
    public void The_recent_traffic_forgets_the_oldest_hosts_when_a_flood_of_names_arrives()
    {
        var recent = new RecentTraffic();
        for (var i = 0; i < RecentTraffic.MaxHosts + 1; i++) recent.Record($"h{i}.example.com", 1000 + i, i == 0 ? 502 : 200);

        Assert.True(recent.LastAccess.Count <= RecentTraffic.MaxHosts);
        Assert.False(recent.LastAccess.ContainsKey("h0.example.com"));
        Assert.True(recent.LastAccess.ContainsKey($"h{RecentTraffic.MaxHosts}.example.com"));
        Assert.Equal(["h0.example.com"], recent.UpstreamErrorHosts(0)); // its own map, its own bound
        Assert.Empty(recent.UpstreamErrorHosts(2000));
    }

    private sealed class Countries(string? answer = null, bool throws = false) : ICountryLookup
    {
        public string? CountryOf(string ip) => throws ? throw new InvalidOperationException("no database") : answer;
    }
}
