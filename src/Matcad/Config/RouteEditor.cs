using System.Text.RegularExpressions;

namespace Matcad.Config;

/// <summary>
/// The fields of a route as the edit page and the REST API deliver them. The last four are the optional access properties
/// (see <see cref="RouteGuards"/>); a caller with "keep what is saved" semantics resolves them before it gets here, so a
/// header value must be filled in by now.
/// </summary>
public record RouteForm(
    string? Host, bool Wildcard, bool Redirect, string? Upstream, bool InsecureSkipVerify,
    string? FallbackUrl, bool RedirectPermanent, long? AuthenticationId, long? ProviderId,
    string? AcmeEmail, bool Enabled, string? Name, bool AllowEmbedding, int? ListenPort,
    string? UpstreamHost = null, IReadOnlyList<HeaderPair>? UpstreamHeaders = null,
    HeaderPair? RequireHeader = null, IReadOnlyList<string>? AllowedIps = null,
    RouteExtras? Options = null, string? PassthroughUpstream = null, bool PassthroughCatchAll = false);

/// <summary>The options only the edit page sets (the REST API keeps what the route has). Null in a <see cref="RouteForm"/>: leave them as
/// the route has them.</summary>
public record RouteExtras(bool RedirectKeepPath, bool Hsts, bool Compress, bool BlockExploits, IReadOnlyList<string> BlockedIps,
    bool RedirectKeepMethod = false, IReadOnlyList<ResponseHeader>? ResponseHeaders = null,
    IReadOnlyList<RouteLocation>? Locations = null, RouteBalancingForm? Balancing = null, bool NoLog = false, RegionPolicy? Region = null);

/// <summary>Several upstreams of a route: the extra ones, the policy and the active health check (null path = none).</summary>
public record RouteBalancingForm(IReadOnlyList<string> ExtraUpstreams, string LoadBalancing, string? HealthPath, int HealthIntervalSeconds, int HealthStatus);

