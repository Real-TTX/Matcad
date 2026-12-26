using System.Net;
using Matcad.Config;

namespace Matcad.Services;

/// <summary>What the route editor tests, as it was typed. <paramref name="Host"/>: the name whose DNS entry is looked up (null for a wildcard and a
/// passthrough zone, which have none of their own). <paramref name="Upstreams"/> are asked with HTTP, <paramref name="TlsUpstream"/> (host:port of a
/// passthrough route) only gets a connection.</summary>
public sealed record RouteTest(string? Host, IReadOnlyList<string> Upstreams, bool SkipVerify = false, string? UpstreamHost = null, string? TlsUpstream = null);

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
        if (!RouteEditor.IsHostName(host) || IPAddress.TryParse(host, out _)) host = "";

        var checks = new List<Task<RouteCheck>>();
        if (!string.IsNullOrWhiteSpace(test.TlsUpstream)) checks.Add(ConnectAsync(test.TlsUpstream.Trim(), adminPorts, ct));
        checks.AddRange(test.Upstreams.Select(u => u.Trim()).Where(u => u.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(u => AskAsync(u, host, test, adminPorts, ct)));
        if (host.Length > 0) checks.Add(LookUpAsync(host, ct));
        return await Task.WhenAll(checks);
    }

    private async Task<RouteCheck> AskAsync(string upstream, string host, RouteTest test, IReadOnlySet<int> adminPorts, CancellationToken ct)
    {
        if (!RouteEditor.IsUpstream(upstream)) return new(RouteCheckResult.Failed, $"{Short(upstream)}: it must look like backend:8080 or http(s)://backend:8080.");
        var (dial, isHttps) = RouteBalancing.ParseDial(upstream);
        if (CaddyAdminAddress.Check(dial, upstream, adminPorts) is { } refused) return new(RouteCheckResult.Failed, refused);
        // As Caddy asks: with the Host header of the route, else the visitor's host. For https the header would also be the TLS name, which Caddy
        // takes from the upstream unless the route sets one.
        var header = !string.IsNullOrWhiteSpace(test.UpstreamHost) ? test.UpstreamHost : isHttps || host.Length == 0 ? null : host;
        var name = (upstream.Contains("://", StringComparison.Ordinal) ? isHttps ? "https://" : "http://" : "") + dial;
        if (header != null && !RouteEditor.IsHostName(CaddyHost(header))) return new(RouteCheckResult.Failed, $"{name}: the Host header to the upstream is not valid.");
        var answer = await probe.AskAsync(upstream, "/", test.SkipVerify, header, ct);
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

    private static string CaddyHost(string header) => RouteLookup.WithoutPort(header.Trim());

    private static string Short(string text) => text.Length > 60 ? text[..60] + "..." : text;
}
