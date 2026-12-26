using System.Text.Json;

namespace Matcad.Config;

/// <summary>
/// Loads and persists the JSON configuration files on the data volume.
/// Thread-safe and cached in memory; every save rewrites the whole file
/// (config volumes are small). Providers/Routes/Authentications live in their
/// own files; settings in settings.json.
///
/// The lists are immutable snapshots: a change builds a new list and swaps it in, so a page, the Caddy
/// config generator and the Docker poller can read at the same time without seeing a half-done change.
///
/// A file that cannot be read (broken JSON, an empty entry) reads as empty, but it is not lost: a copy is kept as
/// <c>&lt;name&gt;.corrupt-&lt;yyyyMMddHHmmss&gt;</c> (UTC), the file is marked as failed (<see cref="Failures"/>), every change to it is refused
/// (<see cref="ConfigFileFailedException"/>) and nothing goes to Caddy until it is fixed and Matcad restarted - or a backup is restored. An unreadable
/// sequences.json (the id counters only) refuses new items but still lets the config reach Caddy (<see cref="ConfigFailureSummary"/>).
/// </summary>
public class ConfigStore
{
    public const string SettingsFile = "settings.json";
    public const string ProvidersFile = "providers.json";
    public const string RoutesFile = "routes.json";
    public const string AuthenticationsFile = "authentications.json";
    public const string SequencesFile = "sequences.json";

    private readonly string _dir;
    private readonly ILogger<ConfigStore> _log;
    private readonly object _lock = new();
    private readonly Dictionary<string, ConfigFileFailure> _failures = new(StringComparer.Ordinal);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private IReadOnlyList<ProviderConfig>? _providers;
    private IReadOnlyList<RouteConfig>? _routes;
    private IReadOnlyList<AuthenticationConfig>? _authentications;
    private MatcadSettings? _settings;
    private MatcadSettings _writtenSettings = new(); // a copy of what the file holds, to tell what a save changes
    private Dictionary<string, long>? _sequences;

    public ConfigStore(IConfiguration cfg, ILogger<ConfigStore> log)
    {
        _log = log;
        _dir = cfg["Matcad:ConfigDir"] ?? "/data/config";
        Directory.CreateDirectory(_dir);
    }

    private string Path(string name) => System.IO.Path.Combine(_dir, name);

    public IReadOnlyList<ProviderConfig> Providers { get { lock (_lock) return _providers ??= Load<ProviderConfig>(ProvidersFile); } }
    public IReadOnlyList<RouteConfig> Routes { get { lock (_lock) return _routes ??= Load<RouteConfig>(RoutesFile); } }
    public IReadOnlyList<AuthenticationConfig> Authentications { get { lock (_lock) return _authentications ??= Load<AuthenticationConfig>(AuthenticationsFile); } }

    /// <summary>The settings. Read them freely; to change them, change a <see cref="MatcadSettings.Clone"/> and save that (<see cref="SaveSettings"/>).</summary>
    public MatcadSettings Settings { get { lock (_lock) return _settings ??= LoadSettings(); } }

    /// <summary>The config files that could not be read (empty when all is well).</summary>
    public IReadOnlyList<ConfigFileFailure> Failures
    {
        get
        {
            lock (_lock)
            {
                LoadAll();
                return _failures.Values.OrderBy(f => f.File, StringComparer.Ordinal).ToList();
            }
        }
    }

    /// <summary>The failure of one file, or null when it was read.</summary>
    public ConfigFileFailure? FailureOf(string file)
    {
        lock (_lock)
        {
            LoadAll();
            return _failures.GetValueOrDefault(file);
        }
    }

    /// <summary>What is wrong, for a message or a health check; null when every file was read.</summary>
    public string? FailureSummary() => Summary(Failures);

    /// <summary>
    /// What is wrong with the files the Caddy config is built from (settings, providers, routes, authentications), for the pushes; null when they
    /// were read. A failed sequences.json is left out: the config does not depend on it, so the routes still reach Caddy (a restarted Caddy gets
    /// them again), while new items stay refused because their ids could repeat deleted ones.
    /// </summary>
    public string? ConfigFailureSummary() => Summary(Failures.Where(f => f.File != SequencesFile).ToList());

    private static string? Summary(IReadOnlyList<ConfigFileFailure> failures) =>
        failures.Count == 0 ? null : string.Join(" ", failures.Select(f => f.Message));

    // --- Reading and writing the files ---

    // Under _lock: every file read once, so a broken one is known before anything is pushed or written.
    private void LoadAll()
    {
        _settings ??= LoadSettings();
        _providers ??= Load<ProviderConfig>(ProvidersFile);
        _routes ??= Load<RouteConfig>(RoutesFile);
        _authentications ??= Load<AuthenticationConfig>(AuthenticationsFile);
        _sequences ??= LoadSequences();
    }

