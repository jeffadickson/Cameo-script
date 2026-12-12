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
