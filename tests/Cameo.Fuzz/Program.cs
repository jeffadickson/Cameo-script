using Cameo;
using Cameo.Runtime;
using Cameo.Runtime.Stdlib;
using Cameo.Runtime.Syntax;
using Cameo.Runtime.Vm;
using SharpFuzz;

namespace Cameo.Fuzz;

/// <summary>
/// SharpFuzz / libFuzzer / AFL++ harness for Cameo codecs and hermetic script execution.
/// Select a target via <c>CAMEO_FUZZ_TARGET=mem|codecs|script|typecheck|template|all</c> (default: <c>all</c>).
/// </summary>
public static class Program
{
    public static void Main(string[] args)
    {
        string target = (args.Length > 0 ? args[0] : Environment.GetEnvironmentVariable("CAMEO_FUZZ_TARGET"))
            ?.Trim().ToLowerInvariant() ?? "all";

        Fuzzer.OutOfProcess.Run(input =>
        {
            switch (target)
            {
                case "template":
                    // Exercise the source-preserving grammar only. Leave existing multiplexed corpora stable.
                    if (input.Length <= 8192)
                    {
                        try { _ = Templates.TemplateSyntax.Parse(input); }
                        catch (ConfigException) { /* Malformed templates produce ordinary diagnostics. */ }
                    }
                    break;
                case "mem":
                    FuzzParseMem(input);
                    break;
                case "codecs":
                    FuzzCodecs(input);
                    break;
                case "script":
                    FuzzScript(input, typeCheck: false);
                    break;
                case "typecheck":
                    FuzzScript(input, typeCheck: true);
                    break;
                default:
                    if (input.Length == 0) return;
                    string payload = input[1..];
                    switch (input[0] % 4)
                    {
                        case 0: FuzzParseMem(payload); break;
                        case 1: FuzzCodecs(payload); break;
                        case 2: FuzzScript(payload, typeCheck: false); break;
                        default: FuzzScript(payload, typeCheck: true); break;
                    }
                    break;
            }
        });
    }

    private static CameoEngine CreateBoundedEngine(bool typeCheck = false)
    {
        var engine = new CameoEngine(new CameoRuntimeOptions
        {
            Libraries = CameoLibraries.Hermetic,
            MaxSteps = 10_000,
            TypeCheck = typeCheck,
        });
        engine.State.Limits.MaxArrayLength = 2048;
        engine.State.Limits.MaxStringLength = 16_384;
        return engine;
    }

    private static void FuzzParseMem(string input)
    {
        using var engine = CreateBoundedEngine();
        engine.DefineValue("input", input);
        try
        {
            engine.RunString("""
                let _, _ = hex.parseMem(input)
                let _, _ = hex.parseMem(input, { radix = "bin", length = 64 })
                """);
        }
        catch (LuaAbortException) { }
    }

    private static void FuzzCodecs(string input)
    {
        using var engine = CreateBoundedEngine();
        engine.DefineValue("input", input);
        try
        {
            engine.RunString("""
                let _, _ = hex.decode(input)
                let _, _ = base64.decode(input)
                let _, _ = csv.decode(input)
                let _, _ = json.decode(input)
                """);
        }
        catch (LuaAbortException) { }
    }

    private static void FuzzScript(string input, bool typeCheck)
    {
        using var engine = CreateBoundedEngine(typeCheck: typeCheck);
        try
        {
            engine.RunString(input);
        }
        catch (CameoSyntaxException) { }
        catch (CameoCompileException) { }
        catch (LuaException) { }
        catch (LuaAbortException) { }
    }
}
