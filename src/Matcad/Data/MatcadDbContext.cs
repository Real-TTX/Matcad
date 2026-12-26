using Microsoft.EntityFrameworkCore;

namespace Matcad.Data;

/// <summary>
/// Table, column, index and constraint names are PascalCase (no underscores);
/// tables are singular. Keys and indexes are named explicitly because the EF
/// defaults ("PK_Users", "IX_Users_Username") contain underscores.
/// </summary>
public class MatcadDbContext : DbContext
{
    public MatcadDbContext(DbContextOptions<MatcadDbContext> options) : base(options) { }

    public DbSet<User> Users => Set<User>();
    public DbSet<UserSession> UserSessions => Set<UserSession>();
    public DbSet<RequestLog> RequestLogs => Set<RequestLog>();
    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<User>(e =>
        {
            e.ToTable("User");
            e.HasKey(x => x.Id).HasName("PkUser");
            // NOCASE: "Admin" and "admin" are the same login, and so are e-mail addresses that differ in case.
            e.Property(x => x.Username).HasMaxLength(128).UseCollation("NOCASE");
            e.Property(x => x.Email).HasMaxLength(256).UseCollation("NOCASE");
            e.Property(x => x.PasswordHash).HasMaxLength(100);
            e.Property(x => x.ExternalSubject).HasMaxLength(256);
            e.HasIndex(x => x.Username).IsUnique().HasDatabaseName("IxUserUsername");
            e.HasIndex(x => x.Email).IsUnique().HasDatabaseName("IxUserEmail");
            // SQLite allows several NULLs in a unique index: only users linked with MatIdentity are unique by their subject.
            e.HasIndex(x => x.ExternalSubject).IsUnique().HasDatabaseName("IxUserExternalSubject");
        });

        b.Entity<UserSession>(e =>
        {
            e.ToTable("UserSession");
            e.HasKey(x => x.Id).HasName("PkUserSession");
            e.HasIndex(x => x.Token).IsUnique().HasDatabaseName("IxUserSessionToken");
            e.HasIndex(x => x.ExpiryDate).HasDatabaseName("IxUserSessionExpiryDate");
            e.HasIndex(x => x.UserId).HasDatabaseName("IxUserSessionUserId");
            e.Property(x => x.ExternalSessionId).HasMaxLength(256);
            e.HasIndex(x => x.ExternalSessionId).HasDatabaseName("IxUserSessionExternalSessionId");
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId)
                .HasConstraintName("FkUserSessionUser").OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<RequestLog>(e =>
        {
            e.ToTable("RequestLog");
            e.HasKey(x => x.Id).HasName("PkRequestLog");
            // SQLite does not enforce lengths: the ingest cuts the values to them.
            e.Property(x => x.Host).HasMaxLength(255);
            e.Property(x => x.Method).HasMaxLength(16);
            e.Property(x => x.Path).HasMaxLength(512);
            e.Property(x => x.RemoteIp).HasMaxLength(45);
            e.Property(x => x.Country).HasMaxLength(2).IsFixedLength();
            // Time ranges, the 24 h counts by status, the upstream errors of the last hour and the age retention.
            e.HasIndex(x => new { x.Timestamp, x.Status }).HasDatabaseName("IxRequestLogTimestampStatus");
            // "Latest access per host" and host-filtered statistics.
            e.HasIndex(x => new { x.Host, x.Timestamp }).HasDatabaseName("IxRequestLogHostTimestamp");
            // The page "Blocked" and its figure on the dashboard: only the few refused requests are in it, with what their groups need.
            e.Property(x => x.Refusal).HasMaxLength(16);
            e.HasIndex(x => new { x.Timestamp, x.Refusal, x.Country, x.Host, x.RemoteIp }).HasFilter("\"Refusal\" IS NOT NULL")
                .HasDatabaseName("IxRequestLogRefused");
        });

        b.Entity<AuditEntry>(e =>
        {
            e.ToTable("AuditEntry");
            e.HasKey(x => x.Id).HasName("PkAuditEntry");
            e.Property(x => x.Actor).HasMaxLength(256);
            e.Property(x => x.Kind).HasMaxLength(64);
            e.Property(x => x.Action).HasMaxLength(64);
            e.Property(x => x.Subject).HasMaxLength(512);
            e.HasIndex(x => x.CreateDate).HasDatabaseName("IxAuditEntryCreateDate");
        });
    }
}

/// <summary>Used by the EF tools only (<c>dotnet ef migrations add</c>); the app itself is built by Program.cs.</summary>
public sealed class MatcadDbContextFactory : Microsoft.EntityFrameworkCore.Design.IDesignTimeDbContextFactory<MatcadDbContext>
{
    public MatcadDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<MatcadDbContext>().UseSqlite("Data Source=matcad-design.db").Options);
}
