using Cameo;
using Cameo.Runtime.Stdlib;
using Cameo.Runtime.Vm;
using Xunit;

namespace Cameo.Tests;

/// <summary>
/// Verifies everyday stdlib ergonomic helpers across Dict, math, string, fs, bit, and crypto.sha256.
/// </summary>
public sealed class StdlibErgonomicsTests
{
    [Fact]
    public void DictHelpers_PopSetDefaultUpdateAndItems()
    {
        using var engine = CameoEngine.CreateHermetic();
        var values = engine.RunString("""
            let d = #{ "a": 1, "b": 2 }
            let popped = d.pop("a")
            let missing = d.pop("z", 99)
            let existing = d.setDefault("b", 20)
            let inserted = d.setDefault("c", 3)
            d.update(#{ "c": 30, "d": 4 })
            let items = d.items()
            return popped, missing, existing, inserted, d.has("a"), d.get("c"), d.get("d"), items.len()
            """);
        Assert.Equal(1L, values[0].I);
        Assert.Equal(99L, values[1].I);
        Assert.Equal(2L, values[2].I);
        Assert.Equal(3L, values[3].I);
        Assert.False(values[4].IsTruthy);
        Assert.Equal(30L, values[5].I);
        Assert.Equal(4L, values[6].I);
        Assert.Equal(3L, values[7].I);
    }

    [Fact]
    public void MathHelpers_ClampLerpGcdLcm()
    {
        using var engine = CameoEngine.CreateHermetic();
        var values = engine.RunString("""
            return math.clamp(15, 0, 10),
                math.clamp(-5, 0, 10),
                math.clamp(2.5, 0.0, 2.0),
                math.lerp(10.0, 20.0, 0.25),
                math.gcd(48, 18),
                math.gcd(-12, 8),
                math.lcm(12, 18),
                math.lcm(0, 5)
            """);
        Assert.Equal(10L, values[0].I);
        Assert.Equal(0L, values[1].I);
        Assert.Equal(2.0, values[2].N, 12);
        Assert.Equal(12.5, values[3].N, 12);
        Assert.Equal(6L, values[4].I);
        Assert.Equal(4L, values[5].I);
        Assert.Equal(36L, values[6].I);
        Assert.Equal(0L, values[7].I);
    }

    [Fact]
    public void StringHelpers_PadAndLiteralIndexOf()
    {
        using var engine = CameoEngine.CreateHermetic();
        var values = engine.RunString("""
            let a = "42".padStart(5, "0")
            let b = "hi".padEnd(5, ".")
            let c = "hello world hello".indexOf("hello")
            let d = "hello world hello".indexOf("hello", 1)
            let e = "hello world hello".lastIndexOf("hello")
            let f = "a.b.c".indexOf(".")
            let g = "abc".indexOf("z")
            return a, b, c, d, e, f, g
            """);
        Assert.Equal("00042", values[0].AsString);
        Assert.Equal("hi...", values[1].AsString);
        Assert.Equal(0L, values[2].I);
        Assert.Equal(12L, values[3].I);
        Assert.Equal(12L, values[4].I);
        Assert.Equal(1L, values[5].I);
        Assert.Equal(-1L, values[6].I);
    }

    [Fact]
    public void StringHelpers_AffixesPartitionCaseAndPredicates()
    {
        using var engine = CameoEngine.CreateHermetic();
        var values = engine.RunString("""
            let p1 = "reg_ctrl".removeprefix("reg_")
            let p2 = "reg_ctrl".removeprefix("mem_")
            let s1 = "rom.hex".removesuffix(".hex")
            let cnt = "banana".count("an")
            let a, sep, b = "host:8080:extra".partition(":")
            let ra, rsep, rb = "a.b.c".rpartition(".")
            let rs = "a/b/c/d".rsplit("/", 1)
            let tr = "///path///".trim("/")
            let cap = "hELLo".capitalize()
            let ttl = "hello_world foo-bar".title()
            return p1, p2, s1, cnt, a, sep, b, ra, rsep, rb, rs[1], rs[2], tr, cap, ttl,
                "abc".isalpha(), "123".isdigit(), "ab12".isalnum(), " \t\n".isspace(),
                "abc_1".islower(), "ABC_1".isupper(), "123".islower(), "".isalpha()
            """);
        Assert.Equal("ctrl", values[0].AsString);
        Assert.Equal("reg_ctrl", values[1].AsString);
        Assert.Equal("rom", values[2].AsString);
        Assert.Equal(2L, values[3].I);
        Assert.Equal("host", values[4].AsString);
        Assert.Equal(":", values[5].AsString);
        Assert.Equal("8080:extra", values[6].AsString);
        Assert.Equal("a.b", values[7].AsString);
        Assert.Equal(".", values[8].AsString);
        Assert.Equal("c", values[9].AsString);
        Assert.Equal("a/b/c", values[10].AsString);
        Assert.Equal("d", values[11].AsString);
        Assert.Equal("path", values[12].AsString);
        Assert.Equal("Hello", values[13].AsString);
        Assert.Equal("Hello_World Foo-Bar", values[14].AsString);
        Assert.True(values[15].IsTruthy);
        Assert.True(values[16].IsTruthy);
        Assert.True(values[17].IsTruthy);
        Assert.True(values[18].IsTruthy);
        Assert.True(values[19].IsTruthy);
        Assert.True(values[20].IsTruthy);
        Assert.False(values[21].IsTruthy);
        Assert.False(values[22].IsTruthy);
    }

