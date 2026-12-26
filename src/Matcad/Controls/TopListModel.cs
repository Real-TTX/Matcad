namespace Matcad.Controls;

/// <summary>One of the lists of the statistics that say where the requests come from or go to (the partial <c>_TopList</c>): each entry on one line,
/// with its number and its share of all requests, and a link that filters by it.</summary>
public sealed record TopListModel(string Id, string Icon, string Title, string Column, IReadOnlyList<TopListRow> Rows, bool Mono = false, bool GeoCredit = false, bool Averages = false, string Counted = "Requests")
{
    /// <summary>What a phone shows before "Show all".</summary>
    public const int Few = 5;
}

/// <param name="Text">What is counted; empty shows as "Unknown".</param>
/// <param name="Href">The page filtered by it; null when there is no such filter.</param>
/// <param name="Note">A short addition in grey (the code of a country).</param>
public sealed record TopListRow(string Text, string? Href, string Requests, double Share, string? Note = null)
{
    /// <summary>How long a request took on average ("84 ms"); shown while the list has the column (<see cref="TopListModel.Averages"/>).</summary>
    public string? Average { get; init; }
}
