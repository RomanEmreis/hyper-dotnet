#!/usr/bin/env bash
# Linux benchmark: Kestrel vs hyper (thread pool / inline) vs pure-Rust hyper.
#
# Approach adapted from https://github.com/RomanEmreis/volga-benchmark:
# server and wrk run in separate containers on a private network (no host port
# forwarding), on non-overlapping CPU sets that keep SMT siblings together.
# Targets are interleaved round by round so machine drift affects all of them alike.
#
#   bash bench/bench.sh --engine podman
#   bash bench/bench.sh --engine podman --no-build --rounds 3 --targets "kestrel hyper-inline"

set -Eeuo pipefail
export MSYS_NO_PATHCONV=1 MSYS2_ARG_CONV_EXCL='*'   # Git Bash on Windows: keep /paths as-is

ENGINE="docker"
TARGETS="kestrel hyper hyper-inline pure-hyper"
ROUNDS=2
CONNECTIONS=256
THREADS=0
DURATION="15s"
WARMUP_DURATION="10s"
SERVER_CPU_PERCENT=60
SERVER_CPUS=""
WRK_CPUS=""
REQUEST_PATH="/plaintext"
NO_BUILD=false
BG_PATH=""
BG_CONNECTIONS=0
PROTOCOL="h1"
TLS=false
TLS_CIPHERSUITES="TLS_AES_128_GCM_SHA256"
STREAMS=16
RATE=""

usage() {
    cat <<'EOF'
Usage: bench/bench.sh [options]

  --engine docker|podman     Container engine (default: docker)
  --targets "LIST"           Targets, optionally with +modifiers (default: kestrel hyper hyper-inline pure-hyper)
                             kestrel | kestrel-inline | kestrel-inline-adaptive | hyper | hyper-inline | hyper-adaptive | pure-hyper
                             hyper-raw  (.NET callback answers statically: FFI + Rust glue cost)
                             hyper-ctx  (pooled context, no ASP.NET Core pipeline)
                             kestrel-aot | hyper-aot | hyper-inline-aot  (Native AOT, Rust linked statically)
                             hyper-inline-aot-dyn  (Native AOT, Rust loaded from libhyper_server.so)
                             volga      (localhost/volga-bench:latest from
                                         https://github.com/RomanEmreis/volga-benchmark, calibration)
                             modifiers: +percore +shared +reuseport +pin +workers-N +backlog-N   (hyper runtime)
                                        +gqi-N +ei-N +ioev-N  (tokio scheduler: global_queue_interval, event_interval, max_io_events)
                                        +env-KEY=VALUE        (any environment variable for the server)
                                        +wks +nodatas +gen0-64m          (.NET GC)
                                        +short  (answer from the first middleware, no endpoint)
                                        +nomw   (adaptive without the post-routing UseHyperDispatch middleware)
                             e.g. "kestrel hyper-inline hyper-inline+percore+nodatas"
  --rounds N                 Interleaved rounds per target (default: 2)
  --connections N            wrk connections (default: 256)
  --threads N                wrk threads; 0 = one per wrk CPU (default: 0)
  --duration 15s             Measured run per target and round (default: 15s)
  --warmup-duration 10s      Warmup per target and round (default: 10s)
  --server-cpu-percent N     Physical-core share for the server, 20-80 (default: 60)
  --server-cpus LIST         Explicit server CPU set, e.g. 0-11 (requires --wrk-cpus)
  --wrk-cpus LIST            Explicit wrk CPU set, e.g. 12-21
  --path PATH                HTTP path (default: /plaintext)
  --background "PATH N"      Run a second wrk with N connections on PATH during each measured run
                             (e.g. "/block/20 32": blocking requests next to the measured ones;
                             "{rand}" in PATH becomes a random number per request: "/block/20/x{rand} 32")
  --protocol h1|h2           h1: wrk (closed loop) / wrk2 (--rate); h2: cleartext HTTP/2 with prior knowledge
                             via h2load (servers: HYPER_PROTOCOLS=http2, Kestrel EndpointDefaults Protocols=Http2)
  --tls                      HTTPS (self-signed ECDSA P-256 certificate from the image, /certs); the servers offer
                             h2 and http/1.1 via ALPN (their defaults), the protocol follows --protocol
  --tls-cipher NAME          TLS 1.3 cipher suite offered by the load generators (default: TLS_AES_128_GCM_SHA256)
  --streams N                h2: concurrent streams per connection (h2load -m; default: 16)
  --rate N                   Constant total request rate instead of a closed loop (h1: wrk2 -R, h2: h2load --rps)
  --no-build                 Reuse already built images
EOF
}

die() { printf 'Error: %s\n' "$*" >&2; exit 1; }

while [ "$#" -gt 0 ]; do
    case "$1" in
        --engine) ENGINE="$2"; shift 2 ;;
        --targets) TARGETS="$2"; shift 2 ;;
        --rounds) ROUNDS="$2"; shift 2 ;;
        --connections) CONNECTIONS="$2"; shift 2 ;;
        --threads) THREADS="$2"; shift 2 ;;
        --duration) DURATION="$2"; shift 2 ;;
        --warmup-duration) WARMUP_DURATION="$2"; shift 2 ;;
        --server-cpu-percent) SERVER_CPU_PERCENT="$2"; shift 2 ;;
        --server-cpus) SERVER_CPUS="$2"; shift 2 ;;
        --wrk-cpus) WRK_CPUS="$2"; shift 2 ;;
        --path) REQUEST_PATH="$2"; shift 2 ;;
        --background) read -r BG_PATH BG_CONNECTIONS <<<"$2"; shift 2 ;;
        --protocol) PROTOCOL="$2"; shift 2 ;;
        --streams) STREAMS="$2"; shift 2 ;;
        --tls) TLS=true; shift ;;
        --tls-cipher) TLS_CIPHERSUITES="$2"; shift 2 ;;
        --rate) RATE="$2"; shift 2 ;;
        --no-build) NO_BUILD=true; shift ;;
        -h|--help) usage; exit 0 ;;
        *) die "Unknown option '$1'." ;;
    esac
