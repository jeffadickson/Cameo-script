using System.Text;
using System.Text.Json.Nodes;
using Cameo.Runtime;
using Cameo.Runtime.Interop;
using Cameo.Runtime.Syntax;
using Cameo.Runtime.Types;
using Cameo.Runtime.Vm;
using SharpUnits;
using Xunit;

namespace Cameo.Tests;

public sealed class HostInteropEnhancementsTests
{
    [HostHandle("TestNet")]
    public readonly record struct TestNetHandle(string Value) : IHostHandle
    {
        public string HandleValue => Value;
    }

    [HostHandle("TestComp")]
    public readonly record struct TestCompHandle(string Value) : IHostHandle
    {
        public string HandleValue => Value;
    }

    [HostHandle("FlexNet", AllowString = true)]
    public readonly record struct FlexNetHandle(string Value) : IHostHandle
    {
        public string HandleValue => Value;
    }

    [HostRecord(Name = "DividerDto")]
    public sealed record DividerDto(double RTopOhm, double RBotOhm, string Label);

    public sealed class QueryCtx
    {
        [Expose]
        public int Count => 42;

        [Expose]
        public bool IsAbove(int threshold) => Count > threshold;
    }

    private sealed class EnhancementsHost
    {
        public string? LastSpanFile { get; private set; }
        public int LastSpanLine { get; private set; }
        public List<Func<QueryCtx, bool>> Deferred { get; } = [];

        [Expose]
        public string AcceptRange([Unit("V")] QuantityRange range) =>
            $"{range.Min.AsGeneric<double>().In(SharpUnits.Units.Volt).Value:G}..{range.Max.AsGeneric<double>().In(SharpUnits.Units.Volt).Value:G}";

        [Expose]
        public string AcceptFlexVoltage([Unit("V", AllowString = true, AllowRange = true)] string spec) => spec;

        [Expose]
        public double AcceptFlexOhm([Unit("Ohm", AllowString = true)] double ohms) => ohms;

        [Expose]
        public TestNetHandle Net(string name) => new(name);

        [Expose]
        public TestCompHandle Comp(string refDes) => new(refDes);

        [Expose]
        public string Wire(TestCompHandle comp, string pin, TestNetHandle net) =>
            $"{comp.Value}.{pin}->{net.Value}";

        [Expose]
        public string WireFlex(TestCompHandle comp, FlexNetHandle net) =>
            $"{comp.Value}->{net.Value}";

        [Expose]
        public string CaptureLocation(string tag, [CallerSpan] ScriptSourceSpan? span = null)
        {
            LastSpanFile = span?.File;
            LastSpanLine = span?.Line ?? 0;
            return $"{tag}@{LastSpanFile}:{LastSpanLine}";
        }

        [Expose]
        public void AddCheck(Func<QueryCtx, bool> pred) => Deferred.Add(pred);

        [Expose]
        public int InvokeCallback(CameoCallback cb, int x) => cb.Invoke<int>(x);

        [Expose]
        public DividerDto GetDivider() => new(10_000.0, 4_700.0, "E96");

        [Expose]
        public CameoResult<DividerDto, string> TryDivide(bool succeed) =>
            succeed
                ? CameoResult<DividerDto, string>.Ok(GetDivider())
                : CameoResult<DividerDto, string>.Err("invalid ratio");
    }

    private sealed class TestLspProvider : ICameoLspHostProvider
    {
        public void ConfigureEngine(CameoEngine engine, string documentUri, string filePath)
        {
            engine.Expose("hw", new EnhancementsHost());
        }

        public IReadOnlyList<LspHostDiagnostic> GetDiagnostics(
            string documentUri,
            string filePath,
            string text,
            Chunk? ast,
            CheckResult check) =>
            [new LspHostDiagnostic(2, 1, 5, 2, "HOST-001", "HostCheck", "Custom host lint warning")];

        public IReadOnlyList<LspHostCompletion> GetCompletions(
            string documentUri,
            string filePath,
            string text,
            int line,
            int character) =>
            [new LspHostCompletion("customPartToken", 12, "Host part completion")];
    }

