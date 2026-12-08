using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Matcad.Services;

/// <summary>What one line of Caddy's TLS log says about a certificate.</summary>
public enum TlsLogKind
{
    /// <summary>Caddy tries a challenge for the name (it tells which kind: dns-01, http-01, tls-alpn-01).</summary>
    Attempt,
    /// <summary>Getting the certificate failed (Caddy tries again on its own).</summary>
    Failure,
    /// <summary>The certificate was obtained or renewed.</summary>
    Success,
}

/// <param name="Identifier">The name of the certificate as Caddy writes it: a host, or <c>*.domain</c>.</param>
/// <param name="ChallengeType">dns-01, http-01 or tls-alpn-01 when the line names it.</param>
/// <param name="Error">Caddy's own text of a failure (not yet in plain words, see <see cref="TlsLog.Plain"/>).</param>
public sealed record TlsLogEvent(TlsLogKind Kind, string Identifier, string? ChallengeType, string? Error, DateTimeOffset At);

/// <summary>
/// Reads the lines of Caddy's TLS log (the JSON of the loggers <c>tls.obtain</c>, <c>tls.renew</c>, <c>tls.issuance.acme</c> and
/// <c>tls.issuance.acme.acme_client</c>, certmagic and acmez inside Caddy) and puts a failure into plain words. Only the lines below count;
/// anything else, and anything that is not what it should be, is skipped - never an exception:
/// <list type="bullet">
/// <item><c>tls.obtain</c> / <c>tls.renew</c> "could not get certificate from issuer": <c>identifier</c>, <c>issuer</c>, <c>error</c>.</item>
/// <item><c>tls.obtain</c> / <c>tls.renew</c> "will retry" and "final attempt; giving up": <c>error</c> (it starts with <c>[identifier]</c>), <c>attempt</c>, <c>retrying_in</c>.</item>
/// <item><c>tls.obtain</c> "certificate obtained successfully", <c>tls.renew</c> "certificate renewed successfully": <c>identifier</c>.</item>
/// <item><c>tls.issuance.acme.acme_client</c> "challenge failed": <c>identifier</c>, <c>challenge_type</c>, <c>problem</c> {type, title, detail}.</item>
/// <item><c>tls.issuance.acme.acme_client</c> "trying to solve challenge": <c>identifier</c>, <c>challenge_type</c>.</item>
/// </list>
/// </summary>
public static class TlsLog
{
    /// <summary>A reason is cut to about this many characters.</summary>
    public const int MaxReason = 300;

    /// <summary>
    /// The loggers Caddy writes into the TLS log (<c>include</c> of the log; a name covers the loggers below it too). Caddy 2.11 names acmez's client
    /// <c>http.acme_client</c> (seen in a real Caddy: the automation of the http app runs it); <c>tls.issuance.acme.acme_client</c> stays for other versions.
    /// </summary>
    public static readonly string[] Loggers = ["tls.obtain", "tls.renew", "tls.issuance.acme", "tls.issuance.acme.acme_client", "http.acme_client"];

