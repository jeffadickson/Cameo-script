using System.Diagnostics;
using Cameo;

internal static class Cold
{
    // Separate process-first costs from per-engine work and a subsequent edit.
    // Construction and diagnostic validation stay outside the measurement.
    internal static int Run()
    {
        const string script = "fn square(n: integer) -> integer { return n * n }\nreturn square(12)\n";
        string edited = script.Replace("(12)", "(13)");
        const int samples = 21;
        for (int pass = 0; pass < 2; pass++)
        {
            long[] bytes = new long[samples];
            double[] times = new double[samples];
            for (int i = -4; i < samples; i++)
            {
                using var engine = CameoEngine.CreateHermetic();
                if (pass == 1 && engine.Check(script).Count != 0) throw new InvalidDataException(script);
                long start = GC.GetAllocatedBytesForCurrentThread();
                long timestamp = Stopwatch.GetTimestamp();
                var diagnostics = engine.Check(pass == 0 ? script : edited);
                double elapsed = Stopwatch.GetElapsedTime(timestamp).TotalMicroseconds;
                long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
                if (diagnostics.Count != 0) throw new InvalidDataException(diagnostics[0].ToString());
                if (i == -4 && pass == 0) Console.WriteLine($"Process-first {allocated} B {elapsed:F1} us");
                if (i < 0) continue;
                bytes[i] = allocated;
                times[i] = elapsed;
            }
            Array.Sort(bytes);
            Array.Sort(times);
            Console.WriteLine($"{(pass == 0 ? "Fresh" : "Edit")} {bytes[samples / 2]} B {times[samples / 2]:F1} us");
        }
        return 0;
    }
}
