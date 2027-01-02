namespace Yomori.Web;

internal static class WebPrivacy
{
    // Never let the runtime print unhandled exceptions containing arguments, paths or addresses.
    internal static async Task<int> RunAsync(Func<Task<int>> run)
    {
        try { return await run(); }
        catch (Exception)
        {
            Console.Error.WriteLine("web_failed");
            return 4;
        }
    }

    internal static async Task HandleAsync(HttpContext context, RequestDelegate next)
    {
        try { await next(context); }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            context.Abort();
        }
        catch (Exception error)
        {
            var status = error is BadHttpRequestException bad ? bad.StatusCode : StatusCodes.Status500InternalServerError;
            if (status >= 500) Console.Error.WriteLine("web_request_failed");
            if (context.Response.HasStarted)
            {
                context.Abort();
                return;
            }
            context.Response.Clear();
            context.Response.Headers.CacheControl = "no-store";
            context.Response.StatusCode = status;
        }
    }
}