done
case "$PROTOCOL" in h1|h2) ;; *) die "--protocol must be h1 or h2." ;; esac
BASE_URL="http://server:7878"; [ "$TLS" = true ] && BASE_URL="https://server:7878"
LOAD_ENV=(); [ "$TLS" = true ] && LOAD_ENV=(-e OPENSSL_CONF=/scripts/openssl-client.cnf -e "TLS_CIPHERSUITES=$TLS_CIPHERSUITES")

command -v "$ENGINE" >/dev/null 2>&1 || die "$ENGINE is not available on PATH."
AOT_ARGS=(--urls=http://0.0.0.0:7878 --Logging:LogLevel:Default=Warning)

# Resolves a target name (base[+modifier...]) into image, entrypoint, args and env.
target_spec() {
    local base="${1%%+*}" mods="" m
    [[ "$1" == *+* ]] && mods="${1#*+}"
    image="$APP_IMAGE"; entry=(); envs=(); dotnet=true
    case "$base" in
        kestrel)      args=(--server=kestrel --stats=true) ;;
        # Kestrel with the application on the socket I/O threads (its counterpart of hyper-inline).
        kestrel-inline) args=(--server=kestrel --kestrel-inline=true --stats=true); envs+=(-e DOTNET_SYSTEM_NET_SOCKETS_INLINE_COMPLETIONS=1) ;;
        # ... plus the server-agnostic adaptive middleware (UseAdaptiveInlineDispatch).
        kestrel-inline-adaptive) args=(--server=kestrel --kestrel-inline=true --kestrel-adaptive=true --stats=true --Logging:LogLevel:HelloHyper=Information); envs+=(-e DOTNET_SYSTEM_NET_SOCKETS_INLINE_COMPLETIONS=1) ;;
        hyper)        args=(--hyper-dispatch=threadpool --stats=true) ;;
        hyper-inline) args=(--hyper-inline=true --stats=true) ;;
        hyper-adaptive) args=(--hyper-dispatch=adaptive --stats=true --Logging:LogLevel:HelloHyper=Information) ;;
        hyper-ctx)    args=(--hyper-diag=context); dotnet=false ;;   # /_stats is short-circuited too
        hyper-raw)    args=(--hyper-diag=raw); dotnet=false ;;
        pure-hyper)   entry=(--entrypoint /usr/local/bin/hyper-serve); args=(0.0.0.0:7878); dotnet=false ;;
        volga)        image="localhost/volga-bench:latest"; args=(); dotnet=false ;;
        # Native AOT builds; the entrypoint is replaced, so pass --urls and logging explicitly.
        kestrel-aot)          entry=(--entrypoint /app-aot/HelloHyper); args=("${AOT_ARGS[@]}" --server=kestrel --stats=true) ;;
        hyper-aot)            entry=(--entrypoint /app-aot/HelloHyper); args=("${AOT_ARGS[@]}" --hyper-dispatch=threadpool --stats=true) ;;
        hyper-inline-aot)     entry=(--entrypoint /app-aot/HelloHyper); args=("${AOT_ARGS[@]}" --hyper-inline=true --stats=true) ;;
        hyper-inline-aot-dyn) entry=(--entrypoint /app-aot-dyn/HelloHyper); args=("${AOT_ARGS[@]}" --hyper-inline=true --stats=true) ;;
        *) return 1 ;;
    esac
    local IFS='+'
    for m in $mods; do
        case "$m" in
            percore)    envs+=(-e HYPER_RUNTIME=per-core) ;;                 # balanced acceptor
            shared)     envs+=(-e HYPER_RUNTIME=shared) ;;                   # work-stealing runtime (default for HTTP/1 only)
            reuseport)  envs+=(-e HYPER_RUNTIME=per-core-reuseport) ;;       # SO_REUSEPORT per worker
            pin)        envs+=(-e HYPER_PIN=1) ;;                            # pin per-core workers to CPUs
            gqi-*)      envs+=(-e "HYPER_GLOBAL_QUEUE_INTERVAL=${m#gqi-}") ;;   # tokio global_queue_interval
            ei-*)       envs+=(-e "HYPER_EVENT_INTERVAL=${m#ei-}") ;;           # tokio event_interval
            ioev-*)     envs+=(-e "HYPER_MAX_IO_EVENTS=${m#ioev-}") ;;          # tokio max_io_events_per_tick
            env-*)      envs+=(-e "${m#env-}") ;;                            # any KEY=VALUE for the server
            workers-*)  envs+=(-e "HYPER_WORKERS=${m#workers-}") ;;
            backlog-*)  envs+=(-e "HYPER_BACKLOG=${m#backlog-}") ;;
            wks)        envs+=(-e DOTNET_gcServer=0) ;;
            nodatas)    envs+=(-e DOTNET_GCDynamicAdaptationMode=0) ;;
            gen0-64m)   envs+=(-e DOTNET_GCgen0size=0x4000000) ;;
            short)      args+=(--short-circuit=true) ;;
            nomw)       args+=(--hyper-dispatch-middleware=false) ;;                 # without app.UseHyperDispatch()                      # answer from the first middleware
            *) return 1 ;;
        esac
    done
    if [ "$TLS" = true ]; then
        # Same certificate for all servers; protocols negotiated via ALPN (server defaults).
        envs+=(-e Kestrel__Certificates__Default__Path=/certs/cert.pem -e Kestrel__Certificates__Default__KeyPath=/certs/key.pem
               -e HYPER_TLS_CERT=/certs/cert.pem -e HYPER_TLS_KEY=/certs/key.pem)
        [ "$base" = pure-hyper ] || args+=(--urls=https://0.0.0.0:7878)
    elif [ "$PROTOCOL" = h2 ]; then
        # Cleartext HTTP/2 only (Kestrel cannot detect the HTTP/2 preface without TLS).
        envs+=(-e HYPER_PROTOCOLS=http2 -e Kestrel__EndpointDefaults__Protocols=Http2)
    fi
    return 0
}


ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
APP_IMAGE="localhost/hyper-dotnet:latest"
WRK_IMAGE="localhost/hyper-dotnet-wrk:latest"
for t in $TARGETS; do
    target_spec "$t" || die "Unknown target or modifier in '$t'."
