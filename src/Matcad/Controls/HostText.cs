using Microsoft.AspNetCore.Html;

namespace Matcad.Controls;

/// <summary>Host names in a narrow table cell.</summary>
public static class HostText
{
    /// <summary>
    /// The name, encoded, with a break opportunity after every dot (<c>&lt;wbr&gt;</c>): a cell that is too narrow wraps it between its labels
    /// (<c>cloud.example.</c> / <c>com</c>), never inside one (<c>cloud.example.c</c> / <c>om</c>, what <c>overflow-wrap: anywhere</c> does), and the
    /// longest label is the narrowest the column gets. Use it without <c>mat-text-break</c>.
    /// </summary>
    public static IHtmlContent Breakable(string? host) =>
        new HtmlString(string.Join(".<wbr>", (host ?? "").Split('.').Select(Ui.Encode)));
}
