using System.Net;

namespace Matcad.Config;

/// <summary>
/// The contact address of the ACME account. An authority refuses the whole account for an address it does not like (Let's Encrypt: "forbidden
/// domain", no public name), and without an account there is no certificate at all. So only an address that can pass goes into the config; without
/// one Caddy registers without a contact, which always works.
/// </summary>
public static class AcmeAddress
{
    public const string Refused = "Certificate authorities refuse this address. Use a real one like name@your-domain.com, or leave it empty.";

    // Names that are examples or never public: no mail can reach them.
    private static readonly string[] NotPublic =
    [
        "example.com", "example.net", "example.org", "example", "test", "invalid", "localhost", "local", "lan", "home", "internal", "intranet", "corp", "home.arpa",
    ];

    /// <summary>The address as the config takes it, or null when there is none or an authority would refuse it.</summary>
    public static string? Usable(string? address)
    {
        var email = address?.Trim() ?? "";
        var at = email.IndexOf('@');
        if (at <= 0 || at != email.LastIndexOf('@') || email.Length > 254) return null;
        if (email.Any(c => c is <= ' ' or > '~' or '?' or '#' or '{' or '}' or ',' or ';' or '<' or '>' or '"')) return null;
        var domain = email[(at + 1)..].ToLowerInvariant();
        if (!domain.Contains('.') || domain.Contains('_') || !RouteEditor.IsHostName(domain) || IPAddress.TryParse(domain, out _)) return null;
        return NotPublic.Any(n => domain == n || domain.EndsWith("." + n, StringComparison.Ordinal)) ? null : email;
    }

    /// <summary>Whether a form may store the address: none, one that can pass, or the one that is stored already (it is left out of the config then).</summary>
    public static bool MayStore(string? address, string? stored) =>
        string.IsNullOrWhiteSpace(address) || Usable(address) != null || address.Trim() == (stored ?? "").Trim();
}
