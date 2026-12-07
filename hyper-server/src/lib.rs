//! Minimal C ABI around hyper so that ASP.NET Core can use it as an `IServer`.
//!
//! Flow:
//!   1. .NET calls `hs_start(addr, callback, user_data, &server)`.
//!   2. For every HTTP request hyper buffers the body and invokes `callback`
//!      on a tokio worker thread. All pointers inside `HsRequest` are valid
//!      only until the callback returns (the managed side copies them).
//!   3. Managed side processes the request asynchronously and eventually calls
//!      `hs_respond(responder, ...)` exactly once.
//!   4. `hs_stop(server, timeout_ms)` stops accepting, waits for in-flight
//!      connections (graceful) and tears down the runtime.
//!
//! Allocation strategy (steady-state keep-alive request):
//!   * one `ResponseSlot` per connection, reused for every request;
//!   * request header map is cleared and reused as the next response header map
//!     (hyper in turn reuses response maps to parse the next request);
//!   * the request is released before waiting for .NET, so hyper can keep
//!     reusing its read buffer instead of allocating a new one;
//!   * FFI header array lives on the stack, common header values are static.

use std::{
    convert::Infallible,
    ffi::c_void,
    future::Future,
    mem,
    net::SocketAddr,
    panic::{catch_unwind, AssertUnwindSafe},
    pin::Pin,
    slice,
    sync::{
        atomic::{AtomicU64, AtomicUsize, Ordering},
        Arc, Mutex, MutexGuard,
    },
    task::{Context, Poll, Waker},
    time::Duration,
};

use bytes::{Bytes, BytesMut};
use http_body_util::{BodyExt, Full};
use hyper::{
    body::{Body, Incoming},
    header::{HeaderName, HeaderValue, CONTENT_LENGTH, HOST, SERVER, TRANSFER_ENCODING},
    server::conn::{http1, http2},
    service::service_fn,
    HeaderMap, Request, Response, StatusCode, Version,
};
use hyper_util::{
    rt::{TokioExecutor, TokioIo, TokioTimer},
    server::{
        conn::auto,
        graceful::{GracefulShutdown, Watcher},
    },
};
use smallvec::SmallVec;
use tokio::{
    net::{TcpListener, TcpSocket},
    runtime::Runtime,
    sync::watch,
    task::JoinHandle,
};

pub const HS_OK: i32 = 0;
pub const HS_ERR_INVALID_ARG: i32 = -1;
pub const HS_ERR_BAD_ADDRESS: i32 = -2;
pub const HS_ERR_BIND: i32 = -3;
pub const HS_ERR_RUNTIME: i32 = -4;
pub const HS_ERR_PANIC: i32 = -5;
pub const HS_ERR_TLS: i32 = -6;

/// Upper bound for a TLS handshake (slow or stalled clients must not hold a connection slot forever).
const TLS_HANDSHAKE_TIMEOUT: Duration = Duration::from_secs(10);

/// Request headers passed to .NET without touching the heap (typical requests have < 32).
const INLINE_HEADERS: usize = 32;

static NEXT_CONNECTION_ID: AtomicU64 = AtomicU64::new(1);

// ---------------------------------------------------------------------------
// FFI types
// ---------------------------------------------------------------------------

#[repr(C)]
#[derive(Clone, Copy)]
pub struct HsStr {
    pub ptr: *const u8,
    pub len: usize,
}

impl HsStr {
    fn new(b: &[u8]) -> Self {
        Self { ptr: b.as_ptr(), len: b.len() }
    }

    unsafe fn as_bytes<'a>(&self) -> &'a [u8] {
        if self.ptr.is_null() || self.len == 0 {
            &[]
        } else {
            slice::from_raw_parts(self.ptr, self.len)
        }
    }
}

#[repr(C)]
pub struct HsHeader {
    pub name: HsStr,
    pub value: HsStr,
}

/// Binary socket address: no string formatting/parsing on either side.
#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct HsSocketAddr {
    /// 4 = IPv4 (first 4 bytes of `addr`), 6 = IPv6, 0 = unknown.
    pub family: u8,
    pub port: u16,
    pub scope_id: u32,
    pub addr: [u8; 16],
}

impl From<SocketAddr> for HsSocketAddr {
    fn from(a: SocketAddr) -> Self {
        match a {
            SocketAddr::V4(v4) => {
                let mut addr = [0u8; 16];
                addr[..4].copy_from_slice(&v4.ip().octets());
                Self { family: 4, port: v4.port(), scope_id: 0, addr }
            }
            SocketAddr::V6(v6) => {
                Self { family: 6, port: v6.port(), scope_id: v6.scope_id(), addr: v6.ip().octets() }
            }
        }
    }
}

#[repr(C)]
pub struct HsRequest {
    pub method: HsStr,
    pub path: HsStr,
    pub query: HsStr,
    pub protocol: HsStr,
    pub headers: *const HsHeader,
    pub headers_len: usize,
    pub body: HsStr,
    pub connection_id: u64,
    pub remote_addr: HsSocketAddr,
    pub local_addr: HsSocketAddr,
    /// "http" or "https".
    pub scheme: HsStr,
}

/// Optional server settings for `hs_start_ex`. Empty strings mean "not set".
#[repr(C)]
pub struct HsOptions {
    /// Certificate chain (PEM, leaf first). Together with `tls_key_pem` enables TLS (rustls).
    pub tls_cert_pem: HsStr,
    /// Private key (PEM: PKCS#8, PKCS#1 or SEC1).
    pub tls_key_pem: HsStr,
}

