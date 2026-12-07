using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime;
using System.Net;
using Microsoft.Extensions.Options;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;

namespace HelloHyper.Hyper;

/// <summary>ASP.NET Core <see cref="IServer"/> backed by Rust hyper via FFI.</summary>
public sealed class HyperServer : IServer
{
    private const string DefaultAddress = "http://localhost:5000";
    private const uint GracefulTimeoutMs = 5000;

    private readonly ILogger<HyperServer> _logger;
    private readonly AddressesFeature _addresses = new();
    private readonly List<nint> _servers = [];
    private readonly Lock _lock = new();
    private GCHandle _dispatcherHandle;

    private readonly HyperServerOptions _options;

    public HyperServer(ILogger<HyperServer> logger, IOptions<HyperServerOptions> options)
    {
        _logger = logger;
        _options = options.Value;
        Features.Set<IServerAddressesFeature>(_addresses);
    }

    public IFeatureCollection Features { get; } = new FeatureCollection();

    public unsafe Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken cancellationToken)
        where TContext : notnull
    {
        lock (_lock)
        {
            Native.VerifyAbi();
            var dispatcher = new RequestDispatcher<TContext>(application, _logger, _options);
            _dispatcherHandle = GCHandle.Alloc(dispatcher);

            var requested = _addresses.Addresses.Count > 0 ? _addresses.Addresses.ToArray() : [DefaultAddress];
            _addresses.Addresses.Clear();

            try
            {
                foreach (var address in requested)
                {
                    var (endPoint, displayHost, https) = ParseAddress(address);
                    var bytes = Encoding.UTF8.GetBytes(endPoint.ToString());
                    var (certPem, keyPem) = https ? LoadCertificatePem(address) : ([], []);

                    nint server;
                    int rc;
                    fixed (byte* p = bytes)
                    fixed (byte* cert = certPem)
                    fixed (byte* key = keyPem)
                    {
                        var options = new HsOptions
                        {
                            TlsCertPem = new HsStr { Ptr = cert, Len = (nuint)certPem.Length },
                            TlsKeyPem = new HsStr { Ptr = key, Len = (nuint)keyPem.Length },
                        };
                        rc = Native.hs_start_ex(p, (nuint)bytes.Length, &options, Native.OnRequestPtr,
                            GCHandle.ToIntPtr(_dispatcherHandle), &server);
                    }
                    if (rc != 0)
                        throw new IOException($"hyper failed to start '{address}' ({endPoint}), error code {rc}" +
                            (rc == -6 ? " (invalid TLS certificate or key)." : "."));

                    _servers.Add(server);
                    var port = Native.hs_local_port(server);
                    _addresses.Addresses.Add($"{(https ? "https" : "http")}://{displayHost}:{port}");
                    _logger.LogInformation("hyper is listening on {EndPoint}", new IPEndPoint(endPoint.Address, port));
                }
            }
            catch
            {
                StopCore();
                throw;
            }
        }
        return Task.CompletedTask;
    }

    // hs_stop blocks while draining connections, so run it off the caller's thread.
    public Task StopAsync(CancellationToken cancellationToken) => Task.Run(StopCore, CancellationToken.None);

    public void Dispose() => StopCore();

    private void StopCore()
    {
        lock (_lock)
        {
            foreach (var server in _servers)
                Native.hs_stop(server, GracefulTimeoutMs);
            _servers.Clear();

            // Safe: after hs_stop returns hyper never calls back with this handle.
            if (_dispatcherHandle.IsAllocated)
                _dispatcherHandle.Free();
        }
    }

    /// <summary>Certificate chain and private key as PEM (for rustls) from the configured certificate.</summary>
    private (byte[] Cert, byte[] Key) LoadCertificatePem(string address)
    {
        if (_options.CertificatePath is { } certPath)
        {
            var keyPath = _options.CertificateKeyPath
                ?? throw new InvalidOperationException("HyperServerOptions.CertificateKeyPath is required with CertificatePath.");
            return (File.ReadAllBytes(certPath), File.ReadAllBytes(keyPath));
        }
        if (_options.ServerCertificate is { } certificate)
        {
            AsymmetricAlgorithm key = (AsymmetricAlgorithm?)certificate.GetRSAPrivateKey()
                ?? (AsymmetricAlgorithm?)certificate.GetECDsaPrivateKey()
                ?? throw new InvalidOperationException("The server certificate has no RSA or ECDSA private key.");
            using (key)
                return (Encoding.ASCII.GetBytes(certificate.ExportCertificatePem()), Encoding.ASCII.GetBytes(key.ExportPkcs8PrivateKeyPem()));
        }
        throw new InvalidOperationException(
            $"'{address}' needs a certificate: set HyperServerOptions.ServerCertificate or CertificatePath/CertificateKeyPath.");
    }

    private static (IPEndPoint EndPoint, string DisplayHost, bool Https) ParseAddress(string address)
    {
        const string http = "http://", https = "https://";
        var isHttps = address.StartsWith(https, StringComparison.OrdinalIgnoreCase);
        var rest = isHttps ? address[https.Length..]
            : address.StartsWith(http, StringComparison.OrdinalIgnoreCase) ? address[http.Length..] : address;
        rest = rest.TrimEnd('/');

        string host;
        var port = isHttps ? 443 : 80;
        if (rest.StartsWith('['))
        {
            var end = rest.IndexOf(']');
            host = rest[1..end];
            if (end + 1 < rest.Length && rest[end + 1] == ':') port = int.Parse(rest[(end + 2)..]);
        }
        else
        {
            var colon = rest.LastIndexOf(':');
            host = colon >= 0 ? rest[..colon] : rest;
            if (colon >= 0) port = int.Parse(rest[(colon + 1)..]);
        }

        IPAddress ip = host switch
        {
            "localhost" => IPAddress.Loopback,
            "*" or "+" or "" => IPAddress.Any,
            _ when IPAddress.TryParse(host, out var parsed) => parsed,
            _ => IPAddress.Any, // like Kestrel: unknown host names bind to all interfaces
        };
        var display = ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{host}]" : host;
        return (new IPEndPoint(ip, port), display, isHttps);
    }

    private sealed class AddressesFeature : IServerAddressesFeature
    {
        public ICollection<string> Addresses { get; } = new List<string>();
        public bool PreferHostingUrls { get; set; }
    }
}