/// <summary>
/// The rules for a manually managed route, in one place for the edit page and the REST API: normalise the host,
/// check that the combination makes sense, and fill the <see cref="RouteConfig"/>.
/// </summary>
public static partial class RouteEditor
{
    /// <summary>
    /// Checks the form and copies it onto <paramref name="route"/>. Returns an error message, or null on success (then the route is changed).
    /// <paramref name="adminPorts"/>: the ports of Caddy's admin API (<see cref="CaddyAdminAddress.Ports"/>; by default 2019), which no upstream may dial.
    /// </summary>
    public static string? Apply(RouteForm form, RouteConfig route, IReadOnlySet<int>? adminPorts = null)
    {
        adminPorts ??= CaddyAdminAddress.Ports(null);
        if (!string.IsNullOrWhiteSpace(form.PassthroughUpstream)) return ApplyPassthrough(form, route, adminPorts);
        var listenPort = form.ListenPort is > 0 ? form.ListenPort : null;
        var host = (form.Host ?? "").Trim().ToLowerInvariant();
        var upstream = form.Upstream?.Trim();
        var providerId = form.ProviderId is > 0 ? form.ProviderId : null;
        var wildcard = listenPort is null && form.Wildcard;

        if (listenPort is null)
        {
            if (host.Length == 0) return "Host is required.";
            if (!IsHostName(host.StartsWith("*.") ? host[2..] : host))
                return "The host must be a plain domain name like app.example.com (no http://, path or port; write international names in their xn-- form).";
        }

        if (listenPort is not null)
        {
            // A port binding listens on its own port without host matching: a host is of no use there.
            host = "";
            if (listenPort > 65535) return "The port must be between 1 and 65535.";
            if (listenPort is 80 or 443 or 2019) return "Ports 80, 443 and 2019 are used by Caddy itself.";
            if (string.IsNullOrWhiteSpace(upstream)) return "A port-bound route requires an upstream.";
            providerId = null;
        }
        else if (wildcard)
        {
            if (!host.StartsWith("*.")) host = "*." + host.TrimStart('.');
            // Wildcards can only be validated through DNS-01, so a provider is mandatory.
            if (host.Count(c => c == '.') < 2) return "A wildcard host must include a domain, e.g. *.example.com.";
            if (providerId is null) return "A wildcard route requires a DNS provider (DNS-01 challenge).";
        }
        else
        {
            if (host.StartsWith("*.")) return "A single domain must not start with '*.'. Choose the 'Wildcard' type instead.";
            providerId = null;
        }

        var redirect = form.Redirect && listenPort is null;
        var redirectUrl = form.FallbackUrl?.Trim();
        if (redirect)
        {
            if (string.IsNullOrWhiteSpace(redirectUrl)) return "A redirect route needs a target URL.";
            var targetError = CheckRedirectTarget(redirectUrl);
            if (targetError != null) return targetError;
        }
        else if (!string.IsNullOrEmpty(upstream) && !IsUpstream(upstream))
        {
            return "The upstream must look like backend:8080 or http(s)://backend:8080.";
        }
        else if (CaddyAdminAddress.Check("Upstream", upstream, adminPorts) is { } adminError)
        {
            return adminError;
        }

        var acmeEmail = form.AcmeEmail?.Trim();
        if (wildcard && !string.IsNullOrEmpty(acmeEmail) && !acmeEmail.Contains('@'))
            return "Please enter a valid ACME e-mail address.";

        // Guards apply to every kind of route (a redirect too); what is said to the upstream only makes sense for a proxy.
        var proxies = !redirect && !string.IsNullOrEmpty(upstream);
        var (upstreamHost, hostError) = RouteGuards.NormalizeUpstreamHost(form.UpstreamHost);
        if (hostError != null) return hostError;
        var upstreamHeaders = (form.UpstreamHeaders ?? [])
            .Select(h => new HeaderPair { Name = (h.Name ?? "").Trim(), Value = h.Value ?? "" }).ToList();
        var headersError = RouteGuards.CheckUpstreamHeaders(upstreamHeaders);
        if (headersError != null) return headersError;
        if (!proxies && (upstreamHost != null || upstreamHeaders.Count > 0))
            return "The Host header and the headers for the upstream only apply to a reverse proxy route that has an upstream.";
        var requireHeader = form.RequireHeader is null ? null
            : new HeaderPair { Name = (form.RequireHeader.Name ?? "").Trim(), Value = form.RequireHeader.Value ?? "" };
        var requireError = RouteGuards.CheckRequireHeader(requireHeader);
        if (requireError != null) return requireError;
        var clashError = RouteGuards.CheckNameClash(requireHeader, upstreamHeaders);
        if (clashError != null) return clashError;
        var (allowedIps, ipError) = RouteGuards.NormalizeIps(form.AllowedIps);
        if (ipError != null) return ipError;
        var options = form.Options ?? OptionsOf(route);
        var (blockedIps, blockedError) = RouteGuards.NormalizeIps(options.BlockedIps, RouteGuards.BlockedLabel);
        if (blockedError != null) return blockedError;
        // Null: keep the route's own country rule (a caller that does not carry it); mode "default" leaves the route to the default.
        var (region, regionError) = RouteGuards.NormalizeRegion(options.Region ?? route.Region);
        if (regionError != null) return regionError;
        // Null: the caller does not carry them (a form of older tests or tools), the route keeps its own.
        var responseHeaders = (options.ResponseHeaders ?? route.ResponseHeaders)
            .Select(h => new ResponseHeader { Name = (h.Name ?? "").Trim(), Value = h.Value ?? "", Remove = h.Remove }).ToList();
        var responseError = RouteGuards.CheckResponseHeaders(responseHeaders)
                            ?? RouteGuards.CheckResponseHeaderClash(responseHeaders, options.Hsts, form.AllowEmbedding);
        if (responseError != null) return responseError;
        var locations = new List<RouteLocation>();
        foreach (var l in options.Locations ?? route.Locations)
        {
            var (path, pathError) = RouteLocations.NormalizePath(l.Path);
            if (pathError != null) return pathError;
            var upstreamOf = l.Upstream?.Trim();
            if (CaddyAdminAddress.Check($"Location {path}", upstreamOf, adminPorts) is { } locationAdminError) return locationAdminError;
            var redirectOf = l.RedirectUrl?.Trim();
            locations.Add(new RouteLocation
            {
                Path = path, Upstream = string.IsNullOrEmpty(upstreamOf) ? null : upstreamOf, StripPath = l.StripPath,
                RedirectUrl = string.IsNullOrEmpty(redirectOf) ? null : redirectOf, RedirectCode = l.RedirectCode
            });
        }
        var locationError = RouteLocations.Check(locations);
        if (locationError != null) return locationError;
        if (locations.Count > 0 && listenPort is not null) return "Locations only apply to a route with a host.";
        var balancing = options.Balancing ?? BalancingOf(route);
        var probe = new RouteConfig
        {
            Upstream = proxies ? upstream : null,
            ExtraUpstreams = balancing.ExtraUpstreams.Select(u => u.Trim()).Where(u => u.Length > 0).ToList(),
            LoadBalancing = string.IsNullOrWhiteSpace(balancing.LoadBalancing) ? RouteBalancing.RoundRobin : balancing.LoadBalancing.Trim(),
            HealthPath = string.IsNullOrWhiteSpace(balancing.HealthPath) ? null : balancing.HealthPath.Trim(),
            HealthIntervalSeconds = balancing.HealthIntervalSeconds,
            HealthStatus = balancing.HealthStatus,
        };
        // A redirect has no upstream to balance: what the page still carries for the proxy is dropped, not refused.
        if (!proxies) { probe.ExtraUpstreams = []; probe.HealthPath = null; }
        var balancingError = RouteBalancing.Check(probe);
        if (balancingError != null) return balancingError;
        foreach (var extra in probe.ExtraUpstreams)
            if (CaddyAdminAddress.Check("More upstreams", extra, adminPorts) is { } extraAdminError) return extraAdminError;

        route.Name = !string.IsNullOrWhiteSpace(form.Name) ? form.Name.Trim()
                   : host.Length > 0 ? host
                   : $"port {listenPort}";
        route.Host = host;
        route.Wildcard = wildcard;
        route.ListenPort = listenPort;
        // Proxy and redirect are mutually exclusive.
        route.Upstream = redirect || string.IsNullOrEmpty(upstream) ? null : upstream;
        route.InsecureSkipVerify = !redirect && form.InsecureSkipVerify;
        route.AllowEmbedding = form.AllowEmbedding;
        route.FallbackUrl = redirect ? redirectUrl : null;
        route.RedirectPermanent = redirect && form.RedirectPermanent;
        route.AuthenticationId = form.AuthenticationId is > 0 ? form.AuthenticationId : null;
        route.ProviderId = providerId;
        // A per-domain ACME e-mail only applies to wildcard (DNS-01) certificates.
        route.AcmeEmail = wildcard && !string.IsNullOrEmpty(acmeEmail) ? acmeEmail : null;
        route.Enabled = form.Enabled;
        route.UpstreamHost = upstreamHost;
        route.UpstreamHeaders = upstreamHeaders;
        route.RequireHeader = requireHeader;
        route.AllowedIps = allowedIps;
        route.BlockedIps = blockedIps;
        route.Region = region;
        route.RedirectKeepPath = redirect && options.RedirectKeepPath;
        route.RedirectKeepMethod = redirect && options.RedirectKeepMethod;
        route.Hsts = options.Hsts;
        route.Compress = !redirect && options.Compress;
        route.BlockExploits = options.BlockExploits;
        route.NoLog = options.NoLog;
        route.ResponseHeaders = responseHeaders;
        route.Locations = locations;
        route.ExtraUpstreams = probe.ExtraUpstreams;
        route.LoadBalancing = probe.LoadBalancing;
        route.HealthPath = probe.HealthPath;
        route.HealthIntervalSeconds = probe.HealthIntervalSeconds;
        route.HealthStatus = probe.HealthStatus;
        route.PassthroughUpstream = null;
        route.PassthroughCatchAll = false;
        return null;
    }

