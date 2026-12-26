using Matcad.Config;
using Matcad.Data;
using Microsoft.EntityFrameworkCore;

namespace Matcad.Services;

/// <summary>
/// Once, at the start that adds the column <see cref="RequestLog.Refusal"/>: names the refusals of the country rule that are already in the
/// request log, so the page "Blocked" does not begin empty. A stored 403 counts as one when Caddy answered it itself (within a few
/// milliseconds: no service was asked) and the rule of its host refuses that country today. The other rules leave no trace in old rows.
/// </summary>
public static class RefusalBackfill
{
    /// <summary>Longer than Caddy ever takes for its own answer, and shorter than most services do.</summary>
    internal const double MaxDurationMs = 2;

    /// <summary>To ask BEFORE the migrations run: an existing request log is about to get the column.</summary>
    public static async Task<bool> IsDueAsync(MatcadDbContext db, CancellationToken ct = default)
    {
        var columns = await db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('RequestLog')").ToListAsync(ct);
        return columns.Contains(nameof(RequestLog.Country)) && !columns.Contains(nameof(RequestLog.Refusal));
    }

    /// <summary>Returns how many rows were named.</summary>
    public static async Task<int> RunAsync(MatcadDbContext db, IReadOnlyList<RouteConfig> routes, MatcadSettings settings, CancellationToken ct = default)
    {
        IQueryable<RequestLog> own = db.RequestLogs
            .Where(r => r.Status == 403 && r.DurationMs < MaxDurationMs && r.Country != null && r.Refusal == null);
        var named = 0;
        // All or nothing: a half named log would look complete.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        foreach (var host in await own.Select(r => r.Host).Distinct().ToListAsync(ct))
        {
            // A host without a route (Docker is not read yet at the start, or the route is gone) had the default rule.
            var route = RouteLookup.Of(routes, host) ?? new RouteConfig { Host = host };
            var (rule, error) = RouteGuards.NormalizeRegion(RouteGuards.EffectiveRegion(route, settings));
            if (error != null || rule == null || rule.Mode is not (RegionModes.Allow or RegionModes.Block)) continue;
            var codes = rule.Countries;
            var rows = own.Where(r => r.Host == host);
            rows = rule.Mode == RegionModes.Allow ? rows.Where(r => !codes.Contains(r.Country!)) : rows.Where(r => codes.Contains(r.Country!));
            named += await rows.ExecuteUpdateAsync(u => u.SetProperty(r => r.Refusal, Refusals.Country), ct);
        }
        await transaction.CommitAsync(ct);
        return named;
    }
}
