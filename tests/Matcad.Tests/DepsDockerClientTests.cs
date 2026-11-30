using System.Net;
using System.Net.Sockets;
using System.Text;
using Matcad.Config;
using Matcad.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Matcad.Tests;

/// <summary>
/// The Docker discovery on its own small client (<see cref="DockerEngineClient"/>, no Docker SDK): the endpoints it understands, the one GET it
/// makes, and a container list as Docker sends it mapped to routes exactly as before (labels, ports, fail-closed <c>matcad.auth</c>).
/// </summary>
public sealed class DepsDockerClientTests : IDisposable
{
    // Shortened from a real answer of GET /containers/json (Docker 29).
    private const string Containers = """
        [
          {"Id":"a1","Names":["/whoami"],"Image":"traefik/whoami","State":"running",
           "Labels":{"matcad.enable":"true"},
           "Ports":[{"IP":"0.0.0.0","PrivatePort":443,"PublicPort":8443,"Type":"tcp"},{"PrivatePort":80,"Type":"tcp"},{"PrivatePort":53,"Type":"udp"}]},
          {"Id":"a2","Names":["/shop_web_1"],"Image":"shop:latest","State":"running",
           "Labels":{"matcad.enable":"true","matcad.host":"Shop.Example.org","matcad.port":"8080"},"Ports":[]},
          {"Id":"a3","Names":["/db"],"Image":"postgres:17","State":"running","Labels":{},"Ports":[{"PrivatePort":5432,"Type":"tcp"}]},
          {"Id":"a4","Names":["/secret"],"Image":"secret","State":"running",
           "Labels":{"matcad.enable":"true","matcad.auth":"missing"},"Ports":[{"PrivatePort":80,"Type":"tcp"}]},
          {"Id":"a5","Names":["/wiki"],"Image":"wiki","State":"running",
           "Labels":{"matcad.enable":"true","matcad.auth":"Team"},"Ports":[{"PrivatePort":3000,"Type":"tcp"}]},
          {"Id":"a6","Names":["/worker"],"Image":"worker","State":"running","Labels":{"matcad.enable":"true"},"Ports":null},
          {"Id":"a7","Names":["/bad"],"Image":"bad","State":"running",
           "Labels":{"matcad.enable":"true","matcad.host":"{env.X}.example.com"},"Ports":[{"PrivatePort":80,"Type":"tcp"}]}
        ]
        """;

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "matcad-tests-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly IConfiguration _cfg;
    private readonly ConfigStore _store;

