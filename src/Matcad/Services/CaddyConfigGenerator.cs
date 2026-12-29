using Matcad.Config;

namespace Matcad.Services;

/// <summary>
/// Builds a complete Caddy JSON config from the stored providers, routes and
/// authentications. The result is pushed to Caddy's admin API (/load).
///
/// Structure produced:
///   admin        -> keep the admin API reachable on the docker network
///   logging      -> JSON access log and TLS log to the shared volume (Matcad ingests both)
///   apps.http    -> one route per enabled Matcad route (host matcher +
///                   optional guard (IP lists, required header, country rule) + auth handler +
///                   reverse_proxy / fallback redirect)
///   apps.tls     -> ACME DNS-01 automation policy per wildcard route
/// </summary>
public class CaddyConfigGenerator
{
    private readonly ConfigStore _store;
    private readonly RouteProvider _routes;
    private readonly IConfiguration _cfg;
    private readonly GeoIpDatabase? _geo;

    /// <param name="geo">The GeoIP database of the country rules; without it a route with a rule answers 503.</param>
    public CaddyConfigGenerator(ConfigStore store, RouteProvider routes, IConfiguration cfg, GeoIpDatabase? geo = null)
    {
        _store = store;
        _routes = routes;
        _cfg = cfg;
        _geo = geo;
    }

    public string AccessLogPath =>
        (_cfg["Matcad:CaddyLogDir"] ?? "/caddy-logs").TrimEnd('/') + "/access.log";

    /// <summary>The TLS log (certificate management) in the same folder: <see cref="TlsLogIngestService"/> reads it.</summary>
    public string TlsLogPath => TlsLogIngestService.PathOf(_cfg);

    /// <summary>The URL Caddy uses to reach Matcad for forward-auth verification.</summary>
    private string MatcadUpstream => _cfg["Matcad:SelfUpstream"] ?? "matcad:4433";

    public object Build()
    {
        var settings = _store.Settings;
        // Manual routes merged with Docker-derived routes (manual wins on collision).
        var enabled = _routes.All().Where(r => r.Enabled).ToList();
        // Host-matched routes (served by the main :80/:443 server) vs. port-bound routes
        // (each gets its own listener on a dedicated port — DNS-free, used by matOS embedding).
        var routes = enabled.Where(r => !(r.ListenPort > 0) && !r.IsPassthrough && !string.IsNullOrWhiteSpace(r.Host)).ToList();
        var passthrough = Passthrough(enabled, AdminPorts);
        var portRoutes = enabled.Where(r => r.ListenPort > 0 && !string.IsNullOrWhiteSpace(r.Upstream)).ToList();

        // Specific hosts must be matched before wildcards.
        var ordered = routes.OrderBy(r => r.Wildcard ? 1 : 0).ThenBy(r => r.Host).ToList();

        // The login page is served ON the protected host (via a /auth/* bypass route)
        // whenever the verify endpoint issues a RELATIVE redirect to /auth/portal:
        // that is inline mode, and also redirect mode when no portal URL resolves
        // (Verify falls back to relative). Without the bypass route that fallback
        // would loop forever, so keep the two in sync.
        var mode = (settings.PortalMode ?? "inline").ToLowerInvariant();
        var serveAuthLocally = mode != "unauthorized"
            && (mode != "redirect" || string.IsNullOrWhiteSpace(settings.EffectivePortalUrl()));
        var httpRoutes = new List<object>();
        // Plain HTTP to a known host goes to HTTPS. Caddy's automatic redirects cannot do it here: the main server listens on :80 and :443,
        // and Caddy inserts its redirect routes AFTER the last route with a host matcher - our host routes match both schemes, so they
        // answered plain HTTP themselves. ACME HTTP-01 challenges are answered by the server before any route; unknown hosts are not in
        // the list and reach the unknown-host answer; the login portal (/auth/*) is on the same hosts and moves to HTTPS with them.
        var tlsHosts = ordered.Select(r => r.Host).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        // A route that is not logged is not logged on its way to HTTPS either: the redirect is shared by all hosts, so the hosts of such routes
        // are marked first (a logged name of its own below a wildcard that is not logged keeps its line).
        var noLogHosts = ordered.Where(r => r.NoLog).Select(r => r.Host).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (noLogHosts.Count > 0)
            httpRoutes.Add(BuildHttpLogSkipRoute(noLogHosts,
                ordered.Where(r => !r.NoLog && !r.Wildcard).Select(r => r.Host).Distinct(StringComparer.OrdinalIgnoreCase).ToList()));
        if (tlsHosts.Count > 0)
            httpRoutes.Add(BuildHttpsRedirect(tlsHosts));
        foreach (var r in ordered)
        {
            // Serve /auth/* on the protected host itself (proxied to Matcad,
            // unprotected) so the login never leaves the host.
            if (serveAuthLocally && UsesMatcadAuth(r))
                httpRoutes.Add(BuildAuthPathRoute(r));
            // Matcad's own live log is one request that lasts as long as the dashboard is open: logged, it would only skew the durations.
            if (r.Source == "system")
                httpRoutes.Add(BuildLogSkipRoute(r.Host, LiveLogPath));
            httpRoutes.Add(BuildRoute(r));
        }
        // Plain HTTP for the names of a passthrough zone: after the host routes (a host route of a name below the zone keeps its own), before
        // the unknown-host answer. Matched by a regexp on the host, not by a host matcher: no certificate, no redirect to HTTPS for them.
        foreach (var p in passthrough.Where(p => !string.IsNullOrWhiteSpace(p.Upstream)))
            httpRoutes.Add(BuildPassthroughHttpRoute(p));

        // With both logs switched off Caddy writes no access log at all: no server names a logger, and the logger itself is left out.
        var logOn = settings.RequestLogEnabled || settings.LiveLogEnabled;
        var main = new Dictionary<string, object?>
        {
            // Caddy's /id/ endpoint finds this only while Caddy runs Matcad's config (the restart check, CaddyService.ProbeAsync).
            ["@id"] = CaddyService.MainServerId,
            ["listen"] = new[] { ":80", ":443" },
            ["routes"] = httpRoutes
        };
        // Route this server's access logs to the "matcad" logger so the file log captures them.
        if (logOn) main["logs"] = ServerLogs();
        // Only with a passthrough route: without one the server stays exactly as it always was.
        if (passthrough.Count > 0)
            main["listener_wrappers"] = new object[]
            {
                BuildPassthroughWrapper(passthrough, routes.Select(r => r.Host)),
                new Dictionary<string, object?> { ["wrapper"] = "tls" }
            };
        var servers = new Dictionary<string, object?> { ["matcad"] = main };

        // Port-bound routes: one server per port, listening on :<port>, no host matcher — reachable
        // DNS-free as http://<host>:<port>. matOS uses these so embedded apps work over a bare
        // hostname/IP where a wildcard app domain can't resolve.
        foreach (var pr in portRoutes)
        {
            var port = new Dictionary<string, object?>
            {
                ["listen"] = new[] { $":{pr.ListenPort}" },
                ["routes"] = BuildPortServerRoutes(pr, serveAuthLocally)
            };
            // A server without a logger writes nothing: the port routes are logged like the host routes.
            if (logOn) port["logs"] = ServerLogs();
            servers[$"port_{pr.ListenPort}"] = port;
        }