    private MatcadSettings LoadSettings()
    {
        var settings = ReadSettings();
        _writtenSettings = settings.Clone();
        return settings;
    }

    private MatcadSettings ReadSettings()
    {
        var path = Path(SettingsFile);
        if (!File.Exists(path)) return new MatcadSettings();
        try
        {
            return JsonSerializer.Deserialize<MatcadSettings>(File.ReadAllText(path), JsonOpts) ?? throw new JsonException("The file holds no settings.");
        }
        catch (Exception ex)
        {
            Fail(SettingsFile, ex);
            return new MatcadSettings();
        }
    }

    private List<T> Load<T>(string file) where T : class
    {
        var path = Path(file);
        if (!File.Exists(path)) return new List<T>();
        try
        {
            var list = JsonSerializer.Deserialize<List<T>>(File.ReadAllText(path), JsonOpts) ?? new List<T>();
            // An empty entry would break every page and the generator: the file is as unusable as broken JSON.
            if (list.Any(x => x is null)) throw new JsonException("The list has an empty entry (null).");
            return list;
        }
        catch (Exception ex)
        {
            Fail(file, ex);
            return new List<T>();
        }
    }

    // Under _lock. Keeps a copy of the file and marks it, so nothing writes over it.
    private void Fail(string file, Exception ex)
    {
        var path = Path(file);
        string? copy = $"{path}.corrupt-{DateTime.UtcNow:yyyyMMddHHmmss}";
        try
        {
            if (!File.Exists(copy)) File.Copy(path, copy);
        }
        catch (Exception copyError) when (copyError is IOException or UnauthorizedAccessException)
        {
            _log.LogError(copyError, "Could not keep a copy of {File}", file);
            copy = null;
        }
        var copyName = copy == null ? null : System.IO.Path.GetFileName(copy);
        var kept = copyName == null ? "" : $" (a copy is kept as {copyName})";
        // The id counters do not feed the Caddy config: only new items wait for the file (their ids could repeat deleted ones).
        var message = file == SequencesFile
            ? $"{file} could not be read{kept}: new routes, DNS providers and authentications are refused until the file is fixed and Matcad is " +
              "restarted, or a backup is restored. The existing routes still reach Caddy."
            : $"{file} could not be read{kept}: nothing is sent to Caddy and changes to it are refused until the file is fixed and Matcad is " +
              "restarted, or a backup is restored.";
        _failures[file] = new ConfigFileFailure(file, copyName, message);
        _log.LogError(ex, "Could not read the config file {File}. {Message}", file, message);
    }

    // Under _lock, before a file is written.
    private void EnsureWritable(string file)
    {
        if (_failures.TryGetValue(file, out var failure)) throw new ConfigFileFailedException(failure);
    }

