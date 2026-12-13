using System.Text.Json.Nodes;
using Xunit;
using CsCheck;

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
    public void UnitsAndConstraintsSurviveFailuresAndRepeatedUse()
    {
        var schema = JsonNode.Parse("""
            {"type":"object","properties":{"rates":{"type":"array",
            "items":{"type":"integer","x-unit":"Hz","minimum":1}}}}
            """)!.AsObject();
        var plan = ConfigSchema.Compile(schema);
        foreach (var text in new[] { "1 V", "1.5 Hz", "0 Hz", "unknown" })
        {
            var bad = ConfigSource.Parse("{\"rates\":[1,\"" + text + "\"]}", "bad.json");
            var expected = Assert.Throws<ConfigException>(() => CameoConfig.Resolve(schema, bad));
            var actual = Assert.Throws<ConfigException>(() => plan.Resolve(bad));
            Assert.Equal(expected.Issues, actual.Issues);
            Assert.Contains(actual.Issues, x => x.Path == "/rates/1");
            var valid = ConfigSource.Parse("""{"rates":["2 kHz",1]}""");
            Assert.Equal("""{"rates":[2000,1]}""", plan.Resolve(valid).Json);
            Assert.Equal("2 kHz", (string?)valid.Root["rates"]![0]);
        }
    }

    [Fact]
    public async Task ConcurrentFirstUseSeparatesConversionsOriginsAndErrors()
    {
        var schema = Schema;
        schema["properties"]!["n"]!["x-unit"] = "Hz";
        var plan = ConfigSchema.Compile(schema);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workers = Enumerable.Range(1, 8).Select(async worker =>
        {
            await start.Task;
            for (int i = 0; i < 20; i++)
            {
                string file = $"input-{worker}-{i}.json";
                string unit = i % 3 == 0 ? "V" : "kHz";
                int n = i % 3 == 1 ? 0 : worker;
                var input = ConfigSource.Parse($"{{\"n\":\"{n} {unit}\"}}", file);
                if (i % 3 != 2)
                {
                    var error = Assert.Throws<ConfigException>(() => plan.Resolve(input));
                    Assert.Contains(error.Issues, x => x.File == file && x.Path == "/n" &&
                        x.Code == (unit == "V" ? "CC040" : "CC013"));
                    continue;
                }
                var result = plan.Resolve(input);
                Assert.Equal(worker * 1000, (int)JsonNode.Parse(result.Json)!["n"]!);
                Assert.Equal(file, Assert.Single(result.Explain("/n")).File);
            }
        }).ToArray();
        start.SetResult();
        await Task.WhenAll(workers);
    }

    [Fact]
    public void CompiledPoliciesCannotSupplyDefaultsOrChangeOverrideHistory()
    {
        var schema = Schema;
        var plan = ConfigSchema.Compile(schema);
        var rules = Schema;
        rules["properties"]!["n"]!["maximum"] = 4;
        rules["properties"]!["audit"] = JsonNode.Parse("""{"type":"boolean","default":true}""");
        var policy = ConfigSchema.Compile(rules);
        var baseline = ConfigSource.Parse("""{"n":2}""", "base.json");
        var change = ConfigSource.Parse("""{"n":4}""", "override.json");
        ConfigLayer[] layers = [new(change, true), new(baseline)];
        var expected = CameoConfig.Compose(schema, layers, [rules]);
        var actual = plan.Compose(layers, [policy]);
        Assert.Equal(expected.Json, actual.Json);
        Assert.DoesNotContain("audit", actual.Json);
        Assert.Equal(expected.Explain("/n").ToArray(), actual.Explain("/n").ToArray());
        Assert.Equal("override", actual.Explain("/n").Last().Kind);

        var conflict = Assert.Throws<ConfigException>(() => plan.Compose([new(baseline), new(change)]));
        Assert.Equal("CC030", Assert.Single(conflict.Issues).Code);
        var illegal = ConfigSource.Parse("""{"name":"changed"}""");
        Assert.Equal("CC031", Assert.Single(Assert.Throws<ConfigException>(() =>
            plan.Compose([new(baseline), new(illegal, true)])).Issues).Code);
        var over = ConfigSource.Parse("""{"n":5}""", "over.json");
        var error = Assert.Throws<ConfigException>(() => plan.Compose([new(baseline), new(over, true)], [policy]));
        Assert.Contains(error.Issues, x => x.File == "over.json" && x.Path == "/n");
        Assert.Equal(expected.Json, plan.Compose(layers, [policy]).Json);
    }

    [Fact]
    public void TemplateUsesCapturedContractAndRejectsIncompatibleSnapshots()
    {
        var schema = Schema;
        var plan = ConfigSchema.Compile(schema);
        schema["properties"]!["n"]!["minimum"] = 0;
        schema["properties"]!["name"]!["default"] = "changed";
        var view = plan.CompileTemplate("{name}={n + 1}", "summary.cameot");
        var other = CameoConfig.Resolve(schema, ConfigSource.Parse("""{"n":0}"""));
        Assert.Throws<ConfigException>(() => view.Render(other));
        Assert.Equal("original=3", view.Render(plan.Resolve(ConfigSource.Parse("""{"n":2}"""))));
        Assert.Equal("original=6", view.Render(plan.Resolve(ConfigSource.Parse("""{"n":5}"""))));
        Assert.Throws<ConfigException>(() => plan.CompileTemplate("{missing}"));
    }

    [Fact]
    public void SeededDocumentsMatchOneShotResultsAndDiagnostics()
    {
        var schema = Schema;
        schema["properties"]!["n"]!["x-unit"] = "Hz";
        schema["properties"]!["duration"] = JsonNode.Parse("""
            {"type":"number","x-derived":{"op":"/","left":"n","right":"n"}}
            """);
        var plan = ConfigSchema.Compile(schema);
        Gen.Int[1, 65535].Sample(bits =>
        {
            string text = (bits % 8) switch
            {
                0 => "{}",
                1 => "{\"n\":\"" + bits + " V\"}",
                2 => "{\"n\":0}",
                3 => "{\"n\":1,\"duration\":1}",
                4 => "{\"n\":1,\"extra~/" + bits + "\":true}",
                5 => "{\"n\":null}",
                _ => "{\"n\":\"" + bits + " kHz\"}"
            };
            var input = ConfigSource.Parse(text, "seed.json");
            CameoConfig expected;
            try { expected = CameoConfig.Resolve(schema, input); }
            catch (ConfigException error)
            {
                var actual = Assert.Throws<ConfigException>(() => plan.Resolve(input));
                Assert.Equal(error.Issues, actual.Issues);
                Assert.Equal(text, input.Root.ToJsonString());
                return;
            }
            var result = plan.Resolve(input);
            Assert.Equal(expected.Json, result.Json);
            Assert.Equal(bits * 1000, (int)JsonNode.Parse(result.Json)!["n"]!);
            Assert.Equal(expected.Explain("/duration").ToArray(), result.Explain("/duration").ToArray());
            Assert.Equal(text, input.Root.ToJsonString());
        }, iter: 256, threads: 1, seed: Properties.Prop.Seeds.CsCheckSeed);
    }

    [Fact]
    public void PrimitiveArrayVerdictsMatchFullSchemaValidation()
    {
        var schema = JsonNode.Parse("""
            {"type":"object","required":["labels"],"properties":{
              "labels":{"type":"array","items":{"type":"string"},"minItems":1,"maxItems":2,"uniqueItems":true},
              "flags":{"type":"array","items":{"type":"boolean"}},
              "holes":{"type":"array","items":{"type":"null"}},
              "codes":{"type":"array","items":{"type":"string","minLength":3}},
              "records":{"type":"array","items":{"type":"object","properties":{"value":{"type":"integer","default":1}}}}
            }}
            """)!.AsObject();
        var plan = ConfigSchema.Compile(schema);
        void Compare(string text)
        {
            var input = ConfigSource.Parse(text, "arrays.json");
            CameoConfig expected;
            try { expected = CameoConfig.Resolve(schema, input); }
            catch (ConfigException error)
            {
                Assert.Equal(error.Issues, Assert.Throws<ConfigException>(() => plan.Resolve(input)).Issues);
                return;
            }
            Assert.Equal(expected.Json, plan.Resolve(input).Json);
        }

        foreach (var invalid in new[] { "{}", """{"labels":false}""", """{"labels":[]}""",
            """{"labels":["a","a"]}""", """{"labels":["a","b","c"]}""",
            """{"labels":["a"],"codes":["ab"]}""", """{"labels":["a"],"holes":[false]}""",
            """{"labels":["a"],"flags":[null]}""", """{"labels":["a"],"records":[{"x":1}]}""" })
        {
            Assert.Throws<ConfigException>(() => plan.Resolve(ConfigSource.Parse(invalid)));
            Compare(invalid);
        }
        string[] values = ["null", "true", "false", "17", "\"α\"", "\"\"", "[]", "{}", "\"\\u0061\""];
        Gen.Int[0, 65535].Sample(bits =>
        {
            string label = values[bits % values.Length];
            string flag = values[(bits / values.Length) % values.Length];
            Compare("{\"labels\":[\"a\"," + label + "],\"flags\":[true,false," + flag + "]}");
        }, iter: 256, threads: 1, seed: Properties.Prop.Seeds.CsCheckSeed);

        var valid = ConfigSource.Parse("""{"labels":["a"],"flags":[true,false],"holes":[null],"records":[{}]}""");
        Assert.Equal("""{"flags":[true,false],"holes":[null],"labels":["a"],"records":[{"value":1}]}""",
            plan.Resolve(valid).Json);
    }

    [Theory]
    [InlineData("string", "\"value\"", "42")]
    [InlineData("boolean", "false", "\"true\"")]
    [InlineData("null", "null", "false")]
    public void PrimitiveArraysRejectWrongTypesAndStayBelowTheFullEvaluator(string type, string good, string bad)
    {
        // Cover an entirely wrong array even when no later property can
        // trigger a fallback. A constrained string must never be specialized.
        var schema = JsonNode.Parse("""
            {"type":"object","properties":{"values":{"type":"array","items":{"type":"string"}}}}
            """)!.AsObject();
        schema["properties"]!["values"]!["items"]!["type"] = type;
        var single = ConfigSchema.Compile(schema);
        var invalid = ConfigSource.Parse("{\"values\":[" + bad + "]}");
        Assert.Throws<ConfigException>(() => single.Resolve(invalid));

        // Missing optional arrays must not force the full per-element path.
        // Measure the same parsed input on the same thread after warm-up.
        schema["properties"]!["optional"] = schema["properties"]!["values"]!.DeepClone();
        var plan = ConfigSchema.Compile(schema);
        var source = ConfigSource.Parse("{\"values\":[" + string.Join(",", Enumerable.Repeat(good, 512)) + "]}");
        var expected = CameoConfig.Resolve(schema, source).Json;
        Assert.Equal(expected, plan.Resolve(source).Json);
        long start = GC.GetAllocatedBytesForCurrentThread();
        var actual = plan.Resolve(source);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        start = GC.GetAllocatedBytesForCurrentThread();
        var reference = CameoConfig.Resolve(schema, source);
        long full = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.Equal(reference.Json, actual.Json);
        Assert.True(bytes < full / 2, $"Expected a substantial saving for {type}: {bytes} vs {full} B");
    }

    [Fact]
    public void SharedJsonBackingPreservesPointersAndIndependentSnapshots()
    {
        var input = ConfigSource.Parse("{\n  \"α/~\": [1.2500,\"\\u00e9\",null]\n}", "source.json");
        var at = input.Origins["/α~1~0/1"];
        Assert.Equal((2, 19), (at.Line, at.Column));
        Assert.Equal("1.2500", input.Root["α/~"]![0]!.ToJsonString());
        Assert.Equal("é", (string?)input.Root["α/~"]![1]);
        var copy = input.Root.DeepClone();
        copy["α/~"]![0] = 2;
        Assert.Equal(1.25m, (decimal)input.Root["α/~"]![0]!);
        var duplicate = Assert.Throws<ConfigException>(() =>
            ConfigSource.Parse("""{"a":[{"b":1,"\u0062":2}]}"""));
        Assert.Equal("/a/0/b", Assert.Single(duplicate.Issues).Path);
    }

    [Fact]
    public void MalformedSchemaFailsAtCompilation()
    {
        Assert.Throws<ArgumentNullException>(() => ConfigSchema.Compile(null!));
        var invalid = Schema;
        invalid["properties"]!["n"]!["minimum"] = "one";
        var issue = Assert.Single(Assert.Throws<ConfigException>(() => ConfigSchema.Compile(invalid)).Issues);
        Assert.Equal("CC010", issue.Code);
        Assert.StartsWith("Invalid schema or value", issue.Message);
        var schema = Schema;
        schema["properties"]!["n"]!["minimun"] = 1;
        Assert.Equal("CC010", Assert.Single(Assert.Throws<ConfigException>(
            () => ConfigSchema.Compile(schema)).Issues).Code);
    }
}
