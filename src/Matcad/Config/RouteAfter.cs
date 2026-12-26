namespace Matcad.Config;

/// <summary>
/// What becomes of the address of a route that is switched off, deleted or renamed: which other route answers it then (Caddy's order: the host
/// itself, the wildcard one level up, the passthrough zone around it, the passthrough that takes every other name), and which redirects lead to it.
/// </summary>
public static class RouteAfter
{
    /// <summary>The route that answers for the host of <paramref name="route"/> without it; null when none does (or it has no host).</summary>
    public static RouteConfig? AnsweredBy(RouteConfig route, IEnumerable<RouteConfig> all)
    {
        if (route.ListenPort > 0 || string.IsNullOrWhiteSpace(route.Host)) return null;
        var others = all.Where(r => r.Enabled && r.ListenPort is not > 0 && !string.IsNullOrWhiteSpace(r.Host) && !Same(r, route)).ToList();
        // A wildcard stands for the names below it: one that no route can have shows who would take them.
        var name = route.Host.StartsWith("*.", StringComparison.Ordinal) ? "\u0001" + route.Host[1..] : route.Host;
        return RouteLookup.Of(others.Where(r => !r.IsPassthrough), name)
            ?? others.Where(r => r.IsPassthrough && name.EndsWith("." + r.PassthroughZone, StringComparison.OrdinalIgnoreCase)).MaxBy(r => r.PassthroughZone.Length)
            ?? others.Where(r => r is { IsPassthrough: true, PassthroughCatchAll: true }).MinBy(r => r.Host, StringComparer.Ordinal);
    }

    /// <summary>"*.example.com answers instead" (", without a login" when the route has one and the other has not), or null.</summary>
    public static string? AnswerText(RouteConfig route, IEnumerable<RouteConfig> all) =>
        AnsweredBy(route, all) is { } other
            ? $"{NameOf(other, route)} answers instead" + (route.AuthenticationId is > 0 && other.AuthenticationId is not > 0 && other.Source != "system" ? ", without a login" : "")
            : null;

    // One that takes over the very same host has no other name than what it is.
    private static string NameOf(RouteConfig other, RouteConfig route) => !other.Host.Equals(route.Host, StringComparison.OrdinalIgnoreCase) ? other.Host
        : other.Source == "system" ? "Matcad's own page" : other.Source == "docker" ? $"Docker container {other.SourceDetail}" : other.Host;

    /// <summary>
    /// Who redirects to a host that <paramref name="route"/> serves: the active routes by their host (their target or one of their paths), and
    /// "every host without a route" when the settings send those there.
    /// </summary>
    public static IReadOnlyList<string> PointingTo(RouteConfig route, IReadOnlyList<RouteConfig> all, MatcadSettings settings)
    {
        if (route.ListenPort > 0 || string.IsNullOrWhiteSpace(route.Host)) return [];
        bool LeadsHere(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && RouteLookup.Of(all, uri.Host) is { } serving && Same(serving, route);
        var names = all.Where(r => r.Enabled && r.ListenPort is not > 0 && !Same(r, route)
                                   && ((string.IsNullOrWhiteSpace(r.Upstream) && LeadsHere(r.FallbackUrl)) || r.Locations.Any(l => l?.Upstream is null && LeadsHere(l?.RedirectUrl))))
            .Select(r => r.Host).OrderBy(h => h, StringComparer.OrdinalIgnoreCase).ToList();
        if (settings.UnknownHost == "redirect" && LeadsHere(settings.UnknownHostRedirect)) names.Add("every host without a route");
        return names;
    }

    /// <summary>"example.org redirects to it", "example.org and *.example.org still redirect to it", or null without any.</summary>
    public static string? PointingText(IReadOnlyList<string> names, bool still = false)
    {
        if (names.Count == 0) return null;
        const int named = 3;
        var shown = names.Count > named ? $"{string.Join(", ", names.Take(named - 1))} and {names.Count - named + 1} more"
            : names.Count == 1 ? names[0] : $"{string.Join(", ", names.Take(names.Count - 1))} and {names[^1]}";
        var subject = char.ToUpperInvariant(shown[0]) + shown[1..];
        // A host keeps its spelling, only the words for the hosts without a route start a sentence.
        if (names[0].Contains('.')) subject = shown;
        return $"{subject}{(still ? " still" : "")} {(names.Count == 1 ? "redirects" : "redirect")} to it";
    }

    private static bool Same(RouteConfig a, RouteConfig b) => ReferenceEquals(a, b) || (a.Id != 0 && a.Id == b.Id);
}
