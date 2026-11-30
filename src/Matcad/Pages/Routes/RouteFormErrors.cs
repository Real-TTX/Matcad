namespace Matcad.Pages.Routes;

/// <summary>
/// Puts a message of the route rules (<see cref="Config.RouteEditor"/>, <see cref="Config.RouteGuards"/>, <see cref="Config.RouteLocations"/>,
/// <see cref="Config.RouteBalancing"/>) at the field of the route editor it is about (FORM-03). The rules name the field at the start of a
/// message ("Allowed IPs: ...", "Location '/api': ...") or say it in their first words ("The upstream must ..."); a message that names no
/// field goes to the summary at the top only (key "").
/// </summary>
public static class RouteFormErrors
{
    // Most specific first: "Upstream host" before "Upstream header" before "Upstream".
    private static readonly (string Start, string Field)[] Starts =
    [
        ("Upstream host", nameof(EditModel.UpstreamHost)),
        ("The Host header and the headers for the upstream", nameof(EditModel.UpstreamHost)),
        ("Upstream header", nameof(EditModel.HeaderNames)),
        ("Upstream '", nameof(EditModel.ExtraUpstreamsText)),
        ("Upstreams:", nameof(EditModel.ExtraUpstreamsText)),
        ("More upstreams", nameof(EditModel.ExtraUpstreamsText)),
        ("Upstream:", nameof(EditModel.Upstream)),
        ("The upstream must", nameof(EditModel.Upstream)),
        ("Load balancing", nameof(EditModel.LoadBalancing)),
        ("A health check needs", nameof(EditModel.HealthPath)),
        ("Health check: the path", nameof(EditModel.HealthPath)),
        ("Health check: the interval", nameof(EditModel.HealthIntervalSeconds)),
        ("Health check", nameof(EditModel.HealthStatus)),
        ("Required header", nameof(EditModel.RequireName)),
        ("Allowed IPs", nameof(EditModel.AllowedIpsText)),
        ("Blocked IPs", nameof(EditModel.BlockedIpsText)),
        ("Countries: the rule", nameof(EditModel.RegionMode)),
        ("Countries", nameof(EditModel.RegionCountriesText)),
        ("Response header", nameof(EditModel.ResponseNames)),
        ("Location", nameof(EditModel.LocationPaths)),
        ("Please enter the TLS upstream", nameof(EditModel.PassthroughUpstream)),
        ("The TLS upstream", nameof(EditModel.PassthroughUpstream)),
        ("TLS upstream", nameof(EditModel.PassthroughUpstream)),
        ("The HTTP upstream", nameof(EditModel.PassthroughHttpUpstream)),
        ("HTTP upstream", nameof(EditModel.PassthroughHttpUpstream)),
        ("Another passthrough route", nameof(EditModel.PassthroughCatchAll)),
        ("A wildcard route requires a DNS provider", nameof(EditModel.ProviderId)),
        ("Please enter a valid ACME", nameof(EditModel.AcmeEmail)),
        ("The redirect code", nameof(EditModel.RedirectCode)),
        ("The redirect target", nameof(EditModel.FallbackUrl)),
        ("A redirect route needs", nameof(EditModel.FallbackUrl)),
        ("Host is required", nameof(EditModel.Host)),
        ("The host", nameof(EditModel.Host)),
        ("A wildcard host", nameof(EditModel.Host)),
        ("A single domain", nameof(EditModel.Host)),
        ("A route for", nameof(EditModel.Host)),
        ("Only an administrator", nameof(EditModel.Host)),
    ];

    /// <summary>The bound property the message is about, or "" for the form as a whole.</summary>
    public static string FieldOf(string message)
    {
        foreach (var (start, field) in Starts)
            if (message.StartsWith(start, StringComparison.Ordinal))
                return field == nameof(EditModel.RequireName) && IsAboutValue(message) ? nameof(EditModel.RequireValue) : field;
        return "";
    }

    /// <summary>The name in the first quotes of a message ("Location '/api': ..." -> /api), which says which row of a table it is about.</summary>
    public static string? QuotedName(string message)
    {
        var start = message.IndexOf('\'');
        if (start < 0) return null;
        var end = message.IndexOf('\'', start + 1);
        return end > start ? message[(start + 1)..end] : null;
    }

    // "Required header: the value is empty." is about the value field; "Required header: the header name is empty." and the clash with an
    // upstream header are about the name.
    private static bool IsAboutValue(string message) =>
        message.StartsWith("Required header:", StringComparison.Ordinal) && message.Contains("the value", StringComparison.Ordinal);
}
