using System.Diagnostics;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Matcad.Pages;

/// <summary>What a request that failed gets, whatever its method: the page runs in place of the one that failed (Program.cs, UseExceptionHandler).</summary>
[ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
[IgnoreAntiforgeryToken]
public class ErrorModel : PageModel
{
    public string RequestId => Activity.Current?.Id ?? HttpContext.TraceIdentifier;

    /// <summary>The page that failed, to open it again; null when /Error was opened by itself. A form is not sent again, its page is opened
    /// (without the handler). "//" at the start would be the address of another server.</summary>
    public string? RetryUrl
    {
        get
        {
            var path = HttpContext.Features.Get<IExceptionHandlerPathFeature>()?.Path;
            if (string.IsNullOrEmpty(path) || path.StartsWith("//", StringComparison.Ordinal) || path.StartsWith("/\\", StringComparison.Ordinal)) return null;
            var query = new QueryBuilder(Request.Query.Where(q => !q.Key.Equals("handler", StringComparison.OrdinalIgnoreCase)));
            return new PathString(path).ToUriComponent() + query.ToQueryString();
        }
    }
}
