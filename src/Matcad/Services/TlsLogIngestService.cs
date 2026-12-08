using System.Text;
using Matcad.Config;

namespace Matcad.Services;

/// <summary>
/// Tails Caddy's TLS log (<c>&lt;Matcad:CaddyLogDir&gt;/tls.log</c>, written by the log <c>tls</c> of <see cref="CaddyConfigGenerator"/>) like
/// <see cref="LogIngestService"/> tails the access log: whole lines only, the position kept in <c>&lt;data&gt;/tlsingest.offset</c>, a smaller file
/// (rolled) starts over. Each line goes through <see cref="TlsLog.Parse"/> into <see cref="CertificateFailures"/>; the credential values of the
/// DNS providers are taken out of every reason.
/// </summary>
public sealed class TlsLogIngestService : BackgroundService
{
    internal const string FileName = "tls.log";
    private const int ChunkBytes = 256 * 1024;
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(3);

    private readonly CertificateFailures _failures;
    private readonly ConfigStore _store;
    private readonly ILogger<TlsLogIngestService> _log;
    private readonly string _logPath;
    private readonly string _statePath;
    private long _offset;

    public TlsLogIngestService(CertificateFailures failures, ConfigStore store, IConfiguration cfg, ILogger<TlsLogIngestService> log)
    {
        _failures = failures;
        _store = store;
        _log = log;
        _logPath = PathOf(cfg);
        _statePath = Path.Combine((cfg["Matcad:DataDir"] ?? "/data").TrimEnd('/'), "tlsingest.offset");
        if (File.Exists(_statePath) && long.TryParse(File.ReadAllText(_statePath).Trim(), out var saved) && saved >= 0)
            _offset = saved;
    }

    /// <summary>The TLS log in the folder both containers share (the same place as the access log).</summary>
    public static string PathOf(IConfiguration cfg) => (cfg["Matcad:CaddyLogDir"] ?? "/caddy-logs").TrimEnd('/') + "/" + FileName;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _log.LogInformation("TLS log ingest watching {Path}", _logPath);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TailOnce(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "TLS log ingest cycle failed");
            }
            try { await Task.Delay(Interval, stoppingToken); } catch (OperationCanceledException) { return; }
        }
    }

    internal async Task TailOnce(CancellationToken ct)
    {
        if (!File.Exists(_logPath)) return;
        using var fs = new FileStream(_logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = fs.Length;
        if (length < _offset)
        {
            _offset = 0; // rolled or truncated: start over
            SaveOffset();
        }
        if (length == _offset) return;

        var buffer = new byte[(int)Math.Min(ChunkBytes, length - _offset)];
        while (_offset < length && !ct.IsCancellationRequested)
        {
            var want = (int)Math.Min(buffer.Length, length - _offset);
            fs.Seek(_offset, SeekOrigin.Begin);
            var read = await fs.ReadAtLeastAsync(buffer.AsMemory(0, want), want, throwOnEndOfStream: false, ct);
            if (read == 0) break;
            var complete = Array.LastIndexOf(buffer, (byte)'\n', read - 1) + 1;
            if (complete == 0)
            {
                // A whole chunk without a line break is no line of Caddy's: skipped rather than waited for.
                if (read == buffer.Length && read == ChunkBytes) { _offset += read; SaveOffset(); continue; }
                break;
            }

            var events = new List<TlsLogEvent>();
            foreach (var line in Encoding.UTF8.GetString(buffer, 0, complete).Split('\n'))
                if (TlsLog.Parse(line) is { } e) events.Add(e);
            if (events.Count > 0) _failures.ApplyAll(events, Secrets(_store));

            _offset += complete;
            SaveOffset();
        }
    }

    /// <summary>The secret credential values of the DNS providers (<see cref="ProviderTypes.IsSecretField"/>): none of them may stand in a reason.</summary>
    internal static IEnumerable<string> Secrets(ConfigStore store) =>
        store.Providers.SelectMany(p => p.Credentials.Where(c => ProviderTypes.IsSecretField(p.Type, c.Key)).Select(c => c.Value))
            .Where(v => !string.IsNullOrWhiteSpace(v));

    private void SaveOffset()
    {
        try { File.WriteAllText(_statePath, _offset.ToString()); }
        catch (Exception ex) { _log.LogWarning(ex, "Could not persist the TLS log ingest offset"); }
    }
}
