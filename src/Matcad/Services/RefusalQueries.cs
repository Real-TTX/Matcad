using Matcad.Data;
using Microsoft.EntityFrameworkCore;

namespace Matcad.Services;

/// <summary>What the page "Blocked" filters by. The time as in <see cref="TrafficFilter"/>; Country: an ISO code, or <see cref="NoCountry"/> for the
/// addresses without one; Reason: a code of <see cref="Refusals"/>; Host: a name or "*.zone"; Client: exactly as stored.</summary>
public sealed record RefusalFilter(string Range, string? Country = null, string? Reason = null, string? Host = null, string? Client = null)
{
    public const string NoCountry = "none";

    public long? From { get; init; }
    public long? To { get; init; }
    public IReadOnlyCollection<string> ActiveHosts { get; init; } = [];
    public LogCursor? Before { get; init; }
}

/// <summary>How many requests to a host a kind of rule refused.</summary>
public sealed record RefusedByRule(string Reason, string Host, int Count);

/// <summary>A country with its refused requests. <see cref="Code"/> null = no country is known for the address. <see cref="Passed"/>: the
/// requests of that country in the same time that were let through.</summary>
public sealed record RefusedCountry(string? Code, int Count, int Clients, int Passed, DateTime LastAt);

public sealed record RefusedClient(string Address, string? Country, int Count, int Hosts, DateTime LastAt);

public sealed record RefusedRequest(DateTime At, string Reason, string Host, string Method, string Path, string RemoteIp, string? Country);

/// <summary>The refused requests of one filter.</summary>
public sealed class RefusalStatistics
{
    public int Total { get; init; }
    /// <summary>Every request of the time (and host), refused or not: what the share is of.</summary>
    public long Requests { get; init; }
    public int DistinctClients { get; init; }
    public int DistinctHosts { get; init; }
    public DateTime? LastAt { get; init; }
    public IReadOnlyList<TrafficBucket> Series { get; init; } = [];
    public string SeriesUnit { get; init; } = "hour";
    /// <summary>By reason and host, the most first: which rule it was, only the routes can tell.</summary>
    public IReadOnlyList<RefusedByRule> Rules { get; init; } = [];
    /// <summary>The oldest stored request of all, refused or not: the log reaches no further back.</summary>
    public DateTime? StoredSince { get; init; }
    /// <summary>Every country, the most refused first.</summary>
    public IReadOnlyList<RefusedCountry> Countries { get; init; } = [];
    public IReadOnlyList<TrafficCount> TopHosts { get; init; } = [];
    public IReadOnlyList<TrafficCount> TopPaths { get; init; } = [];
    public IReadOnlyList<RefusedClient> TopClients { get; init; } = [];
    public IReadOnlyList<RefusedRequest> Recent { get; init; } = [];
    public LogCursor? Older { get; init; }
    /// <summary>Where the chosen time starts (UTC unix milliseconds); null = everything that is stored.</summary>
    public long? From { get; init; }
}

/// <summary>The refusals of the last 24 hours for the dashboard: how many, and the country with the most.</summary>
public sealed record RefusalsToday(int Total, TrafficCount? TopCountry);

/// <summary>
/// The questions about the requests that Matcad's rules refused. Every one of them reads the partial index of these rows only
/// (<c>IxRequestLogRefused</c>), so they stay quick in a log of a million requests.
/// </summary>
public sealed class RefusalQueries(MatcadDbContext db)
{
    private const int Top = 10;

    /// <summary>Anything was ever refused (and is still stored).</summary>
    public Task<bool> AnyAsync(CancellationToken ct = default) => db.RequestLogs.AnyAsync(r => r.Refusal != null, ct);

    /// <summary>The names in the request log, for the search.</summary>
    public Task<IReadOnlyList<string>> LoggedHostsAsync(CancellationToken ct = default) => new RequestLogQueries(db).LoggedHostNamesAsync(ct);

    /// <summary>How many were refused in the last 7 days (the span "7d" of the page Blocked), by one rule or at one host when given.</summary>
    public Task<int> CountOfWeekAsync(string? reason = null, string? host = null, CancellationToken ct = default)
    {
        var from = DateTimeOffset.UtcNow.AddDays(-7).ToUnixTimeMilliseconds();
        var q = db.RequestLogs.Where(r => r.Refusal != null && r.Timestamp >= from);
        if (reason != null) q = q.Where(r => r.Refusal == reason);
        if (host?.Trim().ToLowerInvariant() is { } name) q = q.Where(r => r.Host == name);
        return q.CountAsync(ct);
    }

    public async Task<RefusalsToday> TodayAsync(CancellationToken ct = default)
    {
        var from = DateTimeOffset.UtcNow.AddHours(-24).ToUnixTimeMilliseconds();
        var countries = await db.RequestLogs.Where(r => r.Refusal != null && r.Timestamp >= from)
            .GroupBy(r => r.Country).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        var top = countries.Where(c => c.Key != null).OrderByDescending(c => c.Count).ThenBy(c => c.Key, StringComparer.Ordinal).FirstOrDefault();
        return new RefusalsToday(countries.Sum(c => c.Count), top == null ? null : new TrafficCount(top.Key!, top.Count));
    }

