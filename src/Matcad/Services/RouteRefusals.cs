using Matcad.Data;
using Microsoft.EntityFrameworkCore;

namespace Matcad.Services;

/// <summary>How many requests of one host Matcad's rules refused lately, for the page of its route (the page "Blocked" shows them).</summary>
public sealed class RouteRefusals(MatcadDbContext db)
{
    /// <summary>The range of the page "Blocked" that the number belongs to.</summary>
    public const string Range = "7d";

    /// <summary>One count over the partial index of the refused requests (<c>IxRequestLogRefused</c>).</summary>
    public Task<int> CountAsync(string host, CancellationToken ct = default)
    {
        var from = RequestLogQueries.StartOf(Range, DateTimeOffset.UtcNow) ?? 0;
        var name = host.Trim().ToLowerInvariant();
        return db.RequestLogs.CountAsync(r => r.Refusal != null && r.Timestamp >= from && r.Host == name, ct);
    }
}