done
RUN_ID="hyper-dotnet-bench-$$"
NETWORK="$RUN_ID"
SERVER="${RUN_ID}-server"
RESULTS="$ROOT/bench-results/$(date +%Y%m%d-%H%M%S)"
mkdir -p "$RESULTS"

cleanup() {
    "$ENGINE" rm --force "$SERVER" >/dev/null 2>&1 || true
    "$ENGINE" network rm "$NETWORK" >/dev/null 2>&1 || true
}
trap cleanup EXIT

if [ "$ENGINE" = "podman" ]; then
    ENGINE_CPUS=$("$ENGINE" info --format '{{.Host.CPUs}}')
else
    ENGINE_CPUS=$("$ENGINE" info --format '{{.NCPU}}')
fi
ENGINE_CPUS=$(printf '%s' "$ENGINE_CPUS" | tr -d '[:space:]')

if [ "$NO_BUILD" = false ]; then
    printf 'Building images...\n'
    "$ENGINE" build --tag "$APP_IMAGE" --file "$ROOT/Dockerfile" "$ROOT"
    "$ENGINE" build --tag "$WRK_IMAGE" --file "$ROOT/bench/wrk.Dockerfile" "$ROOT/bench"
fi

# --- CPU split: whole physical cores (SMT siblings together) when topology is known ---
if [ -z "$SERVER_CPUS" ]; then
    groups=$("$ENGINE" run --rm --entrypoint lscpu "$WRK_IMAGE" -p=CPU,CORE,SOCKET 2>/dev/null | awk -F, '
        /^[0-9]+,[0-9]+,[0-9]+$/ { k = $3 ":" $2; if (!(k in s)) { o[++n] = k; s[k] = 1; c[k] = $1 } else c[k] = c[k] "," $1 }
        END { for (i = 1; i <= n; i++) print c[o[i]] }')
    count=$(printf '%s\n' "$groups" | awk 'NF { n++ } END { print n + 0 }')
    [ "$count" -ge 2 ] || { groups=$(seq 0 $((ENGINE_CPUS - 1))); count=$ENGINE_CPUS; }
    server_groups=$((count * SERVER_CPU_PERCENT / 100))
    [ "$server_groups" -ge 1 ] || server_groups=1
    [ "$server_groups" -lt "$count" ] || server_groups=$((count - 1))
    SERVER_CPUS=$(printf '%s\n' "$groups" | awk -v l="$server_groups" 'NR <= l' | paste -sd, -)
    WRK_CPUS=$(printf '%s\n' "$groups" | awk -v l="$server_groups" 'NR > l' | paste -sd, -)
fi
[ -n "$WRK_CPUS" ] || die "Specify both --server-cpus and --wrk-cpus."
if [ "$THREADS" -eq 0 ]; then
    THREADS=$(printf '%s' "$WRK_CPUS" | tr ',' '\n' | awk -F- '{ n += ($2 == "" ? 1 : $2 - $1 + 1) } END { print n }')
fi

printf '%s CPUs: %s | server CPUs: %s | load CPUs: %s (%s threads, %s connections%s) | %s%s\n' \
    "$ENGINE" "$ENGINE_CPUS" "$SERVER_CPUS" "$WRK_CPUS" "$THREADS" "$CONNECTIONS" \
    "$([ "$PROTOCOL" = h2 ] && printf ' x %s streams' "$STREAMS")" "$PROTOCOL$([ "$TLS" = true ] && printf ' over TLS (%s)' "$TLS_CIPHERSUITES")" "${RATE:+, constant rate $RATE req/s}"

"$ENGINE" network create "$NETWORK" >/dev/null

load_cmd() { # threads connections duration [measure] -> load generator command (wrk-style output)
    local t=$1 c=$2 d=$3 measure=${4:-}
    if [ "$PROTOCOL" = h2 ]; then
        local rps=(); [ -n "$RATE" ] && rps=(--rps="$(awk -v r="$RATE" -v c="$c" 'BEGIN { printf "%.3f", r / c }')")
        printf '%s\n' --entrypoint /scripts/h2load.sh "$WRK_IMAGE" ${measure:+--percentiles} \
            -t "$t" -c "$c" -m "$STREAMS" -D "$d" "${rps[@]}" $([ "$TLS" = true ] && printf -- '--tls13-ciphers=%s' "$TLS_CIPHERSUITES")
    elif [ -n "$RATE" ]; then
        printf '%s\n' --entrypoint wrk2 "$WRK_IMAGE" -t "$t" -c "$c" -d "$d" -R "$RATE" --timeout 2s --latency
    else
        printf '%s\n' "$WRK_IMAGE" -t "$t" -c "$c" -d "$d" --timeout 2s --latency
    fi
}

load_run() { # duration [measure] -> load generator output
    local cmd; mapfile -t cmd < <(load_cmd "$THREADS" "$CONNECTIONS" "$1" "${2:-}")
    "$ENGINE" run --rm --network "$NETWORK" --cpuset-cpus "$WRK_CPUS" "${LOAD_ENV[@]}" \
        --ulimit nofile=1048576:1048576 --pids-limit -1 \
        "${cmd[@]}" "$BASE_URL${REQUEST_PATH}"
}

http_get() { # url -> body (inside the private network; HTTP/2 via nghttp)
    if [ "$PROTOCOL" = h2 ]; then
        "$ENGINE" run --rm --network "$NETWORK" --entrypoint nghttp "$WRK_IMAGE" -t 2 "$1"
    else
        "$ENGINE" run --rm --network "$NETWORK" --entrypoint /bin/busybox "$WRK_IMAGE" \
            wget -q -T 2 --no-check-certificate -O - "$1"
    fi
}

cgroup_cpu() { # "user_usec system_usec" of the server container (cgroup v2)
    # Images without a shell/cat (distroless) report nothing; CPU is then shown as "-".
    { "$ENGINE" exec "$SERVER" cat /sys/fs/cgroup/cpu.stat 2>/dev/null || true; } |
        awk '$1 == "user_usec" { u = $2 } $1 == "system_usec" { s = $2 } END { if (u != "") print u, s }'
}

json_num() { sed -nE "s/.*\"$1\":([0-9.]+).*/\1/p" <<<"$2"; }

to_us() { # "657.00us" | "1.30ms" | "2.01s" -> microseconds
    awk -v v="$1" 'BEGIN {
        if (v ~ /us$/) { sub(/us$/, "", v); print v + 0 }
        else if (v ~ /ms$/) { sub(/ms$/, "", v); print v * 1000 }
        else if (v ~ /s$/) { sub(/s$/, "", v); print v * 1000000 }
        else print v }'
}