        // Caddy's default logger (stderr, the container log) would write every access line a second time, unfiltered, and every
        // request to the admin API (Matcad asks it every 10 s): both are left out of it.
        var logs = new Dictionary<string, object?>
        {
            ["default"] = new Dictionary<string, object?> { ["exclude"] = new[] { "admin.api", AccessLoggerName } }
        };
        if (logOn)
            logs["access"] = new Dictionary<string, object?>
            {
                ["writer"] = new Dictionary<string, object?>
                {
                    ["output"] = "file",
                    ["filename"] = AccessLogPath,
                    ["roll"] = true,
                    ["roll_size_mb"] = 10,
                    // Matcad reads only the current file: one rolled file is enough to bridge a restart.
                    ["roll_keep"] = 1
                },
                ["encoder"] = BuildAccessEncoder(),
                ["include"] = new[] { AccessLoggerName }
            };
        // Why a certificate could not be made: what Caddy's certificate management says (INFO and above), as JSON in a file of its own beside the
        // access log, whatever the request log switches say; TlsLogIngestService reads it. Caddy's stderr keeps these lines too (not excluded there).
        logs["tls"] = new Dictionary<string, object?>
        {
            ["writer"] = new Dictionary<string, object?>
            {
                ["output"] = "file",
                ["filename"] = TlsLogPath,
                ["roll"] = true,
                ["roll_size_mb"] = 5,
                ["roll_keep"] = 1
            },
            ["encoder"] = new Dictionary<string, object?> { ["format"] = "json" },
            ["level"] = "INFO",
            ["include"] = TlsLog.Loggers
        };

        var config = new Dictionary<string, object?>
        {
            ["admin"] = new Dictionary<string, object?> { ["listen"] = "0.0.0.0:2019" },
            ["logging"] = new Dictionary<string, object?> { ["logs"] = logs },
            ["apps"] = new Dictionary<string, object?>
            {
                ["http"] = new Dictionary<string, object?>
                {
                    ["servers"] = servers
                }
            }
        };

        var tls = BuildTls(routes, settings);
        if (tls != null)
            ((Dictionary<string, object?>)config["apps"]!)["tls"] = tls;

        return config;
    }

    /// <summary>308 from http://host/path?query to https://host/path?query for the hosts of the routes. The host placeholder can only
    /// be one of these names (the host matcher picked the request), the URI is the request's own.</summary>
    private static Dictionary<string, object?> BuildHttpsRedirect(List<string> hosts) => new()
    {
        ["match"] = new[] { new Dictionary<string, object?> { ["host"] = hosts, ["protocol"] = "http" } },
        ["handle"] = new[]
        {
            new Dictionary<string, object?>
            {
                ["handler"] = "static_response",
                ["status_code"] = 308,
                ["headers"] = new Dictionary<string, object?> { ["Location"] = new[] { "https://{http.request.host}{http.request.uri}" } }
            }
        },
        ["terminal"] = true
    };

    /// <summary>The ports of Caddy's admin API (<see cref="CaddyAdminAddress.Ports"/>).</summary>
    private IReadOnlySet<int> AdminPorts =>
        CaddyAdminAddress.Ports(_store.Settings.RawCaddyJson);

    /// <summary>
    /// The routes of the server of a port route: the route's chain, after the login pages of a Matcad authentication (<c>/auth/*</c> to Matcad, as on a
    /// host route) when the verify endpoint sends visitors to a relative <c>/auth/portal</c> - without them the portal would hit the forward-auth again, forever.
    /// </summary>
    private List<object> BuildPortServerRoutes(RouteConfig route, bool serveAuthLocally)
    {
        var routes = new List<object>();
        if (serveAuthLocally && UsesMatcadAuth(route))
            routes.Add(BuildAuthPathRoute(route));
        routes.Add(new Dictionary<string, object?> { ["handle"] = WithLogSkip(route, BuildHandlers(route)) });
        return routes;
    }

    /// <summary>
    /// The TLS passthrough zones: no host matcher anywhere (so Caddy never asks for a certificate for them), the innermost zone first.
    /// One that a hand-edited file broke (a zone that is no name, an upstream that is no host:port, an upstream on the port of Caddy's admin API)
    /// is left out: it would only go nowhere, or somewhere it must not.
    /// </summary>
    private static List<RouteConfig> Passthrough(IEnumerable<RouteConfig> enabled, IReadOnlySet<int> adminPorts) =>
        enabled.Where(r => !(r.ListenPort > 0) && r.IsPassthrough && IsUsablePassthrough(r) && CaddyAdminAddress.FirstAdminUpstream(r, adminPorts) == null)
            .OrderByDescending(r => r.PassthroughZone.Length).ThenBy(r => r.Host, StringComparer.Ordinal).ToList();

    /// <summary>The passthrough route that takes the names no route serves (the first one, should a hand-edited file have several).</summary>
    private static RouteConfig? CatchAll(List<RouteConfig> passthrough) =>
        passthrough.Where(p => p.PassthroughCatchAll).OrderBy(p => p.Host, StringComparer.Ordinal).FirstOrDefault();

    /// <summary>
    /// Plain HTTP for every host that no route has, to the HTTP upstream of the catch-all passthrough route; null without one (or without its
    /// HTTP upstream). No matcher but the scheme: it has to stay the very last route but the unknown-host answer, after the routes of the extra
    /// JSON too, so <see cref="CaddyService"/> appends it after the merge (like <see cref="BuildUnknownHostRoute"/>, which it then hides for plain HTTP).
    /// </summary>
    public object? BuildCatchAllHttpRoute()
    {
        var catchAll = CatchAll(Passthrough(_routes.All().Where(r => r.Enabled), AdminPorts));
        if (catchAll == null || string.IsNullOrWhiteSpace(catchAll.Upstream)) return null;
        return new Dictionary<string, object?>
        {
            ["match"] = new[] { new Dictionary<string, object?> { ["protocol"] = "http" } },
            ["handle"] = PassthroughHttpHandlers(catchAll),
            ["terminal"] = true
        };
    }

    /// <summary>A stored passthrough route the generator can use (the rules of <see cref="RouteEditor"/>, checked again for a hand-edited file).</summary>
    internal static bool IsUsablePassthrough(RouteConfig r) =>
        r.Host.StartsWith("*.", StringComparison.Ordinal) && RouteEditor.IsHostName(r.PassthroughZone) && r.PassthroughZone.Contains('.')
        && RouteEditor.IsPassthroughUpstream(r.PassthroughUpstream!.Trim())
        && (string.IsNullOrWhiteSpace(r.Upstream) || RouteEditor.IsUpstream(r.Upstream.Trim()));

