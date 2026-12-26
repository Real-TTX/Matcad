using Matcad.Config;
using Matcad.Controls;
using Matcad.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matcad.Pages.Providers;

public class IndexModel : PageModel
{
    private readonly ConfigStore _store;
    private readonly RouteProvider _routes;
    private readonly ProxyMonitor _monitor;
    private readonly CertificateFailures _failures;
    public IndexModel(ConfigStore store, RouteProvider routes, ProxyMonitor monitor, CertificateFailures failures)
    { _store = store; _routes = routes; _monitor = monitor; _failures = failures; }

    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    [BindProperty(SupportsGet = true)] public string? Sort { get; set; }
    [BindProperty(SupportsGet = true)] public string? Dir { get; set; }

    /// <summary>The search and sort of the list (rule LIST-03).</summary>
    public ToolbarModel Toolbar { get; private set; } = null!;
    public IReadOnlyList<ProviderConfig> Items { get; private set; } = [];

    /// <summary>The routes whose wildcard certificate this provider answers the DNS challenge for.</summary>
    public int RouteCount(ProviderConfig p) => _store.Routes.Count(r => r.ProviderId == p.Id);

    private ILookup<long, Certificates.IndexModel.Row> _certificates = Enumerable.Empty<Certificates.IndexModel.Row>().ToLookup(_ => 0L);
    /// <summary>The certificates Caddy gets through this provider (those of the active wildcard routes), as the certificates page has them.</summary>
    public IReadOnlyList<Certificates.IndexModel.Row> CertificatesOf(ProviderConfig p) => _certificates[p.Id].ToList();

    public void OnGet()
    {
        var routes = _routes.All();
        var providerOf = routes.Where(r => r is { Enabled: true, Wildcard: true, ProviderId: not null }).GroupBy(r => r.Host, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().ProviderId!.Value, StringComparer.OrdinalIgnoreCase);
        _certificates = Certificates.IndexModel.RowsOf(CertificatePlanner.Plan(routes, _store.Providers), _monitor.CheckOf, _failures.OfCertificate)
            .Where(c => c.Wildcard && providerOf.ContainsKey(c.Name)).ToLookup(c => providerOf[c.Name]);

        var items = _store.Providers.AsEnumerable();

        if (!string.IsNullOrWhiteSpace(Q))
            items = items.Where(p =>
                p.Name.Contains(Q, StringComparison.OrdinalIgnoreCase) ||
                ProviderTypes.DisplayName(p.Type).Contains(Q, StringComparison.OrdinalIgnoreCase));

        var sort = Sort == "type" ? "type" : "name";
        var descending = string.Equals(Dir, "desc", StringComparison.OrdinalIgnoreCase);
        items = sort switch
        {
            "type" => descending ? items.OrderByDescending(p => p.Type).ThenBy(p => p.Name) : items.OrderBy(p => p.Type).ThenBy(p => p.Name),
            _ => descending ? items.OrderByDescending(p => p.Name) : items.OrderBy(p => p.Name)
        };
        Items = items.ToList();

        Toolbar = new ToolbarModel
        {
            Id = "providers",
            Action = "/Providers",
            Label = "Providers",
            Search = Q,
            SearchPlaceholder = "Search providers",
            SearchField = true,
            Noun = "providers",
            Total = _store.Providers.Count,
            Matching = Items.Count,
            SortOptions = [new("name", "Name"), new("type", "Type")],
            DefaultSort = "name",
            Sort = sort,
            Descending = descending,
        };
    }
}