SUMMARY="$RESULTS/summary.tsv"
printf 'round\ttarget\trps\tp50_us\tp99_us\tmax_us\talloc_B_per_req\tgen0\tgc_pause_total_ms\tgc_pause_max_ms\tcpu_us_per_req\tmem\tcpu_user_us\tcpu_sys_us\n' > "$SUMMARY"

for round in $(seq 1 "$ROUNDS"); do
    for target in $TARGETS; do
        target_spec "$target"
        "$ENGINE" run --detach --name "$SERVER" --network "$NETWORK" --network-alias server \
            --cpuset-cpus "$SERVER_CPUS" --ulimit nofile=1048576:1048576 --pids-limit -1 \
            "${envs[@]}" "${entry[@]}" "$image" "${args[@]}" >/dev/null

        ready=false
        for _ in $(seq 1 60); do
            if http_get "$BASE_URL${REQUEST_PATH}" >/dev/null 2>&1; then ready=true; break; fi
            sleep 0.5
        done
        [ "$ready" = true ] || { "$ENGINE" logs "$SERVER"; die "$target did not start."; }

        printf '\n[round %s] %s: warmup %s, measure %s\n' "$round" "$target" "$WARMUP_DURATION" "$DURATION"
        load_run "$WARMUP_DURATION" >/dev/null

        s0=""; [ "$dotnet" = true ] && s0=$(http_get "$BASE_URL/_stats")
        c0=$(cgroup_cpu)
        bg_id=""
        if [ -n "$BG_PATH" ]; then
            bg_script=(); bg_url="$BASE_URL${BG_PATH}"
            if [ "$PROTOCOL" = h2 ]; then
                [[ "$BG_PATH" == *"{rand}"* ]] && die "{rand} background paths need --protocol h1."
                mapfile -t bg_cmd < <(RATE="" STREAMS=1 load_cmd 2 "$BG_CONNECTIONS" "$DURATION" measure)
            else
                if [[ "$BG_PATH" == *"{rand}"* ]]; then
                    bg_script=(-e "WRK_PATH_TEMPLATE=$BG_PATH"); bg_url="$BASE_URL/"
                fi
                bg_cmd=("${bg_script[@]}" "$WRK_IMAGE" -t 2 -c "$BG_CONNECTIONS" -d "$DURATION" --timeout 5s --latency)
                [ ${#bg_script[@]} -gt 0 ] && bg_cmd+=(-s /scripts/path-template.lua)
            fi
            bg_id=$("$ENGINE" run --detach --network "$NETWORK" --cpuset-cpus "$WRK_CPUS" "${LOAD_ENV[@]}" \
                --ulimit nofile=1048576:1048576 --pids-limit -1 "${bg_cmd[@]}" "$bg_url")
        fi
        out=$(load_run "$DURATION" measure)
        c1=$(cgroup_cpu)
        bg_summary=""
        if [ -n "$bg_id" ]; then
            "$ENGINE" wait "$bg_id" >/dev/null 2>&1 || true
            bg_out=$("$ENGINE" logs "$bg_id" 2>&1)
            "$ENGINE" rm --force "$bg_id" >/dev/null 2>&1 || true
            printf '%s\n' "$bg_out" > "$RESULTS/r${round}-${target}.background.txt"
            bg_summary=$(awk -v p="$BG_PATH" '/^Requests\/sec:/ { r = $2 } $1 == "99%" || $1 == "99.000%" { l = $2 } END { printf "background %s: %.0f req/s, p99 %s", p, r, l }' <<<"$bg_out")
        fi
        s1=""; [ "$dotnet" = true ] && s1=$(http_get "$BASE_URL/_stats")
        mem=$("$ENGINE" stats --no-stream --format '{{.MemUsage}}' "$SERVER" 2>/dev/null | awk '{ print $1 }')

        printf '%s\n' "$out" > "$RESULTS/r${round}-${target}.load.txt"
        [ -n "$s1" ] && printf '%s\n%s\n' "$s0" "$s1" > "$RESULTS/r${round}-${target}.stats.json"

        rps=$(awk '/^Requests\/sec:/ { printf "%.0f", $2 }' <<<"$out")
        n=$(awk '/requests in/ { print $1 }' <<<"$out")
        p50=$(to_us "$(awk '$1 == "50%" || $1 == "50.000%" { print $2 }' <<<"$out")")
        p99=$(to_us "$(awk '$1 == "99%" || $1 == "99.000%" { print $2 }' <<<"$out")")
        max=$(to_us "$(awk '$1 == "Latency" && !m { print $4; m = 1 }' <<<"$out")")
        errors=$(grep -E "Socket errors|Non-2xx" <<<"$out" || true)

        cpu="-"; cpu_user="-"; cpu_sys="-"
        if [ -n "$c0" ] && [ -n "$c1" ]; then
            read -r u0 k0 <<<"$c0"; read -r u1 k1 <<<"$c1"
            cpu_user=$(awk -v a="$u0" -v b="$u1" -v n="$n" 'BEGIN { printf "%.1f", (b - a) / n }')
            cpu_sys=$(awk -v a="$k0" -v b="$k1" -v n="$n" 'BEGIN { printf "%.1f", (b - a) / n }')
            cpu=$(awk -v u="$cpu_user" -v s="$cpu_sys" 'BEGIN { printf "%.1f", u + s }')
        fi
        alloc="-"; gen0="-"; pause="-"; pmax="-"; tp="-"; locks="-"
        if [ -n "$s1" ]; then
            alloc=$(awk -v a="$(json_num allocatedBytes "$s0")" -v b="$(json_num allocatedBytes "$s1")" -v n="$n" 'BEGIN { printf "%.0f", (b - a) / n }')
            gen0=$(( $(json_num gen0 "$s1") - $(json_num gen0 "$s0") ))
            pause=$(awk -v a="$(json_num gcPauseTotalMs "$s0")" -v b="$(json_num gcPauseTotalMs "$s1")" 'BEGIN { printf "%.0f", b - a }')
            pmax=$(awk -v v="$(json_num gcPauseMaxMs "$s1")" 'BEGIN { printf "%.1f", v }')
            tp=$(awk -v a="$(json_num threadPoolWorkItems "$s0")" -v b="$(json_num threadPoolWorkItems "$s1")" -v n="$n" 'BEGIN { printf "%.2f", (b - a) / n }')
            locks=$(awk -v a="$(json_num lockContentions "$s0")" -v b="$(json_num lockContentions "$s1")" -v n="$n" 'BEGIN { printf "%.4f", (b - a) / n }')
        fi

        printf '  %s req/s, p50 %s us, p99 %s us, max %s us, alloc %s B/req, gen0 %s, GC pause %s ms (max %s), CPU %s us/req (user %s, sys %s), threadpool items/req %s, lock contentions/req %s, mem %s\n' \
            "$rps" "$p50" "$p99" "$max" "$alloc" "$gen0" "$pause" "$pmax" "$cpu" "$cpu_user" "$cpu_sys" "$tp" "$locks" "$mem"
        [ -z "$errors" ] || printf '  %s\n' "$errors"
        [ -z "$bg_summary" ] || printf '  %s\n' "$bg_summary"
        "$ENGINE" logs "$SERVER" > "$RESULTS/r${round}-${target}.server.log" 2>&1 || true
        printf '%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n' \
            "$round" "$target" "$rps" "$p50" "$p99" "$max" "$alloc" "$gen0" "$pause" "$pmax" "$cpu" "$mem" "$cpu_user" "$cpu_sys" >> "$SUMMARY"

        "$ENGINE" rm --force "$SERVER" >/dev/null
    done
done

printf '\nMedian over %s round(s):\n' "$ROUNDS"
for target in $TARGETS; do
    awk -F'\t' -v t="$target" '
        $2 == t { n++; rps[n] = $3; p50[n] = $4; p99[n] = $5; alloc = $7; cpu[n] = $11; mem = $12; cu[n] = $13; cs[n] = $14 }
        function med(a, n,   i, j, x) { for (i = 1; i <= n; i++) for (j = i + 1; j <= n; j++) if (a[j] + 0 < a[i] + 0) { x = a[i]; a[i] = a[j]; a[j] = x }
                                       return (n % 2) ? a[(n + 1) / 2] : (a[n / 2] + a[n / 2 + 1]) / 2 }
        END { printf "  %-30s %9.0f req/s  p50 %6.0f us  p99 %6.0f us  CPU %5s us/req (user %4s sys %4s)  alloc %4s B/req  mem %s\n",
                     t, med(rps, n), med(p50, n), med(p99, n), (cpu[1] == "-" ? "-" : sprintf("%.1f", med(cpu, n))), (cu[1] == "-" ? "-" : sprintf("%.1f", med(cu, n))), (cs[1] == "-" ? "-" : sprintf("%.1f", med(cs, n))), alloc, mem }' "$SUMMARY"
done
printf '\nResults: %s\n' "$RESULTS"
