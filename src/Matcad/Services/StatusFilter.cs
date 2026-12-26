using System.Globalization;
using Matcad.Data;
using Microsoft.AspNetCore.WebUtilities;

namespace Matcad.Services;

/// <summary>
/// The status filter of the statistics: classes ("4" = 4xx), exact codes ("404") and "blocked" (refused by a rule of Matcad), comma separated.
/// A class or a code never includes the refused requests: they are counted on their own.
/// </summary>
public sealed record StatusFilter(IReadOnlyList<int> Classes, IReadOnlyList<int> Codes, bool Blocked)
{
    public const string BlockedValue = "blocked";

    /// <summary>What of <paramref name="text"/> is a status; anything else is left out, so the page never names a filter that does nothing.</summary>
    public static StatusFilter Parse(string? text)
    {
        var classes = new SortedSet<int>();
        var codes = new SortedSet<int>();
        var blocked = false;
        foreach (var part in (text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(20))
        {
            if (part.Equals(BlockedValue, StringComparison.OrdinalIgnoreCase)) blocked = true;
            else if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) continue;
            else if (n is >= 1 and <= 5) classes.Add(n);
            else if (n is >= 100 and <= 599) codes.Add(n);
        }
        return new StatusFilter(classes.ToList(), codes.ToList(), blocked);
    }

    /// <summary>It asks for 4xx or 403, but not for the refused requests: those were answered with 403 and are counted on their own.</summary>
    public bool HidesRefusals => !Blocked && (Classes.Contains(4) || Codes.Contains(403));

    public bool IsEmpty => Classes.Count == 0 && Codes.Count == 0 && !Blocked;

    /// <summary>The filter as an address carries it: "4,5", "502,504", "blocked"; empty without any.</summary>
    public override string ToString() =>
        string.Join(",", Classes.Concat(Codes).Select(n => n.ToString(CultureInfo.InvariantCulture)).Concat(Blocked ? [BlockedValue] : []));

    /// <summary>The filter in words: "4xx, 5xx", "404 Not found", "Blocked".</summary>
    public string Label => string.Join(", ", Classes.Select(c => $"{c}xx")
        .Concat(Codes.Select(c => Classes.Count + Codes.Count == 1 && WordsOf(c) is { } words ? $"{c} {words}" : c.ToString(CultureInfo.InvariantCulture)))
        .Concat(Blocked ? ["Blocked"] : []));

    public IQueryable<RequestLog> Apply(IQueryable<RequestLog> q)
    {
        if (IsEmpty) return q;
        var (classes, codes, blocked) = (Classes.ToList(), Codes.ToList(), Blocked);
        if (classes.Count + codes.Count == 0) return q.Where(r => r.Refusal != null);
        // One class is a range the index on (Timestamp, Status) can use.
        if (codes.Count == 0 && classes.Count == 1 && !blocked)
        {
            var from = classes[0] * 100;
            return q.Where(r => r.Status >= from && r.Status < from + 100 && r.Refusal == null);
        }
        return q.Where(r => r.Refusal == null ? classes.Contains(r.Status / 100) || codes.Contains(r.Status) : blocked);
    }

    /// <summary>The name of a code: "Not found"; null for one without.</summary>
    public static string? WordsOf(int status)
    {
        var name = ReasonPhrases.GetReasonPhrase(status);
        return name.Length > 2 ? name[0] + name[1..].ToLowerInvariant() : name.Length > 0 ? name : null; // "OK" stays as it is
    }
}
