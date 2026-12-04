#!/usr/bin/env bash
# CPU profile of the server under wrk load (Linux containers, perf cpu-clock sampling).
#
#   bash bench/profile.sh [target] [seconds]        target: kestrel | hyper | hyper-inline | hyper-raw |
#                                                           hyper-ctx | pure-hyper  (+percore, +short)
#   ENGINE=podman SERVER_CPUS=0-11 WRK_CPUS=12-21 CONNECTIONS=256 bash bench/profile.sh hyper-inline 8
#
# .NET JIT frames are resolved through DOTNET_PerfMapEnabled=3 (/tmp/perf-<pid>.map shared via a volume);
# W^X is disabled so JIT code is anonymous memory that perf maps can describe.
# Output: bench-results/profile-<timestamp>-<target>/{dso.txt,symbols.txt,perf.data}

set -Eeuo pipefail
export MSYS_NO_PATHCONV=1 MSYS2_ARG_CONV_EXCL='*'

TARGET="${1:-hyper-inline}"
SECS="${2:-8}"
ENGINE="${ENGINE:-podman}"
SERVER_CPUS="${SERVER_CPUS:-0-11}"
WRK_CPUS="${WRK_CPUS:-12-21}"
CONNECTIONS="${CONNECTIONS:-256}"
THREADS="${THREADS:-10}"

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
APP_IMAGE="localhost/hyper-dotnet:latest"
WRK_IMAGE="localhost/hyper-dotnet-wrk:latest"
PERF_IMAGE="localhost/hyper-dotnet-perf:latest"
RUN_ID="hyper-dotnet-prof-$$"
OUT="$ROOT/bench-results/profile-$(date +%Y%m%d-%H%M%S)-${TARGET//+/_}"
mkdir -p "$OUT"

"$ENGINE" image inspect "$PERF_IMAGE" >/dev/null 2>&1 ||
    "$ENGINE" build --tag "$PERF_IMAGE" --file "$ROOT/bench/perf.Dockerfile" "$ROOT/bench"

base="${TARGET%%+*}"; mods=""; [[ "$TARGET" == *+* ]] && mods="${TARGET#*+}"
entry=(); envs=()
AOT_ARGS=(--urls=http://0.0.0.0:7878 --Logging:LogLevel:Default=Warning)
case "$base" in
    kestrel)      args=(--server=kestrel) ;;
    hyper)        args=(--hyper-dispatch=threadpool) ;;
    hyper-inline) args=(--hyper-inline=true) ;;
    hyper-adaptive) args=(--hyper-dispatch=adaptive) ;;
    hyper-raw)    args=(--hyper-diag=raw) ;;
    hyper-ctx)    args=(--hyper-diag=context) ;;
    pure-hyper)   entry=(--entrypoint /usr/local/bin/hyper-serve); args=(0.0.0.0:7878) ;;
    kestrel-aot)          entry=(--entrypoint /app-aot/HelloHyper); args=("${AOT_ARGS[@]}" --server=kestrel) ;;
    hyper-inline-aot)     entry=(--entrypoint /app-aot/HelloHyper); args=("${AOT_ARGS[@]}" --hyper-inline=true) ;;
    hyper-inline-aot-dyn) entry=(--entrypoint /app-aot-dyn/HelloHyper); args=("${AOT_ARGS[@]}" --hyper-inline=true) ;;
    *) echo "Unknown target '$TARGET'" >&2; exit 1 ;;
esac
IFS='+' read -r -a mod_list <<<"$mods"
for m in "${mod_list[@]}"; do
    case "$m" in
        percore)   envs+=(-e HYPER_RUNTIME=per-core) ;;
        reuseport) envs+=(-e HYPER_RUNTIME=per-core-reuseport) ;;
        short)   args+=(--short-circuit=true) ;;
        "") ;;
        *) echo "Unknown modifier '$m'" >&2; exit 1 ;;
    esac
done

