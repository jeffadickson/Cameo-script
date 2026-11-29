using System.Text.Json;
using Cameo;
using Cameo.Runtime;
using Xunit;

namespace Cameo.Tests;

/// <summary>
/// Verification suite for StrictDoc specification <c>docs/requirements/cameo-high-leverage.sdoc</c>
/// (CAMEO-HL-001 through CAMEO-HL-005).
/// </summary>
public sealed class CameoHighLeverageTests
{
    [Fact]
    public void CameoHl001_ArithmeticRightShiftAndNestedGenerics()
    {
        const string src = """
            let a = -16 >>> 2
            let b = 16 >>> 2
            let c = -1 >>> 64
            let d = 100 >>> 64
            var v = -32
            v >>>= 3
            let nested: List<List<List<integer>>> = [[[1, 2]]]
            return a, b, c, d, v, nested[0][0][1]
            """;

        using var engine = CameoEngine.CreateHermetic();
        var check = engine.Check(src, "hl001.cameo");
        Assert.Empty(check);

        var res = engine.RunString(src, "hl001.cameo");
        Assert.Equal(-4L, res[0].I);
        Assert.Equal(4L, res[1].I);
        Assert.Equal(-1L, res[2].I);
        Assert.Equal(0L, res[3].I);
        Assert.Equal(-4L, res[4].I);
        Assert.Equal(2L, res[5].I);
    }

    [Fact]
    public void CameoHl002_BitVecStaticTypingAndHermeticRuntime()
    {
        const string good = """
            fn add8(a: Bv<8>, b: Bv<8>) -> Bv<8> {
                return a + b
            }
            let x: Bv<8> = bit.bv(8, 0xFF)
            let y: Bv<8> = bit.bv(8, 1)
            let wrapped: Bv<8> = add8(x, y)
            let s: SInt<8> = bit.sint(8, -16)
            let shifted: SInt<8> = s >>> 2
            let wide: Bv<128> = bit.bv(128, "0x0123456789abcdef0123456789abcdef")
            return wrapped == bit.bv(8, 0), shifted.toInt(), wide.width, isFrozen(x), wide.toHex()
            """;

        using var engine = CameoEngine.CreateHermetic();
        var check = engine.Check(good, "hl002.cameo");
        Assert.Empty(check);

        var res = engine.RunString(good, "hl002.cameo");
        Assert.True(res[0].IsTruthy);
        Assert.Equal(-4L, res[1].I);
        Assert.Equal(128L, res[2].I);
        Assert.True(res[3].IsTruthy);
        Assert.Equal("0x0123456789abcdef0123456789abcdef", res[4].AsString);

        // Compile-time width mismatch rejection
        const string badWidth = """
            let a: Bv<8> = bit.bv(8, 1)
            let b: Bv<16> = bit.bv(16, 1)
            let c = a + b
            """;
        var badWidthDiags = engine.Check(badWidth, "bad_width.cameo");
        Assert.NotEmpty(badWidthDiags);

        // Compile-time signedness mismatch rejection
        const string badSign = """
            let a: Bv<8> = bit.bv(8, 1)
            let b: SInt<8> = bit.sint(8, 1)
            let c = a == b
            """;
        var badSignDiags = engine.Check(badSign, "bad_sign.cameo");
        Assert.NotEmpty(badSignDiags);
    }

    [Fact]
    public void CameoHl003_BitManipulationIntrinsics()
    {
        const string src = """
            let word: Bv<16> = bit.bv(16, 0xABCD)
            let hi: Bv<8> = bit.bits(word, 15, 8)
            let lo: Bv<8> = word.bits(7, 0)
            let rejoined: Bv<16> = bit.concat(hi, lo)
            let ones4: Bv<4> = bit.rep(4, bit.bv(1, 1))
            let z: Bv<16> = bit.zext(bit.bv(8, 0xFF), 16)
            let s: SInt<16> = bit.sext(bit.bv(8, 0xFE), 16)
            let pop = bit.popcnt(word)
            let intSlice = bit.bits(0x1234, 11, 4)
            return rejoined == word, ones4.toInt(), z.toInt(), s.toInt(), pop, intSlice
            """;

        using var engine = CameoEngine.CreateHermetic();
        var check = engine.Check(src, "hl003.cameo");
        Assert.Empty(check);

        var res = engine.RunString(src, "hl003.cameo");
        Assert.True(res[0].IsTruthy);
        Assert.Equal(15L, res[1].I);
        Assert.Equal(255L, res[2].I);
        Assert.Equal(-2L, res[3].I);
        Assert.Equal(10L, res[4].I); // 0xABCD = 1010_1011_1100_1101 -> 10 ones
        Assert.Equal(0x23L, res[5].I);

        // Compile-time out-of-bounds slice rejection
        const string badSlice = """
            let x: Bv<8> = bit.bv(8, 0xFF)
            let y = bit.bits(x, 9, 4)
            """;
        Assert.NotEmpty(engine.Check(badSlice, "bad_slice.cameo"));
    }

    [Fact]
    public void CameoHl004_And_Hl005_AttributesAndCanonicalJsonAst()
    {
        const string src = """
            @formal
            @contract(module = "br_counter", width = 8)
            export fn next_val(cur: Bv<8>, inc: Bv<8>) -> Bv<8> {
                return cur + inc
            }

            @invariant("non_zero")
            let mask: Bv<8> = bit.bv(8, 0x0F)
            """;

        // Verify formatter preserves @attributes cleanly
        string formatted = CameoFormatter.Format(src);
        Assert.Contains("@formal", formatted);
        Assert.Contains("@contract(module = \"br_counter\", width = 8)", formatted);

        // Verify `cameo ast` emits canonical cameo.ast.v1 JSON with attributes, types, and symbols
        string tmp = Path.Combine(Path.GetTempPath(), $"cameo_hl_{Guid.NewGuid():N}.cameo");
        try
        {
            File.WriteAllText(tmp, src);
            var parsed = CameoCommands.Parse(["ast", tmp]);
            Assert.Null(parsed.Error);
            Assert.NotNull(parsed.Command);

            var result = CameoCommands.Execute(parsed.Command!, TextWriter.Null, TextWriter.Null);
            Assert.Equal(0, result.ExitCode);
            Assert.NotNull(result.Text);

            using JsonDocument doc = JsonDocument.Parse(result.Text!);
            var root = doc.RootElement;
            Assert.Equal("cameo.ast.v1", root.GetProperty("schema").GetString());
            Assert.True(root.GetProperty("ok").GetBoolean());

            var body = root.GetProperty("body");
            Assert.True(body.GetArrayLength() >= 2);

            var firstAttrs = body[0].GetProperty("attributes");
            Assert.Equal(2, firstAttrs.GetArrayLength());
            Assert.Equal("formal", firstAttrs[0].GetProperty("name").GetString());
            Assert.Equal("contract", firstAttrs[1].GetProperty("name").GetString());
            Assert.Equal("module", firstAttrs[1].GetProperty("args")[0].GetProperty("name").GetString());

            // Symbols table includes inferred/declared Bv<8>
            string jsonText = result.Text!;
            Assert.Contains("Bv<8>", jsonText);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }
}