    [Fact]
    public void QuantityRange_Literals_Tolerance_And_AllowString_Work_With_DimensionSafety()
    {
        using var engine = new CameoEngine();
        var host = new EnhancementsHost();
        engine.Expose("hw", host);

        var res = engine.RunString("""
            let r1 = 2.7V..3.3V
            let r2 = 3.3V +/- 5%
            let r3 = 3.3V ± 0.1V
            let r4 = 100mV..3.3V
            let s1 = hw.acceptRange(r1)
            let s2 = hw.acceptRange(r2)
            let s3 = hw.acceptRange(3.3V)
            let f1 = hw.acceptFlexVoltage(3.3V +/- 5%)
            let f2 = hw.acceptFlexVoltage("2.7V..3.3V")
            let o1 = hw.acceptFlexOhm("4.7kOhm")
            let o2 = hw.acceptFlexOhm(2.2kOhm)
            let txt = "nom=" .. 3.3V
            return { s1, s2, s3, f1, f2, o1, o2, txt, r2.contains(3.2V), r2.contains(4.0V), r4.min.in_unit("V").value }
            """);

        var tbl = res[0].AsTable;
        Assert.Equal("2.7..3.3", tbl.GetInt(1).AsString);
        Assert.Equal("3.3..3.3", tbl.GetInt(3).AsString);
        Assert.Equal("2.7V..3.3V", tbl.GetInt(5).AsString);
        Assert.Equal(4700.0, tbl.GetInt(6).AsDouble, 6);
        Assert.Equal(2200.0, tbl.GetInt(7).AsDouble, 6);
        Assert.True(tbl.GetInt(9).I != 0);
        Assert.True(tbl.GetInt(10).I == 0);
        Assert.Equal(0.1, tbl.GetInt(11).AsDouble, 6);

        var badDim = engine.TryRunString("return 2.7V..10kOhm");
        if (badDim is not CompileFailed cf)
            Assert.Fail($"Expected CompileFailed, got {badDim}");
        else
            Assert.Contains("incompatible physical dimensions", cf.Diagnostics[0].Message, StringComparison.OrdinalIgnoreCase);

        var badParamDim = engine.TryRunString("return hw.acceptRange(1kOhm..2kOhm)");
        Assert.True(badParamDim is CompileFailed, $"Expected CompileFailed, got {badParamDim}");
    }

    [Fact]
    public void Callbacks_And_CallerSpan_Work_And_Preserve_Optional_Args()
    {
        using var engine = new CameoEngine();
        var host = new EnhancementsHost();
        engine.Expose("hw", host);

        var res = engine.RunString("""
            hw.addCheck((q) => q.isAbove(40))
            hw.addCheck((q) => q.isAbove(100))
            let loc = hw.captureLocation("probe")
            let doubled = hw.invokeCallback((n: integer) => n * 2, 21)
            return { loc, doubled }
            """, "boards/sample.cameo");

        var tbl = res[0].AsTable;
        Assert.Equal("probe@boards/sample.cameo:3", tbl.GetInt(1).AsString);
        Assert.Equal(42, tbl.GetInt(2).I);
        Assert.Equal(2, host.Deferred.Count);
        var ctx = new QueryCtx();
        Assert.True(host.Deferred[0](ctx));
        Assert.False(host.Deferred[1](ctx));
    }

    [Fact]
    public void HostHandle_Enforces_Nominal_Identity_At_CompileTime_And_Supports_Interpolation()
    {
        using var engine = new CameoEngine();
        var host = new EnhancementsHost();
        engine.Expose("hw", host);

        var ok = engine.RunString("""
            let n = hw.net("VCC")
            let u = hw.comp("U1")
            let w = hw.wire(u, "1", n)
            let wf = hw.wireFlex(u, "GND")
            let s = $"net={n}, {n .. '_ALT'}"
            return { w, wf, s }
            """);

        var tbl = ok[0].AsTable;
        Assert.Equal("U1.1->VCC", tbl.GetInt(1).AsString);
        Assert.Equal("U1->GND", tbl.GetInt(2).AsString);
        Assert.Equal("net=VCC, VCC_ALT", tbl.GetInt(3).AsString);

        // Swapping TestNetHandle and TestCompHandle must fail static type checking.
        var swapped = engine.TryRunString("""
            let n = hw.net("VCC")
            let u = hw.comp("U1")
            return hw.wire(n, "1", u)
            """);
        Assert.True(swapped is CompileFailed, $"Expected CompileFailed, got {swapped}");
    }