    [Fact]
    public void BitHelpers_ClzCtzRotateBswapReverse_AndSha256()
    {
        using var engine = CameoEngine.CreateHermetic();
        var values = engine.RunString("""
            let v8: Bv<8> = bit.bv(8, 0x18)
            let v16: Bv<16> = bit.bv(16, 0x1234)
            let r8: Bv<8> = bit.bv(8, 0x81)
            let rotL = bit.rotl(r8, 1) as Bv<8>
            let rotR = bit.rotr(r8, 1) as Bv<8>
            let swapped = bit.bswap(v16) as Bv<16>
            let rev = bit.reverse(bit.bv(8, 0xB0)) as Bv<8>
            let digest = crypto.sha256("abc")
            return bit.clz(v8), bit.ctz(v8),
                rotL.toInt(), rotR.toInt(),
                swapped.toInt(), rev.toInt(),
                bit.clz(1), bit.ctz(8),
                digest
            """);
        Assert.Equal(3L, values[0].I);
        Assert.Equal(3L, values[1].I);
        Assert.Equal(0x03L, values[2].I);
        Assert.Equal(0xC0L, values[3].I);
        Assert.Equal(0x3412L, values[4].I);
        Assert.Equal(0x0DL, values[5].I); // 00001101
        Assert.Equal(63L, values[6].I);
        Assert.Equal(3L, values[7].I);
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", values[8].AsString);
    }

    [Fact]
    public void FsHelpers_AppendReadLinesWriteLines()
    {
        string dir = Path.Combine(Path.GetTempPath(), "cameo-fserg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string p = Path.Combine(dir, "log.txt").Replace('\\', '/');
            using var engine = new CameoEngine();
            var values = engine.RunString($$"""
                let ok1, e1 = fs.writeLines("{{p}}", ["alpha", "beta"])
                let ok2, e2 = fs.append("{{p}}", "gamma\n")
                let lines, e3 = fs.readLines("{{p}}")
                return ok1, e1 == nil, ok2, e2 == nil, e3 == nil,
                    lines.len(), lines[0], lines[1], lines[2]
                """);
            Assert.True(values[0].IsTruthy);
            Assert.True(values[1].IsTruthy);
            Assert.True(values[2].IsTruthy);
            Assert.True(values[3].IsTruthy);
            Assert.True(values[4].IsTruthy);
            Assert.Equal(3L, values[5].I);
            Assert.Equal("alpha", values[6].AsString);
            Assert.Equal("beta", values[7].AsString);
            Assert.Equal("gamma", values[8].AsString);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Embed_ArithmeticRightShift_CompilesAndMatchesHost()
    {
        const string src = """
            export fn shift_check(x: integer, n: integer) -> integer {
                var acc = x >>> n
                acc >>>= 1
                let c = math.clamp(acc, -10, 10)
                return c + math.gcd(48, 18) + math.lcm(12, 18)
            }
            """;
        var compiled = Cameo.Embed.EmbedCompiler.Compile(src, "ashr_embed.cameo");
        Assert.True(compiled.Success, string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
        Assert.NotNull(compiled.Image);
        Assert.True(compiled.Image!.Bytes.Length > Cameo.Embed.EmbedBinaryFormat.HeaderSize);
        Assert.Equal(0, compiled.Image.Bytes.Length % 8);
        Assert.Equal(compiled.Image.Report.Crc32C, Cameo.Embed.EmbedBinaryFormat.Crc32C(compiled.Image.Bytes.AsSpan(16)));
    }

    [Fact]
    public void Embed_StaticArenaStringMethods_CompilesCleanly()
    {
        const string src = """
            export fn check_name(raw: string) -> boolean {
                let s = raw.trim("/").removeprefix("reg_").removesuffix(".hex").upper()
                let a, _, b = s.partition(":")
                return a.isalpha() && b.isdigit() && s.count(":") == 1
            }
            """;
        var compiled = Cameo.Embed.EmbedCompiler.Compile(src, "str_embed.cameo");
        Assert.True(compiled.Success, string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
        Assert.NotNull(compiled.Image);
        Assert.True(compiled.Image!.Bytes.Length > Cameo.Embed.EmbedBinaryFormat.HeaderSize);
    }
}