/// Opaque handle passed to .NET (`Arc::into_raw`); `hs_respond` consumes it.
/// One slot per connection is reused for all of its requests.
pub struct HsResponder {
    inner: Mutex<SlotInner>,
}

#[derive(Default)]
struct SlotInner {
    /// Cleared header map to build the response into (recycled from a previous request).
    headers: HeaderMap,
    response: Option<Response<Full<Bytes>>>,
    waker: Option<Waker>,
}

impl HsResponder {
    fn lock(&self) -> MutexGuard<'_, SlotInner> {
        self.inner.lock().unwrap_or_else(|e| e.into_inner())
    }
}

pub type HsRequestCallback =
    extern "C" fn(user_data: *mut c_void, request: *const HsRequest, responder: *mut HsResponder);

pub struct HsServer {
    shutdown: watch::Sender<Option<Duration>>,
    backend: Option<Backend>,
    local_addr: SocketAddr,
}

enum Backend {
    /// One multi-threaded tokio runtime with a single listener (work stealing).
    Shared { runtime: Runtime, accept_task: JoinHandle<()> },
    /// Thread-per-core: single-threaded runtimes; a connection lives on one thread
    /// from accept to close (acceptor thread first, then workers).
    PerCore { threads: Vec<std::thread::JoinHandle<()>> },
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum RuntimeMode {
    /// Multi-threaded tokio runtime with work stealing.
    Shared,
    /// Thread-per-core; an acceptor thread hands each connection to the worker with the
    /// fewest active connections (balanced, works on every platform).
    PerCore,
    /// Thread-per-core; every worker has its own SO_REUSEPORT listener and the kernel
    /// hashes connections to them (Unix only; can be unbalanced with few connections).
    PerCoreReusePort,
}

/// Experimental knobs, read from environment variables at `hs_start`:
///   HYPER_RUNTIME=auto|shared|per-core|per-core-reuseport
///                                  (default auto: per-core when HTTP/2 is enabled, shared for HTTP/1 only)
///   HYPER_WORKERS=N                (default: available parallelism)
///   HYPER_BACKLOG=N                (listen backlog, default: 1024)
///   HYPER_PIN=1                    (per-core modes: pin worker i to the i-th allowed CPU)
///   HYPER_GLOBAL_QUEUE_INTERVAL=N  (tokio: ticks between checks of the shared/remote queue; default auto-tuned)
///   HYPER_EVENT_INTERVAL=N         (tokio: ticks between I/O driver polls; default 61)
///   HYPER_MAX_IO_EVENTS=N          (tokio: max I/O events per driver tick; default 1024)
///   HYPER_PROTOCOLS=http1|http2|auto (cleartext: http2 = h2c with prior knowledge, auto detects the
///                                    HTTP/2 preface per connection; TLS: offered via ALPN;
///                                    default http1 for cleartext, auto (h2 + http/1.1) with TLS)
///   HYPER_H2_MAX_STREAMS=N         (HTTP/2 max concurrent streams per connection; default 100, like Kestrel)
struct Config {
    tls: Option<Arc<rustls::ServerConfig>>,
    mode: RuntimeMode,
    protocols: Protocols,
    h2_max_streams: u32,
    workers: Option<usize>,
    pin: bool,
    global_queue_interval: Option<u32>,
    event_interval: Option<u32>,
    max_io_events: Option<usize>,
    backlog: u32,
}

impl Config {
    fn from_env(tls: Option<Arc<rustls::ServerConfig>>) -> Self {
        let var = |name: &str| std::env::var(name).ok().filter(|v| !v.is_empty());
        let protocols = match var("HYPER_PROTOCOLS").map(|v| v.to_ascii_lowercase()).as_deref() {
            Some("http2" | "h2" | "h2c") => Protocols::Http2,
            Some("auto" | "http1,http2" | "http1andhttp2") => Protocols::Auto,
            Some("http1" | "h1") => Protocols::Http1,
            // Like Kestrel: with TLS both protocols are offered (ALPN), cleartext is HTTP/1.1 only.
            _ if tls.is_some() => Protocols::Auto,
            _ => Protocols::Http1,
        };
        // HTTP/2 keeps a connection and all its streams on one thread with thread-per-core; on the
        // work-stealing runtime stream tasks migrate and contend on the connection state (2-3x the
        // CPU per request). HTTP/1 alone is cheaper on the shared runtime below saturation.
        let auto_mode = if protocols == Protocols::Http1 { RuntimeMode::Shared } else { RuntimeMode::PerCore };
        let mut mode = match var("HYPER_RUNTIME").map(|v| v.to_ascii_lowercase()).as_deref() {
            Some("shared") => RuntimeMode::Shared,
            Some("per-core") => RuntimeMode::PerCore,
            Some("per-core-reuseport") => RuntimeMode::PerCoreReusePort,
            None | Some("auto") => auto_mode,
            Some(other) => {
                eprintln!("[hyper_server] unknown HYPER_RUNTIME={other}; using auto");
                auto_mode
            }
        };
        if mode == RuntimeMode::PerCoreReusePort && !cfg!(unix) {
            eprintln!("[hyper_server] per-core-reuseport needs SO_REUSEPORT (Unix); using per-core");
            mode = RuntimeMode::PerCore;
        }
        let tls = tls.map(|mut tls| {
            let config = Arc::make_mut(&mut tls);
            config.alpn_protocols = match protocols {
                Protocols::Http1 => vec![b"http/1.1".to_vec()],
                Protocols::Http2 => vec![b"h2".to_vec()],
                Protocols::Auto => vec![b"h2".to_vec(), b"http/1.1".to_vec()],
            };
            tls
        });
        let config = Self {
            tls,
            mode,
            protocols,
            h2_max_streams: var("HYPER_H2_MAX_STREAMS").and_then(|v| v.parse().ok()).filter(|&n| n > 0).unwrap_or(100),
            workers: var("HYPER_WORKERS").and_then(|v| v.parse().ok()).filter(|&n| n > 0),
            pin: var("HYPER_PIN").is_some_and(|v| v == "1" || v.eq_ignore_ascii_case("true")),
            global_queue_interval: var("HYPER_GLOBAL_QUEUE_INTERVAL").and_then(|v| v.parse().ok()).filter(|&n| n > 0),
            event_interval: var("HYPER_EVENT_INTERVAL").and_then(|v| v.parse().ok()).filter(|&n| n > 0),
            max_io_events: var("HYPER_MAX_IO_EVENTS").and_then(|v| v.parse().ok()).filter(|&n| n > 0),
            backlog: var("HYPER_BACKLOG").and_then(|v| v.parse().ok()).unwrap_or(1024),
        };
        let opt = |v: Option<String>| v.unwrap_or_else(|| "default".to_string());
        eprintln!(
            "[hyper_server] tls={} runtime={} workers={} backlog={} pin={} global_queue_interval={} event_interval={} max_io_events={} protocols={:?} h2_max_streams={}",
            config.tls.is_some(),
            match mode {
                RuntimeMode::Shared => "shared",
                RuntimeMode::PerCore => "per-core",
                RuntimeMode::PerCoreReusePort => "per-core-reuseport",
            },
            config.workers.map_or_else(|| "auto".to_string(), |n| n.to_string()),
            config.backlog,
            config.pin,
            opt(config.global_queue_interval.map(|n| n.to_string())),
            opt(config.event_interval.map(|n| n.to_string())),
            opt(config.max_io_events.map(|n| n.to_string())),
            config.protocols,
            config.h2_max_streams,
        );
        config
    }

