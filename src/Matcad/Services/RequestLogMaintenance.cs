using System.Linq.Expressions;
using Matcad.Data;
using Microsoft.Data.Sqlite;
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
    /// tenth of the file (incremental auto-vacuum, set up at the start), and SQLite refreshes its statistics where they are stale. A database
    /// whose start lacked the disk space for the switch to incremental auto-vacuum keeps its free pages for new rows until a later start manages it.
    /// </summary>
    public static async Task TidyAsync(MatcadDbContext db, CancellationToken ct = default)
    {
        await db.Database.ExecuteSqlRawAsync("PRAGMA wal_checkpoint(TRUNCATE);", ct);
        if (await IsIncrementalAsync(db, ct))
        {
            var free = await db.Database.SqlQueryRaw<long>("SELECT freelist_count AS Value FROM pragma_freelist_count()").SingleAsync(ct);
            var pages = await db.Database.SqlQueryRaw<long>("SELECT page_count AS Value FROM pragma_page_count()").SingleAsync(ct);
            if (free > pages / 10)
            {
                await db.Database.ExecuteSqlRawAsync("PRAGMA incremental_vacuum;", ct);
                await db.Database.ExecuteSqlRawAsync("PRAGMA wal_checkpoint(TRUNCATE);", ct);
            }
        }
        await db.Database.ExecuteSqlRawAsync("PRAGMA optimize;", ct);
    }

    /// <summary>
    /// Deletes every stored request (Settings, "Delete the stored requests") and shrinks the file. Returns how many rows went. The rows are gone
    /// whatever follows: the VACUUM that rebuilds the (now small) file also finishes the switch to incremental auto-vacuum that a start lacked
    /// the disk space for. Should it fail all the same (the disk is full to the last byte), the free pages are given back the incremental way
    /// where that is on, else new rows use them again.
    /// </summary>
    public static async Task<long> ClearAsync(MatcadDbContext db, CancellationToken ct = default)
    {
        var deleted = await DeleteAsync(db, _ => true, ct);
        // One command, so both run on the same connection: the mode is only remembered by the connection until its VACUUM.
        if (!await TryExecuteAsync(db, "PRAGMA auto_vacuum=INCREMENTAL; VACUUM;", ct) && await IsIncrementalAsync(db, ct))
            await TryExecuteAsync(db, "PRAGMA incremental_vacuum;", ct);
        // VACUUM writes the new file through the WAL: truncate that afterwards.
        await TryExecuteAsync(db, "PRAGMA wal_checkpoint(TRUNCATE);", ct);
        return deleted;
    }

    private static async Task<bool> IsIncrementalAsync(MatcadDbContext db, CancellationToken ct) =>
        await db.Database.SqlQueryRaw<long>("SELECT auto_vacuum AS Value FROM pragma_auto_vacuum()").SingleAsync(ct) == 2;

    /// <summary>A statement that only gives space back: false when SQLite refuses it (a full disk, a busy database), which changes nothing.</summary>
    private static async Task<bool> TryExecuteAsync(MatcadDbContext db, string sql, CancellationToken ct)
    {
        try
        {
            await db.Database.ExecuteSqlRawAsync(sql, ct);
            return true;
        }
        catch (SqliteException)
        {
            return false;
        }
    }
}
