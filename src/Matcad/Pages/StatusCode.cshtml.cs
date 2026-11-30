using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matcad.Pages;

/// <summary>Explains an error status (404, 403, ...) with a page of the app; the status of the original request stays.</summary>
[IgnoreAntiforgeryToken]
public class StatusCodeModel : PageModel
{
    public string Title { get; private set; } = "Something went wrong";
    public string Message { get; private set; } = "The request could not be processed.";

    /// <summary>The status code, shown beside the title (null when the page is opened without one).</summary>
    public int? Code { get; private set; }

    /// <summary>The icon that goes with the status.</summary>
    public string Icon { get; private set; } = "alert";

    public void OnGet(int? code)
    {
        Code = code;
        (Title, Message, Icon) = code switch
        {
            404 => ("Not found", "This page does not exist, or the link no longer works.", "compass"),
            403 => ("Access denied", "You do not have the permissions to open this page.", "lock"),
            400 => ("Bad request", "The request was not understood.", "alert"),
            _ => ("Something went wrong", "The request could not be processed.", "alert")
        };
    }
}