    /// <summary>
    /// A regexp (RE2, as Caddy's Go uses it) for every name below <paramref name="zone"/> at any depth (a.zone, b.a.zone), not the zone itself.
    /// A Caddy wildcard (<c>*.zone</c>) covers one label only, so the SNI and the host are matched by this instead. The zone passed the
    /// host-name check (letters, digits, - and _ between dots), so escaping the dots is enough.
    /// </summary>
    internal static string PassthroughPattern(string zone) =>
        "(?i)^(?:[a-z0-9_-]+\\.)+" + zone.ToLowerInvariant().Replace(".", "\\.") + "\\.?$";

    /// <summary>A server name at all: a ClientHello without one (a client that dialled an IP address) never matches it.</summary>
    internal const string AnyServerName = "^.+$";

    /// <summary>
    /// The layer4 listener wrapper (caddy-l4) of the main server, placed before the <c>tls</c> wrapper: it looks at the start of each
    /// connection, and a TLS ClientHello whose server name lies below a passthrough zone is handed on raw to the zone's TLS upstream
    /// (TLS is not terminated, the upstream shows its own certificate). Every other connection (other names, plain HTTP on :80, ACME)
    /// continues to Caddy's TLS and HTTP as before. A host route of a name below the zone keeps the name: it is left out of the match.
    /// With a catch-all route a last entry takes every server name that no host route of Matcad has (exact names and Matcad's wildcards,
    /// the system and Docker routes included: <paramref name="hosts"/>) to the catch-all's upstream; a ClientHello without a name goes on to Caddy.
    /// </summary>
    private static Dictionary<string, object?> BuildPassthroughWrapper(List<RouteConfig> passthrough, IEnumerable<string> hosts)
    {
        var known = hosts.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(h => h, StringComparer.Ordinal).ToList();
        var l4Routes = new List<object>();
        foreach (var p in passthrough)
        {
            var zone = p.PassthroughZone;
            l4Routes.Add(L4Route(PassthroughPattern(zone), known.Where(h => h.EndsWith("." + zone, StringComparison.OrdinalIgnoreCase)).ToList(), p));
        }
        if (CatchAll(passthrough) is { } catchAll)
            l4Routes.Add(L4Route(AnyServerName, known, catchAll));
        return new Dictionary<string, object?> { ["wrapper"] = "layer4", ["routes"] = l4Routes };

        // The server names of the pattern, except those a host route has (the sni matcher reads *.example.com as Caddy's host matcher does).
        static Dictionary<string, object?> L4Route(string pattern, List<string> except, RouteConfig p)
        {
            var match = new Dictionary<string, object?>
            {
                ["tls"] = new Dictionary<string, object?> { ["sni_regexp"] = new Dictionary<string, object?> { ["pattern"] = pattern } }
            };
            if (except.Count > 0)
                match["not"] = new[] { new Dictionary<string, object?> { ["tls"] = new Dictionary<string, object?> { ["sni"] = except } } };
            return new Dictionary<string, object?>
            {
                ["match"] = new[] { match },
                ["handle"] = new[]
                {
                    new Dictionary<string, object?>
                    {
                        ["handler"] = "proxy",
                        ["upstreams"] = new[] { new Dictionary<string, object?> { ["dial"] = new[] { p.PassthroughUpstream!.Trim() } } }
                    }
                }
            };
        }
    }

    /// <summary>Plain HTTP for the names below a passthrough zone, to the route's HTTP upstream (the visitor's Host header goes along).</summary>
    private Dictionary<string, object?> BuildPassthroughHttpRoute(RouteConfig route) => new()
    {
        ["match"] = new[]
        {
            new Dictionary<string, object?>
            {
                ["protocol"] = "http",
                ["vars_regexp"] = new Dictionary<string, object?>
                {
                    ["{http.request.host}"] = new Dictionary<string, object?> { ["pattern"] = PassthroughPattern(route.PassthroughZone) }
                }
            }
        },
        ["handle"] = PassthroughHttpHandlers(route),
        ["terminal"] = true
    };

    private List<object> PassthroughHttpHandlers(RouteConfig route) => WithLogSkip(route,
    [
        // Caddy announces HTTP/3 on :443 in every answer; for these names that is the upstream's business (Caddy's QUIC has no certificate for them).
        new Dictionary<string, object?>
        {
            ["handler"] = "headers",
            ["response"] = new Dictionary<string, object?> { ["deferred"] = true, ["delete"] = new[] { "Alt-Svc" } }
        },
        BuildProxy(route, route.Upstream!, toRouteUpstream: true, StripsAuthCookie(route, route.AllUpstreams))
    ]);

    /// <summary>The page of the "notfound" mode for unknown hosts. Fixed text: Caddy fills placeholders into a body, so nothing from outside goes in.</summary>
    internal const string NotFoundPage =
        "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">" +
        "<title>Not found</title></head><body>" +
        "<h1>Not found</h1><p>There is no site under this address.</p></body></html>";

    /// <summary>
    /// The last route of the main server: what a host that no route has gets (<see cref="MatcadSettings.UnknownHost"/>), or null for Caddy's own
    /// behaviour. It has no matcher, so it has to stay the very last route - after the routes of the extra JSON too (<see cref="CaddyService"/>
    /// appends it after the merge). Only plain HTTP and names that have a certificate get this far: for any other name the TLS handshake fails.
    /// A redirect target that is not valid (a hand-edited settings file) falls back to the page instead of passing through.
    /// </summary>
    public object? BuildUnknownHostRoute()
    {
        var settings = _store.Settings;
        object? handler = (settings.UnknownHost ?? "").Trim().ToLowerInvariant() switch
        {
            "notfound" => NotFound(),
            "drop" => new Dictionary<string, object?> { ["handler"] = "static_response", ["abort"] = true },
            "redirect" => RouteEditor.CheckRedirectTarget(settings.UnknownHostRedirect?.Trim() ?? "") == null
                ? new Dictionary<string, object?>
                {
                    ["handler"] = "static_response",
                    ["status_code"] = 302,
                    ["headers"] = new Dictionary<string, object?> { ["Location"] = new[] { RedirectLocation(settings.UnknownHostRedirect!.Trim()) } }
                }
                : NotFound(),
            _ => null
        };
        return handler == null ? null : new Dictionary<string, object?> { ["handle"] = new[] { handler }, ["terminal"] = true };

        static Dictionary<string, object?> NotFound() => new()
        {
            ["handler"] = "static_response",
            ["status_code"] = 404,
            ["headers"] = new Dictionary<string, object?>
            {
                ["Content-Type"] = new[] { "text/html; charset=utf-8" },
                ["Cache-Control"] = new[] { "no-store" }
            },
            ["body"] = NotFoundPage
        };
    }

    /// <summary>True when the route is protected by a Matcad forward-auth (which
    /// needs the /auth/* endpoints served on the protected host in inline mode).</summary>
    private bool UsesMatcadAuth(RouteConfig route) =>
        route.AuthenticationId is > 0 &&
        _store.Authentications.FirstOrDefault(a => a.Id == route.AuthenticationId)?.Type == AuthType.Matcad;

