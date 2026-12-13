using Cameo.Templates;
using System.Text.Json.Nodes;
using Xunit;

namespace Cameo.Tests;

public sealed class TemplateEngineTests
{
    [Fact]
    public void BlocksHaveIndependentSourceMaps()
    {
        var tree = TemplateSyntax.Parse("{if ok}\n{for x in xs}{x}{end}{else if ready}yes{else}no{end}");
        Assert.Equal(2, tree[0].Alternatives.Length);
        Assert.Equal(2, tree[0].Body[1].Body[0].Token.Line);
        foreach (string invalid in new[] { "{end}", "{else}", "{if ok}{else}{else}{end}", "{for x in xs}{else}{end}", "{if x}{end y}" })
            Assert.Throws<ConfigException>(() => TemplateSyntax.Parse(invalid));
        var issue = Assert.Throws<ConfigException>(() => TemplateSyntax.Parse("a\n  {if ready}", "bad")).Issues.Single();
        Assert.Equal(("bad", 2, 3), (issue.File, issue.Line, issue.Column));
    }

    [Fact]
    public void ScannerKeepsQuotedDelimitersAndSourceLocations()
    {
        var tokens = TemplateSyntax.Scan("#!cameo\r\n{{x}}\n{if ok}{f(\"}\", {x = 1})}{end}", "x");
        Assert.Equal("{x}\n", tokens[0].Text);
        Assert.Equal(new TemplateToken("if", "ok", "x", 3, 1), tokens[1]);
        Assert.Equal("f(\"}\", {x = 1})", tokens[2].Text);
        foreach (string invalid in new[] { "{", "}", "{}", "{'x}", "{a\nb}", new string('a', 1048577) })
            Assert.Throws<ConfigException>(() => TemplateSyntax.Scan(invalid));
    }
}
