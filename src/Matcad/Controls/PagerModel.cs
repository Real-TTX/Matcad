using Microsoft.AspNetCore.Http;

namespace Matcad.Controls;

/// <summary>
/// The pager under a table (rule LIST-06, the partial <c>_Pager</c>). The page number is a query value (<c>?page=3</c>) that the page model reads with
/// <see cref="PageOf"/>: Razor Pages keeps the route value <c>page</c> for the page itself, so it is never bound as a property.
/// </summary>
public sealed class PagerModel
{
    public required int Page { get; init; }

    public required int PageSize { get; init; }

    public required int Total { get; init; }

    /// <summary>The address of a page; the search, the filters and the sort of the list are part of it.</summary>
    public required Func<int, string> Url { get; init; }

    public int Pages => PagesFor(Total, PageSize);

    public int From => Total == 0 ? 0 : (Page - 1) * PageSize + 1;

    public int To => Math.Min(Total, Page * PageSize);

    public static int PagesFor(int total, int pageSize) => Math.Max(1, (int)Math.Ceiling(total / (double)pageSize));

    /// <summary>The page asked for in the query, at least 1.</summary>
    public static int PageOf(HttpRequest request) => int.TryParse(request.Query["page"], out var p) && p > 0 ? p : 1;

    /// <summary>Adds <c>page=n</c> to the address of a list (the first page has no number).</summary>
    public static string WithPage(string listUrl, int page) =>
        page <= 1 ? listUrl : listUrl + (listUrl.Contains('?') ? "&" : "?") + "page=" + page;

    /// <summary>The page numbers to show: the first, the last and two on each side of the current one; <c>0</c> stands for a gap.</summary>
    public IReadOnlyList<int> Window()
    {
        var shown = new SortedSet<int> { 1, Pages };
        for (var p = Page - 2; p <= Page + 2; p++)
            if (p >= 1 && p <= Pages) shown.Add(p);

        var result = new List<int>();
        var last = 0;
        foreach (var p in shown)
        {
            if (last != 0 && p - last > 1) result.Add(0);
            result.Add(p);
            last = p;
        }
        return result;
    }
}
