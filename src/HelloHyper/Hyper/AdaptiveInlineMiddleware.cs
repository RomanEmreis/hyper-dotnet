using System.Diagnostics;
using System.Runtime;

namespace HelloHyper.Hyper;

/// <summary>
/// Server-agnostic adaptive dispatch for servers that run the application inline on their I/O
/// threads (e.g. Kestrel with <c>UnsafePreferInlineScheduling</c>). Placed after routing, it measures
/// how long each endpoint's synchronous part holds a non-thread-pool thread and moves demoted
/// endpoints to the thread pool before they run. Requests already on the thread pool pass through.
/// </summary>
/// <remarks>
/// On hyper, use <see cref="HyperDispatchMiddleware.UseHyperDispatch"/> instead: the server measures the
/// whole synchronous part itself and can also decide before routing.
/// </remarks>
public static class AdaptiveInlineMiddleware
{
    public static IApplicationBuilder UseAdaptiveInlineDispatch(
        this IApplicationBuilder app, TimeSpan? threshold = null, TimeSpan? maxDemotion = null)
    {
        var logger = app.ApplicationServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(AdaptiveInlineMiddleware));
        var adaptive = new AdaptiveDispatch(threshold ?? TimeSpan.FromMilliseconds(0.5), maxDemotion ?? TimeSpan.FromSeconds(30), logger);

        return app.Use((context, next) =>
        {
            // Only inline execution on I/O threads needs protection.
            if (Thread.CurrentThread.IsThreadPoolThread || context.GetEndpoint() is not { } endpoint)
                return next(context);

            if (adaptive.IsDemoted(endpoint))
                return ContinueOnThreadPoolAsync(context, next);

            var start = Stopwatch.GetTimestamp();
            var gcBefore = GC.CollectionCount(0);
            var jitBefore = JitInfo.GetCompilationTime(currentThread: true);
            var task = next(context); // the synchronous part runs here
            var end = Stopwatch.GetTimestamp();
            if (GC.CollectionCount(0) == gcBefore)
                adaptive.RecordEndpoint(endpoint, end - start, JitInfo.GetCompilationTime(currentThread: true) - jitBefore, end, context.Request);
            return task;
        });
    }

    private static async Task ContinueOnThreadPoolAsync(HttpContext context, RequestDelegate next)
    {
        // No SynchronizationContext on I/O threads: the continuation is queued to the thread pool.
        await Task.Yield();
        await next(context);
    }
}