    [Fact]
    public void HostRecord_And_CameoResult_Marshal_With_TypeCheck_And_Match()
    {
        using var engine = new CameoEngine();
        var host = new EnhancementsHost();
        engine.Expose("hw", host);

        var res = engine.RunString("""
            let d = hw.getDivider()
            let r1 = hw.tryDivide(true)
            let r2 = hw.tryDivide(false)
            let msg = match r2 {
                Ok(v) => v.label,
                Err(e) => "ERR:" .. e
            }
            return { d.rTopOhm, d.label, r1.isOk(), r1.value().rBotOhm, msg }
            """);

        var tbl = res[0].AsTable;
        Assert.Equal(10_000.0, tbl.GetInt(1).AsDouble);
        Assert.Equal("E96", tbl.GetInt(2).AsString);
        Assert.True(tbl.GetInt(3).I != 0);
        Assert.Equal(4_700.0, tbl.GetInt(4).AsDouble);
        Assert.Equal("ERR:invalid ratio", tbl.GetInt(5).AsString);
    }

    [Fact]
    public void Ast_Captures_CommentTrivia_And_Native_Statement_Annotations()
    {
        const string source = """
            // @req[impl HW-001@v1 Main power rail]
            @req("HW-002@v1", kind = "verify", summary = "Check margin")
            @waive("ERC-001", target = "R1", reason = "Intentional")
            let x = 1 + 2
            return x
            """;

        Chunk chunk = Parser.ParseCameo(LuaText.Encode(source), "test.cameo");
        Assert.NotNull(chunk.Comments);
        Assert.Single(chunk.Comments!);
        Assert.Contains("@req[impl HW-001@v1", chunk.Comments![0].Text);

        Assert.NotNull(chunk.Annotations);
        Assert.Equal(3, chunk.Annotations!.Count);
        Assert.True(chunk.Annotations[0].FromComment);
        Assert.Equal("req", chunk.Annotations[0].Name);
        Assert.Equal("req", chunk.Annotations[1].Name);
        Assert.False(chunk.Annotations[1].FromComment);
        Assert.Equal("HW-002@v1", chunk.Annotations[1].Arguments["0"]);
        Assert.Equal("verify", chunk.Annotations[1].Arguments["kind"]);
        Assert.Equal("waive", chunk.Annotations[2].Name);
        Assert.Equal("R1", chunk.Annotations[2].Arguments["target"]);

        // Attached onto `let x = 1 + 2`
        Assert.NotNull(chunk.Body.Stats[0].Annotations);
        Assert.Equal(2, chunk.Body.Stats[0].Annotations!.Count);

        // Formatter must round-trip cleanly with native @... annotations
        string formatted = CameoFormatter.Format(source, "test.cameo");
        Assert.Contains("@req(\"HW-002@v1\"", formatted);
    }

    [Fact]
    public void CameoLspServer_Invokes_ICameoLspHostProvider()
    {
        const string source = """
            let v = hw.acceptRange(2.7V..3.3V)
            """;
        const string uri = "file:///workspace/test.cameo";

        using var input = new MemoryStream();
        using var output = new MemoryStream();

        void Write(JsonObject obj)
        {
            byte[] body = Encoding.UTF8.GetBytes(obj.ToJsonString());
            byte[] hdr = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
            input.Write(hdr, 0, hdr.Length);
            input.Write(body, 0, body.Length);
        }

        Write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "initialize", ["params"] = new JsonObject() });
        Write(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "initialized", ["params"] = new JsonObject() });
        Write(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "textDocument/didOpen",
            ["params"] = new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = uri, ["languageId"] = "cameo", ["version"] = 1, ["text"] = source }
            }
        });
        Write(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 2,
            ["method"] = "textDocument/completion",
            ["params"] = new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = uri },
                ["position"] = new JsonObject { ["line"] = 0, ["character"] = 11 }
            }
        });
        Write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 3, ["method"] = "shutdown" });
        Write(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "exit" });

        input.Position = 0;
        var server = new CameoLspServer(input, output, new TestLspProvider());
        Assert.Equal(0, server.Run());

        string raw = Encoding.UTF8.GetString(output.ToArray());
        Assert.Contains("\"HOST-001\"", raw);
        Assert.DoesNotContain("unknown variable: hw", raw);
        Assert.Contains("acceptRange", raw);
    }
}
