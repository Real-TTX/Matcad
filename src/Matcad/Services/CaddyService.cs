using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Matcad.Config;

namespace Matcad.Services;

/// <summary>
/// Talks to the Caddy admin API. Regenerates the full config from the current
/// Matcad state and pushes it via POST /load. Call <see cref="ApplyAsync"/>
/// whenever routes/providers/authentications change and once on startup.
/// </summary>
public class CaddyService
{
    private readonly IHttpClientFactory _http;
    private readonly CaddyConfigGenerator _generator;
    private readonly ConfigStore _store;
    private readonly IConfiguration _cfg;
    private readonly ILogger<CaddyService> _log;
    private readonly GeoIpDatabase? _geo;
    private readonly SemaphoreSlim _pushLock = new(1, 1);

    public CaddyService(IHttpClientFactory http, CaddyConfigGenerator generator,
        ConfigStore store, IConfiguration cfg, ILogger<CaddyService> log, GeoIpDatabase? geo = null)
    {
        _http = http;
        _generator = generator;
        _store = store;
        _cfg = cfg;
        _log = log;
        _geo = geo;
    }

    /// <summary>The admin API: the address of the settings (when not empty), else <c>Matcad:Caddy:AdminUrl</c> (<c>Matcad__Caddy__AdminUrl</c>), else http://caddy:2019.</summary>
    public string AdminUrl => CaddyAdminAddress.Resolve(_store.Settings.CaddyAdminUrl, _cfg["Matcad:Caddy:AdminUrl"]);

    /// <summary>The ports of the admin API, which no upstream of a route may dial (<see cref="CaddyAdminAddress.Ports"/>).</summary>
    public IReadOnlySet<int> AdminPorts => CaddyAdminAddress.Ports(_store.Settings.RawCaddyJson);

    public string BuildJson() => BuildNode().ToJsonString(new JsonSerializerOptions { WriteIndented = true });

    /// <summary>The generated config with the optional raw-passthrough JSON deep-merged in.</summary>
    private JsonNode BuildNode()
    {
        var node = JsonSerializer.SerializeToNode(_generator.Build()) ?? new JsonObject();
        var raw = _store.Settings.RawCaddyJson;
        if (!string.IsNullOrWhiteSpace(raw) && node is JsonObject target)
        {
            try
            {
                if (JsonNode.Parse(raw) is JsonObject source) DeepMerge(target, source);
            }
            catch (Exception ex) { _log.LogWarning(ex, "Invalid raw Caddy JSON; ignoring it"); }
        }
        // The answer for unknown hosts has no matcher: it goes last, after the routes of the extra JSON, or it would hide them. Plain HTTP for a host
        // no route has goes to the catch-all passthrough route first, when there is one (also after the extra JSON, for the same reason).
        if (node["apps"]?["http"]?["servers"]?["matcad"]?["routes"] is JsonArray routes)
        {
            if (_generator.BuildCatchAllHttpRoute() is { } catchAll) routes.Add(JsonSerializer.SerializeToNode(catchAll));
            if (_generator.BuildUnknownHostRoute() is { } unknown) routes.Add(JsonSerializer.SerializeToNode(unknown));
        }
        return node;
    }

    // Objects merge recursively; arrays concatenate; scalars are overwritten.
    private static void DeepMerge(JsonObject target, JsonObject source)
    {
        foreach (var (key, value) in source)
        {
            if (target[key] is JsonObject to && value is JsonObject so) DeepMerge(to, so);
            else if (target[key] is JsonArray ta && value is JsonArray sa)
                foreach (var item in sa) ta.Add(item?.DeepClone());
            else target[key] = value?.DeepClone();
        }
    }

    /// <summary>The outcome of the last push of the config (null = none yet since the start), for the platform status.</summary>
    public CaddyApplyResult? LastApply { get; private set; }

    /// <summary>Regenerates and pushes the config. The answer is the outcome of this very call; <see cref="LastApply"/> can be that of another push
    /// (one that finished in between, or an older one when this call sent nothing).</summary>
    public async Task<CaddyPush> ApplyAsync(CancellationToken ct = default)
    {
        // A config file that could not be read loaded as empty: pushing that would take its routes (or settings) off the proxy. A failed
        // sequences.json (id counters, not part of the config) does not stop the push.
        if (_store.ConfigFailureSummary() is { } failed)
        {
            _log.LogWarning("Not pushing to Caddy: {Reason}", failed);
            return new(false, failed, CaddyApplyFailure.Other);
        }

        // One push at a time, each built when it is its turn: two quick changes cannot reach Caddy in reverse order
        // (and LastApply is the outcome of the push that really came last).
        await _pushLock.WaitAsync(ct);
        try
        {
            var result = await PushAsync(ct);
            LastApply = new CaddyApplyResult(DateTimeOffset.Now, result.Ok, result.Error, result.Failure);
            return result;
        }
        finally
        {
            _pushLock.Release();
        }
    }

    /// <summary>True when Caddy's admin API answers at all (a short timeout: the platform's status must not hang).</summary>
    public async Task<bool> IsReachableAsync(CancellationToken ct = default) => (await ProbeAsync(ct)).Reachable;

