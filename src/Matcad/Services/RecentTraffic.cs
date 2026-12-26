using System.Collections.Concurrent;

namespace Matcad.Services;

/// <summary>
/// What the access log said lately, kept in memory and fed by the ingest whenever Caddy logs (the stored history or the live log on):
/// the last access per host, the hosts whose upstream could not be reached (502/504) and the last answer per host. So the dashboard, the routes
/// list and the platform tile work with the stored history switched off too. Hosts come from the Host header of any visitor, so every map is bounded.
/// </summary>
public sealed class RecentTraffic
{
    /// <summary>More hosts than this (a scanner that makes up names) and the oldest are forgotten.</summary>
    internal const int MaxHosts = 5000;

    private readonly ConcurrentDictionary<string, long> _lastAccess = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _lastUpstreamError = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (long At, int Status)> _lastAnswer = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (long At, int Status)> _lastAnswerBehindLogin = new(StringComparer.Ordinal);

    /// <summary>One request: <paramref name="host"/> as stored (lower case), <paramref name="timestamp"/> in UTC unix milliseconds;
    /// <paramref name="refusal"/> when a rule of Matcad turned it away (<see cref="Refusals"/>); <paramref name="path"/> tells the pages of a login.</summary>
    public void Record(string host, long timestamp, int status, string? refusal = null, string? path = null)
    {
        _lastAccess.AddOrUpdate(host, timestamp, (_, known) => Math.Max(known, timestamp));
        Trim(_lastAccess, at => at);
        if (IsUpstreamError(status))
        {
            _lastUpstreamError.AddOrUpdate(host, timestamp, (_, known) => Math.Max(known, timestamp));
            Trim(_lastUpstreamError, at => at);
        }
        if (!SaysSomethingAboutTheTarget(status, refusal)) return;
        Keep(_lastAnswer);
        if (!CouldBeTheLogin(status, path)) Keep(_lastAnswerBehindLogin);

        void Keep(ConcurrentDictionary<string, (long At, int Status)> map)
        {
            map.AddOrUpdate(host, (timestamp, status), (_, known) => known.At > timestamp ? known : (timestamp, status));
            Trim(map, answer => answer.At);
        }
    }

    /// <summary>Caddy could not reach the upstream (502 Bad Gateway) or waited in vain (504 Gateway Timeout).</summary>
    public static bool IsUpstreamError(int status) => status is 502 or 504;

    /// <summary>Not a refusal and not Caddy's own way from HTTP to HTTPS (308): neither has asked the target, so neither says that it is back.</summary>
    public static bool SaysSomethingAboutTheTarget(int status, string? refusal) => refusal is null && status != 308;

    /// <summary>On a route with a login: the way to it (302), its refusal (401) or its pages. The target was not asked, so it may still be down.</summary>
    public static bool CouldBeTheLogin(int status, string? path) => status is 302 or 401 || path?.StartsWith("/auth/", StringComparison.Ordinal) == true;

    /// <summary>The last access per host (UTC unix milliseconds).</summary>
    public IReadOnlyDictionary<string, long> LastAccess => new Dictionary<string, long>(_lastAccess, StringComparer.Ordinal);

    /// <summary>The hosts that had a 502 or 504 since <paramref name="since"/> (UTC unix milliseconds).</summary>
    public IReadOnlyCollection<string> UpstreamErrorHosts(long since) =>
        _lastUpstreamError.Where(e => e.Value >= since).Select(e => e.Key).ToList();

    /// <summary>The same hosts with the time (UTC) of their last 502 or 504, the latest first: for a page that names them.</summary>
    public IReadOnlyList<(string Host, DateTime At)> UpstreamErrors(long since) =>
        _lastUpstreamError.Where(e => e.Value >= since).OrderByDescending(e => e.Value).ThenBy(e => e.Key, StringComparer.Ordinal)
            .Select(e => (e.Key, DateTimeOffset.FromUnixTimeMilliseconds(e.Value).UtcDateTime)).ToList();

    /// <summary>The last answer per host since <paramref name="since"/> that says something about its target (<see cref="SaysSomethingAboutTheTarget"/>);
    /// <paramref name="behindLogin"/>: without what a login could have answered (<see cref="CouldBeTheLogin"/>).</summary>
    public IReadOnlyDictionary<string, (long At, int Status)> LastAnswers(long since, bool behindLogin = false) =>
        (behindLogin ? _lastAnswerBehindLogin : _lastAnswer).Where(e => e.Value.At >= since).ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal);

    private static void Trim<T>(ConcurrentDictionary<string, T> map, Func<T, long> at)
    {
        if (map.Count <= MaxHosts) return;
        // Keep the three quarters that were seen last; rare (only when a flood of names arrives), so a sort is fine.
        foreach (var (host, _) in map.OrderBy(e => at(e.Value)).Take(map.Count - MaxHosts * 3 / 4).ToList())
            map.TryRemove(host, out _);
    }
}
