using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Matcad.Services;

/// <summary>
/// Converts a Caddyfile to Caddy JSON with Caddy's own adapter, through the admin API of the running Caddy
/// (<c>POST /adapt</c>, <c>Content-Type: text/caddyfile</c>). This is only an adaptation - Caddy never loads it. Asking the running
/// Caddy means its modules (DNS providers, layer4, ...) are the ones the import understands, and <c>{$VAR}</c> and <c>import</c> are
/// resolved in Caddy's container, not in Matcad's (whose environment and data folder hold Matcad's secrets).
/// </summary>
public class CaddyfileAdapter
{
    /// <summary>The name of the HTTP client (tests give it a fake Caddy).</summary>
    public const string Client = "Matcad.CaddyAdapt";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private readonly IHttpClientFactory _http;
    private readonly CaddyService _caddy;
    private readonly ILogger<CaddyfileAdapter> _log;

    public CaddyfileAdapter(IHttpClientFactory http, CaddyService caddy, ILogger<CaddyfileAdapter> log)
    {
        _http = http;
        _caddy = caddy;
        _log = log;
    }

    public record Result(string? Json, string? Error, string? Warnings);

    public async Task<Result> AdaptAsync(string caddyfile, CancellationToken ct = default)
    {
        var adminUrl = _caddy.AdminUrl;
        string body;
        System.Net.HttpStatusCode status;
        try
        {
            var client = _http.CreateClient(Client);
            client.Timeout = Timeout;
            using var content = new StringContent(caddyfile, Encoding.UTF8);
            // The adapter is the subtype of the content type; the charset is fine for Caddy.
            content.Headers.ContentType = new MediaTypeHeaderValue("text/caddyfile") { CharSet = "utf-8" };
            using var response = await client.PostAsync($"{adminUrl}/adapt", content, ct);
            status = response.StatusCode;
            body = await response.Content.ReadAsStringAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException)
        {
            return new Result(null, $"Caddy did not answer within {Timeout.TotalSeconds:0} seconds ({adminUrl}).", null);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or UriFormatException)
        {
            _log.LogWarning(ex, "Caddyfile import: Caddy's admin API at {Url} cannot be reached", adminUrl);
            return new Result(null, $"Caddy's admin API at {adminUrl} cannot be reached ({ex.Message}). The import uses the running Caddy to read the Caddyfile: start Caddy, or check its address under Settings.", null);
        }

        if (status != System.Net.HttpStatusCode.OK) return new Result(null, ErrorOf((int)status, body), null);

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("result", out var result))
                return new Result(null, "Caddy's answer has no adapted config.", null);
            var warnings = doc.RootElement.TryGetProperty("warnings", out var w) && w.ValueKind == JsonValueKind.Array
                // How the file is indented ("not formatted") changes nothing about the import.
                ? w.EnumerateArray().Select(WarningText).Where(t => t.Length > 0 && !t.Contains("not formatted", StringComparison.Ordinal)).ToList()
                : [];
            return new Result(result.GetRawText(), null, warnings.Count == 0 ? null : string.Join("\n", warnings));
        }
        catch (JsonException)
        {
            return new Result(null, "Caddy's answer could not be read.", null);
        }
    }

    /// <summary>Caddy refuses a Caddyfile with <c>{"error": "..."}</c> (400); anything else is shown with its status.</summary>
    private static string ErrorOf(int status, string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(error.GetString()))
                return error.GetString()!.Trim();
        }
        catch (JsonException)
        {
        }

        body = body.Trim();
        if (body.Length > 500) body = body[..500] + "...";
        return body.Length == 0 ? $"Caddy answered {status}." : $"Caddy answered {status}: {body}";
    }

    /// <summary>A warning of the adapter as "file:line: directive: message" (the parts Caddy leaves out are left out).</summary>
    private static string WarningText(JsonElement warning)
    {
        if (warning.ValueKind != JsonValueKind.Object) return "";
        string Text(string name) => warning.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        var line = warning.TryGetProperty("line", out var l) && l.ValueKind == JsonValueKind.Number && l.TryGetInt32(out var n) && n > 0 ? n : 0;
        var file = Text("file");
        var location = file.Length > 0 && line > 0 ? $"{file}:{line}" : file.Length > 0 ? file : line > 0 ? $"line {line}" : "";
        return string.Join(": ", new[] { location, Text("directive"), Text("message") }.Where(p => p.Length > 0));
    }
}
