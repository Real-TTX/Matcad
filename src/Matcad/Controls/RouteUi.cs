using Matcad.Config;
using Matcad.Services;

namespace Matcad.Controls;

/// <summary>Short texts of the routes list and the route editor.</summary>
public static class RouteUi
{
    /// <summary>The most country codes a tag names; more are counted ("Only 12 countries").</summary>
    private const int NamedCountries = 3;

    /// <summary>
    /// A country rule in the few words of a tag: "Only AT, DE", "All but CN, RU", "Only 12 countries". A stored rule that is not valid (a
    /// hand-edited file) closes the route (503), and the tag says so.
    /// </summary>
    public static string CountryTag(RegionPolicy region)
    {
        var (normal, error) = RouteGuards.NormalizeRegion(region);
        if (error != null || normal == null) return "Invalid country rule";
        var codes = normal.Countries;
        var list = codes.Count <= NamedCountries ? string.Join(", ", codes) : $"{codes.Count} countries";
        return normal.Mode == RegionModes.Allow ? $"Only {list}" : $"All but {list}";
    }

    /// <summary>The countries of a rule by their names, for the title of its tag; null when it names none.</summary>
    public static string? CountryNames(RegionPolicy region)
    {
        var (normal, error) = RouteGuards.NormalizeRegion(region);
        return error != null || normal is not { Countries.Count: > 0 } ? null
            : string.Join(", ", normal.Countries.Select(code => Countries.Names.GetValueOrDefault(code, code)).OrderBy(SortKey, StringComparer.Ordinal));
    }

    /// <summary>
    /// The rule a route of the list is marked with: its own, when it differs from the default of the settings (a list where every row repeats the
    /// default says nothing). Null: the default holds, or the route's own rule is the same. <c>Mode</c> "off": it switched a default off.
    /// </summary>
    public static RegionPolicy? OwnRegion(RouteConfig route, MatcadSettings settings)
    {
        if (route.IsPassthrough || RouteGuards.InheritsRegion(route)) return null;
        var fallback = RouteGuards.EffectiveRegion(new RouteConfig(), settings);
        if (RouteGuards.EffectiveRegion(route, settings) is not { } own) return fallback == null ? null : new RegionPolicy { Mode = RegionModes.Off };
        return fallback != null && Key(own) == Key(fallback) ? null : own;

        static string? Key(RegionPolicy rule) => RouteGuards.NormalizeRegion(rule).Region is { } r ? $"{r.Mode} {r.AllowPrivate} {string.Join(' ', r.Countries)}" : null;
    }

    /// <summary>The page "Statistics" with the requests of a route: its host, or every name a wildcard takes. Null for a passthrough zone (Caddy logs no
    /// request on HTTPS) and a port binding (its requests carry no host of their own).</summary>
    public static string? RequestsUrl(RouteConfig route) =>
        route.IsPassthrough || route.ListenPort > 0 || string.IsNullOrWhiteSpace(route.Host) ? null : "/Statistics?host=" + Uri.EscapeDataString(route.Host);

    /// <summary>The requests of a host that Caddy could not hand on.</summary>
    public static string FailuresUrl(TargetFailure failure) => $"/Statistics?host={Uri.EscapeDataString(failure.Host)}&status=502,504&range=24h";

    /// <summary>Why visitors get a 502 or 504, as far as it is known: the health check of the route says more than the access log.</summary>
    public static string FailureText(RouteConfig route, TargetFailure failure, RouteHealth? health)
    {
        var reason = health is { HealthyCount: 0, Upstreams: [{ Error: { } error }, ..] } ? $"The target does not answer: {error}."
            : failure.Status == 504 ? "The target did not answer in time." : "The target does not answer.";
        // A wildcard serves many names: the one it was seen at.
        return route.Host.StartsWith("*.", StringComparison.Ordinal) ? $"{failure.Host}: {char.ToLowerInvariant(reason[0])}{reason[1..]}" : reason;
    }

    /// <summary>The countries of the picker of the route editor: code and English name, sorted by the name as a reader expects it
    /// (Åland next to Albania, Côte d'Ivoire among the C).</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> CountryOptions { get; } =
        Countries.Names.OrderBy(c => SortKey(c.Value), StringComparer.Ordinal).ToList();

    // The image runs with InvariantGlobalization, where a culture-aware compare is ordinal and Normalize cannot be relied on: the few letters
    // with a mark that the names of the table have are folded by hand.
    private static string SortKey(string name) => string.Concat(name.Select(c => c switch
    {
        'Å' => 'A', 'ã' => 'a', 'ç' => 'c', 'é' => 'e', 'í' => 'i', 'ô' => 'o', 'ü' => 'u', _ => c,
    }));
}
