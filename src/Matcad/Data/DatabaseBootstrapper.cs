using System.Reflection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Matcad.Data;

/// <summary>
/// Brings the SQLite database to the current schema at startup: EF migrations for new and existing
/// databases, plus a one-time upgrade of databases created by Matcad 0.5.0 and earlier (created with
/// <c>EnsureCreated</c>, plural table names, no migration history, underscore index names; a build with the sign-in through
/// MatIdentity from before the migrations also had <c>ExternalSubject</c> and <c>IdToken</c> there, which are carried over).
/// What only helps (the copy before the request log is converted, the switch to incremental auto-vacuum) never stops the start: without
/// the disk space for it, or when it fails, a warning says so and Matcad starts all the same.
/// </summary>
public static class DatabaseBootstrapper
{
    // Fixed statements (no values from outside), in the order the tables can be renamed and dropped.
    private static readonly string[] RenameLegacyTables =
    [
        "ALTER TABLE \"Users\" RENAME TO \"LegacyUsers\"",
        "ALTER TABLE \"UserSessions\" RENAME TO \"LegacyUserSessions\"",
        "ALTER TABLE \"RequestLogs\" RENAME TO \"LegacyRequestLogs\""
    ];
    private static readonly string[] DropLegacyTables =
    [
        "DROP TABLE \"LegacyRequestLogs\"",
        "DROP TABLE \"LegacyUserSessions\"",
        "DROP TABLE \"LegacyUsers\""
    ];

    /// <summary>The ending of the copy of the database made before the migration LeanRequestLog, next to the file: <c>matcad.db.pre-LeanRequestLog</c>.</summary>
    public const string PreLeanRequestLogSuffix = ".pre-LeanRequestLog";

    private static readonly string LeanRequestLogId = typeof(Migrations.LeanRequestLog).GetCustomAttribute<MigrationAttribute>()!.Id;

    private const long MiB = 1024 * 1024;

    public static Task InitializeAsync(MatcadDbContext db, ILogger logger, CancellationToken ct = default) =>
        InitializeAsync(db, logger, FreeBytesOf, ct);

    /// <param name="freeBytesOf">The free space of the volume that holds a folder, null when it cannot be told (the tests stand in for the disk).</param>
    internal static async Task InitializeAsync(MatcadDbContext db, ILogger logger, Func<string, long?> freeBytesOf, CancellationToken ct = default)
    {
        // WAL keeps the high-volume request log from blocking readers; the mode is stored in the database file.
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", ct);
        var file = await DatabaseFileAsync(db, ct);

        // Before anything changes: a copy for going back to an older version, which cannot read the converted request log.
        if (file != null && await ConvertsRequestLogAsync(db, ct))
            await CopyBeforeLeanRequestLogAsync(db, file, logger, freeBytesOf, ct);

        // Step 1: move old tables out of the way, so the migration can create the new ones.
        if (await TableExistsAsync(db, "Users", ct))
        {
            logger.LogInformation("Upgrading the database created by an older Matcad version.");
            await db.Database.ExecuteSqlRawAsync("PRAGMA wal_checkpoint(TRUNCATE);", ct);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            foreach (var statement in RenameLegacyTables)
                await db.Database.ExecuteSqlRawAsync(statement, ct);
            await tx.CommitAsync(ct);
        }

        // A process stopped while it migrated leaves EF Core's lock row behind; the migration would wait for it forever.
        if (await MigrationLock.ReleaseStaleAsync(db.Database, ct))
            logger.LogWarning("Removed a stale migration lock left behind by a Matcad that was stopped while it migrated the database.");

        await db.Database.MigrateAsync(ct);

        // Step 2: copy the data over. Runs again after a crash between the steps (the legacy tables are still there).
        if (await TableExistsAsync(db, "LegacyUsers", ct))
            await CopyLegacyDataAsync(db, logger, ct);

        await SwitchToIncrementalAutoVacuumAsync(db, file, logger, freeBytesOf, ct);
    }

