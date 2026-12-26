using Matcad.Config;
using Matcad.Data;
using Microsoft.EntityFrameworkCore;

namespace Matcad.Services;

/// <summary>A host whose last answer was a 502 or 504 of Caddy: its target could not be reached. <paramref name="At"/> in UTC.</summary>
public sealed record TargetFailure(string Host, DateTime At, int Status);

/// <summary>
/// Which hosts do not reach their target right now, from the access log: the last answer of the last hour (<see cref="ProxyStatusService.UpstreamErrorWindow"/>)
/// was a 502 or 504. One good answer after it clears the host. What the ingest saw since the start counts, and the stored rows reach back past a
/// restart. Nothing is known while both logs are off or for a route that is not logged: then nothing is claimed either.
/// </summary>
public sealed class TargetFailures(MatcadDbContext db, ConfigStore store, RecentTraffic recent)
{
    public async Task<IReadOnlyList<TargetFailure>> NowAsync(CancellationToken ct = default)
    {
        var settings = store.Settings;
        if (!settings.RequestLogEnabled && !settings.LiveLogEnabled) return [];
        var since = DateTimeOffset.UtcNow.Add(-ProxyStatusService.UpstreamErrorWindow).ToUnixTimeMilliseconds();

        var last = new Dictionary<string, (long At, int Status)>(StringComparer.Ordinal);
        if (settings.RequestLogEnabled)
        {
            var errors = await db.RequestLogs.Where(r => r.Timestamp >= since && (r.Status == 502 || r.Status == 504))
                .GroupBy(r => new { r.Host, r.Status }).Select(g => new { g.Key.Host, g.Key.Status, At = g.Max(r => r.Timestamp) }).ToListAsync(ct);
            foreach (var e in errors)
                if (!last.TryGetValue(e.Host, out var known) || known.At < e.At) last[e.Host] = (e.At, e.Status);
            if (last.Count > 0)
            {
                // Only what says something about the target (RecentTraffic.SaysSomethingAboutTheTarget), of the hosts that had an error.
                var hosts = last.Keys.ToList();
                var others = await db.RequestLogs
                    .Where(r => r.Timestamp >= since && r.Refusal == null && r.Status != 308 && r.Status != 502 && r.Status != 504 && hosts.Contains(r.Host))
                    .GroupBy(r => r.Host).Select(g => new { g.Key, At = g.Max(r => r.Timestamp) }).ToListAsync(ct);
                foreach (var o in others)
                    if (o.At > last[o.Key].At) last[o.Key] = (o.At, 200);
            }
        }
        foreach (var (host, answer) in recent.LastAnswers(since))
            if (!last.TryGetValue(host, out var known) || answer.At >= known.At) last[host] = answer;

        return last.Where(e => RecentTraffic.IsUpstreamError(e.Value.Status))
            .Select(e => new TargetFailure(e.Key, DateTimeOffset.FromUnixTimeMilliseconds(e.Value.At).UtcDateTime, e.Value.Status))
            .OrderByDescending(f => f.At).ThenBy(f => f.Host, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// The latest failure of each route that serves one of the hosts (a wildcard route: the names that have no route of their own). A route that was
    /// saved after the failure starts over: its target may be another one.
    /// </summary>
    public static IReadOnlyDictionary<RouteConfig, TargetFailure> ByRoute(IReadOnlyList<RouteConfig> routes, IEnumerable<TargetFailure> failures)
    {
        var active = routes.Where(r => r.Enabled && !r.IsPassthrough).ToList();
        var byRoute = new Dictionary<RouteConfig, TargetFailure>(ReferenceEqualityComparer.Instance);
        foreach (var failure in failures)
        {
            if (RouteLookup.Of(active, failure.Host) is not { } route || failure.At <= (route.UpdateDate ?? route.CreateDate)) continue;
            if (!byRoute.TryGetValue(route, out var known) || known.At < failure.At) byRoute[route] = failure;
        }
        return byRoute;
    }
}
