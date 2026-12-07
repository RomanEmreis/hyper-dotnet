using HelloHyper;
using HelloHyper.Hyper;
using Microsoft.AspNetCore.Hosting.Server;

var builder = WebApplication.CreateBuilder(args);

// Source-generated JSON metadata: required for Native AOT, used by both builds.
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.TypeInfoResolverChain.Insert(0, AppJsonContext.Default));

// `dotnet run -- --server=kestrel` to compare with the stock server.
var useHyper = !string.Equals(builder.Configuration["server"], "kestrel", StringComparison.OrdinalIgnoreCase);

// Kestrel's inline mode for comparison: `--kestrel-inline=true` runs the application on the socket I/O threads
// (also set DOTNET_SYSTEM_NET_SOCKETS_INLINE_COMPLETIONS=1); `--kestrel-ioqueues=N` sets the I/O queue count.
if (!useHyper)
{
    var kestrelInline = builder.Configuration.GetValue<bool>("kestrel-inline");
    var ioQueues = builder.Configuration.GetValue<int?>("kestrel-ioqueues");
    if (kestrelInline || ioQueues is not null)
    {
        builder.WebHost.UseSockets(o =>
        {
            o.UnsafePreferInlineScheduling = kestrelInline;
            if (ioQueues is { } n) o.IOQueueCount = n;
        });
    }
}
if (useHyper)
{
    // `--hyper-dispatch=adaptive|inline|threadpool` (default: adaptive; `--hyper-inline=true` = inline).
    if (!Enum.TryParse<HyperDispatchMode>(builder.Configuration["hyper-dispatch"], ignoreCase: true, out var dispatch))
        dispatch = builder.Configuration.GetValue<bool>("hyper-inline") ? HyperDispatchMode.Inline : HyperDispatchMode.Adaptive;
    // `--hyper-diag=raw|context`: benchmark-only short circuits (see HyperDiagnosticMode).
    Enum.TryParse<HyperDiagnosticMode>(builder.Configuration["hyper-diag"], ignoreCase: true, out var diag);
    // HTTPS: the same certificate settings as Kestrel (Kestrel:Certificates:Default:Path / KeyPath, PEM).
    var certPath = builder.Configuration["Kestrel:Certificates:Default:Path"];
    var keyPath = builder.Configuration["Kestrel:Certificates:Default:KeyPath"];
    builder.WebHost.UseHyper(o =>
    {
        (o.DispatchMode, o.DiagnosticMode) = (dispatch, diag);
        (o.CertificatePath, o.CertificateKeyPath) = (certPath, keyPath);
    });
}

var app = builder.Build();

// After routing (WebApplication adds UseRouting before user middleware): requests for endpoints that
// adaptive dispatch demoted leave the hyper thread before the endpoint runs. No-op on Kestrel.
if (useHyper && app.Configuration.GetValue("hyper-dispatch-middleware", defaultValue: true))
    app.UseHyperDispatch();

// `--kestrel-adaptive=true` (with --kestrel-inline): the same adaptive protection for Kestrel's inline mode,
// as a server-agnostic middleware after routing.
if (!useHyper && app.Configuration.GetValue<bool>("kestrel-adaptive"))
    app.UseAdaptiveInlineDispatch();

if (app.Configuration.GetValue<bool>("stats"))
    app.MapStats();

// `--short-circuit=true` (benchmarks): answer from the first middleware, skipping the
// endpoint/minimal API part, to split hosting cost from endpoint cost per server.
if (app.Configuration.GetValue<bool>("short-circuit"))
{
    var hello = "Hello, World!"u8.ToArray();
    app.Use(async (HttpContext ctx, RequestDelegate next) =>
    {
        if (ctx.Request.Path != "/plaintext")
        {
            await next(ctx);
            return;
        }
        ctx.Response.ContentType = "text/plain; charset=utf-8";
        ctx.Response.ContentLength = hello.Length;
        await ctx.Response.BodyWriter.WriteAsync(hello);
    });
}

app.MapGet("/", (IServer server) => $"Hello World from ASP.NET Core on {server.GetType().Name}!");

// Same workload as TechEmpower plaintext / volga-benchmark.
app.MapGet("/plaintext", () => Results.Text("Hello, World!"));

app.MapGet("/hello/{name}", (string name, HttpContext ctx) => Results.Ok(new HelloResponse(
    Message: $"Hello, {name}!",
    Remote: ctx.Connection.RemoteIpAddress?.ToString(),
    Protocol: ctx.Request.Protocol,
    Query: ctx.Request.QueryString.Value)));

app.MapPost("/greet", (GreetRequest req) => Results.Ok(new GreetResponse($"Hi, {req.Name}!")));

app.MapGet("/boom", string () => throw new InvalidOperationException("boom"));

// Synchronously blocking endpoint, to exercise dispatch modes (do not do this in real code).
// The optional tag makes every path unique (e.g. /block/20/x123) like slugs in real routes.
app.MapGet("/block/{ms:int}/{tag?}", (int ms) =>
{
    Thread.Sleep(Math.Clamp(ms, 0, 1000));
    return Results.Text("blocked");
});

app.Run();
