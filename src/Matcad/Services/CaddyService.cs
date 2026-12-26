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
                else _log.LogWarning("The extra Caddy JSON is no JSON object; ignoring it");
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
        // The certificates of single hosts (the ACME e-mail address): a policy without names takes every host that no policy before it has, so it
        // goes last too, after the policies of the extra JSON.
        if (_generator.BuildDefaultTlsPolicy() is { } policy) AddDefaultTlsPolicy(node, JsonSerializer.SerializeToNode(policy)!, _generator.InternalAddresses());
        return node;
    }

    /// <summary>Adds the policy for every host without one of its own - unless the extra JSON has such a policy (its own authority, its own account):
    /// that one stays, and Caddy refuses a second one.</summary>
    private static void AddDefaultTlsPolicy(JsonNode node, JsonNode policy, IReadOnlyList<string> internalAddresses)
    {
        var parent = node["apps"] as JsonObject;
        foreach (var key in new[] { "tls", "automation" })
        {
            if (parent == null) return;
            if (parent[key] is null) parent[key] = new JsonObject();
            parent = parent[key] as JsonObject;
        }
        if (parent == null) return;
        if (parent["policies"] is null) parent["policies"] = new JsonArray();
        if (parent["policies"] is not JsonArray policies || policies.Any(p => p is JsonObject o && o["subjects"] is not JsonArray { Count: > 0 })) return;
        // Caddy refuses a name in two policies: what the extra JSON has stays there.
        var taken = policies.OfType<JsonObject>().SelectMany(p => p["subjects"]!.AsArray()).Select(s => s?.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var addresses = internalAddresses.Where(a => !taken.Contains(a)).ToList();
        if (addresses.Count > 0) policies.Add(JsonSerializer.SerializeToNode(new { subjects = addresses, issuers = new[] { new { module = "internal" } } }));
        policies.Add(policy);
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
    /// <param name="force">Caddy loads the config even when it is the one it runs (it does nothing with that otherwise): every certificate that is
    /// missing is ordered anew.</param>
    public async Task<CaddyPush> ApplyAsync(CancellationToken ct = default, bool force = false)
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
            var result = await PushAsync(force, ct);
            LastApply = new CaddyApplyResult(DateTimeOffset.Now, result.Ok, result.Error, result.Failure);
            return result;
        }
        finally
        {
            _pushLock.Release();
        }
    }

    /// <summary>
    /// Pushes after the extra JSON was changed. When Caddy refuses the config and takes it with the <paramref name="previous"/> text, that text is stored
    /// again: extra JSON that Caddy refuses would block every later change of a route. When Caddy refuses both, the extra JSON is not the reason,
    /// and the new text stays.
    /// </summary>
    public async Task<ExtraJsonPush> ApplyExtraJsonAsync(string previous)
    {
        var push = await ApplyAsync();
        var tried = _store.Settings.RawCaddyJson;
        if (push.Failure != CaddyApplyFailure.Refused || tried == previous) return new(push, null);
        StoreExtraJson(previous);
        var without = await ApplyAsync();
        if (without.Failure != CaddyApplyFailure.Refused) return new(without, push.Reason);
        StoreExtraJson(tried);
        return new(await ApplyAsync(), null);
    }

    private void StoreExtraJson(string text)
    {
        var settings = _store.Settings.Clone();
        settings.RawCaddyJson = text;
        _store.SaveSettings(settings);
    }

    /// <summary>At least this long lies between two tries of <see cref="RetryCertificatesAsync"/>: every try is an order at the certificate authority.</summary>
    internal static readonly TimeSpan RetryPause = TimeSpan.FromMinutes(1);
    private long _retriedAt; // Environment.TickCount64, 0 = never

    /// <summary>Makes Caddy order the certificates it does not have again, now instead of after its own growing pauses: it loads its config anew.
    /// Null when the last try was less than a minute ago.</summary>
    public async Task<CaddyPush?> RetryCertificatesAsync()
    {
        var last = Interlocked.Read(ref _retriedAt);
        var now = Environment.TickCount64;
        if (last != 0 && now - last < RetryPause.TotalMilliseconds) return null;
        if (Interlocked.CompareExchange(ref _retriedAt, now, last) != last) return null;
        var push = await ApplyAsync(force: true);
        if (!push.Ok) Interlocked.Exchange(ref _retriedAt, 0); // nothing was ordered
        return push;
    }

    /// <summary>True when Caddy's admin API answers at all (a short timeout: the platform's status must not hang).</summary>
    public async Task<bool> IsReachableAsync(CancellationToken ct = default) => (await ProbeAsync(ct)).Reachable;

    // Called under _pushLock only.
    private async Task<CaddyPush> PushAsync(bool force, CancellationToken ct)
    {
        // Every push tries the country rules again, so a fixed setup (the module in the image, the file visible to Caddy) recovers by itself.
        _geo?.ClearRefusal();
        var (ok, error, failure, usedGeo) = await PostAsync(force, ct);
        // Caddy refuses the WHOLE config when its country matcher cannot load (an older matcad-caddy image without the module, or a file it
        // cannot open). Then the routes with a country rule answer 503 instead, and every other change still reaches Caddy.
        if (ok || _geo == null || !usedGeo || error?.Contains(GeoMatcher, StringComparison.Ordinal) != true) return new(ok, error, failure);
        _geo.MarkRefusedByCaddy(error);
        _log.LogWarning("Caddy refused the country rules; the routes that have one answer 503 until it takes them.");
        (ok, error, failure, _) = await PostAsync(force, ct);
        return new(ok, error, failure);
    }

    private const string GeoMatcher = "maxmind_geolocation";

    /// <summary>One POST /load of the config as it is built now; UsedGeo: the config had the country matcher in it.</summary>
    private async Task<(bool Ok, string? Error, CaddyApplyFailure Failure, bool UsedGeo)> PostAsync(bool force, CancellationToken ct)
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
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{AdminUrl}/load") { Content = content };
            // Caddy's own word for it (caddy reload --force); without it a config that is the same is not loaded.
            if (force) request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { MustRevalidate = true };
            using var resp = await client.SendAsync(request, ct);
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

    /// <summary>What Caddy said, for a sentence of a page (<see cref="CaddyApplyResult.Plain"/>).</summary>
    public string Reason => CaddyApplyResult.Plain(Error);
}

