using System.Text;
using System.Text.Json;
using Matcad.Config;
using Matcad.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Matcad.Services;

/// <summary>
/// Tails the Caddy JSON access log on the shared volume, parses each line into
/// a <see cref="RequestLog"/> (SQLite) and publishes it to the live stream.
/// Handles log rotation and applies rolling retention. Follows the two switches of the settings:
/// the stored history (<see cref="MatcadSettings.RequestLogEnabled"/>) and the live log (<see cref="MatcadSettings.LiveLogEnabled"/>).
/// </summary>
public class LogIngestService : BackgroundService
{
    /// <summary>How much of the file one step reads (cut at its last line break): a backlog after a downtime is worked off in pieces.</summary>
    internal const int ChunkBytes = 1024 * 1024;

    internal const int MaxHost = 255, MaxMethod = 16, MaxPath = 512, MaxRemoteIp = 45;

    private readonly IServiceScopeFactory _scopes;
    private readonly LogBroadcaster _broadcaster;
    private readonly ConfigStore _store;
    private readonly ILogger<LogIngestService> _log;
    private readonly RecentTraffic _recent;
    private readonly ICountryLookup? _countries;
    private readonly string _logPath;
    private readonly string _statePath;

    private long _offset;
    private DateTime _lastRetention = DateTime.MinValue;

    public LogIngestService(IServiceScopeFactory scopes, LogBroadcaster broadcaster,
        ConfigStore store, IConfiguration cfg, ILogger<LogIngestService> log,
        RecentTraffic? recent = null, ICountryLookup? countries = null)
    {
        _scopes = scopes;
        _broadcaster = broadcaster;
        _store = store;
        _log = log;
        _recent = recent ?? new RecentTraffic();
        _countries = countries;
        var dir = (cfg["Matcad:CaddyLogDir"] ?? "/caddy-logs").TrimEnd('/');
        _logPath = $"{dir}/access.log";
        // Persist the tail position on the data volume so a restart resumes where
        // it left off instead of re-ingesting the whole file (duplicate rows).
        _statePath = System.IO.Path.Combine((cfg["Matcad:DataDir"] ?? "/data").TrimEnd('/'), "logingest.offset");
        if (File.Exists(_statePath) && long.TryParse(File.ReadAllText(_statePath).Trim(), out var saved))
            _offset = saved;
    }

