using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Matcad.Data.Migrations
{
    /// <summary>
    /// The request log becomes a lean log table: no audit columns, the time as UTC unix milliseconds (INTEGER), a country, and an index on
    /// (Timestamp, Status) in place of the one on Timestamp. Written by hand: EF rebuilds a SQLite table with a plain INSERT ... SELECT, which
    /// would copy the TEXT dates into the INTEGER column unchanged (SQLite keeps them as text), and every comparison and bucket by time would
    /// silently go wrong. The rows are converted on the way: the time, the host in lower case, the path without its query string (tokens live
    /// there), the lengths the ingest keeps to. Runs in the migration's transaction: a stop half-way changes nothing.
    /// </summary>
    public partial class LeanRequestLog : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                CREATE TABLE "RequestLogLean" (
                    "Id" INTEGER NOT NULL CONSTRAINT "PkRequestLog" PRIMARY KEY AUTOINCREMENT,
                    "Timestamp" INTEGER NOT NULL,
                    "Host" TEXT NOT NULL,
                    "Method" TEXT NOT NULL,
                    "Path" TEXT NOT NULL,
                    "Status" INTEGER NOT NULL,
                    "DurationMs" REAL NOT NULL,
                    "RemoteIp" TEXT NOT NULL,
                    "Country" TEXT NULL
                );
                """);
            // julianday() reads the 'yyyy-MM-dd HH:mm:ss.fffffff' EF wrote; 2440587.5 is 1970-01-01 as a Julian day. A row whose time cannot be
            // read is dropped (it could never be found by time again).
            migrationBuilder.Sql("""
                INSERT INTO "RequestLogLean" ("Id", "Timestamp", "Host", "Method", "Path", "Status", "DurationMs", "RemoteIp")
                SELECT "Id", CAST(ROUND((julianday("Timestamp") - 2440587.5) * 86400000) AS INTEGER), lower(substr("Host", 1, 255)), substr("Method", 1, 16),
                       substr(CASE WHEN instr("Path", '?') > 0 THEN substr("Path", 1, instr("Path", '?') - 1) ELSE "Path" END, 1, 512),
                       "Status", "DurationMs", substr("RemoteIp", 1, 45)
                FROM "RequestLog" WHERE julianday("Timestamp") IS NOT NULL;
                """);
            migrationBuilder.Sql("""DROP TABLE "RequestLog";""");
            migrationBuilder.Sql("""ALTER TABLE "RequestLogLean" RENAME TO "RequestLog";""");

            // Index names are global in SQLite: created after the old table (and its indexes) went.
            migrationBuilder.CreateIndex(
                name: "IxRequestLogHostTimestamp",
                table: "RequestLog",
                columns: new[] { "Host", "Timestamp" });

            migrationBuilder.CreateIndex(
                name: "IxRequestLogTimestampStatus",
                table: "RequestLog",
                columns: new[] { "Timestamp", "Status" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Back to the table of InitialCreate; the time of the row is its CreateDate too (the original one is gone), the country is dropped.
            migrationBuilder.Sql("""
                CREATE TABLE "RequestLogWide" (
                    "Id" INTEGER NOT NULL CONSTRAINT "PkRequestLog" PRIMARY KEY AUTOINCREMENT,
                    "Host" TEXT NOT NULL,
                    "Path" TEXT NOT NULL,
                    "Method" TEXT NOT NULL,
                    "Status" INTEGER NOT NULL,
                    "RemoteIp" TEXT NOT NULL,
                    "DurationMs" REAL NOT NULL,
                    "Timestamp" TEXT NOT NULL,
                    "CreateDate" TEXT NOT NULL,
                    "CreateUserId" INTEGER NULL,
                    "UpdateDate" TEXT NULL,
                    "UpdateUserId" INTEGER NULL
                );
                """);
            migrationBuilder.Sql("""
                INSERT INTO "RequestLogWide" ("Id", "Host", "Path", "Method", "Status", "RemoteIp", "DurationMs", "Timestamp", "CreateDate")
                SELECT "Id", "Host", "Path", "Method", "Status", "RemoteIp", "DurationMs",
                       strftime('%Y-%m-%d %H:%M:%f', "Timestamp" / 1000.0, 'unixepoch'), strftime('%Y-%m-%d %H:%M:%f', "Timestamp" / 1000.0, 'unixepoch')
                FROM "RequestLog";
                """);
            migrationBuilder.Sql("""DROP TABLE "RequestLog";""");
            migrationBuilder.Sql("""ALTER TABLE "RequestLogWide" RENAME TO "RequestLog";""");

            migrationBuilder.CreateIndex(
                name: "IxRequestLogHostTimestamp",
                table: "RequestLog",
                columns: new[] { "Host", "Timestamp" });

            migrationBuilder.CreateIndex(
                name: "IxRequestLogTimestamp",
                table: "RequestLog",
                column: "Timestamp");
        }
    }
}
