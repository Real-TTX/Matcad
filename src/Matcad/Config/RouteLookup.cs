using System.Globalization;

namespace Matcad.Config;

/// <summary>Which route serves a host name of the request log.</summary>
public static class RouteLookup
{
    /// <summary>The route of a host as Caddy picks it: the binding of the port the visitor sent, else the route of the name, else the wildcard one
    /// level up. Null without one.</summary>
    public static RouteConfig? Of(IEnumerable<RouteConfig> routes, string? host)
    {
        var text = host?.Trim() ?? "";
        var name = WithoutPort(text);
        if (name.Length == 0) return null;
        var all = routes.ToList();
        if (text.Length > name.Length && int.TryParse(text.AsSpan(name.Length + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            && all.FirstOrDefault(r => r.ListenPort == port) is { } bound) return bound;
        var hosts = all.Where(r => r.ListenPort is not > 0).ToList();
        RouteConfig? Named(string h) => hosts.FirstOrDefault(r => h.Equals(r.Host, StringComparison.OrdinalIgnoreCase));
        return Named(name) ?? (name.IndexOf('.') is var dot and > 0 ? Named("*" + name[dot..]) : null);
    }

    /// <summary>A wildcard (<c>*.example.com</c>) stands for a name: exactly one label below it, as Caddy matches (a.example.com, not a.b.example.com).</summary>
    public static bool Catches(string wildcard, string name)
    {
        if (!wildcard.StartsWith("*.", StringComparison.Ordinal)) return false;
        var suffix = wildcard[1..]; // ".example.com"
        return name.Length > suffix.Length && name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && name.IndexOf('.') == name.Length - suffix.Length;
    }

    /// <summary>"app.example.com:8443" is "app.example.com"; an IPv6 address keeps its brackets.</summary>
    public static string WithoutPort(string host)
    {
        if (host.StartsWith('[')) return host.IndexOf(']') is var end and > 0 ? host[..(end + 1)] : host;
        var colon = host.IndexOf(':');
        return colon > 0 && host.IndexOf(':', colon + 1) < 0 ? host[..colon] : host;
    }
}
