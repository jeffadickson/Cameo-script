using System.Text;
using Cameo.Runtime;
using Cameo.Runtime.Vm;
using Xunit;

namespace Cameo.Tests;

/// <summary>Boundary and differential checks for CAMEO-TEXT-001.</summary>
public sealed class TextValueTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TextAndBinaryRoundTrip(bool check)
    {
        using var engine = new CameoEngine(new CameoRuntimeOptions { TypeCheck = check });
        var results = engine.RunString("""
            let raw = string.char(0, 255)
            let b: bytes = bytes.new(raw)
            let u: utf8 = utf8.new("Hello 🌍")
            let r: rune = rune.new(127757)
            return b.tostring() == raw, b.byteLength(), u.byteLength(), u.runeLength(),
                u.utf16Length(), r.codepoint(), r.tostring(), u == bytes.new("Hello 🌍").decode(),
                r == rune.new(127757), b == bytes.new(raw), utf8.new("").runeLength(),
                utf8.new("e" .. utf8.char(769)).runeLength()
            """);
        Assert.True(results[0].IsTruthy);
        Assert.Equal(new long[] { 2, 10, 7, 8, 127757 }, results[1..6].Select(v => v.I));
        Assert.Equal("🌍", results[6].ToText());
        Assert.All(results[7..10], v => Assert.True(v.IsTruthy));
        Assert.Equal(0, results[10].I);
        Assert.Equal(2, results[11].I);
    }

    [Theory]
    [InlineData("128")]
    [InlineData("192, 128")]
    [InlineData("237, 160, 128")]
    [InlineData("240, 159, 140")]
    [InlineData("244, 144, 128, 128")]
    [InlineData("226, 65, 128")]
    public void StrictDecodersRejectMalformedInput(string octets)
    {
        using var engine = new CameoEngine();
        foreach (var expression in new[] { "utf8.new(s)", "bytes.new(s).decode()", "s.runeLength()", "s.utf16Length()" })
        {
            var result = engine.TryRunString($"let s = string.char(65, {octets})\nreturn {expression}");
            Assert.Contains("invalid UTF-8 at byte 2", Assert.IsType<RuntimeFailed>(result.Value).Message);
        }
        Assert.Equal(1, engine.RunString("return utf8.new(\"x\").runeLength()")[0].I);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(55296)]
    [InlineData(57343)]
    [InlineData(1114112)]
    [InlineData(4294967296)]
    public void RejectNonScalars(long value)
    {
        using var engine = new CameoEngine();
        Assert.Contains("invalid Unicode scalar",
            Assert.IsType<RuntimeFailed>(engine.TryRunString($"return rune.new({value})").Value).Message);
    }

    [Fact]
    public void ScalarBoundariesAndExactEquality()
    {
        using var engine = new CameoEngine();
        var values = engine.RunString("""
            return rune.new(0).codepoint(), rune.new(1114111).codepoint(),
                utf8.new(utf8.char(65535)).utf16Length(), utf8.new(utf8.char(65536)).utf16Length(),
                utf8.new("é") == utf8.new("e" .. utf8.char(769)),
                bytes.new("a") == bytes.new("b"), rune.new(65) == rune.new(66)
            """);
        Assert.Equal(new long[] { 0, 1114111, 1, 2 }, values[..4].Select(v => v.I));
        Assert.All(values[4..], v => Assert.False(v.IsTruthy));
    }

    [Fact]
    public void WorkerTransferRebindsMethodsAndPreservesData()
    {
        using var source = new CameoEngine();
        using var target = new CameoEngine();
        const string script = "return bytes.new(string.char(255)), utf8.new(\"🌍\"), rune.new(127757)";
        var originals = source.RunString(script);
        var expected = target.RunString(script);
        var transfer = new ValueTransfer(source.State, target.State);
        for (int i = 0; i < originals.Length; i++)
        {
            Assert.True(transfer.TryCopy(originals[i], out var copy, out var error), error);
            Assert.Same(Assert.IsAssignableFrom<IUserdata>(expected[i].O).Metatable,
                Assert.IsAssignableFrom<IUserdata>(copy.O).Metatable);
            Assert.Equal(expected[i].ToString(), copy.ToString());
        }
    }

    [Theory]
    [InlineData("utf8.new(42)")]
    [InlineData("bytes.new(false)")]
    [InlineData("rune.codepoint(bytes.new(\"x\"))")]
    public void UncheckedCallsRejectWrongArguments(string call)
    {
        using var engine = new CameoEngine(new CameoRuntimeOptions { TypeCheck = false });
        Assert.IsType<RuntimeFailed>(engine.TryRunString("return " + call).Value);
    }

    [Fact]
    public void BinaryDoesNotImplicitlyBecomeText()
    {
        using var engine = new CameoEngine();
        Assert.IsType<CompileFailed>(engine.TryRunString("let u: utf8 = bytes.new(\"a\")").Value);
    }

    [Fact]
    public void CompareArbitraryBytesAgainstStrictDotNetDecoder()
    {
        using var engine = new CameoEngine();
        var random = new Random(12142026);
        var strict = new UTF8Encoding(false, true);
        for (int i = 0; i < 128; i++)
        {
            var data = new byte[random.Next(1, 10)];
            random.NextBytes(data);
            if (i % 2 == 0) data = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(data));
            var result = engine.TryRunString($"let u = utf8.new(string.char({string.Join(", ", data)}))\nreturn u.runeLength(), u.utf16Length(), u.byteLength()");
            string decoded;
            try { decoded = strict.GetString(data); }
            catch (DecoderFallbackException) { Assert.IsType<RuntimeFailed>(result.Value); continue; }
            var values = Assert.IsType<RunCompleted>(result.Value).Values;
            Assert.Equal(decoded.EnumerateRunes().Count(), values[0].I);
            Assert.Equal(decoded.Length, values[1].I);
            Assert.Equal(data.Length, values[2].I);
        }
    }
}