    /// Applies the scheduler knobs to any tokio runtime builder.
    fn tune(&self, builder: &mut tokio::runtime::Builder) {
        builder.enable_all();
        if let Some(n) = self.global_queue_interval {
            builder.global_queue_interval(n);
        }
        if let Some(n) = self.event_interval {
            builder.event_interval(n);
        }
        if let Some(n) = self.max_io_events {
            builder.max_io_events_per_tick(n);
        }
    }

    fn worker_count(&self) -> usize {
        self.workers
            .unwrap_or_else(|| std::thread::available_parallelism().map_or(1, |n| n.get()))
    }

    /// CPU for worker `index` when pinning is enabled (CPUs from the process affinity mask).
    fn core_for(&self, cores: &Option<Vec<core_affinity::CoreId>>, index: usize) -> Option<core_affinity::CoreId> {
        cores.as_ref().filter(|c| self.pin && !c.is_empty()).map(|c| c[index % c.len()])
    }
}

fn pin_current_thread(core: Option<core_affinity::CoreId>) {
    if let Some(core) = core {
        if !core_affinity::set_for_current(core) {
            eprintln!("[hyper_server] failed to pin thread to CPU {}", core.id);
        }
    }
}

#[derive(Clone, Copy)]
struct Handler {
    callback: HsRequestCallback,
    user_data: *mut c_void,
}

// user_data is a GCHandle owned by the managed side; it is safe to share.
unsafe impl Send for Handler {}
unsafe impl Sync for Handler {}

// ---------------------------------------------------------------------------
// Exports
// ---------------------------------------------------------------------------

/// Starts a hyper server bound to `addr` (UTF-8 "ip:port").
#[no_mangle]
pub unsafe extern "C" fn hs_start(
    addr: *const u8,
    addr_len: usize,
    callback: Option<HsRequestCallback>,
    user_data: *mut c_void,
    out_server: *mut *mut HsServer,
) -> i32 {
    hs_start_ex(addr, addr_len, std::ptr::null(), callback, user_data, out_server)
}

/// Like `hs_start`, with optional settings (`options` may be null).
#[no_mangle]
pub unsafe extern "C" fn hs_start_ex(
    addr: *const u8,
    addr_len: usize,
    options: *const HsOptions,
    callback: Option<HsRequestCallback>,
    user_data: *mut c_void,
    out_server: *mut *mut HsServer,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        let Some(callback) = callback else { return HS_ERR_INVALID_ARG };
        if out_server.is_null() {
            return HS_ERR_INVALID_ARG;
        }

        let addr_bytes = HsStr { ptr: addr, len: addr_len }.as_bytes();
        let Ok(addr) = std::str::from_utf8(addr_bytes).map(str::parse::<SocketAddr>) else {
            return HS_ERR_BAD_ADDRESS;
        };
        let Ok(addr) = addr else { return HS_ERR_BAD_ADDRESS };

        let tls = match options.as_ref() {
            Some(o) if o.tls_cert_pem.len > 0 || o.tls_key_pem.len > 0 => {
                match tls_config(o.tls_cert_pem.as_bytes(), o.tls_key_pem.as_bytes()) {
                    Ok(c) => Some(Arc::new(c)),
                    Err(e) => {
                        eprintln!("[hyper_server] invalid TLS certificate/key: {e}");
                        return HS_ERR_TLS;
                    }
                }
            }
            _ => None,
        };
        let config = Config::from_env(tls);
        let handler = Handler { callback, user_data };
        let (tx, rx) = watch::channel(None);
        let started = match config.mode {
            RuntimeMode::Shared => start_shared(addr, &config, handler, rx),
            RuntimeMode::PerCore => start_per_core_balanced(addr, &config, handler, rx),
            RuntimeMode::PerCoreReusePort => start_per_core_reuseport(addr, &config, handler, rx),
        };

        match started {
            Ok((backend, local_addr)) => {
                *out_server = Box::into_raw(Box::new(HsServer { shutdown: tx, backend: Some(backend), local_addr }));
                HS_OK
            }
            // Dropping `tx` stops any per-core threads that were already started.
            Err(code) => code,
        }
    }))
    .unwrap_or(HS_ERR_PANIC)
}

