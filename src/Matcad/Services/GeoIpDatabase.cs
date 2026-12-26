using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Matcad.Config;
using MaxMind.Db;

namespace Matcad.Services;

/// <summary>
/// The GeoIP country database (an MMDB file, by default DB-IP Country Lite): where it lies, whether it can be used, and the country of an
/// address. The files are <c>&lt;Matcad:CaddyLogDir&gt;/geoip/country-YYYY-MM.mmdb</c>: the volume Matcad and Caddy share at the same path, so
/// the path in the config is the one Caddy opens. A new file gets a new name (written next to it, checked, then moved): Caddy maps the file
/// into memory and must not see it change under its feet, and the new path changes the config, so Caddy loads it by itself.
/// </summary>
public sealed partial class GeoIpDatabase : ICountryLookup
{
    /// <summary>Smaller or larger files are no country database (DB-IP Country Lite is about 8 MB, GeoLite2-Country about 9 MB).</summary>
    public const long MinBytes = 1L << 20;

    public const long MaxBytes = 100L << 20;

    // The metadata of an MMDB file starts after this marker, within the last 128 KiB of the file (MaxMind DB spec).
    private static readonly byte[] Marker = [0xAB, 0xCD, 0xEF, .. "MaxMind.com"u8];
    private const int MetadataWindow = 128 * 1024;

    // The folder is looked at again after this long (every config build and lookup would otherwise list it); Refresh looks at once.
    private static readonly TimeSpan ScanAge = TimeSpan.FromSeconds(2);
    // Whether anything needs the database at all, for the lookups of the log (every config change forgets it).
    private static readonly TimeSpan UseAge = TimeSpan.FromSeconds(10);

    private readonly ConfigStore _store;
    private readonly RouteProvider _routes;
    private readonly ILogger<GeoIpDatabase> _log;
    private readonly TimeProvider _time;
    private readonly object _lock = new();
    // What was found out about each file, valid while its length and write time stay the same (a file is read once, not on every build).
    private readonly Dictionary<string, GeoIpFile> _checked = new(StringComparer.Ordinal);
    private volatile GeoIpFile? _current;
    private string? _problem;
    private DateTimeOffset _scannedAt = DateTimeOffset.MinValue;
    private volatile string? _refusal;
    private volatile bool _inUse;
    private long _inUseAt; // UTC ticks of the last answer, 0 = ask again
    private DateTimeOffset? _lastCheck;
    private string? _lastError;

    public GeoIpDatabase(IConfiguration cfg, ConfigStore store, RouteProvider routes, ILogger<GeoIpDatabase> log, TimeProvider? time = null)
    {
        _store = store;
        _routes = routes;
        _log = log;
        _time = time ?? TimeProvider.System;
        Folder = (cfg["Matcad:CaddyLogDir"] ?? "/caddy-logs").TrimEnd('/', '\\') + "/geoip";
        // A rule or the log switch may have come or gone: the lookups ask again.
        store.Changed += _ => Interlocked.Exchange(ref _inUseAt, 0);
    }

    /// <summary>The folder of the database files (the same path in Matcad's and Caddy's container).</summary>
    public string Folder { get; }

    /// <summary>The newest usable database file, or null.</summary>
    public string? FilePath => Current()?.Path;

    /// <summary>The file Caddy's country rules use: the newest usable one, or null while Caddy refused a config with it (then the routes with a
    /// rule answer 503 and everything else still deploys; every push tries again).</summary>
    public string? CaddyPath => _refusal == null ? FilePath : null;

    /// <summary>The month (yyyy-MM) of the newest usable file, from its name.</summary>
    public string? NewestMonth => Current()?.Month;

    /// <summary>Looks at the folder again now (after a download, or a file placed by hand).</summary>
    public void Refresh()
    {
        Scan(force: true);
        Interlocked.Exchange(ref _inUseAt, 0);
    }

    /// <summary>Caddy refused a config with the country matcher (a Caddy image without the module, or a file it cannot see): until the next push
    /// tries again, the routes with a country rule answer 503 instead of every change failing.</summary>
    public void MarkRefusedByCaddy(string? message) =>
        _refusal = string.IsNullOrWhiteSpace(message) ? "Caddy refused the country rules." : message.Trim();

    public void ClearRefusal() => _refusal = null;

    /// <summary>What Caddy said when it refused the country rules, or null.</summary>
    public string? Refusal => _refusal;

    /// <summary>The updater reports the outcome of a check (null = fine).</summary>
    public void RecordCheck(DateTimeOffset at, string? error)
    {
        lock (_lock)
        {
            _lastCheck = at;
            _lastError = error;
        }
    }

    /// <summary>True when an enabled route has a country rule (its own or the default).</summary>
    public bool RulesInEffect
    {
        get
        {
            var settings = _store.Settings;
            return _routes.All().Any(r => r.Enabled && RouteGuards.EffectiveRegion(r, settings) != null);
        }
    }

    /// <summary>True when something needs the database: the countries in the log, a default rule, or a route with a rule (enabled or not, so it
    /// works when it is switched on).</summary>
    public bool Needed => _store.Settings.LogCountries || RuleExists;

