using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Matcad.Services;

/// <summary>
/// What a credential test found. <see cref="Reason"/> says why it did not pass, so a client can tell a wrong account from a provider that is
/// away for a moment: <see cref="DnsTestReasons.Credentials"/> (the provider refused the account, or a field is missing),
/// <see cref="DnsTestReasons.Unreachable"/> (the provider could not be asked: network, timeout, 5xx, rate limit, maintenance),
/// <see cref="DnsTestReasons.Untested"/> (no test for this type, <see cref="Ok"/> null); null when <see cref="Ok"/> is true.
/// </summary>
public sealed record DnsTestResult(bool? Ok, string Message, string? Reason)
{
    /// <summary>The two values the callers had before the reason was added.</summary>
    public void Deconstruct(out bool? ok, out string message)
    {
        ok = Ok;
        message = Message;
    }
}

/// <summary>The words of <see cref="DnsTestResult.Reason"/> (the <c>reason</c> of <c>POST /api/v1/providers/test</c>).</summary>
public static class DnsTestReasons
{
    public const string Credentials = "credentials";
    public const string Unreachable = "unreachable";
    public const string Untested = "untested";
}

/// <summary>
/// Optional credential check for DNS providers. Where a provider's API offers a
/// cheap auth call (touching no DNS records), this verifies the stored
/// credentials directly - so the user learns they're wrong immediately instead
/// of waiting for an ACME DNS-01 challenge to time out. Providers without a
/// tester return Ok = null ("no test available").
/// </summary>
public class DnsCredentialTester
{
    private readonly IHttpClientFactory _http;
    private readonly ILogger<DnsCredentialTester> _log;
    public DnsCredentialTester(IHttpClientFactory http, ILogger<DnsCredentialTester> log)
    { _http = http; _log = log; }

    /// <summary>Ok = true (valid) / false (invalid or not reachable, see the reason) / null (no test for this type).</summary>
    public Task<DnsTestResult> TestAsync(string type, IDictionary<string, string> creds, CancellationToken ct = default) =>
        (type ?? "").Trim().ToLowerInvariant() switch
        {
            "netcup" => TestNetcupAsync(creds, ct),
            "cloudflare" => TestCloudflareAsync(creds, ct),
            _ => Task.FromResult(new DnsTestResult(null,
                $"No credential test available for '{type}' yet - it can only be verified by issuing a certificate.", DnsTestReasons.Untested))
        };

    private static DnsTestResult Passed(string message) => new(true, message, null);
    private static DnsTestResult Refused(string message) => new(false, message, DnsTestReasons.Credentials);
    private static DnsTestResult Away(string message) => new(false, message, DnsTestReasons.Unreachable);

    /// <summary>An answer that says nothing about the account: the provider is busy, down or limits the calls.</summary>
    private static bool ProviderAway(HttpStatusCode status) => (int)status >= 500 || status == HttpStatusCode.TooManyRequests;

    /// <summary>Cloudflare: the token check of its API (reads nothing, changes nothing). An inactive or unknown token fails.</summary>
    internal const string CloudflareVerifyEndpoint = "https://api.cloudflare.com/client/v4/user/tokens/verify";

    private async Task<DnsTestResult> TestCloudflareAsync(IDictionary<string, string> creds, CancellationToken ct)
    {
        var token = creds.TryGetValue("api_token", out var t) ? t.Trim() : "";
        if (token.Length == 0) return Refused("Missing api_token.");
        var client = _http.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(15);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, CloudflareVerifyEndpoint);
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            using var response = await client.SendAsync(request, ct);
            if (ProviderAway(response.StatusCode))
                return Away($"Cloudflare did not answer the check (HTTP {(int)response.StatusCode}). Try again in a moment.");
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = doc.RootElement;
            var success = root.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.True;
            var status = root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object
                && result.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString() : null;
            if (success && status == "active")
                return Passed("Cloudflare accepted the token. Make sure it may edit the DNS of the zone (Zone.DNS edit).");
            return Refused(success ? $"The Cloudflare token is {status}." : "Cloudflare rejected the token.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _log.LogWarning("Cloudflare credential test failed: {Message}", ex.Message);
            if (ex is JsonException) return Away("The Cloudflare API gave an answer that could not be read. Try again in a moment.");
            return Away("Could not reach the Cloudflare API.");
        }
    }

    internal const string NetcupEndpoint = "https://ccp.netcup.net/run/webservice/servers/endpoint.php?JSON";

    /// <summary>Words of a netcup answer that mean the API is away for a moment, not that the account is wrong.</summary>
    private static readonly string[] NetcupAwayWords = ["maintenance", "wartung", "too many", "rate limit", "temporar", "try again", "unavailable", "timeout"];

    private async Task<DnsTestResult> TestNetcupAsync(IDictionary<string, string> creds, CancellationToken ct)
    {
        string Get(params string[] keys)
        {
            foreach (var k in keys)
                if (creds.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v)) return v.Trim();
            return "";
        }
        var cn = Get("customer_number", "customernumber");
        var key = Get("api_key", "apikey");
        var pw = Get("api_password", "apipassword");
        if (cn.Length == 0 || key.Length == 0 || pw.Length == 0)
            return Refused("Missing customer_number / api_key / api_password.");

        var client = _http.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(15);
        try
        {
            // "login" validates customer number + API key + API password without
            // touching any DNS records.
            var loginReq = new { action = "login", param = new { customernumber = cn, apikey = key, apipassword = pw } };
            using var resp = await client.PostAsJsonAsync(NetcupEndpoint, loginReq, ct);
            if (ProviderAway(resp.StatusCode))
                return Away($"The netcup API did not answer the check (HTTP {(int)resp.StatusCode}). Try again in a moment.");
            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var status = root.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            var msg = root.TryGetProperty("longmessage", out var lm) && lm.ValueKind == JsonValueKind.String ? lm.GetString()
                : root.TryGetProperty("shortmessage", out var sm) && sm.ValueKind == JsonValueKind.String ? sm.GetString() : "";
            msg ??= "";

            if (string.Equals(status, "success", StringComparison.OrdinalIgnoreCase))
            {
                // Be tidy: log out the session we just opened.
                var sid = root.TryGetProperty("responsedata", out var rd) && rd.ValueKind == JsonValueKind.Object
                    && rd.TryGetProperty("apisessionid", out var idEl) ? idEl.GetString() : null;
                if (!string.IsNullOrEmpty(sid))
                {
                    var logoutReq = new { action = "logout", param = new { customernumber = cn, apikey = key, apisessionid = sid } };
                    try { (await client.PostAsJsonAsync(NetcupEndpoint, logoutReq, ct)).Dispose(); } catch { /* best effort */ }
                }
                return Passed("netcup API login succeeded - the credentials are valid.");
            }
            // netcup answers a maintenance or its rate limit as an error too: that is no verdict on the account.
            if (NetcupAwayWords.Any(w => msg.Contains(w, StringComparison.OrdinalIgnoreCase)))
                return Away($"The netcup API is not available right now: {msg}");
            return Refused($"netcup rejected the credentials: {msg}");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // An HTML page instead of JSON (netcup's maintenance page), the network, the timeout: the account was not judged.
            _log.LogWarning(ex, "netcup credential test failed");
            return Away("Could not reach the netcup API: " + ex.Message);
        }
    }
}
