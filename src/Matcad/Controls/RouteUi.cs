using Matcad.Config;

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
