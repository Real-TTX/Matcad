using System.Text.RegularExpressions;

namespace Matcad.Controls;

/// <summary>
/// Why a certificate failed, in one sentence that says what to do. The stored reason (<see cref="Matcad.Services.TlsLog.Plain"/>, or the word of the
/// TLS check) keeps Caddy's own text and stays what the API and the platform answer; this is for the eyes only. The sentences name no certificate
/// authority: it can be Let's Encrypt, its staging or ZeroSSL.
/// </summary>
public static partial class CertificateText
{
    /// <summary>The sentence for a stored reason. A text nobody knows stays Caddy's own, without the parts in front of it.</summary>
    /// <param name="dnsChallenge">The certificate is a wildcard: it can only be proven through the DNS provider.</param>
    public static string Short(string storedReason, bool dnsChallenge)
    {
        var text = storedReason.Trim();
        if (CheckWords.TryGetValue(text, out var seen)) return seen;

        // The config was loaded anew while Caddy was at it ("Try again", a changed route): it starts over by itself.
        if (Has(text, "context canceled")) return "The last try was interrupted. Caddy tries again.";
        if (Has(text, "rejectedIdentifier")) return "The certificate authority does not issue certificates for this name.";
        // The ACME e-mail address of the settings or of the wildcard's route.
        if (Has(text, "invalidContact") || Has(text, "unsupportedContact")) return "The certificate authority does not accept the ACME e-mail address.";
        if (IsRateLimit(text)) return "Too many attempts. Caddy tries again later.";
        if (CaaWord().IsMatch(text)) return "A CAA record forbids it.";

        var dns = text.StartsWith("DNS challenge:", StringComparison.OrdinalIgnoreCase);
        var http = text.StartsWith("HTTP challenge:", StringComparison.OrdinalIgnoreCase);
        var refused = ChallengeProblem().IsMatch(text);
        if (dns || (dnsChallenge && !http && (refused || Has(text, "propagat"))))
            return "The DNS record could not be set or found. Check the DNS provider.";
        if (http || refused) return "The host cannot be reached from the internet on port 80.";
        // No challenge was tried: Caddy did not get as far as the authority.
        if (Unreachable().IsMatch(text)) return "Caddy cannot reach the certificate authority.";

        var last = text.LastIndexOf("::", StringComparison.Ordinal);
        if (last >= 0 && text[(last + 2)..].Trim() is { Length: > 0 } rest) return rest;
        return text.StartsWith("ACME:", StringComparison.OrdinalIgnoreCase) ? text["ACME:".Length..].Trim() : text;
    }

    /// <summary>The authority wants no more tries for now: another one only makes it longer.</summary>
    public static bool IsRateLimit(string? storedReason) => storedReason != null && Has(storedReason, "rateLimited");

    /// <summary>What the TLS check of the monitor answers (<c>ProxyMonitor</c>).</summary>
    private static readonly Dictionary<string, string> CheckWords = new(StringComparer.Ordinal)
    {
        ["No answer"] = "Caddy did not answer the check.",
        ["No TLS answer"] = "Caddy does not answer HTTPS for this name.",
        ["No certificate"] = "Caddy has no certificate for this name yet.",
        ["Expired"] = "The certificate has expired.",
        ["Wrong name"] = "Caddy shows a certificate for another name.",
        ["Not trusted"] = "Browsers do not trust this certificate.",
    };

    private static bool Has(string text, string word) => text.Contains(word, StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"\bcaa\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CaaWord();

    /// <summary>The ACME problems of a challenge (RFC 8555 section 6.7).</summary>
    [GeneratedRegex(@"acme:error:(unauthorized|dns|connection|incorrectResponse|tls)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ChallengeProblem();

    [GeneratedRegex(@"dial tcp|no such host|server misbehaving|i/o timeout|connection refused", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Unreachable();
}
