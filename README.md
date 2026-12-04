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
Dockerfile                    Linux image: the app (hyper or Kestrel) + the pure-Rust baseline
bench/bench.sh                containerized wrk benchmark (Linux), see below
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
```

Endpoints: `GET /plaintext` (`Hello, World!`), `GET /`, `GET /hello/{name}` (JSON), `POST /greet` (JSON body),
`GET /boom` (unhandled exception → 500).

### Options

| option | effect |
|---|---|
| `--server=kestrel` | stock Kestrel instead of hyper (for comparison) |
| `--hyper-inline=true` | run the ASP.NET Core pipeline directly on hyper worker threads (no thread pool hop) |
| `--stats=true` | expose `GET /_stats` |
| `--hyper-diag=raw` | benchmark only: the .NET callback answers statically (FFI + Rust glue cost) |
| `--hyper-diag=context` | benchmark only: pooled context + response, no ASP.NET Core pipeline |
| `--short-circuit=true` | benchmark only: `/plaintext` is answered by the first middleware (no endpoint) |
| `HYPER_RUNTIME=per-core` | thread-per-core: one single-threaded tokio runtime and `SO_REUSEPORT` listener per CPU (Unix) |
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

Targets: `kestrel`, `hyper`, `hyper-inline`, `pure-hyper`, `hyper-raw`, `hyper-ctx`, `volga` (calibration, needs
the volga-benchmark image). Modifiers: `+percore`, `+workers-N`, `+backlog-N`, `+wks`, `+nodatas`, `+gen0-64m`,
`+short`.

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
| `+percore` (thread-per-core) | pure-hyper +14% (445k), raw +24% (441k), hyper-inline +22% (287–293k, 37.8 µs CPU): **on par with or ahead of Kestrel in req/s**, still more CPU per request, p99 worse (5–7 ms vs ~3 ms) without work stealing |
| `+backlog-4096` | no effect (persistent connections) |
| `+nodatas`, `+gen0-64m` | gen0 collections drop from ~460 to 13–40 per run, CPU per request unchanged; memory grows to 229 / 101 MB |
| `+wks` | slightly better (40.2 µs, 266k), within noise |
| thread pool dispatch vs inline | 1.00 vs 0.00 thread pool work items per request, almost the same CPU on Linux |

Takeaways:

- hyper itself is cheaper than Kestrel's whole stack, and the FFI bridge costs ~5.7 µs per request.
- The same ASP.NET Core code costs much more on top of hyper than on Kestrel (~17 µs vs a few µs, endpoint
  5.6 µs vs 0.6 µs), and sys time grows with it. This is the main gap and is not explained yet (not GC count,
  not thread pool hops, not lock contention). Next step: profiling.
- Memory: hyper-inline ~40 MB vs Kestrel ~53–61 MB; pure hyper ~6 MB.
- Rust-side allocations per keep-alive request: 1 (copy of the response body).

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
