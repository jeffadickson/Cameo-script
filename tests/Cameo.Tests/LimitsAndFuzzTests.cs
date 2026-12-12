using Cameo;
using Cameo.Runtime;
using Cameo.Runtime.Stdlib;
using Cameo.Runtime.Syntax;
using Cameo.Runtime.Vm;
using CsCheck;
using Xunit;

namespace Cameo.Tests;

/// <summary>
/// Resource-limit audit regressions and CsCheck adversarial fuzz properties covering
/// bitvectors, shifts, big-math, collection/string limits, and file-I/O codecs
/// (hex.parseMem, hex.decode, base64.decode, csv.decode, json.decode, hermetic VM).
/// </summary>
public sealed class LimitsAndFuzzTests
{
    [Fact]
    public void BitVec_ExtremeShifts_AndLongMinValue_NeverWrapOrOverflow()
    {
        Assert.Equal(long.MinValue, LuaState.IntFloorDiv(long.MinValue, -1));
        Assert.Equal(0L, LuaState.IntMod(long.MinValue, -1));
        Assert.Equal(0L, LuaState.ShiftLeft(1, long.MinValue));
        Assert.Equal(0L, LuaState.ShiftLeft(1, long.MaxValue));
        Assert.Equal(-1L, LuaState.ShiftRightArith(-1, long.MaxValue));
        Assert.Equal(0L, LuaState.ShiftRightArith(-1, long.MinValue));

        using var engine = new CameoEngine(new CameoRuntimeOptions { Libraries = CameoLibraries.Hermetic });
        var values = engine.RunString("""
            let u = bit.bv(64, "0xdeadbeefcafebabe")
            let s = bit.sint(64, -1)
            let minInt = math.mininteger
            let maxInt = math.maxinteger
            return (u << minInt) == bit.bv(64, 0),
                (u >> minInt) == bit.bv(64, 0),
                (u << maxInt) == bit.bv(64, 0),
                (u >> maxInt) == bit.bv(64, 0),
                bit.ashr(s, maxInt) == bit.sint(64, -1),
                bit.ashr(s, minInt) == bit.sint(64, 0),
                (1 << minInt) == 0,
                (1 >> minInt) == 0,
                (1 << maxInt) == 0,
                (1 >> maxInt) == 0,
                bit.ashr(-1, maxInt) == -1,
                bit.ashr(-1, minInt) == 0,
                (minInt % -1) == 0
            """);
        for (int i = 0; i < values.Length; i++)
            Assert.True(values[i].IsTruthy, $"Extreme shift/div check #{i} failed");
    }

    [Fact]
    public void BitLib_BigMathAndSliceLimits_FailFast()
    {
        using var engine = new CameoEngine(new CameoRuntimeOptions { Libraries = CameoLibraries.Hermetic });
        var values = engine.RunString("""
            let b64 = bit.bv(64, 1)
            let okRepBig, _ = pcall(() => bit.rep(1000000, b64))
            let okRepTrunc, _ = pcall(() => bit.rep(4294967297, b64))
            let b32k = bit.bv(32768, 1)
            let okConcatBig, _ = pcall(() => bit.concat(b32k, b32k, b64))
            let okBitsTrunc1, _ = pcall(() => bit.bits(255, 4294967297, 0))
            let okBitsTrunc2, _ = pcall(() => b64.bits(4294967297, 0))
            let hugeDigits = string.rep("9", 70000)
            let okHugeStr, _ = pcall(() => bit.bv(8, hugeDigits))
            return okRepBig, okRepTrunc, okConcatBig, okBitsTrunc1, okBitsTrunc2, okHugeStr
            """);
        for (int i = 0; i < values.Length; i++)
            Assert.False(values[i].IsTruthy, $"Expected failure for big-math limit check #{i}");
    }

    [Fact]
    public void ParseMem_RespectsMaxArrayLength_AndMaxSteps()
    {
        using (var engine = new CameoEngine(new CameoRuntimeOptions { Libraries = CameoLibraries.Hermetic }))
        {
            engine.State.Limits.MaxArrayLength = 256;
            var values = engine.RunString("""
                let words, err = hex.parseMem("@1000 deadbeef")
                fn badLen() {
                    let _, _ = hex.parseMem("0", { length = 1000 })
                }
                let okLen, _ = pcall(badLen)
                return words == nil, err != nil, err.kind, okLen
                """);
            Assert.True(values[0].IsTruthy);
            Assert.True(values[1].IsTruthy);
            Assert.Equal("invalid_mem", values[2].AsString);
            Assert.False(values[3].IsTruthy);
        }

        using (var stepEngine = new CameoEngine(new CameoRuntimeOptions
        {
            Libraries = CameoLibraries.Hermetic,
            MaxSteps = 50,
        }))
        {
            var abort = Assert.Throws<LuaAbortException>(() =>
                stepEngine.RunString("""return hex.parseMem("@fffff 1")"""));
            Assert.Equal(AbortReason.StepLimit, abort.Reason);
        }
    }