fn start_shared(
    addr: SocketAddr,
    config: &Config,
    handler: Handler,
    shutdown: watch::Receiver<Option<Duration>>,
) -> Result<(Backend, SocketAddr), i32> {
    let mut builder = tokio::runtime::Builder::new_multi_thread();
    config.tune(&mut builder);
    builder.thread_name("hyper-worker");
    if let Some(n) = config.workers {
        builder.worker_threads(n);
    }
    let runtime = builder.build().map_err(|e| {
        eprintln!("[hyper_server] failed to build runtime: {e}");
        HS_ERR_RUNTIME
    })?;
    let listener = runtime.block_on(bind_listener(addr, config.backlog, false)).map_err(|e| {
        eprintln!("[hyper_server] failed to bind {addr}: {e}");
        HS_ERR_BIND
    })?;
    let local_addr = listener.local_addr().unwrap_or(addr);
    let builder = Arc::new(ConnBuilder::new(config));
    let accept_task = runtime.spawn(accept_loop(listener, local_addr, handler, shutdown, builder));
    Ok((Backend::Shared { runtime, accept_task }, local_addr))
}

fn start_per_core_reuseport(
    addr: SocketAddr,
    config: &Config,
    handler: Handler,
    shutdown: watch::Receiver<Option<Duration>>,
) -> Result<(Backend, SocketAddr), i32> {
    let workers = config.worker_count();
    let cores = config.pin.then(core_affinity::get_core_ids).flatten();
    let mut threads = Vec::with_capacity(workers);
    let mut local_addr = addr;
    let builder = Arc::new(ConnBuilder::new(config));

    for i in 0..workers {
        let runtime = new_current_thread_runtime(config)?;
        // The listener is registered with this runtime's reactor; the runtime then moves
        // to its own thread. After the first bind `local_addr` carries the concrete port.
        let listener = runtime.block_on(bind_listener(local_addr, config.backlog, true)).map_err(|e| {
            eprintln!("[hyper_server] failed to bind {local_addr}: {e}");
            HS_ERR_BIND
        })?;
        if i == 0 {
            local_addr = listener.local_addr().unwrap_or(addr);
        }
        let shutdown = shutdown.clone();
        let builder = builder.clone();
        let core = config.core_for(&cores, i);
        let thread = std::thread::Builder::new()
            .name(format!("hyper-core-{i}"))
            .spawn(move || {
                pin_current_thread(core);
                runtime.block_on(accept_loop(listener, local_addr, handler, shutdown, builder));
                runtime.shutdown_timeout(Duration::from_secs(1));
            })
            .map_err(|e| {
                eprintln!("[hyper_server] failed to spawn worker thread: {e}");
                HS_ERR_RUNTIME
            })?;
        threads.push(thread);
    }
    Ok((Backend::PerCore { threads }, local_addr))
}

fn start_per_core_balanced(
    addr: SocketAddr,
    config: &Config,
    handler: Handler,
    shutdown: watch::Receiver<Option<Duration>>,
) -> Result<(Backend, SocketAddr), i32> {
    let count = config.worker_count();
    // Workers run until the acceptor has drained connections and flips `stop`.
    // If start-up fails midway, dropping `stop_tx` ends the workers that already started.
    let (stop_tx, stop_rx) = watch::channel(false);
    let mut threads = Vec::with_capacity(count + 1);
    let mut handles = Vec::with_capacity(count);
    let cores = config.pin.then(core_affinity::get_core_ids).flatten();

    for i in 0..count {
        let runtime = new_current_thread_runtime(config)?;
        handles.push(runtime.handle().clone());
        let mut stop = stop_rx.clone();
        let core = config.core_for(&cores, i);
        threads.push(spawn_thread(format!("hyper-core-{i}"), move || {
            pin_current_thread(core);
            // Connections are spawned onto this runtime by the acceptor; block_on drives them.
            runtime.block_on(async move {
                let _ = stop.wait_for(|stopped| *stopped).await;
            });
            runtime.shutdown_timeout(Duration::from_secs(1));
        })?);
    }

    let acceptor = new_current_thread_runtime(config)?;
    let listener = acceptor.block_on(bind_listener(addr, config.backlog, false)).map_err(|e| {
        eprintln!("[hyper_server] failed to bind {addr}: {e}");
        HS_ERR_BIND
    })?;
    let local_addr = listener.local_addr().unwrap_or(addr);
    let workers = Workers { handles, loads: (0..count).map(|_| AtomicUsize::new(0)).collect() };
    let builder = Arc::new(ConnBuilder::new(config));

    // The acceptor is joined first on stop: it drains connections, then stops the workers.
    threads.insert(0, spawn_thread("hyper-acceptor".to_string(), move || {
        acceptor.block_on(accept_loop_balanced(listener, local_addr, handler, shutdown, workers, builder));
        let _ = stop_tx.send(true);
        acceptor.shutdown_timeout(Duration::from_secs(1));
    })?);

    Ok((Backend::PerCore { threads }, local_addr))
}

