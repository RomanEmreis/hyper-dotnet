using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace HelloHyper.Hyper;

public static class HyperWebHostBuilderExtensions
{
    /// <summary>Replaces Kestrel with the Rust hyper-based server.</summary>
    public static IWebHostBuilder UseHyper(this IWebHostBuilder builder, Action<HyperServerOptions>? configure = null) =>
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IServer>();
            services.AddSingleton<IServer, HyperServer>();
            if (configure is not null) services.Configure(configure);
        });
}