    /// <summary>True when there is a country rule, the default or one of a route (enabled or not). The countries are looked up for it anyway, so they are
    /// in the log whatever <see cref="MatcadSettings.LogCountries"/> says.</summary>
    public bool RuleExists
    {
        get
        {
            var settings = _store.Settings;
            if (RouteGuards.EffectiveRegion(new RouteConfig(), settings) != null) return true;
            return _routes.All().Any(r => RouteGuards.EffectiveRegion(r, settings) != null);
        }
    }

    /// <summary>The state of the database for the pages.</summary>
    public GeoIpStatus Status
    {
        get
        {
            var file = Current();
            string? problem;
            DateTimeOffset? lastCheck;
            string? lastError;
            lock (_lock)
            {
                problem = _problem;
                lastCheck = _lastCheck;
                lastError = _lastError;
            }
            var state = file == null ? GeoIpState.Missing : _refusal != null ? GeoIpState.Refused : GeoIpState.Loaded;
            return new GeoIpStatus(state, Folder, file == null ? null : System.IO.Path.GetFileName(file.Path), file?.DatabaseType, file?.BuildDate,
                file?.Length, file == null ? null : new DateTimeOffset(file.WriteTimeUtc, TimeSpan.Zero), _refusal, problem, lastCheck, lastError);
        }
    }

