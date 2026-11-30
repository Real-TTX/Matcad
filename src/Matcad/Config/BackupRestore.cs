using Matcad.Data;
using Matcad.Services;

namespace Matcad.Config;

/// <summary>A user as it is written back from a backup. <c>ExternalSubject</c> is the link with MatIdentity
/// (a user that MatIdentity created has no password: it signs in there).</summary>
public record RestoredUser(string Username, string? Email, string PasswordHash, UserRole Role, bool MustChangePassword,
    string? ExternalSubject = null);

/// <summary>Checks what a backup file brings along before anything on this system is replaced.</summary>
public static class BackupRestore
{
    /// <summary>
    /// Turns the users of a backup into accounts, or says what is wrong with them: a backup must not lock everyone out
    /// (no administrator, hashes that cannot be verified) or break the unique logins.
    /// </summary>
    public static (List<RestoredUser> Users, string? Error) CheckUsers(IEnumerable<BackupUser> backupUsers)
    {
        var users = new List<RestoredUser>();
        foreach (var u in backupUsers)
        {
            if (u == null) return (users, "The backup contains an empty user entry.");
            var subject = string.IsNullOrWhiteSpace(u.ExternalSubject) ? null : u.ExternalSubject.Trim();
            // A user that MatIdentity created has no password; every other user needs one.
            var noPassword = string.IsNullOrEmpty(u.PasswordHash) && subject != null;
            if (string.IsNullOrWhiteSpace(u.Username) || (string.IsNullOrWhiteSpace(u.PasswordHash) && !noPassword))
                return (users, "The backup contains a user without a name or password.");
            if (!noPassword && !PasswordHashing.IsBcrypt(u.PasswordHash))
                return (users, $"The password of '{u.Username}' is not a bcrypt hash; restoring it would lock that user out.");

            // A password that is still the default has to be changed, whatever the backup says.
            var mustChange = u.MustChangePassword || PasswordHashing.Verify("admin", u.PasswordHash);
            users.Add(new RestoredUser(u.Username.Trim(), AuthService.NormalizeEmail(u.Email), noPassword ? "" : u.PasswordHash,
                Enum.TryParse<UserRole>(u.Role, out var role) ? role : UserRole.User, mustChange, subject));
        }

        if (users.Count == 0) return (users, null);

        // Username and e-mail share one namespace (both sign in). Per user they may be the same text.
        var logins = users.SelectMany(u => new[] { u.Username, u.Email }
            .Where(l => !string.IsNullOrEmpty(l)).Distinct(StringComparer.OrdinalIgnoreCase)).ToList();
        if (logins.Count != logins.Distinct(StringComparer.OrdinalIgnoreCase).Count())
            return (users, "The backup contains user names or e-mail addresses that are used twice.");
        var subjects = users.Where(u => u.ExternalSubject != null).Select(u => u.ExternalSubject).ToList();
        if (subjects.Count != subjects.Distinct(StringComparer.Ordinal).Count())
            return (users, "The backup links two users with the same MatIdentity account.");
        if (users.All(u => u.Role != UserRole.Admin))
            return (users, "The backup contains no administrator. Restoring it would lock everyone out.");
        return (users, null);
    }

    /// <summary>
    /// What in the settings of a backup has no safe fallback: an invalid default country rule cannot become "no rule" (that would open every
    /// route that inherits it), so such a backup is refused. A valid one is stored normalised. Null when the settings can be restored.
    /// </summary>
    public static string? CheckSettings(MatcadSettings settings)
    {
        var (region, error) = RouteGuards.NormalizeRegion(settings.DefaultRegion);
        if (error != null) return $"The backup cannot be restored, its default country rule is invalid. {error}";
        settings.DefaultRegion = region;
        return null;
    }

    /// <summary>
    /// Checks the configuration of a backup; null when it can be restored. Refused: an empty (null) entry or two entries with one id in a list (every page
    /// and the generator would break on them, references would be ambiguous), an authentication of a type this version does not know (its routes would
    /// have no login) or without its list of users, a DNS provider whose type or credential keys could not be a Caddy module. Names what is wrong, never a value.
    /// </summary>
    public static string? CheckConfig(BackupData backup)
    {
        ArgumentNullException.ThrowIfNull(backup);
        var listError = CheckList(backup.Providers, "DNS providers") ?? CheckList(backup.Routes, "routes") ?? CheckList(backup.Authentications, "authentications");
        if (listError != null) return listError;
        foreach (var a in backup.Authentications)
        {
            if (!Enum.IsDefined(a.Type))
                return $"The authentication '{a.Name}' has a type this version of Matcad does not know (BasicAuth or Matcad).";
            if (a.Users == null || a.Users.Any(u => u == null))
                return $"The authentication '{a.Name}' has no valid list of users.";
        }
        foreach (var p in backup.Providers)
        {
            if (p.Credentials == null)
                return $"The DNS provider '{p.Name}' has no credentials.";
            if (ProviderRules.Check(p.Type, p.Credentials.Keys) is { } providerError)
                return $"The DNS provider '{p.Name}': {providerError}";
        }
        return null;
    }

    private static string? CheckList<T>(List<T> items, string what) where T : ConfigEntity
    {
        if (items.Any(x => x == null)) return $"The backup has an empty entry in its {what}.";
        var twice = items.GroupBy(x => x.Id).FirstOrDefault(g => g.Count() > 1);
        return twice == null ? null : $"The backup has two {what} with the id {twice.Key}.";
    }

    /// <summary>
    /// What belongs to this installation and not to the backup: the address of Caddy's admin API. A restored foreign address would receive every
    /// push - the whole config with its secrets - so the current one stays.
    /// </summary>
    public static void KeepLocal(MatcadSettings restored, MatcadSettings current)
    {
        ArgumentNullException.ThrowIfNull(restored);
        ArgumentNullException.ThrowIfNull(current);
        restored.CaddyAdminUrl = current.CaddyAdminUrl;
    }

    /// <summary>Settings from a file may hold values the UI would never save; fall back to safe ones.</summary>
    public static void SanitizeSettings(MatcadSettings settings)
    {
        settings.BaseDomain = ValidHostOrEmpty(settings.BaseDomain);
        settings.MatcadHost = ValidHostOrEmpty(settings.MatcadHost);
        if (settings.PortalMode?.Trim().ToLowerInvariant() is not ("inline" or "redirect" or "unauthorized"))
            settings.PortalMode = "inline";
        else
            settings.PortalMode = settings.PortalMode.Trim().ToLowerInvariant();
        var unknownHost = settings.UnknownHost?.Trim().ToLowerInvariant() ?? "";
        settings.UnknownHost = MatcadSettings.UnknownHostModes.Contains(unknownHost) ? unknownHost : "";
        var unknownRedirect = settings.UnknownHostRedirect?.Trim() ?? "";
        settings.UnknownHostRedirect = RouteEditor.CheckRedirectTarget(unknownRedirect) == null ? unknownRedirect : "";
    }

    private static string ValidHostOrEmpty(string? value)
    {
        var host = value?.Trim().ToLowerInvariant() ?? "";
        return RouteEditor.IsHostName(host) ? host : "";
    }
}
