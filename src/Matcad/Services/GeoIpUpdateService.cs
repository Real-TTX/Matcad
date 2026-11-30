using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Threading.Channels;
using Matcad.Config;

namespace Matcad.Services;

/// <summary>
/// Keeps the GeoIP country database current while something needs it (a country rule, the countries in the log): at the start, every
/// six hours and on demand, when the file is missing or older than the current month, it downloads the database of this month (DB-IP Country
/// Lite, CC BY 4.0, a new file on the 1st; before it is out, last month's), unpacks and checks it, puts it in place under a new name, pushes
/// the config (the new path makes Caddy load it) and deletes the older files. <c>Matcad:GeoIpUrl</c> replaces the address ({yyyy-MM} = the month);
/// an empty value turns downloads off (place country-YYYY-MM.mmdb in the folder yourself). Any change of the config (a page, the API, a restored
/// backup) that needs the database while there is none starts a check at once.
/// </summary>
public sealed class GeoIpUpdateService(GeoIpDatabase db, ConfigStore store, IHttpClientFactory http, CaddyService caddy, IConfiguration cfg,
    ILogger<GeoIpUpdateService> log, TimeProvider time) : BackgroundService
{
    /// <summary>The named HTTP client of the downloads.</summary>
    public const string Client = "geoip";

    public const string DefaultUrl = "https://download.db-ip.com/free/dbip-country-lite-" + MonthPlaceholder + ".mmdb.gz";

    public const string MonthPlaceholder = "{yyyy-MM}";

    public static readonly TimeSpan Interval = TimeSpan.FromHours(6);

    /// <summary>The longest one download may take, the body included (HttpClient.Timeout ends at the headers): a connection that stalls silently
    /// would otherwise hold every later check, and "Update now", until the restart.</summary>
    internal TimeSpan DownloadTimeout { get; init; } = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim _run = new(1, 1);
    // The database file the last check saw (under _run).
    private string? _seen;
    private bool _looked;
    // Requests for a check while one is pending collapse into it.
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    /// <summary>Where the database comes from: <c>Matcad:GeoIpUrl</c>, DB-IP when it is not set, "" when downloads are off.</summary>
    public string UrlTemplate => cfg["Matcad:GeoIpUrl"] is { } url ? url.Trim() : DefaultUrl;

    public bool DownloadsEnabled => UrlTemplate.Length > 0;

    /// <summary>Asks for a check soon (a save that brings the first country rule); returns at once.</summary>
    public void RequestCheck() => _wake.Writer.TryWrite(true);

    /// <summary>"Update now": a check even when nothing needs the database, with its outcome for the page.</summary>
    public Task<(bool Ok, string Message)> UpdateNowAsync(CancellationToken ct = default) => RunAsync(force: true, ct);

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        store.Changed += OnConfigChanged;
        return base.StartAsync(cancellationToken);
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        store.Changed -= OnConfigChanged;
        return base.StopAsync(cancellationToken);
    }

    // The first country rule (or the countries in the log) can come from anywhere - the route page, Settings, the API, a restored backup on a new
    // machine: without a database those routes answer 503, so the check must not wait six hours. A wake while one is pending is dropped.
    private void OnConfigChanged(ConfigChange change)
    {
        try
        {
            if (db.Needed && db.FilePath == null) RequestCheck();
        }
        catch (Exception ex)
        {
            // never a failed save because of the updater
            log.LogWarning(ex, "Could not tell whether the GeoIP database is needed after a change of the config.");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield(); // never hold up the start
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunAsync(force: false, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "The GeoIP database check failed.");
            }

            using var wait = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            wait.CancelAfter(Interval);
            try
            {
                await _wake.Reader.ReadAsync(wait.Token);
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                // six hours are over
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>One check: returns what happened, in a sentence for the page.</summary>
    internal async Task<(bool Ok, string Message)> RunAsync(bool force, CancellationToken ct)
    {
        await _run.WaitAsync(ct);
        try
        {
            db.Refresh(); // a file placed by hand counts too
            // A file placed, replaced or removed by hand since the last check changes what Caddy has to load (the start pushes anyway).
            var path = db.FilePath;
            var changedByHand = _looked && !string.Equals(path, _seen, StringComparison.Ordinal);
            _seen = path;
            _looked = true;
            if (!force && !db.Needed) return (true, "Nothing needs the GeoIP database (no country rule, no countries in the log).");
            if (changedByHand) await caddy.ApplyAsync(ct);
            var now = time.GetUtcNow();
            var have = db.NewestMonth;
            var template = UrlTemplate;
            if (template.Length == 0)
            {
                var off = $"Downloads are off (Matcad:GeoIpUrl is empty): place country-YYYY-MM.mmdb in {db.Folder} yourself.";
                db.RecordCheck(now, have == null ? off : null);
                return (have != null, have == null ? off : $"Downloads are off; the database of {have} is in use.");
            }

            var candidates = Candidates(template, now.UtcDateTime);
            foreach (var (month, url) in candidates)
            {
                if (have != null && string.CompareOrdinal(have, month) >= 0)
                {
                    db.RecordCheck(now, null);
                    // Older files are only removed once Caddy took a config with the newer one (a Caddy that still maps one keeps it anyway).
                    if (caddy.LastApply is { Ok: true }) db.DeleteOlder();
                    return (true, $"The GeoIP database is up to date ({have}).");
                }
                var (found, error) = await DownloadAsync(url, month, ct);
                if (!found) continue; // not published yet: last month's
                if (error != null)
                {
                    log.LogWarning("GeoIP database {Month}: {Error}", month, error);
                    db.RecordCheck(now, error);
                    return (false, error);
                }
                log.LogInformation("GeoIP database of {Month} downloaded.", month);
                _seen = db.FilePath;
                var (ok, pushError) = await caddy.ApplyAsync(ct);
                if (ok) db.DeleteOlder();
                var outcome = ok ? null : $"The GeoIP database of {month} is in place, but the Caddy push failed: {pushError}";
                db.RecordCheck(now, outcome);
                return (ok, outcome ?? $"The GeoIP database of {month} is loaded.");
            }

            var missing = $"No GeoIP database is published for {string.Join(" or ", candidates.Select(c => c.Month))}.";
            db.RecordCheck(now, have == null ? missing : null);
            return (have != null, have == null ? missing : $"The GeoIP database of {have} stays in use; {missing}");
        }
        finally
        {
            _run.Release();
        }
    }

    /// <summary>
    /// The months to try and their addresses: this month (UTC), then the one before - a month's file appears on its first day, some hours
    /// in. A template without the month placeholder has one address, taken as this month's.
    /// </summary>
    public static IReadOnlyList<(string Month, string Url)> Candidates(string template, DateTime utcNow)
    {
        var current = new DateTime(utcNow.Year, utcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var months = template.Contains(MonthPlaceholder, StringComparison.Ordinal) ? new[] { current, current.AddMonths(-1) } : [current];
        return months.Select(m =>
        {
            var month = m.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            return (month, template.Replace(MonthPlaceholder, month, StringComparison.Ordinal));
        }).ToList();
    }

    /// <summary>Downloads, unpacks (gzip, when it is) and installs one file. Found = false for a 404 (not published); otherwise the error, or null.</summary>
    private async Task<(bool Found, string? Error)> DownloadAsync(string url, string month, CancellationToken ct)
    {
        var raw = Path.Combine(db.Folder, $".download-{Guid.NewGuid():N}.tmp");
        var unpacked = raw + ".mmdb";
        // One limit over the whole download: HttpClient.Timeout ends when the headers are in, and a body that stops coming (a NAT or firewall
        // that drops the connection without a word) would never end the read.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(DownloadTimeout);
        try
        {
            using var response = await http.CreateClient(Client).GetAsync(url, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            if (response.StatusCode == HttpStatusCode.NotFound) return (false, null);
            if (!response.IsSuccessStatusCode) return (true, $"The download of the GeoIP database of {month} answered {(int)response.StatusCode}.");
            if (response.Content.Headers.ContentLength > GeoIpDatabase.MaxBytes)
                return (true, $"The GeoIP database of {month} is larger than {GeoIpDatabase.MaxBytes >> 20} MB; it was not downloaded.");

            Directory.CreateDirectory(db.Folder);
            await using (var body = await response.Content.ReadAsStreamAsync(limit.Token))
            await using (var file = File.Create(raw))
                if (!await CopyLimitedAsync(body, file, limit.Token)) return (true, TooLarge(month));

            var source = raw;
            if (IsGzip(raw))
            {
                await using (var input = File.OpenRead(raw))
                await using (var gzip = new GZipStream(input, CompressionMode.Decompress))
                await using (var output = File.Create(unpacked))
                    if (!await CopyLimitedAsync(gzip, output, limit.Token)) return (true, TooLarge(month)); // also the end of a gzip bomb
                source = unpacked;
            }
            return (true, db.Install(source, month));
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return (true, $"The download of the GeoIP database of {month} did not finish within {Describe(DownloadTimeout)}; it was stopped.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException
                                       || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            // OperationCanceledException without our limit: HttpClient.Timeout before the headers.
            return (true, $"The download of the GeoIP database of {month} failed: {ex.Message}");
        }
        finally
        {
            TryDelete(raw);
            TryDelete(unpacked);
        }

        static string TooLarge(string month) => $"The GeoIP database of {month} is larger than {GeoIpDatabase.MaxBytes >> 20} MB; it was not used.";

        static string Describe(TimeSpan span) => span.TotalMinutes >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{span.TotalMinutes:0.#} minutes")
            : string.Create(CultureInfo.InvariantCulture, $"{span.TotalSeconds:0.#} seconds");
    }

    /// <summary>Copies at most <see cref="GeoIpDatabase.MaxBytes"/>; false when there is more.</summary>
    private static async Task<bool> CopyLimitedAsync(Stream from, Stream to, CancellationToken ct)
    {
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await from.ReadAsync(buffer, ct)) > 0)
        {
            total += read;
            if (total > GeoIpDatabase.MaxBytes) return false;
            await to.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        return true;
    }

    private static bool IsGzip(string path)
    {
        Span<byte> head = stackalloc byte[2];
        using var file = File.OpenRead(path);
        return file.Read(head) == 2 && head[0] == 0x1F && head[1] == 0x8B;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // a leftover temporary file does no harm; the next download has a new name
        }
    }
}