internal sealed class RequestDispatcher<TContext> : RequestDispatcher where TContext : notnull
{
    private readonly IHttpApplication<TContext> _application;
    private readonly ILogger _logger;
    private readonly HyperDispatchMode _mode;
    private readonly AdaptiveDispatch? _adaptive;
    private readonly HyperDiagnosticMode _diagnostic;
    private readonly ConcurrentQueue<HyperHttpContext<TContext>> _pool = new();
    private readonly Action<HyperHttpContext<TContext>> _return;
    private readonly int _maxPooled;
    private int _pooled;

    public RequestDispatcher(IHttpApplication<TContext> application, ILogger logger, HyperServerOptions options)
    {
        (_application, _logger, _mode, _maxPooled) = (application, logger, options.DispatchMode, options.MaxPooledContexts);
        _diagnostic = options.DiagnosticMode;
        if (_mode == HyperDispatchMode.Adaptive)
            _adaptive = new AdaptiveDispatch(options.AdaptiveInlineThreshold, options.AdaptiveDemotionPeriod, logger);
        _return = Return;
    }

    public override void Dispatch(ref readonly HsRequest request, nint responder)
    {
        if (_diagnostic == HyperDiagnosticMode.Raw)
        {
            // Cost of FFI + Rust glue only: no context, no copies, no ASP.NET Core.
            StaticResponse.Send(responder);
            return;
        }

        // Copy native data synchronously; the HsRequest is gone after we return.
        var context = Rent();
        context.Initialize(in request, responder);

        if (_diagnostic == HyperDiagnosticMode.Context)
        {
            // Cost of our request/response plumbing without the ASP.NET Core pipeline.
            context.ProcessStatic(StaticResponse.Body);
            return;
        }

        switch (_mode)
        {
            case HyperDispatchMode.Inline:
                // Run the pipeline right here on the hyper (tokio) thread: no thread hops.
                // Sync endpoints respond before we even return to Rust. Code after the first
                // real await continues on the .NET thread pool as usual.
                // Caveat: blocking calls in endpoints would block a tokio worker.
                _ = context.ProcessAsync();
                break;

            case HyperDispatchMode.Adaptive:
                DispatchAdaptive(context, _adaptive!);
                break;

            default:
                ThreadPool.UnsafeQueueUserWorkItem(context, preferLocal: false);
                break;
        }
    }

    private static void DispatchAdaptive(HyperHttpContext<TContext> context, AdaptiveDispatch adaptive)
    {
        // Read the key before processing: the context may be reused as soon as it completes.
        var (method, path) = (context.Method, context.Path);
        var pathSlot = AdaptiveDispatch.PathSlot(method, path);
        var start = Stopwatch.GetTimestamp();

        // Before routing: the path key, or the endpoint it last led to, is demoted.
        if (!adaptive.ShouldRunInline(pathSlot, start))
        {
            ThreadPool.UnsafeQueueUserWorkItem(context, preferLocal: false);
            return;
        }

        context.RunningInline = true;
        var gcBefore = GC.CollectionCount(0);
        var jitBefore = JitInfo.GetCompilationTime(currentThread: true);
        _ = context.ProcessAsync(out var endpoint, out var leftHyperThread);
        var end = Stopwatch.GetTimestamp();
        // Moved to the thread pool after routing (UseHyperDispatch): not a sample of the endpoint.
        // A GC during the request stalls every thread: not the endpoint's fault either.
        if (leftHyperThread || GC.CollectionCount(0) != gcBefore) return;
        adaptive.Record(pathSlot, endpoint, end - start, JitInfo.GetCompilationTime(currentThread: true) - jitBefore, end, method, path);
    }