    /// <summary>The value of <c>target</c> (API) and of the page's Target for a TLS passthrough route.</summary>
    public const string PassthroughTarget = "passthrough";

    /// <summary>
    /// A TLS passthrough route (<see cref="RouteConfig.PassthroughUpstream"/>): the host is <c>*.zone</c> and stands for every name below the zone
    /// at any depth, the TLS upstream is host:port (the connection is handed on as it is: no scheme, no path), the plain-HTTP upstream is
    /// optional. Caddy never sees the requests on 443, so nothing that works on a request (authentication, guards, headers, locations,
    /// options) can apply: authentication and guards are refused (a client must not think they hold), the options are dropped.
    /// </summary>
    private static string? ApplyPassthrough(RouteForm form, RouteConfig route, IReadOnlySet<int> adminPorts)
    {
        if (form.ListenPort is > 0) return "A passthrough route has a host, not a port.";
        var host = (form.Host ?? "").Trim().ToLowerInvariant().TrimEnd('.');
        var zone = host.StartsWith("*.") ? host[2..] : host;
        if (zone.Length == 0) return "Host is required.";
        if (!IsHostName(zone) || !zone.Contains('.'))
            return "The host of a passthrough route is *. and a domain, for example *.my.example.com: it covers every name below that domain, at any depth.";
        var tls = form.PassthroughUpstream!.Trim();
        if (!IsPassthroughUpstream(tls))
            return "The TLS upstream of a passthrough route is host:port, for example backend:8443 (no scheme or path: the connection is handed on as it is).";
        var upstream = form.Upstream?.Trim();
        if (!string.IsNullOrEmpty(upstream) && !IsUpstream(upstream))
            return "The HTTP upstream must look like backend:8080 or http://backend:8080.";
        if ((CaddyAdminAddress.Check("TLS upstream", tls, adminPorts) ?? CaddyAdminAddress.Check("HTTP upstream", upstream, adminPorts)) is { } adminError)
            return adminError;
        if (form.AuthenticationId is > 0)
            return "A passthrough route cannot have an authentication: Caddy does not see its requests on HTTPS.";
        if (form.RequireHeader != null || form.AllowedIps is { Count: > 0 } || !string.IsNullOrWhiteSpace(form.UpstreamHost) || form.UpstreamHeaders is { Count: > 0 })
            return "A passthrough route cannot have guards or headers for the upstream: Caddy does not see its requests on HTTPS. Remove them (send null).";

        var fresh = new RouteConfig();
        route.Name = !string.IsNullOrWhiteSpace(form.Name) ? form.Name.Trim() : "*." + zone;
        route.Host = "*." + zone;
        route.Wildcard = false; // no certificate: the wildcard of a passthrough route is not a DNS-01 one
        route.ListenPort = null;
        route.PassthroughUpstream = tls;
        route.PassthroughCatchAll = form.PassthroughCatchAll;
        route.Upstream = string.IsNullOrEmpty(upstream) ? null : upstream;
        route.InsecureSkipVerify = false;
        route.AllowEmbedding = false;
        route.FallbackUrl = null;
        route.RedirectPermanent = false;
        route.AuthenticationId = null;
        route.ProviderId = null;
        route.AcmeEmail = null;
        route.Enabled = form.Enabled;
        route.UpstreamHost = null;
        route.UpstreamHeaders = new();
        route.RequireHeader = null;
        route.AllowedIps = new();
        route.BlockedIps = new();
        route.Region = null; // Caddy does not see the requests on HTTPS: a country rule would only look as if it held
        route.RedirectKeepPath = false;
        route.RedirectKeepMethod = false;
        route.Hsts = false;
        route.Compress = false;
        route.BlockExploits = false;
        // Caddy logs the plain-HTTP side of the zone like any other request, so "do not log" still means something there.
        route.NoLog = (form.Options ?? OptionsOf(route)).NoLog;
        route.ResponseHeaders = new();
        route.Locations = new();
        route.ExtraUpstreams = new();
        route.LoadBalancing = fresh.LoadBalancing;
        route.HealthPath = null;
        route.HealthIntervalSeconds = fresh.HealthIntervalSeconds;
        route.HealthStatus = fresh.HealthStatus;
        return null;
    }

