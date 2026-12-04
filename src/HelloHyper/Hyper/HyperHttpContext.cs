using System.Buffers;
using System.Collections;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Abstractions;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;

namespace HelloHyper.Hyper;

/// <summary>
/// One HTTP request/response pair. The object is pooled and reused:
/// it is its own <see cref="IFeatureCollection"/> and implements
/// <see cref="IHostContextContainer{TContext}"/>, so ASP.NET Core hosting also reuses
/// its per-request context and <c>DefaultHttpContext</c> (same trick Kestrel uses).
/// PoC simplification: request and response bodies are fully buffered.
/// </summary>
internal sealed class HyperHttpContext<TContext> :
    IThreadPoolWorkItem,
    IFeatureCollection,
    IHostContextContainer<TContext>,
    IHttpRequestFeature,
    IHttpResponseFeature,
    IHttpResponseBodyFeature,
    IHttpRequestBodyDetectionFeature,
    IHttpConnectionFeature,
    IHttpRequestLifetimeFeature
    where TContext : notnull
{
    private readonly IHttpApplication<TContext> _application;
    private readonly ILogger _logger;
    private readonly Action<HyperHttpContext<TContext>> _return;

    private readonly HeaderDictionary _requestHeaders = new();
    private readonly HeaderDictionary _responseHeaders = new();
    private readonly RequestBodyStream _requestBody = new();
    private readonly ResponseBodyWriter _responseBody = new();
    private readonly Stack<(Func<object, Task> Callback, object State)> _onStarting = new();
    private readonly Stack<(Func<object, Task> Callback, object State)> _onCompleted = new();
    private readonly List<KeyValuePair<Type, object>> _extraFeatures = new();

    private nint _responder;
    private CancellationTokenSource? _abortedCts;
    private int _featureRevision;

    private string _rawPath = "/";
    private string? _rawTarget;
    private ulong _connectionNumber;
    private HsSocketAddr _remote, _local;
    private string? _connectionId;
    private IPAddress? _remoteIp, _localIp;

    public HyperHttpContext(IHttpApplication<TContext> application, ILogger logger, Action<HyperHttpContext<TContext>> returnToPool)
    {
        _application = application;
        _logger = logger;
        _return = returnToPool;
        ResetRequestState();
    }

    /// <summary>Copies the native request (valid only during this call).</summary>
    public void Initialize(ref readonly HsRequest req, nint responder)
    {
        _responder = responder;

        Method = KnownStrings.Method(req.Method.Span);
        Protocol = KnownStrings.Protocol(req.Protocol.Span);

        _rawPath = Encoding.Latin1.GetString(req.Path.Span);
        Path = _rawPath.Contains('%') ? PathString.FromUriComponent(_rawPath).Value ?? "/" : _rawPath;

        var query = req.Query.Span;
        QueryString = query.IsEmpty ? string.Empty : string.Create(query.Length + 1, req.Query, static (dst, q) =>
        {
            dst[0] = '?';
            Encoding.Latin1.GetChars(q.Span, dst[1..]);
        });

        unsafe
        {
            for (nuint i = 0; i < req.HeadersLen; i++)
            {
                ref readonly var h = ref req.Headers[i];
                var name = KnownStrings.HeaderName(h.Name.Span);
                var value = KnownStrings.HeaderValue(h.Value.Span);
                if (_requestHeaders.TryGetValue(name, out var existing))
                    _requestHeaders[name] = StringValues.Concat(existing, value);
                else
                    _requestHeaders[name] = value;
            }
        }

        var body = req.Body.Span;
        if (!body.IsEmpty) _requestBody.Set(body);
        CanHaveBody = !body.IsEmpty || _requestHeaders.ContentLength > 0 || _requestHeaders.ContainsKey("Transfer-Encoding");

        (_connectionNumber, _remote, _local) = (req.ConnectionId, req.RemoteAddr, req.LocalAddr);
        RemotePort = req.RemoteAddr.Port;
        LocalPort = req.LocalAddr.Port;
    }

    // ---- Processing ----------------------------------------------------------

    void IThreadPoolWorkItem.Execute() => _ = ProcessAsync();

    /// <summary>Runs the ASP.NET Core pipeline; completes synchronously for sync endpoints.</summary>
    public async Task ProcessAsync()
    {
        var context = _application.CreateContext(this);
        Exception? error = null;
        try
        {
            await _application.ProcessRequestAsync(context);
        }
        catch (Exception ex)
        {
            error = ex;
            _logger.LogError(ex, "Unhandled exception while processing {Method} {Path}", Method, Path);
        }

        try
        {
            if (error is not null && !HasStarted)
            {
                StatusCode = 500;
                ReasonPhrase = null;
                _responseHeaders.Clear();
                _responseBody.Clear();
            }
            await FireOnStartingAsync();
            SendResponse(StatusCode);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send response");
            SendResponse(500, includeBody: false);
        }

        if (_onCompleted.Count > 0) await FireOnCompletedAsync();
        _application.DisposeContext(context, error);

        Reset();
        _return(this);
    }

    private void Reset()
    {
        ResetRequestState();
        _requestHeaders.Clear();
        _responseHeaders.Clear();
        _requestBody.Reset();
        _responseBody.Reset();
        _onStarting.Clear();
        _onCompleted.Clear();
        _extraFeatures.Clear();
        _featureRevision++;

        if (_abortedCts is { } cts && !cts.TryReset())
        {
            cts.Dispose();
            _abortedCts = null;
        }
    }

    private void ResetRequestState()
    {
        Protocol = HttpProtocol.Http11;
        Scheme = "http";
        Method = HttpMethods.Get;
        PathBase = string.Empty;
        Path = _rawPath = "/";
        QueryString = string.Empty;
        _rawTarget = null;
        RequestHeaders = _requestHeaders;
        Body = _requestBody;
        CanHaveBody = false;

        StatusCode = 200;
        ReasonPhrase = null;
        ResponseHeaders = _responseHeaders;
        HasStarted = false;

        _connectionId = null;
        _remoteIp = _localIp = null;
        RemotePort = LocalPort = 0;
    }

    /// <summary>Diagnostics: answers with a static body, bypassing the ASP.NET Core pipeline.</summary>
    public void ProcessStatic(ReadOnlySpan<byte> body)
    {
        _responseHeaders["Content-Type"] = "text/plain; charset=utf-8";
        _responseBody.Write(body);
        HasStarted = true;
        SendResponse(200);
        Reset();
        _return(this);
    }

    private const int MaxStackHeaders = 64;

    private unsafe void SendResponse(int status, bool includeBody = true)
    {
        var responder = _responder;
        _responder = 0;
        if (responder == 0) return;

        // Enumerate the concrete HeaderDictionary (struct enumerator: no boxing, no interface
        // dispatch). If the app replaced Response.Headers, copy its content over first.
        var headersDict = _responseHeaders;
        if (includeBody && !ReferenceEquals(ResponseHeaders, _responseHeaders))
        {
            foreach (var (name, values) in ResponseHeaders)
                headersDict[name] = values;
        }

        // Pass 1: count header lines and their encoded size.
        var count = 0;
        var totalBytes = 0;
        if (includeBody)
        {
            foreach (var (name, values) in headersDict)
            {
                foreach (var v in values)
                {
                    count++;
                    totalBytes += Encoding.ASCII.GetByteCount(name) + Encoding.UTF8.GetByteCount(v ?? string.Empty);
                }
            }
        }

        // HsHeader is a ref struct (no arrays allowed): stackalloc, or native memory for huge header sets.
        HsHeader* stackHeaders = stackalloc HsHeader[MaxStackHeaders];
        var headers = count <= MaxStackHeaders
            ? stackHeaders
            : (HsHeader*)NativeMemory.Alloc((nuint)count, (nuint)sizeof(HsHeader));
        var bytes = ArrayPool<byte>.Shared.Rent(totalBytes);
        try
        {
            var body = includeBody ? _responseBody.WrittenSpan : default;

            fixed (byte* hb = bytes)
            fixed (byte* bp = body)
            {
                // Pass 2: encode straight into the pinned pooled buffer.
                var i = 0;
                var pos = 0;
                if (includeBody)
                {
                    foreach (var (name, values) in headersDict)
                    {
                        foreach (var v in values)
                        {
                            var nl = Encoding.ASCII.GetBytes(name, bytes.AsSpan(pos));
                            var vl = Encoding.UTF8.GetBytes(v ?? string.Empty, bytes.AsSpan(pos + nl));
                            headers[i].Name = new HsStr(hb + pos, nl);
                            headers[i].Value = new HsStr(hb + pos + nl, vl);
                            pos += nl + vl;
                            i++;
                        }
                    }
                }
                Native.hs_respond(responder, (ushort)status, headers, (nuint)i, bp, (nuint)body.Length);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes);
            if (headers != stackHeaders) NativeMemory.Free(headers);
        }
    }

    private Task FireOnStartingAsync()
    {
        if (HasStarted) return Task.CompletedTask;
        HasStarted = true;
        return _onStarting.Count == 0 ? Task.CompletedTask : RunOnStartingAsync();

        async Task RunOnStartingAsync()
        {
            while (_onStarting.TryPop(out var cb))
                await cb.Callback(cb.State);
        }
    }

    private async Task FireOnCompletedAsync()
    {
        while (_onCompleted.TryPop(out var cb))
        {
            try { await cb.Callback(cb.State); }
            catch (Exception ex) { _logger.LogError(ex, "OnCompleted callback failed"); }
        }
    }

    // ---- IHostContextContainer<TContext> --------------------------------------

    public TContext? HostContext { get; set; }

    // ---- IFeatureCollection ---------------------------------------------------

    bool IFeatureCollection.IsReadOnly => false;
    int IFeatureCollection.Revision => _featureRevision;

    public object? this[Type key]
    {
        get
        {
            // Overrides set by middleware (e.g. a wrapped response body) take precedence.
            foreach (var kv in _extraFeatures)
                if (kv.Key == key) return kv.Value;
            return IsOwnFeature(key) ? this : null;
        }
        set
        {
            _featureRevision++;
            for (var i = 0; i < _extraFeatures.Count; i++)
            {
                if (_extraFeatures[i].Key != key) continue;
                if (value is null) _extraFeatures.RemoveAt(i);
                else _extraFeatures[i] = new(key, value);
                return;
            }
            if (value is not null) _extraFeatures.Add(new(key, value));
        }
    }

    private static bool IsOwnFeature(Type key) =>
        key == typeof(IHttpRequestFeature) ||
        key == typeof(IHttpResponseFeature) ||
        key == typeof(IHttpResponseBodyFeature) ||
        key == typeof(IHttpRequestBodyDetectionFeature) ||
        key == typeof(IHttpConnectionFeature) ||
        key == typeof(IHttpRequestLifetimeFeature);

    public TFeature? Get<TFeature>() => (TFeature?)this[typeof(TFeature)];
    public void Set<TFeature>(TFeature? instance) => this[typeof(TFeature)] = instance;

    public IEnumerator<KeyValuePair<Type, object>> GetEnumerator()
    {
        foreach (var t in (Type[])[typeof(IHttpRequestFeature), typeof(IHttpResponseFeature), typeof(IHttpResponseBodyFeature),
                     typeof(IHttpRequestBodyDetectionFeature), typeof(IHttpConnectionFeature), typeof(IHttpRequestLifetimeFeature)])
        {
            if (this[t] is { } f) yield return new(t, f);
        }
        foreach (var kv in _extraFeatures)
            if (!IsOwnFeature(kv.Key)) yield return kv;
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    // ---- IHttpRequestFeature ----------------------------------------------

    public string Protocol { get; set; } = HttpProtocol.Http11;
    public string Scheme { get; set; } = "http";
    public string Method { get; set; } = HttpMethods.Get;
    public string PathBase { get; set; } = string.Empty;
    public string Path { get; set; } = "/";
    public string QueryString { get; set; } = string.Empty;
    public string RawTarget { get => _rawTarget ??= _rawPath + QueryString; set => _rawTarget = value; }
    IHeaderDictionary IHttpRequestFeature.Headers { get => RequestHeaders; set => RequestHeaders = value; }
    public Stream Body { get; set; } = Stream.Null;
    private IHeaderDictionary RequestHeaders { get; set; } = null!;

    // ---- IHttpRequestBodyDetectionFeature ---------------------------------

    public bool CanHaveBody { get; private set; }

    // ---- IHttpResponseFeature ---------------------------------------------

    public int StatusCode { get; set; } = 200;
    public string? ReasonPhrase { get; set; }
    IHeaderDictionary IHttpResponseFeature.Headers { get => ResponseHeaders; set => ResponseHeaders = value; }
    private IHeaderDictionary ResponseHeaders { get; set; } = null!;

    [Obsolete("Use IHttpResponseBodyFeature.Stream instead.")]
    Stream IHttpResponseFeature.Body { get => Stream; set => throw new NotSupportedException(); }

    public bool HasStarted { get; private set; }

    public void OnStarting(Func<object, Task> callback, object state)
    {
        if (HasStarted) throw new InvalidOperationException("Response has already started.");
        _onStarting.Push((callback, state));
    }

    public void OnCompleted(Func<object, Task> callback, object state) => _onCompleted.Push((callback, state));

    // ---- IHttpResponseBodyFeature -----------------------------------------

    public Stream Stream => _responseBody.Stream;
    public System.IO.Pipelines.PipeWriter Writer => _responseBody;
    public void DisableBuffering() { }
    public Task StartAsync(CancellationToken cancellationToken = default) => FireOnStartingAsync();

    public Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default)
        => SendFileFallback.SendFileAsync(Stream, path, offset, count, cancellationToken);

    public Task CompleteAsync() => FireOnStartingAsync();

    // ---- IHttpConnectionFeature -------------------------------------------

    public string ConnectionId { get => _connectionId ??= _connectionNumber.ToString("X"); set => _connectionId = value; }
    public IPAddress? RemoteIpAddress { get => _remoteIp ??= _remote.ToIPAddress(); set => _remoteIp = value; }
    public IPAddress? LocalIpAddress { get => _localIp ??= _local.ToIPAddress(); set => _localIp = value; }
    public int RemotePort { get; set; }
    public int LocalPort { get; set; }

    // ---- IHttpRequestLifetimeFeature --------------------------------------

    public CancellationToken RequestAborted
    {
        get => (_abortedCts ??= new()).Token;
        set { }
    }

    public void Abort() => (_abortedCts ??= new()).Cancel();
}
