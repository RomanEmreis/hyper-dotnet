using System.Diagnostics;
using System.Diagnostics.Tracing;

namespace HelloHyper;

/// <summary>
/// Opt-in (<c>--stats=true</c>) process/GC metrics for benchmarking: allocated bytes,
/// GC counts, every GC pause (via runtime events), CPU time and memory.
/// </summary>
public static class Diagnostics
{
    public static void MapStats(this WebApplication app)
    {
        var pauses = new GcPauseListener();
        app.Lifetime.ApplicationStopping.Register(pauses.Dispose);

        app.MapGet("/_stats", () =>
        {
            using var p = Process.GetCurrentProcess();
            var (count, totalMs, maxMs) = pauses.Snapshot();
            return new StatsSnapshot(
                AllocatedBytes: GC.GetTotalAllocatedBytes(precise: true),
                Gen0: GC.CollectionCount(0),
                Gen1: GC.CollectionCount(1),
                Gen2: GC.CollectionCount(2),
                GcPauses: count,
                GcPauseTotalMs: totalMs,
                GcPauseMaxMs: maxMs,
                GcHeapBytes: GC.GetGCMemoryInfo().HeapSizeBytes,
                CpuMs: p.TotalProcessorTime.TotalMilliseconds,
                WorkingSetBytes: p.WorkingSet64,
                PrivateBytes: p.PrivateMemorySize64,
                PeakWorkingSetBytes: p.PeakWorkingSet64,
                Threads: p.Threads.Count,
                ThreadPoolWorkItems: ThreadPool.CompletedWorkItemCount,
                LockContentions: Monitor.LockContentionCount,
                // Adaptive dispatch: hold time buckets <25,<50,<100,<250,<500,<1000,<2500,<5000,>=5000 us.
                InlineHeldHistogramUs: HelloHyper.Hyper.HeldHistogram.Snapshot());
        });
    }

    /// <summary>Measures each GC suspension: GCSuspendEEBegin → GCRestartEEEnd.</summary>
    private sealed class GcPauseListener : EventListener
    {
        private readonly Lock _lock = new();
        private DateTime _suspendStart;
        private int _count;
        private double _totalMs, _maxMs;

        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "Microsoft-Windows-DotNETRuntime")
                EnableEvents(source, EventLevel.Informational, (EventKeywords)0x1 /* GC */);
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            lock (_lock)
            {
                switch (e.EventName)
                {
                    case "GCSuspendEEBegin_V1":
                        _suspendStart = e.TimeStamp;
                        break;
                    case "GCRestartEEEnd_V1" when _suspendStart != default:
                        var ms = (e.TimeStamp - _suspendStart).TotalMilliseconds;
                        _suspendStart = default;
                        _count++;
                        _totalMs += ms;
                        _maxMs = Math.Max(_maxMs, ms);
                        break;
                }
            }
        }

        public (int Count, double TotalMs, double MaxMs) Snapshot()
        {
            lock (_lock)
            {
                var r = (_count, _totalMs, _maxMs);
                _maxMs = 0; // max is reported per snapshot interval
                return r;
            }
        }
    }
}
