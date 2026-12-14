using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cameo;
using Cameo.Runtime.Syntax;
using Cameo.Runtime.Vm;
using Cameo.Templates;

if (args is ["cold"]) return Cold.Run();

// Steady-state public calls. Keep setup and oracle creation out of
// the counters. An explicit failure is preferable to timing an error path.
if (args is not [("measure" or "check" or "trace"), var directory, ..] || !Directory.Exists(directory))
    throw new ArgumentException("Expected measure|check|trace EXISTING_DIRECTORY [case ...]");
var only = args.Skip(2).ToHashSet(StringComparer.Ordinal);
var names = new HashSet<string>();
int failures = 0;
void Case(string name, long limit, Func<bool> operation)
{
    if (limit <= 0 || !names.Add(name)) throw new InvalidDataException(name);
    if (only.Count != 0 && !only.Contains(name)) return;
    try
    {
        Profile.RunBatch(operation, 3);
        // Include off-thread allocations for joined asynchronous and worker calls.
        // Its process counter may also include unrelated runtime activity.
        long Allocated() => name is "async" or "workers" ? GC.GetTotalAllocatedBytes(precise: true)
            : GC.GetAllocatedBytesForCurrentThread();
        long start = Allocated();
        Profile.RunBatch(operation, 1);
        long estimate = Allocated() - start;
        int count = (int)Math.Clamp(1_000_000 / Math.Max(1, estimate), 3, name == "waveform" ? 4 : 128);
        long[] bytes = new long[5];
        double[] times = new double[5];
        for (int i = 0; i < bytes.Length; i++)
        {
            start = Allocated();
            long ts = Stopwatch.GetTimestamp();
            Profile.RunBatch(operation, count);
            bytes[i] = (Allocated() - start + count - 1) / count;
            times[i] = Stopwatch.GetElapsedTime(ts).TotalMicroseconds / count;
        }
        Array.Sort(bytes);
        Array.Sort(times);
        Console.WriteLine(FormattableString.Invariant($"{name} {bytes[2]} {limit} {times[2]:F2}"));
        if (args[0] == "check" && bytes[2] > limit)
        {
            Console.Error.WriteLine($"{name} exceeded its budget by {bytes[2] - limit} bytes");
            failures++;
        }
        if (args[0] == "trace") Profile.Capture(Path.Combine(directory, name + ".nettrace"), operation, bytes[2]);
    }
    catch (Exception ex)
    {
        failures++;
        Console.Error.WriteLine(name + " " + ex);
    }
}

