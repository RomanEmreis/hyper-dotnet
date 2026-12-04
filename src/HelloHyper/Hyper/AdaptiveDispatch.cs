using System.Diagnostics;

namespace HelloHyper.Hyper;

/// <summary>
/// Decides per request whether to run the ASP.NET Core pipeline inline on the hyper thread or
/// on the .NET thread pool. Requests run inline by default; the synchronous part (the time the
/// hyper thread is actually held) is measured per (method, path). A key whose requests mostly hold
/// the thread longer than the threshold is sent to the thread pool for a while, then probed again.
/// </summary>
/// <remarks>
/// <para>Keys are hashed into a fixed-size table: no allocations, bounded memory regardless of how
/// many distinct paths exist (collisions only merge statistics). Updates are intentionally racy:
/// this is a heuristic, a lost update only delays a decision by a request or two.</para>
/// <para>Not the endpoint's fault, so excluded: JIT compilation on the current thread (cold start) is
/// subtracted, and samples during which a GC ran are dropped. A key is demoted only if most requests
/// of a window (larger than the worker count) are slow.
/// Demotions back off exponentially (1 s, 2 s, 4 s, ... up to the configured period) and the level
/// resets once a probe window is fast, so an accidental demotion is short-lived while a truly
/// blocking endpoint is probed less and less often.</para>
/// </remarks>
/// <summary>Diagnostics: distribution of measured inline hold times (racy counters, for /_stats).</summary>
internal static class HeldHistogram
{
    // Upper bounds in microseconds; the last bucket is everything above.
    public static readonly int[] BoundsUs = [25, 50, 100, 250, 500, 1000, 2500, 5000];
    private static readonly long[] s_counts = new long[BoundsUs.Length + 1];

    public static void Add(long ticks)
    {
        var us = ticks * 1_000_000 / Stopwatch.Frequency;
        var i = 0;
        while (i < BoundsUs.Length && us >= BoundsUs[i]) i++;
        s_counts[i]++;
    }

    public static long[] Snapshot() => (long[])s_counts.Clone();
}

internal sealed class AdaptiveDispatch
{
    private const int Size = 4096; // power of two
    // Larger than the number of hyper workers: a process-wide stall (OS preemption, GC) slows at most
    // one in-flight request per worker at once and cannot fill a window by itself.
    private const int Window = 32;
    private const int SlowToDemote = 24;
    private const int MaxLevel = 16;

    // Per slot: samples and slow samples in the current window, packed (samples << 16 | slow).
    private readonly int[] _window = new int[Size];
    private readonly long[] _demotedUntil = new long[Size];
    private readonly int[] _level = new int[Size];
    private readonly long _thresholdTicks;
    private readonly long _firstDemotionTicks;
    private readonly long _maxDemotionTicks;
    private readonly ILogger _logger;

    public AdaptiveDispatch(TimeSpan threshold, TimeSpan maxDemotion, ILogger logger)
    {
        _thresholdTicks = ToTicks(threshold);
        _maxDemotionTicks = ToTicks(maxDemotion);
        _firstDemotionTicks = Math.Min(Stopwatch.Frequency, _maxDemotionTicks); // 1 s
        _logger = logger;
    }

    private static long ToTicks(TimeSpan t) => (long)(t.TotalSeconds * Stopwatch.Frequency);

    public static int SlotOf(string method, string path) => HashCode.Combine(method, path) & (Size - 1);

    public bool ShouldRunInline(int slot, long now) => Volatile.Read(ref _demotedUntil[slot]) <= now;

    /// <summary>Records how long the request held the hyper thread, excluding GC pauses and JIT time.</summary>
    public void Record(int slot, long elapsedTicks, TimeSpan notOurFault, long now, string method, string path)
    {
        var held = elapsedTicks - ToTicks(notOurFault);
        var slow = held > _thresholdTicks ? 1 : 0;
        HeldHistogram.Add(held);

        var packed = _window[slot] + (1 << 16) + slow;
        if (packed >> 16 < Window)
        {
            _window[slot] = packed;
            return;
        }

        // Window complete: decide and start a new one.
        _window[slot] = 0;
        if ((packed & 0xFFFF) < SlowToDemote)
        {
            if (_level[slot] != 0) _level[slot] = 0; // fast probe: forget previous demotions
            return;
        }

        var current = Volatile.Read(ref _demotedUntil[slot]);
        if (current > now) return; // already demoted
        var level = Math.Min(_level[slot], MaxLevel);
        var period = Math.Min(_firstDemotionTicks << level, _maxDemotionTicks);
        if (Interlocked.CompareExchange(ref _demotedUntil[slot], now + period, current) != current)
            return; // another thread demoted it concurrently
        _level[slot] = level + 1;

        _logger.LogInformation(
            "{Method} {Path} holds hyper threads ({Slow}/{Window} requests over {Threshold:F2} ms, last {Held:F2} ms); dispatching it to the thread pool for {Seconds:F0} s",
            method, path, packed & 0xFFFF, Window, _thresholdTicks * 1000.0 / Stopwatch.Frequency,
            held * 1000.0 / Stopwatch.Frequency, period / (double)Stopwatch.Frequency);
    }
}
