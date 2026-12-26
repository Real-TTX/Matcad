using System.Globalization;
using Matcad.Data;
using Microsoft.EntityFrameworkCore;

namespace Matcad.Services;

/// <summary>What the statistics page filters by. Range: 1h, 24h, 7d, 30d or all, unless From and To name a span of their own (<see cref="LogPeriod"/>);
/// Host: a name, or "*.zone" for the names a wildcard route serves (<see cref="ActiveHosts"/> have a route of their own); Status: see
/// <see cref="StatusFilter"/>; Country: an ISO code; Client: one client address, exactly as it is stored.</summary>
public sealed record TrafficFilter(string Range, string? Host, string? Status, string? Method, string? PathContains, string? Country = null, string? Client = null)
{
    public long? From { get; init; }
    public long? To { get; init; }
    public IReadOnlyCollection<string> ActiveHosts { get; init; } = [];
    /// <summary>The recent requests start behind this one (older ones); null = with the newest.</summary>
    public LogCursor? Before { get; init; }
}

/// <summary>A bar of the series: <see cref="At"/> is the UTC instant it starts (the page can show it in local time), <see cref="Label"/> that instant in UTC;
/// <see cref="Errors"/> of its <see cref="Count"/> were answered with 4xx or 5xx, and
/// <see cref="Refused"/> were refused by a rule of Matcad (which is no error: the rule did its work).</summary>
public sealed record TrafficBucket(DateTime At, string Label, int Count, int Errors = 0, int Refused = 0);
public sealed record TrafficCount(string Key, int Value);
/// <summary>A host or a path with its requests and how long a request took on average (without the refused ones and status 101; null without any).</summary>
public sealed record TrafficTarget(string Key, int Value, double? AvgMs);
public sealed record TrafficStatus(int Code, int Count);
public sealed record TrafficRequest(DateTime At, string Host, string Method, string Path, int Status, double DurationMs, string RemoteIp, string? Country = null, string? Refusal = null);

/// <summary>The statistics of the filtered request log.</summary>
public sealed class TrafficStatistics
{
    public long Total { get; init; }
    public int C2xx { get; init; }
    public int C3xx { get; init; }
    /// <summary>Without the requests that a rule of Matcad refused (<see cref="Refused"/>).</summary>
    public int C4xx { get; init; }
    public int C5xx { get; init; }
    /// <summary>Refused by a rule of Matcad (<see cref="Refusals"/>).</summary>
    public int Refused { get; init; }
    /// <summary>The codes that occur, the most frequent first, without the refused requests.</summary>
    public IReadOnlyList<TrafficStatus> Codes { get; init; } = [];
    /// <summary>Without status 101 (a WebSocket is logged when it closes, after minutes or hours) and without the refused requests (Caddy answers
    /// them in no time: the more scanners are turned away, the faster the services would seem).</summary>
    public double? AvgDurationMs { get; init; }
    /// <summary>Refused requests that the status filter leaves out although Caddy answered them with 403 (<see cref="StatusFilter.HidesRefusals"/>).</summary>
    public int RefusedOutside { get; init; }
    /// <summary>Where the chosen time starts (UTC unix milliseconds); null = everything that is stored.</summary>
    public long? From { get; init; }
    public int DistinctHosts { get; init; }
    public int DistinctClients { get; init; }
    public IReadOnlyList<TrafficBucket> Series { get; init; } = [];
    public string SeriesUnit { get; init; } = "hour";
    public IReadOnlyList<TrafficTarget> TopHosts { get; init; } = [];
    public IReadOnlyList<TrafficTarget> TopPaths { get; init; } = [];
    public IReadOnlyList<TrafficCount> TopClients { get; init; } = [];
    /// <summary>The countries of the clients (ISO codes), for the requests whose country is known.</summary>
    public IReadOnlyList<TrafficCount> TopCountries { get; init; } = [];
    /// <summary>At most <see cref="RequestLogQueries.RecentRows"/>, newest first.</summary>
    public IReadOnlyList<TrafficRequest> Recent { get; init; } = [];
    /// <summary>Where the older ones go on; null at the end.</summary>
    public LogCursor? Older { get; init; }
    /// <summary>The oldest stored request of all, whatever the filter: the log reaches no further back. Null without any.</summary>
    public DateTime? StoredSince { get; init; }
    /// <summary>The hosts in the log (for the host filter).</summary>
    public IReadOnlyList<string> Hosts { get; init; } = [];
}

