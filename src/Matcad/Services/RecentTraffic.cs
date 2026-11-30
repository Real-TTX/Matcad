using System.Collections.Concurrent;

namespace Matcad.Services;

/// <summary>
/// What the access log said lately, kept in memory and fed by the ingest whenever Caddy logs (the stored history or the live log on):
/// the last access per host and the hosts whose upstream could not be reached (502/504). So the dashboard and the platform tile work
/// with the stored history switched off too. Hosts come from the Host header of any visitor, so both maps are bounded.
/// </summary>
public sealed class RecentTraffic
{
    /// <summary>More hosts than this (a scanner that makes up names) and the oldest are forgotten.</summary>
    internal const int MaxHosts = 5000;

    private readonly ConcurrentDictionary<string, long> _lastAccess = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _lastUpstreamError = new(StringComparer.Ordinal);

    /// <summary>One request: <paramref name="host"/> as stored (lower case), <paramref name="timestamp"/> in UTC unix milliseconds.</summary>
    public void Record(string host, long timestamp, int status)
    {
        Raise(_lastAccess, host, timestamp);
        if (status is 502 or 504) Raise(_lastUpstreamError, host, timestamp);
    }

    /// <summary>The last access per host (UTC unix milliseconds).</summary>
    public IReadOnlyDictionary<string, long> LastAccess => new Dictionary<string, long>(_lastAccess, StringComparer.Ordinal);

    /// <summary>The hosts that had a 502 or 504 since <paramref name="since"/> (UTC unix milliseconds).</summary>
    public IReadOnlyCollection<string> UpstreamErrorHosts(long since) =>
        _lastUpstreamError.Where(e => e.Value >= since).Select(e => e.Key).ToList();

    private static void Raise(ConcurrentDictionary<string, long> map, string host, long timestamp)
    {
        map.AddOrUpdate(host, timestamp, (_, known) => Math.Max(known, timestamp));
        if (map.Count > MaxHosts) Trim(map);
    }

    private static void Trim(ConcurrentDictionary<string, long> map)
    {
        // Keep the three quarters that were seen last; rare (only when a flood of names arrives), so a sort is fine.
        foreach (var (host, _) in map.OrderBy(e => e.Value).Take(map.Count - MaxHosts * 3 / 4).ToList())
            map.TryRemove(host, out _);
    }
}
