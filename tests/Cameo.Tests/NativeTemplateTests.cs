using System.Text.Json.Nodes;
using Xunit;
using CsCheck;

namespace Cameo.Tests;

public sealed class NativeTemplateTests
{
    private static JsonObject Schema => JsonNode.Parse("""
        {"type":"object","properties":{
          "title":{"type":"string"},"enabled":{"type":"boolean"},"count":{"type":"integer"},
          "samples":{"type":"array","items":{"type":"object","properties":{
            "hz":{"type":"number"},"active":{"type":"boolean"}}}}}}
        """)!.AsObject();

    private static readonly CameoConfig Data = CameoConfig.Resolve(Schema, ConfigSource.Parse("""
        {"title":"<amp>","enabled":true,"count":9007199254740993,
         "samples":[{"hz":1250,"active":true},{"hz":0.125,"active":false}]}
        """));

    private static string Render(string text, bool html = false) =>
        CameoTemplate.Render(CameoTemplate.Check(text, Schema), Data, html);

    [Fact]
    public void FormatAndBranchAcrossLoopPartials()
    {
        const string text = "{for s in samples}{if s.active}{include \"rate\"}{else if enabled}{s.hz:.2%}{else}off{end};{end}";
        string compiled = CameoTemplate.Check(text, Schema, new Dictionary<string,string> { ["rate"] = "{s.hz:.2si}Hz" });
        Assert.Equal("1.25 kHz;12.50%;", CameoTemplate.Render(compiled, Data));
        Assert.Equal("9,007,199,254,740,993", Render("{count:,}"));
        Assert.Equal("1250.000 1.25e+03;0.125 1.25e-01;", Render("{for s in samples}{s.hz:.3f} {s.hz:.2e};{end}"));
        Assert.Equal("yes", Render("{if !enabled}no{else}yes{end}"));
        Assert.Equal("&lt;amp&gt;", Render("{title}", true));
    }

    [Fact]
    public void LiteralBracesAndExplicitLegacyMode()
    {
        Assert.Equal("{title} <amp> {% unknown %}", Render("#!cameo\r\n{{title}} {title} {{% unknown %}}"));
        Assert.Equal("<AMP>", Render("#!liquid\n{{ title | upcase }}"));
        Assert.Equal("<amp>", Render("{{ title }}"));
        Assert.Equal("a\n<amp>\n", Render("a\n{title}\n"));
    }

    [Theory]
    [InlineData("{end}")]
    [InlineData("{if enabled}")]
    [InlineData("{if enabled}{else}{else}{end}")]
    [InlineData("{for i in count}{end}")]
    [InlineData("{for i in samples}{end}{i.hz}")]
    [InlineData("{for i in samples}{i.hz:,}{end}")]
    [InlineData("{if count}{end}")]
    [InlineData("{title:.1f}")]
    [InlineData("{count:.f}")]
    [InlineData("{count + 1}")]
    [InlineData("{title")]
    [InlineData("}")]
    [InlineData("{include \"../x\"}")]
    public void RejectsInvalidForms(string text) =>
        Assert.Throws<ConfigException>(() => CameoTemplate.Check(text, Schema));

    [Theory]
    [InlineData("{samples}", "Select a scalar field or iterate over 'samples'")]
    [InlineData("{for item in samples}{item}{end}", "Select a scalar field or iterate over 'item'")]
    [InlineData("{count:.f}", "Invalid numeric format '.f'")]
    [InlineData("{title:.1f}", "Format '.1f' does not apply to string")]
    [InlineData("{:.3f}", "Expected a field path, got ''")]
    public void InvalidFieldsOfferSpecificGuidance(string text, string message)
    {
        var failure = Assert.Throws<ConfigException>(() => CameoTemplate.Check(text, Schema));
        Assert.Equal(message, Assert.Single(failure.Issues).Message);
    }

    [Fact]
    public void ErrorsPointIntoTheOriginalPartial()
    {
        var parts = new Dictionary<string,string> { ["caption"] = "{if !enabled}\n  {missing}\n{end}" };
        var ex = Assert.Throws<ConfigException>(() => CameoTemplate.Check("{include \"caption\"}", Schema, parts));
        var issue = Assert.Single(ex.Issues);
        Assert.Equal(("caption", 2, 3), (issue.File, issue.Line, issue.Column));
        parts["caption"] = "{include \"caption\"}";
        Assert.Throws<ConfigException>(() => CameoTemplate.Check("{include \"caption\"}", Schema, parts));
    }

    [Fact]
    public void SeededTruncatedBlocksFail()
    {
        Gen.Int[1, 24].Sample(n =>
        {
            var start = string.Concat(Enumerable.Repeat("{if enabled}", n));
            var end = string.Concat(Enumerable.Repeat("{end}", n - 1));
            Assert.Throws<ConfigException>(() => CameoTemplate.Check(start + "{title}" + end, Schema));
        }, iter: 64, threads: 1, seed: Properties.Prop.Seeds.CsCheckSeed);
    }
}