/// <summary>
/// The questions the pages ask of the request log. All aggregation runs in SQL so it scales to large log tables, in as few passes as
/// possible (the totals in one); the pages themselves never touch the database. Times are UTC unix milliseconds in the table.
/// </summary>
public sealed class RequestLogQueries
{
    private const long Minute = 60_000, Hour = 3_600_000, Day = 86_400_000;

    /// <summary>How many recent requests a page shows at a time.</summary>
    public const int RecentRows = 25;

    private readonly MatcadDbContext _db;
    private readonly RecentTraffic? _recent;

    public RequestLogQueries(MatcadDbContext db, RecentTraffic? recent = null)
    {
        _db = db;
        _recent = recent;
    }

    /// <summary>How many requests are stored.</summary>
    public Task<int> CountAsync(CancellationToken ct = default) => _db.RequestLogs.CountAsync(ct);

    /// <summary>Deletes every stored request and shrinks the database file; returns how many were deleted.</summary>
    public Task<long> ClearAsync(CancellationToken ct = default) => RequestLogMaintenance.ClearAsync(_db, ct);

    /// <summary>The last request of each route host (UTC; a wildcard route under its <c>*.zone</c>): stored, and what the ingest saw since the
    /// start (so it also works with the stored history off). Hosts without a request are left out.</summary>
    public async Task<IReadOnlyDictionary<string, DateTime>> LastAccessAsync(IReadOnlyCollection<string> routeHosts, CancellationToken ct = default)
    {
        var seen = (await LoggedHostsAsync(1000, ct)).ToDictionary(h => h.Host, h => h.LastAt, StringComparer.OrdinalIgnoreCase);
        if (_recent != null)
            foreach (var (host, at) in _recent.LastAccess)
                seen[host] = seen.TryGetValue(host, out var known) ? Math.Max(known, at) : at;
        return LastAccessOfRoutes(routeHosts, seen);
    }

    /// <summary>
    /// The last access of each route host from the last access of each logged host. A wildcard route (<c>*.example.com</c>) gets the latest of
    /// its one-label names (a.example.com, not a.b.example.com, as Caddy matches it) that have no route of their own; a port the visitor sent
    /// with the host does not count.
    /// </summary>
    internal static Dictionary<string, DateTime> LastAccessOfRoutes(IReadOnlyCollection<string> routeHosts, IReadOnlyDictionary<string, long> seen)
    {
        var byName = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var (host, at) in seen)
        {
            var name = Config.RouteLookup.WithoutPort(host);
            byName[name] = byName.TryGetValue(name, out var known) ? Math.Max(known, at) : at;
        }
        var exact = routeHosts.Where(h => !h.StartsWith("*.", StringComparison.Ordinal)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var result = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        foreach (var route in routeHosts.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            long? last = null;
            if (route.StartsWith("*.", StringComparison.Ordinal))
            {
                foreach (var (name, at) in byName)
                    if (Config.RouteLookup.Catches(route, name) && !exact.Contains(name))
                        last = Math.Max(last ?? at, at);
            }
            else if (byName.TryGetValue(route, out var at))
            {
                last = at;
            }
            if (last is { } l) result[route] = DateTimeOffset.FromUnixTimeMilliseconds(l).UtcDateTime;
        }
        return result;
    }

