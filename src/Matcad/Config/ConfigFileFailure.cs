using Microsoft.AspNetCore.Mvc.ViewFeatures;

namespace Matcad.Config;

/// <summary>
/// A config file that could not be read (<see cref="ConfigStore"/>): its name, the copy that was kept of it (the file name, null when the copy failed)
/// and the message for a person. The store then has nothing of it in memory, so writing it would destroy what is on disk.
/// </summary>
public sealed record ConfigFileFailure(string File, string? Copy, string Message);

/// <summary>A change to a config file that could not be read was refused (nothing was written).</summary>
public sealed class ConfigFileFailedException(ConfigFileFailure failure) : InvalidOperationException(failure.Message)
{
    public ConfigFileFailure Failure { get; } = failure;
}

/// <summary>
/// Turns a refused change (<see cref="ConfigFileFailedException"/>) into a clear answer instead of an error page: the APIs answer 409 with
/// <c>{"error": ...}</c> (not 503: under <c>/api/v1</c> that has always meant "no API key configured", and clients such as the MatCMS Cloud read it so),
/// a form goes back to its page with the reason at the top, anything else gets a 503 with the reason.
/// </summary>
public sealed class ConfigFailureMiddleware(RequestDelegate next, ILogger<ConfigFailureMiddleware> log)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (ConfigFileFailedException ex) when (!context.Response.HasStarted)
        {
            log.LogWarning("A change was refused: {Reason}", ex.Message);
            if (context.Request.Path.StartsWithSegments("/api"))
            {
                context.Response.StatusCode = StatusCodes.Status409Conflict;
                await context.Response.WriteAsJsonAsync(new { error = ex.Message });
                return;
            }
            if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
            {
                var tempData = context.RequestServices.GetRequiredService<ITempDataDictionaryFactory>().GetTempData(context);
                tempData["FlashError"] = ex.Message;
                tempData.Save();
                // Back to the page itself (GET), without the handler of the form.
                var query = QueryString.Create(context.Request.Query.Where(q => !q.Key.Equals("handler", StringComparison.OrdinalIgnoreCase)));
                context.Response.Redirect(context.Request.PathBase + context.Request.Path + query);
                return;
            }
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync(ex.Message);
        }
    }
}