    /// <summary>Inline portal: an unprotected route on the same host that proxies
    /// /auth/* to Matcad, so the login page is served from the protected host
    /// itself and the Matcad host is never revealed. Placed before the protected
    /// route so the login endpoints are not caught by forward-auth.</summary>
    private Dictionary<string, object?> BuildAuthPathRoute(RouteConfig route)
    {
        var (dial, _) = ParseDial(MatcadUpstream);
        // A guarded host is closed to everything that does not pass the guard, the login pages included; what the guard could not close
        // (an invalid guard, a country rule without its database) the login pages must not open either.
        var (guard, closed) = GuardOf(route);
        var handlers = new List<object>(guard)
        {
            closed ?? new Dictionary<string, object?>
            {
                ["handler"] = "reverse_proxy",
                ["upstreams"] = new[] { new Dictionary<string, object?> { ["dial"] = dial } }
            }
        };
        // A port route has its own server and no host: the path is all it matches there.
        var match = new Dictionary<string, object?>();
        if (!(route.ListenPort > 0)) match["host"] = new[] { route.Host };
        match["path"] = new[] { "/auth/*" };
        return new Dictionary<string, object?>
        {
            ["match"] = new[] { match },
            ["handle"] = WithLogSkip(route, handlers),
            ["terminal"] = true
        };
    }

    private Dictionary<string, object?> BuildRoute(RouteConfig route) => new()
    {
        ["match"] = new[] { new Dictionary<string, object?> { ["host"] = new[] { route.Host } } },
        ["handle"] = WithLogSkip(route, BuildHandlers(route)),
        ["terminal"] = true
    };

    /// <summary>The logger every server names when a log is on; the file logger takes only its lines.</summary>
    internal const string AccessLoggerName = "http.log.access.matcad";

    /// <summary>The path of Matcad's live log (Server-Sent Events, see Program.cs).</summary>
    internal const string LiveLogPath = "/logs/stream";

    private static Dictionary<string, object?> ServerLogs() => new() { ["default_logger_name"] = "matcad" };

    /// <summary>Tells Caddy not to write the access-log line of this request.</summary>
    private static Dictionary<string, object?> LogSkip() => new() { ["handler"] = "vars", ["log_skip"] = true };

    /// <summary>
    /// The handlers of a route that is not logged (<see cref="RouteConfig.NoLog"/>) start with <see cref="LogSkip"/>. It sits in front of the
    /// chain, outside <see cref="BuildHandlers"/>, so the guard stays that chain's first handler; a refusal of the guard is not logged either.
    /// </summary>
    private static List<object> WithLogSkip(RouteConfig route, List<object> handlers) => route.NoLog ? [LogSkip(), .. handlers] : handlers;

    /// <summary>A route that only marks the requests of one path of a host as not logged and lets them go on to the host's own route.</summary>
    private static Dictionary<string, object?> BuildLogSkipRoute(string host, string path) => new()
    {
        ["match"] = new[] { new Dictionary<string, object?> { ["host"] = new[] { host }, ["path"] = new[] { path } } },
        ["handle"] = new[] { LogSkip() }
    };

    /// <summary>Marks plain HTTP to the hosts of routes that are not logged, before the shared redirect to HTTPS; not terminal, the redirect
    /// still answers. <paramref name="loggedHosts"/> (exact names of logged routes) are left out, in case a wildcard that is not logged covers them.</summary>
    private static Dictionary<string, object?> BuildHttpLogSkipRoute(List<string> hosts, List<string> loggedHosts)
    {
        var match = new Dictionary<string, object?> { ["host"] = hosts, ["protocol"] = "http" };
        if (loggedHosts.Count > 0)
            match["not"] = new[] { new Dictionary<string, object?> { ["host"] = loggedHosts } };
        return new Dictionary<string, object?> { ["match"] = new[] { match }, ["handle"] = new[] { LogSkip() } };
    }

    private const string GuardInvalid = "Matcad: the access guard of this route is invalid, so the route is not served.";

    internal const string RegionUnavailable =
        "Matcad: the country rule of this route needs the GeoIP database, which is not available, so the route is not served.";

    /// <summary>The addresses that have no country (loopback, private, CGNAT/Tailscale, link-local; IPv4 and IPv6), let through by a country
    /// rule that allows private networks. Written out: Caddy expands its "private_ranges" shortcut only in a Caddyfile, not in JSON.</summary>
    internal static readonly string[] PrivateRanges =
        ["127.0.0.0/8", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "100.64.0.0/10", "169.254.0.0/16", "::1/128", "fc00::/7", "fe80::/10"];

    /// <summary>
    /// The guard in front of a route's chain (none, or one subroute) and what closes the route instead of serving it: 503 when a guard is
    /// invalid (also an invalid country rule or default), or when a country rule holds but the GeoIP database is not available - then the
    /// other guards still come first, so a refused address gets its 403 and nothing else.
    /// </summary>
    private (List<object> Guard, object? Closed) GuardOf(RouteConfig route)
    {
        var raw = RouteGuards.EffectiveRegion(route, _store.Settings);
        var (region, regionError) = RouteGuards.NormalizeRegion(raw);
        if (regionError != null) return ([], Unavailable(GuardInvalid));
        if (region is not { Mode: RegionModes.Allow or RegionModes.Block }) region = null;
        var dbPath = region == null ? null : _geo?.CaddyPath;
        var guard = new List<object>();
        if (route.HasGuards || dbPath != null)
        {
            // Fail closed: a route that asks for a guard is never served open, whatever is wrong with it.
            var built = BuildGuard(route, dbPath == null ? null : region, dbPath);
            if (built == null) return ([], Unavailable(GuardInvalid));
            guard.Add(built);
        }
        return region != null && dbPath == null ? (guard, Unavailable(RegionUnavailable)) : (guard, null);
    }

    private static Dictionary<string, object?> Unavailable(string message) => new()
    {
        ["handler"] = "static_response",
        ["status_code"] = 503,
        ["body"] = message
    };

