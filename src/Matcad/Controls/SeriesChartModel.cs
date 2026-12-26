using System.Globalization;
using Matcad.Services;

namespace Matcad.Controls;

/// <summary>
/// Requests over time (the partial <c>_SeriesChart</c>): a bar per minute, hour or day that opens its own span, and the same numbers as a table.
/// <see cref="Blocked"/>: every request in it was refused (the page "Blocked"), so there is one kind of bar only.
/// </summary>
public sealed record SeriesChartModel(string Title, IReadOnlyList<TrafficBucket> Series, string Unit, long Total, Func<long, long, string> UrlOf, bool Blocked = false)
{
    /// <summary>The start of the chosen time (UTC unix milliseconds): the first bar counts from there, so it opens from there too.</summary>
    public long? From { get; init; }

    public bool ByDay => Unit == "day";
    /// <summary>How a time of the series is written: hours and minutes in the browser's zone, a day as the UTC day it is (<see cref="Ui.LocalTime"/>).</summary>
    public string AxisKind => ByDay ? "day" : "clock";
    public string LongKind => ByDay ? "day" : Unit == "minute" ? "clock" : "datetime";
    public string Noun => Blocked ? "blocked" : "requests";

    public TrafficBucket? Peak => Series.Where(b => b.Count > 0).MaxBy(b => b.Count);
    public int Highest => Math.Max(1, Series.Count == 0 ? 0 : Series.Max(b => b.Count));
    public string PeakWord => Unit switch { "minute" => "Busiest minute", "day" => "Busiest day", _ => "Busiest hour" };

    /// <summary>The page for the span of one bar; null when it is the whole chart already.</summary>
    public string? Href(TrafficBucket bucket)
    {
        if (Series.Count < 2 || bucket.Count == 0) return null;
        var from = new DateTimeOffset(DateTime.SpecifyKind(bucket.At, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        return UrlOf(Math.Max(from, From ?? from), from + (Unit switch { "minute" => 60_000L, "hour" => 3_600_000L, _ => 86_400_000L }));
    }

    public string Tip(TrafficBucket b)
    {
        if (Blocked) return $"{N(b.Count)} blocked";
        var parts = new List<string> { $"{N(b.Count)} {(b.Count == 1 ? "request" : "requests")}" };
        if (b.Refused > 0) parts.Add($"{N(b.Refused)} blocked");
        if (b.Errors > 0) parts.Add($"{N(b.Errors)} {(b.Errors == 1 ? "error" : "errors")}");
        return string.Join(", ", parts);
    }

    public static string N(long value) => value.ToString("N0", CultureInfo.InvariantCulture);
}
