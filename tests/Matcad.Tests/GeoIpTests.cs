using System.IO.Compression;
using System.Net;
using System.Text;
using Matcad.Config;
using Matcad.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Matcad.Tests;

/// <summary>
/// Writes a small MaxMind DB (MMDB 2.0: IPv4, 24-bit records, records <c>{"country": {"iso_code": ".."}}</c>) as the country databases have it,
/// padded inside its data section to the size of a real one (Matcad takes 1 to 100 MB). Spec: https://maxmind.github.io/MaxMind-DB/.
/// </summary>
internal static class TestMmdb
{
    public const int PaddedSize = (1 << 20) + 4096;

    private const long Empty = -1;

    public static byte[] Build((string Cidr, string Country)[] networks, string databaseType = "DBIP-Country-Lite", int padTo = PaddedSize)
    {
        // Search tree: node 0 is the root, every node has a record for bit 0 and bit 1: another node (>= 0), nothing (Empty), or data (<= -2).
        var nodes = new List<long[]> { new[] { Empty, Empty } };
        var data = new MemoryStream();
        var offsets = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (cidr, country) in networks)
        {
            if (!offsets.TryGetValue(country, out var offset))
            {
                offset = (int)data.Length;
                offsets[country] = offset;
                Map(data, 1);
                String(data, "country");
                Map(data, 1);
                String(data, "iso_code");
                String(data, country);
            }
            var parts = cidr.Split('/');
            var address = IPAddress.Parse(parts[0]).GetAddressBytes();
            var prefix = int.Parse(parts[1]);
            var node = 0;
            for (var i = 0; i < prefix; i++)
            {
                var bit = (address[i / 8] >> (7 - (i % 8))) & 1;
                if (i == prefix - 1)
                {
                    nodes[node][bit] = -2 - offset;
                    break;
                }
                if (nodes[node][bit] < 0)
                {
                    nodes.Add([Empty, Empty]);
                    nodes[node][bit] = nodes.Count - 1;
                }
                node = (int)nodes[node][bit];
            }
        }

        var file = new MemoryStream();
        var count = nodes.Count;
        foreach (var n in nodes)
        {
            foreach (var record in n)
            {
                var value = record >= 0 ? record : record == Empty ? count : count + 16 + (-2 - record);
                file.WriteByte((byte)(value >> 16));
                file.WriteByte((byte)(value >> 8));
                file.WriteByte((byte)value);
            }
        }
        file.Write(new byte[16]); // the data section separator
        data.WriteTo(file);

        var metadata = new MemoryStream();
        Map(metadata, 9);
        String(metadata, "binary_format_major_version"); UInt(metadata, 5, 2);
        String(metadata, "binary_format_minor_version"); UInt(metadata, 5, 0);
        String(metadata, "build_epoch"); UInt(metadata, 9, 1_793_500_000);
        String(metadata, "database_type"); String(metadata, databaseType);
        String(metadata, "description"); Map(metadata, 1); String(metadata, "en"); String(metadata, "Matcad test");
        String(metadata, "ip_version"); UInt(metadata, 5, 4);
        String(metadata, "languages"); Control(metadata, 11, 1); String(metadata, "en");
        String(metadata, "node_count"); UInt(metadata, 6, (ulong)count);
        String(metadata, "record_size"); UInt(metadata, 5, 24);

        var marker = new byte[] { 0xAB, 0xCD, 0xEF }.Concat("MaxMind.com"u8.ToArray()).ToArray();
        var padding = padTo - (int)file.Length - marker.Length - (int)metadata.Length;
        if (padding > 0) file.Write(new byte[padding]); // unused room at the end of the data section
        file.Write(marker);
        metadata.WriteTo(file);
        return file.ToArray();
    }

    /// <summary>A database with a few networks of the tests: 81.169.145.0/24 DE, 8.8.8.0/24 US, 203.0.113.0/24 AT.</summary>
    public static byte[] Countries(string databaseType = "DBIP-Country-Lite", int padTo = PaddedSize) =>
        Build([("81.169.145.0/24", "DE"), ("8.8.8.0/24", "US"), ("203.0.113.0/24", "AT")], databaseType, padTo);

    private static void Control(Stream s, int type, int size)
    {
        if (type <= 7)
        {
            s.WriteByte((byte)((type << 5) | size));
        }
        else
        {
            s.WriteByte((byte)size); // extended type: 000 + size, then the type - 7
            s.WriteByte((byte)(type - 7));
        }
    }

    private static void Map(Stream s, int entries) => Control(s, 7, entries);

    private static void String(Stream s, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Control(s, 2, bytes.Length);
        s.Write(bytes);
    }

    private static void UInt(Stream s, int type, ulong value)
    {
        var bytes = new List<byte>();
        for (var v = value; v > 0; v >>= 8) bytes.Insert(0, (byte)v);
        Control(s, type, bytes.Count);
        s.Write(bytes.ToArray());
    }

    public static byte[] Gzip(byte[] content)
    {
        var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true)) gzip.Write(content);
        return output.ToArray();
    }
}