    /// <summary>One line, or null when it is no line about a certificate that Matcad understands.</summary>
    public static TlsLogEvent? Parse(string line, DateTimeOffset? now = null)
    {
        line = line.Trim();
        if (line.Length == 0 || line[0] != '{') return null;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var logger = Text(root, "logger");
            var msg = Text(root, "msg");
            if (logger == null || msg == null || !Loggers.Any(l => logger == l || logger.StartsWith(l + ".", StringComparison.Ordinal))) return null;
            var at = TimeOf(root) ?? now ?? DateTimeOffset.UtcNow;
            var identifier = Text(root, "identifier")?.Trim();
            var challenge = Text(root, "challenge_type")?.Trim();

            switch (msg)
            {
                case "certificate obtained successfully" or "certificate renewed successfully":
                    return Named(identifier) ? new TlsLogEvent(TlsLogKind.Success, identifier!, null, null, at) : null;
                case "trying to solve challenge":
                    return Named(identifier) && !string.IsNullOrEmpty(challenge) ? new TlsLogEvent(TlsLogKind.Attempt, identifier!, challenge, null, at) : null;
                case "challenge failed":
                    var problem = ProblemText(root) ?? Text(root, "error");
                    return Named(identifier) && !string.IsNullOrWhiteSpace(problem)
                        ? new TlsLogEvent(TlsLogKind.Failure, identifier!, challenge, problem, at) : null;
                case "could not get certificate from issuer":
                    var error = Text(root, "error");
                    return Named(identifier) && !string.IsNullOrWhiteSpace(error) ? new TlsLogEvent(TlsLogKind.Failure, identifier!, challenge, error, at) : null;
                case "will retry" or "final attempt; giving up":
                    // These lines have no identifier field: certmagic's error starts with "[name] Obtain: ...".
                    var retryError = Text(root, "error");
                    var name = Named(identifier) ? identifier : LeadingName(retryError);
                    return Named(name) && !string.IsNullOrWhiteSpace(retryError) ? new TlsLogEvent(TlsLogKind.Failure, name!, challenge, retryError, at) : null;
                default:
                    return null;
            }
        }
        catch (Exception)
        {
            return null; // a line that is not JSON, or JSON of another shape: skipped
        }
    }

    /// <summary>
    /// The reason in plain words: "DNS challenge: ..." for dns-01, "HTTP challenge: ..." for http-01 and tls-alpn-01, "ACME: ..." otherwise, then
    /// Caddy's own text without the names and URLs it repeats, every credential value in <paramref name="secrets"/> (and anything that looks like
    /// one) replaced, cut to about <see cref="MaxReason"/> characters.
    /// </summary>
    public static string Plain(string identifier, string? challengeType, string error, IEnumerable<string>? secrets = null)
    {
        var text = Hide(error, secrets);
        text = Tidy(text, identifier);
        if (text.Length == 0) text = "the certificate could not be obtained";
        var prefix = KindOf(identifier, challengeType, error) switch
        {
            "dns" => "DNS challenge: ",
            "http" => "HTTP challenge: ",
            _ => "ACME: ",
        };
        return Cut(prefix + text, MaxReason);
    }

    /// <summary>"dns", "http" or "acme" - the challenge named by the line, else what Caddy's text says.</summary>
    internal static string KindOf(string identifier, string? challengeType, string error)
    {
        switch (challengeType?.Trim().ToLowerInvariant())
        {
            case "dns-01": return "dns";
            case "http-01" or "tls-alpn-01": return "http";
        }
        if (Has(error, "dns-01") || Has(error, "_acme-challenge") || Has(error, "propagat")) return "dns";
        if (Has(error, "http-01") || Has(error, "tls-alpn-01") || Has(error, "/.well-known/acme-challenge")) return "http";
        // The CA refused the answer to a challenge without naming it: a wildcard has only the DNS challenge, another name the HTTP ones.
        if (ChallengeProblem.IsMatch(error)) return identifier.StartsWith("*.", StringComparison.Ordinal) ? "dns" : "http";
        return "acme";
    }

    private static bool Has(string text, string word) => text.Contains(word, StringComparison.OrdinalIgnoreCase);

    /// <summary>The ACME problems of a challenge (RFC 8555 section 6.7); rateLimited, badNonce, malformed and the like are no challenge's.</summary>
    private static readonly Regex ChallengeProblem = new(@"urn:ietf:params:acme:error:(unauthorized|dns|connection|incorrectResponse|tls|caa)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>A value after a name that sounds like a secret (key=..., "password": "...", Bearer ...).</summary>
    private static readonly Regex SecretAssignment = new(
        @"(?i)(api[_-]?key|api[_-]?password|apipassword|apikey|password|passwd|secret|token)(""?\s*[:=]\s*""?)([^\s""',;&()]+)",
        RegexOptions.CultureInvariant);

    private static readonly Regex Bearer = new(@"(?i)\b(bearer|basic)\s+[A-Za-z0-9._~+/=-]{8,}", RegexOptions.CultureInvariant);

    private static string Hide(string text, IEnumerable<string>? secrets)
    {
        // The longest first, so a secret that contains another one goes whole.
        foreach (var secret in (secrets ?? []).Where(s => !string.IsNullOrWhiteSpace(s) && s.Trim().Length >= 4)
                     .Select(s => s.Trim()).Distinct().OrderByDescending(s => s.Length))
            text = text.Replace(secret, SecretRedaction.Hidden, StringComparison.Ordinal);
        text = SecretAssignment.Replace(text, m => m.Groups[1].Value + m.Groups[2].Value + SecretRedaction.Hidden);
        text = Bearer.Replace(text, m => m.Groups[1].Value + " " + SecretRedaction.Hidden);
        return text;
    }

    private static readonly Regex LeadingNoise = new(
        @"^\s*(\[[^\]\s]{1,253}\]\s*|Obtain:\s*|Renew:\s*|obtaining certificate:\s*|solving challenges?:\s*|presenting for challenge:\s*|waiting for solver \S+ to be ready:\s*)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex UrlNotes = new(@"\s*\((order|ca)=[^)]*\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex Spaces = new(@"\s+", RegexOptions.CultureInvariant);

    /// <summary>Caddy's text without what the prefix and the row already say: the name in brackets, "Obtain:", the wrappers of the
    /// challenge, the URLs of the order and the CA.</summary>
    private static string Tidy(string text, string identifier)
    {
        text = Spaces.Replace(text, " ").Trim();
        text = UrlNotes.Replace(text, "");
        string before;
        do
        {
            before = text;
            text = LeadingNoise.Replace(text, "").Trim();
        } while (text != before && text.Length > 0);
        return text;
    }

    private static string Cut(string text, int max)
    {
        if (text.Length <= max) return text;
        var cut = char.IsHighSurrogate(text[max - 2]) ? max - 2 : max - 1;
        return text[..cut].TrimEnd() + "…";
    }

    private static bool Named(string? identifier) =>
        !string.IsNullOrWhiteSpace(identifier) && identifier.Length <= 253 && !identifier.Any(char.IsWhiteSpace);

    /// <summary>The name in "[name] ..." at the start of certmagic's error.</summary>
    internal static string? LeadingName(string? error)
    {
        if (string.IsNullOrEmpty(error) || error[0] != '[') return null;
        var end = error.IndexOf(']');
        return end > 1 ? error[1..end].Trim() : null;
    }

    private static string? ProblemText(JsonElement root)
    {
        if (!root.TryGetProperty("problem", out var problem) || problem.ValueKind != JsonValueKind.Object) return null;
        var detail = Text(problem, "detail");
        if (!string.IsNullOrWhiteSpace(detail)) return detail;
        var title = Text(problem, "title");
        if (!string.IsNullOrWhiteSpace(title)) return title;
        return Text(problem, "type");
    }

    private static DateTimeOffset? TimeOf(JsonElement root)
    {
        if (!root.TryGetProperty("ts", out var ts)) return null;
        if (ts.ValueKind == JsonValueKind.Number && ts.TryGetDouble(out var seconds) && seconds > 0 && seconds < 32503680000)
            return DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000));
        if (ts.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(ts.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            return parsed;
        return null;
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