    /// <summary>
    /// Incremental auto-vacuum lets the retention of the request log give freed pages back to the disk (RequestLogMaintenance). A new database
    /// gets it at once; an existing file is rebuilt once (one VACUUM), which takes a moment on a large request log and needs free disk space of
    /// about twice what the file holds (a temporary copy, and the new pages in the WAL). It is only an optimisation: without that space, or when
    /// the VACUUM fails, Matcad starts all the same (a failed VACUUM changes nothing), the retention still deletes old rows (their pages are used
    /// again, the file just does not shrink), and the next start tries again - so does "Delete the stored requests" (RequestLogMaintenance.ClearAsync).
    /// </summary>
    private static async Task SwitchToIncrementalAutoVacuumAsync(MatcadDbContext db, string? file, ILogger logger, Func<string, long?> freeBytesOf, CancellationToken ct)
    {
        var autoVacuum = await db.Database.SqlQueryRaw<long>("SELECT auto_vacuum AS Value FROM pragma_auto_vacuum()").SingleAsync(ct);
        if (autoVacuum == 2) return;

        if (file != null)
        {
            var needed = 2 * await LiveBytesAsync(db, ct);
            if (freeBytesOf(Path.GetDirectoryName(file)!) is { } free && free < needed)
            {
                logger.LogWarning("The database is not switched to incremental auto-vacuum yet: that rewrites the file once and needs about {Needed} MB of free disk space, " +
                    "{Free} MB are free. Matcad tries again at the next start; until then old requests are still deleted, the file just does not shrink.",
                    Mb(needed), Mb(free));
                return;
            }
        }

        logger.LogInformation("Switching the database to incremental auto-vacuum (one VACUUM of the file).");
        try
        {
            // One command, so both run on the same connection: the new mode is only remembered by the connection until its VACUUM.
            await db.Database.ExecuteSqlRawAsync("PRAGMA auto_vacuum=INCREMENTAL; VACUUM;", ct);
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
            logger.LogWarning(ex, "The database could not be switched to incremental auto-vacuum (not enough free disk space?). Matcad starts all the same and " +
                "tries again at the next start; until then old requests are still deleted, the file just does not shrink.");
            // A VACUUM that stopped half-way can leave a large WAL behind: its space goes back to the disk now.
            try { await db.Database.ExecuteSqlRawAsync("PRAGMA wal_checkpoint(TRUNCATE);", ct); }
            catch (SqliteException) { /* busy or full: a later checkpoint truncates it */ }
        }
    }

    /// <summary>
    /// The migration LeanRequestLog is still to run on an existing database: its request log is converted, and an older Matcad cannot read the
    /// converted one (its retention would empty it, its ingest would fail on every line). A new database has no request log yet; one of Matcad 0.5.0
    /// and earlier has its old table (<c>RequestLogs</c>).
    /// </summary>
    private static async Task<bool> ConvertsRequestLogAsync(MatcadDbContext db, CancellationToken ct) =>
        (await db.Database.GetPendingMigrationsAsync(ct)).Contains(LeanRequestLogId)
        && (await TableExistsAsync(db, "RequestLog", ct) || await TableExistsAsync(db, "RequestLogs", ct));

    /// <summary>
    /// A copy of the database as it is before the request log is converted (<c>VACUUM INTO</c>, which takes the WAL along), next to it: going back to an
    /// older Matcad image is then a matter of putting it in place of the database. Never stops the start: without the disk space for the copy and the
    /// conversion after it (about twice the request log until its transaction is done), or when the copy fails, a warning says that the way back needs a
    /// copy of the data folder from before the update. A copy left by an earlier start that stopped before the migration is replaced.
    /// </summary>
    private static async Task CopyBeforeLeanRequestLogAsync(MatcadDbContext db, string file, ILogger logger, Func<string, long?> freeBytesOf, CancellationToken ct)
    {
        var copy = file + PreLeanRequestLogSuffix;
        var part = copy + ".part";
        var needed = 3 * await LiveBytesAsync(db, ct);
        if (freeBytesOf(Path.GetDirectoryName(file)!) is { } free && free < needed)
        {
            logger.LogWarning("No copy of the database is made before its request log is converted: the copy and the conversion need about {Needed} MB of free disk " +
                "space, {Free} MB are free. An older Matcad image cannot read the converted request log (it would empty it): to go back to one, restore the data " +
                "folder from a copy made before this update.", Mb(needed), Mb(free));
            return;
        }

        try
        {
            File.Delete(part);
            // The file name goes in as a parameter (VACUUM INTO takes an expression); written under another name first, so a copy is always whole.
            await db.Database.ExecuteSqlRawAsync("VACUUM INTO {0}", [part], ct);
            File.Move(part, copy, overwrite: true);
            logger.LogWarning("This update converts the request log of the database; the database as it was before is copied to {Copy}. An older Matcad image " +
                "cannot read the converted request log (it would empty it): to go back to one, stop Matcad, put the copy in place of {File} and delete the " +
                "files {File}-wal and {File}-shm (what changed after this update is not in the copy). Delete the copy once you stay on this version.",
                copy, file, file, file);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            try { File.Delete(part); } catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { /* replaced next time */ }
            logger.LogWarning(ex, "No copy of the database could be made before its request log is converted. An older Matcad image cannot read the converted " +
                "request log (it would empty it): to go back to one, restore the data folder from a copy made before this update.");
        }
    }

    /// <summary>The file of the database, or null for one without a file (in memory).</summary>
    private static async Task<string?> DatabaseFileAsync(MatcadDbContext db, CancellationToken ct)
    {
        var file = await db.Database.SqlQueryRaw<string>("SELECT file AS Value FROM pragma_database_list WHERE name = 'main'").SingleOrDefaultAsync(ct);
        return string.IsNullOrEmpty(file) ? null : file;
    }

