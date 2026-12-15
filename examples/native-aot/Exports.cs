using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace CameoNative;

/// <summary>Caller-owned C buffers only. No managed exception may cross the ABI.</summary>
internal static unsafe class Exports
{
    [UnmanagedCallersOnly(EntryPoint = "cameo_eval_v1", CallConvs = [typeof(CallConvCdecl)])]
    internal static int Evaluate(byte* source, int length, double* result, byte* error, int capacity)
    {
        if (error == null || capacity <= 0) return 1;
        error[0] = 0;
        if (source == null || length < 0 || result == null) return 1;
        try
        {
            var outcome = Evaluation.Run(new ReadOnlySpan<byte>(source, length));
            if (outcome.Status == 0) *result = outcome.Number;
            else WriteError(error, capacity, outcome.Error!);
            return outcome.Status;
        }
        catch (Exception ex)
        {
            try { WriteError(error, capacity, ex.Message); }
            catch (Exception) { error[0] = 0; }
            return 5;
        }
    }

    // Clip at a Unicode scalar boundary and reserve the final byte for the C terminator.
    private static void WriteError(byte* error, int capacity, string message)
    {
        var remaining = new Span<byte>(error, capacity - 1);
        foreach (var rune in message.EnumerateRunes())
        {
            if (!rune.TryEncodeToUtf8(remaining, out int written)) break;
            remaining = remaining[written..];
        }
        error[capacity - 1 - remaining.Length] = 0;
    }

    // Benchmark only. Sample on the calling thread immediately before and after the loop.
    [UnmanagedCallersOnly(EntryPoint = "cameo_allocated_v1", CallConvs = [typeof(CallConvCdecl)])]
    internal static long Allocated() => GC.GetAllocatedBytesForCurrentThread();
}