fn new_current_thread_runtime(config: &Config) -> Result<Runtime, i32> {
    let mut builder = tokio::runtime::Builder::new_current_thread();
    config.tune(&mut builder);
    builder.build().map_err(|e| {
        eprintln!("[hyper_server] failed to build runtime: {e}");
        HS_ERR_RUNTIME
    })
}

fn spawn_thread(name: String, f: impl FnOnce() + Send + 'static) -> Result<std::thread::JoinHandle<()>, i32> {
    std::thread::Builder::new().name(name).spawn(f).map_err(|e| {
        eprintln!("[hyper_server] failed to spawn thread: {e}");
        HS_ERR_RUNTIME
    })
}

async fn bind_listener(addr: SocketAddr, backlog: u32, reuse_port: bool) -> std::io::Result<TcpListener> {
    let socket = if addr.is_ipv4() { TcpSocket::new_v4()? } else { TcpSocket::new_v6()? };
    #[cfg(unix)]
    {
        socket.set_reuseaddr(true)?;
        if reuse_port {
            socket.set_reuseport(true)?;
        }
    }
    #[cfg(not(unix))]
    let _ = reuse_port;
    socket.bind(addr)?;
    socket.listen(backlog)
}

/// Size of `HsRequest`, so the managed side can verify its struct layout.
#[no_mangle]
pub extern "C" fn hs_request_size() -> usize {
    mem::size_of::<HsRequest>()
}

/// Size of `HsSocketAddr`, so the managed side can verify its struct layout.
#[no_mangle]
pub extern "C" fn hs_socket_addr_size() -> usize {
    mem::size_of::<HsSocketAddr>()
}

/// Returns the actual bound port (useful when binding to port 0).
#[no_mangle]
pub unsafe extern "C" fn hs_local_port(server: *const HsServer) -> u16 {
    if server.is_null() {
        0
    } else {
        (*server).local_addr.port()
    }
}

/// Completes a request. Takes ownership of `responder` (must be called exactly once).
/// All buffers are copied before returning.
#[no_mangle]
pub unsafe extern "C" fn hs_respond(
    responder: *mut HsResponder,
    status: u16,
    headers: *const HsHeader,
    headers_len: usize,
    body: *const u8,
    body_len: usize,
) -> i32 {
    if responder.is_null() {
        return HS_ERR_INVALID_ARG;
    }
    let slot = Arc::from_raw(responder as *const HsResponder);

    catch_unwind(AssertUnwindSafe(move || {
        let body = HsStr { ptr: body, len: body_len }.as_bytes();
        let headers: &[HsHeader] = if headers.is_null() || headers_len == 0 {
            &[]
        } else {
            slice::from_raw_parts(headers, headers_len)
        };

        let waker = {
            let mut inner = slot.lock();
            let mut map = mem::take(&mut inner.headers);
            map.clear();
            map.reserve(headers.len() + 1);

            for h in headers {
                let Ok(name) = HeaderName::from_bytes(h.name.as_bytes()) else { continue };
                let value = h.value.as_bytes();
                // Body is fully buffered, hyper decides on framing itself and
                // computes Content-Length from the body — skip redundant copies.
                if name == TRANSFER_ENCODING || (name == CONTENT_LENGTH && parse_usize(value) == Some(body.len())) {
                    continue;
                }
                let Some(value) = header_value(value) else { continue };
                map.append(name, value);
            }
            if !map.contains_key(SERVER) {
                map.insert(SERVER, HeaderValue::from_static("hyper (aspnet-rust)"));
            }

            // Bytes::copy_from_slice(&[]) does not allocate.
            let mut resp = Response::new(Full::new(Bytes::copy_from_slice(body)));
            *resp.status_mut() = StatusCode::from_u16(status).unwrap_or(StatusCode::INTERNAL_SERVER_ERROR);
            *resp.headers_mut() = map;

            inner.response = Some(resp);
            inner.waker.take()
        };

        // Release our reference *before* waking, so the connection observes a
        // unique slot and can reuse it for the next request.
        drop(slot);
        if let Some(w) = waker {
            w.wake();
        }
        HS_OK
    }))
    .unwrap_or(HS_ERR_PANIC)
}

