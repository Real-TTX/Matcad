using System.Text.Json;
using Matcad.Config;

namespace Matcad.Services;

/// <summary>Why Caddy could not get the certificate of one name, the last time it tried.</summary>
/// <param name="Identifier">The name as Caddy has it: a host, or <c>*.domain</c>.</param>
/// <param name="Error">The reason in plain words (<see cref="TlsLog.Plain"/>): "DNS challenge: ...", "HTTP challenge: ..." or "ACME: ...".</param>
/// <param name="At">When Caddy logged it.</param>
public sealed record CertificateFailure(string Identifier, string Error, DateTimeOffset At);

/// <summary>
/// The last failure per name that Caddy's TLS log told (<see cref="TlsLogIngestService"/>): a later "certificate obtained successfully" (or
/// renewed) of the name clears it. Kept in <c>&lt;data&gt;/certificate-failures.json</c>, so a restart of Matcad does not forget why a
/// certificate is missing while Caddy is still trying. Bounded (<see cref="MaxEntries"/>, the oldest go first). Thread-safe: the ingest writes,
/// pages and the API read.
/// </summary>
public sealed class CertificateFailures
{
    public const string FileName = "certificate-failures.json";

    /// <summary>At most this many names are kept (a few per route at most in practice).</summary>
    public const int MaxEntries = 500;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _path;
    private readonly ILogger<CertificateFailures> _log;
    private readonly object _gate = new();
    private Dictionary<string, CertificateFailure> _byName = new(StringComparer.OrdinalIgnoreCase);
    // The challenge Caddy tried last per name (memory only): it names the kind of a later failure that does not say it.
    private readonly Dictionary<string, string> _challenge = new(StringComparer.OrdinalIgnoreCase);

    public CertificateFailures(IConfiguration cfg, ILogger<CertificateFailures> log)
    {
        _log = log;
        _path = Path.Combine((cfg["Matcad:DataDir"] ?? "/data").TrimEnd('/'), FileName);
        Load();
    }

    /// <summary>Every name with a failure, the newest first.</summary>
    public IReadOnlyList<CertificateFailure> All
    {
        get { lock (_gate) return _byName.Values.OrderByDescending(f => f.At).ToList(); }
    }

    /// <summary>The failure of one name; null when none is known (or it was cleared by a success).</summary>
    public CertificateFailure? Of(string identifier)
    {
        lock (_gate) return _byName.TryGetValue(identifier.Trim(), out var failure) ? failure : null;
    }

    /// <summary>The failure of a certificate as <see cref="CertificatePlanner"/> names it: a host, or the subjects of a wildcard
    /// (<c>*.domain, domain</c>: Caddy gets one certificate per name, the first failing name counts).</summary>
    public CertificateFailure? OfCertificate(string certificate) =>
        NamesOf(certificate).Select(Of).FirstOrDefault(f => f != null);

    /// <summary>The failures of the names of <paramref name="plan"/> only (a removed route's old failure is not shown), in the order of the plan.</summary>
    public IReadOnlyList<CertificateFailure> ProblemsOf(CertificatePlanner.CertPlan plan) =>
        PlannedNames(plan).Select(Of).OfType<CertificateFailure>().ToList();

    /// <summary>Every name Caddy gets a certificate for in <paramref name="plan"/>: the subjects of the wildcards, then the single hosts.</summary>
    public static IEnumerable<string> PlannedNames(CertificatePlanner.CertPlan plan) =>
        plan.Wildcards.SelectMany(w => NamesOf(w.Subjects)).Concat(plan.Individual).Distinct(StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<string> NamesOf(string certificate) =>
        certificate.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Takes one line of the TLS log: a failure is kept in plain words (no value of <paramref name="secrets"/> in it), a success clears
    /// the name. True when something changed (and was saved).</summary>
    public bool Apply(TlsLogEvent e, IEnumerable<string>? secrets = null) => ApplyAll([e], secrets);

    /// <summary>Takes several lines in their order and saves once.</summary>
    public bool ApplyAll(IEnumerable<TlsLogEvent> events, IEnumerable<string>? secrets = null)
    {
        var list = secrets?.ToList();
        var changed = false;
        lock (_gate)
        {
            foreach (var e in events)
            {
                switch (e.Kind)
                {
                    case TlsLogKind.Attempt:
                        if (!string.IsNullOrEmpty(e.ChallengeType))
                        {
                            if (_challenge.Count >= MaxEntries && !_challenge.ContainsKey(e.Identifier)) _challenge.Clear();
                            _challenge[e.Identifier] = e.ChallengeType;
                        }
                        break;
                    case TlsLogKind.Success:
                        _challenge.Remove(e.Identifier);
                        // Only a success newer than the failure clears it (a log read again after a restart is in order anyway).
                        if (_byName.TryGetValue(e.Identifier, out var old) && old.At <= e.At)
                        {
                            _byName.Remove(e.Identifier);
                            changed = true;
                        }
                        break;
                    case TlsLogKind.Failure:
                        var challenge = e.ChallengeType ?? _challenge.GetValueOrDefault(e.Identifier);
                        var reason = TlsLog.Plain(e.Identifier, challenge, e.Error ?? "", list);
                        if (_byName.TryGetValue(e.Identifier, out var known) && known.At > e.At) break;
                        _byName[e.Identifier] = new CertificateFailure(e.Identifier, reason, e.At);
                        changed = true;
                        break;
                }
            }

            if (_byName.Count > MaxEntries)
            {
                _byName = _byName.Values.OrderByDescending(f => f.At).Take(MaxEntries)
                    .ToDictionary(f => f.Identifier, StringComparer.OrdinalIgnoreCase);
                changed = true;
            }

            if (changed) Save();
        }
        return changed;
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            var list = JsonSerializer.Deserialize<List<CertificateFailure>>(File.ReadAllText(_path), Json) ?? [];
            _byName = list.Where(f => f is { Identifier.Length: > 0, Error: not null })
                .GroupBy(f => f.Identifier, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(f => f.At).First())
                .OrderByDescending(f => f.At).Take(MaxEntries)
                .ToDictionary(f => f.Identifier, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            // Only a hint for the reasons: a broken file starts empty (the next failure of Caddy fills it again).
            _log.LogWarning(ex, "The certificate failures in {Path} could not be read; starting without them", _path);
        }
    }

    // Called under the lock.
    private void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_byName.Values.OrderBy(f => f.Identifier, StringComparer.OrdinalIgnoreCase), Json));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "The certificate failures could not be saved to {Path}", _path);
        }
    }
}
