using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace HelloHyper.Hyper;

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

/// <summary>
/// Decides per request whether to run the ASP.NET Core pipeline inline on the hyper thread or
/// on the .NET thread pool. Requests run inline by default; the synchronous part (the time the
/// hyper thread is actually held) is measured and attributed to the endpoint that handled the
/// request. An endpoint whose requests mostly hold the thread longer than the threshold is sent to
/// the thread pool for a while, then probed again.
/// </summary>
/// <remarks>
/// <para>The decision is taken before routing, so it is keyed by (method, normalized path): ID-like
/// segments (numbers, GUIDs, long hex strings) are replaced by a wildcard, and each path key
/// remembers the endpoint it last led to. A demoted endpoint therefore demotes all paths routed to
/// it. Paths never seen before still run inline once; <c>app.UseHyperDispatch()</c> covers that case
/// after routing (see <see cref="HyperDispatchMiddleware"/>).</para>
/// <para>Path and endpoint keys share a fixed-size hash table: no allocations, bounded memory
/// (collisions only merge statistics). Updates are intentionally racy: this is a heuristic.</para>
/// <para>Not the endpoint's fault, so excluded: JIT compilation on the current thread is subtracted,
/// samples overlapping a GC are dropped (by the caller). A key is demoted only if most requests of a
/// window larger than the worker count are slow, so a process-wide stall cannot demote it by itself.
/// Demotions back off exponentially (1 s, 2 s, 4 s, ... up to the configured period); the level
/// resets once a probe window is fast.</para>
/// </remarks>
internal sealed class AdaptiveDispatch
{
    private const int Size = 4096; // power of two
    private const int Window = 32;
    private const int SlowToDemote = 24;
    private const int MaxLevel = 16;
    private const int IdSegmentHash = 0x2A2A2A2A;

    // Per slot: samples and slow samples in the current window, packed (samples << 16 | slow).
    private readonly int[] _window = new int[Size];
    private readonly long[] _demotedUntil = new long[Size];
    private readonly int[] _level = new int[Size];
    // Path slot -> endpoint slot + 1 (0 = unknown).
    private readonly int[] _link = new int[Size];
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

    /// <summary>Key for (method, path) with ID-like segments collapsed to a wildcard.</summary>
    public static int PathSlot(string method, string path)
    {
        var hash = new HashCode();
        hash.Add(method);
        var rest = path.AsSpan();
        while (!rest.IsEmpty)
        {
            var slash = rest.IndexOf('/');
            var segment = slash < 0 ? rest : rest[..slash];
            rest = slash < 0 ? default : rest[(slash + 1)..];
            if (!segment.IsEmpty)
                hash.Add(IsIdLike(segment) ? IdSegmentHash : string.GetHashCode(segment));
        }
        return hash.ToHashCode() & (Size - 1);
    }

    private static bool IsIdLike(ReadOnlySpan<char> segment)
    {
        if (!segment.ContainsAnyExcept("0123456789")) return true; // numbers
        return segment.Length >= 16 && !segment.ContainsAnyExcept("0123456789abcdefABCDEF-"); // GUIDs, hashes
    }

    public static int EndpointSlot(Endpoint endpoint) => RuntimeHelpers.GetHashCode(endpoint) & (Size - 1);

    private bool IsDemoted(int slot, long now) => Volatile.Read(ref _demotedUntil[slot]) > now;

    /// <summary>Before routing: false if the path or the endpoint it last led to is demoted.</summary>
    public bool ShouldRunInline(int pathSlot, long now)
    {
        if (IsDemoted(pathSlot, now)) return false;
        var link = _link[pathSlot];
        return link == 0 || !IsDemoted(link - 1, now);
    }

    /// <summary>After routing (from the middleware): true if this endpoint should leave the hyper thread.</summary>
    public bool IsDemoted(Endpoint endpoint) => IsDemoted(EndpointSlot(endpoint), Stopwatch.GetTimestamp());

    /// <summary>
    /// Records how long the request held the hyper thread (minus JIT time), attributed to its
    /// endpoint when routing found one, otherwise to the path key.
    /// </summary>
    public void Record(int pathSlot, Endpoint? endpoint, long elapsedTicks, TimeSpan notOurFault, long now, string method, string path)
    {
        var slot = pathSlot;
        if (endpoint is not null)
        {
            slot = EndpointSlot(endpoint);
            if (_link[pathSlot] != slot + 1) _link[pathSlot] = slot + 1;
        }
        RecordSlot(slot, endpoint, elapsedTicks - ToTicks(notOurFault), now, method, path);
    }

    /// <summary>Records a sample for an endpoint directly (server-agnostic middleware, after routing).</summary>
    public void RecordEndpoint(Endpoint endpoint, long elapsedTicks, TimeSpan notOurFault, long now, HttpRequest request) =>
        RecordSlot(EndpointSlot(endpoint), endpoint, elapsedTicks - ToTicks(notOurFault), now, request.Method, request.Path.Value ?? "/");

    private void RecordSlot(int slot, Endpoint? endpoint, long held, long now, string method, string path)
    {
        HeldHistogram.Add(held);

        var packed = _window[slot] + (1 << 16) + (held > _thresholdTicks ? 1 : 0);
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
            "{Target} holds hyper threads ({Slow}/{Window} requests over {Threshold:F2} ms, last {Held:F2} ms, e.g. {Method} {Path}); dispatching it to the thread pool for {Seconds:F0} s",
            endpoint?.DisplayName ?? $"{method} {path}", packed & 0xFFFF, Window, _thresholdTicks * 1000.0 / Stopwatch.Frequency,
            held * 1000.0 / Stopwatch.Frequency, method, path, period / (double)Stopwatch.Frequency);
    }
}

/// <summary>Exposed by hyper request contexts so <see cref="HyperDispatchMiddleware"/> can act after routing.</summary>
public interface IHyperDispatchFeature
{
    /// <summary>True while the request runs inline on a hyper thread.</summary>
    bool RunningInline { get; }

    /// <summary>True if the endpoint is demoted and the rest of the pipeline should run on the thread pool.</summary>
    bool ShouldLeaveHyperThread(Endpoint endpoint);

    /// <summary>Marks that the request moved to the thread pool (its sample is not recorded).</summary>
    void LeftHyperThread();
}

/// <summary>
/// After routing, moves requests for demoted endpoints from the hyper thread to the thread pool
/// before the endpoint runs. Covers paths the server cannot attribute before routing
/// (e.g. unique slugs). No-op on other servers.
/// </summary>
public static class HyperDispatchMiddleware
{
    public static IApplicationBuilder UseHyperDispatch(this IApplicationBuilder app) => app.Use(static (context, next) =>
    {
        var feature = context.Features.Get<IHyperDispatchFeature>();
        if (feature is { RunningInline: true } && context.GetEndpoint() is { } endpoint && feature.ShouldLeaveHyperThread(endpoint))
            return ContinueOnThreadPoolAsync(context, next, feature);
        return next(context);
    });

    private static async Task ContinueOnThreadPoolAsync(HttpContext context, RequestDelegate next, IHyperDispatchFeature feature)
    {
        feature.LeftHyperThread();
        // No SynchronizationContext on hyper threads: the continuation is queued to the thread pool.
        await Task.Yield();
        await next(context);
    }
}
