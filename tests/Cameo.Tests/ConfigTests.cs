using System.Text.Json.Nodes;
using Xunit;
using CsCheck;

namespace Cameo.Tests;

public sealed class ConfigTests
{
    [Fact]
    public void PresenceRulesOperateOnTheComposedSnapshot()
    {
        var spec = JsonNode.Parse("""
            {"type":"object","properties":{"pin":{"type":"integer"},"bus":{"type":"string"},"addr":{"type":"integer"}},
             "oneOf":[{"required":["pin"]},{"required":["bus"]}],"dependentRequired":{"bus":["addr"]}}
            """)!.AsObject();
        var bus = ConfigSource.Parse("""{"bus":"I2C"}""");
        var address = ConfigSource.Parse("""{"addr":0}""");
        var pin = ConfigSource.Parse("""{"pin":0}""");
        Assert.Throws<ConfigException>(() => CameoConfig.Resolve(spec, bus));
        Assert.Throws<ConfigException>(() => CameoConfig.Resolve(spec, address));
        Assert.Throws<ConfigException>(() => CameoConfig.Compose(spec, [new(bus), new(address), new(pin)]));
        Assert.Contains("I2C", CameoConfig.Compose(spec, [new(bus), new(address)]).Json);
        spec["properties"]!["addr"]!["default"] = 0;
        Assert.Contains("addr", CameoConfig.Resolve(spec, bus).Json);
        spec["anyOf"] = spec["oneOf"]!.DeepClone();
        spec.Remove("oneOf");
        Assert.Contains("pin", CameoConfig.Compose(spec, [new(pin), new(bus)]).Json);
        Assert.Throws<ConfigException>(() => CameoConfig.Resolve(spec, address));
        Assert.True(ConfigSchema.Standard(spec).ContainsKey("dependentRequired"));
        foreach (var malformed in new[] { "[]", "[{}]", """[{"required":["missing"]}]""",
            """[{"required":["pin","pin"]}]""", """[{"required":["pin"],"typo":1}]""" })
        {
            spec["anyOf"] = JsonNode.Parse(malformed);
            Assert.Throws<ConfigException>(() => ConfigSchema.Closed(spec));
        }
        spec.Remove("anyOf");
        spec["dependentRequired"]!["typo"] = new JsonArray("pin");
        Assert.Throws<ConfigException>(() => ConfigSchema.Closed(spec));
    }

    [Fact]
    public void ValidationCollectsErrorsAndAppliesDefaultsOnlyWhenMissing()
    {
        var spec = Schema;
        spec["properties"]!["hz"]!["default"] = 48000;
        var data = ConfigSchema.Validate(ConfigSource.Parse("""{"samples":960}"""), spec);
        Assert.Equal(48000, (int)data.Root["hz"]!);
        Assert.Equal("default", data.Origins["/hz"].Kind);
        var errors = Assert.Throws<ConfigException>(() =>
            ConfigSchema.Validate(ConfigSource.Parse("""{"samples":0,"hz":null}"""), spec));
        Assert.Contains(errors.Issues, x => x.Path == "/hz");
        Assert.Contains(errors.Issues, x => x.Path == "/samples");
        spec["x-checks"] = JsonNode.Parse("""[{"id":"range","left":"samples","right":"hz"}]""");
        Assert.Throws<ConfigException>(() => ConfigSchema.Validate(ConfigSource.Parse("""{"hz":2,"samples":4}"""), spec));
    }

    [Fact]
    public void HermeticRootIsCheckedAndBound()
    {
        var source = CameoConfig.Evaluate("""
            record Capture {
                samples: integer
                hz: integer
            }
            return Capture { samples = 960, hz = 48000 }
            """);
        var value = CameoConfig.Resolve(Schema, source);
        Assert.Equal("""{"hz":48000,"samples":960}""", value.Json);
        Assert.Equal(960, value.Bind<Dictionary<string, int>>()["samples"]);
        Assert.Throws<ConfigException>(() => CameoConfig.Evaluate("return os.time()"));
        Assert.Throws<ConfigException>(() => CameoConfig.Evaluate("while true { }", steps: 100));
        Assert.Throws<ConfigException>(() => CameoConfig.Evaluate("return 1, 2"));
        Assert.NotNull(CameoCommands.Parse(["config", "check"]).Error);
    }

