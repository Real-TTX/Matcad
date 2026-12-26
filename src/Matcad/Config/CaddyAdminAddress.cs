using System.Globalization;

namespace Matcad.Config;

/// <summary>
/// Where Caddy's admin API is, and the rule that keeps it out of every route. The admin API can replace the whole proxy config and hands out
/// every secret in it (DNS credentials, header secrets, password hashes); Caddy listens for it on <c>0.0.0.0:2019</c> (the generated config, or
/// another port the extra JSON sets), so an upstream on that port would publish it. Every upstream a route dials (its own, the extra ones - which
/// Caddy's health checks ask too -, those of its locations, a passthrough upstream, a binding's internal address) is refused on the admin ports,
/// and the generator does not serve a stored route that has one.
/// </summary>
public static class CaddyAdminAddress
{
    /// <summary>The port the generated config makes Caddy's admin API listen on.</summary>
    public const int ListenPort = 2019;

    /// <summary>The address Matcad pushes to when neither the settings nor the configuration name one.</summary>
    public const string DefaultUrl = "http://caddy:2019";

    /// <summary>The admin URL: the value of the settings (when not empty), else the configuration <c>Matcad:Caddy:AdminUrl</c>, else <see cref="DefaultUrl"/>.</summary>
    public static string Resolve(string? fromSettings, string? fromConfiguration) =>
        (!string.IsNullOrWhiteSpace(fromSettings) ? fromSettings.Trim()
            : !string.IsNullOrWhiteSpace(fromConfiguration) ? fromConfiguration.Trim()
            : DefaultUrl).TrimEnd('/');

    /// <summary>What the settings store for the address somebody typed: "" for none, an http(s) address as it is, and <c>host:port</c> with
    /// <c>http://</c> in front. Null when it is no address at all (Matcad would look for Caddy in vain after every change).</summary>
    public static string? Normalize(string? typed)
    {
        var text = typed?.Trim() ?? "";
        if (text.Length == 0) return "";
        if (text.Any(char.IsWhiteSpace)) return null;
        // "caddy:2019" reads as an address with the scheme "caddy", so the scheme is looked for in the text. Without one the port has to be there.
        var bare = !text.Contains("://", StringComparison.Ordinal);
        if (bare) text = "http://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0) return null;
        return bare && (uri.PathAndQuery != "/" || !text.EndsWith($":{uri.Port}", StringComparison.Ordinal)) ? null : text;
    }

    /// <summary>
    /// The ports no upstream may have: the ports Caddy's admin API listens on as Caddy sees them - <see cref="ListenPort"/> of the generated config,
    /// and the port of <c>admin.listen</c> when the extra JSON of the settings (<paramref name="rawCaddyJson"/>) sets another one. Not the port of
    /// Matcad's admin URL: that is Matcad's view, often through a published port of Docker, and says nothing about what an upstream of Caddy reaches.
    /// </summary>
    public static IReadOnlySet<int> Ports(string? rawCaddyJson)
    {
        var ports = new HashSet<int> { ListenPort };
        if (string.IsNullOrWhiteSpace(rawCaddyJson)) return ports;
        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(rawCaddyJson)?["admin"]?["listen"]?.GetValue<string>() is { } listen
                && listen.LastIndexOf(':') is var colon and >= 0
                && int.TryParse(listen[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and <= 65535)
                ports.Add(port);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            // Extra JSON that cannot be read is ignored by the push too (CaddyService): the generated 2019 holds.
        }
        return ports;
    }

    /// <summary>The port an upstream dials (<c>backend:8080</c>, <c>http(s)://backend</c>, <c>[::1]:2019</c>); null when it names none it can be read from.</summary>
    public static int? PortOf(string? upstream)
    {
        if (string.IsNullOrWhiteSpace(upstream)) return null;
        var dial = RouteBalancing.ParseDial(upstream).Dial;
        var colon = dial.LastIndexOf(':');
        if (colon < 0 || dial.EndsWith(']')) return null;
        return int.TryParse(dial[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var port) ? port : null;
    }

    /// <summary>True when the upstream dials one of the admin ports.</summary>
    public static bool IsAdminPort(string? upstream, IReadOnlySet<int> adminPorts) =>
        PortOf(upstream) is { } port && adminPorts.Contains(port);

    /// <summary>The message for a field whose upstream is on an admin port, or null. Names the field and the port, never more of the value.</summary>
    public static string? Check(string field, string? upstream, IReadOnlySet<int> adminPorts) =>
        PortOf(upstream) is { } port && adminPorts.Contains(port) ? $"{field}: port {port} is Caddy's admin API." : null;

    /// <summary>The first upstream of a stored route that dials an admin port (its own, the extra ones, its locations', its passthrough upstream); null when none does.</summary>
    public static string? FirstAdminUpstream(RouteConfig route, IReadOnlySet<int> adminPorts) =>
        route.AllUpstreams.Concat(route.Locations.Select(l => l?.Upstream)).Append(route.PassthroughUpstream)
            .FirstOrDefault(u => IsAdminPort(u, adminPorts));
}
