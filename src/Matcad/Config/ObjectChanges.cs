using System.Text.Json;
using System.Text.Json.Nodes;

namespace Matcad.Config;

/// <summary>
/// What a save changed on a route, an authentication or a DNS provider, in the words of its edit page - for the audit log. Names only (of fields,
/// headers' tables, users, credential keys and the former name of the object): a value may be a secret and never leaves this class.
/// </summary>
public static class ObjectChanges
{
    /// <summary>Kept by the store, not set by anybody.</summary>
    private static readonly HashSet<string> Ignored =
        [nameof(ConfigEntity.Id), nameof(ConfigEntity.CreateDate), nameof(ConfigEntity.CreateUserId), nameof(ConfigEntity.UpdateDate), nameof(ConfigEntity.UpdateUserId)];

    // Several properties are one thing on the page and have one word. A property without a word here is named by itself, so a new one is never missing.
    private static readonly Dictionary<string, string> RouteLabels = new(StringComparer.Ordinal)
    {
        [nameof(RouteConfig.Name)] = "Name",
        [nameof(RouteConfig.Wildcard)] = "Type",
        [nameof(RouteConfig.Upstream)] = "Target",
        [nameof(RouteConfig.PassthroughUpstream)] = "Target",
        [nameof(RouteConfig.PassthroughCatchAll)] = "Catch all other names",
        [nameof(RouteConfig.InsecureSkipVerify)] = "Skip TLS verification",
        [nameof(RouteConfig.FallbackUrl)] = "Target",
        [nameof(RouteConfig.RedirectPermanent)] = "Status code",
        [nameof(RouteConfig.RedirectKeepMethod)] = "Status code",
        [nameof(RouteConfig.RedirectKeepPath)] = "Keep the path",
        [nameof(RouteConfig.AuthenticationId)] = Authentication,
        [nameof(RouteConfig.AllowEmbedding)] = "Allow embedding in a frame",
        [nameof(RouteConfig.ListenPort)] = "Port",
        [nameof(RouteConfig.UpstreamHost)] = "Host header to the upstream",
        [nameof(RouteConfig.UpstreamHeaders)] = "Headers to the upstream",
        [nameof(RouteConfig.RequireHeader)] = RequiredHeader,
        [nameof(RouteConfig.AllowedIps)] = "Allowed IP addresses",
        [nameof(RouteConfig.BlockedIps)] = "Blocked IP addresses",
        [nameof(RouteConfig.Region)] = CountryRule,
        [nameof(RouteConfig.BlockExploits)] = "Block common exploits",
        [nameof(RouteConfig.NoLog)] = "Logging",
        [nameof(RouteConfig.Hsts)] = "HSTS",
        [nameof(RouteConfig.Compress)] = "Compress responses",
        [nameof(RouteConfig.ResponseHeaders)] = "Headers of the answer",
        [nameof(RouteConfig.Locations)] = "Paths",
        [nameof(RouteConfig.ExtraUpstreams)] = "More upstreams",
        [nameof(RouteConfig.LoadBalancing)] = "Load balancing",
        [nameof(RouteConfig.HealthPath)] = "Health check",
        [nameof(RouteConfig.HealthIntervalSeconds)] = "Health check",
        [nameof(RouteConfig.HealthStatus)] = "Health check",
        [nameof(RouteConfig.ProviderId)] = "DNS provider",
        [nameof(RouteConfig.AcmeEmail)] = "ACME e-mail address",
        [nameof(RouteConfig.Binding)] = "App connection",
        [nameof(ConfigEntity.ManagedBy)] = "Managed by",
    };

    private const string Authentication = "Authentication";
    private const string RequiredHeader = "Required header";
    private const string CountryRule = "Country rule";

    /// <summary>What protects a route: taking it away is said as such.</summary>
    private static readonly HashSet<string> Protections =
        [nameof(RouteConfig.AuthenticationId), nameof(RouteConfig.RequireHeader), nameof(RouteConfig.AllowedIps), nameof(RouteConfig.BlockedIps), nameof(RouteConfig.Region)];

    /// <summary>The names of what differs (empty: the save changed nothing). The switch of a route is not among them, it is an action of its own.</summary>
    public static IReadOnlyList<string> Between(ConfigEntity before, ConfigEntity after) => (before, after) switch
    {
        (RouteConfig a, RouteConfig b) => OfRoute(a, b),
        (AuthenticationConfig a, AuthenticationConfig b) => OfAuthentication(a, b),
        (ProviderConfig a, ProviderConfig b) => OfProvider(a, b),
        _ => throw new ArgumentException("Two objects of the same kind are compared.", nameof(after)),
    };

