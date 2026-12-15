using System.Diagnostics;
using System.Globalization;
using CameoNative;

// Match the Python workload. Include preparation in the first latency measurement.
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
byte[] source = File.ReadAllBytes(args[0]);
int iterations = int.Parse(args[^1]);
long start = Stopwatch.GetTimestamp();
using var prepared = args.Contains("--prepared") ? Prepare() : null;
Prepared Prepare()
{
    var (program, _, detail) = Prepared.Create(source, false);
    return program ?? throw new InvalidOperationException(detail);
}
double Run()
{
    var (status, number, error) = prepared == null ? Evaluation.Run(source) : prepared.Invoke([]);
    if (status != 0) throw new InvalidOperationException(error);
    return number;
}

double first = Run();
Console.WriteLine($"{first:R} {Stopwatch.GetElapsedTime(start).TotalMilliseconds:R}");
Console.Out.Flush();
if (iterations == 0) return;
for (int i = 0; i < 50; i++) Run();
long before = GC.GetAllocatedBytesForCurrentThread();
start = Stopwatch.GetTimestamp();
double sum = 0;
for (int i = 0; i < iterations; i++) sum += Run();
double elapsed = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
Console.WriteLine($"{sum:R} {elapsed / iterations:R} {(double)allocated / iterations:R} {Process.GetCurrentProcess().PeakWorkingSet64}");
