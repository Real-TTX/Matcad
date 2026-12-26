using Matcad.Config;

namespace Matcad.Controls;

/// <summary>The routes that use an authentication or a DNS provider, by name: the lists link to the first ones (<c>_UsedBy</c>), the edit pages say
/// why it cannot be deleted, and so does the refusal of the server.</summary>
public sealed class UsedBy(IEnumerable<RouteConfig> routes)
{
    /// <summary>How many names a cell of a list shows before it counts the rest.</summary>
    public const int Shown = 3;

    public IReadOnlyList<RouteConfig> Routes { get; } = routes.OrderBy(NameOf, StringComparer.OrdinalIgnoreCase).ToList();

    public bool Any => Routes.Count > 0;

    /// <summary>The host of a route, or the port of a port binding.</summary>
    public static string NameOf(RouteConfig route) => route.ListenPort > 0 ? $":{route.ListenPort}" : route.Host;

    /// <summary>"home.example.com", "home.example.com and photos.example.com" or "home.example.com and 2 more".</summary>
    public string Names => Routes.Count switch
    {
        0 => "",
        1 => NameOf(Routes[0]),
        2 => $"{NameOf(Routes[0])} and {NameOf(Routes[1])}",
        var n => $"{NameOf(Routes[0])} and {n - 1} more",
    };

    /// <summary>Names for a narrow cell: the first <paramref name="shown"/>, then the rest as a number ("alex, kim +2").</summary>
    public static string Short(IReadOnlyCollection<string> names, int shown) =>
        string.Join(", ", names.Take(shown)) + (names.Count > shown ? $" +{names.Count - shown}" : "");
}