/// <summary>A clock the tests set.</summary>
internal sealed class FixedTime(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>The GeoIP database on disk: which file is used, which is refused, and the country of an address.</summary>
public sealed class GeoIpDatabaseTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "matcad-tests-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly IConfiguration _cfg;
    private readonly ConfigStore _store;
    private readonly GeoIpDatabase _geo;

    public GeoIpDatabaseTests()
    {
        _cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Matcad:ConfigDir"] = Path.Combine(_folder, "config"),
            ["Matcad:CaddyLogDir"] = Path.Combine(_folder, "caddy-logs"),
        }).Build();
        _store = new ConfigStore(_cfg, NullLogger<ConfigStore>.Instance);
        _geo = new GeoIpDatabase(_cfg, _store, new RouteProvider(_store, new DockerRouteCache(), _cfg), NullLogger<GeoIpDatabase>.Instance);
    }

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { /* temp folder */ }
    }

    private string Place(string name, byte[] content)
    {
        Directory.CreateDirectory(_geo.Folder);
        var path = Path.Combine(_geo.Folder, name);
        File.WriteAllBytes(path, content);
        _geo.Refresh();
        return path;
    }

    private void LogCountries()
    {
        var settings = _store.Settings;
        settings.LogCountries = true;
        _store.SaveSettings(settings);
    }

    [Fact]
    public void The_folder_is_the_geoip_folder_of_the_shared_log_volume()
    {
        Assert.EndsWith("caddy-logs/geoip", _geo.Folder.Replace('\\', '/'));
        var defaults = new GeoIpDatabase(new ConfigurationBuilder().Build(), _store, new RouteProvider(_store, new DockerRouteCache(), _cfg), NullLogger<GeoIpDatabase>.Instance);
        Assert.Equal("/caddy-logs/geoip", defaults.Folder);
    }

    [Fact]
    public void Without_a_file_there_is_no_database()
    {
        Assert.Null(_geo.FilePath);
        Assert.Null(_geo.CaddyPath);
        Assert.Equal(GeoIpState.Missing, _geo.Status.State);
    }

    [Fact]
    public void The_newest_usable_file_is_used_and_a_file_that_is_no_database_is_not()
    {
        Place("country-2026-10.mmdb", TestMmdb.Countries());
        var random = new byte[TestMmdb.PaddedSize];
        new Random(7).NextBytes(random);
        Place("country-2026-11.mmdb", random);
        Place("notes.txt", "not a database"u8.ToArray());

        Assert.EndsWith("country-2026-10.mmdb", _geo.CaddyPath);
        Assert.Equal("2026-10", _geo.NewestMonth);
        var status = _geo.Status;
        Assert.Equal(GeoIpState.Loaded, status.State);
        Assert.Equal("DBIP-Country-Lite", status.DatabaseType);
        Assert.Contains("country-2026-11.mmdb", status.Problem);
        Assert.Contains("not a MaxMind database", status.Problem);

        Place("country-2026-12.mmdb", TestMmdb.Countries());
        Assert.EndsWith("country-2026-12.mmdb", _geo.CaddyPath);
    }

    [Theory]
    [InlineData("GeoLite2-ASN", false)]
    [InlineData("GeoLite2-City", true)]
    [InlineData("GeoIP2-Country", true)]
    public void Only_a_database_with_countries_is_used(string type, bool used)
    {
        Place("country-2026-11.mmdb", TestMmdb.Countries(type));

        Assert.Equal(used, _geo.CaddyPath != null);
    }

    [Fact]
    public void A_file_that_is_too_small_for_a_country_database_is_not_used()
    {
        Place("country-2026-11.mmdb", TestMmdb.Countries(padTo: 0));

        Assert.Null(_geo.CaddyPath);
        Assert.Contains("size", _geo.Status.Problem);
    }

    [Fact]
    public void A_refusal_of_Caddy_hides_the_file_from_the_config_until_it_is_cleared()
    {
        Place("country-2026-11.mmdb", TestMmdb.Countries());

        _geo.MarkRefusedByCaddy("unknown module: http.matchers.maxmind_geolocation");

        Assert.Null(_geo.CaddyPath);
        Assert.NotNull(_geo.FilePath);
        Assert.Equal(GeoIpState.Refused, _geo.Status.State);
        Assert.Contains("maxmind_geolocation", _geo.Status.Refusal);
        _geo.ClearRefusal();
        Assert.NotNull(_geo.CaddyPath);
    }

    [Fact]
    public void The_country_of_an_address_is_looked_up_only_when_something_needs_it()
    {
        Place("country-2026-11.mmdb", TestMmdb.Countries());

        Assert.Null(_geo.CountryOf("81.169.145.1")); // nothing needs it: no lookups for nothing

        LogCountries();
        Assert.Equal("DE", _geo.CountryOf("81.169.145.1"));
        Assert.Equal("US", _geo.CountryOf("8.8.8.8"));
        Assert.Equal("DE", _geo.CountryOf("::ffff:81.169.145.7")); // a mapped address is the IPv4 one
        Assert.Null(_geo.CountryOf("10.0.0.1")); // private: not in the database
        Assert.Null(_geo.CountryOf("2001:db8::1")); // IPv6 in an IPv4 database
        Assert.Null(_geo.CountryOf("not-an-address"));
        Assert.Null(_geo.CountryOf(""));
    }

    [Fact]
    public void When_the_newest_file_goes_the_one_before_is_used_and_still_answers()
    {
        Place("country-2026-10.mmdb", TestMmdb.Countries());
        var newer = Place("country-2026-11.mmdb", TestMmdb.Countries());
        LogCountries();
        Assert.Equal("DE", _geo.CountryOf("81.169.145.1"));

        File.Delete(newer);
        _geo.Refresh();

        Assert.EndsWith("country-2026-10.mmdb", _geo.FilePath);
        Assert.Equal("DE", _geo.CountryOf("81.169.145.1"));
    }

    [Fact]
    public void A_country_rule_is_enough_for_the_lookups()
    {
        Place("country-2026-11.mmdb", TestMmdb.Countries());
        _store.UpsertRoute(new RouteConfig { Host = "a.example.com", Upstream = "a:80", Region = new RegionPolicy { Mode = "block", Countries = ["RU"] } }, null);

        Assert.True(_geo.Needed);
        Assert.Equal("AT", _geo.CountryOf("203.0.113.9"));
    }

    [Fact]
    public void Install_checks_the_download_and_puts_it_under_its_name()
    {
        Directory.CreateDirectory(_geo.Folder);
        var bad = Path.Combine(_geo.Folder, ".download-bad.tmp");
        File.WriteAllBytes(bad, new byte[TestMmdb.PaddedSize]);
        Assert.Contains("not usable", _geo.Install(bad, "2026-11"));
        Assert.Null(_geo.FilePath);

        var good = Path.Combine(_geo.Folder, ".download-good.tmp");
        File.WriteAllBytes(good, TestMmdb.Countries());
        Assert.Null(_geo.Install(good, "2026-11"));
        Assert.False(File.Exists(good));
        Assert.EndsWith("country-2026-11.mmdb", _geo.FilePath);
    }

    [Fact]
    public void Older_files_are_deleted_and_the_one_in_use_stays()
    {
        Place("country-2026-09.mmdb", TestMmdb.Countries());
        Place("country-2026-10.mmdb", TestMmdb.Countries());

        _geo.DeleteOlder();

        Assert.Equal(["country-2026-10.mmdb"], Directory.GetFiles(_geo.Folder).Select(f => Path.GetFileName(f)));
    }

    [Theory]
    [InlineData("country-2026-11.mmdb", "2026-11")]
    [InlineData("country-2026-13.mmdb", null)]
    [InlineData("country-202611.mmdb", null)]
    [InlineData("country-2026-11.mmdb.tmp", null)]
    [InlineData("dbip-country-lite-2026-11.mmdb", null)]
    public void Only_files_named_after_their_month_count(string name, string? month) =>
        Assert.Equal(month, GeoIpDatabase.MonthOf(name));
}