    // Called under _pushLock only.
    private async Task<CaddyPush> PushAsync(CancellationToken ct)
    {
        // Every push tries the country rules again, so a fixed setup (the module in the image, the file visible to Caddy) recovers by itself.
        _geo?.ClearRefusal();
        var (ok, error, failure, usedGeo) = await PostAsync(ct);
        // Caddy refuses the WHOLE config when its country matcher cannot load (an older matcad-caddy image without the module, or a file it
        // cannot open). Then the routes with a country rule answer 503 instead, and every other change still reaches Caddy.
        if (ok || _geo == null || !usedGeo || error?.Contains(GeoMatcher, StringComparison.Ordinal) != true) return new(ok, error, failure);
        _geo.MarkRefusedByCaddy(error);
        _log.LogWarning("Caddy refused the country rules; the routes that have one answer 503 until it takes them.");
        (ok, error, failure, _) = await PostAsync(ct);
        return new(ok, error, failure);
    }

    private const string GeoMatcher = "maxmind_geolocation";

    /// <summary>One POST /load of the config as it is built now; UsedGeo: the config had the country matcher in it.</summary>
    private async Task<(bool Ok, string? Error, CaddyApplyFailure Failure, bool UsedGeo)> PostAsync(CancellationToken ct)
    {
        var usedGeo = false;
        var built = false;
        try
        {
            var json = BuildJson();
            built = true;
            usedGeo = json.Contains($"\"{GeoMatcher}\"", StringComparison.Ordinal);
            var client = _http.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(15);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var resp = await client.PostAsync($"{AdminUrl}/load", content, ct);
            if (resp.IsSuccessStatusCode)
            {
                _log.LogInformation("Pushed config to Caddy ({Routes} routes).", _store.Routes.Count);
                return (true, null, CaddyApplyFailure.None, usedGeo);
            }
            var body = await resp.Content.ReadAsStringAsync(ct);
            _log.LogError("Caddy rejected config ({Status}): {Body}", resp.StatusCode, body);
            return (false, $"{(int)resp.StatusCode}: {body}", CaddyApplyFailure.Refused, usedGeo);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Failed to reach Caddy admin API at {Url}", AdminUrl);
            return (false, ex.Message, built ? CaddyApplyFailure.Unreachable : CaddyApplyFailure.Other, usedGeo);
        }
    }

    /// <summary>The answer of the bootstrap Caddyfile of the image (<c>caddy/Caddyfile</c>): a Caddy that serves it has been started again and has none of Matcad's config.</summary>
    public const string BootstrapAnswer = "Matcad: Caddy is running, waiting for configuration.";

    /// <summary>
    /// True when Caddy answers but runs the bootstrap config of its image: it was started again (its container recreated, for example when Mattiverse publishes another
    /// port on it, or after a crash) and lost what Matcad pushed. False when it runs Matcad's config, or cannot be asked.
    /// </summary>
    public async Task<bool> RunsBootstrapConfigAsync(CancellationToken ct = default) => (await ProbeAsync(ct)).RunsBootstrapConfig;

    /// <summary>The <c>@id</c> of the main server in the generated config: Caddy's <c>/id/</c> endpoint finds it only while Caddy runs Matcad's config.</summary>
    public const string MainServerId = "matcad-main";

    /// <summary>
    /// One small request instead of reading the whole running config: <c>GET {admin}/id/matcad-main/listen</c> (the listen addresses of the main server).
    /// Any HTTP answer means Caddy is reachable. 404 (Caddy knows no such id) or an answer with the bootstrap text means it runs another config than
    /// Matcad's - the bootstrap Caddyfile of its image after a restart - and needs the config again. Other errors (5xx, 403) say nothing about that.
    /// </summary>
    public async Task<CaddyProbe> ProbeAsync(CancellationToken ct = default)
    {
        try
        {
            var client = _http.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(3);
            using var resp = await client.GetAsync($"{AdminUrl}/id/{MainServerId}/listen", ct);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return new CaddyProbe(true, true);
            if (!resp.IsSuccessStatusCode) return new CaddyProbe(true, false);
            var body = await resp.Content.ReadAsStringAsync(ct);
            return new CaddyProbe(true, body.Contains(BootstrapAnswer, StringComparison.Ordinal));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or UriFormatException)
        {
            return new CaddyProbe(false, false);
        }
    }

    public async Task<string?> GetRunningConfigAsync(CancellationToken ct = default)
    {
        try
        {
            var client = _http.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(10);
            return await client.GetStringAsync($"{AdminUrl}/config/", ct);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not read running Caddy config.");
            return null;
        }
    }
}

/// <summary>The outcome of one <see cref="CaddyService.ApplyAsync"/>; most callers only take <c>var (ok, error)</c>.</summary>
public readonly record struct CaddyPush(bool Ok, string? Error, CaddyApplyFailure Failure)
{
    public void Deconstruct(out bool ok, out string? error) => (ok, error) = (Ok, Error);
}

/// <summary>When Matcad last pushed its config to Caddy and whether Caddy took it.</summary>
public sealed record CaddyApplyResult(DateTimeOffset At, bool Ok, string? Error, CaddyApplyFailure Failure = CaddyApplyFailure.None);

/// <summary>Why a push failed: Caddy did not answer, Caddy answered with a refusal, or nothing was sent (a config file that could not be read,
/// a config that could not be built).</summary>
public enum CaddyApplyFailure { None, Unreachable, Refused, Other }

/// <summary>What one look at Caddy's admin API found: whether it answers, and whether it runs a config other than Matcad's (it needs the config again).</summary>
public sealed record CaddyProbe(bool Reachable, bool RunsBootstrapConfig);
