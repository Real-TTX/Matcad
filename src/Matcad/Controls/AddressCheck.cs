using System.Net;
using Matcad.Config;
using Matcad.Services;

namespace Matcad.Controls;

/// <summary>
/// "Check an address" (Settings, Region): whether the default country rule lets an address in, and the routes whose own rule decides differently.
/// The decision is <see cref="RouteGuards.DecideRegion"/>, with the database Caddy uses.
/// </summary>
public sealed class AddressCheck
{
    /// <summary>A route with a country rule of its own that answers this address differently.</summary>
    public sealed record OtherAnswer(RouteConfig Route, RegionVerdict Verdict, string Rule);

    /// <summary>"Belgium", "Private network", "No country known".</summary>
    public string Who { get; }

    public RegionVerdict Verdict { get; }

    public IReadOnlyList<OtherAnswer> Different { get; }

    private readonly bool _rule;

    public AddressCheck(IPAddress address, MatcadSettings settings, IEnumerable<RouteConfig> routes, GeoIpDatabase geo)
    {
        var country = geo.Look(address);
        var database = geo.CaddyPath != null;
        var fallback = RouteGuards.EffectiveRegion(new RouteConfig(), settings);
        _rule = fallback != null;
        Who = RouteGuards.IsPrivateNetwork(address) ? "Private network"
            : country.Code != null ? Countries.NameOf(country.Code)
            : geo.FilePath == null ? "Country unknown" : "No country known";
        Verdict = RouteGuards.DecideRegion(fallback, address, country, database);
        Different = routes
            .Where(r => r.Enabled && !r.IsPassthrough && !RouteGuards.InheritsRegion(r))
            .Select(r => new OtherAnswer(r, RouteGuards.DecideRegion(RouteGuards.EffectiveRegion(r, settings), address, country, database), Countries.Describe(r.Region)))
            .Where(e => e.Verdict != Verdict)
            .OrderBy(e => e.Route.Host, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Route.ListenPort)
            .ToList();
    }

    /// <summary>"Belgium: blocked by the default rule."</summary>
    public string Answer => Verdict switch
    {
        RegionVerdict.Allowed => _rule ? $"{Who}: allowed." : $"{Who}: allowed, there is no default rule.",
        RegionVerdict.Blocked => $"{Who}: blocked by the default rule.",
        RegionVerdict.NoDatabase => $"{Who}: gets 503, the default rule needs the GeoIP database.",
        _ => $"{Who}: gets 503, the default rule is not valid.",
    };

    /// <summary>The tone of the alert.</summary>
    public string Tone => Verdict switch { RegionVerdict.Allowed => "success", RegionVerdict.Blocked => "danger", _ => "warning" };
}