    public async Task<TrafficStatistics> StatisticsAsync(TrafficFilter filter, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var period = LogPeriod.Of(filter.Range, filter.From, filter.To);
        var from = period.Start(now);

        var logged = (await LoggedHostsAsync(1000, ct)).Select(h => h.Host).ToList();
        var hosts = logged.Take(300).ToList();
        var stored = await _db.RequestLogs.MinAsync(r => (long?)r.Timestamp, ct);

        IQueryable<RequestLog> q = _db.RequestLogs.AsNoTracking();
        if (from is { } f) q = q.Where(r => r.Timestamp >= f);
        if (period.To is { } to) q = q.Where(r => r.Timestamp < to);
        q = OfHost(q, filter.Host, filter.ActiveHosts, logged);
        if (!string.IsNullOrWhiteSpace(filter.Method)) q = q.Where(r => r.Method == filter.Method);
        if (!string.IsNullOrWhiteSpace(filter.PathContains)) q = q.Where(r => r.Path.Contains(filter.PathContains));
        if (!string.IsNullOrWhiteSpace(filter.Country))
        {
            var country = filter.Country.Trim().ToUpperInvariant();
            q = q.Where(r => r.Country == country);
        }
        if (!string.IsNullOrWhiteSpace(filter.Client))
        {
            var client = filter.Client.Trim();
            q = q.Where(r => r.RemoteIp == client);
        }
        var status = StatusFilter.Parse(filter.Status);
        var outside = status.HidesRefusals ? await q.CountAsync(r => r.Refusal != null, ct) : 0;
        q = status.Apply(q);

        // One pass over the filtered rows: the total, the split by status class, the average, the distinct hosts and clients, the first time.
        var totals = await q.GroupBy(_ => 1).Select(g => new
        {
            Total = g.LongCount(),
            C2 = g.Count(r => r.Status >= 200 && r.Status < 300),
            C3 = g.Count(r => r.Status >= 300 && r.Status < 400),
            C4 = g.Count(r => r.Status >= 400 && r.Status < 500 && r.Refusal == null),
            C5 = g.Count(r => r.Status >= 500),
            Refused = g.Count(r => r.Refusal != null),
            Avg = g.Where(r => r.Status != 101 && r.Refusal == null).Average(r => (double?)r.DurationMs),
            Hosts = g.Select(r => r.Host).Distinct().Count(),
            Clients = g.Select(r => r.RemoteIp).Distinct().Count(),
            First = g.Min(r => r.Timestamp),
        }).FirstOrDefaultAsync(ct);
        if (totals is not { Total: > 0 }) return new TrafficStatistics { Hosts = hosts, StoredSince = stored is { } s ? Utc(s) : null, RefusedOutside = outside, From = from };

        var (series, unit) = await SeriesAsync(q, SeriesStart(period, from, stored, totals.First), SeriesEnd(period, now), ct);
        var recent = q;
        if (filter.Before is { } before) recent = q.Where(r => r.Timestamp < before.Timestamp || (r.Timestamp == before.Timestamp && r.Id < before.Id));
        var rows = await recent.OrderByDescending(r => r.Timestamp).ThenByDescending(r => r.Id).Take(RecentRows + 1)
            .Select(r => new { r.Id, r.Timestamp, r.Host, r.Method, r.Path, r.Status, r.DurationMs, r.RemoteIp, r.Country, r.Refusal }).ToListAsync(ct);
        return new TrafficStatistics
        {
            Total = totals.Total,
            C2xx = totals.C2,
            C3xx = totals.C3,
            C4xx = totals.C4,
            C5xx = totals.C5,
            Refused = totals.Refused,
            AvgDurationMs = totals.Avg,
            RefusedOutside = outside,
            From = from,
            DistinctHosts = totals.Hosts,
            DistinctClients = totals.Clients,
            Codes = (await q.Where(r => r.Refusal == null).GroupBy(r => r.Status).Select(g => new { g.Key, C = g.Count() }).ToListAsync(ct))
                .OrderByDescending(c => c.C).ThenBy(c => c.Key).Select(c => new TrafficStatus(c.Key, c.C)).ToList(),
            // Not the bare column: the index on it would make SQLite look up every row in the order of the hosts instead of reading the table once.
            TopHosts = await TargetsAsync(q.GroupBy(r => r.Host + ""), ct),
            TopPaths = await TargetsAsync(q.GroupBy(r => r.Path), ct),
            TopClients = await TopAsync(q.GroupBy(r => r.RemoteIp), ct),
            TopCountries = await TopAsync(q.Where(r => r.Country != null).GroupBy(r => r.Country!), ct),
            StoredSince = stored is { } first ? Utc(first) : null,
            Older = rows.Count > RecentRows ? new LogCursor(rows[RecentRows - 1].Timestamp, rows[RecentRows - 1].Id) : null,
            Recent = rows.Take(RecentRows).Select(r => new TrafficRequest(Utc(r.Timestamp), r.Host, r.Method, r.Path, r.Status, r.DurationMs, r.RemoteIp, r.Country, r.Refusal)).ToList(),
            Series = series,
            SeriesUnit = unit,
            Hosts = hosts,
        };
    }

