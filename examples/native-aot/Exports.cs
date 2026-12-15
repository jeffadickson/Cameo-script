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
        catch (Exception ex) { return Unexpected(error, capacity, ex); }
    }

    // VM state is thread-affine. Tokens are process-wide serials, never object addresses.
    // A foreign thread or a stale token cannot access another thread's VM.
    [ThreadStatic] private static Dictionary<long, Prepared>? _programs;
    private static long _next;

    [UnmanagedCallersOnly(EntryPoint = "cameo_prepare_v1", CallConvs = [typeof(CallConvCdecl)])]
    internal static int Prepare(byte* source, int length, int function, long* handle, byte* error, int capacity)
    {
        if (error == null || capacity <= 0) return 1;
        error[0] = 0;
        if (source == null || length < 0 || handle == null || function is not (0 or 1)) return 1;
        try
        {
            var (program, status, detail) = Prepared.Create(new ReadOnlySpan<byte>(source, length), function == 1);
            if (program == null)
            {
                WriteError(error, capacity, detail!);
                return status;
            }
            long token = Interlocked.Increment(ref _next);
            try { (_programs ??= new()).Add(token, program); }
            catch { program.Dispose(); throw; }
            *handle = token;
            return 0;
        }
        catch (Exception ex) { return Unexpected(error, capacity, ex); }
    }

    [UnmanagedCallersOnly(EntryPoint = "cameo_invoke_v1", CallConvs = [typeof(CallConvCdecl)])]
    internal static int Invoke(long handle, double* arguments, int count, double* result, byte* error, int capacity)
    {
        if (error == null || capacity <= 0) return 1;
        error[0] = 0;
        if (result == null || count < 0 || (arguments == null && count != 0)) return 1;
        try
        {
            if (_programs == null || !_programs.TryGetValue(handle, out var program))
            {
                WriteError(error, capacity, "Closed or foreign-thread program");
                return 6;
            }
            var outcome = program.Invoke(new ReadOnlySpan<double>(arguments, count));
            if (outcome.Status == 0) *result = outcome.Number;
            else WriteError(error, capacity, outcome.Error!);
            return outcome.Status;
        }
        catch (Exception ex) { return Unexpected(error, capacity, ex); }
    }

    [UnmanagedCallersOnly(EntryPoint = "cameo_close_v1", CallConvs = [typeof(CallConvCdecl)])]
    internal static int Close(long handle)
    {
        try
        {
            if (_programs == null || !_programs.Remove(handle, out var program)) return 6;
            program.Dispose();
            return 0;
        }
        catch (Exception) { return 5; }
    }

    private static int Unexpected(byte* error, int capacity, Exception ex)
    {
        try { WriteError(error, capacity, ex.Message); }
        catch (Exception) { error[0] = 0; }
        return 5;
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