    [Fact]
    public void PoliciesSurviveExplicitOverridesAndDerivedFieldsRecompute()
    {
        var s = Schema;
        s["properties"]!["hz"]!["x-override"] = true;
        s["properties"]!["ms"] = JsonNode.Parse("""{"type":"number","x-derived":{"left":"samples","right":"hz","op":"/","scale":1000}}""");
        var first = new ConfigLayer(ConfigSource.Parse("""{"hz":48000,"samples":960}""", "first"));
        var second = new ConfigLayer(ConfigSource.Parse("""{"hz":96000}""", "second"));
        Assert.Throws<ConfigException>(() => CameoConfig.Compose(s, [second, first]));
        var changed = second with { Override = true };
        Assert.Contains("\"ms\":10", CameoConfig.Compose(s, [first, changed]).Json);
        var policy = new JsonObject { ["type"] = "object", ["additionalProperties"] = true,
            ["properties"] = JsonNode.Parse("""{"hz":{"type":"integer","maximum":80000}}""") };
        Assert.Throws<ConfigException>(() => CameoConfig.Compose(s, [first, changed], [policy]));
        s["properties"]!["ms"]!["x-derived"]!["left"] = "ms";
        Assert.Throws<ConfigException>(() => CameoConfig.Compose(s, [first]));
    }

    [Fact]
    public void UnitsUnifyBeforeFactComparisonAndRejectIncompatibleDimensions()
    {
        var spec = Schema;
        spec["properties"]!["hz"]!["x-unit"] = "Hz";
        var a = new ConfigLayer(ConfigSource.Parse("""{"hz":"48 kHz","samples":960}"""));
        var b = new ConfigLayer(ConfigSource.Parse("""{"hz":48000}"""));
        Assert.Equal("""{"hz":48000,"samples":960}""", CameoConfig.Compose(spec, [a, b]).Json);
        foreach (string text in new[] { "3 V", "0.5 Hz", "invalid" })
        {
            var bad = ConfigSource.Parse("{\"hz\":\"" + text + "\",\"samples\":960}");
            Assert.Throws<ConfigException>(() => CameoConfig.Resolve(spec, bad));
        }
    }

    [Fact]
    public void ExplainTracksBothSourcesAndDiffOnlyShowsChangedKeys()
    {
        var spec = Schema;
        spec["properties"]!["hz"]!["x-override"] = true;
        var a = new ConfigLayer(ConfigSource.Parse("""{"hz":48000,"samples":960}""", "bench.json"));
        var b = new ConfigLayer(ConfigSource.Parse("""{"hz":96000}""", "lab.json"), true);
        var old = CameoConfig.Compose(spec, [a]);
        var changed = CameoConfig.Compose(spec, [a, b]);
        Assert.Equal(["bench.json", "lab.json"], changed.Explain("/hz").Select(x => x.File));
        Assert.Equal("/hz", old.Diff(changed).Single().Path);
        Assert.Empty(old.Diff(old));
        Assert.Throws<ConfigException>(() => changed.Explain("/typo"));
    }

    [Fact]
    public void LiquidLoopsEscapeHtmlAndFailOnUnboundNames()
    {
        var data = CameoConfig.Resolve(JsonNode.Parse("""{"type":"object","additionalProperties":true}""")!.AsObject(),
            ConfigSource.Parse("""{"rows":[{"name":"<one>"},{"name":"two"}],"show":true}"""));
        const string template = "{% if show %}{% for row in rows %}{{ row.name }};{% endfor %}{% endif %}";
        Assert.Equal("<one>;two;", CameoTemplate.Render(template, data));
        Assert.Equal("&lt;one&gt;;two;", CameoTemplate.Render(template, data, html: true));
        Assert.Throws<ConfigException>(() => CameoTemplate.Render("{{ missing }}", data));
        Assert.Throws<ConfigException>(() => CameoTemplate.Render("{% if show %}", data));
    }

    [Fact]
    public void TypedPartialsCheckUnreachedBranchesAndRejectCycles()
    {
        var schema = Schema;
        schema["properties"]!["enabled"] = JsonNode.Parse("""{"type":"boolean"}""");
        var parts = new Dictionary<string,string> { ["freq"] = "{{ hz }}" };
        Assert.Equal("Rate {{ hz }}", CameoTemplate.Check("Rate {% include 'freq' %}", schema, parts));
        Assert.Throws<ConfigException>(() => CameoTemplate.Check("{% if enabled %}{{ typo }}{% endif %}", schema));
        Assert.Throws<ConfigException>(() => CameoTemplate.Check("{% for f in hz %}{{ f }}{% endfor %}", schema));
        parts["freq"] = "{% include 'freq' %}";
        Assert.Throws<ConfigException>(() => CameoTemplate.Check("{% include 'freq' %}", schema, parts));
    }

    private sealed record Acquisition(int Samples, int Hz);