    /// <summary>The requests of a host, see <see cref="IsOfHost"/>. <paramref name="rare"/>: <paramref name="q"/> is already cut down to a few rows by
    /// an index of its own (the refused ones); the index on the host would read every request of the host instead, so it is kept out.</summary>
    internal static IQueryable<RequestLog> OfHost(IQueryable<RequestLog> q, string? text, IReadOnlyCollection<string> activeHosts, IReadOnlyList<string> logged, bool rare = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return q;
        var host = text.Trim().ToLowerInvariant();
        var names = logged.Where(h => IsOfHost(host, h, activeHosts)).ToList();
        if (names.Count == 0) names.Add(host);
        if (names.Count == 1)
        {
            var only = names[0];
            return rare ? q.Where(r => r.Host + "" == only) : q.Where(r => r.Host == only);
        }
        return rare ? q.Where(r => names.Contains(r.Host + "")) : q.Where(r => names.Contains(r.Host));
    }

    /// <summary>Whether the filter <paramref name="host"/> (lower case) takes in a logged host: the name itself, also with a port the visitor sent;
    /// "*.zone" the names a wildcard route serves, one label below the zone and without a route of their own.</summary>
    internal static bool IsOfHost(string host, string logged, IReadOnlyCollection<string> activeHosts)
    {
        if (logged == host) return true;
        var name = Config.RouteLookup.WithoutPort(logged);
        return host.StartsWith("*.", StringComparison.Ordinal)
            ? Config.RouteLookup.Catches(host, name) && !activeHosts.Contains(name, StringComparer.OrdinalIgnoreCase)
            : name == host;
    }

    /// <summary>The names in the log, for <see cref="OfHost"/>.</summary>
    internal async Task<IReadOnlyList<string>> LoggedHostNamesAsync(CancellationToken ct) => (await LoggedHostsAsync(1000, ct)).Select(h => h.Host).ToList();

    /// <summary>Where the bars start: a week or a month of which the log knows only the last days begins with the first of them - the days before
    /// would look like days without traffic.</summary>
    internal static long SeriesStart(LogPeriod period, long? from, long? stored, long first) => from is not { } start ? first
        : !period.IsSpan && period.Range is "7d" or "30d" ? Math.Max(start, stored ?? start) : start;

    internal static long SeriesEnd(LogPeriod period, DateTimeOffset now) => period.To is { } to ? to - 1 : now.ToUnixTimeMilliseconds();

    private static DateTime Utc(long timestamp) => DateTimeOffset.FromUnixTimeMilliseconds(timestamp).UtcDateTime;

    internal static async Task<IReadOnlyList<TrafficCount>> TopAsync(IQueryable<IGrouping<string, RequestLog>> groups, CancellationToken ct) =>
        (await groups.Select(g => new { g.Key, C = g.Count() }).OrderByDescending(x => x.C).Take(10).ToListAsync(ct))
            .Select(x => new TrafficCount(x.Key, x.C)).ToList();

    private static async Task<IReadOnlyList<TrafficTarget>> TargetsAsync(IQueryable<IGrouping<string, RequestLog>> groups, CancellationToken ct) =>
        (await groups.Select(g => new { g.Key, C = g.Count(), Avg = g.Where(r => r.Status != 101 && r.Refusal == null).Average(r => (double?)r.DurationMs) })
            .OrderByDescending(x => x.C).Take(10).ToListAsync(ct))
        .Select(x => new TrafficTarget(x.Key, x.C, x.Avg)).ToList();

    /// <summary>Requests over time, with a bucket size that gives a readable number of bars (integer division of the timestamp: UTC
    /// minutes, hours or days). At most 400 bars, the latest ones.</summary>
    internal static async Task<(List<TrafficBucket>, string)> SeriesAsync(IQueryable<RequestLog> q, long start, long end, CancellationToken ct)
    {
        var span = end - start;
        var (size, unit, format) = span <= Hour * 3 / 2 ? (Minute, "minute", "HH:mm")
            : span <= 2 * Day ? (Hour, "hour", "HH:mm")
            : (Day, "day", "MM-dd");
        var counts = await q.GroupBy(r => r.Timestamp / size)
            .Select(g => new { g.Key, C = g.Count(), E = g.Count(r => r.Status >= 400 && r.Refusal == null), R = g.Count(r => r.Refusal != null) })
            .ToDictionaryAsync(x => x.Key, x => (x.C, x.E, x.R), ct);

        var list = new List<TrafficBucket>();
        var last = end / size;
        for (var b = Math.Max(start / size, last - 399); b <= last; b++)
        {
            var at = Utc(b * size);
            var (count, errors, refused) = counts.GetValueOrDefault(b);
            list.Add(new TrafficBucket(at, at.ToString(format, CultureInfo.InvariantCulture), count, errors, refused));
        }
        return (list, unit);
    }

