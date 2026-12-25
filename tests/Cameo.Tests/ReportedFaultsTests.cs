using Cameo;
using Xunit;

namespace Cameo.Tests;

/// <summary>Faults that people reported while they worked with the language, each in a small form.</summary>
public sealed class ReportedFaultsTests
{
    private static string Run(string source)
    {
        using var engine = new CameoEngine();
        return engine.RunString(source)[0].AsString;
    }

    private static string Fail(string source)
    {
        using var engine = new CameoEngine();
        return Assert.ThrowsAny<Exception>(() => engine.RunString(source)).ToString();
    }

    [Fact]
    public void A_comma_may_follow_the_last_parameter() => Assert.Equal("3 5", Run("""
        fn plain(a: integer, b: integer,) -> integer { return a + b }
        fn long(
            a: integer,
            b: integer = 4,
        ) -> integer { return a + b }
        return $"{plain(1, 2,)} {long(1)}"
        """));

    [Fact]
    public void Two_commas_may_not() => Assert.Contains("near ','", Fail("fn f(a: integer,,) -> integer { return a }"));

    [Fact]
    public void Variadic_arguments_are_a_list_in_brackets() => Assert.Equal("18 0:5 1:6 2:7 ", Run("""
        fn all(a: string, ...parts: integer) -> string {
            var sum = 0
            var seen = ""
            for p in [...] { sum = sum + p }
            for i, p in [...] { seen = $"{seen}{i}:{p} " }
            return $"{sum} {seen}"
        }
        return all("x", 5, 6, 7)
        """));

    [Fact]
    public void The_name_of_variadic_arguments_points_to_the_brackets() => Assert.Contains("[...]", Fail("""
        fn all(...parts: integer) -> integer {
            var sum = 0
            for p in parts { sum = sum + p }
            return sum
        }
        return all(1)
        """));

    [Theory]
    [InlineData("1234567.891:,.2f", "1,234,567.89")]
    [InlineData("-1234.5:,.1f", "-1,234.5")]
    [InlineData("999.999:,.2f", "1,000.00")]
    [InlineData("12.0:,.0f", "12")]
    [InlineData("12.5:,.0%", "1,250%")]
    [InlineData("1/0:,.2f", "inf")]
    [InlineData("safenum.dec64(\"1234567.895\"):,.2f", "1,234,567.90")]
    public void Decimals_can_have_separators(string hole, string expected) => Assert.Equal(expected, Run($"return $\"{{{hole}}}\""));

    /// <summary>TOML, schemas and templates must work where reflection is not available, as in a native program.</summary>
    [Fact]
    public void No_JSON_in_the_configuration_code_uses_reflection()
    {
        string here = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(here, "src", "Cameo", "Config", "PlainJson.cs"))) here = Path.GetDirectoryName(here)!;
        var files = Directory.GetFiles(Path.Combine(here, "src", "Cameo", "Config"), "*.cs").Concat(Directory.GetFiles(Path.Combine(here, "src", "Cameo", "Templates"), "*.cs"));
        foreach (string f in files.Where(f => Path.GetFileName(f) is "ConfigFormats.cs" or "ConfigSchema.cs" or "TemplateProgram.cs" or "TemplateCache.cs"))
            Assert.DoesNotContain("JsonSerializer.", File.ReadAllText(f));
    }
}
