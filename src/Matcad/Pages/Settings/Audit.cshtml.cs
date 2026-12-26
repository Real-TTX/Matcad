using Matcad.Controls;
using Matcad.Data;
using Matcad.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matcad.Pages.Settings;

/// <summary>Who changed what: routes, providers, authentications, settings, users, restores (admins only, like the whole folder).
/// Newest first, a page at a time (<c>?page=n</c>, rule LIST-06); the search and the filter narrow them down.</summary>
public class AuditModel : PageModel
{
    /// <summary>The entries on one page.</summary>
    public const int PageSize = 50;

    private readonly AuditLog _audit;
    private readonly AuditSubjects _subjects;
    public AuditModel(AuditLog audit, AuditSubjects subjects) { _audit = audit; _subjects = subjects; }

    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    [BindProperty(SupportsGet = true)] public string? Kind { get; set; }
    /// <summary>The name of one object: the page of a route or a login leads to its own changes only.</summary>
    [BindProperty(SupportsGet = true)] public string? Subject { get; set; }

    public IReadOnlyList<AuditEntry> Entries { get; private set; } = [];
    /// <summary>The subject of each entry, split into the name of the object (with the way to it while it exists) and the rest.</summary>
    public IReadOnlyDictionary<long, AuditSubject> Subjects { get; private set; } = new Dictionary<long, AuditSubject>();
    public int Total { get; private set; }
    public ToolbarModel Toolbar { get; private set; } = null!;
    public PagerModel Pager { get; private set; } = null!;

    public async Task OnGetAsync()
    {
        // The number is read from the query: the route value "page" is the page itself.
        var number = PagerModel.PageOf(Request);
        var page = await _audit.ListAsync(Q, Kind, (number - 1) * PageSize, PageSize, HttpContext.RequestAborted, Subject);
        // A page past the end (the log got shorter, an old link) shows the last one.
        var last = PagerModel.PagesFor(page.Total, PageSize);
        if (number > last)
        {
            number = last;
            page = await _audit.ListAsync(Q, Kind, (number - 1) * PageSize, PageSize, HttpContext.RequestAborted, Subject);
        }

        Entries = page.Entries;
        Subjects = await _subjects.OfAsync(page.Entries, HttpContext.RequestAborted);
        Total = page.Total;
        Toolbar = new ToolbarModel
        {
            Id = "audit",
            Action = "/Settings/Audit",
            Label = "Audit log",
            Search = Q,
            SearchPlaceholder = "Name, change or user",
            SearchField = true,
            Noun = "entries",
            Total = page.Total,
            Matching = page.Total,
            Filters = [new FilterField("kind", "Kind", page.Kinds.Select(k => new FilterOption(k, k)).ToList(), string.IsNullOrEmpty(Kind) ? null : Kind),
                .. string.IsNullOrWhiteSpace(Subject) ? (FilterField[])[] : [new FilterField("subject", "Name", [new FilterOption(Subject, Subject)], Subject)]],
        };
        var list = Toolbar.UrlWithout("");
        Pager = new PagerModel { Page = number, PageSize = PageSize, Total = page.Total, Url = p => PagerModel.WithPage(list, p) };
    }
}
