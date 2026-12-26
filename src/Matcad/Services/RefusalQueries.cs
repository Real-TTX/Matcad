using Matcad.Data;
using Microsoft.EntityFrameworkCore;

namespace Matcad.Services;

/// <summary>What the page "Blocked" filters by. Range: 24h, 7d, 30d or all; Reason: a code of <see cref="Refusals"/>; the rest exactly as stored.</summary>
public sealed record RefusalFilter(string Range, string? Country = null, string? Reason = null, string? Host = null, string? Client = null);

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
    public IReadOnlyList<TrafficCount> Reasons { get; init; } = [];
    /// <summary>Every country, the most refused first.</summary>
    public IReadOnlyList<RefusedCountry> Countries { get; init; } = [];
    public IReadOnlyList<TrafficCount> TopHosts { get; init; } = [];
    public IReadOnlyList<TrafficCount> TopPaths { get; init; } = [];
    public IReadOnlyList<RefusedClient> TopClients { get; init; } = [];
    public IReadOnlyList<RefusedRequest> Recent { get; init; } = [];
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

    /// <summary>The time of the oldest stored request, refused or not: how far back the page can look. Null without any.</summary>
    public async Task<DateTime?> StoredSinceAsync(CancellationToken ct = default) =>
        await db.RequestLogs.MinAsync(r => (long?)r.Timestamp, ct) is { } first ? Utc(first) : null;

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
        var from = RequestLogQueries.StartOf(filter.Range, now);

        IQueryable<RequestLog> all = db.RequestLogs.AsNoTracking();
        if (from is { } f) all = all.Where(r => r.Timestamp >= f);
        if (Text(filter.Host) is { } host) all = all.Where(r => r.Host == host.ToLowerInvariant());

        var q = all.Where(r => r.Refusal != null);
        if (Text(filter.Country) is { } country) q = q.Where(r => r.Country == country.ToUpperInvariant());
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
        if (totals is not { Total: > 0 }) return new RefusalStatistics { Requests = requests };

        var countries = await q.GroupBy(r => r.Country)
            .Select(g => new { g.Key, Count = g.Count(), Clients = g.Select(r => r.RemoteIp).Distinct().Count(), Last = g.Max(r => r.Timestamp) })
            .OrderByDescending(c => c.Count).ToListAsync(ct);
        // The same countries among the requests that were let through: a country can be refused on one host and welcome on another.
        var codes = countries.Where(c => c.Key != null).Select(c => c.Key!).ToList();
        var passed = await all.Where(r => r.Refusal == null && r.Country != null && codes.Contains(r.Country))
            .GroupBy(r => r.Country!).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(c => c.Key, c => c.Count, ct);
        var clients = await q.GroupBy(r => new { r.RemoteIp, r.Country })
            .Select(g => new { g.Key.RemoteIp, g.Key.Country, Count = g.Count(), Hosts = g.Select(r => r.Host).Distinct().Count(), Last = g.Max(r => r.Timestamp) })
            .OrderByDescending(c => c.Count).Take(Top).ToListAsync(ct);
        var recent = await q.OrderByDescending(r => r.Timestamp).Take(25)
            .Select(r => new { r.Timestamp, r.Refusal, r.Host, r.Method, r.Path, r.RemoteIp, r.Country }).ToListAsync(ct);
        var (series, unit) = await RequestLogQueries.SeriesAsync(q, from ?? totals.First, now.ToUnixTimeMilliseconds(), ct);

        return new RefusalStatistics
        {
            Total = totals.Total,
            Requests = requests,
            DistinctClients = totals.Clients,
            DistinctHosts = totals.Hosts,
            LastAt = Utc(totals.Last),
            Series = series,
            SeriesUnit = unit,
            Reasons = await RequestLogQueries.TopAsync(q.GroupBy(r => r.Refusal!), ct),
            Countries = countries.Select(c => new RefusedCountry(c.Key, c.Count, c.Clients, c.Key == null ? 0 : passed.GetValueOrDefault(c.Key), Utc(c.Last))).ToList(),
            TopHosts = await RequestLogQueries.TopAsync(q.GroupBy(r => r.Host), ct),
            TopPaths = await RequestLogQueries.TopAsync(q.GroupBy(r => r.Path), ct),
            TopClients = clients.Select(c => new RefusedClient(c.RemoteIp, c.Country, c.Count, c.Hosts, Utc(c.Last))).ToList(),
            Recent = recent.Select(r => new RefusedRequest(Utc(r.Timestamp), r.Refusal!, r.Host, r.Method, r.Path, r.RemoteIp, r.Country)).ToList(),
        };
    }

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static DateTime Utc(long timestamp) => DateTimeOffset.FromUnixTimeMilliseconds(timestamp).UtcDateTime;
}