/// <summary>The updater: which months and addresses it tries, the download (gzip, 404 for a month not out yet, size limit) and the clean-up.</summary>
public sealed class GeoIpUpdateTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "matcad-tests-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ConfigStore _store;
    private readonly GeoIpDatabase _geo;
    private readonly CaddyService _caddy;
    private readonly IConfiguration _cfg;
    private readonly FixedTime _time = new(new DateTimeOffset(2026, 12, 1, 3, 0, 0, TimeSpan.Zero));
    private readonly Downloads _downloads = new();

    public GeoIpUpdateTests()
    {
        _cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Matcad:ConfigDir"] = Path.Combine(_folder, "config"),
            ["Matcad:CaddyLogDir"] = Path.Combine(_folder, "caddy-logs"),
        }).Build();
        _store = new ConfigStore(_cfg, NullLogger<ConfigStore>.Instance);
        var routes = new RouteProvider(_store, new DockerRouteCache(), _cfg);
        _geo = new GeoIpDatabase(_cfg, _store, routes, NullLogger<GeoIpDatabase>.Instance, _time);
        var generator = new CaddyConfigGenerator(_store, routes, _cfg, _geo);
        _caddy = new CaddyService(new Factory(new CaddyAccepts()), generator, _store, _cfg, NullLogger<CaddyService>.Instance, _geo);
    }

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { /* temp folder */ }
    }

    private GeoIpUpdateService Updater(IConfiguration? cfg = null) =>
        new(_geo, _store, new Factory(_downloads), _caddy, cfg ?? _cfg, NullLogger<GeoIpUpdateService>.Instance, _time);

    private void NeedIt()
    {
        var settings = _store.Settings;
        settings.DefaultRegion = new RegionPolicy { Mode = "allow", Countries = ["DE"] };
        _store.SaveSettings(settings);
    }

    [Fact]
    public void This_month_is_tried_first_then_the_one_before()
    {
        var candidates = GeoIpUpdateService.Candidates(GeoIpUpdateService.DefaultUrl, new DateTime(2027, 1, 1, 2, 0, 0, DateTimeKind.Utc));

        Assert.Equal(
        [
            ("2027-01", "https://download.db-ip.com/free/dbip-country-lite-2027-01.mmdb.gz"),
            ("2026-12", "https://download.db-ip.com/free/dbip-country-lite-2026-12.mmdb.gz"),
        ], candidates);
    }

    [Fact]
    public void An_address_without_the_month_is_one_candidate_for_this_month()
    {
        var candidates = GeoIpUpdateService.Candidates("https://mirror.example/country.mmdb", new DateTime(2026, 11, 30, 23, 59, 0, DateTimeKind.Utc));

        Assert.Equal([("2026-11", "https://mirror.example/country.mmdb")], candidates);
    }

    [Fact]
    public void The_address_comes_from_the_configuration_and_empty_turns_downloads_off()
    {
        Assert.Equal(GeoIpUpdateService.DefaultUrl, Updater().UrlTemplate);
        Assert.True(Updater().DownloadsEnabled);
        var off = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Matcad:GeoIpUrl"] = "" }).Build();
        Assert.False(Updater(off).DownloadsEnabled);
    }

    [Fact]
    public async Task Nothing_is_downloaded_while_nothing_needs_the_database()
    {
        var (ok, _) = await Updater().RunAsync(force: false, CancellationToken.None);

        Assert.True(ok);
        Assert.Empty(_downloads.Asked);
    }

    [Fact]
    public async Task Before_this_month_is_out_last_month_is_downloaded_unpacked_installed_and_pushed()
    {
        NeedIt();
        _downloads.Files["https://download.db-ip.com/free/dbip-country-lite-2026-11.mmdb.gz"] = TestMmdb.Gzip(TestMmdb.Countries());

        var (ok, message) = await Updater().RunAsync(force: false, CancellationToken.None);

        Assert.True(ok, message);
        Assert.Equal(["https://download.db-ip.com/free/dbip-country-lite-2026-12.mmdb.gz", "https://download.db-ip.com/free/dbip-country-lite-2026-11.mmdb.gz"], _downloads.Asked);
        Assert.EndsWith("country-2026-11.mmdb", _geo.CaddyPath);
        Assert.True(_caddy.LastApply!.Ok);
        Assert.Equal(["country-2026-11.mmdb"], Directory.GetFiles(_geo.Folder).Select(f => Path.GetFileName(f))); // no temporary files left

        // The next check (same month) asks for December again, and keeps November while December is not out.
        _downloads.Asked.Clear();
        (ok, message) = await Updater().RunAsync(force: false, CancellationToken.None);
        Assert.True(ok, message);
        Assert.Equal(["https://download.db-ip.com/free/dbip-country-lite-2026-12.mmdb.gz"], _downloads.Asked);

        // December is out: it replaces November, which is deleted after Caddy took the config.
        _downloads.Files["https://download.db-ip.com/free/dbip-country-lite-2026-12.mmdb.gz"] = TestMmdb.Countries(); // not packed works too
        (ok, message) = await Updater().RunAsync(force: false, CancellationToken.None);
        Assert.True(ok, message);
        Assert.Equal(["country-2026-12.mmdb"], Directory.GetFiles(_geo.Folder).Select(f => Path.GetFileName(f)));

        // Up to date: nothing is asked.
        _downloads.Asked.Clear();
        (ok, message) = await Updater().RunAsync(force: false, CancellationToken.None);
        Assert.True(ok, message);
        Assert.Contains("up to date", message);
        Assert.Empty(_downloads.Asked);
    }

    [Fact]
    public async Task A_download_that_is_no_database_or_too_large_is_not_used()
    {
        NeedIt();
        _downloads.Files["https://download.db-ip.com/free/dbip-country-lite-2026-12.mmdb.gz"] = TestMmdb.Gzip(new byte[TestMmdb.PaddedSize]);

        var (ok, message) = await Updater().RunAsync(force: false, CancellationToken.None);

        Assert.False(ok);
        Assert.Contains("not usable", message);
        Assert.Null(_geo.FilePath);
        Assert.Equal(message, _geo.Status.LastError);
        Assert.Empty(Directory.GetFiles(_geo.Folder)); // the temporary files are gone

        _downloads.Files.Clear();
        _downloads.Announced = 200L << 20;
        _downloads.Files["https://download.db-ip.com/free/dbip-country-lite-2026-12.mmdb.gz"] = [1, 2, 3];
        (ok, message) = await Updater().RunAsync(force: false, CancellationToken.None);
        Assert.False(ok);
        Assert.Contains("larger than 100 MB", message);
    }

    [Fact]
    public async Task With_downloads_off_nothing_is_asked_and_the_page_learns_why()
    {
        NeedIt();
        var off = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Matcad:GeoIpUrl"] = "",
        }).Build();

        var (ok, message) = await Updater(off).UpdateNowAsync();

        Assert.False(ok);
        Assert.Contains("Downloads are off", message);
        Assert.Empty(_downloads.Asked);
    }

    [Fact]
    public async Task A_file_placed_by_hand_reaches_Caddy_at_the_next_check()
    {
        NeedIt();
        var updater = Updater(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Matcad:GeoIpUrl"] = "" }).Build());
        await updater.RunAsync(force: false, CancellationToken.None);
        Assert.Null(_caddy.LastApply);

        Directory.CreateDirectory(_geo.Folder);
        File.WriteAllBytes(Path.Combine(_geo.Folder, "country-2026-11.mmdb"), TestMmdb.Countries());
        var (ok, message) = await updater.RunAsync(force: false, CancellationToken.None);

        Assert.True(ok, message);
        Assert.True(_caddy.LastApply!.Ok);
        Assert.EndsWith("country-2026-11.mmdb", _geo.CaddyPath);
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    /// <summary>A download server: the files it has, 404 for the rest; it notes every address asked.</summary>
    private sealed class Downloads : HttpMessageHandler
    {
        public Dictionary<string, byte[]> Files { get; } = new();
        public List<string> Asked { get; } = new();
        public long? Announced { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            Asked.Add(url);
            if (!Files.TryGetValue(url, out var body)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            var content = new ByteArrayContent(body);
            if (Announced != null) content.Headers.ContentLength = Announced;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class CaddyAccepts : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("") });
    }
}
