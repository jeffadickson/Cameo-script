using System.Diagnostics;

namespace Cameo.Runtime.Vm;

/// <summary>Owner-thread observations for one script run, excluding CLI and engine setup.</summary>
public sealed record ExecutionProfile(double ElapsedMs, long OwnerAllocatedBytes, long ListGrowths,
    long ModuleLoads, IReadOnlyList<FunctionProfile> Functions);

/// <summary>Frame entries and automatic compilation observations grouped by prototype identity.</summary>
public sealed record FunctionProfile(string File, string Name, int Line, long Calls, long TieredCalls,
    long Attempts, double CompileMs, string? Failure);

public sealed partial class LuaState
{
    // Workers have their own state. Keep timing and allocation data out of script globals.
    internal ProfileCollector? Profile;
}

internal sealed class ProfileCollector
{
    private sealed class Counts
    {
        internal long Calls, TieredCalls, Attempts;
        internal double CompileMs;
        internal string? Failure;
    }

    private readonly Dictionary<Proto, Counts> functions = new();
    private readonly long start = Stopwatch.GetTimestamp();
    private readonly long allocated = GC.GetAllocatedBytesForCurrentThread();
    internal long ListGrowths, ModuleLoads;

    private Counts Get(Proto proto)
    {
        if (!functions.TryGetValue(proto, out var counts)) functions.Add(proto, counts = new());
        return counts;
    }

    internal void Enter(Proto proto, bool tiered = false)
    {
        var counts = Get(proto);
        counts.Calls++;
        if (tiered) counts.TieredCalls++;
    }

    internal void Compile(Proto proto, long timestamp, string? failure)
    {
        var elapsed = Stopwatch.GetElapsedTime(timestamp);
        var counts = Get(proto);
        counts.Attempts++;
        counts.CompileMs += elapsed.TotalMilliseconds;
        counts.Failure = failure;
    }

    internal ExecutionProfile Finish() => new(Stopwatch.GetElapsedTime(start).TotalMilliseconds,
        GC.GetAllocatedBytesForCurrentThread() - allocated, ListGrowths, ModuleLoads,
        functions.Select(f => new FunctionProfile(f.Key.ChunkName, f.Key.Name, f.Key.LineDefined,
            f.Value.Calls, f.Value.TieredCalls, f.Value.Attempts, f.Value.CompileMs, f.Value.Failure)).ToArray());
}