    [Fact]
    public void StructuralModelsBindOnceAndCheckByteRanges()
    {
        var options = CameoConfig.Resolve(Schema, ConfigSource.Parse("""{"samples":32,"hz":8}""")).Bind<Acquisition>();
        var template = new StructuralTemplate<Acquisition,(string,ulong,int)>((p,i) => (i.Name, i.Offset, p.Samples / p.Hz));
        Assert.Equal(("adc_2", 24UL, 4), template.Expand(options, "adc", 16, 3, 4)[2]);
        Assert.Equal(("adc", 0UL, 4), template.Expand(options, "adc", 0).Single());
        Assert.Throws<ConfigException>(() => template.Expand(options, "adc", ulong.MaxValue, 2, 1));
        Assert.Throws<ConfigException>(() => template.Expand(options, "adc", 0, 2));
        Assert.Throws<ConfigException>(() => template.Expand(options, "1", 0));
    }

    [Fact]
    public void GenerationChecksWholeBatchAndPreservesUnchangedTimestamps()
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        string FileAt(string name) => Path.Combine(dir, name);
        try
        {
            File.WriteAllText(FileAt("schema.json"), Schema.ToJsonString());
            File.WriteAllText(FileAt("data.json"), """{"hz":10,"samples":1}""");
            File.WriteAllText(FileAt("a"), "{{ hz }}");
            File.WriteAllText(FileAt("b"), "{{ samples }}");
            const string manifest = """{"schema":"schema.json","input":"data.json","outputs":[{"template":"a","file":"a.txt"},{"template":"b","file":"b.txt"}]}""";
            string path = FileAt("manifest.json");
            File.WriteAllText(path, manifest);
            Assert.Equal(2, ConfigGeneration.Generate(path, dir).Count);
            var stamp = File.GetLastWriteTimeUtc(FileAt("b.txt"));
            Assert.Empty(ConfigGeneration.Generate(path, dir));
            File.WriteAllText(FileAt("a"), "changed");
            File.WriteAllText(FileAt("b"), "{{ missing }}");
            Assert.Throws<ConfigException>(() => ConfigGeneration.Generate(path, dir));
            Assert.Equal("10", File.ReadAllText(FileAt("a.txt")));
            File.WriteAllText(FileAt("b"), "{{ samples }}");
            Assert.Equal("a.txt", ConfigGeneration.Generate(path, dir).Single());
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(FileAt("b.txt")));
            foreach (string invalid in new[] { "../escape", "A.txt" })
            {
                File.WriteAllText(path, manifest.Replace("b.txt", invalid));
                Assert.Throws<ConfigException>(() => ConfigGeneration.Generate(path, dir));
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("yaml")]
    [InlineData("toml")]
    public void DocumentsRoundTripWithoutLosingTypes(string format)
    {
        var schema = JsonNode.Parse("""{"type":"object","additionalProperties":true}""")!.AsObject();
        var data = CameoConfig.Resolve(schema, ConfigSource.Parse("""{"rate":2,"label":"12","child":{"enabled":true},"list":[1,2]}"""));
        var output = ConfigFormats.Export(data, format);
        var again = ConfigFormats.Parse(output, "settings." + format);
        Assert.Equal(data.Json, CameoConfig.Resolve(schema, again).Json);
        Assert.Throws<ConfigException>(() => ConfigFormats.Parse(format == "yaml" ? "x: 1\nx: 2" : "x=1\nx=2", "bad." + format));
        Assert.Throws<ConfigException>(() => ConfigFormats.Export(data, "header"));
    }

    [Theory]
    [InlineData("[a]\nx=1\n[a]\ny=2", "`a` is set twice")]
    [InlineData("[a]\nx=1\nx=2", "`a.x` is set twice")]
    [InlineData("a={x=1,x=2}", "`a.x` is set twice")]
    public void TomlKeysAreSetOnce(string text, string message) =>
        Assert.Contains(message, Assert.Throws<ConfigException>(() => ConfigFormats.Parse(text, "bad.toml")).Message);

    [Fact]
    public void TomlTablesOfAListMayRepeatTheirKeys() =>
        Assert.Equal("""{"p":[{"x":1,"q":{"y":1}},{"x":2,"q":{"y":2}}]}""", ConfigFormats.Parse("[[p]]\nx=1\n[p.q]\ny=1\n[[p]]\nx=2\n[p.q]\ny=2", "ok.toml").Root!.ToJsonString());

    [Fact]
    public void StaticHeaderPreservesPrecision()
    {
        var data = CameoConfig.Resolve(Schema, ConfigSource.Parse("""{"hz":48000,"samples":9007199254740993}"""));
        Assert.Contains("CAMEO_samples UINT64_C(9007199254740993)", ConfigFormats.Export(data, "header"));
        Assert.Throws<ConfigException>(() => ConfigFormats.Parse("x: &a 1\ny: *a", "alias.yaml"));
    }