    public DepsDockerClientTests()
    {
        _cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Matcad:ConfigDir"] = _folder }).Build();
        _store = new ConfigStore(_cfg, NullLogger<ConfigStore>.Instance);
    }

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { /* temp folder */ }
    }

    [Theory]
    [InlineData("unix:///var/run/docker.sock", "http://localhost/")]
    [InlineData("npipe://./pipe/docker_engine", "http://localhost/")]
    [InlineData("tcp://docker-proxy:2375", "http://docker-proxy:2375/")]
    [InlineData("TCP://10.0.0.5:2375", "http://10.0.0.5:2375/")]
    [InlineData("http://docker-proxy:2375", "http://docker-proxy:2375/")]
    [InlineData("https://docker.example.com/engine", "https://docker.example.com/engine/")]
    public void Each_endpoint_has_its_http_address(string endpoint, string expected)
        => Assert.Equal(expected, DockerEngineClient.BaseAddressOf(endpoint).AbsoluteUri);

    [Theory]
    [InlineData("ssh://user@host")]
    [InlineData("/var/run/docker.sock")]
    [InlineData("")]
    public void An_endpoint_without_a_known_scheme_is_refused(string endpoint)
        => Assert.Throws<ArgumentException>(() => DockerEngineClient.BaseAddressOf(endpoint));

    [Fact]
    public void Socket_and_pipe_names_are_read_from_the_endpoint()
    {
        Assert.Equal("/var/run/docker.sock", DockerEngineClient.UnixSocketPath("unix:///var/run/docker.sock"));
        Assert.Equal("/run/user/1000/docker.sock", DockerEngineClient.UnixSocketPath("unix:///run/user/1000/docker.sock"));
        Assert.Equal(@"C:\temp\d.sock", DockerEngineClient.UnixSocketPath(@"unix://C:\temp\d.sock"));
        Assert.Throws<ArgumentException>(() => DockerEngineClient.UnixSocketPath("unix://"));

        Assert.Equal((".", "docker_engine"), DockerEngineClient.NamedPipeOf("npipe://./pipe/docker_engine"));
        Assert.Equal((".", "docker_engine"), DockerEngineClient.NamedPipeOf("npipe:////./pipe/docker_engine"));
        Assert.Equal(("build-pc", "dockerDesktopLinuxEngine"), DockerEngineClient.NamedPipeOf("npipe://build-pc/pipe/dockerDesktopLinuxEngine"));
        Assert.Throws<ArgumentException>(() => DockerEngineClient.NamedPipeOf("npipe://./docker_engine"));
    }

    [Fact]
    public async Task The_containers_are_one_unversioned_GET()
    {
        var docker = new Canned(HttpStatusCode.OK, Containers);
        using var client = new DockerEngineClient(_ => docker);

        var list = await client.ListContainersAsync("tcp://docker-proxy:2375", CancellationToken.None);

        var request = Assert.Single(docker.Requests);
        Assert.Equal("GET http://docker-proxy:2375/containers/json", request);
        Assert.Equal(7, list.Count);
        var whoami = list[0];
        Assert.Equal(["/whoami"], whoami.Names!);
        Assert.Equal("traefik/whoami", whoami.Image);
        Assert.Equal("true", whoami.Labels!["matcad.enable"]);
        Assert.Equal(new DockerPort("0.0.0.0", 443, 8443, "tcp"), whoami.Ports![0]);
        Assert.Null(list[5].Ports);
    }

    [Fact]
    public async Task One_client_per_endpoint_until_the_setting_changes()
    {
        var made = new List<string>();
        using var client = new DockerEngineClient(endpoint => { made.Add(endpoint); return new Canned(HttpStatusCode.OK, "[]"); });

        await client.ListContainersAsync("unix:///var/run/docker.sock", CancellationToken.None);
        await client.ListContainersAsync("unix:///var/run/docker.sock", CancellationToken.None);
        await client.ListContainersAsync("tcp://docker-proxy:2375", CancellationToken.None);

        Assert.Equal(["unix:///var/run/docker.sock", "tcp://docker-proxy:2375"], made);
    }

    [Theory]
    [InlineData("""{"message":"client version 1.24 is too old"}""", "Docker answered 400: client version 1.24 is too old")]
    [InlineData("Forbidden\n", "Docker answered 400: Forbidden")]
    public async Task An_error_of_the_daemon_is_said_in_words(string body, string expected)
    {
        using var client = new DockerEngineClient(_ => new Canned(HttpStatusCode.BadRequest, body));

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.ListContainersAsync("tcp://d:2375", CancellationToken.None));

        Assert.Equal(expected, error.Message);
        Assert.Equal(HttpStatusCode.BadRequest, error.StatusCode);
    }

    [Fact]
    public async Task The_unix_socket_is_dialled()
    {
        // A tiny daemon on a real unix socket (Windows 10+ has them too): the request arrives there, the answer comes back.
        var path = Path.Combine(Path.GetTempPath(), $"mc-{Guid.NewGuid():N}"[..14] + ".sock");
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(path));
            listener.Listen(1);
            var daemon = Task.Run(async () =>
            {
                using var connection = await listener.AcceptAsync();
                var request = new StringBuilder();
                var buffer = new byte[1024];
                while (!request.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    var read = await connection.ReceiveAsync(buffer);
                    if (read == 0) break;
                    request.Append(Encoding.ASCII.GetString(buffer, 0, read));
                }

                var body = """[{"Id":"x","Names":["/whoami"],"Labels":{},"Ports":[{"PrivatePort":80,"Type":"tcp"}]}]""";
                await connection.SendAsync(Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"));
                return request.ToString();
            });

            using var client = new DockerEngineClient();
            var list = await client.ListContainersAsync("unix://" + path, CancellationToken.None);

            Assert.Equal("/whoami", Assert.Single(list).Names![0]);
            Assert.StartsWith("GET /containers/json HTTP/1.1", await daemon, StringComparison.Ordinal);
        }
        finally
        {
            listener.Dispose();
            File.Delete(path);
        }
    }

    [Fact]
    public async Task A_container_list_becomes_routes_as_before()
    {
        var settings = _store.Settings;
        settings.BaseDomain = "example.com";
        settings.Docker = new DockerSettings { Enabled = true, Endpoint = "unix:///var/run/docker.sock" };
        _store.SaveSettings(settings);
        var team = new AuthenticationConfig { Name = "team", Type = AuthType.BasicAuth };
        _store.UpsertAuthentication(team, null);

        using var docker = new DockerEngineClient(_ => new Canned(HttpStatusCode.OK, Containers));
        var service = new DockerService(_store, new DockerRouteCache(), Caddy(), docker, NullLogger<DockerService>.Instance);

        var (routes, inventory) = await service.Discover(_store.Settings.Docker, CancellationToken.None);

        Assert.Equal(
            ["whoami.example.com|http://whoami:80|", "shop.example.org|http://shop_web_1:8080|", $"wiki.example.com|http://wiki:3000|{team.Id}"],
            routes.Select(r => $"{r.Host}|{r.Upstream}|{r.AuthenticationId}"));
        Assert.All(routes, r => Assert.Equal("docker", r.Source));
        Assert.Equal("80, 443", inventory.Single(i => i.Name == "whoami").Ports);
        Assert.Equal("Ignored · no matcad.enable=true", inventory.Single(i => i.Name == "db").Status);
        // Fail closed: a container that asks for a login that does not exist is not published.
        Assert.Equal("Ignored · authentication 'missing' does not exist", inventory.Single(i => i.Name == "secret").Status);
        Assert.Equal("Ignored · no port to proxy", inventory.Single(i => i.Name == "worker").Status);
        Assert.StartsWith("Ignored · '{env.x}.example.com' is not a valid host name", inventory.Single(i => i.Name == "bad").Status);
        Assert.Equal(["shop_web_1", "whoami", "wiki"], inventory.Where(i => i.Bound).Select(i => i.Name));
    }

    private CaddyService Caddy()
        => new(new NoHttp(), new CaddyConfigGenerator(_store, new RouteProvider(_store, new DockerRouteCache(), _cfg), _cfg), _store, _cfg, NullLogger<CaddyService>.Instance);

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("No call to Caddy expected.");
    }

    private sealed class Canned(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add($"{request.Method} {request.RequestUri}");
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}
