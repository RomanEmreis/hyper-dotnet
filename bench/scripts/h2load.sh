#!/bin/sh
# h2load (HTTP/2) with wrk-style summary lines appended, so bench.sh parses all tools alike:
#   Requests/sec: R | N requests in T | Latency mean sd max | 50% p50 | 99% p99 | Non-2xx or 3xx responses: K
# Usage: h2load.sh <h2load options...> URL   (h2load >= 1.65 reports median/p95/p99 per request)
set -eu
[ "${1:-}" = "--percentiles" ] && shift   # accepted for compatibility; always reported
out=$(h2load "$@" 2>&1) || { printf '%s\n' "$out"; exit 1; }
printf '%s\n' "$out"

printf '%s\n' "$out" | awk '
    /^finished in/          { t = $3; sub(/,$/, "", t); rps = $4 }
    /^requests:/            { ok = $8; failed = $10 + $12 + $14 }
    /^status codes:/        { bad = $7 + $9 }
    $1 == "request" && $2 == ":" { max = $4; p50 = $5; p99 = $7; mean = $8; sd = $9 }
    END {
        printf "Requests/sec: %s\n", rps
        printf "%s requests in %s\n", ok, t
        printf "  Latency %s %s %s\n", mean, sd, max
        printf "     50%% %s\n     99%% %s\n", p50, p99
        if (failed + bad > 0) printf "Non-2xx or 3xx responses: %d (failed/errored/timeout %d)\n", bad, failed
    }'