    /// <summary>
    /// Writes next to the target first and then swaps, so a crash never leaves a half-written file. The new file is on the disk before the swap
    /// (write-through and flushed): after a power cut the file is the old one or the new one, never an empty one.
    /// </summary>
    private void Write<T>(string file, T content)
    {
        var path = Path(file);
        var temp = path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            JsonSerializer.Serialize(stream, content, JsonOpts);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>Raised after a change was written (outside the lock), for the audit log. Carries names, never values.</summary>
    public event Action<ConfigChange>? Changed;

    private void Raise(string kind, string action, string subject) => Changed?.Invoke(new ConfigChange(kind, action, subject));

    private static string KindOf<T>() => typeof(T) == typeof(RouteConfig) ? "Route"
        : typeof(T) == typeof(ProviderConfig) ? "DNS provider"
        : typeof(T) == typeof(AuthenticationConfig) ? "Authentication" : typeof(T).Name;

    /// <summary>The name of an object in the audit log.</summary>
    public static string SubjectOf(ConfigEntity item) => item switch
    {
        RouteConfig r => r.ListenPort is > 0 ? $"port {r.ListenPort}" : r.Host,
        ProviderConfig p => p.Name,
        AuthenticationConfig a => a.Name,
        _ => item.Id.ToString()
    } ?? "";

    /// <summary>Writes the settings. The audit log gets the names of those that changed; a save that changes nothing is no entry.</summary>
    public void SaveSettings(MatcadSettings settings)
    {
        IReadOnlyList<string> changed;
        lock (_lock)
        {
            _settings ??= LoadSettings(); // a broken file is found before it would be written over
            EnsureWritable(SettingsFile);
            Write(SettingsFile, settings);
            _settings = settings;
            changed = SettingsChanges.Between(_writtenSettings, settings);
            _writtenSettings = settings.Clone();
        }
        if (changed.Count > 0) Raise("Settings", "changed", "settings: " + string.Join(", ", changed));
    }

    // --- Mutations: assign Id, stamp audit fields, persist. ---

    public void UpsertProvider(ProviderConfig p, long? userId) => Upsert("providers", ProvidersFile, ref _providers, p, userId);
    public void UpsertRoute(RouteConfig r, long? userId) => Upsert("routes", RoutesFile, ref _routes, r, userId);

    /// <summary>
    /// Saves a route unless another route already has its host (or, for a port binding, its port). With
    /// <paramref name="updateSameTarget"/> and no id the route that has it is updated instead - "make sure this route exists".
    /// Returns false when the host or port is taken by another route.
    /// </summary>
    public bool TryUpsertRoute(RouteConfig route, long? userId, bool updateSameTarget)
    {
        lock (_lock)
        {
            var other = RouteWithSameTarget(route);
            if (other != null)
            {
                if (!updateSameTarget || route.Id != 0) return false;
                route.Id = other.Id;
            }
            UpsertRoute(route, userId);
            return true;
        }
    }

    // Another route with the same host (or, for a port binding, the same port).
    private RouteConfig? RouteWithSameTarget(RouteConfig route) =>
        Routes.FirstOrDefault(r => r.Id != route.Id && (route.ListenPort is > 0
            ? r.ListenPort == route.ListenPort
            : r.ListenPort is not > 0 && string.Equals(r.Host, route.Host, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// The stored route that <see cref="TryUpsertRoute"/> with <c>updateSameTarget</c> would replace: the one with the route's id,
    /// or - for a route without an id - the one that has its host or port. Null when the save would create a new route.
    /// </summary>
    public RouteConfig? FindRouteToReplace(RouteConfig route)
    {
        lock (_lock)
            return route.Id != 0 ? Routes.FirstOrDefault(r => r.Id == route.Id) : RouteWithSameTarget(route);
    }

    public void UpsertAuthentication(AuthenticationConfig a, long? userId) => Upsert("authentications", AuthenticationsFile, ref _authentications, a, userId);

    public void DeleteProvider(long id) => Remove(ProvidersFile, ref _providers, id);
    public void DeleteAuthentication(long id) => Remove(AuthenticationsFile, ref _authentications, id);
    // The route tree is derived from host names, so no re-parenting is needed.
    public void DeleteRoute(long id) => Remove(RoutesFile, ref _routes, id);

    private void Upsert<T>(string key, string file, ref IReadOnlyList<T>? field, T item, long? userId) where T : ConfigEntity
    {
        T? before;
        lock (_lock)
        {
            field ??= Load<T>(file);
            EnsureWritable(file);
            before = item.Id == 0 ? null : Written<T>(file, item.Id) ?? field.FirstOrDefault(x => x.Id == item.Id);
            var list = new List<T>(field);
            var now = DateTime.UtcNow;
            if (item.Id == 0)
            {
                item.Id = NextId(key, list);
                item.CreateDate = now;
                item.CreateUserId = userId;
                list.Add(item);
            }
            else
            {
                var index = list.FindIndex(x => x.Id == item.Id);
                item.UpdateDate = now;
                item.UpdateUserId = userId;
                if (index >= 0)
                {
                    item.CreateDate = list[index].CreateDate;
                    item.CreateUserId = list[index].CreateUserId;
                    list[index] = item;
                }
                else
                {
                    // An id the caller chose (the REST API allows it): the item is new.
                    item.CreateDate = now;
                    item.CreateUserId = userId;
                    list.Add(item);
                }
            }
            Write(file, list);
            field = list;
        }
        if (before is RouteConfig { Host: { Length: > 0 } former } && item is RouteConfig renamed && !former.Equals(renamed.Host, StringComparison.OrdinalIgnoreCase)) Left(former);
        if (before == null)
        {
            Raise(KindOf<T>(), "created", SubjectOf(item));
            return;
        }
        // The switch of a route is an action of its own; the rest names what changed. A save that changes nothing is no entry.
        if (before is RouteConfig wasRoute && item is RouteConfig isRoute && wasRoute.Enabled != isRoute.Enabled)
            Raise(KindOf<T>(), isRoute.Enabled ? "enabled" : "disabled", SubjectOf(item));
        // The save is done: a hand-edited file with a null where none belongs must not stop the push to Caddy, only the words are missing then.
        IReadOnlyList<string>? changed;
        try { changed = ObjectChanges.Between(before, item); }
        catch (Exception ex) when (ex is NullReferenceException or ArgumentException) { changed = null; }
        if (changed == null) Raise(KindOf<T>(), "changed", SubjectOf(item));
        else if (changed.Count > 0) Raise(KindOf<T>(), "changed", $"{SubjectOf(item)}: {string.Join(", ", changed)}");
    }

    /// <summary>An object as the file has it: a caller may have changed the stored instance itself, then it does not show what was before. Null when
    /// the file cannot be read (the loaded state is compared instead; the save writes the file anew).</summary>
    private T? Written<T>(string file, long id) where T : ConfigEntity
    {
        try { return JsonSerializer.Deserialize<List<T>>(File.ReadAllText(Path(file)), JsonOpts)?.FirstOrDefault(x => x?.Id == id); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private void Remove<T>(string file, ref IReadOnlyList<T>? field, long id) where T : ConfigEntity
    {
        T? removed;
        lock (_lock)
        {
            var list = new List<T>(field ??= Load<T>(file));
            EnsureWritable(file);
            removed = list.FirstOrDefault(x => x.Id == id);
            if (removed == null) return;
            list.Remove(removed);
            Write(file, list);
            field = list;
        }
        if (removed is RouteConfig { Host: { Length: > 0 } host }) Left(host);
        Raise(KindOf<T>(), "deleted", SubjectOf(removed));
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _left = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The hosts whose route was deleted or renamed lately (UTC, since the start): what the log says of them from before belongs to that
    /// route, not to the wildcard that answers them now.</summary>
    public IReadOnlyDictionary<string, DateTime> LeftHosts => _left;

    private void Left(string host)
    {
        foreach (var (old, at) in _left)
            if (at < DateTime.UtcNow.AddHours(-2)) _left.TryRemove(old, out _);
        _left[host] = DateTime.UtcNow;
    }

    // Monotonic ID sequences per entity type, persisted so IDs are never reused
    // (reusing a deleted top-ID would silently re-point references to a new item).
    private Dictionary<string, long> Sequences => _sequences ??= LoadSequences();

    private Dictionary<string, long> LoadSequences()
    {
        var path = Path(SequencesFile);
        if (File.Exists(path))
        {
            try { return JsonSerializer.Deserialize<Dictionary<string, long>>(File.ReadAllText(path), JsonOpts) ?? new(); }
            catch (Exception ex) { Fail(SequencesFile, ex); }
        }
        return new();
    }

    private long NextId<T>(string key, IEnumerable<T> items) where T : ConfigEntity
    {
        var sequences = Sequences;
        EnsureWritable(SequencesFile);
        var current = items.Any() ? items.Max(x => x.Id) : 0;
        var highWater = sequences.TryGetValue(key, out var v) ? v : 0;
        var next = Math.Max(current, highWater) + 1;
        sequences[key] = next;
        Write(SequencesFile, sequences);
        return next;
    }

    /// <summary>Snapshot of the ID sequences (for backup).</summary>
    public Dictionary<string, long> SequenceSnapshot() { lock (_lock) return new Dictionary<string, long>(Sequences); }

    /// <summary>Replaces all config from a backup and persists it. A file that could not be read is replaced as well (its copy stays): restoring a
    /// backup is how an administrator gets past a broken file without editing it.</summary>
    public void ImportConfig(MatcadSettings settings, List<ProviderConfig> providers,
        List<RouteConfig> routes, List<AuthenticationConfig> authentications, Dictionary<string, long>? sequences)
    {
        lock (_lock)
        {
            LoadAll(); // a broken file is marked (and copied) before it is replaced
            Write(SettingsFile, settings);
            _settings = settings;
            _writtenSettings = settings.Clone();
            Write(ProvidersFile, providers);
            _providers = providers;
            Write(RoutesFile, routes);
            _routes = routes;
            Write(AuthenticationsFile, authentications);
            _authentications = authentications;
            foreach (var file in new[] { SettingsFile, ProvidersFile, RoutesFile, AuthenticationsFile }) _failures.Remove(file);
            if (sequences != null)
            {
                Write(SequencesFile, sequences);
                _sequences = sequences;
                _failures.Remove(SequencesFile);
            }
        }
        Raise("Backup", "restored", $"{providers.Count} providers, {routes.Count} routes, {authentications.Count} authentications");
    }
}

/// <summary>One change of the configuration: what kind of object, what happened (created, changed, enabled, disabled, deleted, restored) and its
/// name; for "changed" with the names of what changed behind a colon ("home.example.com: Target, Country rule").</summary>
public sealed record ConfigChange(string Kind, string Action, string Subject);
