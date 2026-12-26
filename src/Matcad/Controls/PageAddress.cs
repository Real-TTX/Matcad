using System.Net;
using System.Web;

namespace Matcad.Controls;

/// <summary>The address of a page with its tools in effect: nothing for an empty one.</summary>
public static class PageAddress
{
    public static string Of(string path, IEnumerable<(string Name, string? Value)> tools)
    {
        var query = string.Join("&", tools.Where(t => !string.IsNullOrWhiteSpace(t.Value)).Select(t => $"{t.Name}={HttpUtility.UrlEncode(t.Value)}"));
        return query.Length == 0 ? path : path + "?" + query;
    }

    /// <summary>The address when the text of a search is one (a whole IPv4 or an IPv6 address; "1.2" is a part of a path), else null.</summary>
    public static string? ClientIn(string? search)
    {
        var text = search?.Trim() ?? "";
        return (text.Count(c => c == '.') == 3 || text.Contains(':')) && !text.Contains('/') && !text.Contains('[')
            && IPAddress.TryParse(text, out var address) ? address.ToString() : null;
    }
}
