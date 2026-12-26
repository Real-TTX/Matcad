using Matcad.Config;
using Matcad.Data;
using Microsoft.EntityFrameworkCore;

namespace Matcad.Services;

/// <summary>The subject of an audit entry for the page: the name of the object, the address of its page while it exists, and what stands behind the
/// name (": Target, Country rule").</summary>
public sealed record AuditSubject(string Name, string? Url, string Rest);

/// <summary>
/// Finds the objects the audit log names. An entry keeps only the name an object had at the time, so the way to it is found by that name: an object
/// that is gone or was renamed has none.
/// </summary>
public sealed class AuditSubjects(ConfigStore store, MatcadDbContext db)
{
    public async Task<IReadOnlyDictionary<long, AuditSubject>> OfAsync(IReadOnlyList<AuditEntry> entries, CancellationToken ct = default)
    {
        var users = entries.Any(e => e.Kind == "User")
            ? await db.Users.AsNoTracking().Select(u => new { u.Id, u.Username }).ToListAsync(ct) : [];
        var known = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal)
        {
            ["Route"] = Named(store.Routes.Select(r => (ConfigStore.SubjectOf(r), $"/Routes/Edit?id={r.Id}"))),
            ["Authentication"] = Named(store.Authentications.Select(a => (ConfigStore.SubjectOf(a), $"/Authentications/Edit?id={a.Id}"))),
            ["DNS provider"] = Named(store.Providers.Select(p => (ConfigStore.SubjectOf(p), $"/Providers/Edit?id={p.Id}"))),
            ["User"] = Named(users.Select(u => (u.Username, $"/Settings/User?id={u.Id}"))),
        };
        return entries.ToDictionary(e => e.Id, e => Of(e, known.GetValueOrDefault(e.Kind)));
    }

    private static AuditSubject Of(AuditEntry entry, Dictionary<string, string>? known)
    {
        var text = entry.Subject;
        if (entry.Kind == "Settings" && text.StartsWith("settings", StringComparison.Ordinal)) return new("settings", "/Settings", text["settings".Length..]);
        if (known == null) return new(text, null, "");
        if (known.TryGetValue(text, out var url)) return new(text, url, "");
        // "name: what changed". A name may hold a colon itself (the host of a sign-in that was held back: "Family: kim"), so each one is tried.
        for (var at = text.IndexOf(": ", StringComparison.Ordinal); at > 0; at = text.IndexOf(": ", at + 1, StringComparison.Ordinal))
            if (known.TryGetValue(text[..at], out url)) return new(text[..at], url, text[at..]);
        return new(text, null, "");
    }

    private static Dictionary<string, string> Named(IEnumerable<(string Name, string Url)> objects)
    {
        var named = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, url) in objects)
            if (!string.IsNullOrEmpty(name)) named.TryAdd(name, url);
        return named;
    }
}
