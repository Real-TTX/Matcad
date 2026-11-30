using System.IO.Pipes;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Matcad.Services;

/// <summary>A running container as the Docker Engine API lists it (<c>GET /containers/json</c>; only the fields the discovery reads).</summary>
public sealed record DockerContainer(
    string Id, string[]? Names, string? Image, Dictionary<string, string>? Labels, DockerPort[]? Ports, string? State);

/// <summary>A port of a <see cref="DockerContainer"/>; <c>PublicPort</c> only when it is published on the host.</summary>
public sealed record DockerPort(string? IP, int PrivatePort, int? PublicPort, string? Type);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(DockerContainer[]))]
internal sealed partial class DockerJson : JsonSerializerContext;

/// <summary>
/// The one call the Docker discovery needs, on plain <see cref="HttpClient"/> (a full Docker SDK is a megabyte and a JSON library for one GET).
/// Endpoints: <c>unix:///var/run/docker.sock</c>, <c>tcp://host:2375</c> (plain HTTP, e.g. a docker-socket-proxy), <c>http(s)://...</c> as given,
/// <c>npipe://./pipe/docker_engine</c> (Docker Desktop on Windows, for development). The path is unversioned, so the daemon answers in its own
/// API version (a pinned old version is refused by a new daemon). One client per endpoint, made again only when the setting changes.
/// </summary>
public sealed class DockerEngineClient : IDisposable
{
    private readonly Func<string, HttpMessageHandler> _handlerFor;
    private readonly Lock _lock = new();
    private string? _endpoint;
    private HttpClient? _http;

    public DockerEngineClient()
        : this(CreateHandler)
    {
    }

    /// <summary>For tests: <paramref name="handlerFor"/> gives the handler of an endpoint (canned answers instead of a daemon).</summary>
    internal DockerEngineClient(Func<string, HttpMessageHandler> handlerFor) => _handlerFor = handlerFor;

    /// <summary>The running containers (<c>all=false</c>, Docker's default).</summary>
    public async Task<IReadOnlyList<DockerContainer>> ListContainersAsync(string endpoint, CancellationToken ct)
    {
        using var response = await ClientFor(endpoint).GetAsync("containers/json", ct);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException($"Docker answered {(int)response.StatusCode}: {ErrorText(body)}", null, response.StatusCode);
        }

        return await response.Content.ReadFromJsonAsync(DockerJson.Default.DockerContainerArray, ct) ?? [];
    }

    /// <summary>Docker answers errors as <c>{"message": "..."}</c>; a socket proxy that forbids the call answers plain text.</summary>
    internal static string ErrorText(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String)
                return message.GetString()!.Trim();
        }
        catch (JsonException)
        {
        }

        body = body.Trim();
        return body.Length <= 300 ? body : body[..300] + "...";
    }

    private HttpClient ClientFor(string endpoint)
    {
        lock (_lock)
        {
            if (_http is not null && _endpoint == endpoint) return _http;
            var baseAddress = BaseAddressOf(endpoint);
            var http = new HttpClient(_handlerFor(endpoint)) { BaseAddress = baseAddress, Timeout = TimeSpan.FromSeconds(30) };
            _http?.Dispose();
            (_http, _endpoint) = (http, endpoint);
            return http;
        }
    }

    /// <summary>The HTTP address requests go to: a socket or pipe has no address of its own (the daemon ignores the Host), tcp is plain HTTP.</summary>
    internal static Uri BaseAddressOf(string endpoint)
    {
        switch (SchemeOf(endpoint))
        {
            case "unix" or "npipe":
                return new Uri("http://localhost/");
            case "tcp":
                return new UriBuilder(new Uri(endpoint)) { Scheme = Uri.UriSchemeHttp, Path = "/" }.Uri;
            case "http" or "https":
                var uri = new Uri(endpoint);
                return uri.AbsoluteUri.EndsWith('/') ? uri : new Uri(uri.AbsoluteUri + "/");
            default:
                throw new ArgumentException($"'{endpoint}' is no Docker endpoint (unix://, tcp://, http(s):// or npipe://).");
        }
    }

    /// <summary>The scheme of an endpoint, lower case ("" when there is none). Read as text: a socket path is no URL path (<c>unix://C:\...</c>).</summary>
    private static string SchemeOf(string endpoint)
    {
        var end = endpoint.IndexOf("://", StringComparison.Ordinal);
        return end <= 0 ? "" : endpoint[..end].Trim().ToLowerInvariant();
    }

    /// <summary>The path of the socket of a <c>unix://</c> endpoint (<c>unix:///var/run/docker.sock</c> -> <c>/var/run/docker.sock</c>).</summary>
    internal static string UnixSocketPath(string endpoint)
    {
        var path = endpoint[(endpoint.IndexOf("://", StringComparison.Ordinal) + 3)..].Trim();
        return path.Length > 0 ? path : throw new ArgumentException($"'{endpoint}' names no socket (unix:///var/run/docker.sock).");
    }

    /// <summary>The server and pipe name of an <c>npipe://</c> endpoint (<c>npipe://./pipe/docker_engine</c> and Docker's own
    /// <c>npipe:////./pipe/docker_engine</c> -> ".", "docker_engine").</summary>
    internal static (string Server, string Pipe) NamedPipeOf(string endpoint)
    {
        var parts = endpoint[(endpoint.IndexOf("://", StringComparison.Ordinal) + 3)..].Trim().TrimStart('/').Split('/');
        if (parts.Length != 3 || !parts[1].Equals("pipe", StringComparison.OrdinalIgnoreCase) || parts[2].Length == 0)
            throw new ArgumentException($"'{endpoint}' is not a named pipe (npipe://./pipe/<name>).");
        return (parts[0] is "" or "localhost" ? "." : parts[0], parts[2]);
    }

    private static HttpMessageHandler CreateHandler(string endpoint)
    {
        // Connections live a while (one poll every 15 s), but not forever: a recreated socket proxy gets a new address.
        var handler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) };
        switch (SchemeOf(endpoint))
        {
            case "unix":
                var path = UnixSocketPath(endpoint);
                handler.ConnectCallback = async (_, ct) =>
                {
                    var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    try
                    {
                        await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), ct);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                };
                break;
            case "npipe":
                var (server, pipe) = NamedPipeOf(endpoint);
                handler.ConnectCallback = async (_, ct) =>
                {
                    var stream = new NamedPipeClientStream(server, pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
                    try
                    {
                        await stream.ConnectAsync(ct);
                        return stream;
                    }
                    catch
                    {
                        await stream.DisposeAsync();
                        throw;
                    }
                };
                break;
        }

        return handler;
    }

    public void Dispose()
    {
        lock (_lock) _http?.Dispose();
    }
}