/// Stops accepting connections, waits up to `graceful_timeout_ms` for in-flight
/// connections and frees the server. No callbacks are invoked after this returns.
#[no_mangle]
pub unsafe extern "C" fn hs_stop(server: *mut HsServer, graceful_timeout_ms: u32) {
    if server.is_null() {
        return;
    }
    let mut server = Box::from_raw(server);
    let _ = catch_unwind(AssertUnwindSafe(|| {
        let _ = server.shutdown.send(Some(Duration::from_millis(graceful_timeout_ms as u64)));
        match server.backend.take() {
            Some(Backend::Shared { runtime, accept_task }) => {
                let _ = runtime.block_on(accept_task);
                runtime.shutdown_timeout(Duration::from_secs(1));
            }
            Some(Backend::PerCore { threads }) => {
                for thread in threads {
                    let _ = thread.join();
                }
            }
            None => {}
        }
    }));
}

// ---------------------------------------------------------------------------
// Server internals
// ---------------------------------------------------------------------------

/// Per-connection state shared by all requests of the connection.
struct ConnCtx {
    handler: Handler,
    tls: bool,
    id: u64,
    remote: HsSocketAddr,
    local: HsSocketAddr,
    cache: Mutex<ConnCache>,
}

#[derive(Default)]
struct ConnCache {
    slot: Option<Arc<HsResponder>>,
    spare_headers: Option<HeaderMap>,
}

impl ConnCtx {
    fn cache(&self) -> MutexGuard<'_, ConnCache> {
        self.cache.lock().unwrap_or_else(|e| e.into_inner())
    }

    /// Returns a slot armed for a new request (reused when possible).
    fn take_slot(&self) -> Arc<HsResponder> {
        let (slot, headers) = {
            let mut cache = self.cache();
            (cache.slot.take(), cache.spare_headers.take().unwrap_or_default())
        };
        let slot = slot.unwrap_or_else(|| Arc::new(HsResponder { inner: Mutex::new(SlotInner::default()) }));
        slot.lock().headers = headers;
        slot
    }

    fn return_slot(&self, slot: Arc<HsResponder>) {
        // Only reuse when .NET no longer references it (it drops its Arc before waking us).
        if Arc::strong_count(&slot) == 1 {
            // Never keep our own task's waker inside the connection state (would be a cycle).
            slot.lock().waker = None;
            self.cache().slot = Some(slot);
        }
    }

    fn recycle_headers(&self, mut headers: HeaderMap) {
        headers.clear();
        let mut cache = self.cache();
        if cache.spare_headers.as_ref().map_or(true, |h| h.capacity() < headers.capacity()) {
            cache.spare_headers = Some(headers);
        }
    }
}