cleanup() {
    "$ENGINE" rm --force "$RUN_ID-server" >/dev/null 2>&1 || true
    "$ENGINE" network rm "$RUN_ID" >/dev/null 2>&1 || true
    "$ENGINE" volume rm "$RUN_ID" >/dev/null 2>&1 || true
}
trap cleanup EXIT

"$ENGINE" network create "$RUN_ID" >/dev/null
"$ENGINE" volume create "$RUN_ID" >/dev/null
"$ENGINE" run --detach --name "$RUN_ID-server" --network "$RUN_ID" --network-alias server \
    --cpuset-cpus "$SERVER_CPUS" --ulimit nofile=1048576:1048576 --pids-limit -1 \
    --user 0 -v "$RUN_ID:/tmp" -e DOTNET_PerfMapEnabled=3 -e DOTNET_EnableWriteXorExecute=0 "${envs[@]}" \
    "${entry[@]}" "$APP_IMAGE" "${args[@]}" >/dev/null

wrk() {
    "$ENGINE" run --rm --network "$RUN_ID" --cpuset-cpus "$WRK_CPUS" --ulimit nofile=1048576:1048576 \
        --pids-limit -1 "$WRK_IMAGE" -t "$THREADS" -c "$CONNECTIONS" -d "$1" --timeout 2s \
        http://server:7878/plaintext
}

for _ in $(seq 1 60); do
    "$ENGINE" run --rm --network "$RUN_ID" --entrypoint /bin/busybox "$WRK_IMAGE" \
        wget -q -T 2 -O /dev/null http://server:7878/plaintext >/dev/null 2>&1 && break
    sleep 0.5
done

echo "[$TARGET] warmup..."
wrk 5s >/dev/null
echo "[$TARGET] profiling ${SECS}s under load..."
wrk "$((SECS + 4))s" > "$OUT/wrk.txt" &
wrk_pid=$!
sleep 2

# perf runs in the server's PID namespace: the server process is PID 1 there.
"$ENGINE" run --rm --privileged --pid "container:$RUN_ID-server" -v "$RUN_ID:/tmp" \
    --entrypoint sh "$PERF_IMAGE" -c "
        perf record -q -F 999 -g -p 1 -o /tmp/perf.data -- sleep $SECS 2>/dev/null
        perf report -i /tmp/perf.data --stdio --no-children --sort dso --percent-limit 0.5 2>/dev/null \
            | grep -v '^#' | grep -v '^\$' > /tmp/dso.txt
        perf report -i /tmp/perf.data --stdio --no-children --sort dso,sym -g none --percent-limit 0.4 2>/dev/null \
            | grep -v '^#' | grep -v '^\$' > /tmp/symbols.txt
        perf report -i /tmp/perf.data --stdio --no-children --sort sym -G --percent-limit 2 2>/dev/null             | grep -v '^#' | grep -v '^\$' > /tmp/callers.txt
    " 2>&1 | grep -v "^$" || true
wait "$wrk_pid" || true

# Copy results out of the shared volume.
"$ENGINE" run --rm -v "$RUN_ID:/tmp" --entrypoint sh "$PERF_IMAGE" -c 'cat /tmp/dso.txt; echo ===; cat /tmp/symbols.txt; echo ===; cat /tmp/callers.txt' \
    > "$OUT/report.txt"
sed -n '1,/^===$/p' "$OUT/report.txt" | sed '$d' > "$OUT/dso.txt"
awk '/^===$/ { n++; next } n == 1' "$OUT/report.txt" > "$OUT/symbols.txt"
awk '/^===$/ { n++; next } n == 2' "$OUT/report.txt" > "$OUT/callers.txt"
rm -f "$OUT/report.txt"

echo "--- wrk"; grep -E "Requests/sec" "$OUT/wrk.txt" || true
echo "--- by module"; cat "$OUT/dso.txt"
echo "--- top symbols"; head -40 "$OUT/symbols.txt"
echo "Results: $OUT"