    [Fact]
    public void MalformedSchemasAndDerivedAssignmentsInListsFailClosed()
    {
        foreach (string invalid in new[] { """{"type":"object","properties":false}""",
            """{"type":"object","required":[null]}""", """{"type":"object","x-checks":[null]}""" })
            Assert.Throws<ConfigException>(() => ConfigSchema.Closed(JsonNode.Parse(invalid)!.AsObject()));
        var spec = JsonNode.Parse("""
            {"type":"object","properties":{"items":{"type":"array","items":{"type":"object","properties":{
            "a":{"type":"integer"},"b":{"type":"integer","x-derived":{"op":"+","left":"a","right":"a"}}}}}}}
            """)!.AsObject();
        Assert.Throws<ConfigException>(() => CameoConfig.Resolve(spec, ConfigSource.Parse("""{"items":[{"a":2,"b":7}]}""")));
    }

    [Fact]
    public void SeededPointerAndTruncationCases()
    {
        Gen.Int[1, 65535].Sample(n =>
        {
            var name = "rate~/" + n;
            var data = new JsonObject { [name] = n, ["list"] = new JsonArray(n, -n) };
            string text = data.ToJsonString();
            var parsed = ConfigSource.Parse(text);
            Assert.Contains("/rate~0~1" + n, parsed.Origins.Keys);
            Assert.True(JsonNode.DeepEquals(parsed.Root, data));
            Assert.Throws<ConfigException>(() => ConfigSource.Parse(text[..(n % text.Length)]));
            var field = System.Text.Json.JsonSerializer.Serialize(name);
            Assert.Throws<ConfigException>(() => ConfigSource.Parse("{" + field + ":1," + field + ":2}"));
        }, iter: 128, threads: 1, seed: Properties.Prop.Seeds.CsCheckSeed);
    }

    [Theory]
    [InlineData("1.5 Hz")]
    [InlineData("9007199254740992 Hz")]
    [InlineData("10 V")]
    [InlineData("unknown")]
    public void RejectInexactOrIncompatibleArrayQuantities(string text)
    {
        var schema = JsonNode.Parse("""{"type":"object","properties":{"rates":{"type":"array","items":{"type":"integer","x-unit":"Hz"}}}}""")!.AsObject();
        var data = new JsonObject { ["rates"] = new JsonArray("1 kHz", text) };
        var problem = Assert.Throws<ConfigException>(() => CameoConfig.Resolve(schema, ConfigSource.Parse(data.ToJsonString())));
        Assert.Equal("/rates/1", problem.Issues.Single().Path);
    }

    [Fact]
    public void ParserDiagnosticsPreserveByteColumnsAndPaths()
    {
        var source = ConfigSource.Parse("{\n  \"rows\":[{\"é\":1,\"bad\":2}]}","settings.json");
        var schema = JsonNode.Parse("""
            {"type":"object","properties":{"rows":{"type":"array","items":{"type":"object","properties":{"é":{"type":"integer"}}}}}}
            """)!.AsObject();
        var issue = Assert.Single(source.CheckKeys(schema));
        Assert.Equal(new ConfigIssue("CC005", "/rows/0/bad", "Unknown field", "settings.json", 2, 19), issue);
        schema["properties"]!["rows"]!["items"]!["additionalProperties"] = true;
        Assert.Empty(source.CheckKeys(schema));
        schema["properties"]!["rows"]!["items"]!["additionalProperties"] = false;
        var inherited = source with { Origins = new Dictionary<string, ConfigOrigin> { ["/rows"] = new("layer", 3, 4) } };
        Assert.Equal(issue with { File = "layer", Line = 3, Column = 4 }, Assert.Single(inherited.CheckKeys(schema)));
        var duplicate = Assert.Throws<ConfigException>(() => ConfigSource.Parse("{\"a\":0,\n \"a\":1}", "a.json"));
        Assert.Equal("a.json:2:2 CC002 /a: Duplicate key, first declared at 1:2", duplicate.Message);
        var malformed = Assert.Throws<ConfigException>(() => ConfigSource.Parse("{\n  @", "b.json"));
        Assert.Equal("b.json:2:3 CC004 : Malformed JSON", malformed.Message);
        var scalar = Assert.Throws<ConfigException>(() => ConfigSource.Parse("1", "c.json"));
        Assert.Equal("c.json:1:1 CC003 : Expected an object root", scalar.Message);
    }

    [Fact]
    public void FileLimitIsInclusiveAndMeasuredInUtf8Bytes()
    {
        string text = "{}".PadRight(4 * 1024 * 1024);
        Assert.Empty(ConfigSource.Parse(text).Root);
        var error = Assert.Throws<ConfigException>(() => ConfigSource.Parse(text + " "));
        Assert.Equal("CC001", Assert.Single(error.Issues).Code);
        Assert.Contains("Input exceeds 4 MiB", error.Message);
    }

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
