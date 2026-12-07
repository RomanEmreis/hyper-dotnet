using System.Buffers;
using System.Collections;
using System.Globalization;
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
    IHttpRequestLifetimeFeature,
    IHyperDispatchFeature
    where TContext : notnull
{
    private readonly IHttpApplication<TContext> _application;
    private readonly ILogger _logger;
    private readonly Action<HyperHttpContext<TContext>> _return;
    private readonly AdaptiveDispatch? _adaptive;

    // Adaptive dispatch state of the current request.
    private IEndpointFeature? _endpointFeature;
    private bool _runningInline;
    private bool _leftHyperThread;

    private readonly RequestHeaderDictionary _requestHeaders = new();
    private readonly ResponseHeaderDictionary _responseHeaders = new();
    private readonly RequestBodyStream _requestBody = new();
    private readonly ResponseBodyWriter _responseBody = new();
    private readonly Stack<(Func<object, Task> Callback, object State)> _onStarting = new();
    private readonly Stack<(Func<object, Task> Callback, object State)> _onCompleted = new();
    private readonly List<KeyValuePair<Type, object>> _extraFeatures = new();
    // True once middleware replaced one of our own features (e.g. wrapped the response body).
    private bool _ownFeatureOverridden;

    private nint _responder;
    private CancellationTokenSource? _abortedCts;
    private int _featureRevision;

    private string _rawPath = "/";
    private string? _rawTarget;
    private ulong _connectionNumber;
    private HsSocketAddr _remote, _local;
    private string? _connectionId;
    private IPAddress? _remoteIp, _localIp;

    public HyperHttpContext(IHttpApplication<TContext> application, ILogger logger, Action<HyperHttpContext<TContext>> returnToPool, AdaptiveDispatch? adaptive)
    {
        _application = application;
        _logger = logger;
        _return = returnToPool;
        _adaptive = adaptive;
        ResetRequestState();
    }

    /// <summary>The pool this context returns to (identifies its owning dispatcher).</summary>
    public Action<HyperHttpContext<TContext>> ReturnToPool => _return;

    /// <summary>Copies the native request (valid only during this call).</summary>
    public void Initialize(ref readonly HsRequest req, nint responder)
    {
        _responder = responder;

        Method = KnownStrings.Method(req.Method.Span);
        Protocol = KnownStrings.Protocol(req.Protocol.Span);
        Scheme = req.Scheme.Span.Length == 5 ? "https" : "http";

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
            // Raw bytes only; strings are created lazily if the app reads the headers.
            _requestHeaders.Load(req.Headers, checked((int)req.HeadersLen));
        }

        var body = req.Body.Span;
        if (!body.IsEmpty) _requestBody.Set(body);
        // Bodies are fully buffered by hyper: a non-empty body or a chunked request can have one.
        CanHaveBody = !body.IsEmpty || _requestHeaders.HasRaw("transfer-encoding"u8);

        (_connectionNumber, _remote, _local) = (req.ConnectionId, req.RemoteAddr, req.LocalAddr);
        RemotePort = req.RemoteAddr.Port;
        LocalPort = req.LocalAddr.Port;
    }

    // ---- Processing ----------------------------------------------------------

    void IThreadPoolWorkItem.Execute() => _ = ProcessAsync();

    /// <summary>Runs the ASP.NET Core pipeline; completes synchronously for sync endpoints.</summary>
    public Task ProcessAsync() => ProcessAsync(out _, out _);

    /// <summary>
    /// Runs the pipeline; <paramref name="endpoint"/> and <paramref name="leftHyperThread"/> describe the
    /// synchronous part (read before the context can complete and be reused).
    /// </summary>
    public Task ProcessAsync(out Endpoint? endpoint, out bool leftHyperThread)
    {
        // The pipeline sets AsyncLocals (Activity.Current, logging scopes). On a long-lived hyper
        // thread they would stick to the thread and leak into the next request (every request's
        // Activity parented to the previous one), so restore the thread's ExecutionContext on exit,
        // exactly as an async method does. Thread pool threads are reset by the pool itself.
        var previous = ExecutionContext.Capture();
        try
        {
            return ProcessCore(out endpoint, out leftHyperThread);
        }
        finally
        {
            if (previous is not null) ExecutionContext.Restore(previous);
        }
    }

    private Task ProcessCore(out Endpoint? endpoint, out bool leftHyperThread)
    {
        var context = _application.CreateContext(this);
        Task processing;
        try
        {
            processing = _application.ProcessRequestAsync(context);
        }
        catch (Exception ex)
        {
            processing = Task.FromException(ex);
        }

        // The synchronous part is over: capture what adaptive dispatch needs before the request can
        // complete (fast path below, or concurrently on the thread pool) and the context be reused.
        endpoint = _endpointFeature?.Endpoint;
        leftHyperThread = _leftHyperThread;

        // Fast path: the pipeline completed synchronously. OnStarting/OnCompleted callbacks are invoked
        // synchronously too (ASP.NET Core registers one on almost every request: disposal of the
        // request services scope); we only fall back to an async continuation if one of them is
        // actually asynchronous. No async state machine on the common path.
        if (processing.IsCompletedSuccessfully)
        {
            var send = SendAsync();
            if (!send.IsCompleted) return FinishAfterSendAsync(context, send);

            var completed = _onCompleted.Count == 0 ? Task.CompletedTask : FireOnCompletedAsync();
            if (!completed.IsCompleted) return CompleteAfterAsync(context, completed, error: null);

            Complete(context, error: null);
            return Task.CompletedTask;
        }

        return ProcessSlowAsync(context, processing);
    }

    private async Task ProcessSlowAsync(TContext context, Task processing)
    {
        Exception? error = null;
        try
        {
            await processing;
        }
        catch (Exception ex)
        {
            error = ex;
            _logger.LogError(ex, "Unhandled exception while processing {Method} {Path}", Method, Path);
        }

        if (error is not null && !HasStarted)
        {
            StatusCode = 500;
            ReasonPhrase = null;
            _responseHeaders.Clear();
            _responseBody.Clear();
        }
        await SendAsync();
        if (_onCompleted.Count > 0) await FireOnCompletedAsync();
        Complete(context, error);
    }

    /// <summary>Fires OnStarting callbacks and sends the response; completes synchronously when they do.</summary>
    private async Task SendAsync()
    {
        try
        {
            await FireOnStartingAsync();
            SendResponse(StatusCode);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send response");
            SendResponse(500, includeBody: false);
        }
    }

    private async Task FinishAfterSendAsync(TContext context, Task send)
    {
        await send;
        if (_onCompleted.Count > 0) await FireOnCompletedAsync();
        Complete(context, error: null);
    }

    private async Task CompleteAfterAsync(TContext context, Task onCompleted, Exception? error)
    {
        await onCompleted;
        Complete(context, error);
    }

    private void Complete(TContext context, Exception? error)
    {
        _application.DisposeContext(context, error);
        Reset();
        _return(this);
    }

    private void Reset()
    {
        ResetRequestState();
        _requestHeaders.Reset();
        _responseHeaders.Reset();
        _requestBody.Reset();
        _responseBody.Reset();
        _onStarting.Clear();
        _onCompleted.Clear();
        _extraFeatures.Clear();
        _ownFeatureOverridden = false;
        _endpointFeature = null;
        _runningInline = false;
        _leftHyperThread = false;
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

    private static unsafe void PutHeader(HsHeader* headers, ref int i, byte* buffer, ref int pos, int nameLength, int valueLength)
    {
        headers[i].Name = new HsStr(buffer + pos, nameLength);
        headers[i].Value = new HsStr(buffer + pos + nameLength, valueLength);
        pos += nameLength + valueLength;
        i++;
    }

    private unsafe void SendResponse(int status, bool includeBody = true)
    {
        var responder = _responder;
        _responder = 0;
        if (responder == 0) return;

        // If the app replaced Response.Headers, copy its content into ours first.
        var h = _responseHeaders;
        if (includeBody && !ReferenceEquals(ResponseHeaders, h))
        {
            foreach (var (name, values) in ResponseHeaders)
                h[name] = values;
        }

        var body = includeBody ? _responseBody.WrittenSpan : default;
        // hyper derives Content-Length from the body; send it only when it differs (e.g. HEAD).
        var sendLength = includeBody && h.ContentLengthValue is { } declared && declared != body.Length;

        // Pass 1: count header lines and their encoded size (known headers first, no hashing).
        var count = 0;
        var totalBytes = 0;
        if (includeBody)
        {
            foreach (var v in h.ContentTypeValue)
            {
                count++;
                totalBytes += "Content-Type".Length + Encoding.UTF8.GetByteCount(v ?? string.Empty);
            }
            if (sendLength)
            {
                count++;
                totalBytes += "Content-Length".Length + 20;
            }
            foreach (var (name, values) in h.Other)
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
            fixed (byte* hb = bytes)
            fixed (byte* bp = body)
            {
                // Pass 2: encode straight into the pinned pooled buffer.
                var i = 0;
                var pos = 0;
                if (includeBody)
                {
                    foreach (var v in h.ContentTypeValue)
                    {
                        var nl = Encoding.ASCII.GetBytes("Content-Type", bytes.AsSpan(pos));
                        var vl = Encoding.UTF8.GetBytes(v ?? string.Empty, bytes.AsSpan(pos + nl));
                        PutHeader(headers, ref i, hb, ref pos, nl, vl);
                    }
                    if (sendLength)
                    {
                        var nl = Encoding.ASCII.GetBytes("Content-Length", bytes.AsSpan(pos));
                        h.ContentLengthValue!.Value.TryFormat(bytes.AsSpan(pos + nl), out var vl, provider: CultureInfo.InvariantCulture);
                        PutHeader(headers, ref i, hb, ref pos, nl, vl);
                    }
                    foreach (var (name, values) in h.Other)
                    {
                        foreach (var v in values)
                        {
                            var nl = Encoding.ASCII.GetBytes(name, bytes.AsSpan(pos));
                            var vl = Encoding.UTF8.GetBytes(v ?? string.Empty, bytes.AsSpan(pos + nl));
                            PutHeader(headers, ref i, hb, ref pos, nl, vl);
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
            // Fast path: our own features, as long as no middleware replaced one of them.
            if (!_ownFeatureOverridden && IsOwnFeature(key)) return this;

            // Overrides set by middleware (e.g. a wrapped response body) take precedence.
            foreach (var kv in _extraFeatures)
                if (kv.Key == key) return kv.Value;
            return IsOwnFeature(key) ? this : null;
        }
        set
        {
            _featureRevision++;
            if (IsOwnFeature(key)) _ownFeatureOverridden = true;
            if (key == typeof(IEndpointFeature)) _endpointFeature = value as IEndpointFeature;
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
        key == typeof(IHttpRequestLifetimeFeature) ||
        key == typeof(IHyperDispatchFeature);

    public TFeature? Get<TFeature>() => (TFeature?)this[typeof(TFeature)];
    public void Set<TFeature>(TFeature? instance) => this[typeof(TFeature)] = instance;

    public IEnumerator<KeyValuePair<Type, object>> GetEnumerator()
    {
        foreach (var t in (Type[])[typeof(IHttpRequestFeature), typeof(IHttpResponseFeature), typeof(IHttpResponseBodyFeature),
                     typeof(IHttpRequestBodyDetectionFeature), typeof(IHttpConnectionFeature), typeof(IHttpRequestLifetimeFeature),
                     typeof(IHyperDispatchFeature)])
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

    // ---- IHyperDispatchFeature ------------------------------------------

    /// <summary>Set by the dispatcher before processing.</summary>
    public bool RunningInline { get => _runningInline; set => _runningInline = value; }

    public bool ShouldLeaveHyperThread(Endpoint endpoint) => _adaptive?.IsDemoted(endpoint) ?? false;

    public void LeftHyperThread()
    {
        _leftHyperThread = true;
        _runningInline = false;
    }
}