    /// <summary>
    /// The logged hosts in order with the last access of each, without reading the table: a walk along the index on (Host, Timestamp) that jumps
    /// from one host to the next (SQLite would otherwise scan the whole index for a DISTINCT), and the newest time of each from the same index.
    /// </summary>
    private async Task<List<HostRow>> LoggedHostsAsync(int limit, CancellationToken ct) =>
        await _db.Database.SqlQueryRaw<HostRow>(
            """
            WITH RECURSIVE "Hosts"("Host") AS (
                SELECT MIN("Host") FROM "RequestLog"
                UNION ALL
                SELECT (SELECT MIN(r."Host") FROM "RequestLog" AS r WHERE r."Host" > h."Host") FROM "Hosts" AS h WHERE h."Host" IS NOT NULL
                LIMIT {0}
            )
            SELECT h."Host" AS "Host", (SELECT MAX(r."Timestamp") FROM "RequestLog" AS r WHERE r."Host" = h."Host") AS "LastAt"
            FROM "Hosts" AS h WHERE h."Host" IS NOT NULL ORDER BY h."Host"
            """, limit + 1).ToListAsync(ct);

    internal sealed class HostRow
    {
        public string Host { get; set; } = "";
        public long LastAt { get; set; }
    }

    /// <summary>The time of the oldest stored request (UTC); null without any.</summary>
    public async Task<DateTime?> StoredSinceAsync(CancellationToken ct = default) =>
        await _db.RequestLogs.MinAsync(r => (long?)r.Timestamp, ct) is { } first ? Utc(first) : null;

    /// <summary>
    /// The last 24 hours as 24 bars of one hour each, counted back from now (the last bar ends now), each with its server errors (5xx) and
    /// what the rules refused: the sparkline of the dashboard, whose sum is the exact count of the last 24 hours. One pass in SQL; a request stamped a moment after now
    /// (clocks of Caddy and Matcad) counts in the last bar.
    /// </summary>
    public async Task<IReadOnlyList<TrafficHour>> Last24HoursAsync(CancellationToken ct = default)
    {
        var start = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 24 * Hour;
        var counts = await _db.RequestLogs
            .Where(r => r.Timestamp >= start)
            .GroupBy(r => (r.Timestamp - start) / Hour)
            .Select(g => new { g.Key, Count = g.Count(), Errors = g.Count(r => r.Status >= 500), Refused = g.Count(r => r.Refusal != null) })
            .ToListAsync(ct);

        var hours = new int[24];
        var errors = new int[24];
        var refused = new int[24];
        foreach (var c in counts)
        {
            var i = (int)Math.Min(23, c.Key);
            hours[i] += c.Count;
            errors[i] += c.Errors;
            refused[i] += c.Refused;
        }
        return Enumerable.Range(0, 24).Select(i => new TrafficHour(Utc(start + i * Hour), hours[i], errors[i], refused[i])).ToList();
    }

    /// <summary>The host with the most 5xx answers of the last 24 hours, with their number (the dashboard's figure says where they come from).</summary>
    public Task<TrafficCount?> TopServerErrorHostAsync(CancellationToken ct = default)
    {
        var start = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 24 * Hour;
        return _db.RequestLogs
            .Where(r => r.Timestamp >= start && r.Status >= 500)
            .GroupBy(r => r.Host)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key)
            .Select(g => new TrafficCount(g.Key, g.Count()))
            .FirstOrDefaultAsync(ct);
    }
}

/// <summary>One hour of <see cref="RequestLogQueries.Last24HoursAsync"/>: <see cref="At"/> is the UTC instant it starts.</summary>
public sealed record TrafficHour(DateTime At, int Count, int ServerErrors, int Refused);