/// rustls server configuration (aws-lc-rs provider, TLS 1.2 + 1.3) from PEM certificate chain and key.
fn tls_config(cert_pem: &[u8], key_pem: &[u8]) -> Result<rustls::ServerConfig, Box<dyn std::error::Error>> {
    use rustls::pki_types::{pem::PemObject, CertificateDer, PrivateKeyDer};
    let certs = CertificateDer::pem_slice_iter(cert_pem).collect::<Result<Vec<_>, _>>()?;
    if certs.is_empty() {
        return Err("no certificate in PEM".into());
    }
    let key = PrivateKeyDer::from_pem_slice(key_pem)?;
    let config = rustls::ServerConfig::builder_with_provider(Arc::new(rustls::crypto::aws_lc_rs::default_provider()))
        .with_safe_default_protocol_versions()?
        .with_no_client_auth()
        .with_single_cert(certs, key)?;
    Ok(config)
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
enum Protocols {
    Http1,
    Http2,
    Auto,
}

/// Connection settings shared by all runtime modes. HTTP/1-only connections use hyper's
/// http1 builder directly (no preface detection); otherwise hyper-util's auto builder.
struct ConnBuilder {
    protocols: Protocols,
    http1: http1::Builder,
    auto: auto::Builder<TokioExecutor>,
    /// TLS: the protocol is chosen by ALPN, so plain http1/http2 builders are used.
    tls: Option<tokio_rustls::TlsAcceptor>,
    http2: http2::Builder<TokioExecutor>,
}

impl ConnBuilder {
    fn new(config: &Config) -> Self {
        let mut auto = auto::Builder::new(TokioExecutor::new());
        auto.http1()
            .timer(TokioTimer::new())
            .header_read_timeout(None) // see http1_builder
            .half_close(true);
        // HTTP/2 streams are spawned with tokio::spawn, i.e. on the connection's runtime
        // (the worker's own runtime in the per-core modes).
        auto.http2().timer(TokioTimer::new()).max_concurrent_streams(config.h2_max_streams);
        if config.protocols == Protocols::Http2 {
            auto = auto.http2_only();
        }
        let mut http2 = http2::Builder::new(TokioExecutor::new());
        http2.timer(TokioTimer::new()).max_concurrent_streams(config.h2_max_streams);
        Self {
            protocols: config.protocols,
            http1: http1_builder(),
            auto,
            tls: config.tls.clone().map(tokio_rustls::TlsAcceptor::from),
            http2,
        }
    }

    fn is_tls(&self) -> bool {
        self.tls.is_some()
    }

    async fn serve(&self, stream: tokio::net::TcpStream, ctx: Arc<ConnCtx>, watcher: Watcher) {
        let svc = service_fn(move |req| handle(req, ctx.clone()));
        if let Some(acceptor) = &self.tls {
            // The handshake runs on the connection's worker, not on the acceptor.
            let Ok(Ok(tls)) = tokio::time::timeout(TLS_HANDSHAKE_TIMEOUT, acceptor.accept(stream)).await else {
                return;
            };
            let h2 = tls.get_ref().1.alpn_protocol() == Some(b"h2");
            let io = TokioIo::new(tls);
            if h2 {
                let _ = watcher.watch(self.http2.serve_connection(io, svc)).await;
            } else {
                let _ = watcher.watch(self.http1.serve_connection(io, svc)).await;
            }
            return;
        }
        let io = TokioIo::new(stream);
        if self.protocols == Protocols::Http1 {
            let _ = watcher.watch(self.http1.serve_connection(io, svc)).await;
        } else {
            let _ = watcher.watch(self.auto.serve_connection(io, svc)).await;
        }
    }
}

/// HTTP/1 settings shared by all runtime modes.
fn http1_builder() -> http1::Builder {
    let mut builder = http1::Builder::new();
    builder
        .timer(TokioTimer::new())
        // TEMPORARY (benchmarking): hyper <= 1.13 re-creates the header read timer for every
        // request (allocation + tokio timer-driver lock), which can halve throughput.
        // Fixed upstream in hyperium/hyper#4285 (unreleased). TODO: restore the default
        // 30s timeout (slowloris protection) once a release with the fix is out.
        .header_read_timeout(None)
        // Without this hyper does a "detect EOF" read while the request is in flight;
        // the request still references the read buffer, so that read allocates a new
        // 8 KiB buffer per request. We don't propagate disconnects to .NET anyway.
        .half_close(true);
    builder
}

fn new_conn_ctx(handler: Handler, tls: bool, remote: SocketAddr, local: HsSocketAddr) -> Arc<ConnCtx> {
    Arc::new(ConnCtx {
        handler,
        tls,
        id: NEXT_CONNECTION_ID.fetch_add(1, Ordering::Relaxed),
        remote: remote.into(),
        local,
        cache: Mutex::default(),
    })
}

/// Per-core worker runtimes and their active connection counts.
struct Workers {
    handles: Vec<tokio::runtime::Handle>,
    loads: Arc<[AtomicUsize]>,
}

impl Workers {
    fn least_loaded(&self) -> usize {
        // `min_by_key` returns the first minimum, so ties fill workers in order.
        self.loads.iter().enumerate().min_by_key(|(_, l)| l.load(Ordering::Relaxed)).map_or(0, |(i, _)| i)
    }
}

/// Accepts on one thread and hands each connection to the least-loaded worker runtime,
/// where it stays until closed (no work stealing, no per-request thread hops).
async fn accept_loop_balanced(
    listener: TcpListener,
    local_addr: SocketAddr,
    handler: Handler,
    mut shutdown: watch::Receiver<Option<Duration>>,
    workers: Workers,
    builder: Arc<ConnBuilder>,
) {
    let graceful = GracefulShutdown::new();
    let local = HsSocketAddr::from(local_addr);

    loop {
        tokio::select! {
            res = listener.accept() => {
                let (stream, remote) = match res {
                    Ok(x) => x,
                    Err(e) => {
                        eprintln!("[hyper_server] accept error: {e}");
                        tokio::time::sleep(Duration::from_millis(10)).await;
                        continue;
                    }
                };
                let _ = stream.set_nodelay(true);
                // Deregister from the acceptor; the worker registers it with its own reactor.
                let Ok(stream) = stream.into_std() else { continue };

                let i = workers.least_loaded();
                workers.loads[i].fetch_add(1, Ordering::Relaxed);
                let loads = workers.loads.clone();
                let watcher = graceful.watcher();
                let builder = builder.clone();
                let ctx = new_conn_ctx(handler, builder.is_tls(), remote, local);

                workers.handles[i].spawn(async move {
                    if let Ok(stream) = tokio::net::TcpStream::from_std(stream) {
                        builder.serve(stream, ctx, watcher).await;
                    }
                    loads[i].fetch_sub(1, Ordering::Relaxed);
                });
            }
            _ = shutdown.changed() => break,
        }
    }
    let timeout = (*shutdown.borrow()).unwrap_or(Duration::ZERO);

    drop(listener);
    tokio::select! {
        _ = graceful.shutdown() => {}
        _ = tokio::time::sleep(timeout) => {}
    }
}

async fn accept_loop(
    listener: TcpListener,
    local_addr: SocketAddr,
    handler: Handler,
    mut shutdown: watch::Receiver<Option<Duration>>,
    builder: Arc<ConnBuilder>,
) {
    let graceful = GracefulShutdown::new();
    let local = HsSocketAddr::from(local_addr);

    loop {
        tokio::select! {
            res = listener.accept() => {
                let (stream, remote) = match res {
                    Ok(x) => x,
                    Err(e) => {
                        eprintln!("[hyper_server] accept error: {e}");
                        tokio::time::sleep(Duration::from_millis(10)).await;
                        continue;
                    }
                };
                let _ = stream.set_nodelay(true);

                let ctx = new_conn_ctx(handler, builder.is_tls(), remote, local);
                let watcher = graceful.watcher();
                let builder = builder.clone();
                tokio::spawn(async move { builder.serve(stream, ctx, watcher).await });
            }
            // Shutdown requested, or the server handle is gone (sender dropped).
            _ = shutdown.changed() => break,
        }
    }
    let timeout = (*shutdown.borrow()).unwrap_or(Duration::ZERO);

    drop(listener);
    tokio::select! {
        _ = graceful.shutdown() => {}
        _ = tokio::time::sleep(timeout) => {}
    }
}

async fn handle(req: Request<Incoming>, ctx: Arc<ConnCtx>) -> Result<Response<Full<Bytes>>, Infallible> {
    let (mut parts, body) = req.into_parts();

    // PoC: request body is fully buffered before being handed to .NET.
    let body = match read_body(body).await {
        Ok(b) => b,
        Err(_) => return Ok(simple(StatusCode::BAD_REQUEST)),
    };

    let slot = ctx.take_slot();

    // Everything holding raw pointers lives in this block only (keeps the future Send).
    {
        let protocol: &[u8] = match parts.version {
            Version::HTTP_10 => b"HTTP/1.0",
            Version::HTTP_2 => b"HTTP/2",
            _ => b"HTTP/1.1",
        };
        let mut headers: SmallVec<[HsHeader; INLINE_HEADERS]> = parts
            .headers
            .iter()
            .map(|(n, v)| HsHeader { name: HsStr::new(n.as_str().as_bytes()), value: HsStr::new(v.as_bytes()) })
            .collect();
        // HTTP/2 carries the host in the :authority pseudo-header (part of the URI).
        if parts.version == Version::HTTP_2 && !parts.headers.contains_key(HOST) {
            if let Some(authority) = parts.uri.authority() {
                headers.push(HsHeader { name: HsStr::new(b"host"), value: HsStr::new(authority.as_str().as_bytes()) });
            }
        }

        let request = HsRequest {
            method: HsStr::new(parts.method.as_str().as_bytes()),
            path: HsStr::new(parts.uri.path().as_bytes()),
            query: HsStr::new(parts.uri.query().unwrap_or("").as_bytes()),
            protocol: HsStr::new(protocol),
            headers: headers.as_ptr(),
            headers_len: headers.len(),
            body: HsStr::new(&body),
            connection_id: ctx.id,
            remote_addr: ctx.remote,
            local_addr: ctx.local,
            scheme: HsStr::new(if ctx.tls { b"https" } else { b"http" }),
        };

        let responder = Arc::into_raw(slot.clone()) as *mut HsResponder;
        (ctx.handler.callback)(ctx.handler.user_data, &request, responder);
    }

    // The request is fully copied by .NET now. Release everything that points into
    // hyper's read buffer, otherwise hyper must allocate a fresh buffer while we wait.
    ctx.recycle_headers(mem::take(&mut parts.headers));
    drop(parts);
    drop(body);

    let response = WaitResponse(&slot).await;
    ctx.return_slot(slot);
    Ok(response)
}

struct WaitResponse<'a>(&'a HsResponder);