const string code = "fn square(n: integer) -> integer { return n * n }\nreturn square(12)\n";
const string file = "sample.cameo";
using var engine = CameoEngine.CreateHermetic();
var proto = engine.Compile(code);
Case("lex", 2_304, () => Lexer.Tokenize(code, file, true)[^1].Kind == TokenKind.Eof);
Case("parse", 5_300, () => Parser.ParseCameo(code, file) != null);
Case("format", 14_500, () => CameoFormatter.Format(code).Contains("return square(12)"));
// Include construction here so the budget covers the complete one-shot path.
// The separate cold mode isolates Check and reports first-process costs.
Case("first-check", 165_000, () =>
{
    using var fresh = CameoEngine.CreateHermetic();
    return fresh.Check(code).Count == 0;
});
// A primitive-only script can skip intrinsic binding. Measure an explicit
// library lookup and complete IDE symbol export separately to expose shifts
// in allocation cost between the three paths.
Case("first-library", 450_000, () =>
{
    using var fresh = CameoEngine.CreateHermetic();
    return fresh.Check("return math.sqrt(144)").Count == 0;
});
Case("symbols", 710_000, () =>
{
    var checker = new Cameo.Runtime.Types.TypeChecker { CollectSymbols = true };
    var result = checker.Check(Parser.Parse("return math.sqrt(144)", "symbols.tl"));
    return result.Errors.Count == 0 && result.Globals?["FILE"].TypeDef != null;
});
Case("check", 10_240, () => engine.Check(code).Count == 0);
Case("diagnostics", 4_000, () => engine.Check("return unknownName").Count != 0);
Case("compile", 16_000, () => engine.Compile(code).Protos.Length == 1);
Case("embed", 690_000, () => Cameo.Embed.EmbedCompiler.Compile(code).Success);
Case("jit", 21_000, () => Cameo.Jit.IlCompiler.TryCompile(proto.Protos[0], out var body, out _) && body != null);
Case("startup", 150_000, () => { using var e = CameoEngine.CreateHermetic(); return !e.State.Globals.GetStr("json").IsNil; });
Case("standard", 215_000, () => { using var e = new CameoEngine(); return !e.State.Globals.GetStr("json").IsNil; });
// Include actual cross-VM mapping of a captured standard function. Compile
// once outside the counters and include both worker VMs in the process total.
if (only.Count == 0 || only.Contains("workers"))
{
    var workers = engine.Compile("""
        let stringify = tostring
        let items = parallel.map([3, 4], (x: integer) -> string => stringify(x))
        return items[0] .. items[1]
        """);
    Case("workers", 710_000, () =>
    {
        using var fresh = CameoEngine.CreateHermetic();
        fresh.State.Limits.MaxParallelWorkers = 2;
        return fresh.State.Run(workers)[0].AsString == "34" && fresh.State.RunningWorkers == 0;
    });
}
Case("vm", 160, () => engine.State.Run(proto)[0].I == 144);
Case("manifest", 1_536, () => LibraryManifest.Parse("""{"name":"sample","version":"1.0.0","description":"Sample","dependencies":{}}""").Name == "sample");
Case("collection", 26_000, () =>
{
    var t = new Table();
    for (int i = 1; i <= 512; ++i) t.SetInt(i, Value.FromInt(i));
    return t.Length == 512;
});

using var host = new CameoEngine(new Cameo.Runtime.CameoRuntimeOptions { ModulePaths = [Path.GetFullPath("examples")] });
Case("cli", 416, () => CameoCommands.Parse(["check", "--json", file]).Command is CameoCheckCommand);
host.Register("twice", new Func<long,long>(x => x * 2));
void Script(string name, long limit, string source, Func<Value,bool> oracle, string path = file)
{
    Proto? chunk = null;
    Case(name, limit, () => oracle(host.State.Run(chunk ??= host.Compile(source, path))[0]));
}
Script("interop", 552, "return twice(21)", x => x.I == 42);
Script("futures", 256, "return Future.completedFuture(42).get()", x => x.I == 42);
Script("async", 4_096, "let f = Future.supplyAsync(() => Future.delay(0, 42).get()) return f.get()", x => x.I == 42);
Script("units", 2_700, "return units.qty(1500.0, \"m\").in_unit(\"km\").value", x => x.N == 1.5);
Script("safe", 256, "let n, err = safenum.intAdd(20, 22)\nreturn n", x => x.I == 42);
Script("report", 6_600, """
    import { create, renderMarkdown } from "lib.report"
    return renderMarkdown(create("Summary").paragraph("ready"))
    """, x => x.AsString.Contains("ready"), Path.GetFullPath("examples/report-tests.cameo"));

