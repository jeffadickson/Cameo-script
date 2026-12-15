using Cameo;
using Cameo.Runtime;
using System.Text;

namespace CameoNative;

/// <summary>Shared execution path for the managed baseline and the native library.</summary>
internal static class Evaluation
{
    private static readonly UTF8Encoding Strict = new(false, true);

    // Every call owns a new checked VM. No globals, script objects or pointers escape it.
    internal static (int Status, double Number, string? Error) Run(ReadOnlySpan<byte> source)
    {
        string text;
        try { text = Strict.GetString(source); }
        catch (DecoderFallbackException) { return (1, 0, "Invalid UTF-8 source"); }

        using var engine = CameoEngine.CreateHermetic(maxSteps: 1_000_000);
        return engine.TryRunString(text).Value switch
        {
            RunCompleted { Values: [var value] } when value.IsNumber => (0, value.AsDouble, null),
            RunCompleted => (4, 0, "Return exactly one number. Convert quantities with .in_unit(\"W\").value or another explicit unit."),
            CompileFailed failure => (2, 0, new CameoCompileException(failure.Diagnostics).Message),
            RuntimeFailed failure => (3, 0, failure.Message),
            RunAborted abort => (3, 0, $"Aborted: {abort.Reason}"),
            RunExited exit => (3, 0, $"Exited: {exit.Code}"),
            _ => (5, 0, "Unknown engine outcome")
        };
    }
}