    /// <summary>
    /// The country of an address (ISO code, upper case), or null: unknown, private, not an address, no database - or nothing needs it
    /// (no countries in the log, no rule), so the request log does not look up for nothing. Never throws.
    /// </summary>
    public string? CountryOf(string ip)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(ip) || !InUse()) return null;
            if (!IPAddress.TryParse(ip.Trim(), out var address)) return null;
            var code = Look(address).Code;
            return code is { Length: 2 } && char.IsAsciiLetter(code[0]) && char.IsAsciiLetter(code[1]) ? code.ToUpperInvariant() : null;
        }
        catch (Exception)
        {
            return null; // never a broken log
        }
    }

    /// <summary>The country of one address, whether something needs the database or not ("Check an address"). A lookup that fails (an IPv6 address in an
    /// IPv4 database, a damaged file) is told from an address the database has no country for: Caddy's matcher refuses the first in both kinds of rules.</summary>
    public CountryAnswer Look(IPAddress address)
    {
        try
        {
            // The database keeps IPv4 under its own numbers: a mapped address (::ffff:1.2.3.4) is looked up as the IPv4 address.
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            var code = Current()?.Reader?.Find<CountryRecord>(address)?.Country?.IsoCode;
            return new CountryAnswer(string.IsNullOrEmpty(code) ? null : code, false);
        }
        catch (Exception)
        {
            return new CountryAnswer(null, true);
        }
    }

    /// <summary>
    /// Takes a downloaded file (in <see cref="Folder"/>) as the database of <paramref name="month"/>: checks it, then moves it to its name. Returns
    /// an error, or null when it is in place.
    /// </summary>
    public string? Install(string downloaded, string month)
    {
        var (_, _, reader, error) = Inspect(downloaded);
        reader?.Dispose();
        if (error != null) return $"The downloaded GeoIP database is not usable: {error}";
        // A new month is a new name; the same month again (a damaged file replaced) is a rename over it, which leaves a mapped old file intact.
        File.Move(downloaded, System.IO.Path.Combine(Folder, $"country-{month}.mmdb"), overwrite: true);
        Refresh();
        return null;
    }

    /// <summary>Deletes the database files older than the one in use (after Caddy took the config with the new one).</summary>
    public void DeleteOlder()
    {
        var keep = Current();
        if (keep == null) return;
        foreach (var path in Files().Where(f => string.CompareOrdinal(f.Month, keep.Month) < 0).Select(f => f.Path))
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.LogWarning("Could not delete the old GeoIP database {File}: {Error}", path, ex.Message);
            }
        }
        Refresh();
    }

    private bool InUse()
    {
        var now = _time.GetUtcNow().UtcTicks;
        var at = Interlocked.Read(ref _inUseAt);
        if (at != 0 && now - at < UseAge.Ticks) return _inUse;
        _inUse = Needed;
        Interlocked.Exchange(ref _inUseAt, now);
        return _inUse;
    }

    private GeoIpFile? Current()
    {
        Scan(force: false);
        return _current;
    }

    /// <summary>The newest usable file of the folder (by the month in its name); the reason of a newer one that is not usable is kept for the page.</summary>
    private void Scan(bool force)
    {
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            if (!force && now - _scannedAt < ScanAge) return;
            _scannedAt = now;
            GeoIpFile? found = null;
            string? problem = null;
            var files = Files();
            foreach (var (path, month) in files)
            {
                var file = Check(path, month);
                if (file.Error == null)
                {
                    found = file;
                    break;
                }
                problem ??= $"{System.IO.Path.GetFileName(path)}: {file.Error}";
            }
            // Forget files that are gone, and hold the lookup data only of the file in use.
            foreach (var key in _checked.Keys.ToList())
            {
                if (!files.Any(f => f.Path == key)) _checked.Remove(key);
                else if (found?.Path != key && _checked[key].Reader != null) _checked[key] = _checked[key] with { Reader = null };
            }
            if (found?.Path != _current?.Path || found?.WriteTimeUtc != _current?.WriteTimeUtc)
                _log.LogInformation("GeoIP database: {File}", found?.Path ?? "none");
            // The reader of a file no longer in use is left to the garbage collector: a lookup may still be running on it.
            _current = found;
            _problem = problem;
        }
    }

    private GeoIpFile Check(string path, string month)
    {
        var info = new FileInfo(path);
        // A usable file whose lookup data was let go (a newer one was in use) is read again.
        if (_checked.TryGetValue(path, out var known) && info.Exists && known.Length == info.Length && known.WriteTimeUtc == info.LastWriteTimeUtc
            && (known.Error != null || known.Reader != null))
            return known;
        var (type, buildDate, reader, error) = Inspect(path);
        var file = new GeoIpFile(path, month, info.Exists ? info.Length : 0, info.Exists ? info.LastWriteTimeUtc : default, type, buildDate, error, reader);
        _checked[path] = file;
        return file;
    }

    /// <summary>The database files of the folder, newest month first (country-YYYY-MM.mmdb; anything else there is not looked at).</summary>
    private List<(string Path, string Month)> Files()
    {
        try
        {
            if (!Directory.Exists(Folder)) return [];
            return Directory.EnumerateFiles(Folder)
                .Select(p => (Path: Folder + "/" + System.IO.Path.GetFileName(p), Month: MonthOf(System.IO.Path.GetFileName(p))))
                .Where(f => f.Month != null)
                .OrderByDescending(f => f.Month, StringComparer.Ordinal)
                .Select(f => (f.Path, f.Month!))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>The month of a file name country-YYYY-MM.mmdb, or null for any other name.</summary>
    internal static string? MonthOf(string fileName)
    {
        var match = FileName().Match(fileName);
        return match.Success && int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) is >= 1 and <= 12
            ? $"{match.Groups[1].Value}-{match.Groups[2].Value}" : null;
    }

    /// <summary>
    /// Checks a file: 1-100 MB, the MMDB metadata marker in its last 128 KiB, metadata MaxMind's reader accepts, and a database type with
    /// countries ("Country" or "City" in it: DBIP-Country-Lite, GeoLite2-Country, GeoIP2-City). Returns the reader (the whole file in memory,
    /// so the file is not held open and can be replaced) or the reason.
    /// </summary>
    internal static (string? DatabaseType, DateTime? BuildDate, Reader? Reader, string? Error) Inspect(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return (null, null, null, "the file is missing.");
            if (info.Length is < MinBytes or > MaxBytes)
                return (null, null, null, $"{info.Length / 1024} KB is not the size of a country database (1 to 100 MB).");
            if (!HasMarker(path, info.Length)) return (null, null, null, "it is not a MaxMind database (no metadata).");
            var reader = new Reader(path, FileAccessMode.Memory);
            var type = reader.Metadata.DatabaseType ?? "";
            if (!type.Contains("Country", StringComparison.OrdinalIgnoreCase) && !type.Contains("City", StringComparison.OrdinalIgnoreCase))
            {
                reader.Dispose();
                return (null, null, null, $"the database type '{(type.Length > 60 ? type[..60] : type)}' has no countries.");
            }
            return (type, reader.Metadata.BuildDate, reader, null);
        }
        catch (Exception ex)
        {
            return (null, null, null, $"it cannot be read ({ex.Message}).");
        }
    }

    private static bool HasMarker(string path, long length)
    {
        var window = (int)Math.Min(length, MetadataWindow);
        var tail = new byte[window];
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            stream.Seek(length - window, SeekOrigin.Begin);
            stream.ReadExactly(tail);
        }
        return tail.AsSpan().LastIndexOf(Marker) >= 0;
    }

    [GeneratedRegex(@"^country-(\d{4})-(\d{2})\.mmdb\z")]
    private static partial Regex FileName();

    private sealed record GeoIpFile(string Path, string Month, long Length, DateTime WriteTimeUtc, string? DatabaseType, DateTime? BuildDate,
        string? Error, Reader? Reader);
}

/// <summary>Loaded (Caddy's rules and the lookups use it), missing (no usable file), or refused (there is a file, but Caddy did not take the rules).</summary>
public enum GeoIpState { Missing, Loaded, Refused }

/// <summary>The database as the pages show it: the file in use and its metadata, Caddy's refusal, why a newer file was not used, and the last check of the updater.</summary>
public sealed record GeoIpStatus(GeoIpState State, string Folder, string? File, string? DatabaseType, DateTime? BuildDate, long? Size,
    DateTimeOffset? Written, string? Refusal, string? Problem, DateTimeOffset? LastCheck, string? LastError);

/// <summary>The part of a record the lookups read (the layout of GeoLite2-Country, DB-IP and their kin: country.iso_code).</summary>
internal sealed class CountryRecord
{
    [MapKey("country")]
    public CountryName? Country { get; init; }
}

internal sealed class CountryName
{
    [MapKey("iso_code")]
    public string? IsoCode { get; init; }
}
