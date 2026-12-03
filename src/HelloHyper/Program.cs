using HelloHyper;
using HelloHyper.Hyper;
using Microsoft.AspNetCore.Hosting.Server;

var builder = WebApplication.CreateBuilder(args);

// `dotnet run -- --server=kestrel` to compare with the stock server,
// `--hyper-inline=true` to run the pipeline directly on hyper threads.
if (!string.Equals(builder.Configuration["server"], "kestrel", StringComparison.OrdinalIgnoreCase))
{
    var inline = builder.Configuration.GetValue<bool>("hyper-inline");
    builder.WebHost.UseHyper(o => o.InlineDispatch = inline);
}

var app = builder.Build();

if (app.Configuration.GetValue<bool>("stats"))
    app.MapStats();

app.MapGet("/", (IServer server) => $"Hello World from ASP.NET Core on {server.GetType().Name}!");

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
