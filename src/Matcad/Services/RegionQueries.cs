using Matcad.Data;
using Microsoft.EntityFrameworkCore;

namespace Matcad.Services;

/// <summary>What the country rules did, for Settings, Region.</summary>
public sealed class RegionQueries(MatcadDbContext db)
{
    /// <summary>How many requests a country rule (the default or a route's own) refused since then: one count in the partial index of the refusals.</summary>
    public Task<int> BlockedAsync(DateTimeOffset since, CancellationToken ct = default)
    {
        var from = since.ToUnixTimeMilliseconds();
        return db.RequestLogs.CountAsync(r => r.Refusal == Refusals.Country && r.Timestamp >= from, ct);
    }
}