    /// <summary>
    /// The guard of a route as a Caddy handler, or null when it cannot be built. A request is refused with 403 (and no body:
    /// nothing about what was expected) when its direct peer is not in the allowed addresses, or when it lacks the required
    /// header. Each refusal is a route of its own in a subroute, so a request has to get past both, and one that passes
    /// falls through to the rest of the chain.
    ///
    /// Caddy's <c>not</c> matcher matches when none of its matcher sets match; <c>remote_ip</c> looks at the TCP peer
    /// (X-Forwarded-For plays no part), and the header matcher compares the exact value (the validation keeps <c>*</c>
    /// and placeholders out of it).
    ///
    /// A country rule (<paramref name="region"/>, normalised, with the file Caddy reads) is the last refusal - the lookup costs the most:
    /// <c>not [private ranges, maxmind_geolocation]</c>, so a request is refused unless it comes from a private network (when the rule lets
    /// those through) or from an allowed country. The module's matcher matches for an ALLOWED request in both modes (allow_countries: listed;
    /// deny_countries: not listed), and it does not match on any error of its own (no client address, a lookup that fails), which refuses:
    /// fail closed. It reads Caddy's <c>client_ip</c>, which is the TCP peer as long as no trusted proxies are set (Matcad sets none), so the
    /// private ranges are matched on <c>client_ip</c> too: the two move together.
    /// </summary>
    private static object? BuildGuard(RouteConfig route, RegionPolicy? region = null, string? dbPath = null)
    {
        try
        {
            var refusals = new List<object>();
            if (route.AllowedIps.Count > 0)
            {
                var (ips, error) = RouteGuards.NormalizeIps(route.AllowedIps);
                // An unusable list must not turn into "no list": that would leave the route open.
                if (error != null || ips.Count == 0) return null;
                refusals.Add(Refusal(Refusals.NotAllowed, new Dictionary<string, object?> { ["remote_ip"] = new Dictionary<string, object?> { ["ranges"] = ips } }));
            }
            if (route.BlockedIps.Count > 0)
            {
                var (blocked, error) = RouteGuards.NormalizeIps(route.BlockedIps, RouteGuards.BlockedLabel);
                if (error != null || blocked.Count == 0) return null;
                refusals.Add(Refuse(Refusals.Address, new Dictionary<string, object?> { ["remote_ip"] = new Dictionary<string, object?> { ["ranges"] = blocked } }));
            }
            if (route.RequireHeader != null)
            {
                if (RouteGuards.CheckRequireHeader(route.RequireHeader) != null) return null;
                refusals.Add(Refusal(Refusals.Header, new Dictionary<string, object?>
                {
                    ["header"] = new Dictionary<string, object?>
                    {
                        [RouteGuards.CanonicalName(route.RequireHeader.Name)] = new[] { route.RequireHeader.Value }
                    }
                }));
            }
            if (region != null && dbPath != null)
            {
                if (region.Countries.Count == 0) return null;
                var allowed = new List<Dictionary<string, object?>>();
                if (region.AllowPrivate)
                    allowed.Add(new Dictionary<string, object?> { ["client_ip"] = new Dictionary<string, object?> { ["ranges"] = PrivateRanges } });
                allowed.Add(new Dictionary<string, object?>
                {
                    ["maxmind_geolocation"] = new Dictionary<string, object?>
                    {
                        ["db_path"] = dbPath,
                        [region.Mode == RegionModes.Allow ? "allow_countries" : "deny_countries"] = region.Countries
                    }
                });
                refusals.Add(Refuse(Refusals.Country, new Dictionary<string, object?> { ["not"] = allowed }));
            }
            return refusals.Count == 0 ? null : new Dictionary<string, object?> { ["handler"] = "subroute", ["routes"] = refusals };
        }
        catch
        {
            return null; // fail closed, see the caller
        }
    }

    /// <summary>403 for a request that does NOT match (an allow list, a required header).</summary>
    private static Dictionary<string, object?> Refusal(string reason, Dictionary<string, object?> matcher) =>
        Refuse(reason, new Dictionary<string, object?> { ["not"] = new[] { matcher } });

    /// <summary>403 (no body) for a request that matches one of the matcher sets. The access log says why (<see cref="Refusals"/>): a 403 of
    /// the service behind a route looks the same otherwise. The visitor learns nothing of it.</summary>
    private static Dictionary<string, object?> Refuse(string reason, params Dictionary<string, object?>[] matchers) => new()
    {
        ["match"] = matchers,
        ["handle"] = new object[]
        {
            new Dictionary<string, object?> { ["handler"] = "log_append", ["key"] = Refusals.LogField, ["value"] = reason },
            new Dictionary<string, object?> { ["handler"] = "static_response", ["status_code"] = 403 }
        },
        ["terminal"] = true
    };

    // What "block common exploits" refuses. Kept to what a normal site never sends: hidden folders of tools and files with secrets in
    // the path, and in the query SQL injection, script tags, PHP superglobals and path traversal (also percent-encoded).
    internal const string ExploitPathPattern = @"(?i)/\.(git|svn|hg|env|htaccess|htpasswd|ds_store)(/|$)|/(wp-config\.php|etc/passwd|proc/self/environ)$";
    internal const string ExploitQueryPattern =
        @"(?i)(union(\s|\+|%20)+(all(\s|\+|%20)+)?select|concat(\s|%20)*\(|base64_(en|de)code(\s|%20)*\(|(<|%3c)(\s|%20)*script|(globals|_request)(=|\[|%5b)|proc/self/environ|etc/passwd|\.\./|\.\.%2f|%2e%2e(/|%2f))";

    /// <summary>The "block common exploits" filter: 403 for a request whose path or query looks like an attack.</summary>
    private static Dictionary<string, object?> ExploitFilter() => new()
    {
        ["handler"] = "subroute",
        ["routes"] = new[]
        {
            Refuse(
                Refusals.Exploit,
                new Dictionary<string, object?> { ["path_regexp"] = new Dictionary<string, object?> { ["pattern"] = ExploitPathPattern } },
                // A CEL raw string takes the pattern as it is; Caddy turns the placeholder into a lookup of the query.
                new Dictionary<string, object?> { ["expression"] = "{http.request.uri.query}.matches(r'" + ExploitQueryPattern + "')" })
        }
    };

    /// <summary>The encoder of the access log. The log is a file on a shared volume, and Caddy would write every request and response
    /// header into it: cookies, authorization, the secret of a required header whatever its name. All of them are cut out, and so is the
    /// TLS detail: Matcad's ingest reads only host, path, method, status, client address and duration, and the lines stay short.
    /// The keys are sorted, so the JSON is the same for the same settings.</summary>
    private static Dictionary<string, object?> BuildAccessEncoder() => new()
    {
        ["format"] = "filter",
        ["wrap"] = new Dictionary<string, object?> { ["format"] = "json" },
        ["fields"] = new Dictionary<string, object?>
        {
            ["request>headers"] = new Dictionary<string, object?> { ["filter"] = "delete" },
            ["request>tls"] = new Dictionary<string, object?> { ["filter"] = "delete" },
            ["resp_headers"] = new Dictionary<string, object?> { ["filter"] = "delete" }
        }
    };

