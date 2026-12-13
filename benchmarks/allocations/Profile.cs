using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Clr;
using System.Diagnostics.Tracing;
using System.Runtime.CompilerServices;

/// <summary>Collect stacks separately from uninstrumented allocation counters.</summary>
internal static class Profile
{
    // Preserve an identifiable stack boundary so trace plumbing and background
    // runtime work cannot be attributed to the workload.
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void RunBatch(Func<bool> work, int count)
    {
        for (int i = 0; i < count; i++)
            if (!work()) throw new InvalidDataException("Allocation workload returned unexpected output");
    }

    internal static void Capture(string path, Func<bool> work, long bytes)
    {
        var provider = new EventPipeProvider(ClrTraceEventParser.ProviderName, EventLevel.Verbose,
            (long)ClrTraceEventParser.Keywords.GC);
        using (var destination = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
        using (var session = new DiagnosticsClient(Environment.ProcessId).StartEventPipeSession([provider]))
        {
            var copy = session.EventStream.CopyToAsync(destination);
            try
            {
                // Target roughly 250 allocation ticks, with a bound on tiny operations.
                RunBatch(work, (int)Math.Clamp(28_000_000 / Math.Max(1, bytes), 5, path.EndsWith("waveform.nettrace", StringComparison.Ordinal) ? 64 : 200000));
            }
            finally
            {
                session.Stop();
                copy.GetAwaiter().GetResult();
            }
        }
        Read(path);
    }

    internal static void Read(string path)
    {
        using var log = new TraceLog(TraceLog.CreateFromEventPipeDataFile(path));
        var counts = new Dictionary<string, int>();
        int total = 0;
        foreach (var ev in log.Events)
        {
            if (ev is not GCAllocationTickTraceData tick) continue;
            var frames = new List<string>();
            bool measured = false;
            for (var frame = ev.CallStack(); frame != null; frame = frame.Caller)
            {
                var name = frame.CodeAddress.FullMethodName;
                if (name.Contains("Profile.RunBatch", StringComparison.Ordinal)) { measured = true; break; }
                frames.Add(name);
            }
            if (!measured) continue;
            string site = string.Join(" > ", frames.Where(x => x.StartsWith("Cameo.", StringComparison.Ordinal)
                || x.StartsWith("Json.Schema.", StringComparison.Ordinal)).Take(2).Select(x => x.Split('(')[0]));
            string key = tick.TypeName + " " + site;
            counts[key] = counts.GetValueOrDefault(key) + 1;
            total++;
        }
        Console.WriteLine($"ticks {total} lost {log.EventsLost}");
        foreach (var pair in counts.OrderByDescending(x => x.Value).Take(10))
            Console.WriteLine($"  {pair.Value} {pair.Key}");
        if (total == 0 || log.EventsLost != 0) throw new InvalidDataException("Missing or incomplete allocation stacks");
    }
}