/// <summary>The outcome of <see cref="CaddyService.ApplyExtraJsonAsync"/>. <see cref="Refused"/>: why Caddy did not take the new extra JSON (the old
/// text is stored again); null = the new text stays. <see cref="Push"/>: the push of what is stored now.</summary>
public readonly record struct ExtraJsonPush(CaddyPush Push, string? Refused);

/// <summary>When Matcad last pushed its config to Caddy and whether Caddy took it.</summary>
public sealed record CaddyApplyResult(DateTimeOffset At, bool Ok, string? Error, CaddyApplyFailure Failure = CaddyApplyFailure.None)
{
    private const int MaxReason = 400;

    /// <summary>The error without its wrapping: <c>400: {"error":"loading config: loading new config: loading http app module: ..."}</c> starts at
    /// "loading http app module". Cut when it is very long.</summary>
    public static string Plain(string? error)
    {
        var text = error?.Trim() ?? "";
        if (text.IndexOf('{') is var brace and >= 0 && text.EndsWith('}'))
        {
            try
            {
                if (JsonNode.Parse(text[brace..])?["error"]?.GetValue<string>() is { Length: > 0 } said) text = said.Trim();
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                // not Caddy's JSON: the text as it is
            }
        }
        foreach (var start in new[] { "loading config: ", "loading new config: " })
            if (text.StartsWith(start, StringComparison.Ordinal)) text = text[start.Length..];
        return text.Length > MaxReason ? text[..MaxReason] + "…" : text;
    }
}

/// <summary>Why a push failed: Caddy did not answer, Caddy answered with a refusal, or nothing was sent (a config file that could not be read,
/// a config that could not be built).</summary>
public enum CaddyApplyFailure { None, Unreachable, Refused, Other }

/// <summary>What one look at Caddy's admin API found: whether it answers, and whether it runs a config other than Matcad's (it needs the config again).</summary>
public sealed record CaddyProbe(bool Reachable, bool RunsBootstrapConfig);
