using System.Text.Json;
using System.Text.Json.Serialization;

namespace HelloHyper;

public sealed record GreetRequest(string Name);

public sealed record GreetResponse(string Greeting);

public sealed record HelloResponse(string Message, string? Remote, string Protocol, string? Query);

public sealed record StatsSnapshot(
    long AllocatedBytes,
    int Gen0,
    int Gen1,
    int Gen2,
    int GcPauses,
    double GcPauseTotalMs,
    double GcPauseMaxMs,
    long GcHeapBytes,
    double CpuMs,
    long WorkingSetBytes,
    long PrivateBytes,
    long PeakWorkingSetBytes,
    int Threads,
    long ThreadPoolWorkItems,
    long LockContentions,
    long[] InlineHeldHistogramUs);

/// <summary>Source-generated JSON metadata (required for Native AOT, also used with JIT).</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(GreetRequest))]
[JsonSerializable(typeof(GreetResponse))]
[JsonSerializable(typeof(HelloResponse))]
[JsonSerializable(typeof(StatsSnapshot))]
internal sealed partial class AppJsonContext : JsonSerializerContext;
