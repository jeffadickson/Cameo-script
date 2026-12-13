using Cameo.Templates;
using System.Text.Json.Nodes;
using Xunit;

namespace Cameo.Tests;

public sealed class TemplateEngineTests
{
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
