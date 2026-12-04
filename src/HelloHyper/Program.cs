using HelloHyper;
using HelloHyper.Hyper;
using Microsoft.AspNetCore.Hosting.Server;

var builder = WebApplication.CreateBuilder(args);

// `dotnet run -- --server=kestrel` to compare with the stock server,
// `--hyper-inline=true` to run the pipeline directly on hyper threads.
if (!string.Equals(builder.Configuration["server"], "kestrel", StringComparison.OrdinalIgnoreCase))
{
    var inline = builder.Configuration.GetValue<bool>("hyper-inline");
    // `--hyper-diag=raw|context`: benchmark-only short circuits (see HyperDiagnosticMode).
    Enum.TryParse<HyperDiagnosticMode>(builder.Configuration["hyper-diag"], ignoreCase: true, out var diag);
    builder.WebHost.UseHyper(o => (o.InlineDispatch, o.DiagnosticMode) = (inline, diag));
}

var app = builder.Build();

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

app.MapGet("/hello/{name}", (string name, HttpContext ctx) => Results.Ok(new
{
    message = $"Hello, {name}!",
    remote = ctx.Connection.RemoteIpAddress?.ToString(),
    protocol = ctx.Request.Protocol,
    query = ctx.Request.QueryString.Value,
}));

app.MapPost("/greet", (GreetRequest req) => Results.Ok(new { greeting = $"Hi, {req.Name}!" }));

app.MapGet("/boom", string () => throw new InvalidOperationException("boom"));

app.Run();

record GreetRequest(string Name);