    private HyperHttpContext<TContext> Rent()
    {
        // Per-thread slot first: in inline mode a hyper thread handles its requests one at a
        // time and gets the context back before the next one (no atomics on the hot path).
        var cached = t_cached;
        if (cached is not null && ReferenceEquals(cached.ReturnToPool, _return))
        {
            t_cached = null;
            return cached;
        }
        if (_pool.TryDequeue(out var ctx))
        {
            Interlocked.Decrement(ref _pooled);
            return ctx;
        }
        return new HyperHttpContext<TContext>(_application, _logger, _return, _adaptive);
    }

    private void Return(HyperHttpContext<TContext> ctx)
    {
        if (t_cached is null)
        {
            t_cached = ctx;
            return;
        }
        if (Interlocked.Increment(ref _pooled) <= _maxPooled)
            _pool.Enqueue(ctx);
        else
            Interlocked.Decrement(ref _pooled);
    }

    [ThreadStatic] private static HyperHttpContext<TContext>? t_cached;
}

public sealed class HyperServerOptions
{
    /// <summary>Where the ASP.NET Core pipeline runs (default: adaptive).</summary>
    public HyperDispatchMode DispatchMode { get; set; } = HyperDispatchMode.Adaptive;

    /// <summary>Shortcut: true selects <see cref="HyperDispatchMode.Inline"/>, false <see cref="HyperDispatchMode.ThreadPool"/>.</summary>
    public bool InlineDispatch
    {
        get => DispatchMode == HyperDispatchMode.Inline;
        set => DispatchMode = value ? HyperDispatchMode.Inline : HyperDispatchMode.ThreadPool;
    }

    /// <summary>Adaptive mode: a request holding the hyper thread longer than this counts as a strike.</summary>
    public TimeSpan AdaptiveInlineThreshold { get; set; } = TimeSpan.FromMilliseconds(0.5);

    /// <summary>Adaptive mode: longest time a demoted (method, path) stays on the thread pool before being re-probed
    /// (demotions back off exponentially from 1 s up to this value).</summary>
    public TimeSpan AdaptiveDemotionPeriod { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Certificate for <c>https://</c> addresses (TLS by rustls; the private key must be exportable).</summary>
    public X509Certificate2? ServerCertificate { get; set; }

    /// <summary>Alternative to <see cref="ServerCertificate"/>: PEM certificate chain file (leaf first).</summary>
    public string? CertificatePath { get; set; }

    /// <summary>PEM private key file for <see cref="CertificatePath"/>.</summary>
    public string? CertificateKeyPath { get; set; }

    /// <summary>Maximum number of idle request contexts kept for reuse.</summary>
    public int MaxPooledContexts { get; set; } = 1024;

    /// <summary>Benchmark-only short circuits that bypass parts of the request path.</summary>
    public HyperDiagnosticMode DiagnosticMode { get; set; }
}

public enum HyperDispatchMode
{
    /// <summary>Queue every request to the .NET thread pool (safe for blocking code).</summary>
    ThreadPool,

    /// <summary>Run every request on the hyper thread until its first real await (fastest; blocking code stalls hyper).</summary>
    Inline,

    /// <summary>
    /// Default. Inline by default; endpoints whose requests keep holding hyper threads move to the
    /// thread pool (keyed by endpoint after routing, by normalized path before it).
    /// </summary>
    Adaptive,
}

public enum HyperDiagnosticMode
{
    /// <summary>Normal operation.</summary>
    None,

    /// <summary>Answer "Hello, World!" straight from the FFI callback (measures FFI + Rust glue).</summary>
    Raw,

    /// <summary>Copy the request into a pooled context and answer without the ASP.NET Core pipeline.</summary>
    Context,
}

/// <summary>Static "Hello, World!" response used by the diagnostic modes.</summary>
internal static unsafe class StaticResponse
{
    public static ReadOnlySpan<byte> Body => "Hello, World!"u8;

    public static void Send(nint responder)
    {
        // u8 literals live in the assembly image: fixed does not move or copy anything.
        fixed (byte* name = "Content-Type"u8)
        fixed (byte* value = "text/plain; charset=utf-8"u8)
        fixed (byte* body = Body)
        {
            HsHeader header = default;
            header.Name = new HsStr(name, 12);
            header.Value = new HsStr(value, 25);
            Native.hs_respond(responder, 200, &header, 1, body, (nuint)Body.Length);
        }
    }
}
