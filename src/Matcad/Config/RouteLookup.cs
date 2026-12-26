namespace Matcad.Config;

/// <summary>Which route serves a host name of the request log.</summary>
public static class RouteLookup
{
    /// <summary>The route of a host as Caddy picks it: its own, else the wildcard one level up; a port the visitor sent does not count. Null without one.</summary>
    public static RouteConfig? Of(IEnumerable<RouteConfig> routes, string? host)
    {
        var name = WithoutPort(host?.Trim() ?? "");
        if (name.Length == 0) return null;
        var hosts = routes.Where(r => r.ListenPort is not > 0).ToList();
        RouteConfig? Named(string h) => hosts.FirstOrDefault(r => h.Equals(r.Host, StringComparison.OrdinalIgnoreCase));
        return Named(name) ?? (name.IndexOf('.') is var dot and > 0 ? Named("*" + name[dot..]) : null);
    }

    /// <summary>"app.example.com:8443" is "app.example.com"; an IPv6 address keeps its brackets.</summary>
    public static string WithoutPort(string host)
    {
        if (host.StartsWith('[')) return host.IndexOf(']') is var end and > 0 ? host[..(end + 1)] : host;
        var colon = host.IndexOf(':');
        return colon > 0 && host.IndexOf(':', colon + 1) < 0 ? host[..colon] : host;
    }
}
