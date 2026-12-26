using Matcad.Config;
using Matcad.Data;
using Microsoft.EntityFrameworkCore;

namespace Matcad.Services;

/// <summary>A host whose last answer was a 502 or 504 of Caddy: its target could not be reached. <paramref name="At"/> in UTC.</summary>
public sealed record TargetFailure(string Host, DateTime At, int Status);

/// <summary>The last answer of a host that says something about its target. <paramref name="MaybeLogin"/>: on a route with a login it could be the
/// login that answered (<see cref="RecentTraffic.CouldBeTheLogin"/>).</summary>
public sealed record TargetAnswer(string Host, DateTime At, int Status, bool MaybeLogin = false);

/// <summary>
/// Which routes do not reach their target right now, from the access log: the last answer of the last hour (<see cref="ProxyStatusService.UpstreamErrorWindow"/>)
/// was a 502 or 504. One good answer after it, on any host of the route, clears it. What the ingest saw since the start counts, and the stored rows
/// reach back past a restart. Nothing is known while both logs are off or for a route that is not logged: then nothing is claimed either.
/// </summary>
public sealed class TargetFailures(MatcadDbContext db, ConfigStore store, RecentTraffic recent)
{
    /// <summary>The failing routes among <paramref name="routes"/> (all of them: a switched-off one still tells whose answer an old line was).</summary>
    public async Task<IReadOnlyDictionary<RouteConfig, TargetFailure>> NowAsync(IReadOnlyList<RouteConfig> routes, CancellationToken ct = default) =>
        ByRoute(routes, await AnswersAsync(ct), store.LeftHosts);

    /// <summary>The last answers per host, with and without those a login could have given. Empty when no host had an error.</summary>
    private async Task<IReadOnlyList<TargetAnswer>> AnswersAsync(CancellationToken ct)
    {
        var settings = store.Settings;
        if (!settings.RequestLogEnabled && !settings.LiveLogEnabled) return [];
        var since = DateTimeOffset.UtcNow.Add(-ProxyStatusService.UpstreamErrorWindow).ToUnixTimeMilliseconds();

        var stored = settings.RequestLogEnabled && await db.RequestLogs.AnyAsync(r => r.Timestamp >= since && (r.Status == 502 || r.Status == 504), ct);
        if (!stored && recent.UpstreamErrorHosts(since).Count == 0) return [];

        var answers = new List<TargetAnswer>();
        void Add(string host, long at, int status, bool login) => answers.Add(new(host, DateTimeOffset.FromUnixTimeMilliseconds(at).UtcDateTime, status, login));
        if (settings.RequestLogEnabled)
        {
            // Only what says something about the target (RecentTraffic.SaysSomethingAboutTheTarget); a few groups per host instead of its rows.
            var rows = await db.RequestLogs.Where(r => r.Timestamp >= since && r.Refusal == null && r.Status != 308)
                .GroupBy(r => new
                {
                    r.Host,
                    Status = r.Status == 502 ? 502 : r.Status == 504 ? 504 : 200,
                    Login = r.Status == 302 || r.Status == 401 || r.Path.StartsWith("/auth/"),
                })
                .Select(g => new { g.Key.Host, g.Key.Status, g.Key.Login, At = g.Max(r => r.Timestamp) }).ToListAsync(ct);
            foreach (var r in rows) Add(r.Host, r.At, r.Status, r.Login);
        }
        foreach (var (host, answer) in recent.LastAnswers(since)) Add(host, answer.At, answer.Status, true);
        foreach (var (host, answer) in recent.LastAnswers(since, behindLogin: true)) Add(host, answer.At, answer.Status, false);
        return answers;
    }

    /// <summary>
    /// The routes whose newest answer is a 502 or 504 (a wildcard route: over all names that have no route of their own). An answer counts only for
    /// the route that gave it: not from before the last save of the route (its target may be another one), nor from before the host left another
    /// route that was switched off, deleted or renamed (<paramref name="left"/>). A route that forwards nothing has no target to fail.
    /// </summary>
    public static IReadOnlyDictionary<RouteConfig, TargetFailure> ByRoute(IReadOnlyList<RouteConfig> routes, IEnumerable<TargetAnswer> answers,
        IReadOnlyDictionary<string, DateTime>? left = null)
    {
        var active = routes.Where(r => r.Enabled && !r.IsPassthrough).ToList();
        var off = routes.Where(r => !r.Enabled && r.ListenPort is not > 0 && !string.IsNullOrWhiteSpace(r.Host))
            .GroupBy(r => r.Host, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Max(r => r.UpdateDate ?? r.CreateDate), StringComparer.OrdinalIgnoreCase);
        var newest = new Dictionary<RouteConfig, TargetAnswer>(ReferenceEqualityComparer.Instance);
        foreach (var answer in answers)
        {
            if (RouteLookup.Of(active, answer.Host) is not { } route || answer.At <= (route.UpdateDate ?? route.CreateDate)) continue;
            if (string.IsNullOrWhiteSpace(route.Upstream) && !route.Locations.Any(l => !string.IsNullOrWhiteSpace(l?.Upstream))) continue;
            if (route.AuthenticationId is > 0 && answer.MaybeLogin && !RecentTraffic.IsUpstreamError(answer.Status)) continue;
            var name = RouteLookup.WithoutPort(answer.Host);
            if (off.TryGetValue(name, out var since) && answer.At <= since) continue;
            if (left != null && left.TryGetValue(name, out since) && answer.At <= since) continue;
            if (!newest.TryGetValue(route, out var known) || known.At < answer.At) newest[route] = answer;
        }
        var failing = new Dictionary<RouteConfig, TargetFailure>(ReferenceEqualityComparer.Instance);
        foreach (var (route, answer) in newest)
            if (RecentTraffic.IsUpstreamError(answer.Status)) failing[route] = new TargetFailure(answer.Host, answer.At, answer.Status);
        return failing;
    }
}
