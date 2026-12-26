using Matcad.Config;
using Matcad.Services;

namespace Matcad.Controls;

/// <summary>What the partial <c>_LiveLog</c> draws: the compact card of the dashboard, or the whole page <c>/Logs</c> (a text filter, the
/// column names, the attribution of the GeoIP data when countries show).</summary>
public sealed record LiveLogModel(bool Full);

/// <summary>Caddy as the button of the top bar shows it. <paramref name="Warn"/> puts the dot on the icon; <paramref name="Text"/> is its
/// name for a screen reader and its tooltip.</summary>
public sealed record CaddyIndicator(bool Warn, string Text);

/// <summary>The number beside an item of the menu: how many need a look (0 = no badge), the <paramref name="Tone"/> of the badge (warn or error) and
/// the words after the number for a screen reader.</summary>
public sealed record NavBadge(int Count, string Tone, string Text);

/// <summary>
/// The state of the proxy that the frame of every page shows (the badges of the routes and the certificates in the menu, the Caddy button of the
/// top bar). It reads only what is in memory (the configuration, <see cref="ProxyMonitor"/>, <see cref="CaddyService"/>): no database and no call
/// to Caddy per page.
/// </summary>
public static class ShellStatus
{
    /// <summary>Under this many days left a certificate needs a look (Caddy renews at about 30; the certificates page warns from the same day).</summary>
    public const int CertificateWarnDays = 14;

    /// <summary>The certificates that failed; while none did, those that expire within <see cref="CertificateWarnDays"/> days. It counts the rows of
    /// the certificates page, so the menu and the page never disagree.</summary>
    public static NavBadge Certificates(IReadOnlyList<Pages.Certificates.IndexModel.Row> rows)
    {
        var failed = rows.Count(r => r.Tone == "error");
        if (failed > 0) return new(failed, "error", failed == 1 ? "certificate failed" : "certificates failed");
        var soon = rows.Count(r => r.Tone == "warn");
        return new(soon, "warn", soon == 1 ? "certificate expires soon" : "certificates expire soon");
    }

    /// <summary>The active routes Matcad closes (fail closed: they answer 503 instead of their target).</summary>
    public static NavBadge ClosedRoutes(IEnumerable<RouteConfig> routes, FailClosed check)
    {
        var closed = routes.Count(r => check.Of(r) != null);
        return new(closed, "error", closed == 1 ? "route answers 503" : "routes answer 503");
    }

    /// <summary>Caddy for the top bar: unreachable, the last push failed, not checked yet, or running.</summary>
    public static CaddyIndicator Caddy(ProxyMonitor monitor, CaddyService caddy) =>
        monitor.CaddyReachable == false ? new(true, "Caddy cannot be reached")
        : caddy.LastApply is { Ok: false } ? new(true, "Caddy did not take the last configuration")
        : monitor.CaddyReachable == null ? new(false, "Caddy has not been checked yet")
        : new(false, "Caddy is running");
}