    /// <summary>The handler chain for a route (guard → framing-header strip → auth → reverse_proxy/redirect).
    /// Shared by host-matched routes and port-bound listener servers, so a guard holds wherever the chain is used.</summary>
    private List<object> BuildHandlers(RouteConfig route)
    {
        // The guard comes first, before authentication, the framing strip or the proxy: a refused request gets nothing else to look at.
        var (guarded, closed) = GuardOf(route);
        if (closed != null) return [.. guarded, closed];
        // The same for the rest of the access settings (a restored backup or a hand-edited file can carry values the editor would refuse).
        if (RouteGuards.Check(route) != null)
            return [.. guarded, Unavailable("Matcad: the access settings of this route are invalid, so the route is not served.")];
        // An upstream on the port of Caddy's admin API would publish the API (and every secret of Caddy's config): never served (the editor refuses it).
        if (CaddyAdminAddress.FirstAdminUpstream(route, AdminPorts) != null)
            return [.. guarded, Unavailable("Matcad: an upstream of this route is Caddy's admin API, so the route is not served.")];

        var handlers = new List<object>(guarded);

        if (route.BlockExploits) handlers.Add(ExploitFilter());

        // HSTS on every answer of the host (a login or an error too), so the browser keeps to HTTPS.
        if (route.Hsts)
            handlers.Add(new Dictionary<string, object?>
            {
                ["handler"] = "headers",
                ["response"] = new Dictionary<string, object?>
                {
                    ["set"] = new Dictionary<string, object?> { ["Strict-Transport-Security"] = new[] { "max-age=31536000" } }
                }
            });

        // Response headers of the route: deferred, so they are applied when the answer is written and win over (or remove) what the
        // upstream sent; names canonical, because Caddy sets a header under exactly the key it is given. The values are checked
        // (RouteGuards.Check above): no line breaks, no placeholders.
        if (route.ResponseHeaders.Count > 0)
        {
            var response = new Dictionary<string, object?> { ["deferred"] = true };
            var set = route.ResponseHeaders.Where(h => !h.Remove)
                .ToDictionary(h => RouteGuards.CanonicalName(h.Name), h => (object?)new[] { h.Value });
            var delete = route.ResponseHeaders.Where(h => h.Remove).Select(h => RouteGuards.CanonicalName(h.Name)).ToList();
            if (set.Count > 0) response["set"] = set;
            if (delete.Count > 0) response["delete"] = delete;
            handlers.Add(new Dictionary<string, object?> { ["handler"] = "headers", ["response"] = response });
        }

        // Optional: strip framing headers so the site can be embedded in an iframe (e.g. matOS).
        // Deferred so it runs after the upstream sets them; placed first so it wraps the response.
        if (route.AllowEmbedding)
            handlers.Add(new Dictionary<string, object?>
            {
                ["handler"] = "headers",
                ["response"] = new Dictionary<string, object?>
                {
                    ["deferred"] = true,
                    ["delete"] = new[] { "X-Frame-Options" },
                    ["replace"] = new Dictionary<string, object?>
                    {
                        ["Content-Security-Policy"] = new[]
                        {
                            new Dictionary<string, object?> { ["search_regexp"] = "frame-ancestors[^;]*;?\\s*", ["replace"] = "" }
                        }
                    }
                }
            });

        if (route.AuthenticationId is > 0)
        {
            var auth = _store.Authentications.FirstOrDefault(a => a?.Id == route.AuthenticationId);
            // Fail closed: a route that asks for a login must never be served without one, whatever went wrong
            // with the authentication (deleted, restored from a backup without it, a type this version does not know, no users).
            if (auth == null || !Enum.IsDefined(auth.Type) || (auth.Type == AuthType.BasicAuth && auth.Users is not { Count: > 0 }))
                return [.. guarded, Unavailable("Matcad: the authentication of this route is missing, of an unknown type or has no users, so the route is not served.")];
            handlers.AddRange(BuildAuthHandlers(auth));
        }

        // Compression wraps what the upstream answers (encode compresses only types and sizes worth it).
        if (route.Compress && !string.IsNullOrWhiteSpace(route.Upstream))
            handlers.Add(new Dictionary<string, object?>
            {
                ["handler"] = "encode",
                ["encodings"] = new Dictionary<string, object?> { ["zstd"] = new Dictionary<string, object?>(), ["gzip"] = new Dictionary<string, object?>() },
                ["prefer"] = new[] { "zstd", "gzip" }
            });

        handlers.Add(route.Locations.Count > 0 ? BuildLocations(route) : BuildTerminalHandler(route, StripsAuthCookie(route, route.AllUpstreams)));
        return handlers;
    }

    /// <summary>
    /// The custom locations of a route: a subroute that tries the most specific path first (/api/v2 before /api), each matching the path
    /// itself and everything below it, and ends with the route's own target for the rest. Everything before it (guard, exploit filter,
    /// headers, authentication, compression) holds for every location.
    /// </summary>
    private object BuildLocations(RouteConfig route)
    {
        var routes = new List<object>();
        foreach (var l in RouteLocations.MostSpecificFirst(route.Locations))
        {
            var handle = new List<object>();
            if (!string.IsNullOrEmpty(l.Upstream))
            {
                if (l.StripPath) handle.Add(new Dictionary<string, object?> { ["handler"] = "rewrite", ["strip_path_prefix"] = l.Path });
                handle.Add(BuildProxy(route, l.Upstream!, toRouteUpstream: false, StripsAuthCookie(route, [l.Upstream!])));
            }
            else
            {
                handle.Add(Redirect(l.RedirectCode, RedirectLocation(l.RedirectUrl!)));
            }
            routes.Add(new Dictionary<string, object?>
            {
                ["match"] = new[] { new Dictionary<string, object?> { ["path"] = new[] { l.Path, l.Path + "/*" } } },
                ["handle"] = handle,
                ["terminal"] = true
            });
        }
        routes.Add(new Dictionary<string, object?> { ["handle"] = new[] { BuildTerminalHandler(route, StripsAuthCookie(route, route.AllUpstreams)) } });
        return new Dictionary<string, object?> { ["handler"] = "subroute", ["routes"] = routes };
    }

    private static Dictionary<string, object?> Redirect(int status, string location) => new()
    {
        ["handler"] = "static_response",
        ["status_code"] = status,
        ["headers"] = new Dictionary<string, object?> { ["Location"] = new[] { location } }
    };

    /// <summary>
    /// Whether the proxies of a route remove the forward-auth cookies (<c>matcad_auth_*</c>, <see cref="AuthCookieStrip"/>): on every route while a
    /// Matcad authentication exists, whatever login the route has itself (or none, a basic auth, a Docker, port or passthrough route). The cookie is
    /// issued for the base domain, so the browser sends it to every site below it, and it is a bearer token for every host of its authentication:
    /// no site behind may log or replay it. Not on the way to Matcad itself (its system route, or <paramref name="upstreams"/> at Matcad's own
    /// address), whose login portal reads it; the forward-auth check and the login pages (<c>/auth/*</c>) go to Matcad as well and keep it. Without
    /// a Matcad authentication Matcad issues no such cookie, and the config stays as it was.
    /// </summary>
    private bool StripsAuthCookie(RouteConfig route, IEnumerable<string> upstreams) =>
        route.Source != "system" && _store.Authentications.Any(a => a?.Type == AuthType.Matcad) && !upstreams.Any(IsMatcadItself);

    /// <summary>An upstream that is Matcad (the address Caddy reaches it at for the forward-auth check).</summary>
    private bool IsMatcadItself(string upstream) =>
        string.Equals(ParseDial(upstream).Dial, ParseDial(MatcadUpstream).Dial, StringComparison.OrdinalIgnoreCase);

    /// <summary>How long a switched connection (WebSocket and the like) may go on after the config it began under was replaced.</summary>
    internal const string StreamCloseDelay = "24h";

