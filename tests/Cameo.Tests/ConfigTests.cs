using System.Text.Json.Nodes;
using Xunit;

namespace Cameo.Tests;

public sealed class ConfigTests
{
    // Shared acquisition schema.
    private static JsonObject Schema => JsonNode.Parse("""
        {"type":"object","properties":{"samples":{"type":"integer","minimum":1},"hz":{"type":"integer","minimum":1}},"required":["samples","hz"]}
        """)!.AsObject();

    [Fact]
    public void KeysAndDuplicatesHavePreciseLocations()
    {
        var d = Assert.Throws<ConfigException>(() => ConfigSource.Parse("{\"a\":[{\"x\":1,\n\"x\":2}]}"));
        Assert.Equal("/a/0/x", d.Issues.Single().Path);
        Assert.Equal(2, d.Issues.Single().Line);
        var data = ConfigSource.Parse("""{"samples":0,"hz":null,"sampels":42,"typo":false}""");
        Assert.Equal(2, data.CheckKeys(Schema).Count);
        Assert.True(data.Root.ContainsKey("hz"));
        Assert.Null(data.Root["hz"]);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{")]
    [InlineData("{} {}")]
    [InlineData("{\"samples\":")]
    public void InvalidInputsFail(string text) => Assert.Throws<ConfigException>(() => ConfigSource.Parse(text));
}