    private void SaveOffset()
    {
        try { File.WriteAllText(_statePath, _offset.ToString()); }
        catch (Exception ex) { _log.LogWarning(ex, "Could not persist log ingest offset"); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _log.LogInformation("Log ingest watching {Path}", _logPath);
        try { await FillLiveLogAsync(stoppingToken); }
        catch (Exception ex) { _log.LogDebug(ex, "The live log starts empty"); }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TailOnce(stoppingToken);
                await ApplyRetention(stoppingToken);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Log ingest cycle failed");
            }
            // With both logs off Caddy writes nothing: a look now and then is enough.
            var s = _store.Settings;
            var idle = !s.RequestLogEnabled && !s.LiveLogEnabled;
            await Task.Delay(TimeSpan.FromSeconds(idle ? 10 : 1), stoppingToken);
        }
    }

    /// <summary>After a start the live log begins with the last stored requests, not with an empty list.</summary>
    internal async Task FillLiveLogAsync(CancellationToken ct)
    {
        if (_store.Settings is not { LiveLogEnabled: true, RequestLogEnabled: true } || _broadcaster.Recent().Count > 0) return;
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MatcadDbContext>();
        var rows = await db.RequestLogs.AsNoTracking().OrderByDescending(r => r.Timestamp).ThenByDescending(r => r.Id).Take(50).ToListAsync(ct);
        foreach (var r in Enumerable.Reverse(rows))
            _broadcaster.Publish(new LogEntry(DateTimeOffset.FromUnixTimeMilliseconds(r.Timestamp).UtcDateTime, r.Host, r.Method, r.Path, r.Status, r.RemoteIp,
                r.DurationMs, r.Country, r.Refusal));
    }

    internal async Task TailOnce(CancellationToken ct)
    {
        var settings = _store.Settings;
        var keep = settings.RequestLogEnabled;
        var live = settings.LiveLogEnabled;
        if (live) _broadcaster.Enable();
        else _broadcaster.Disable();

        if (!File.Exists(_logPath)) return;

        using var fs = new FileStream(_logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var length = fs.Length;
        if (length < _offset)
        {
            // File was rotated/truncated -> start over.
            _offset = 0;
            SaveOffset();
        }
        if (length == _offset) return;

        // Neither stored nor shown: what is in the file now is passed over, so switching a log on later does not bring back old lines.
        if (!keep && !live)
        {
            _offset = length;
            SaveOffset();
            return;
        }

        var buffer = new byte[(int)Math.Min(ChunkBytes, length - _offset)];
        while (_offset < length && !ct.IsCancellationRequested)
        {
            var want = (int)Math.Min(buffer.Length, length - _offset);
            fs.Seek(_offset, SeekOrigin.Begin);
            var read = await fs.ReadAtLeastAsync(buffer.AsMemory(0, want), want, throwOnEndOfStream: false, ct);
            if (read == 0) break;

            // Only whole lines count: a line Caddy is still writing is read again next time. Working on bytes keeps
            // the saved offset exact, also when a multi-byte character is cut in half or Matcad restarts mid-line.
            var complete = Array.LastIndexOf(buffer, (byte)'\n', read - 1) + 1;
            if (complete == 0)
            {
                // A whole chunk without a line break is no line of Caddy's (they are a few hundred bytes): skip it rather than wait forever.
                if (read == ChunkBytes) { _offset += read; SaveOffset(); continue; }
                break;
            }

            var entries = new List<(RequestLog Row, LogEntry Entry)>();
            foreach (var line in Encoding.UTF8.GetString(buffer, 0, complete).Split('\n'))
            {
                var parsed = Parse(line, _countries);
                if (parsed != null) entries.Add(parsed.Value);
            }

            if (keep && entries.Count > 0) await InsertAsync(entries, ct);

            // Move on only after the rows are committed, so a failed insert reads the chunk again instead of losing it.
            _offset += complete;
            SaveOffset();
            foreach (var (row, entry) in entries)
            {
                _recent.Record(row.Host, row.Timestamp, row.Status, row.Refusal, row.Path);
                if (live) _broadcaster.Publish(entry);
            }
        }
    }

    /// <summary>One transaction and one prepared statement per chunk: no change tracking for rows that are never read back here.</summary>
    private async Task InsertAsync(List<(RequestLog Row, LogEntry Entry)> entries, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MatcadDbContext>();
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await using var command = (SqliteCommand)db.Database.GetDbConnection().CreateCommand();
            command.Transaction = (SqliteTransaction)tx.GetDbTransaction();
            command.CommandText = """
                INSERT INTO "RequestLog" ("Timestamp", "Host", "Method", "Path", "Status", "DurationMs", "RemoteIp", "Country", "Refusal")
                VALUES ($timestamp, $host, $method, $path, $status, $duration, $ip, $country, $refusal)
                """;
            var timestamp = command.Parameters.Add("$timestamp", SqliteType.Integer);
            var host = command.Parameters.Add("$host", SqliteType.Text);
            var method = command.Parameters.Add("$method", SqliteType.Text);
            var path = command.Parameters.Add("$path", SqliteType.Text);
            var status = command.Parameters.Add("$status", SqliteType.Integer);
            var duration = command.Parameters.Add("$duration", SqliteType.Real);
            var ip = command.Parameters.Add("$ip", SqliteType.Text);
            var country = command.Parameters.Add("$country", SqliteType.Text);
            var refusal = command.Parameters.Add("$refusal", SqliteType.Text);
            command.Prepare();
            foreach (var (row, _) in entries)
            {
                timestamp.Value = row.Timestamp;
                host.Value = row.Host;
                method.Value = row.Method;
                path.Value = row.Path;
                status.Value = row.Status;
                duration.Value = row.DurationMs;
                ip.Value = row.RemoteIp;
                country.Value = (object?)row.Country ?? DBNull.Value;
                refusal.Value = (object?)row.Refusal ?? DBNull.Value;
                await command.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    internal static (RequestLog Row, LogEntry Entry)? Parse(string line, ICountryLookup? countries = null)
    {
        line = line.Trim();
        if (line.Length == 0 || line[0] != '{') return null;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!root.TryGetProperty("request", out var req)) return null;

            var ts = root.TryGetProperty("ts", out var tsEl) ? tsEl.GetDouble() : 0;
            var timestamp = (long)(ts * 1000);
            var host = Cut(GetString(req, "host").ToLowerInvariant(), MaxHost);
            var path = CleanPath(GetString(req, "uri"));
            var method = Cut(GetString(req, "method"), MaxMethod);
            var ip = Cut(req.TryGetProperty("client_ip", out _) ? GetString(req, "client_ip") : GetString(req, "remote_ip"), MaxRemoteIp);
            var status = root.TryGetProperty("status", out var st) ? st.GetInt32() : 0;
            var durationMs = (root.TryGetProperty("duration", out var d) ? d.GetDouble() : 0) * 1000;
            var country = CountryOf(countries, ip);
            var refusal = Refusals.Of(GetString(root, Refusals.LogField));

            var row = new RequestLog
            {
                Timestamp = timestamp, Host = host, Path = path, Method = method,
                Status = status, RemoteIp = ip, DurationMs = durationMs, Country = country, Refusal = refusal
            };
            var entry = new LogEntry(DateTimeOffset.FromUnixTimeMilliseconds(timestamp).UtcDateTime, host, method, path, status, ip, durationMs, country, refusal);
            return (row, entry);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The path of a request URI: the query string is cut off (tokens and codes live there, and it would split the top paths),
    /// then the length is capped.</summary>
    internal static string CleanPath(string uri)
    {
        var query = uri.IndexOf('?');
        return Cut(query < 0 ? uri : uri[..query], MaxPath);
    }

    private static string Cut(string value, int max)
    {
        if (value.Length <= max) return value;
        // Never keep half of a surrogate pair.
        return char.IsHighSurrogate(value[max - 1]) ? value[..(max - 1)] : value[..max];
    }

    /// <summary>The country as two upper-case letters, or null (no lookup, an unknown address, or an answer that is no country code).</summary>
    private static string? CountryOf(ICountryLookup? countries, string ip)
    {
        if (countries == null || ip.Length == 0) return null;
        try
        {
            var code = countries.CountryOf(ip)?.Trim().ToUpperInvariant();
            return code is { Length: 2 } && code.All(char.IsAsciiLetterUpper) ? code : null;
        }
        catch
        {
            return null; // the lookup is a nicety: a line is never lost because of it
        }
    }

    private static string GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    /// <summary>
    /// Once an hour: rows older than the retention and rows over the cap are deleted, in batches (a huge delete in one transaction
    /// would grow the WAL to the size of the database). Runs with the stored history switched off too: the old rows still age out.
    /// </summary>
    internal async Task ApplyRetention(CancellationToken ct)
    {
        if (DateTime.UtcNow - _lastRetention < TimeSpan.FromHours(1)) return;
        _lastRetention = DateTime.UtcNow;

        var settings = _store.Settings;
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MatcadDbContext>();

        // 1) Age-based: drop entries older than the retention window.
        var days = Math.Max(1, settings.LogRetentionDays);
        var cutoff = DateTimeOffset.UtcNow.AddDays(-days).ToUnixTimeMilliseconds();
        var byAge = await RequestLogMaintenance.DeleteAsync(db, r => r.Timestamp < cutoff, ct);
        if (byAge > 0) _log.LogInformation("Log retention removed {Count} rows older than {Days}d", byAge, days);

        // 2) Hard row cap: keep only the newest N rows (Id is monotonic).
        var max = settings.LogRetentionMaxRows;
        if (max > 0)
        {
            var total = await db.RequestLogs.LongCountAsync(ct);
            if (total > max)
            {
                var thresholdId = await db.RequestLogs
                    .OrderByDescending(r => r.Id).Skip((int)Math.Min(max, int.MaxValue))
                    .Select(r => (long?)r.Id).FirstOrDefaultAsync(ct);
                if (thresholdId is > 0)
                {
                    var byCap = await RequestLogMaintenance.DeleteAsync(db, r => r.Id <= thresholdId, ct);
                    if (byCap > 0) _log.LogInformation("Log retention removed {Count} rows over the {Max}-row cap", byCap, max);
                }
            }
        }

        await RequestLogMaintenance.TidyAsync(db, ct);
    }
}
