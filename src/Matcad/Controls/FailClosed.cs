using Matcad.Config;
using Matcad.Services;

namespace Matcad.Controls;

/// <summary>Why a route answers 503 instead of serving its target. <paramref name="NeedsGeoIp"/>: only because the GeoIP database of its country
/// rule is not loaded (the dashboard has an entry of its own for that, with the way to the settings). <paramref name="AuthenticationId"/>: the
/// authentication that closes it, when that is where it is repaired.</summary>
public sealed record ClosedReason(string Text, bool NeedsGeoIp, long? AuthenticationId = null);

/// <summary>
/// The routes Matcad does not serve but closes with a 503 (fail closed), in words for the pages: the routes list marks them, the dashboard counts
/// them. The conditions and their order are those of <c>CaddyConfigGenerator.BuildHandlers</c> (its guard first, then the access settings, the
/// admin port, the authentication, the target), so the pages say exactly what Caddy answers; a test builds the config for each case and compares.
/// </summary>
public sealed class FailClosed
{
    private readonly MatcadSettings _settings;
    private readonly IReadOnlyList<AuthenticationConfig> _authentications;
    private readonly string? _geoIpPath;
    private readonly IReadOnlySet<int> _adminPorts;

    /// <param name="geoIpPath">The GeoIP database as Caddy gets it (<see cref="GeoIpDatabase.CaddyPath"/>); null when there is none Caddy can use.</param>
    public FailClosed(MatcadSettings settings, IReadOnlyList<AuthenticationConfig> authentications, string? geoIpPath)
    {
        _settings = settings;
        _authentications = authentications;
        _geoIpPath = geoIpPath;
        _adminPorts = CaddyAdminAddress.Ports(settings.RawCaddyJson);
    }

    public static FailClosed For(ConfigStore store, GeoIpDatabase geo) => new(store.Settings, store.Authentications, geo.CaddyPath);

    /// <summary>Why the route answers 503, or null when it is served (or not served at all: switched off, a passthrough zone, nothing to listen for).</summary>
    public ClosedReason? Of(RouteConfig route)
    {
        if (!route.Enabled || route.IsPassthrough) return null;
        if (route.ListenPort > 0 ? string.IsNullOrWhiteSpace(route.Upstream) : string.IsNullOrWhiteSpace(route.Host)) return null;

        // The guard (GuardOf): the country rule that holds, its own or the default; then the guard itself; then a rule without its database.
        var raw = RouteGuards.EffectiveRegion(route, _settings);
        var (region, regionError) = RouteGuards.NormalizeRegion(raw);
        if (regionError != null)
            return new(RouteGuards.InheritsRegion(route) ? "The default country rule (Settings, Region) is not valid." : "Its country rule is not valid.", false);
        if (region is not { Mode: RegionModes.Allow or RegionModes.Block }) region = null;
        var withDatabase = region != null && _geoIpPath != null;
        if ((route.HasGuards || withDatabase) && !GuardBuilds(route, withDatabase ? region : null))
            return new("Its access guard is not valid.", false);
        if (region != null && _geoIpPath == null)
            return new("Its country rule needs the GeoIP database, which is not loaded.", true);

        // What a restored backup or a hand-edited file can carry and the editor refuses (field and reason, never a value).
        if (RouteGuards.Check(route) is { } invalid)
            return new($"A stored setting is not valid: {invalid}", false);
        if (CaddyAdminAddress.FirstAdminUpstream(route, _adminPorts) != null)
            return new("An upstream is on the port of Caddy's admin API.", false);

        if (route.AuthenticationId is > 0)
        {
            var auth = _authentications.FirstOrDefault(a => a?.Id == route.AuthenticationId);
            if (auth == null) return new("Its authentication no longer exists.", false);
            if (!Enum.IsDefined(auth.Type)) return new($"The authentication '{auth.Name}' has a type this version does not know.", false, auth.Id);
            if (auth.Type == AuthType.BasicAuth && auth.Users is not { Count: > 0 }) return new($"The authentication '{auth.Name}' has no users.", false, auth.Id);
        }

        if (route.Locations.Count == 0 && string.IsNullOrWhiteSpace(route.Upstream) && string.IsNullOrWhiteSpace(route.FallbackUrl))
            return new("It has neither an upstream nor a redirect target.", false);
        return null;
    }

    /// <summary>Whether the guard can be built (<c>CaddyConfigGenerator.BuildGuard</c> is not null): every list it names is usable and something
    /// is refused at all. An unusable list must not turn into "no list", so the generator closes the route instead.</summary>
    private static bool GuardBuilds(RouteConfig route, RegionPolicy? region)
    {
        try
        {
            var refusals = 0;
            if (route.AllowedIps.Count > 0)
            {
                var (ips, error) = RouteGuards.NormalizeIps(route.AllowedIps);
                if (error != null || ips.Count == 0) return false;
                refusals++;
            }
            if (route.BlockedIps.Count > 0)
            {
                var (blocked, error) = RouteGuards.NormalizeIps(route.BlockedIps, RouteGuards.BlockedLabel);
                if (error != null || blocked.Count == 0) return false;
                refusals++;
            }
            if (route.RequireHeader != null)
            {
                if (RouteGuards.CheckRequireHeader(route.RequireHeader) != null) return false;
                refusals++;
            }
            if (region != null)
            {
                if (region.Countries.Count == 0) return false;
                refusals++;
            }
            return refusals > 0;
        }
        catch
        {
            return false; // the generator closes the route on any failure of its own, and so does this
        }
    }
}
