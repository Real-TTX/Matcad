using System.Net;
using Matcad.Config;

namespace Matcad.Services;

/// <summary>What the route editor tests, as it was typed. <paramref name="Host"/>: the name whose DNS entry is looked up (null for a wildcard and a
/// passthrough zone, which have none of their own). <paramref name="Upstreams"/> are asked with HTTP, <paramref name="TlsUpstream"/> (host:port of a
/// passthrough route) only gets a connection. <paramref name="UpstreamHost"/> goes to the upstreams only: as Caddy does, the targets of the paths
/// (<paramref name="PathTargets"/>) never get it.</summary>
public sealed record RouteTest(string? Host, IReadOnlyList<string> Upstreams, bool SkipVerify = false, string? UpstreamHost = null, string? TlsUpstream = null,
    IReadOnlyList<string>? PathTargets = null);

public enum RouteCheckResult { Ok, Warning, Failed }

/// <summary>One line of the result of a test.</summary>
public sealed record RouteCheck(RouteCheckResult Result, string Text);

/// <summary>
/// The test of the route editor: asks every target of the form once and looks the host up in DNS. It saves nothing and sends none of the headers of
/// the form (their values are secrets). A target that is not valid or on a port of Caddy's admin API is refused before anything is connected.
/// Matcad asks from its own container, on the network it shares with Caddy.
/// </summary>
public sealed class RouteTester(UpstreamProbe probe)
{
    /// <summary>More addresses of a host than this are counted.</summary>
    private const int NamedAddresses = 3;

    public async Task<IReadOnlyList<RouteCheck>> RunAsync(RouteTest test, IReadOnlySet<int> adminPorts, CancellationToken ct)
    {
        var host = test.Host?.Trim().ToLowerInvariant() ?? "";
        if (host.Length > 253 || !RouteEditor.IsHostName(host) || IPAddress.TryParse(host, out _)) host = "";

        var checks = new List<Task<RouteCheck>>();
        if (!string.IsNullOrWhiteSpace(test.TlsUpstream)) checks.Add(ConnectAsync(test.TlsUpstream.Trim(), adminPorts, ct));
        static IEnumerable<string> Targets(IReadOnlyList<string>? list) => (list ?? []).Select(u => u.Trim()).Where(u => u.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase);
        // The same address on both lists is asked twice only when it gets another Host header.
        var own = string.IsNullOrWhiteSpace(test.UpstreamHost) ? null : test.UpstreamHost.Trim();
        var upstreams = Targets(test.Upstreams).ToList();
        checks.AddRange(upstreams.Select(u => AskAsync(u, host, test.SkipVerify, own, adminPorts, ct)));
        checks.AddRange(Targets(test.PathTargets).Where(u => own != null || !upstreams.Contains(u, StringComparer.OrdinalIgnoreCase))
            .Select(u => AskAsync(u, host, test.SkipVerify, null, adminPorts, ct)));
        if (host.Length > 0) checks.Add(LookUpAsync(host, ct));
        return await Task.WhenAll(checks);
    }

    private async Task<RouteCheck> AskAsync(string upstream, string host, bool skipVerify, string? upstreamHost, IReadOnlySet<int> adminPorts, CancellationToken ct)
    {
        if (!RouteEditor.IsUpstream(upstream)) return new(RouteCheckResult.Failed, $"{Short(upstream)}: it must look like backend:8080 or http(s)://backend:8080.");
        var (dial, isHttps) = RouteBalancing.ParseDial(upstream);
        if (CaddyAdminAddress.Check(dial, upstream, adminPorts) is { } refused) return new(RouteCheckResult.Failed, refused);
        // As Caddy asks: with the Host header of the route, else the visitor's host. For https the header would also be the TLS name, which Caddy
        // takes from the upstream unless the route sets one.
        var header = upstreamHost ?? (isHttps || host.Length == 0 ? null : host);
        var name = (upstream.Contains("://", StringComparison.Ordinal) ? isHttps ? "https://" : "http://" : "") + dial;
        if (upstreamHost != null && RouteGuards.NormalizeUpstreamHost(upstreamHost).Error != null) return new(RouteCheckResult.Failed, $"{name}: the Host header to the upstream is not valid.");
        var answer = await probe.AskAsync(upstream, "/", skipVerify, header, ct);
        return answer.Status is { } status ? new(status >= 500 ? RouteCheckResult.Warning : RouteCheckResult.Ok, $"{name} answered {status}.") : new(RouteCheckResult.Failed, $"{name}: {answer.Error}.");
    }

    private async Task<RouteCheck> ConnectAsync(string upstream, IReadOnlySet<int> adminPorts, CancellationToken ct)
    {
        if (!RouteEditor.IsPassthroughUpstream(upstream)) return new(RouteCheckResult.Failed, $"{Short(upstream)}: it must be host:port, for example backend:8443.");
        if (CaddyAdminAddress.Check(upstream, upstream, adminPorts) is { } refused) return new(RouteCheckResult.Failed, refused);
        return await probe.ConnectAsync(upstream, ct) is { } error ? new(RouteCheckResult.Failed, $"{upstream}: {error}.") : new(RouteCheckResult.Ok, $"{upstream} takes connections.");
    }

    private async Task<RouteCheck> LookUpAsync(string host, CancellationToken ct)
    {
        var addresses = await probe.LookUpAsync(host, ct);
        if (addresses is null) return new(RouteCheckResult.Warning, $"{host} could not be looked up in DNS.");
        if (addresses.Count == 0) return new(RouteCheckResult.Warning, $"{host} has no DNS entry.");
        var more = addresses.Count - NamedAddresses;
        return new(RouteCheckResult.Ok, $"{host} points to {string.Join(", ", addresses.Take(NamedAddresses))}{(more > 0 ? $" and {more} more" : "")}.");
    }

    private static string Short(string text) => text.Length > 60 ? text[..60] + "..." : text;
}
