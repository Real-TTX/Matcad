using System.Net;
using System.Net.Sockets;
using Matcad.Config;

namespace Matcad.Services;

/// <summary>What an upstream did when it was asked: the status it answered, or why there was no answer (in the words of the pages).</summary>
public sealed record ProbeAnswer(int? Status, string? Error);

/// <summary>
/// Asks an upstream once, for the health checks of the routes list (<see cref="UpstreamHealthService"/>) and the test of the route editor
/// (<see cref="RouteTester"/>), with the same time limit and the same words. No redirect is followed (Caddy does not either) and nothing of the
/// answer but its status is read. It does not know the ports of Caddy's admin API: whoever calls it checks them first (<see cref="CaddyAdminAddress"/>).
/// </summary>
public sealed class UpstreamProbe(IHttpClientFactory http)
{
    public const string Client = "health";
    /// <summary>Only for an https upstream of a route that skips TLS verification anyway.</summary>
    public const string InsecureClient = "health-insecure";
    /// <summary>How long one upstream (or one lookup) may take.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private const string TimedOut = "no answer within 5 s";
    private const string UnknownHost = "unknown host";
    private const string Unreachable = "unreachable";
    private const string NoAddress = "not a valid address";

    /// <summary>GET <paramref name="path"/>. <paramref name="hostHeader"/>: the Host header instead of the upstream's own (for https also the TLS name).</summary>
    public async Task<ProbeAnswer> AskAsync(string upstream, string path, bool skipVerify, string? hostHeader, CancellationToken ct)
    {
        var (dial, isHttps) = RouteBalancing.ParseDial(upstream);
        var client = http.CreateClient(isHttps && skipVerify ? InsecureClient : Client);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{(isHttps ? "https" : "http")}://{dial}{path}");
            if (!string.IsNullOrWhiteSpace(hostHeader)) request.Headers.Host = hostHeader.Trim();
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            return new ProbeAnswer((int)response.StatusCode, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ProbeAnswer(null, TimedOut);
        }
        catch (HttpRequestException ex)
        {
            return new ProbeAnswer(null, ex.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => UnknownHost,
                HttpRequestError.SecureConnectionError => "TLS failed",
                _ => Unreachable
            });
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException)
        {
            // Something the checks before let through that is no address after all ("a..b:80").
            return new ProbeAnswer(null, NoAddress);
        }
    }

    /// <summary>Opens a connection to <paramref name="hostAndPort"/> and closes it (the TLS upstream of a passthrough route); null when it answered, else why not.</summary>
    public async Task<string?> ConnectAsync(string hostAndPort, CancellationToken ct)
    {
        var colon = hostAndPort.LastIndexOf(':');
        var port = int.Parse(hostAndPort[(colon + 1)..], System.Globalization.CultureInfo.InvariantCulture);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(hostAndPort[..colon].Trim('[', ']'), port, timeout.Token);
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return TimedOut;
        }
        catch (SocketException ex)
        {
            return ex.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain ? UnknownHost : Unreachable;
        }
        catch (ArgumentException)
        {
            return NoAddress;
        }
    }

    /// <summary>The addresses a name has in DNS (empty: none), or null when the lookup itself did not work.</summary>
    public async Task<IReadOnlyList<IPAddress>?> LookUpAsync(string name, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            return (await Dns.GetHostAddressesAsync(name, timeout.Token)).Distinct().ToList();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (SocketException ex)
        {
            return ex.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData ? [] : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
