using System.Globalization;
using CsCheck;
using Cameo.Runtime.Vm;
using Xunit;

namespace Cameo.Tests;

public class PresentationTests
{
    [Fact]
    public void TripleStringsPreserveIndentAndRawEscapesUntilDedented()
    {
        using var engine = new CameoEngine();
        var values = engine.RunString(""""
            let title = "Scope"
            let html = $"""
                <section>
                    <h2>{title}</h2>
                    {{raw}}\n {0.5:.0%}
                </section>
                """
            return html, html.dedent(), "\ta\n b".dedent()
            """");
        Assert.StartsWith("    <section>", values[0].ToText());
        Assert.Equal("<section>\n    <h2>Scope</h2>\n    {raw}\\n 50%\n</section>\n", values[1].ToText());
        Assert.Equal("\ta\n b", values[2].ToText());
    }

    [Fact]
    public void EngineeringFormatsAreInvariantAndPreserveIntegerDigits()
    {
        var saved = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            using var engine = new CameoEngine();
            var values = engine.RunString("""
                let v = 3.125
                let n = 9007199254740993
                return $"{v:.3f} V {1.25e6:.4e} Hz {0.125:.2%} {n:,}",
                    $"{-0.000002:.2si}A {999.999:.2eng} {0:.0eng} {v:7.2f}",
                    string.formatNumber(".1si", 1200), $"{'a:b'}"
                """);
            Assert.Equal("3.125 V 1.2500e+06 Hz 12.50% 9,007,199,254,740,993", values[0].ToText());
            Assert.Equal("-2.00 µA 1.00e+03 0e+00    3.12", values[1].ToText());
            Assert.Equal("1.2 k", values[2].ToText());
            Assert.Equal("a:b", values[3].ToText());
        }
        finally { CultureInfo.CurrentCulture = saved; }
    }

    [Theory]
    [InlineData("255:X", "FF")]
    [InlineData("255:04x", "00ff")]
    [InlineData("5:08b", "00000101")]
    [InlineData("5:016b", "0000000000000101")]
    [InlineData("7:02d", "07")]
    [InlineData("7:3d", "  7")]
    [InlineData("-7:03d", "-07")]
    [InlineData("-255:x", "-ff")]
    [InlineData("1234:02d", "1234")]
    [InlineData("3.14159:06.2f", "003.14")]
    [InlineData("-3.14159:06.2f", "-03.14")]
    [InlineData("3.14159:6.2f", "  3.14")]
    [InlineData("math.mininteger:x", "-8000000000000000")]
    public void WholeNumbersHaveDigitsAndZeros(string hole, string expected)
    {
        using var engine = new CameoEngine();
        Assert.Equal(expected, engine.RunString("return $\"{" + hole + "}\"")[0].ToText());
    }

    [Fact]
    public void AWholeNumberFormatRefusesAFraction()
    {
        using var engine = new CameoEngine();
        Assert.ThrowsAny<Exception>(() => engine.RunString("return $\"{1.5:02d}\""));
    }

    [Theory]
    [InlineData("3:+d", "+3")]
    [InlineData("-2:+d", "-2")]
    [InlineData("0:+d", "+0")]
    [InlineData("2.5:+.1f", "+2.5")]
    [InlineData("-1234.5:+,.2f", "-1,234.50")]
    [InlineData("1234.5:+,.2f", "+1,234.50")]
    [InlineData("7:+4d", "  +7")]
    [InlineData("7:+04d", "+007")]
    public void A_leading_plus_shows_every_sign(string hole, string expected)
    {
        using var engine = new CameoEngine();
        Assert.Equal(expected, engine.RunString("return $\"{" + hole + "}\"")[0].ToText());
    }

    [Fact]
    public void GroupingAndMalformedSuffixesAgreeWithIndependentInputs()
    {
        using var engine = new CameoEngine();
        CsCheck.Gen.Long[-100000000000L, 100000000000L].Sample(n =>
        {
            var source = "return $\"{" + n.ToString(CultureInfo.InvariantCulture) + ":,}\"";
            Assert.Equal(n.ToString("N0", CultureInfo.InvariantCulture), engine.RunString(source)[0].ToText());
            string malformed = "return $\"{1:.000" + Math.Abs(n).ToString(CultureInfo.InvariantCulture) + "f}\"";
            Assert.IsType<CompileFailed>(engine.TryRunString(malformed).Value);
            return true;
        }, iter: 60, threads: 1, seed: Properties.Prop.Seeds.CsCheckSeed);
    }

    [Theory]
    [InlineData("1:100.2f")]
    [InlineData("1:.100e")]
    [InlineData("1:.3Z")]
    [InlineData("'bad':.2f")]
    public void InvalidPresentationsFailChecking(string expression)
    {
        using var engine = new CameoEngine();
        Assert.IsType<CompileFailed>(engine.TryRunString("return $\"{" + expression + "}\"").Value);
    }
}