    public async Task<RefusalStatistics> StatisticsAsync(RefusalFilter filter, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var period = LogPeriod.Of(filter.Range, filter.From, filter.To);
        var from = period.Start(now);
        var stored = await db.RequestLogs.MinAsync(r => (long?)r.Timestamp, ct);
        DateTime? storedSince = stored is { } s ? Utc(s) : null;

        IQueryable<RequestLog> all = db.RequestLogs.AsNoTracking();
        if (from is { } f) all = all.Where(r => r.Timestamp >= f);
        if (period.To is { } to) all = all.Where(r => r.Timestamp < to);
        var q = all.Where(r => r.Refusal != null);
        if (Text(filter.Host) is { } host)
        {
            var logged = await LoggedHostsAsync(ct);
            all = RequestLogQueries.OfHost(all, host, filter.ActiveHosts, logged);
            q = RequestLogQueries.OfHost(q, host, filter.ActiveHosts, logged, rare: true);
        }
        if (Text(filter.Country) is { } country)
            q = country == RefusalFilter.NoCountry ? q.Where(r => r.Country == null) : q.Where(r => r.Country == country.ToUpperInvariant());
        if (Text(filter.Reason) is { } reason) q = q.Where(r => r.Refusal == reason);
        if (Text(filter.Client) is { } client) q = q.Where(r => r.RemoteIp == client);

        var totals = await q.GroupBy(_ => 1).Select(g => new
        {
            Total = g.Count(),
            Clients = g.Select(r => r.RemoteIp).Distinct().Count(),
            Hosts = g.Select(r => r.Host).Distinct().Count(),
            First = g.Min(r => r.Timestamp),
            Last = g.Max(r => r.Timestamp),
        }).FirstOrDefaultAsync(ct);
        var requests = await all.LongCountAsync(ct);
        if (totals is not { Total: > 0 }) return new RefusalStatistics { Requests = requests, StoredSince = storedSince, From = from };

        var countries = await q.GroupBy(r => r.Country)
            .Select(g => new { g.Key, Count = g.Count(), Clients = g.Select(r => r.RemoteIp).Distinct().Count(), Last = g.Max(r => r.Timestamp) })
            .OrderByDescending(c => c.Count).ToListAsync(ct);
        // The same countries among the requests that were let through: a country can be refused on one host and welcome on another.
        var codes = countries.Where(c => c.Key != null).Select(c => c.Key!).ToList();
        var passed = await all.Where(r => r.Refusal == null && r.Country != null && codes.Contains(r.Country))
            .GroupBy(r => r.Country!).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(c => c.Key, c => c.Count, ct);
        var clients = await q.GroupBy(r => r.RemoteIp)
            .Select(g => new { RemoteIp = g.Key, Count = g.Count(), Hosts = g.Select(r => r.Host).Distinct().Count(), Last = g.Max(r => r.Timestamp) })
            .OrderByDescending(c => c.Count).Take(Top).ToListAsync(ct);
        // The country an address has now: a new database can move it, and countries may have been switched on later.
        var addresses = clients.Select(c => c.RemoteIp).ToList();
        var countryOf = (await q.Where(r => r.Country != null && addresses.Contains(r.RemoteIp)).GroupBy(r => new { r.RemoteIp, r.Country })
                .Select(g => new { g.Key.RemoteIp, g.Key.Country, Last = g.Max(r => r.Timestamp) }).ToListAsync(ct))
            .GroupBy(c => c.RemoteIp).ToDictionary(g => g.Key, g => g.MaxBy(c => c.Last)!.Country);
        var older = q;
        if (filter.Before is { } before) older = q.Where(r => r.Timestamp < before.Timestamp || (r.Timestamp == before.Timestamp && r.Id < before.Id));
        var recent = await older.OrderByDescending(r => r.Timestamp).ThenByDescending(r => r.Id).Take(RequestLogQueries.RecentRows + 1)
            .Select(r => new { r.Id, r.Timestamp, r.Refusal, r.Host, r.Method, r.Path, r.RemoteIp, r.Country }).ToListAsync(ct);
        var (series, unit) = await RequestLogQueries.SeriesAsync(q, RequestLogQueries.SeriesStart(period, from, stored, totals.First), RequestLogQueries.SeriesEnd(period, now), ct);
        var rules = await q.GroupBy(r => new { r.Refusal, r.Host }).Select(g => new { g.Key.Refusal, g.Key.Host, Count = g.Count() }).ToListAsync(ct);

        return new RefusalStatistics
        {
            Total = totals.Total,
            Requests = requests,
            DistinctClients = totals.Clients,
            DistinctHosts = totals.Hosts,
            LastAt = Utc(totals.Last),
            Series = series,
            SeriesUnit = unit,
            StoredSince = storedSince,
            From = from,
            Rules = rules.OrderByDescending(r => r.Count).ThenBy(r => r.Host, StringComparer.Ordinal).Select(r => new RefusedByRule(r.Refusal!, r.Host, r.Count)).ToList(),
            Countries = countries.Select(c => new RefusedCountry(c.Key, c.Count, c.Clients, c.Key == null ? 0 : passed.GetValueOrDefault(c.Key), Utc(c.Last))).ToList(),
            TopHosts = await RequestLogQueries.TopAsync(q.GroupBy(r => r.Host), ct),
            TopPaths = await RequestLogQueries.TopAsync(q.GroupBy(r => r.Path), ct),
            TopClients = clients.Select(c => new RefusedClient(c.RemoteIp, countryOf.GetValueOrDefault(c.RemoteIp), c.Count, c.Hosts, Utc(c.Last))).ToList(),
            Older = recent.Count > RequestLogQueries.RecentRows ? new LogCursor(recent[^2].Timestamp, recent[^2].Id) : null,
            Recent = recent.Take(RequestLogQueries.RecentRows).Select(r => new RefusedRequest(Utc(r.Timestamp), r.Refusal!, r.Host, r.Method, r.Path, r.RemoteIp, r.Country)).ToList(),
        };
    }

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static DateTime Utc(long timestamp) => DateTimeOffset.FromUnixTimeMilliseconds(timestamp).UtcDateTime;
}
