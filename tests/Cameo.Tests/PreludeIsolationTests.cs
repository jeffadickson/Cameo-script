using System.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace Cameo.Tests;

public class PreludeIsolationTests(ITestOutputHelper output)
{
    // Include engine construction and a checked script. Timings are observations,
    // never pass conditions. Run this filter alone for a fresh test process.
    [Fact]
    public void MeasureRepeatedEngineStartup()
    {
        static void Run()
        {
            using var engine = new CameoEngine();
            Assert.Equal(3, engine.RunString("let xs = [1,2,3] return xs.len()")[0].I);
        }
        foreach (int count in new[] { 1, 20 })
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < count; i++) Run();
            double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            output.WriteLine($"{count} engines, {bytes / count} owner bytes and {ms / count:F2} ms per engine");
        }
    }

    [Fact]
    public void ConcurrentCheckersRetainPrivateDeclarationsAndDiagnostics()
    {
        Parallel.For(0, 12, new ParallelOptions { MaxDegreeOfParallelism = 3 }, i =>
        {
            using var engine = i % 2 == 0 ? CameoEngine.CreateHermetic() : new CameoEngine();
            engine.DeclareGlobal($"global local_{i}: integer");
            Assert.Empty(engine.Check($"return local_{i}"));
            Assert.NotEmpty(engine.Check($"return local_{i + 1}"));
            Assert.NotEmpty(engine.Check("let broken = ["));
            Assert.Empty(engine.Check("return [1,2].len()"));
        });
    }
}
