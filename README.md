# hyper-dotnet

ASP.NET Core Minimal API running on [hyper](https://hyper.rs) (Rust) instead of Kestrel, via a custom `IServer`
implementation and a small C ABI.

```
hyper-server/                 Rust cdylib: hyper 1.x + tokio + rustls, C ABI (hs_start[_ex] / hs_respond / hs_stop)
  examples/serve.rs           pure-Rust server on the same FFI layer (baseline, no .NET)
  examples/load.rs            dependency-free keep-alive load generator (latency percentiles, idle mode)
  examples/alloc_bench.rs     counts Rust-side heap allocations per request
src/HelloHyper/
  Program.cs                  Minimal API + builder.WebHost.UseHyper()
  Hyper/HyperServer.cs        IServer: address binding, start/stop, context pool, inline dispatch, diagnostic modes
  Hyper/HyperHttpContext.cs   pooled request context: IFeatureCollection + IHostContextContainer + features
  Hyper/Buffers.cs            pooled response PipeWriter/Stream and request body Stream
  Hyper/KnownStrings.cs       interning of methods, header names and header values
  Hyper/Native.cs             P/Invoke (LibraryImport), ref struct interop types, [UnmanagedCallersOnly] callback
  Diagnostics.cs              /_stats endpoint (--stats=true): allocations, GC pauses, CPU, thread pool, memory
  Json.cs                     records + source-generated JSON context (Native AOT compatible)
Dockerfile                    Linux image: the app (JIT and Native AOT builds, hyper or Kestrel) + the pure-Rust baseline
bench/bench.sh                containerized wrk benchmark (Linux), see below
bench/profile.sh              perf (cpu-clock) profile of the server under wrk load, with .NET JIT symbols
```

## Running

Requirements: .NET 10 SDK and a Rust toolchain. `dotnet build` runs `cargo build --release` automatically
and copies the native library next to the app.

```sh
cd src/HelloHyper
dotnet run -c Release -- --urls http://localhost:5080
curl -i http://localhost:5080/plaintext          # server: hyper (aspnet-rust)
```

In a container (Docker or Podman):

```sh
podman build -t localhost/hyper-dotnet:latest .
podman run --rm -p 7878:7878 localhost/hyper-dotnet:latest                    # hyper
podman run --rm -p 7878:7878 localhost/hyper-dotnet:latest --server=kestrel   # Kestrel
# Native AOT, Rust library statically linked into the executable (or /app-aot-dyn/HelloHyper with the .so)
podman run --rm -p 7878:7878 --entrypoint /app-aot/HelloHyper localhost/hyper-dotnet:latest --urls=http://0.0.0.0:7878
```

HTTPS (rustls with aws-lc-rs; ALPN offers `h2` and `http/1.1`): an `https://` URL plus a certificate, either
`HyperServerOptions.ServerCertificate` (`X509Certificate2` with an exportable RSA/ECDSA key) or PEM files
(`CertificatePath` / `CertificateKeyPath`). The sample app takes Kestrel's settings
`Kestrel:Certificates:Default:Path` / `KeyPath` for both servers; the container image has a self-signed certificate:

```sh
podman run --rm -p 7878:7878 -e Kestrel__Certificates__Default__Path=/certs/cert.pem \
    -e Kestrel__Certificates__Default__KeyPath=/certs/key.pem localhost/hyper-dotnet:latest --urls=https://0.0.0.0:7878
curl -k https://localhost:7878/plaintext
```

Using it in an app: `builder.WebHost.UseHyper()` replaces Kestrel; `app.UseHyperDispatch()` (after routing, i.e. any
user middleware with `WebApplication`) lets adaptive dispatch move requests of demoted endpoints to the thread pool
right after routing, which also covers paths never seen before (e.g. unique slugs).

Endpoints: `GET /plaintext` (`Hello, World!`), `GET /`, `GET /hello/{name}` (JSON), `POST /greet` (JSON body),
`GET /boom` (unhandled exception → 500), `GET /block/{ms}` (synchronously blocking, to exercise dispatch modes).

### Options

| option | effect |
|---|---|
| `--server=kestrel` | stock Kestrel instead of hyper (for comparison) |
| `--server=kestrel --kestrel-adaptive=true` | sample app: adds `app.UseAdaptiveInlineDispatch()` (adaptive protection for Kestrel's inline mode) |
| `--server=kestrel --kestrel-inline=true` | Kestrel with `UnsafePreferInlineScheduling` (application on socket I/O threads); combine with `DOTNET_SYSTEM_NET_SOCKETS_INLINE_COMPLETIONS=1`; `--kestrel-ioqueues=N` sets `IOQueueCount` |
| `-p:PublishAot=true -r <rid>` | Native AOT publish; add `-p:HyperStaticLink=true` to link the Rust static library into the executable (`DirectPInvoke`, no `dlopen`); linux-x64 targets `x86-64-v3` (AVX2) by default |
| `--hyper-dispatch=adaptive` | **default**: requests run inline on hyper threads; endpoints whose requests keep holding hyper threads move to the thread pool (exponential re-probing) |
| `--hyper-dispatch=inline` (`--hyper-inline=true`) | always inline until the first real await (fastest; blocking code stalls hyper) |
| `--hyper-dispatch=threadpool` | every request is queued to the .NET thread pool |
| `--hyper-dispatch-middleware=false` | sample app: do not add `app.UseHyperDispatch()` |
| `--stats=true` | expose `GET /_stats` |
| `--hyper-diag=raw` | benchmark only: the .NET callback answers statically (FFI + Rust glue cost) |
| `--hyper-diag=context` | benchmark only: pooled context + response, no ASP.NET Core pipeline |
| `--short-circuit=true` | benchmark only: `/plaintext` is answered by the first middleware (no endpoint) |
| `HYPER_RUNTIME=auto` | default: `per-core` when HTTP/2 is enabled (`HYPER_PROTOCOLS=http2\|auto`, so also for TLS by default), `shared` for HTTP/1 only |
| `HYPER_RUNTIME=shared` | one multi-threaded work-stealing tokio runtime |
| `HYPER_RUNTIME=per-core` | thread-per-core: an acceptor hands each connection to the single-threaded tokio runtime with the fewest connections (all platforms) |
| `HYPER_RUNTIME=per-core-reuseport` | thread-per-core with one `SO_REUSEPORT` listener per worker (Unix) |
| `HYPER_PIN=1` | per-core modes: pin worker i to the i-th allowed CPU |
| `HYPER_PROTOCOLS=http1\|http2\|auto` | cleartext: `http1` (default); `http2`: HTTP/2 with prior knowledge (h2c); `auto`: detect the HTTP/2 preface per connection (~5% slower on HTTP/1). TLS: the protocols offered via ALPN (default `auto` = `h2` + `http/1.1`) |
| `HYPER_H2_MAX_STREAMS=N` | HTTP/2 max concurrent streams per connection (default 100, like Kestrel) |
| `HYPER_WORKERS=N`, `HYPER_BACKLOG=N` | number of hyper workers (default: one per CPU), listen backlog (default 1024; Kestrel: 512; capped by `net.core.somaxconn`) |
| `HYPER_GLOBAL_QUEUE_INTERVAL`, `HYPER_EVENT_INTERVAL`, `HYPER_MAX_IO_EVENTS` | tokio scheduler knobs (defaults are fine, see results) |

## Benchmarks

`bench/bench.sh` follows the approach of [volga-benchmark](https://github.com/RomanEmreis/volga-benchmark):
the server and `wrk` run in separate Linux containers on a private network, on non-overlapping CPU sets
(SMT siblings kept together), with no host port forwarding. Targets are interleaved round by round. Per target
it reports throughput, latency, server CPU per request (cgroup, user/sys) and, for .NET, allocations, GC and
thread pool work items from `/_stats`.

```sh
bash bench/bench.sh --engine podman                       # builds images, default targets
bash bench/bench.sh --engine podman --no-build --rounds 2 --duration 8s --warmup-duration 5s \
    --targets "kestrel hyper-inline hyper-inline+percore pure-hyper+percore"
bash bench/bench.sh --engine podman --no-build --background "/block/20 32" \
    --targets "kestrel hyper hyper-inline hyper-adaptive"    # with blocking requests next to the measured ones
bash bench/bench.sh --engine podman --no-build --background "/block/20/x{rand} 32" \
    --targets "kestrel hyper-adaptive hyper-adaptive+nomw"    # blocking requests with unique paths
bash bench/bench.sh --engine podman --no-build --protocol h2 --connections 64 --streams 16 \
    --targets "kestrel hyper-adaptive+percore+pin"            # HTTP/2 (h2c) with h2load
bash bench/bench.sh --engine podman --no-build --protocol h2 --connections 64 --streams 16 --rate 150000 \
    --targets "kestrel hyper-adaptive+percore+pin"            # constant rate: compare CPU and latency at equal load
bash bench/bench.sh --engine podman --no-build --tls --protocol h2 --connections 64 --streams 16 \
    --targets "kestrel hyper-adaptive"                         # HTTPS (ALPN h2); without --protocol h2: HTTP/1.1
```

Load generators (`bench/wrk.Dockerfile`): `wrk` (HTTP/1.1, closed loop), `wrk2` (HTTP/1.1 with `--rate`: constant
rate, latency corrected for coordinated omission; built against LuaJIT 2.1, the bundled 2.0 crashes on musl) and
nghttp2's `h2load` (`--protocol h2`; prior-knowledge h2c, `--rate` maps to `--rps` per connection). With
`--protocol h2` the servers are started with `HYPER_PROTOCOLS=http2` / `Kestrel__EndpointDefaults__Protocols=Http2`
(Kestrel cannot detect HTTP/2 without TLS, so the endpoint is HTTP/2-only). With `--tls` all servers use the
image's self-signed ECDSA P-256 certificate (`/certs`) and their default protocols (ALPN); the load generators offer a
single TLS 1.3 cipher suite (`--tls-cipher`, default `TLS_AES_128_GCM_SHA256`), otherwise servers pick different ones
(Kestrel/OpenSSL: AES-256-GCM, rustls: AES-128-GCM).

Targets: `kestrel`, `kestrel-inline` (Kestrel's inline scheduling + inline socket completions), `kestrel-inline-adaptive`, `hyper` (thread pool dispatch), `hyper-inline`, `hyper-adaptive`, `pure-hyper`, `hyper-raw`, `hyper-ctx`, Native AOT `kestrel-aot`,
`hyper-aot`, `hyper-inline-aot` (static Rust), `hyper-inline-aot-dyn` (Rust `.so`), `volga` (calibration, needs
the volga-benchmark image). Modifiers: `+percore`, `+shared`, `+reuseport`, `+pin`, `+workers-N`, `+backlog-N`, `+gqi-N`, `+ei-N`,
`+ioev-N`, `+wks`, `+nodatas`, `+gen0-64m`, `+short`, `+nomw`, `+env-KEY=VALUE`.

Profiling (`bash bench/profile.sh hyper-inline 8`) samples the server with perf in a privileged container that shares
its PID namespace; .NET JIT frames are resolved via `DOTNET_PerfMapEnabled=3` (W^X disabled for the run).

Other tools:

```sh
cargo run --release --example alloc_bench --manifest-path hyper-server/Cargo.toml   # Rust allocations per request
hyper-server/target/release/examples/load 127.0.0.1:5080 /plaintext 64 10            # quick local load test
```

## Results

Linux containers (Podman on WSL2, Intel Core Ultra 7 165H), server on 12 logical CPUs, `wrk` on 10,
256 connections, `GET /plaintext`, medians of 2 interleaved rounds. Absolute numbers depend heavily on the machine
state (volga-benchmark measured ~350k req/s in the same session), so compare rows, not sessions.

Where the CPU goes per request (shared tokio runtime, each row adds one layer):

| target | adds | CPU / request | req/s |
|---|---|---|---|
| `pure-hyper` | Rust only | 22.0 µs | 392k |
| `hyper-raw` | .NET callback over FFI, static reply | 24.6 µs (+2.6) | 357k |
| `hyper-ctx` | request copy into pooled context, response encoding | 27.7 µs (+3.1) | 343k |
| `hyper-inline+short` | ASP.NET Core hosting, `HttpContext`, routing | 39.4 µs (+11.5) | 265k |
| `hyper-inline` | Minimal API endpoint (`Results.Text`) | 45.0 µs (+5.6) | 236k |
| `kestrel+short` / `kestrel` | everything, Kestrel | 32.6 / 33.2 µs (endpoint +0.6) | 269k / 273k |

Experiments:

| variant | result |
|---|---|
| `+percore` (thread-per-core) | throughput gains vary between runs and machine states: pure-hyper +14–43%, hyper-inline 0–22%; p50 drops, but p99 grows to 9–15 ms |
| `+pin` | pure-hyper +20% over unpinned per-core (439k, 22.0 µs CPU); no effect with .NET; p99 stays high |
| balanced acceptor vs `+reuseport` | same p99: the tail is not caused by uneven connection hashing |
| `+backlog-4096` | no effect (persistent connections) |
| `+nodatas`, `+gen0-64m` | gen0 collections drop from ~460 to 13–40 per run, CPU per request unchanged; memory grows to 229 / 101 MB |
| `+wks` | slightly better (40.2 µs, 266k), within noise |
| thread pool dispatch vs inline | 1.00 vs 0.00 thread pool work items per request, almost the same CPU on Linux |

The layer table above is only indicative: kernel cost is not constant per layer (see profiling below), so
subtracting rows overstates the cost of the upper layers.

Profile (perf, `bench/profile.sh`), µs per request derived from sample shares and measured CPU per request:

| | kernel w/o wakeups | waking `wrk` | JIT (managed) | hyper + tokio | CoreCLR | libc + ld |
|---|---|---|---|---|---|---|
| pure-hyper | 12.7 | 4.1 | — | 4.2 | — | 0.9 |
| hyper-inline | 15.5 | 8.3 | 9.8 | 6.7 | 1.4 | 2.1 |
| Kestrel | 13.8 | 4.1 | 11.1 (incl. transport) | — | 2.9 | 1.2 |

Takeaways:

- The largest kernel item for every server is `writev`/`send` of the response: on the same host the server's
  syscall delivers the packet to `wrk` and wakes its thread (IPI, expensive in a VM). The slower the server, the more
  often `wrk` threads sleep, so this cost grows with lower throughput (8.3 vs 4.1 µs). This is an artifact of
  co-located client and server; it inflates differences between servers.
- Managed code on top of hyper (pipeline + bridge, 9.8 µs) is not more expensive than Kestrel's managed code
  including its transport (11.1 µs).
- The gap is in the native layer: 6.7 µs next to .NET vs 4.2 µs in the pure-Rust server, spread over all hyper/tokio
  functions (cache/TLB effects of sharing a thread with the CLR), plus `__tls_get_addr`: a `dlopen`ed Rust library
  uses the general-dynamic TLS model, so tokio's thread-local accesses are slower than in an executable.
- Thread-per-core helps pure hyper most. Its p99 problem persists with balanced assignment and CPU pinning;
  the working hypothesis is the hybrid (P/E core) CPU under virtualization, where a pinned worker on a slow vCPU
  cannot shed load without work stealing. Needs a homogeneous bare-metal Linux run.
- GC is not the bottleneck: 13 vs 460 gen0 collections per run give the same CPU per request.
- Memory: hyper-inline ~40 MB vs Kestrel ~53–61 MB; pure hyper ~6 MB.
- Rust-side allocations per keep-alive request: 1 (copy of the response body).

Current results, JIT vs Native AOT (same session, 3 rounds; .NET allocations per request: hyper 1115 B, Kestrel ~1100 B):

| target | req/s | p99 | CPU / request (user + sys) | memory |
|---|---|---|---|---|
| `kestrel` (JIT) | 278k | 2.8 ms | 33.1 µs (15.9 + 17.2) | 55 MB |
| `kestrel-aot` | 274k | 3.2 ms | 34.7 µs (17.5 + 17.2) | 50 MB |
| `hyper-inline` (JIT) | 274k | 2.5 ms | 38.1 µs (17.1 + 21.0) | 39 MB |
| `hyper-inline-aot` (static Rust) | 237k | 3.3 ms | 45.1 µs (21.2 + 23.6) | 23 MB |
| `hyper-inline+percore+pin` (JIT) | **326k** | 3.1 ms | 34.6 µs (16.3 + 18.3) | 37 MB |
| `hyper-inline-aot+percore+pin` | 286k | 3.3 ms | 40.3 µs (19.8 + 20.5) | 21 MB |

- Best configuration: JIT + thread-per-core + pinning: **+17% req/s over Kestrel**, user CPU on par with Kestrel,
  ~4.5% more total CPU per request, similar p99, ~1/3 less memory.
- Bridge work that got there (vs. the first AOT measurements: 41.3 → 38.1 µs shared, 37.4 → 34.6 µs per-core):
  response headers with fields for Content-Type/Content-Length (no hashing, no number formatting), request headers
  kept as raw bytes and materialized lazily, a fast path for our own features in `IFeatureCollection`, an abstract
  dispatcher class instead of an interface, a synchronous completion path without an async state machine (restoring
  the thread's `ExecutionContext` so `AsyncLocal`s such as `Activity.Current` do not leak between requests on hyper
  threads), and a per-thread context cache instead of a concurrent queue.
- Native AOT costs CPU for both servers (no Dynamic PGO: interface and generic virtual dispatch —
  `RhpInterfaceDispatch1`, `GVMLookupForSlot` — dominate the managed profile), more for hyper. Targeting AVX2
  (`x86-64-v3`) instead of the default baseline ISA narrows the gap. Static linking removes `__tls_get_addr` and
  P/Invoke stubs (~2 µs and ~5% req/s vs the AOT build that loads the `.so`). AOT halves memory (hyper 21–23 MB).

Thread pool dispatch (the safe default, `hyper` without inline):

- tokio scheduler knobs (`global_queue_interval`, `event_interval`) change results by ±3–4% (noise); fewer tokio
  workers is clearly worse (in this mode tokio threads carry most kernel work: reads and response writes).
- Thread pool dispatch + per-core runtimes is worse (remote wake of a single-threaded runtime per response).
- The .NET thread pool and tokio compete for the same CPUs: thread pool workers spinning for work take CPU from
  tokio. `DOTNET_ThreadPool_UnfairSemaphoreSpinLimit=20` keeps req/s (247k) with ~9% less CPU per request
  (43.0 → 39.3 µs) and a better p99 (3.8 → 2.9 ms); `=1000` halves hyper's throughput while it slightly helps Kestrel.
- Remaining gap vs Kestrel (~8% req/s, ~5 µs CPU): one extra cross-thread wake per request, because the response
  must go back to hyper's connection task, while Kestrel's thread pool thread writes to the socket itself.

Adaptive dispatch (the default). A: `/plaintext` only, 3 rounds. B: plus 32 connections of `GET /block/20`
(`Thread.Sleep(20)`); C: plus 32 connections of `GET /block/20/x{rand}` (every path unique), 2 rounds each.
Same session:

| target | A: req/s | A: p99 | A: CPU / request | B: `/plaintext` | C: `/plaintext` |
|---|---|---|---|---|---|
| `kestrel` | 268k | 2.9 ms | 33.6 µs | 48k, p99 42 ms | 41k, p99 47 ms |
| `hyper` (thread pool) | 242k | 6.9 ms | 43.8 µs | | |
| `hyper-inline` | 278k | 2.5 ms | 38.0 µs | | |
| `hyper-adaptive` | 262k | 2.6 ms | 40.1 µs | **239k**, p99 12 ms | **265k**, p99 8.5 ms |
| `hyper-adaptive+nomw` | | | | | 95k, p99 40 ms |
| `hyper-adaptive+percore+pin` | **312k** | 3.1 ms | **36.4 µs** | **304k**, p99 17 ms | **314k**, p99 16 ms |

- Blocking requests are demoted to the thread pool (back-off 1 s, 2 s, 4 s, 8 s ...) while fast requests stay inline,
  unaffected by the thread pool starvation that drags Kestrel down to ~40–50k req/s. The blocking endpoint itself is
  served at the same rate as on Kestrel (~800–900 req/s).
- Statistics are kept per endpoint (identity of the routed `Endpoint`); before routing the decision uses
  (method, path) with ID-like segments (numbers, GUIDs, long hex) collapsed, and each path key remembers its endpoint.
  Unique paths (C) need `app.UseHyperDispatch()`: without it they always start inline (95k).
- Robustness: JIT time on the current thread is subtracted, samples overlapping a GC are dropped, the window
  (32 samples, 24 slow) is larger than the number of hyper workers so process-wide stalls cannot demote by themselves.
- The synchronous completion path also invokes OnStarting/OnCompleted callbacks synchronously (ASP.NET Core registers
  one on almost every request to dispose the request services scope) and only awaits when one is really async.
- Thread-per-core with pinning combines well with adaptive dispatch: +16.5% req/s over Kestrel with p99 close to
  Kestrel's; under blocking load its p99 is higher (a request that runs inline before demotion stalls its core).

Kestrel's own inline mode (`UnsafePreferInlineScheduling = true` + `DOTNET_SYSTEM_NET_SOCKETS_INLINE_COMPLETIONS=1`,
0 thread pool work items per request, like `hyper-inline`). A: `/plaintext`, 3 rounds; B: plus `/block/20` x32:

| target | A: req/s | A: p99 | A: CPU / request | A: memory | B: `/plaintext` | B: memory |
|---|---|---|---|---|---|---|
| `kestrel` | 265k | 2.9 ms | 34.1 µs | 56 MB | 54k, p99 43 ms | 65 MB |
| `kestrel-inline` | **334k** | 3.8 ms | **34.5 µs** | 62 MB | 45k, p99 62 ms | 97 MB |
| `hyper-inline` | 268k | 2.5 ms | 39.0 µs | 39 MB | | |
| `hyper-adaptive` | 269k | 2.5 ms | 39.8 µs | 40 MB | 253k, p99 7.3 ms | 47 MB |
| `hyper-adaptive+percore+pin` | 315k | **3.1 ms** | 35.9 µs | **39 MB** | **305k**, p99 17 ms | 44 MB |

- In steady state Kestrel's inline mode is the fastest configuration measured: ~6% more req/s than the best hyper
  setup at ~4% less CPU per request (its I/O threads are .NET's own epoll threads; no FFI, no second runtime).
- hyper keeps a better p99 and ~1/3 less memory, and it is safe by default: with blocking endpoints Kestrel's inline
  mode collapses like `hyper-inline` would (I/O threads blocked), while adaptive dispatch keeps the fast endpoint at
  ~250–305k req/s (~6×).
- The post-routing half of adaptive dispatch is server-agnostic: `UseAdaptiveInlineDispatch()` measures the
  synchronous part of each endpoint on non-thread-pool threads and moves demoted endpoints to the thread pool.

Inline vs inline, adaptive vs adaptive (two sessions, 3 rounds each, the second with reversed target order; the first
round of the first targets is consistently slower, medians shown). B: plus `/block/20` x32:

| target | A: req/s (s1 / s2) | A: CPU / request (s1 / s2) | A: p99 (s1 / s2) | memory | B: `/plaintext` |
|---|---|---|---|---|---|
| `kestrel` | — / 297k | — / 31.7 µs | — / 2.7 ms | 56 MB | |
| `kestrel-inline` | 315k / 318k | 36.2 / 35.4 µs | 4.5 / 5.0 ms | 56–73 MB | 36k, p99 71 ms |
| `kestrel-inline-adaptive` | 293k / 317k | 38.6 / 35.7 µs | 4.6 / 4.7 ms | 55–59 MB | **269k**, p99 16 ms |
| `hyper-inline+percore+pin` | **324k / 319k** | **34.8 / 34.9 µs** | **3.1 / 4.2 ms** | **38 MB** | 38k, p99 62 ms |
| `hyper-adaptive+percore+pin` | 308k / 302k | 36.8 / 37.3 µs | 3.4 / 4.5 ms | 38–39 MB | 262k, p99 17 ms |

- Inline against inline, hyper with thread-per-core and pinning is on par with Kestrel's inline mode (+0–3% req/s,
  ~1 µs less CPU per request, lower p99, ~1/3–1/2 less memory). The difference is within session-to-session noise.
- Adaptive dispatch works the same way for Kestrel as a middleware (269k vs 36k req/s on the fast endpoint with
  blocking requests next to it). Its steady-state cost is ~0–7% req/s for both servers.
- So the safety mechanism is not hyper-specific; what remains specific to hyper is the lower memory footprint and
  slightly better tails at the same throughput.

On Windows (load generator on the same machine, loopback) 70–80% of server CPU per request is kernel time for every
server, and tokio's AFD-based readiness I/O costs a few µs more kernel time than Kestrel's IOCP, so Kestrel leads in
throughput there; hyper has better latency tails and lower memory.

### HTTP/2 (h2c)

`--protocol h2`, h2load with 64 connections × 16 streams, `GET /plaintext`, 2 rounds of 8 s each. Closed loop:

| target | req/s | p50 | p99 | CPU / request | memory |
|---|---|---|---|---|---|
| `kestrel` | 273k | 1.7 ms | 7.6 ms | 23.4 µs (sys 5.7) | 91 MB |
| `kestrel-inline` | 243k | 1.9 ms | 9.9 ms | 34.8 µs | 96 MB |
| `hyper` (shared runtime, thread pool) | 187k | 3.6 ms | 14.5 ms | 49.5 µs | 66 MB |
| `hyper-inline` (shared runtime) | 219k | 2.8 ms | 13.2 ms | 41.6 µs | 43 MB |
| `hyper-adaptive` (shared runtime) | 235k | 2.5 ms | 10.6 ms | 38.6 µs | 43 MB |
| `hyper-inline+percore+pin` | **306k** | **1.6 ms** | **5.8 ms** | **17.9 µs (sys 2.2)** | **40 MB** |
| `pure-hyper` | 306k | 1.5 ms | 6.9 ms | 24.6 µs | 10 MB |
| `pure-hyper+percore+pin` | 340k | 1.5 ms | 3.1 ms | 8.8 µs | 7 MB |

Above ~300k req/s h2load itself is the limit (thread-per-core hyper uses ~5.5 of its 12 CPUs), so at a constant rate
(`--rate`, h2load `--rps`):

| target | 100k: p99 | 100k: CPU / req | 150k: p99 | 150k: CPU / req | 250k: achieved | 250k: p99 | 250k: CPU / req |
|---|---|---|---|---|---|---|---|
| `kestrel` | 3.9 ms | 23.1 µs | 5.8 ms | 28.0 µs | 244k | 8.9 ms | 24.9 µs |
| `kestrel-inline` | 3.1 ms | 29.7 µs | | | | | |
| `hyper-adaptive` (shared runtime) | 3.3 ms | 37.2 µs | 10.5 ms | 49.5 µs | 217k | 12.6 ms | 41.8 µs |
| `hyper-adaptive+percore+pin` | **1.5 ms** | **13.4 µs** | **2.8 ms** | 18.3 µs | **250k** | **5.4 ms** | 19.1 µs |
| `hyper-inline+percore+pin` | | | 3.2 ms | **17.2 µs** | 250k | 7.1 ms | 20.0 µs |
| `pure-hyper+percore+pin` | | | 2.4 ms | 9.0 µs | 250k | 4.4 ms | 9.6 µs |

- With thread-per-core, HTTP/2 on hyper needs **35–40% less CPU per request than Kestrel** at the same rate, with
  half the p99 and less than half the memory. A connection and all its streams stay on one thread: hyper spawns a task
  per stream onto the connection's own single-threaded runtime, the h2 connection state is never contended, and
  responses of many streams are flushed together (2–3 µs of kernel time per request vs ~6 for Kestrel).
- On the shared (work-stealing) runtime it is the opposite: stream tasks are stolen by other workers, every response
  wakes the connection task across threads and contends on the h2 connection lock (38–50 µs per request).
  Hence the runtime default (`HYPER_RUNTIME=auto`): thread-per-core when HTTP/2 is enabled, shared for HTTP/1 only.
- Kestrel's inline scheduling does not help HTTP/2 (streams are dispatched to the thread pool anyway; more CPU).
- The same rates over HTTP/1.1 (wrk2, 256 connections, 100k req/s): `kestrel` 47.5 µs/req, p99 3.1 ms;
  `hyper-adaptive` 44.0 µs, p99 2.9 ms; `hyper-adaptive+percore+pin` 56.5 µs, p99 9.8 ms (below saturation every
  pinned core wakes up for almost every request). With multiplexing the per-request cost drops 2–4×.
  wrk2 on this machine cannot generate much more than ~140k req/s (its CPUs are the slower cores).

With the automatic runtime choice (`HYPER_PROTOCOLS=http2` alone selects thread-per-core, without pinning), another
session, 2 rounds:

| target | closed loop: req/s | p99 | CPU / req | 150k req/s: p99 | CPU / req | memory |
|---|---|---|---|---|---|---|
| `kestrel` | 270k | 7.4 ms | 24.5 µs | 3.3 ms | 24.3 µs | 70–85 MB |
| `hyper-adaptive` (auto: per-core) | **306k** | **4.2 ms** | **17.1 µs** | 2.2 ms | 14.7 µs | 36–42 MB |
| `hyper-adaptive+pin` | 298k | 5.1 ms | 18.1 µs | **1.8 ms** | **13.4 µs** | 36–40 MB |
| `hyper-adaptive+shared` | 227k | 11.9 ms | 40.5 µs | 3.2 ms | 36.6 µs | 39–43 MB |

Pinning is optional (and off by default: it assumes the process owns its CPUs); thread-per-core alone gives most of it.

### HTTPS (TLS 1.3, AES-128-GCM)

`--tls`: same certificate and cipher for everyone; Kestrel uses `SslStream` (OpenSSL), hyper rustls (aws-lc-rs). 2 rounds
of 8 s (constant rate: 15 s). hyper's runtime is per-core for all of these by default (`h2` is offered via ALPN).

| target | HTTP/1.1: req/s | p99 | CPU / req | memory | HTTP/2: req/s | p99 | CPU / req | memory |
|---|---|---|---|---|---|---|---|---|
| `kestrel` | 146k | 4.7 ms | 58.5 µs | 102 MB | 159k | 10.8 ms | 38.5 µs | 101 MB |
| `kestrel-inline` | 165k | 7.3 ms | 63.9 µs | 82 MB | | | | |
| `hyper-adaptive` | **189k** | 4.9 ms | **47.4 µs** | **42 MB** | **255k** | **4.5 ms** | **19.1 µs** | **41 MB** |
| `hyper-adaptive+shared` | 173k | 6.0 ms | 49.9 µs | 45 MB | | | | |
| `pure-hyper` | 184k | 3.1 ms | 35.0 µs | 9 MB | 259k | 3.9 ms | 10.1 µs | 9 MB |

HTTP/1.1 is wrk with 256 connections, HTTP/2 h2load with 64 connections × 16 streams (at ~260k req/s h2load's own
TLS is the limit). At a constant rate:

| target | HTTP/1.1, 50k req/s (wrk2): p99 | CPU / req | HTTP/2, 100k req/s: p99 | CPU / req |
|---|---|---|---|---|
| `kestrel` | 3.5 ms | 99.1 µs | 2.7 ms | 31.6 µs |
| `hyper-adaptive` (per-core) | **2.4 ms** | 60.9 µs | **1.4 ms** | **13.5 µs** |
| `hyper-adaptive+shared` | 2.6 ms | **52.2 µs** | | |

- TLS widens the gap: on HTTP/1.1 hyper serves +30% req/s at −20% CPU per request (−40–50% at a constant
  rate), on HTTP/2 +60% req/s at half the CPU per request and less than half the p99; memory is less than half.
- Kestrel's TLS costs ~20–25 µs of user CPU per request on top of plaintext (`SslStream` read/write per request,
  through the async stream stack); rustls inside the connection task costs ~8–10 µs (pure hyper: 35 vs ~25 µs).
- The rustls handshake runs on the connection's worker (10 s timeout), never on the acceptor.

## Known temporary choices

- `header_read_timeout` is disabled (no slowloris protection): hyper ≤ 1.13 re-creates the header read timer for every
  request; fixed upstream in [hyperium/hyper#4285](https://github.com/hyperium/hyper/pull/4285), to be re-enabled
  after the next hyper release.
- `half_close(true)`: hyper does not read the socket while a request is in flight, so client disconnects are only
  noticed when the response is written.

## Limitations

- Request and response bodies are fully buffered: no streaming (SSE, large files).
- TLS: one certificate per listener (no SNI-based selection), no client certificates, no `ITlsConnectionFeature` /
  `ITlsHandshakeFeature`; cleartext HTTP/2 only with prior knowledge (`HYPER_PROTOCOLS`).
- Client disconnects are not reported through `RequestAborted`.
- No upgrade/WebSockets and no trailers.
- With inline dispatch or `per-core`, endpoints that block synchronously block hyper worker threads.