    [Fact]
    public void ListConcat_StringRep_Glob_AndParserDepth_RespectLimits()
    {
        using var engine = new CameoEngine();
        engine.State.Limits.MaxArrayLength = 1024;
        engine.State.Limits.MaxStringLength = 4096;

        var values = engine.RunString("""
            fn growList() {
                var xs = [1, 2, 3, 4]
                for i = 1, 20 { xs = xs + xs }
            }
            let okList, _ = pcall(growList)
            let okStr, _ = pcall(() => string.rep("a", 10000))
            let okGlob, _ = pcall(() => fs.glob("[z-a]"))
            return okList, okStr, okGlob
            """);
        Assert.False(values[0].IsTruthy);
        Assert.False(values[1].IsTruthy);
        Assert.False(values[2].IsTruthy);

        string deepExpr = new string('(', 300) + "1" + new string(')', 300);
        Assert.Throws<CameoCompileException>(() => engine.RunString("return " + deepExpr));
    }

    private static Gen<T> Pick<T>(params T[] items) =>
        Gen.Int[0, items.Length - 1].Select(i => items[i]);

    private static readonly Gen<char> AsciiChar = Gen.Char[(char)0, (char)127];
    private static readonly Gen<string> AsciiString = Gen.String[AsciiChar, 0, 80];

    [Fact]
    public void Fuzz_HexParseMem_ArbitraryAndMutatedInputs()
    {
        var tokenGen = Pick(
            " ", "\t", "\n", "\r\n", "//", "/*", "*/", "@", "0x", "0b", "_",
            "0", "1", "a", "f", "F", "g", "z", "dead_beef", "@00", "@ff", "@ffff", "@ffffffff", "@-1");
        var structuredGen = tokenGen.Array[0, 40].Select(parts => string.Concat(parts));
        var inputGen = Gen.OneOf(AsciiString, structuredGen);
        var optGen = Gen.Select(
            inputGen,
            Gen.Bool,
            Gen.Int[0, 64],
            Gen.Int[-1, 64]);

        optGen.Sample((text, isBin, start, lenOpt) =>
        {
            using var engine = new CameoEngine(new CameoRuntimeOptions
            {
                Libraries = CameoLibraries.Hermetic,
                MaxSteps = 50_000,
            });
            engine.State.Limits.MaxArrayLength = 2048;
            engine.State.Limits.MaxStringLength = 16384;
            engine.DefineValue("input", text);
            string radix = isBin ? "bin" : "hex";
            string lenField = lenOpt >= 0 ? $", length = {lenOpt}" : "";
            var res = engine.RunString($$"""
                let words, err = hex.parseMem(input, { radix = "{{radix}}", start = {{start}}{{lenField}} })
                return (words != nil && err == nil) || (words == nil && err != nil && err.kind == "invalid_mem")
                """);
            Assert.True(res[0].IsTruthy);
        }, iter: 150);
    }

    [Fact]
    public void Fuzz_Codecs_HexBase64CsvJson_NeverThrowUnhandled()
    {
        AsciiString.Sample(text =>
        {
            using var engine = new CameoEngine(new CameoRuntimeOptions
            {
                Libraries = CameoLibraries.Hermetic,
                MaxSteps = 50_000,
            });
            engine.State.Limits.MaxArrayLength = 2048;
            engine.State.Limits.MaxStringLength = 16384;
            engine.DefineValue("input", text);
            var res = engine.RunString("""
                let h, he = hex.decode(input)
                let b, be = base64.decode(input)
                let c, ce = csv.decode(input)
                let j, je = json.decode(input)
                return ((h != nil) != (he != nil))
                    && ((b != nil) != (be != nil))
                    && ((c != nil) != (ce != nil))
                    && ((j != nil) != (je != nil))
                """);
            Assert.True(res[0].IsTruthy);
        }, iter: 150);
    }

