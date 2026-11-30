using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matcad.Pages;

/// <summary>The live log on a page of its own: the requests as they arrive (the stream <c>/logs/stream</c>, read by js/live-log.js), with more
/// room than the card of the dashboard. Every signed-in user sees it, like the dashboard.</summary>
public class LogsModel : PageModel
{
    public void OnGet()
    {
    }
}
