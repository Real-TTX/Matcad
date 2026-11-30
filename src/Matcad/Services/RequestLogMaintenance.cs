using System.Linq.Expressions;
using Matcad.Data;
using Microsoft.EntityFrameworkCore;

namespace Matcad.Services;

/// <summary>
/// Deleting from the request log without letting the database file grow: in batches (each its own short transaction, so the WAL stays
/// small and the ingest is never blocked for long), then the WAL truncated and freed pages given back to the disk.
/// </summary>
public static class RequestLogMaintenance
{
    internal const int BatchRows = 20_000;

    /// <summary>Deletes the rows that match, the oldest first, in batches. Returns how many were deleted.</summary>
    public static async Task<long> DeleteAsync(MatcadDbContext db, Expression<Func<RequestLog, bool>> where, CancellationToken ct = default)
    {
        long total = 0;
        int deleted;
        do
        {
            deleted = await db.RequestLogs.Where(where).OrderBy(r => r.Id).Take(BatchRows).ExecuteDeleteAsync(ct);
            total += deleted;
        } while (deleted == BatchRows && !ct.IsCancellationRequested);
        return total;
    }

    /// <summary>
    /// After a retention run: the WAL is folded into the database and truncated, free pages go back to the disk once they are more than a
    /// tenth of the file (incremental auto-vacuum, set up at the start), and SQLite refreshes its statistics where they are stale.
    /// </summary>
    public static async Task TidyAsync(MatcadDbContext db, CancellationToken ct = default)
    {
        await db.Database.ExecuteSqlRawAsync("PRAGMA wal_checkpoint(TRUNCATE);", ct);
        var free = await db.Database.SqlQueryRaw<long>("SELECT freelist_count AS Value FROM pragma_freelist_count()").SingleAsync(ct);
        var pages = await db.Database.SqlQueryRaw<long>("SELECT page_count AS Value FROM pragma_page_count()").SingleAsync(ct);
        if (free > pages / 10)
        {
            await db.Database.ExecuteSqlRawAsync("PRAGMA incremental_vacuum;", ct);
            await db.Database.ExecuteSqlRawAsync("PRAGMA wal_checkpoint(TRUNCATE);", ct);
        }
        await db.Database.ExecuteSqlRawAsync("PRAGMA optimize;", ct);
    }

    /// <summary>Deletes every stored request (Settings, "Delete the stored requests") and shrinks the file. Returns how many rows went.</summary>
    public static async Task<long> ClearAsync(MatcadDbContext db, CancellationToken ct = default)
    {
        var deleted = await DeleteAsync(db, _ => true, ct);
        // VACUUM writes the new file through the WAL: truncate that afterwards.
        await db.Database.ExecuteSqlRawAsync("VACUUM;", ct);
        await db.Database.ExecuteSqlRawAsync("PRAGMA wal_checkpoint(TRUNCATE);", ct);
        return deleted;
    }
}
