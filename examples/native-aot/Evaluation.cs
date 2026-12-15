using Cameo;
using Cameo.Runtime;
using Cameo.Runtime.Vm;
using System.Text;

namespace CameoNative;

/// <summary>Shared execution path for the managed baseline and the native library.</summary>
internal static class Evaluation
{
    internal static readonly UTF8Encoding Strict = new(false, true);

    // Every call owns a new checked VM. No globals, script objects or pointers escape it.
    internal static (int Status, double Number, string? Error) Run(ReadOnlySpan<byte> source)
    {
        string text;
        try { text = Strict.GetString(source); }
        catch (DecoderFallbackException) { return (1, 0, "Invalid UTF-8 source"); }

        using var engine = CameoEngine.CreateHermetic(maxSteps: 1_000_000);
        return Result(engine.TryRunString(text));
    }

    internal static (int Status, double Number, string? Error) Result(RunResult result) =>
        result.Value switch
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

/// <summary>One checked chunk or returned function and the VM that owns its captured state.</summary>
internal sealed class Prepared : IDisposable
{
    private readonly CameoEngine _engine;
    private readonly Value _target;
    private readonly Value[] _arguments;

    private Prepared(CameoEngine engine, Value target, int arity)
    {
        _engine = engine;
        _target = target;
        _arguments = new Value[arity];
    }

    // Transfer ownership only after compilation and optional module initialization succeed.
    internal static (Prepared? Program, int Status, string? Error) Create(ReadOnlySpan<byte> source, bool function)
    {
        string text;
        try { text = Evaluation.Strict.GetString(source); }
        catch (DecoderFallbackException) { return (null, 1, "Invalid UTF-8 source"); }
        var engine = CameoEngine.CreateHermetic(maxSteps: 1_000_000);
        Prepared? program = null;
        try
        {
            var chunk = engine.State.MakeFunction(engine.Runtime.Compile(text, "chunk.cameo"));
            if (!function) program = new Prepared(engine, chunk, 0);
            else
            {
                var init = engine.Runtime.TryCall(chunk);
                if (init.Value is RunCompleted { Values: [var fn] } &&
                    fn.O is Closure { Proto.IsVarArg: false } closure &&
                    closure.Proto.NumericParameters.Length == closure.Proto.NumParams &&
                    closure.Proto.NumericParameters.All(kind => kind == ValueKind.Float))
                    program = new Prepared(engine, fn, closure.Proto.NumParams);
                else if (init.Value is RunCompleted)
                    return (null, 4, "Return one fixed-arity Cameo function with number parameters");
                else
                {
                    var failure = Evaluation.Result(init);
                    return (null, failure.Status, failure.Error);
                }
            }
            return (program, 0, null);
        }
        catch (CameoCompileException ex) { return (null, 2, ex.Message); }
        finally { if (program == null) engine.Dispose(); }
    }

    internal (int Status, double Number, string? Error) Invoke(ReadOnlySpan<double> arguments)
    {
        if (arguments.Length != _arguments.Length)
            return (1, 0, $"Expected {_arguments.Length} numeric arguments, got {arguments.Length}");
        for (int i = 0; i < arguments.Length; i++) _arguments[i] = Value.FromFloat(arguments[i]);
        // TryCall resets the step budget and drains the same scheduler as TryRunString.
        return Evaluation.Result(_engine.Runtime.TryCall(_target, _arguments));
    }

    public void Dispose() => _engine.Dispose();
}