    /// <summary>The bytes of the pages in use (what a VACUUM writes; free pages are left out).</summary>
    private static async Task<long> LiveBytesAsync(MatcadDbContext db, CancellationToken ct)
    {
        var pageSize = await db.Database.SqlQueryRaw<long>("SELECT page_size AS Value FROM pragma_page_size()").SingleAsync(ct);
        var pages = await db.Database.SqlQueryRaw<long>("SELECT page_count AS Value FROM pragma_page_count()").SingleAsync(ct);
        var free = await db.Database.SqlQueryRaw<long>("SELECT freelist_count AS Value FROM pragma_freelist_count()").SingleAsync(ct);
        return Math.Max(0, pages - free) * pageSize;
    }

    /// <summary>The free space of the volume that holds a folder (the data volume of the container), or null when it cannot be told.</summary>
    private static long? FreeBytesOf(string folder)
    {
        try { return new DriveInfo(folder).AvailableFreeSpace; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    private static long Mb(long bytes) => (bytes + MiB - 1) / MiB;

    private static async Task CopyLegacyDataAsync(MatcadDbContext db, ILogger logger, CancellationToken ct)
    {
        var legacyUsers = await db.Database
            .SqlQueryRaw<LegacyUserRow>("SELECT Id, Username, PasswordHash, Role, CreateDate, CreateUserId, UpdateDate, UpdateUserId FROM LegacyUsers")
            .ToListAsync(ct);

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // Usernames used to be case-sensitive; the new unique index is not. Keep both accounts if they only differ in case.
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var legacy in legacyUsers)
        {
            var username = legacy.Username;
            if (!taken.Add(username))
            {
                username = $"{legacy.Username}-{legacy.Id}";
                taken.Add(username);
                logger.LogWarning("User '{Username}' clashes with another user that differs only in case; renamed to '{New}'.", legacy.Username, username);
            }

            // The default admin/admin account has to pick a new password now.
            var mustChange = Services.PasswordHashing.Verify("admin", legacy.PasswordHash);
            await db.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO "User" (Id, Username, PasswordHash, Role, MustChangePassword, CreateDate, CreateUserId, UpdateDate, UpdateUserId)
                VALUES ({legacy.Id}, {username}, {legacy.PasswordHash}, {legacy.Role}, {mustChange}, {legacy.CreateDate}, {legacy.CreateUserId}, {legacy.UpdateDate}, {legacy.UpdateUserId})
                """,
                ct);
        }

        await db.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO UserSession (Id, Token, UserId, ExpiryDate, CreateDate, CreateUserId, UpdateDate, UpdateUserId)
            SELECT Id, Token, UserId, ExpiryDate, CreateDate, CreateUserId, UpdateDate, UpdateUserId FROM LegacyUserSessions
            """, ct);
        // Into the lean table of the migration LeanRequestLog (this runs after all migrations), converted the same way: the TEXT time to UTC
        // unix milliseconds, the host in lower case, the path without its query string.
        await db.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO RequestLog (Id, Timestamp, Host, Method, Path, Status, DurationMs, RemoteIp)
            SELECT Id, CAST(ROUND((julianday(Timestamp) - 2440587.5) * 86400000) AS INTEGER), lower(substr(Host, 1, 255)), substr(Method, 1, 16),
                   substr(CASE WHEN instr(Path, '?') > 0 THEN substr(Path, 1, instr(Path, '?') - 1) ELSE Path END, 1, 512),
                   Status, DurationMs, substr(RemoteIp, 1, 45)
            FROM LegacyRequestLogs WHERE julianday(Timestamp) IS NOT NULL
            """, ct);

        // A build with the sign-in through MatIdentity from before the migrations added these two columns to the old tables.
        if (await ColumnExistsAsync(db, "LegacyUsers", "ExternalSubject", ct))
            await db.Database.ExecuteSqlRawAsync(
                """
                UPDATE "User" SET ExternalSubject = (SELECT l.ExternalSubject FROM LegacyUsers l WHERE l.Id = "User".Id)
                """, ct);
        if (await ColumnExistsAsync(db, "LegacyUserSessions", "IdToken", ct))
            await db.Database.ExecuteSqlRawAsync(
                """
                UPDATE UserSession SET IdToken = (SELECT l.IdToken FROM LegacyUserSessions l WHERE l.Id = UserSession.Id)
                """, ct);

        foreach (var statement in DropLegacyTables)
            await db.Database.ExecuteSqlRawAsync(statement, ct);

        await tx.CommitAsync(ct);
        logger.LogInformation("Database upgrade finished ({Users} users).", legacyUsers.Count);
    }

    private static async Task<bool> TableExistsAsync(MatcadDbContext db, string name, CancellationToken ct) =>
        await db.Database
            .SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM sqlite_master WHERE type = 'table' AND name = {0}", name)
            .SingleAsync(ct) > 0;

    private static async Task<bool> ColumnExistsAsync(MatcadDbContext db, string table, string column, CancellationToken ct) =>
        await db.Database
            .SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM pragma_table_info({0}) WHERE name = {1}", table, column)
            .SingleAsync(ct) > 0;

    private sealed record LegacyUserRow(
        long Id, string Username, string PasswordHash, int Role,
        DateTime CreateDate, long? CreateUserId, DateTime? UpdateDate, long? UpdateUserId);
}