    /// <summary>
    /// reverse_proxy to an upstream of the route. <paramref name="toRouteUpstream"/>: the route's own upstream, which gets the Host header and
    /// the headers of the route (they were set up for that one service; a location's upstream is another one and must not get a secret meant
    /// for it). The required header is removed on the way to every upstream, and so is the forward-auth cookie while a Matcad authentication
    /// exists (<paramref name="stripAuthCookie"/>, <see cref="StripsAuthCookie"/>).
    /// </summary>
    private static Dictionary<string, object?> BuildProxy(RouteConfig route, string upstream, bool toRouteUpstream, bool stripAuthCookie = false)
    {
        // The route's own target may be several upstreams (all http or all https, RouteBalancing.Check); a location has one.
        var dials = (toRouteUpstream ? route.AllUpstreams : [upstream]).Select(ParseDial).ToList();
        var isHttps = dials[0].IsHttps;
        var proxy = new Dictionary<string, object?>
        {
            ["handler"] = "reverse_proxy",
            ["upstreams"] = dials.Select(d => new Dictionary<string, object?> { ["dial"] = d.Dial }).ToArray(),
            // Every change in Matcad loads the config anew, and by default Caddy cuts off all WebSockets and other switched connections then:
            // terminals, remote desktops, a backup that has run for hours. This way they may come to their end.
            ["stream_close_delay"] = StreamCloseDelay
        };
        if (toRouteUpstream && dials.Count > 1)
            proxy["load_balancing"] = new Dictionary<string, object?>
            {
                ["selection_policy"] = new Dictionary<string, object?> { ["policy"] = route.LoadBalancing }
            };
        // Caddy asks every upstream on its own; an upstream that fails is left out until it answers as expected again.
        if (toRouteUpstream && route.HealthPath != null)
            proxy["health_checks"] = new Dictionary<string, object?>
            {
                ["active"] = new Dictionary<string, object?>
                {
                    ["uri"] = route.HealthPath,
                    ["interval"] = $"{route.HealthIntervalSeconds}s",
                    ["timeout"] = $"{Math.Min(5, route.HealthIntervalSeconds)}s",
                    ["expect_status"] = route.HealthStatus
                }
            };
        var host = toRouteUpstream ? RouteGuards.NormalizeUpstreamHost(route.UpstreamHost).Host : null;
        if (isHttps)
        {
            var tls = new Dictionary<string, object?>();
            if (route.InsecureSkipVerify) tls["insecure_skip_verify"] = true;
            // The name asked for is also the name the certificate has to carry (and the one the upstream picks its certificate by).
            if (host != null) tls["server_name"] = RouteGuards.TlsServerName(host);
            proxy["transport"] = new Dictionary<string, object?>
            {
                ["protocol"] = "http",
                ["tls"] = tls
            };
        }

        // Headers to the upstream. Caddy sets a header under exactly the key it is given, so the names are written the way
        // the HTTP stack writes them - otherwise "x-foo" would sit next to the "X-Foo" the visitor sent instead of replacing it.
        var set = new Dictionary<string, object?>();
        if (host != null) set["Host"] = new[] { host };
        if (toRouteUpstream)
            foreach (var h in route.UpstreamHeaders) set[RouteGuards.CanonicalName(h.Name)] = new[] { h.Value };
        // The secret of a required header was for this proxy: the website behind it (and any plugin or log there) must not see it.
        // Caddy deletes after it sets, so the validation keeps an upstream header of the same name out (RouteGuards.CheckNameClash).
        var delete = new List<string>();
        if (route.RequireHeader is { Name.Length: > 0 } required)
            delete.Add(RouteGuards.CanonicalName(required.Name));
        if (set.Count > 0 || delete.Count > 0 || stripAuthCookie)
        {
            var request = new Dictionary<string, object?>();
            if (set.Count > 0) request["set"] = set;
            if (delete.Count > 0) request["delete"] = delete;
            // The forward-auth cookie is a 12-hour bearer token for every host of its authentication: the site behind must not get it to log or replay.
            if (stripAuthCookie) request["replace"] = new Dictionary<string, object?> { ["Cookie"] = AuthCookieStrip };
            proxy["headers"] = new Dictionary<string, object?> { ["request"] = request };
        }
        return proxy;
    }

    /// <summary>
    /// Removes every <c>matcad_auth_&lt;id&gt;=...</c> from the Cookie header and keeps the other cookies intact: first those at the start (with the
    /// separator after them), then the later ones (with the separator before them). Caddy applies the replacements in order to each value of the
    /// header (a browser may send one per cookie over HTTP/2). RE2 syntax, no braces (Caddy fills placeholders in).
    /// </summary>
    internal static readonly object[] AuthCookieStrip =
    [
        new Dictionary<string, object?> { ["search_regexp"] = @"^(?:matcad_auth_\d+=[^;]*;?\s*)+", ["replace"] = "" },
        new Dictionary<string, object?> { ["search_regexp"] = @";\s*matcad_auth_\d+=[^;]*", ["replace"] = "" },
    ];

    /// <summary>reverse_proxy to the upstream, else redirect to the fallback URL.</summary>
    private static object BuildTerminalHandler(RouteConfig route, bool stripAuthCookie)
    {
        if (!string.IsNullOrWhiteSpace(route.Upstream))
            return BuildProxy(route, route.Upstream!, toRouteUpstream: true, stripAuthCookie);

        if (!string.IsNullOrWhiteSpace(route.FallbackUrl))
            return Redirect(route.RedirectStatus, RedirectLocation(route.FallbackUrl!, route.RedirectKeepPath));

        return new Dictionary<string, object?>
        {
            ["handler"] = "static_response",
            ["status_code"] = 503,
            ["body"] = "Matcad: no upstream configured for this route."
        };
    }

