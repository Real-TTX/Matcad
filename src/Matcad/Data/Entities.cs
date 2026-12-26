namespace Matcad.Data;

/// <summary>
/// Base class for all relational (SQLite) records. Every record carries audit
/// information as required by the project database conventions.
/// The primary key is always <see cref="Id"/> (BIGINT / long).
/// </summary>
public abstract class AuditedEntity
{
    public long Id { get; set; }
    public DateTime CreateDate { get; set; }
    public long? CreateUserId { get; set; }
    public DateTime? UpdateDate { get; set; }
    public long? UpdateUserId { get; set; }
}

public enum UserRole
{
    User = 0,
    Admin = 1
}

public class User : AuditedEntity
{
    /// <summary>Login name. Unique, case-insensitive.</summary>
    public string Username { get; set; } = "";

    /// <summary>Optional e-mail address; can be used to sign in instead of the username. Unique, case-insensitive.</summary>
    public string? Email { get; set; }

    public string PasswordHash { get; set; } = "";
    public UserRole Role { get; set; } = UserRole.User;

    /// <summary>The user has to choose a new password before anything else (default admin, admin-set passwords).</summary>
    public bool MustChangePassword { get; set; }

    /// <summary>The claim <c>sub</c> of MatIdentity (null = a local account only). Set at the first sign-in through MatIdentity,
    /// or after the matching account proved itself with its password (the pending link).</summary>
    public string? ExternalSubject { get; set; }
}

/// <summary>
/// A login session. The <see cref="Token"/> is the security-relevant key that
/// is stored in the client cookie; <see cref="AuditedEntity.Id"/> stays internal.
/// Sessions live in SQLite, so they survive a container restart.
/// </summary>
public class UserSession : AuditedEntity
{
    public Guid Token { get; set; }
    public long UserId { get; set; }
    public DateTime ExpiryDate { get; set; }

    /// <summary>The ID token of MatIdentity for a session that began there (or was linked there): the sign-out ends it at MatIdentity too.</summary>
    public string? IdToken { get; set; }

    /// <summary>The session at MatIdentity (the claim <c>sid</c>) this session began with or was linked in: its back-channel logout ends this session.</summary>
    public string? ExternalSessionId { get; set; }
    public User? User { get; set; }
}

/// <summary>
/// One ingested Caddy access-log line, for the statistics and the dashboard. A high-volume log table with rolling retention, kept lean:
/// no audit columns (<see cref="Timestamp"/> is the time, a row is never edited), short values, no query strings.
/// </summary>
public class RequestLog
{
    public long Id { get; set; }
    /// <summary>When Caddy logged the request: UTC, milliseconds since 1970. An integer is cheap to compare and to put into hours or days.</summary>
    public long Timestamp { get; set; }
    /// <summary>Lower case, at most 255 characters (with a port when the visitor sent one).</summary>
    public string Host { get; set; } = "";
    public string Method { get; set; } = "";
    /// <summary>The path without the query string (tokens live there), at most 512 characters.</summary>
    public string Path { get; set; } = "";
    public int Status { get; set; }
    public double DurationMs { get; set; }
    public string RemoteIp { get; set; } = "";
    /// <summary>ISO 3166-1 alpha-2 of the client address, null when it is not known.</summary>
    public string? Country { get; set; }
    /// <summary>Why a rule of Matcad refused the request (a code of <see cref="Matcad.Services.Refusals"/>); null for every other request,
    /// a 403 of the service behind the route included.</summary>
    public string? Refusal { get; set; }
}

/// <summary>
/// One change in Matcad: who (a user name, "API" for the REST API, "Matcad" for the app itself), what kind of object, what happened
/// and its name. Never a value: no password, header value or credential ends up here. <see cref="AuditedEntity.CreateDate"/> is the time.
/// </summary>
public class AuditEntry : AuditedEntity
{
    public string Actor { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Action { get; set; } = "";
    public string Subject { get; set; } = "";
}
