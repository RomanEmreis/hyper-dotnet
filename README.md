# hyper-dotnet

ASP.NET Core Minimal API running on [hyper](https://hyper.rs) (Rust) instead of Kestrel, via a custom `IServer`
implementation and a small C ABI.

```
hyper-server/                 Rust cdylib: hyper 1.x + tokio, C ABI (hs_start / hs_respond / hs_stop)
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

Endpoints: `GET /plaintext` (`Hello, World!`), `GET /`, `GET /hello/{name}` (JSON), `POST /greet` (JSON body),
`GET /boom` (unhandled exception → 500).

### Options

| option | effect |
|---|---|
| `--server=kestrel` | stock Kestrel instead of hyper (for comparison) |
| `-p:PublishAot=true -r <rid>` | Native AOT publish; add `-p:HyperStaticLink=true` to link the Rust static library into the executable (`DirectPInvoke`, no `dlopen`); linux-x64 targets `x86-64-v3` (AVX2) by default |
| `--hyper-inline=true` | run the ASP.NET Core pipeline directly on hyper worker threads (no thread pool hop) |
| `--stats=true` | expose `GET /_stats` |
| `--hyper-diag=raw` | benchmark only: the .NET callback answers statically (FFI + Rust glue cost) |
| `--hyper-diag=context` | benchmark only: pooled context + response, no ASP.NET Core pipeline |
| `--short-circuit=true` | benchmark only: `/plaintext` is answered by the first middleware (no endpoint) |
| `HYPER_RUNTIME=per-core` | thread-per-core: an acceptor hands each connection to the single-threaded tokio runtime with the fewest connections (all platforms) |
| `HYPER_RUNTIME=per-core-reuseport` | thread-per-core with one `SO_REUSEPORT` listener per worker (Unix) |
| `HYPER_PIN=1` | per-core modes: pin worker i to the i-th allowed CPU |
| `HYPER_WORKERS=N`, `HYPER_BACKLOG=N` | number of hyper workers, listen backlog |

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
```

Targets: `kestrel`, `hyper`, `hyper-inline`, `pure-hyper`, `hyper-raw`, `hyper-ctx`, Native AOT `kestrel-aot`,
`hyper-aot`, `hyper-inline-aot` (static Rust), `hyper-inline-aot-dyn` (Rust `.so`), `volga` (calibration, needs
the volga-benchmark image). Modifiers: `+percore`, `+reuseport`, `+pin`, `+workers-N`, `+backlog-N`, `+wks`, `+nodatas`, `+gen0-64m`,
`+short`.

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

JIT vs Native AOT (same session, 3 rounds; .NET allocations per request: hyper 1115 B, Kestrel 1131 B):

| target | req/s | p99 | CPU / request | memory |
|---|---|---|---|---|
| `kestrel` (JIT) | 273k | 2.7 ms | 32.9 µs | 53 MB |
| `kestrel-aot` | 260k | 2.7 ms | 35.1 µs | 49 MB |
| `hyper-inline` (JIT) | 256k | 2.6 ms | 41.3 µs | 40 MB |
| `hyper-inline-aot` (static Rust) | 238k | 2.7 ms | 45.1 µs | 22 MB |
| `hyper-inline-aot-dyn` (Rust `.so`) | 226k | 3.1 ms | 47.3 µs | 23 MB |
| `hyper-inline+percore+pin` (JIT) | **300k** | 3.9 ms | 37.4 µs | 39 MB |
| `hyper-inline-aot+percore+pin` | 259k | 4.5 ms | 43.7 µs | 22 MB |

- Native AOT costs CPU for both servers (no Dynamic PGO: interface and generic virtual dispatch —
  `RhpInterfaceDispatch1`, `GVMLookupForSlot` — dominate the managed profile), more so for hyper whose bridge goes
  through `IFeatureCollection`. Targeting AVX2 (`x86-64-v3`) instead of the default baseline ISA narrows the gap.
- Static linking removes `__tls_get_addr` (the `.so` uses the general-dynamic TLS model) and P/Invoke stubs:
  ~2 µs and ~5% req/s vs the AOT build that loads the `.so`.
- AOT halves memory: hyper-inline 22 MB vs 40 MB (JIT) vs Kestrel 49–53 MB.
- Best throughput so far: JIT + thread-per-core + pinning, ~10% above Kestrel, at ~14% more CPU per request and a
  higher p99.

On Windows (load generator on the same machine, loopback) 70–80% of server CPU per request is kernel time for every
server, and tokio's AFD-based readiness I/O costs a few µs more kernel time than Kestrel's IOCP, so Kestrel leads in
throughput there; hyper has better latency tails and lower memory.

## Known temporary choices

- `header_read_timeout` is disabled (no slowloris protection): hyper ≤ 1.13 re-creates the header read timer for every
  request; fixed upstream in [hyperium/hyper#4285](https://github.com/hyperium/hyper/pull/4285), to be re-enabled
  after the next hyper release.
- `half_close(true)`: hyper does not read the socket while a request is in flight, so client disconnects are only
  noticed when the response is written.

## Limitations

- Request and response bodies are fully buffered: no streaming (SSE, large files).
- HTTP/1.1 over plain `http://` only: no TLS and no HTTP/2.
- Client disconnects are not reported through `RequestAborted`.
- No upgrade/WebSockets and no trailers.
- With inline dispatch or `per-core`, endpoints that block synchronously block hyper worker threads.
