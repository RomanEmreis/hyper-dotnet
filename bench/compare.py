"""Compare Kestrel vs hyper IServer: throughput, latency tails, GC and memory.

    python bench/compare.py [--secs 10] [--conns 64] [--idle 5000]

Requires: dotnet build -c Release (src/HelloHyper) and
          cargo build --release --example load (hyper-server).
"""
import argparse, json, os, subprocess, sys, time, urllib.request

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
APP = os.path.join(ROOT, "src", "HelloHyper", "bin", "Release", "net10.0", "HelloHyper.dll")
LOAD = os.path.join(ROOT, "hyper-server", "target", "release", "examples", "load.exe" if os.name == "nt" else "load")


def stats(port):
    with urllib.request.urlopen(f"http://127.0.0.1:{port}/_stats", timeout=10) as r:
        return json.loads(r.read())


def load(port, path, conns, secs, *extra):
    out = subprocess.run([LOAD, f"127.0.0.1:{port}", path, str(conns), str(secs), *extra],
                         capture_output=True, text=True, check=True).stdout
    line = next(l for l in out.splitlines() if l.startswith("RESULT"))
    return {k: float(v) for k, v in (kv.split("=") for kv in line.split()[1:])}


def run_server(name, port, args):
    extra = {"kestrel": ["--server=kestrel"], "hyper-inline": ["--hyper-inline=true"]}.get(name, [])
    p = subprocess.Popen(["dotnet", APP, f"--urls=http://127.0.0.1:{port}", "--stats=true",
                          "--Logging:LogLevel:Default=Warning", *extra, *args.dotnet_args],
                         stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    for _ in range(100):
        try:
            stats(port)
            break
        except Exception:
            time.sleep(0.1)
    return p


def bench(name, port, args):
    p = run_server(name, port, args)
    res = {"server": name}
    try:
        for path in args.paths:
            load(port, path, args.conns, 3)  # warm-up (JIT, tiering, pools)
            s0 = stats(port)
            r = load(port, path, args.conns, args.secs)
            s1 = stats(port)
            n = r["requests"]
            d = lambda k: s1[k] - s0[k]
            res[path] = {
                "rps": r["rps"], "errors": r["errors"],
                "p50_us": r["p50_us"], "p99_us": r["p99_us"], "p999_us": r["p999_us"], "max_us": r["max_us"],
                "alloc_B_per_req": d("allocatedBytes") / n,
                "gen0": d("gen0"), "gen1": d("gen1"), "gen2": d("gen2"),
                "gc_pauses": d("gcPauses"), "gc_pause_total_ms": d("gcPauseTotalMs"), "gc_pause_max_ms": s1["gcPauseMaxMs"],
                "cpu_us_per_req": d("cpuMs") * 1000 / n,
                "working_set_MB": s1["workingSetBytes"] / 2**20,
                "private_MB": s1["privateBytes"] / 2**20,
                "gc_heap_MB": s1["gcHeapBytes"] / 2**20,
                "threads": s1["threads"],
            }

        if args.idle:
            time.sleep(1)
            s0 = stats(port)
            holder = subprocess.Popen([LOAD, f"127.0.0.1:{port}", "/", str(args.idle), "20", "idle"],
                                      stdout=subprocess.PIPE, text=True)
            opened = holder.stdout.readline().strip()
            time.sleep(3)
            s1 = stats(port)
            holder.kill()
            n = args.idle
            res["idle"] = {
                "opened": opened,
                "private_KB_per_conn": (s1["privateBytes"] - s0["privateBytes"]) / n / 1024,
                "working_set_KB_per_conn": (s1["workingSetBytes"] - s0["workingSetBytes"]) / n / 1024,
                "gc_heap_KB_per_conn": (s1["gcHeapBytes"] - s0["gcHeapBytes"]) / n / 1024,
                "alloc_KB_per_conn": (s1["allocatedBytes"] - s0["allocatedBytes"]) / n / 1024,
                "threads": s1["threads"],
            }
    finally:
        p.kill()
        p.wait()
    return res


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--secs", type=int, default=10)
    ap.add_argument("--conns", type=int, default=64)
    ap.add_argument("--idle", type=int, default=5000)
    ap.add_argument("--paths", nargs="+", default=["/", "/hello/world"])
    ap.add_argument("--servers", nargs="+", default=["kestrel", "hyper"])
    ap.add_argument("--json", help="write raw results to file")
    ap.add_argument("dotnet_args", nargs="*")
    args = ap.parse_args()

    results = [bench(s, 5200 + i, args) for i, s in enumerate(args.servers)]

    rows = [k for k in results[0][args.paths[0]].keys()]
    for path in args.paths:
        print(f"\n### GET {path}  ({args.conns} keep-alive conns, {args.secs}s)\n")
        print("| metric | " + " | ".join(r["server"] for r in results) + " |")
        print("|---|" + "---|" * len(results))
        for k in rows:
            print(f"| {k} | " + " | ".join(f"{r[path][k]:,.1f}" for r in results) + " |")
    if args.idle:
        print(f"\n### {args.idle} idle keep-alive connections\n")
        print("| metric | " + " | ".join(r["server"] for r in results) + " |")
        print("|---|" + "---|" * len(results))
        for k in results[0]["idle"].keys():
            vals = [r["idle"][k] for r in results]
            print(f"| {k} | " + " | ".join(v if isinstance(v, str) else f"{v:,.1f}" for v in vals) + " |")
    if args.json:
        with open(args.json, "w") as f:
            json.dump(results, f, indent=2)


if __name__ == "__main__":
    sys.exit(main())