    private static List<string> OfRoute(RouteConfig before, RouteConfig after)
    {
        var names = new List<string>();
        if (!Same(before.Host, after.Host)) names.Add(before.Host.Length > 0 ? $"Host (was {before.Host})" : "Host");
        foreach (var (property, was, now) in Differing(before, after))
        {
            if (property is nameof(RouteConfig.Host) or nameof(RouteConfig.Enabled)) continue;
            // The name follows the host when it is left empty: renaming the host is not a second change.
            if (property == nameof(RouteConfig.Name) && Same(before.Name, before.Host) && Same(after.Name, after.Host)) continue;
            var label = RouteLabels.GetValueOrDefault(property, property);
            Add(names, Protections.Contains(property) && !IsEmpty(was) && IsEmpty(now) ? label + " removed" : label);
        }
        return names;
    }

    private static List<string> OfAuthentication(AuthenticationConfig before, AuthenticationConfig after)
    {
        var names = new List<string>();
        foreach (var (property, _, _) in Differing(before, after))
            Add(names, property switch
            {
                nameof(AuthenticationConfig.Name) => $"Name (was {before.Name})",
                nameof(AuthenticationConfig.Users) => UsersText(before.Users, after.Users),
                nameof(AuthenticationConfig.BrandTitle) or nameof(AuthenticationConfig.BrandLogo) or nameof(AuthenticationConfig.BrandLogoLayout)
                    or nameof(AuthenticationConfig.BrandColor) or nameof(AuthenticationConfig.BrandText) => "Login page",
                nameof(ConfigEntity.ManagedBy) => "Managed by",
                _ => property,
            });
        return names;
    }

    private static List<string> OfProvider(ProviderConfig before, ProviderConfig after)
    {
        var names = new List<string>();
        foreach (var (property, _, _) in Differing(before, after))
            Add(names, property switch
            {
                nameof(ProviderConfig.Name) => $"Name (was {before.Name})",
                nameof(ProviderConfig.Credentials) => "Credentials (" + string.Join(", ", before.Credentials.Keys.Union(after.Credentials.Keys)
                    .Where(k => before.Credentials.GetValueOrDefault(k) != after.Credentials.GetValueOrDefault(k)).Order(StringComparer.Ordinal)) + ")",
                nameof(ConfigEntity.ManagedBy) => "Managed by",
                _ => property,
            });
        return names;
    }

    /// <summary>"Users (kim added, alex new password, bob removed)", at most a few by name.</summary>
    private static string UsersText(List<BasicAuthUser> before, List<BasicAuthUser> after)
    {
        const int named = 5;
        static Dictionary<string, string> Hashes(List<BasicAuthUser> users) =>
            users.Where(u => u != null).GroupBy(u => u.Username, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last().PasswordHash, StringComparer.Ordinal);
        var (was, now) = (Hashes(before), Hashes(after));
        var changes = now.Where(u => !was.ContainsKey(u.Key)).Select(u => u.Key + " added")
            .Concat(now.Where(u => was.TryGetValue(u.Key, out var hash) && hash != u.Value).Select(u => u.Key + " new password"))
            .Concat(was.Keys.Where(u => !now.ContainsKey(u)).Select(u => u + " removed")).ToList();
        if (changes.Count == 0) return "Users"; // only their order
        return $"Users ({string.Join(", ", changes.Take(named))}{(changes.Count > named ? $" and {changes.Count - named} more" : "")})";
    }

    // Through JSON, so a property added later is compared, too (what is not stored is not compared).
    private static IEnumerable<(string Property, JsonNode? Was, JsonNode? Now)> Differing(ConfigEntity before, ConfigEntity after)
    {
        var (was, now) = (Fields(before), Fields(after));
        return now.Where(f => !Ignored.Contains(f.Key) && !JsonNode.DeepEquals(f.Value, was[f.Key])).Select(f => (f.Key, was[f.Key], f.Value));
    }

    private static JsonObject Fields(ConfigEntity item) => JsonSerializer.SerializeToNode(item, item.GetType())!.AsObject();

    private static bool IsEmpty(JsonNode? value) => value is null or JsonArray { Count: 0 };

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static void Add(List<string> names, string name)
    {
        if (!names.Contains(name)) names.Add(name);
    }
}