Script("hdf5", 19_000, "return hdf5.read(\"tests/data/reference-h5py.h5\", \"scalar\")", x => x.N == 3.25);
var rows = Enumerable.Range(0, 512).Select(i => $"reg_{i}").ToArray();
var json = JsonSerializer.Serialize(new { rows });
host.DefineValue("payload", JsonSerializer.Serialize(rows));
Script("decode", 36_000, "return json.decodeAs<List<string>>(payload).value().len()", x => x.I == 512);
var schema = JsonNode.Parse("""{"type":"object","required":["rows"],"properties":{"rows":{"type":"array","items":{"type":"string"}}}}""")!.AsObject();
var plan = ConfigSchema.Compile(schema);
var source = ConfigSource.Parse(json);
Case("input", 95_000, () => ConfigSource.Parse(json).Origins.Count == 514);
Case("schema", 32_000, () => ConfigSchema.Compile(schema) != null);
Case("resolve", 30_000, () => plan.Resolve(source).Json == json);
const string text = "{for r in rows}{r}=0;\n{end}";
var view = plan.CompileTemplate(text);
var model = plan.Resolve(source);
string expected = string.Concat(rows.Select(row => row + "=0;\n"));
Case("emit-csharp", 680_000, () => TemplateCSharp.Emit(text, schema).Contains("rows"));
Case("emit-js", 680_000, () => TemplateJavaScript.Emit(text, schema).Contains("rows"));
var capture = ConfigSchema.Compile(JsonNode.Parse(File.ReadAllText("examples/config/capture.schema.json"))!.AsObject());
Case("capture", 17_000, () => capture.Resolve(ConfigSource.Parse("""{"samples":960,"hz":"48 kHz"}""")).Json
    == """{"hz":48000,"ms":20.00,"samples":960,"title":"Acquisition"}""");
var baseline = ConfigSource.Parse("""{"samples":960,"hz":"48 kHz"}""");
var change = ConfigSource.Parse("""{"hz":"96 kHz"}""");
Case("layers", 20_000, () => capture.Compose([new(baseline), new(change, true)]).Json
    == """{"hz":96000,"ms":10.00,"samples":960,"title":"Acquisition"}""");
Case("template", 650_000, () => plan.CompileTemplate(text) != null);
Case("fresh", 180_000, () => view.Render(plan.Resolve(ConfigSource.Parse(json))) == expected);
Case("render", 12_500, () => view.Render(model) == expected);
var vm = plan.CompileTemplate("{if true}" + text + "{end}");
Case("expression", 320_000, () => vm.Render(model) == expected);

Case("cosim", 7_400, () =>
{
    var wheel = new Cameo.Cosim.CosimEventWheel();
    int n = 0;
    Action tick = () => n++;
    for (int i = 1; i <= 128; i++) wheel.Schedule(i, tick);
    wheel.AdvanceTo(128);
    return n == 128;
});
Case("netlist", 11_000, () => Cameo.Netlist.FlagshipNetlist.Parse("""netlist "sample" format="spice.netlist.v3" { circuit { part R1 "spice.resistor" ohms=1k net in { R1.p } net GND ground=true { R1.n } } }""").Succeeded);
string waveform = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".fst");
try
{
    Case("waveform", 21_000, () =>
    {
        using (var writer = new Cameo.Fst.FstWriter(waveform))
        {
            writer.PushScope("top");
            int signal = writer.AddVariable("data", 8);
            writer.PopScope();
            for (ulong i = 0; i < 128; i++) { writer.SetTime(i); writer.EmitInteger(signal, (long)i); }
        }
        using var reader = new Cameo.Fst.FstReader(waveform);
        return reader.Signals.Count == 1;
    });
}
finally { File.Delete(waveform); }

static string Frame(string message) => $"Content-Length: {Encoding.UTF8.GetByteCount(message)}\r\n\r\n{message}";
byte[] messages = Encoding.UTF8.GetBytes(Frame("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""")
    + Frame("""{"jsonrpc":"2.0","id":2,"method":"shutdown"}""") + Frame("""{"jsonrpc":"2.0","method":"exit"}"""));
Case("lsp", 14_000, () =>
{
    using var input = new MemoryStream(messages);
    using var output = new MemoryStream();
    return new CameoLspServer(input, output).Run() == 0 && output.Length > 0;
});
if (!only.IsSubsetOf(names)) throw new ArgumentException("Unknown workload");
return failures == 0 ? 0 : 1;