    // Reduced from CsCheck seed 8IkKL4pYQqn3. An empty field is a row,
    // whereas an unquoted blank line is deliberately ignored on input.
    [Fact]
    public void CsvKeepsSingleEmptyCell()
    {
        using var engine = new CameoEngine(new CameoRuntimeOptions { Libraries = CameoLibraries.Hermetic });
        var result = engine.RunString("""
            let csvText = csv.encode([[""]], { header = false })
            let parsed = csv.decode(csvText, { header = false })
            return #parsed
            """);
        Assert.Equal(1L, result[0].I);
    }

    [Fact]
    public void Fuzz_CsvRoundTrip_ArbitraryCells()
    {
        var cellGen = Gen.String[AsciiChar, 0, 24];
        var gridGen = cellGen.Array[1, 5].Array[1, 6];

        gridGen.Sample(rows =>
        {
            int cols = rows.Max(r => r.Length);
            using var engine = new CameoEngine(new CameoRuntimeOptions
            {
                Libraries = CameoLibraries.Hermetic,
                TypeCheck = false,
            });
            var outer = new LuaList(engine.State);
            foreach (var r in rows)
            {
                var inner = new LuaList(engine.State);
                for (int k = 0; k < cols; k++)
                    inner.Items.Add(Value.FromString(k < r.Length ? r[k] : ""));
                outer.Items.Add(Value.FromUserdata(inner));
            }
            engine.State.Globals.SetStr("rows", Value.FromUserdata(outer));

            var res = engine.RunString("""
                let text = csv.encode(rows, { header = false })
                let parsed, err = csv.decode(text, { header = false })
                if err != nil { return false }
                if #parsed != rows.len() { return false }
                for r = 1, #parsed {
                    let expected = rows[r - 1]
                    if #parsed[r] != expected.len() { return false }
                    for c = 1, #parsed[r] {
                        if parsed[r][c] != expected[c - 1] { return false }
                    }
                }
                return true
                """);
            Assert.True(res[0].IsTruthy);
        }, iter: 80);
    }

    [Fact]
    public void Fuzz_BitVec_ShiftsAndArithmetic_EdgeValues()
    {
        var shiftGen = Gen.OneOf(
            Gen.Long[-256, 256],
            Pick(long.MinValue, long.MaxValue, -65536L, 65536L, -1L, 0L, 1L));
        var gen = Gen.Select(Gen.Int[1, 128], Gen.Bool, Gen.Long, shiftGen);

        gen.Sample((width, signed, val, shift) =>
        {
            using var engine = new CameoEngine(new CameoRuntimeOptions { Libraries = CameoLibraries.Hermetic });
            engine.DefineValue("val", val);
            engine.DefineValue("shift", shift);
            string ctor = signed ? "bit.sint" : "bit.bv";
            var res = engine.RunString($$"""
                let x = {{ctor}}({{width}}, val)
                let a = x << shift
                let b = x >> shift
                let c = bit.ashr(x, shift)
                return a.width == {{width}} && b.width == {{width}} && c.width == {{width}}
                """);
            Assert.True(res[0].IsTruthy);
        }, iter: 100);
    }

    [Fact]
    public void Fuzz_HermeticExecution_NeverThrowsUnexpectedClrException()
    {
        var fragGen = Pick(
            "let x = ", "var y = ", "return ", "if ", " { ", " } ", "(", ")", "[", "]",
            "0", "1", "-1", "math.mininteger", "math.maxinteger", "true", "false", "nil", "\"abc\"",
            " + ", " - ", " * ", " % ", " << ", " >> ", " & ", " | ", " ^ ", "\n", "; ");
        var progGen = Gen.OneOf(
            AsciiString,
            fragGen.Array[1, 20].Select(parts => string.Concat(parts)));

        progGen.Sample(src =>
        {
            using var engine = new CameoEngine(new CameoRuntimeOptions
            {
                Libraries = CameoLibraries.Hermetic,
                MaxSteps = 2_000,
                TypeCheck = false,
            });
            engine.State.Limits.MaxArrayLength = 512;
            engine.State.Limits.MaxStringLength = 2048;
            try
            {
                engine.RunString(src);
            }
            catch (CameoSyntaxException) { }
            catch (CameoCompileException) { }
            catch (LuaException) { }
            catch (LuaAbortException) { }
        }, iter: 150);
    }
}