impl Future for WaitResponse<'_> {
    type Output = Response<Full<Bytes>>;

    fn poll(self: Pin<&mut Self>, cx: &mut Context<'_>) -> Poll<Self::Output> {
        let mut inner = self.0.lock();
        if let Some(resp) = inner.response.take() {
            return Poll::Ready(resp);
        }
        match &inner.waker {
            Some(w) if w.will_wake(cx.waker()) => {}
            _ => inner.waker = Some(cx.waker().clone()),
        }
        Poll::Pending
    }
}

/// Collects the request body. No allocation for empty bodies, zero-copy for
/// single-chunk bodies (a slice of hyper's read buffer).
async fn read_body(mut body: Incoming) -> Result<Bytes, hyper::Error> {
    if body.is_end_stream() {
        return Ok(Bytes::new());
    }
    let mut first = Bytes::new();
    let mut rest: Option<BytesMut> = None;
    while let Some(frame) = body.frame().await {
        let Ok(data) = frame?.into_data() else { continue }; // trailers are ignored
        if let Some(buf) = rest.as_mut() {
            buf.extend_from_slice(&data);
        } else if first.is_empty() {
            first = data;
        } else {
            let hint = body.size_hint().lower() as usize;
            let mut buf = BytesMut::with_capacity(first.len() + data.len() + hint);
            buf.extend_from_slice(&first);
            buf.extend_from_slice(&data);
            rest = Some(buf);
        }
    }
    Ok(rest.map_or(first, BytesMut::freeze))
}

/// Common response header values are served from static memory (no allocation).
fn header_value(bytes: &[u8]) -> Option<HeaderValue> {
    const COMMON: &[&str] = &[
        "text/plain; charset=utf-8",
        "application/json; charset=utf-8",
        "text/html; charset=utf-8",
        "application/problem+json",
        "application/json",
        "text/plain",
        "text/html",
        "no-cache",
        "no-store",
        "nosniff",
        "keep-alive",
        "close",
        "gzip",
        "br",
    ];
    for s in COMMON {
        if s.as_bytes() == bytes {
            return Some(HeaderValue::from_static(s));
        }
    }
    HeaderValue::from_bytes(bytes).ok()
}

fn parse_usize(b: &[u8]) -> Option<usize> {
    if b.is_empty() || b.len() > 19 || !b.iter().all(u8::is_ascii_digit) {
        return None;
    }
    Some(b.iter().fold(0usize, |a, d| a * 10 + (d - b'0') as usize))
}

fn simple(status: StatusCode) -> Response<Full<Bytes>> {
    let mut r = Response::new(Full::new(Bytes::new()));
    *r.status_mut() = status;
    r
}
