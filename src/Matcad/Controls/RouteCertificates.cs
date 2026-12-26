using Matcad.Config;
using Matcad.Services;
using CertificateRow = Matcad.Pages.Certificates.IndexModel.Row;

namespace Matcad.Controls;

/// <summary>Which certificate serves a route, and what the certificates page says about it (the same rows): the routes list marks a certificate
/// that needs a look, the page of the route says why. Judged against all routes, whatever a list filters.</summary>
public sealed class RouteCertificates
{
    private readonly Dictionary<string, string> _wildcardParents;
    private readonly Dictionary<string, CertificateRow> _rows = new(StringComparer.OrdinalIgnoreCase);

    public RouteCertificates(IReadOnlyList<RouteConfig> routes, IEnumerable<ProviderConfig> providers, ProxyMonitor monitor, CertificateFailures failures)
    {
        _wildcardParents = routes
            .Where(r => r.Enabled && r.Wildcard && r.Host.StartsWith("*."))
            .GroupBy(r => r.Host[2..], StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Host, StringComparer.OrdinalIgnoreCase);
        foreach (var row in Pages.Certificates.IndexModel.RowsOf(CertificatePlanner.Plan(routes, providers), monitor.CheckOf, failures.OfCertificate))
            _rows.TryAdd(row.Name, row);
    }

    private CertificatePlanner.Coverage Coverage(RouteConfig r) =>
        r.IsPassthrough ? CertificatePlanner.PassthroughCoverage : CertificatePlanner.ForHost(r.Host, _wildcardParents);

    private static bool IsPort(RouteConfig r) => r.ListenPort > 0 && string.IsNullOrWhiteSpace(r.Host);

    /// <summary>The certificate in words: the wildcard by its name.</summary>
    public string NameOf(RouteConfig r) => IsPort(r) ? "None, plain HTTP" : Coverage(r) switch
    {
        { Kind: CertificatePlanner.CertKind.Wildcard or CertificatePlanner.CertKind.Covered } wildcard => wildcard.Subject,
        { Kind: CertificatePlanner.CertKind.Passthrough } => "The upstream's",
        { Kind: CertificatePlanner.CertKind.Internal } => "Internal CA",
        _ => "Own certificate",
    };

    /// <summary>The certificate of an active route when it failed ("error") or expires soon ("warn"); null when it is fine or not checked yet, or
    /// Caddy gets none for the route.</summary>
    public CertificateRow? ProblemOf(RouteConfig r) =>
        r.Enabled && !IsPort(r) && _rows.TryGetValue(Coverage(r).Subject, out var row) && row.Tone is "error" or "warn" ? row : null;
}
