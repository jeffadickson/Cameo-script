using System.Text.Json.Nodes;
using Xunit;

namespace Cameo.Tests;

public sealed class CompiledConfigTests
{
    private static JsonObject Schema => JsonNode.Parse("""
        {"type":"object","required":["n"],"properties":{
          "n":{"type":"integer","minimum":1,"x-override":true},
          "name":{"type":"string","default":"original"}}}
        """)!.AsObject();

    [Fact]
    public void CompilationCapturesDefaultsAndConstraints()
    {
        var schema = Schema;
        var plan = ConfigSchema.Compile(schema);
        schema["properties"]!["name"]!["default"] = "edited";
        schema["properties"]!["n"]!["minimum"] = 0;
        var zero = ConfigSource.Parse("""{"n":0}""");
        Assert.Throws<ConfigException>(() => plan.Resolve(zero));
        Assert.Contains("edited", ConfigSchema.Compile(schema).Resolve(zero).Json);
        var input = ConfigSource.Parse("""{"n":2}""");
        Assert.Equal("""{"n":2,"name":"original"}""", plan.Resolve(input).Json);
        Assert.False(input.Root.ContainsKey("name"));
        Assert.DoesNotContain("/name", input.Origins.Keys);
    }

    [Fact]
    public void MalformedSchemaFailsAtCompilation()
    {
        var schema = Schema;
        schema["properties"]!["n"]!["minimun"] = 1;
        Assert.Equal("CC010", Assert.Single(Assert.Throws<ConfigException>(
            () => ConfigSchema.Compile(schema)).Issues).Code);
    }
}