    /// <summary>host:port with a port 1-65535: what the layer4 proxy of a passthrough route dials.</summary>
    public static bool IsPassthroughUpstream(string value)
    {
        if (value.Contains("://") || !HostAndPort().IsMatch(value)) return false;
        var colon = value.LastIndexOf(':');
        if (colon < 0 || value.EndsWith(']')) return false;
        return int.TryParse(value[(colon + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var port)
               && port is >= 1 and <= 65535;
    }

    /// <summary>The options a route has now.</summary>
    public static RouteExtras OptionsOf(RouteConfig route) =>
        new(route.RedirectKeepPath, route.Hsts, route.Compress, route.BlockExploits, route.BlockedIps, route.RedirectKeepMethod, route.ResponseHeaders, route.Locations, BalancingOf(route),
            route.NoLog, route.Region);

    /// <summary>The balancing settings a route has now.</summary>
    public static RouteBalancingForm BalancingOf(RouteConfig route) =>
        new(route.ExtraUpstreams, route.LoadBalancing, route.HealthPath, route.HealthIntervalSeconds, route.HealthStatus);

    /// <summary>The redirect codes a route can answer with.</summary>
    public static readonly int[] RedirectCodes = [301, 302, 307, 308];

    /// <summary>301/302 let the browser turn a POST into a GET; 308/307 keep the method and the body.</summary>
    public static int RedirectCode(bool permanent, bool keepMethod) =>
        keepMethod ? (permanent ? 308 : 307) : (permanent ? 301 : 302);

    /// <summary>Splits a redirect code into "permanent" and "keeps the method"; false for anything but 301, 302, 307 and 308.</summary>
    public static bool TrySplitRedirectCode(int code, out bool permanent, out bool keepMethod)
    {
        permanent = code is 301 or 308;
        keepMethod = code is 307 or 308;
        return RedirectCodes.Contains(code);
    }

    /// <summary>host, host:port, or an http(s) URL - what Caddy can dial.</summary>
    public static bool IsUpstream(string value)
    {
        if (value.Any(char.IsWhiteSpace)) return false;
        if (value.Contains("://"))
            return Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
                   uri.Scheme is "http" or "https" or "h2c" && !string.IsNullOrEmpty(uri.Host);
        // Caddy refuses the whole config for a port that does not exist.
        return HostAndPort().IsMatch(value) && (value.LastIndexOf(':') is var colon && (colon < 0 || value.EndsWith(']'))
            || int.TryParse(value[(colon + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var port) && port is >= 1 and <= 65535);
    }

    /// <summary>Checks the target of a redirect: an http(s) address without spaces or braces. Caddy fills {placeholders} into the Location
    /// header ({env.*} would hand out its environment), so braces are refused.</summary>
    public static string? CheckRedirectTarget(string url)
    {
        if (!IsHttpUrl(url)) return "The redirect target must be an http:// or https:// URL.";
        if (url.Any(c => c is '{' or '}' || char.IsWhiteSpace(c) || char.IsControl(c)))
            return "The redirect target must not contain spaces, { or }.";
        return null;
    }

    private static bool IsHttpUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && !string.IsNullOrEmpty(uri.Host);

    /// <summary>A plain domain name (or IP address): no scheme, path or port.</summary>
    public static bool IsHostName(string value) => HostName().IsMatch(value);

    // Dot-separated labels of letters, digits, hyphen and underscore; a label starts and ends with a letter or digit.
    [GeneratedRegex(@"^[a-z0-9_]([a-z0-9_-]*[a-z0-9_])?(\.[a-z0-9_]([a-z0-9_-]*[a-z0-9_])?)*$", RegexOptions.IgnoreCase)]
    private static partial Regex HostName();

    [GeneratedRegex(@"^([A-Za-z0-9]([A-Za-z0-9._-]*[A-Za-z0-9])?|\[[0-9A-Fa-f:.]+\])(:\d{1,5})?$")]
    private static partial Regex HostAndPort();
}
