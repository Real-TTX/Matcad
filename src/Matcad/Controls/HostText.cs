using Microsoft.AspNetCore.Html;

namespace Matcad.Controls;

/// <summary>Host names and addresses in a narrow table cell.</summary>
public static class HostText
{
    /// <summary>
    /// The name, encoded, with a break opportunity after every dot (<c>&lt;wbr&gt;</c>): a cell that is too narrow wraps it between its labels
    /// (<c>cloud.example.</c> / <c>com</c>), never inside one (<c>cloud.example.c</c> / <c>om</c>, what <c>overflow-wrap: anywhere</c> does), and the
    /// longest label is the narrowest the column gets. Use it without <c>mat-text-break</c>.
    /// </summary>
    public static IHtmlContent Breakable(string? host) =>
        new HtmlString(string.Join(".<wbr>", (host ?? "").Split('.').Select(Ui.Encode)));

    /// <summary>
    /// An address (a target, a redirect), encoded, with a break opportunity after its dots and slashes: <c>http://</c>, <c>nas.</c>, <c>example.</c>,
    /// <c>org:8123</c>. A port stays with its name, and nothing breaks inside <c>//</c>.
    /// </summary>
    public static IHtmlContent BreakableUrl(string? url)
    {
        var text = url ?? "";
        var html = new System.Text.StringBuilder();
        var start = 0;
        for (var i = 0; i < text.Length - 1; i++)
        {
            if (!IsSeparator(text[i]) || IsSeparator(text[i + 1])) continue;
            html.Append(Ui.Encode(text[start..(i + 1)])).Append("<wbr>");
            start = i + 1;
        }
        return new HtmlString(html.Append(Ui.Encode(text[start..])).ToString());
    }

    private static bool IsSeparator(char c) => c is '.' or '/';
}
