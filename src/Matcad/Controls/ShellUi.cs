using Matcad.Services;

namespace Matcad.Controls;

/// <summary>What the partial <c>_LiveLog</c> draws: the compact card of the dashboard, or the whole page <c>/Logs</c> (a text filter, the
/// column names, the attribution of the GeoIP data when countries show).</summary>
public sealed record LiveLogModel(bool Full);

/// <summary>Caddy as the button of the top bar shows it. <paramref name="Warn"/> puts the dot on the icon; <paramref name="Text"/> is its
/// name for a screen reader and its tooltip.</summary>
public sealed record CaddyIndicator(bool Warn, string Text);

/// <summary>
/// The state of the proxy that the frame of every page shows (the badge of the certificates in the menu, the Caddy button of the top bar).
/// It reads only what <see cref="ProxyMonitor"/> and <see cref="CaddyService"/> keep in memory: no database and no call to Caddy per page.
/// </summary>
public static class ShellStatus
{
    /// <summary>Under this many days left a certificate needs a look (Caddy renews at about 30; the certificates page warns from the same day).</summary>
    public const int CertificateWarnDays = 14;

    /// <summary>The certificates of the last check that failed or expire within <see cref="CertificateWarnDays"/> days.</summary>
    public static int CertificatesNeedingAttention(ProxyMonitor monitor, DateTimeOffset now) =>
        monitor.Certificates.Count(c => c.Error != null || (c.NotAfter is { } end && end - now < TimeSpan.FromDays(CertificateWarnDays)));

    /// <summary>Caddy for the top bar: unreachable, the last push failed, not checked yet, or running.</summary>
    public static CaddyIndicator Caddy(ProxyMonitor monitor, CaddyService caddy) =>
        monitor.CaddyReachable == false ? new(true, "Caddy cannot be reached")
        : caddy.LastApply is { Ok: false } ? new(true, "Caddy did not take the last configuration")
        : monitor.CaddyReachable == null ? new(false, "Caddy has not been checked yet")
        : new(false, "Caddy is running");
}