    /// <summary>
    /// Auth handler chain for a route. BasicAuth -> Caddy http_basic.
    /// Matcad -> forward_auth style verification against Matcad's /auth/verify
    /// (fully wired in M6).
    /// </summary>
    private IEnumerable<object> BuildAuthHandlers(AuthenticationConfig auth)
    {
        if (auth.Type == AuthType.BasicAuth)
        {
            var accounts = auth.Users.Select(u => new Dictionary<string, object?>
            {
                ["username"] = u.Username,
                // Caddy expects the base64-encoded hashed password bytes.
                ["password"] = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(u.PasswordHash))
            }).ToList();

            yield return new Dictionary<string, object?>
            {
                ["handler"] = "authentication",
                ["providers"] = new Dictionary<string, object?>
                {
                    ["http_basic"] = new Dictionary<string, object?>
                    {
                        ["hash"] = new Dictionary<string, object?> { ["algorithm"] = "bcrypt" },
                        ["accounts"] = accounts
                    }
                }
            };
        }
        else if (auth.Type == AuthType.Matcad)
        {
            // forward_auth: ask Matcad to verify the session; on 2xx continue,
            // otherwise Matcad responds with a redirect to its login portal.
            yield return new Dictionary<string, object?>
            {
                ["handler"] = "reverse_proxy",
                ["upstreams"] = new[] { new Dictionary<string, object?> { ["dial"] = MatcadUpstream } },
                ["rewrite"] = new Dictionary<string, object?>
                {
                    ["method"] = "GET",
                    ["uri"] = "/auth/verify"
                },
                ["headers"] = new Dictionary<string, object?>
                {
                    ["request"] = new Dictionary<string, object?>
                    {
                        ["set"] = new Dictionary<string, object?>
                        {
                            ["X-Forwarded-Method"] = new[] { "{http.request.method}" },
                            ["X-Forwarded-Uri"] = new[] { "{http.request.uri}" },
                            ["X-Forwarded-Host"] = new[] { "{http.request.hostport}" }, // with the port, so the login sends the user back to the same address
                            // Tells /auth/verify which authentication (and portal) applies.
                            ["X-Matcad-Auth"] = new[] { auth.Id.ToString() }
                        }
                    }
                },
                ["handle_response"] = new[]
                {
                    new Dictionary<string, object?>
                    {
                        ["match"] = new Dictionary<string, object?> { ["status_code"] = new[] { 2 } },
                        ["routes"] = new[]
                        {
                            new Dictionary<string, object?>
                            {
                                ["handle"] = new[]
                                {
                                    new Dictionary<string, object?>
                                    {
                                        ["handler"] = "headers",
                                        ["request"] = new Dictionary<string, object?>
                                        {
                                            ["set"] = new Dictionary<string, object?>
                                            {
                                                ["X-Matcad-User"] = new[] { "{http.reverse_proxy.header.X-Matcad-User}" }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            };
        }
        else
        {
            // A type this version does not know (BuildHandlers refuses it first): never nothing, which would leave the route open.
            yield return Unavailable("Matcad: the authentication of this route has an unknown type, so the route is not served.");
        }
    }

    private object? BuildTls(List<RouteConfig> routes, MatcadSettings settings)
    {
        var policies = new List<object>();

        foreach (var route in routes.Where(r => r.Wildcard && r.ProviderId is > 0))
        {
            var provider = _store.Providers.FirstOrDefault(p => p.Id == route.ProviderId);
            if (provider == null || string.IsNullOrWhiteSpace(provider.Type)) continue;

            // The Type IS the Caddy DNS module name, so any compiled-in module
            // (including custom ones not in the registry) works.
            // A credential called "name" (only a hand-edited file or an old backup can have one) must not replace the module.
            var dnsProvider = new Dictionary<string, object?>();
            foreach (var kv in provider.Credentials.Where(kv => !kv.Key.Equals(ProviderRules.ModuleKey, StringComparison.OrdinalIgnoreCase)))
                dnsProvider[kv.Key] = kv.Value;
            dnsProvider[ProviderRules.ModuleKey] = provider.Type;

            var dns = new Dictionary<string, object?> { ["provider"] = dnsProvider };
            // Tuning for slow DNS providers (e.g. netcup): wait before validating,
            // and relax or disable Caddy's own propagation self-check.
            if (settings.AcmePropagationDelaySeconds > 0)
                dns["propagation_delay"] = $"{settings.AcmePropagationDelaySeconds}s";
            if (settings.AcmePropagationTimeoutSeconds < 0)
                dns["propagation_timeout"] = -1;                 // skip the propagation check
            else if (settings.AcmePropagationTimeoutSeconds > 0)
                dns["propagation_timeout"] = $"{settings.AcmePropagationTimeoutSeconds}s";

            var issuer = new Dictionary<string, object?>
            {
                ["module"] = "acme",
                ["challenges"] = new Dictionary<string, object?> { ["dns"] = dns }
            };
            // Per-domain email overrides the global one; fall back to the global
            // setting when the route doesn't specify its own.
            if (AcmeAddress.Usable(string.IsNullOrWhiteSpace(route.AcmeEmail) ? settings.AcmeEmail : route.AcmeEmail) is { } acmeEmail)
                issuer["email"] = acmeEmail;

            // One wildcard cert per domain. Caddy subsumes concrete subdomains
            // (app.example.com, ...) under the *.example.com subject, so they are
            // served from this single cert instead of getting their own.
            // The apex (example.com) is only added when a route actually needs it.
            var apexHost = route.Host.StartsWith("*.") ? route.Host[2..] : route.Host;
            var subjects = new List<string> { route.Host };
            if (routes.Any(x => string.Equals(x.Host, apexHost, StringComparison.OrdinalIgnoreCase)))
                subjects.Add(apexHost);

            policies.Add(new Dictionary<string, object?>
            {
                ["subjects"] = subjects,
                ["issuers"] = new[] { issuer }
            });
        }

        if (policies.Count == 0) return null;
        return new Dictionary<string, object?>
        {
            ["automation"] = new Dictionary<string, object?> { ["policies"] = policies }
        };
    }

    /// <summary>
    /// The policy for the hosts that get a certificate of their own: Caddy's defaults with the ACME e-mail address of the settings. It names no hosts,
    /// so <see cref="CaddyService"/> puts it behind all others; localhost, private IP addresses and names like nas.local stay with Caddy's internal CA by
    /// themselves (checked against a real Caddy), the others need <see cref="InternalAddresses"/>. Null without an address or without such a host: the config stays as it was.
    /// </summary>
    public object? BuildDefaultTlsPolicy()
    {
        if (AcmeAddress.Usable(_store.Settings.AcmeEmail) is not { } email) return null;
        var plan = CertificatePlanner.Plan(_routes.All().Where(r => !(r.ListenPort > 0)), _store.Providers);
        if (plan.Individual.Count == 0) return null;
        return new Dictionary<string, object?>
        {
            ["issuers"] = new[] { new Dictionary<string, object?> { ["module"] = "acme", ["email"] = email } }
        };
    }

    /// <summary>The IP addresses that routes have as their host. Caddy gives a public one its internal CA only while there is no policy at all; beside
    /// the policy above it would order a certificate for it, which the authority refuses again and again.</summary>
    public IReadOnlyList<string> InternalAddresses() =>
        CertificatePlanner.Plan(_routes.All().Where(r => !(r.ListenPort > 0)), _store.Providers).Internal.Where(h => System.Net.IPAddress.TryParse(h, out _)).ToList();

    /// <summary>The Location of a redirect. Caddy replaces {placeholders} in it, so braces are sent percent-encoded: only a trailing
    /// {http.request.uri} stays a placeholder: what <paramref name="keepPath"/> adds (path and query of the request), and what older
    /// versions of the Caddyfile import stored for <c>redir https://target{uri}</c>.</summary>
    public static string RedirectLocation(string url, bool keepPath = false)
    {
        const string KeepUri = "{http.request.uri}";
        var keep = keepPath || url.EndsWith(KeepUri, StringComparison.Ordinal);
        var target = (url.EndsWith(KeepUri, StringComparison.Ordinal) ? url[..^KeepUri.Length] : url).Replace("{", "%7B").Replace("}", "%7D");
        // The request URI starts with a slash: the target must not end with one, or the path would start with two.
        return keep ? target.TrimEnd('/') + KeepUri : target;
    }

    /// <summary>Turns "http://host:8080" or "host:8080" into a Caddy dial + https flag.</summary>
    private static (string Dial, bool IsHttps) ParseDial(string upstream) => RouteBalancing.ParseDial(upstream);
}
