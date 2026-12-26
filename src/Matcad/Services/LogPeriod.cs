using System.Globalization;

namespace Matcad.Services;

/// <summary>
/// The time a page of the request log covers: a period that ends now (1h, 24h, 7d, 30d, all) or, when a bar of a chart was opened, a span of its own
/// (<see cref="From"/> up to but without <see cref="To"/>, UTC unix milliseconds). A span wins over the period.
/// </summary>
public sealed record LogPeriod(string Range, long? From = null, long? To = null)
{
    public const string Default = "24h";

    /// <summary>The periods to choose from: the value of the address, the short word of the button and the long one.</summary>
    public static readonly IReadOnlyList<(string Value, string Label, string Title)> All =
    [
        ("1h", "1 h", "Last hour"), ("24h", "24 h", "Last 24 hours"), ("7d", "7 d", "Last 7 days"), ("30d", "30 d", "Last 30 days"), ("all", "All", "All stored requests"),
    ];

    /// <summary>What the address of a page says: an unknown period is everything that is stored, a span that is none is left out.</summary>
    public static LogPeriod Of(string? range, long? from, long? to)
    {
        var known = string.IsNullOrEmpty(range) ? Default : All.Any(p => p.Value == range) ? range : "all";
        return from is > 0 and var f && to is { } t && t > f && t < MaxTime ? new LogPeriod(known, f, t) : new LogPeriod(known);
    }

    // The last instant a DateTimeOffset can hold: an address may carry any number.
    private static readonly long MaxTime = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

    public bool IsSpan => From != null && To != null;

    /// <summary>Where it starts (UTC unix milliseconds); null = everything that is stored.</summary>
    public long? Start(DateTimeOffset now) => IsSpan ? From : Range switch
    {
        "1h" => now.AddHours(-1).ToUnixTimeMilliseconds(),
        "24h" => now.AddHours(-24).ToUnixTimeMilliseconds(),
        "7d" => now.AddDays(-7).ToUnixTimeMilliseconds(),
        "30d" => now.AddDays(-30).ToUnixTimeMilliseconds(),
        _ => null,
    };

    /// <summary>What the address of a page carries for it; nothing for the default period.</summary>
    public IReadOnlyList<(string Name, string Value)> Parameters
    {
        get
        {
            var list = new List<(string, string)>();
            if (Range != Default) list.Add(("range", Range));
            if (IsSpan)
            {
                list.Add(("from", From!.Value.ToString(CultureInfo.InvariantCulture)));
                list.Add(("to", To!.Value.ToString(CultureInfo.InvariantCulture)));
            }
            return list;
        }
    }

    /// <summary>The time in words: "in the last 24 hours". A span is shown with its times instead.</summary>
    public string Text => IsSpan ? "in this time" : Range switch
    {
        "1h" => "in the last hour",
        "24h" => "in the last 24 hours",
        "7d" => "in the last 7 days",
        "30d" => "in the last 30 days",
        _ => "in all stored requests",
    };
}

/// <summary>A place in a list of requests, newest first: what follows is older. In an address "1798322700542-318".</summary>
public sealed record LogCursor(long Timestamp, long Id)
{
    public static LogCursor? Parse(string? text)
    {
        var dash = text?.IndexOf('-') ?? -1;
        return dash > 0 && long.TryParse(text.AsSpan(0, dash), NumberStyles.None, CultureInfo.InvariantCulture, out var at)
            && long.TryParse(text.AsSpan(dash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? new LogCursor(at, id) : null;
    }

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Timestamp}-{Id}");
}
