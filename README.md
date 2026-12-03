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
  Hyper/HyperServer.cs        IServer: address binding, start/stop, context pool, inline dispatch
  Hyper/HyperHttpContext.cs   pooled request context: IFeatureCollection + IHostContextContainer + features
  Hyper/Buffers.cs            pooled response PipeWriter/Stream and request body Stream
  Hyper/KnownStrings.cs       interning of methods, header names and header values
  Hyper/Native.cs             P/Invoke (LibraryImport), ref struct interop types, [UnmanagedCallersOnly] callback
  Diagnostics.cs              /_stats endpoint (--stats=true): allocations, GC pauses, CPU, memory
```

## Running

Requirements: .NET 10 SDK and a Rust toolchain. `dotnet build` runs `cargo build --release` automatically
and copies the native library next to the app.

```sh
cd src/HelloHyper
dotnet run -c Release -- --urls http://localhost:5080
curl -i http://localhost:5080/                  # server: hyper (aspnet-rust)

dotnet run -c Release -- --hyper-inline=true    # run the ASP.NET Core pipeline directly on hyper threads
dotnet run -c Release -- --server=kestrel       # stock Kestrel, for comparison
```

Endpoints: `GET /`, `GET /hello/{name}` (JSON), `POST /greet` (JSON body), `GET /boom` (unhandled exception → 500).

### Benchmarks

```sh
# from the repository root

# Rust-side allocations per request
cargo run --release --example alloc_bench --manifest-path hyper-server/Cargo.toml

# Kestrel vs hyper: run the app with --stats=true (plus --server=kestrel or --hyper-inline=true),
# then compare GET /_stats before and after a load run
dotnet build -c Release src/HelloHyper
cargo build --release --examples --manifest-path hyper-server/Cargo.toml
dotnet src/HelloHyper/bin/Release/net10.0/HelloHyper.dll --urls http://127.0.0.1:5080 --stats=true

# load generator alone: addr path connections seconds (in Git Bash on Windows prefix with MSYS_NO_PATHCONV=1)
hyper-server/target/release/examples/load 127.0.0.1:5080 /hello/world 64 10
```

## Results

Windows, 22 cores, load generator on the same machine, 64 keep-alive connections, `GET /`, two runs.

| metric | Kestrel | hyper (thread pool) | hyper (`--hyper-inline=true`) |
|---|---|---|---|
| req/s | **116–119k** | 65–68k | 75–80k |
| p50 | **0.40 ms** | 0.94–0.98 ms | 0.71–0.76 ms |
| p99.9 | 19–22 ms | **3.0–3.1 ms** | 3.4–3.7 ms |
| max | 74–86 ms | **9 ms** | 10–17 ms |
| .NET allocations / request | 1219 B | 1276 B | 1276 B |
| max GC pause | 2.7–3.0 ms | 1.5–1.9 ms | **1.0–1.5 ms** |
| CPU / request | **86–88 µs** | 122 µs | 88–94 µs |
| private bytes after load | 53 MB | 36–37 MB | **35 MB** |
| threads | 78 | 79 | **58** |
| idle connection: private / GC heap | **12.7 KB** / 9.6 KB | 21 KB / **0** | 21 KB / **0** |

Rust-side allocations per request: keep-alive GET: 2 allocations, 157 B (response body copy + hyper's
`header_read_timeout` sleep). Keep-alive POST with a 1 KiB body: 3 allocations, 333 B.

Pure hyper without .NET (`examples/serve.rs`) reaches 86–101k req/s with p50 0.56–0.68 ms on the same machine.
That is the ceiling of this design on Windows: tokio emulates readiness on top of AFD, while Kestrel uses IOCP directly.

Takeaways:

- **Better than Kestrel:** latency tails (p99.9 is 5–6× lower, max is 5–8× lower), about 1/3 less process memory,
  fewer threads. Per-connection state lives outside the GC heap, so the managed heap does not grow with the number
  of connections.
- **Worse than Kestrel on Windows:** throughput and p50, limited by tokio/hyper itself, not by the FFI layer.
  Dispatching to the .NET thread pool costs ~35 µs CPU per request; inline dispatch removes most of that.
- **Idle connections** cost more native memory: hyper keeps 8 KiB read and write buffers per connection.
- Not measured yet: Linux (epoll for both servers), where the throughput picture may be different.

## Limitations

- Request and response bodies are fully buffered: no streaming (SSE, large files).
- HTTP/1.1 over plain `http://` only: no TLS and no HTTP/2.
- Client disconnects are not reported through `RequestAborted`. `half_close(true)` is on, so hyper only
  notices a disconnect when it writes the response.
- No upgrade/WebSockets and no trailers.
- With `InlineDispatch`, endpoints that block synchronously block hyper worker threads.
