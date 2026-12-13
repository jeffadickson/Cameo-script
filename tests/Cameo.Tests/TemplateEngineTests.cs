using Cameo.Templates;
using System.Text.Json.Nodes;
using Xunit;
using CsCheck;

namespace Cameo.Tests;

public sealed class TemplateEngineTests
{
    [Fact]
    public void FreshContractsStayIndependentAndRespectEscapedInputLimit()
    {
        var schema = ProjectionSchema;
        var plain = TemplateProgram.Compile("{title}", schema);
        var source = ConfigSource.Parse("""{"rows":["ok"],"title":"one"}""");
        var original = CameoConfig.Resolve(schema, source);
        schema["properties"]!["rows"]!["items"]!["minLength"] = 3;
        var stricter = TemplateProgram.Compile("{title}", schema);
        schema["properties"]!["rows"]!["items"]!.AsObject().Remove("minLength");
        source.Root["title"] = "changed";
        Assert.Equal("one", plain.Render(original));
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var failure = Assert.Throws<ConfigException>(() => stricter.Render(original));
            Assert.Contains(failure.Issues, issue => issue.Code == "CC013" && issue.Path == "/rows/0");
        }

        // Escaping can take a valid input past the template's 4 MiB parse limit.
        var large = CameoConfig.Resolve(schema, ConfigSource.Parse("{\"title\":\"" + new string('<', 700_000) + "\"}"));
        Assert.True(large.Json.Length > 4 * 1024 * 1024);
        var error = Assert.Throws<ConfigException>(() => plain.Render(large));
        Assert.Contains(error.Issues, issue => issue.Code == "CC001");
    }

    [Fact]
    public void FreshNestedDefaultsAndFailuresLeaveSourcesUntouched()
    {
        var schema = JsonNode.Parse("""
            {"type":"object","properties":{"rows":{"type":"array","items":{"type":"object",
            "properties":{"z":{"type":"integer","minimum":1},"a":{"type":"boolean","default":false}}}}}}
            """)!.AsObject();
        var view = TemplateProgram.Compile("{for r in rows}{if r.a}on{else}{r.z}{end}{end}", schema);
        Gen.Int[0, 65535].Sample(bits =>
        {
            int z = (bits & 1) == 0 ? bits + 1 : -bits;
            string text = "{\"rows\":[{\"z\":" + z + "}]}";
            var input = ConfigSource.Parse(text);
            var locations = input.Origins.ToArray();
            if (z < 0)
            {
                var failure = Assert.Throws<ConfigException>(() => CameoConfig.Resolve(schema, input));
                Assert.Contains(failure.Issues, issue => issue.Path == "/rows/0/z");
            }
            else
            {
                var model = CameoConfig.Resolve(schema, input);
                Assert.Equal("{\"rows\":[{\"a\":false,\"z\":" + z + "}]}", model.Json);
                Assert.Equal(z.ToString(), view.Render(model));
                var validated = ConfigSchema.Validate(input, schema);
                validated.Root["rows"]![0]!["z"] = 0;
                Assert.Equal("default", validated.Origins["/rows/0/a"].Kind);
            }
            Assert.Equal(text, input.Root.ToJsonString());
            Assert.Equal(locations, input.Origins.ToArray());
        }, iter: 64, threads: 1, seed: Properties.Prop.Seeds.CsCheckSeed);
    }

    private static JsonObject ProjectionSchema => JsonNode.Parse("""
        {"type":"object","properties":{"title":{"type":"string"},"rows":{"type":"array","items":{"type":"string"}}}}
        """)!.AsObject();

    [Fact]
    public async Task PlainProjectionMatchesVmAcrossBranchesAndWriterPolicies()
    {
        const string body = "{title}:{for x in rows}[{x}]{#between} | {else}empty{end}!";
        var schema = ProjectionSchema;
        var plan = TemplateProgram.Compile(body, schema);
        // The guard forces ordinary expression evaluation on a fresh VM.
        var reference = TemplateProgram.Compile("{if true}" + body + "{end}", schema);
        foreach (var rows in new[] { Array.Empty<string>(), new[] { "" }, new[] { "α", "🚀", "<&", "{end}", "a\0b" } })
        {
            string json = System.Text.Json.JsonSerializer.Serialize(new { title = "<µ>", rows });
            var model = CameoConfig.Resolve(schema, ConfigSource.Parse(json));
            string expected = reference.Render(model);
            await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() =>
                Assert.Equal(expected, plan.Render(model)))));
            Assert.Equal(expected, plan.Render(model));
            Assert.Equal(reference.Render(model, html: true), plan.Render(model, html: true));
            Assert.Throws<ConfigException>(() => plan.RenderLocalized(model, "bad"));
            Assert.Throws<ConfigException>(() => plan.Write(model, TextWriter.Null, maxSteps: 1));
            using var exact = new StringWriter();
            plan.Write(model, exact, maxCharacters: expected.Length);
            Assert.Equal(expected, exact.ToString());
            using var partial = new StringWriter();
            Assert.Throws<ConfigException>(() => plan.Write(model, partial, maxCharacters: expected.Length - 1));
            Assert.Equal(expected[..^1], partial.ToString());
            using var stop = new CancellationTokenSource();
            using var writer = new CancelFirst(stop);
            Assert.Throws<OperationCanceledException>(() => plan.Write(model, writer, cancellation: stop.Token));
            Assert.Equal("<µ>", writer.ToString());
        }
    }

    private sealed class CancelFirst(CancellationTokenSource stop) : StringWriter
    {
        public override void Write(string? value)
        {
            base.Write(value);
            stop.Cancel();
        }
    }

    [Fact]
    public void ProjectionFallsBackForMissingFieldsLargeSnapshotsAndExpressions()
    {
        var schema = ProjectionSchema;
        var print = TemplateProgram.Compile("{title}", schema);
        var incomplete = CameoConfig.Resolve(schema, ConfigSource.Parse("""{"title":"no rows"}"""));
        Assert.Throws<ConfigException>(() => print.Render(incomplete));
        var big = new string('a', 262145);
        var model = CameoConfig.Resolve(schema, ConfigSource.Parse(System.Text.Json.JsonSerializer.Serialize(
            new { title = big, rows = new[] { "last" } })));
        Assert.Equal(big, print.Render(model));
        Assert.Equal("last", TemplateProgram.Compile("{rows[0]}", schema).Render(model));
        Assert.Equal("0:last", TemplateProgram.Compile("{for i, x in rows}{i}:{x}{end}", schema).Render(model));
        Assert.Throws<ConfigException>(() => TemplateProgram.Compile("{unknown}", schema));
    }

    [Fact]
    public void AProjectionCannotSkipStepOrCharacterFailuresAfterSuccess()
    {
        var schema = ProjectionSchema;
        var view = TemplateProgram.Compile("{for x in rows}{x}{end}", schema);
        var model = CameoConfig.Resolve(schema, ConfigSource.Parse(System.Text.Json.JsonSerializer.Serialize(
            new { title = "rep", rows = Enumerable.Repeat("b", 512) })));
        Assert.Equal(new string('b', 512), view.Render(model));
        Assert.Throws<ConfigException>(() => view.Write(model, TextWriter.Null, maxSteps: 100));
        Assert.Equal(new string('b', 512), view.Render(model));

        // A writer can cancel on the last visible fragment. Even a following loop
        // with no output must observe cancellation without relying on another write.
        using var stop = new CancellationTokenSource();
        using var writer = new CancelFirst(stop);
        var silent = TemplateProgram.Compile("{title}{for x in rows}{end}", schema);
        Assert.Throws<OperationCanceledException>(() => silent.Write(model, writer, cancellation: stop.Token));
        Assert.Equal("rep", writer.ToString());

        // Large literal repeated by a small model. Failed lengths must never be published.
        var oversized = TemplateProgram.Compile("{for x in rows}" + new string('x', 8193) + "{end}", schema);
        for (int i = 0; i < 2; i++)
            Assert.Throws<ConfigException>(() => oversized.Render(model));
    }

    [Fact]
    public void GeneratedStringListsMatchAnIndependentOracle()
    {
        const string source = "{for x in rows}{title}{x}{#between},{else}none{end}";
        var schema = ProjectionSchema;
        var program = TemplateProgram.Compile(source, schema);
        Gen.Int[0, 1000].Sample(n =>
        {
            var rows = Enumerable.Range(0, n % 24).Select(i => $"µ{i}<&{n}").ToArray();
            var data = CameoConfig.Resolve(schema, ConfigSource.Parse(System.Text.Json.JsonSerializer.Serialize(
                new { title = "🎶", rows })));
            string expected = rows.Length == 0 ? "none" : string.Join(",", rows.Select(x => "🎶" + x));
            Assert.Equal(expected, program.Render(data));
            Assert.Equal(expected, program.Render(data));
        }, iter: 96, threads: 1, seed: Properties.Prop.Seeds.CsCheckSeed);
    }

    [Fact]
    public async Task RepeatedRenderingKeepsChecksLocalToTheSnapshotAndProgram()
    {
        var schema = Schema;
        var normal = TemplateProgram.Compile("{title}|{hz:n1}", schema);
        var source = ConfigSource.Parse(Data.Json);
        var first = CameoConfig.Resolve(schema, source);
        source.Root["title"] = "next";
        source.Root["hz"] = 12;
        var second = CameoConfig.Resolve(schema, source);
        schema["properties"]!["hz"]!["maximum"] = 20;
        var strict = TemplateProgram.Compile("prefix {title}", schema);
        Assert.Equal("café & tea|2,000.0", normal.Render(first));
        Assert.Equal("next|12.0", normal.Render(second));
        Assert.Equal("café & tea|2.000,0", normal.RenderLocalized(first, "de-DE"));
        Assert.Equal("prefix next", strict.Render(second));
        for (int i = 0; i < 2; i++)
        {
            using var output = new StringWriter();
            var ex = Assert.Throws<ConfigException>(() => strict.Write(first, output));
            Assert.Contains(ex.Issues, issue => issue.Path == "/hz");
            Assert.Empty(output.ToString());
        }
        var shared = TemplateProgram.Compile("{title}", Schema);
        var jobs = Enumerable.Range(0, 8).Select(i => Task.Run(() =>
            shared.Render(i % 2 == 0 ? first : second)));
        Assert.Equal(Enumerable.Range(0, 8).Select(i => i % 2 == 0 ? "café & tea" : "next"), await Task.WhenAll(jobs));
    }

    [Fact]
    public void SharedProgramDoesNotRootDiscardedInputs()
    {
        var program = TemplateProgram.Compile("{title}", Schema);
        var weak = RenderOnce(program);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(weak.TryGetTarget(out _));
        GC.KeepAlive(program);

        // A separate frame prevents a JIT-extended local lifetime from affecting the test.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static WeakReference<CameoConfig> RenderOnce(TemplateProgram program)
        {
            var snapshot = Data;
            Assert.Equal("café & tea", program.Render(snapshot));
            return new(snapshot);
        }
    }

    [Fact]
    public void SeededUnicodeAndBudgetChecksUseTheActualWriter()
    {
        var p = TemplateProgram.Compile("{title}|{title}", Schema);
        Gen.Int[0, 0x10ffff].Sample(code =>
        {
            if (!System.Text.Rune.IsValid(code)) return;
            string value = "<&" + char.ConvertFromUtf32(code) + ">";
            var source = ConfigSource.Parse(Data.Json);
            source.Root["title"] = value;
            var snapshot = CameoConfig.Resolve(Schema, source);
            Assert.Equal(value + "|" + value, p.Render(snapshot));
            string escaped = System.Text.Encodings.Web.HtmlEncoder.Default.Encode(value);
            string expected = escaped + "|" + escaped;
            using var writer = new StringWriter();
            p.Write(snapshot, writer, html: true, maxCharacters: expected.Length);
            Assert.Equal(expected, writer.ToString());
            Assert.Throws<ConfigException>(() =>
                p.Write(snapshot, TextWriter.Null, html: true, maxCharacters: expected.Length - 1));
        }, iter: 48, threads: 1, seed: Properties.Prop.Seeds.CsCheckSeed);
    }

    [Fact]
    public void WarmCallsStillRunWritersLimitsAndUtf8Conversion()
    {
        var source = ConfigSource.Parse(Data.Json);
        source.Root["title"] = "α🙂 & 中";
        var model = CameoConfig.Resolve(Schema, source);
        var p = TemplateProgram.Compile("x{title}", Schema);
        string text = p.Render(model);
        Assert.Equal("xα🙂 & 中", text);
        Assert.Contains("&amp;", p.Render(model, html: true));
        using var output = new StringWriter();
        Assert.Throws<ConfigException>(() => p.Write(model, output, maxCharacters: text.Length - 1));
        Assert.Equal("x", output.ToString());
        Assert.Throws<ConfigException>(() => p.Write(model, TextWriter.Null, maxSteps: 1));
        Assert.Throws<OperationCanceledException>(() => p.Write(model, TextWriter.Null, cancellation: new(true)));
        using var closed = new StringWriter();
        closed.Close();
        Assert.Throws<ObjectDisposedException>(() => p.Write(model, closed));
        Assert.Equal(text, p.Render(model));
    }

    [Fact]
    public async Task SharedProgramsKeepParallelRendersIndependent()
    {
        var cache = new TemplateCache();
        var schema = Schema;
        var jobs = Enumerable.Range(1, 4).Select(n => Task.Run(() =>
        {
            var model = CameoConfig.Resolve(schema, ConfigSource.Parse(Data.Json.Replace("tea", "tea" + n)));
            var program = cache.Get("{title}", schema);
            Assert.Equal("café & tea" + n, program.Render(model));
            return program;
        }));
        var programs = await Task.WhenAll(jobs);
        Assert.All(programs, p => Assert.Same(programs[0], p));
    }

    [Fact]
    public void SeededMalformedDelimiterAndBranchCases()
    {
        Gen.Int[1, 2000].Sample(n =>
        {
            int depth = 1 + n % 24;
            string start = string.Concat(Enumerable.Repeat("{if ok}", depth));
            string end = string.Concat(Enumerable.Repeat("{end}", depth));
            var parsed = TemplateSyntax.Parse(start + "{title}" + end);
            Assert.Equal("if", parsed[0].Token.Kind);
            Assert.Throws<ConfigException>(() => TemplateSyntax.Parse(start + end[5..]));
            string literal = new string('x', n);
            Assert.Throws<ConfigException>(() => TemplateSyntax.Scan(literal + "{broken"));
            Assert.Equal(literal + "{ok}", TemplateSyntax.Scan(literal + "{{ok}}")[0].Text);
            // Exercise marker boundaries at reproducible, varying offsets.
            string opaque = literal + start + "\n}" + end;
            Assert.Equal(opaque, TemplateSyntax.Scan("{#raw}" + opaque + "{/raw}").Single().Text);
            Assert.Empty(TemplateSyntax.Scan("{#--" + opaque + "--#}"));
            Assert.Throws<ConfigException>(() => TemplateSyntax.Scan("{#raw}" + opaque + "{/raw"));
            Assert.Throws<ConfigException>(() => TemplateSyntax.Scan("{#--" + opaque + "--#"));
        }, iter: 128, threads: 1, seed: Properties.Prop.Seeds.CsCheckSeed);
    }

    [Fact]
    public void RenderValuesStayDataEvenWithQuotesOrBraces()
    {
        var value = Data.Json.Replace("tea", "{end}{if ok}");
        var model = CameoConfig.Resolve(Schema, ConfigSource.Parse(value));
        Assert.Equal("café & {end}{if ok}", TemplateProgram.Compile("{title}", Schema).Render(model));
        Assert.Equal("4", TemplateProgram.Compile("{math.sqrt(16):.0f}", Schema).Render(model));
    }

    [Fact]
    public void FileWorkflowSelectsCompilerAndTracksLayoutAndPartialEdits()
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string Write(string name, string text)
            {
                string path = Path.Combine(dir, name);
                File.WriteAllText(path, text);
                return path;
            }
            string schema = Write("report.schema.json", Schema.ToJsonString());
            string data = Write("input.json", Data.Json);
            string path = Write("report.cameot", "{extends \"base\"}{block body}{include \"rate\" with n = hz / 1000.0}{end}");
            Write("base.layout.cameot", "A{block body}X{end}");
            Write("rate.partial.cameot", "{param n: number}{n:.1f}");
            Assert.Equal("A2.0", CameoTemplate.RenderFile(path, schema, data));
            Write("rate.partial.cameot", "{param n: number}{n:.2f}");
            Assert.Equal("A2.00", CameoTemplate.RenderFile(path, schema, data));
            Write("base.layout.cameot", "B{block body}X{end}");
            Assert.Equal("B2.00", CameoTemplate.RenderFile(path, schema, data));
            Write("report.cameot", "{{ title }}");
            Assert.Equal("café & tea", CameoTemplate.RenderFile(path, schema, data));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void CacheTracksDependenciesAndEvictsLeastRecentPrograms()
    {
        var cache = new TemplateCache(2);
        var parts = new Dictionary<string,string> { ["p"] = "{title}" };
        TemplateProgram Fetch() => cache.Get("{include \"p\"}", Schema, partials: parts);
        var first = Fetch();
        Assert.Same(first, Fetch());
        var changed = CameoConfig.Resolve(Schema, ConfigSource.Parse(Data.Json.Replace("tea", "milk")));
        Assert.Equal("café & milk", first.Render(changed));
        Assert.Equal("café & tea", first.Render(Data));
        parts["p"] = "new";
        Assert.Equal("new", Fetch().Render(Data));
        parts["p"] = "{title}";
        Assert.Same(first, Fetch());
        cache.Get("other", Schema);
        Assert.Same(first, Fetch());
        cache.Get("third", Schema);
        cache.Get("fourth", Schema);
        Assert.NotSame(first, Fetch());
        Assert.Throws<ConfigException>(() => cache.Get("{noSuchField}", Schema));
        Assert.Equal("café & tea", Fetch().Render(Data));
    }

    [Fact]
    public void LayoutsPreserveDefaultsAndRejectOrphanOverrides()
    {
        var layouts = new Dictionary<string,string> { ["page"] = "<{block heading}{title}{end}>{block body}empty{end}" };
        TemplateProgram Compile(string body) => TemplateProgram.Compile("{extends \"page\"}" + body, Schema, layouts: layouts);
        Assert.Equal("<café & tea>5", Compile("{block body}{rows[1].value}{end}").Render(Data));
        Assert.Throws<ConfigException>(() => Compile("{block typo}X{end}"));
        Assert.Throws<ConfigException>(() => Compile("{block body}X{end}{block body}Y{end}"));
        layouts["page"] = "{extends \"page\"}";
        Assert.Throws<ConfigException>(() => Compile(""));
    }

    [Fact]
    public void StreamingEnforcesLimitsAndAllowsRecovery()
    {
        using var writer = new StringWriter();
        var program = TemplateProgram.Compile("A{title}", Schema);
        Assert.Throws<ConfigException>(() => program.Write(Data, writer, maxCharacters: 1));
        Assert.Equal("A", writer.ToString());
        Assert.Throws<OperationCanceledException>(() => program.Write(Data, writer, cancellation: new CancellationToken(true)));
        Assert.Throws<ConfigException>(() => program.Write(Data, writer, maxSteps: 1));
        Assert.Equal("Acafé & tea", program.Render(Data));
        using var closed = new StringWriter();
        closed.Dispose();
        Assert.Throws<ObjectDisposedException>(() => program.Write(Data, closed));
    }

    [Fact]
    public void EscapeOnlyDynamicValuesAndTrimWithoutLosingCoordinates()
    {
        var program = TemplateProgram.Compile("<p>\n  {~ title ~}\r\n</p>", Schema);
        Assert.Equal("<p>café & tea</p>", program.Render(Data));
        Assert.Contains("&amp; tea</p>", program.Render(Data, html: true));
        Assert.Equal(3, TemplateSyntax.Scan("{title ~}\n\n{hz}")[1].Line);
        Assert.Equal("{café & tea}", TemplateProgram.Compile("{{{title}}}", Schema).Render(Data));
    }

    [Fact]
    public void TypedPartialsBindNamedArgumentsAndRetainCallerScope()
    {
        var parts = new Dictionary<string,string> { ["label"] = "{param n: integer}{param lead: string}{lead}{n + 1}" };
        TemplateProgram Compile(string text) => TemplateProgram.Compile(text, Schema, partials: parts);
        Assert.Equal("v,4v,6", Compile("{for r in rows}{include \"label\" with lead = \"v,\", n = r.value}{end}").Render(Data));
        Assert.Throws<ConfigException>(() => Compile("{include \"label\" with n = 2}"));
        Assert.Throws<ConfigException>(() => Compile("{include \"label\" with lead = title, n = title}"));
        parts["label"] = "{include \"label\"}";
        Assert.Throws<ConfigException>(() => Compile("{include \"label\"}"));
    }

    [Fact]
    public void LocalsLoopsAndExpressionsHaveCameoScopes()
    {
        const string text = "{let threshold = 4}{for r in rows}{let twice = r.value * 2}{if r.value > threshold}{twice}{else if ok}small{else}none{end};{end}";
        Assert.Equal("small;10;", TemplateProgram.Compile(text, Schema).Render(Data));
        Assert.Throws<ConfigException>(() => TemplateProgram.Compile("{for r in rows}{end}{r.value}", Schema));
        Assert.Throws<ConfigException>(() => TemplateProgram.Compile("{if hz}wrong{end}", Schema));
        Assert.Throws<ConfigException>(() => TemplateProgram.Compile("{if ok}yes{else}{rows[0].typo}{end}", Schema));
    }

    [Fact]
    public void StreamingSeparatorsCountVisitsAndHandleEmptyLists()
    {
        const string source = "{for i, r in rows}{i}={r.value}{#between}, {else}empty{end}";
        var plan = TemplateProgram.Compile(source, Schema);
        Assert.Equal("0=3, 1=5", plan.Render(Data));
        var empty = JsonNode.Parse(Data.Json)!.AsObject();
        empty["rows"] = new JsonArray();
        Assert.Equal("empty", plan.Render(CameoConfig.Resolve(Schema, ConfigSource.Parse(empty.ToJsonString()))));
        Assert.Equal("3535", TemplateProgram.Compile("{for r in rows}{for x in rows}{x.value}{end}{end}", Schema).Render(Data));
        foreach (string bad in new[] { "{#between}", "{if ok}{#between}{end}", "{for r in rows}{else}{#between}{end}",
            "{for i, i in rows}{end}", "{for r in rows}{else}{r.value}{end}", "{for r in rows}{#between}{#between}{end}" })
            Assert.Throws<ConfigException>(() => TemplateProgram.Compile(bad, Schema));
    }

    [Fact]
    public void OpaqueTextPreservesBracesAndLaterLocations()
    {
        const string source = "{#-- {bad}\n--#}{#raw}a {x} {{y}}\n{/raw}{title}";
        Assert.Equal("a {x} {{y}}\ncaf&#xE9; &amp; tea", TemplateProgram.Compile(source, Schema).Render(Data, true));
        Assert.Equal(3, TemplateSyntax.Scan(source)[^1].Line);
        foreach (var (open, close) in new[] { ("{#raw}", "{/raw}"), ("{#--", "--#}") })
        {
            var error = Assert.Throws<ConfigException>(() => TemplateProgram.Compile(open, Schema));
            Assert.Equal("Missing " + close, error.Issues.Single().Message);
        }
        Assert.Throws<ConfigException>(() => TemplateProgram.Compile("{/raw}", Schema));
    }

    [Fact]
    public void StandaloneTargetChecksEveryBranchAndKeepsDataOutOfSource()
    {
        const string s = "{for i, r in rows}{i}={r.value}{#between}, {else}empty{end}{if ok}{title}{else if ok}ok{else}none{end}";
        string source = TemplateCSharp.Emit(s, Schema);
        Assert.Equal(source, TemplateCSharp.Emit(s, Schema));
        Assert.Contains("GetInt64()", source);
        Assert.Contains("EnumerateArray()", source);
        Assert.DoesNotContain("Cameo.Runtime", source);
        Assert.DoesNotContain("tea", source);
        Assert.Contains("GetBoolean() ?", TemplateCSharp.Emit("{ok}", Schema));
        Assert.Contains("GetProperty(\"title\")", TemplateCSharp.Emit("{extends \"a\"}{block x}{title}{end}", Schema,
            layouts: new Dictionary<string,string> { ["a"] = "{block x}empty{end}" }));
        foreach (string bad in new[] { "{{ title }}", "{hz}", "{rows}", "{if title}x{end}", "{for x in title}{end}",
            "{if ok}ok{else}{missing}{end}", "{title.len()}", "{let x = math.sqrt(4)}", "{rows[0].value}", "{title:.2f}" })
            Assert.Throws<ConfigException>(() => TemplateCSharp.Emit(bad, Schema));
        Assert.IsType<CameoTemplateEmitCSharpCommand>(CameoCommands.Parse(["template","emit-csharp","a","b"]).Command);
        Assert.NotNull(CameoCommands.Parse(["template","emit-csharp","a"]).Error);
    }

    [Fact]
    public void ContextFormatsApplyToStringsBeforeHtmlEncoding()
    {
        var model = JsonNode.Parse(Data.Json)!.AsObject();
        model["title"] = "a,\"b\"/\ncafé";
        var data = CameoConfig.Resolve(Schema, ConfigSource.Parse(model.ToJsonString()));
        const string text = "{title:csv}|{title:url}|{title:jsonstr}";
        var fields = TemplateProgram.Compile(text, Schema).Render(data).Split('|');
        Assert.Equal("\"a,\"\"b\"\"/\ncafé\"", fields[0]);
        Assert.Equal("a%2C%22b%22%2F%0Acaf%C3%A9", fields[1]);
        Assert.Equal((string?)model["title"], JsonNode.Parse(fields[2])!.GetValue<string>());
        Assert.Equal("&quot;caf&#xE9; &amp; tea&quot;", TemplateProgram.Compile("{title:csv}", Schema).Render(Data, true));
        Assert.Equal(" 2000.00", TemplateProgram.Compile("{hz:8.2f}", Schema).Render(Data));
        Assert.Contains("PadLeft(8)", TemplateCSharp.Emit("{hz:8.2f}", Schema));
        Assert.Contains("N0", TemplateCSharp.Emit("{for r in rows}{r.value:,}{end}", Schema));
        Assert.Contains("JsonSerializer.Serialize", TemplateCSharp.Emit(text, Schema));
        foreach (var bad in new[] { "{hz:url}", "{ok:csv}", "{rows:jsonstr}" })
        {
            Assert.Throws<ConfigException>(() => TemplateProgram.Compile(bad, Schema));
            Assert.Throws<ConfigException>(() => TemplateCSharp.Emit(bad, Schema));
        }
        Assert.Throws<ConfigException>(() => TemplateCSharp.Emit("{hz:.2si}", Schema));
        Assert.Throws<ConfigException>(() => TemplateCSharp.Emit("{hz:,}", Schema));
    }

    [Fact]
    public void CheckedHtmlRequiresBalancedTypedFragments()
    {
        const string header = "#!cameo-html\n";
        const string source = header + "<p title='{title}'>{title}</p><a href=\"/clock/{title:url}\">link</a><script>const x = {title:jsstr};</script><style>:root {{ --x: {title:cssstr}; }}</style>";
        string result = TemplateProgram.Compile(source, Schema).Render(Data);
        Assert.Contains("title='caf&#xE9; &amp; tea'", result);
        Assert.Contains("caf%C3%A9%20%26%20tea", result);
        Assert.Contains("const x = \"caf\\u00E9 \\u0026 tea\";", result);
        Assert.Contains("--x: \"\\63 \\61 ", result);
        Assert.Contains("html = true;", TemplateCSharp.Emit(source, Schema));
        foreach (string bad in new[] { "<{title}>", "<p id={title}>x</p>", "<img src='{title:url}'>", "<a href='/x/{title}'>x</a>",
            "<script>{title}</script>", "<p onclick='{title}'>x</p>", "<style>{title}</style>", "{if ok}<p>{else}</p>{end}",
            "<div><p></div>", "<p>{title:jsstr}</p>", "<input title='{if ok}x{end}'>", "<a href='/{title:url}'>x</a>" })
            Assert.Throws<ConfigException>(() => TemplateProgram.Compile(header + bad, Schema));
        Assert.Throws<ConfigException>(() => TemplateProgram.Compile("{title:cssstr}", Schema));
        // Distinguish structural directives from data fields even in a dead arm.
        Assert.Equal("Directives require HTML text context", Assert.Throws<ConfigException>(() =>
            TemplateProgram.Compile(header + "<input title='{if ok}x{end}'>", Schema)).Issues.Single().Message);
        Assert.Equal("Invalid insertion for url context", Assert.Throws<ConfigException>(() =>
            TemplateProgram.Compile(header + "<a href='/x/{title}'>go</a>", Schema)).Issues.Single().Message);
        Assert.Equal("<p>on</p>", TemplateProgram.Compile(header + "<p>{if ok}on{end}</p>", Schema).Render(Data));
    }

    [Fact]
    public void ComponentsBindTypedSlotsAndKeepParentContent()
    {
        var parts = new Dictionary<string,string> { ["panel"] = "{param text: string}<{slot body with text}>{slot footer}" };
        var layouts = new Dictionary<string,string> { ["base"] = "{block title}Base{end}" };
        const string call = "{component \"panel\" with text = title}";
        const string body = "{block body label: string}{label}{end}";
        const string footer = "{block footer}!{end}";
        TemplateProgram Compile(string text) => TemplateProgram.Compile(text, Schema, partials: parts, layouts: layouts);
        Assert.Equal("<café & tea>!", Compile(call + body + footer + "{end}").Render(Data));
        Assert.Equal("Base!", Compile("{extends \"base\"}{block title}{#parent}!{end}").Render(Data));
        foreach (var bad in new[] { body, body + body, footer + body.Replace("string", "integer"), body + footer + "{block extra}x{end}", footer + body.Replace(" label: string", "") })
            Assert.Throws<ConfigException>(() => Compile(call + bad + "{end}"));
        Assert.Throws<ConfigException>(() => Compile("{extends \"base\"}{block title}{#parent}{#parent}{end}"));
        var error = Assert.Throws<ConfigException>(() => Compile(call + "\n" + body.Replace("{label}", "{bogus}") + footer + "{end}"));
        Assert.Equal(2, error.Issues.Single().Line);
    }

    [Fact]
    public void PortableArithmeticUsesCheckedTreesAndScopedPartialBindings()
    {
        var parts = new Dictionary<string,string>
        {
            ["period"] = "{param rate: number}{let p = 1000.0 / rate}{p:.2f}",
            ["box"] = "{slot body with title}"
        };
        const string source = "{if ok && hz > 0}{include \"period\" with rate = hz}{else}off{end}";
        Assert.Equal("0.50", TemplateProgram.Compile(source, Schema, partials: parts).Render(Data));
        Assert.Contains("Finite(", TemplateCSharp.Emit(source, Schema, partials: parts));
        Assert.Contains("GetString()", TemplateCSharp.Emit("{component \"box\"}{block body text: string}{text}{end}{end}", Schema, partials: parts));
        Assert.Contains("unchecked(", TemplateCSharp.Emit("{for r in rows}{-(r.value + 1) * 2}{end}", Schema));
        Assert.Throws<ConfigException>(() => TemplateCSharp.Emit(source, Schema));
        Assert.Throws<ConfigException>(() => TemplateCSharp.Emit("{math.sqrt(hz):.2f}", Schema));
        Assert.Throws<ConfigException>(() => TemplateCSharp.Emit("{if ok}{let z = hz}{end}{z:.1f}", Schema));
    }

    [Fact]
    public void PlanTracksDependenciesAndOutputDriftWithoutWriting()
    {
        string dir = Directory.CreateTempSubdirectory("view-plan-").FullName;
        string FileAt(string name) => Path.Combine(dir, name);
        try
        {
            var manifest = FileAt("plan.json");
            string dest = FileAt("out");
            File.WriteAllText(FileAt("schema.json"), Schema.ToJsonString());
            File.WriteAllText(FileAt("input.json"), Data.Json);
            File.WriteAllText(manifest, """{"schema":"schema.json","input":"input.json","incremental":true,"outputs":[{"file":"a","template":"one.cameot"},{"file":"b","template":"two.cameot"}]}""");
            File.WriteAllText(FileAt("one.cameot"), "{indent 2 \"piece\"}");
            File.WriteAllText(FileAt("two.cameot"), "{title}");
            string dep = FileAt("piece.partial.cameot");
            File.WriteAllText(dep, "a{title}\r\n\nb");
            Assert.All(ConfigGeneration.Plan(manifest, dest), x => Assert.True(x.Changed));
            Assert.False(Directory.Exists(dest));
            Assert.Equal(2, ConfigGeneration.Generate(manifest, dest).Count);
            Assert.Equal("  acafé & tea\r\n\n  b", File.ReadAllText(Path.Combine(dest, "a")));
            Assert.All(ConfigGeneration.Plan(manifest, dest), x => Assert.True(x.Reused));
            File.WriteAllText(dep, "c");
            var plan = ConfigGeneration.Plan(manifest, dest);
            Assert.True(plan[0].Changed && plan[1].Reused);
            Assert.Contains("piece.partial.cameot", plan[0].Dependencies);
            Assert.Equal("a", Assert.Single(ConfigGeneration.Generate(manifest, dest)));
            File.WriteAllText(Path.Combine(dest, "b"), "edited");
            Assert.True(ConfigGeneration.Plan(manifest, dest)[1].Changed);
            File.WriteAllText(dep, "{bad}");
            Assert.Throws<ConfigException>(() => ConfigGeneration.Generate(manifest, dest));
            Assert.Equal("  c", File.ReadAllText(Path.Combine(dest, "a")));
            Assert.Equal("edited", File.ReadAllText(Path.Combine(dest, "b")));
            File.WriteAllText(Path.Combine(dest, ".cameo-dependencies.json"), "unrelated");
            Assert.Throws<ConfigException>(() => ConfigGeneration.Generate(manifest, dest));
            Assert.Throws<ConfigException>(() => TemplateProgram.Compile("{indent 0 \"x\"}", Schema));
            var partial = TemplateProgram.Compile("{indent 4 \"x\"}", Schema, partials: new Dictionary<string,string> { ["x"] = "a" });
            Assert.Throws<ConfigException>(() => partial.Write(Data, TextWriter.Null, maxCharacters: 4));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void CancelAfterFirstRenameRestoresOutputsAndOriginalManifest()
    {
        string dir = Directory.CreateTempSubdirectory("view-rollback-").FullName;
        string At(string name) => Path.Combine(dir, name);
        try
        {
            File.WriteAllText(At("schema.json"), Schema.ToJsonString());
            File.WriteAllText(At("input.json"), Data.Json);
            string plan = At("plan.json");
            File.WriteAllText(plan, """{"schema":"schema.json","input":"input.json","incremental":true,"outputs":[{"file":"cameo-dependencies.json","template":"first"},{"file":"b","template":"second"}]}""");
            File.WriteAllText(At("first"), "old");
            File.WriteAllText(At("second"), "before");
            ConfigGeneration.Generate(plan, dir);
            var sidecar = File.ReadAllBytes(At(".cameo-dependencies.json"));
            File.WriteAllText(At("first"), "new");
            File.WriteAllText(At("second"), "after");
            using var stop = new CancellationTokenSource();
            Assert.Throws<OperationCanceledException>(() => ConfigGeneration.Generate(plan, dir, stop.Token, name =>
            {
                Assert.Equal("new", File.ReadAllText(At(name)));
                stop.Cancel();
            }));
            Assert.Equal("old", File.ReadAllText(At("cameo-dependencies.json")));
            Assert.Equal("before", File.ReadAllText(At("b")));
            Assert.Equal(sidecar, File.ReadAllBytes(At(".cameo-dependencies.json")));
            Assert.Equal(2, ConfigGeneration.Generate(plan, dir).Count);
            Assert.All(ConfigGeneration.Plan(plan, dir), item => Assert.True(item.Reused));
            // Liquid contents must always render, even with an existing native sidecar.
            File.WriteAllText(At("second"), "{{ title }}");
            Assert.Equal("b", Assert.Single(ConfigGeneration.Generate(plan, dir)));
            var mixed = ConfigGeneration.Plan(plan, dir);
            Assert.True(mixed[0].Reused);
            Assert.False(mixed[1].Reused);
            Assert.False(mixed[1].Changed);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void PreviewLocalesAreExplicitAndDoNotLeakAcrossRenders()
    {
        const string text = "{hz:n2}|{hz:.1f}|{plural 0}one{else}other{end}|{plural 1}one{else}other{end}";
        var plan = TemplateProgram.Compile(text, Schema);
        Assert.Equal("2.000,00|2000.0|other|one", plan.RenderLocalized(Data, "de-DE"));
        Assert.EndsWith("|2000.0|one|one", plan.RenderLocalized(Data, "fr-FR"));
        Assert.Equal("2,000.00|2000.0|other|one", plan.Render(Data));
        Assert.Equal(plan.Render(Data), plan.RenderLocalized(Data, "en-US"));
        Assert.Throws<ConfigException>(() => plan.RenderLocalized(Data, "unknown"));
        Assert.Throws<ConfigException>(() => TemplateProgram.Compile("{plural title}x{end}", Schema));
        Assert.Throws<ConfigException>(() => TemplateProgram.Compile("{title:n1}", Schema));
        Assert.Throws<ConfigException>(() => TemplateCSharp.Emit(text, Schema));
        Assert.NotNull(CameoCommands.Parse(["template","preview","x","s","d","--locale"]).Error);
    }

    [Fact]
    public void LargeStreamPublishesOnlyCompleteNewFiles()
    {
        var dir = Directory.CreateTempSubdirectory();
        string At(string name) => Path.Combine(dir.FullName, name);
        try
        {
            File.WriteAllText(At("schema.json"), Schema.ToJsonString());
            File.WriteAllText(At("data.json"), Data.Json);
            // Nested loops exceed the normal four Mi character buffer with tiny input.
            var chunk = new string('x', 70000) + "µ";
            var body = string.Concat(Enumerable.Range(0, 6).Select(i => "{for r" + i + " in rows}")) +
                chunk + string.Concat(Enumerable.Repeat("{end}", 6));
            File.WriteAllText(At("large.cameot"), body);
            var doc = TemplateDocument.Load(At("large.cameot"), At("schema.json"));
            var path = At("report.txt");
            Assert.Throws<ConfigException>(() => doc.WriteNewFile(Data, path, chunk.Length * 64 - 1));
            Assert.False(File.Exists(path));
            Assert.Empty(dir.GetFiles("*.tmp"));
            Assert.Throws<OperationCanceledException>(() => doc.WriteNewFile(Data, path, cancellation: new(true)));
            Assert.False(File.Exists(path));
            string[] args = ["template","stream",At("large.cameot"),At("schema.json"),At("data.json"),path,"--limit",
                (chunk.Length * 64).ToString(System.Globalization.CultureInfo.InvariantCulture)];
            Assert.NotNull(CameoCommands.Parse([.. args.Take(7), "-1"]).Error);
            var command = Assert.IsType<CameoTemplateStreamCommand>(CameoCommands.Parse(args).Command);
            var result = CameoCommands.Execute(command, TextWriter.Null, TextWriter.Null);
            Assert.Equal(0, result.ExitCode);
            Assert.Equal(70002L * 64, new FileInfo(path).Length);
            Assert.Throws<IOException>(() => doc.WriteNewFile(Data, path));
            using var reader = File.OpenText(path);
            var buffer = new char[chunk.Length];
            for (int i = 0; i < 64; i++)
            {
                Assert.Equal(buffer.Length, reader.ReadBlock(buffer));
                Assert.Equal(chunk, new string(buffer));
            }
            Assert.Equal(-1, reader.Read());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void SeededPluralGrammarPreservesAllBranchesAndRejectsDuplicates()
    {
        // Exercise arbitrary category order and truncation with a reproducible CsCheck replay.
        Gen.Int[0, 65535].Sample(bits =>
        {
            string[] names = ["zero", "two", "few", "many"];
            var order = names.Select((name, i) => (name, rank: (bits >> (4 * i)) & 15))
                .OrderBy(x => x.rank).Select(x => x.name).ToArray();
            string branches = string.Concat(order.Select(n => "{else " + n + "}" + n));
            string prefix = "{plural count}one" + branches;
            string valid = prefix + "{else}other{end}";
            var node = Assert.Single(TemplateSyntax.Parse(valid));
            Assert.Equal(order.Append(""), node.Alternatives.Select(a => a.Token.Text));
            Assert.Throws<ConfigException>(() => TemplateSyntax.Parse(prefix + "{else " + order[bits % 4] + "}{end}"));
            Assert.Throws<ConfigException>(() => TemplateSyntax.Parse(valid[..(valid.Length - 1 - bits % 4)]));
        }, iter: 512, threads: 1, seed: Properties.Prop.Seeds.CsCheckSeed);
    }

    [Fact]
    public void IntegerCardinalsUseExplicitLocaleAndFallback()
    {
        const string all = "{plural r.value}one{else zero}zero{else two}two{else few}few{else many}many{else}other{end}";
        const string view = "{for r in rows}" + all + "{#between},{end}";
        var plan = TemplateProgram.Compile(view, Schema);
        var counts = new long[] { 0, 1, -2, 3, 10, 11, 12, 14, 21, 22, 100, 101, 1000000 };
        var model = CameoConfig.Resolve(Schema, ConfigSource.Parse(System.Text.Json.JsonSerializer.Serialize(
            new { title = "A", hz = 1, ok = true, rows = counts.Select(value => new { value }) })));
        Assert.Equal("zero,one,two,few,few,many,many,many,many,many,other,other,other", plan.RenderLocalized(model, "ar-EG"));
        Assert.Equal("many,one,few,few,many,many,many,many,one,few,many,one,many", plan.RenderLocalized(model, "ru-RU"));
        Assert.Equal("many,one,few,few,many,many,many,many,many,few,many,many,many", plan.RenderLocalized(model, "pl-PL"));
        Assert.All(plan.RenderLocalized(model, "ja-JP").Split(','), word => Assert.Equal("other", word));
        foreach (string locale in new[] { "fr-FR", "es-ES", "it-IT" })
            Assert.EndsWith(",many", plan.RenderLocalized(model, locale));
        // Include each interval boundary and neighboring residues for mutation checks.
        long[] edges = [2, 4, 5, 9, 13, 15, 23, 24, 25, -101, -111, -112, 1000001];
        var edgeModel = CameoConfig.Resolve(Schema, ConfigSource.Parse(System.Text.Json.JsonSerializer.Serialize(
            new { title = "B", hz = 1, ok = true, rows = edges.Select(value => new { value }) })));
        Assert.Equal("few,few,many,many,many,many,few,few,many,one,many,many,one", plan.RenderLocalized(edgeModel, "ru-RU"));
        Assert.Equal("two,few,few,few,many,many,many,many,many,other,many,many,other", plan.RenderLocalized(edgeModel, "ar-EG"));
        Assert.Equal("one,one,other,other,other,other,other,other,other,other,other,other,many", plan.RenderLocalized(model, "fr-FR"));
        Assert.StartsWith("other,one,", plan.RenderLocalized(model, "it-IT"));
        // en-GB is a real host culture, so this checks the explicit allowlist itself.
        var issue = Assert.Throws<ConfigException>(() => plan.RenderLocalized(model, "en-GB"));
        Assert.Equal("Unsupported template locale", Assert.Single(issue.Issues).Message);
        var signed = CameoConfig.Resolve(Schema, ConfigSource.Parse("""
            {"title":"signed","hz":1,"ok":false,"rows":[{"value":-1},{"value":-4},{"value":-100}]}
            """));
        Assert.Equal("one,other,other", plan.Render(signed));
        Assert.Equal("one,few,other", plan.RenderLocalized(signed, "ar-EG"));
        Assert.Equal("one,few,many", plan.RenderLocalized(signed, "pl-PL"));
        Assert.Equal("other,other,other", plan.RenderLocalized(signed, "ja-JP"));
        Assert.Equal("fallback", TemplateProgram.Compile("{plural 2}a{else}fallback{end}", Schema).RenderLocalized(model, "ar-EG"));
        Assert.Throws<ConfigException>(() => TemplateCSharp.Emit(view, Schema));
        Assert.Throws<ConfigException>(() => TemplateJavaScript.Emit(view, Schema));
        foreach (var bad in new[] { "{else few}{else few}", "{else one}", "{else}{else two}", "{else typo}" })
            Assert.Throws<ConfigException>(() => TemplateSyntax.Parse("{plural 1}x" + bad + "{end}"));
    }

    [Fact]
    public void BrowserTargetRestrictsTheProjectionAndNeverSplicesData()
    {
        const string source = "{title}{for i, r in rows}{i}={r.value}{#between}, {else}empty{end}";
        string code = TemplateJavaScript.Emit(source, Schema);
        Assert.Contains("Number.isSafeInteger", code);
        Assert.Contains("read(model, \"title\")", code);
        Assert.DoesNotContain("café", code);
        const string view = "{let label = title}{label}{for r in rows}{plural r.value}unit{else}units{end}{end}";
        Assert.Contains("Math.abs(", TemplateJavaScript.Emit(view, Schema));
        Assert.Contains("is 1 or -1", TemplateCSharp.Emit(view, Schema));
        Assert.Throws<ConfigException>(() => TemplateJavaScript.Emit("{if ok}{let x = title}{end}{x}", Schema));
        Assert.Equal(code, TemplateJavaScript.Emit(source, Schema));
        foreach (var bad in new[] { "{hz}", "{rows}", "{title:url}", "{if ok}yes{else}{hz + 2}{end}",
            "{let x = hz}", "#!cameo-html\n{title}", "{{ title }}" })
            Assert.Throws<ConfigException>(() => TemplateJavaScript.Emit(bad, Schema));
        Assert.NotNull(CameoCommands.Parse(["template","emit-js","file"]).Error);
        Assert.IsType<CameoTemplateEmitJsCommand>(CameoCommands.Parse(["template","emit-js","file","schema"]).Command);
    }

    private static JsonObject Schema => JsonNode.Parse("""
        {"type":"object","properties":{"title":{"type":"string"},"hz":{"type":"number"},"ok":{"type":"boolean"},
         "rows":{"type":"array","items":{"type":"object","properties":{"value":{"type":"integer"}}}}}}
        """)!.AsObject();

    private static CameoConfig Data => CameoConfig.Resolve(Schema, ConfigSource.Parse("""
        {"title":"café & tea","hz":2000,"ok":true,"rows":[{"value":3},{"value":5}]}
        """));

    [Fact]
    public void NativeArithmeticUsesCheckedCameoAndReportsTemplateLines()
    {
        var program = TemplateProgram.Compile("Title: {title}\n{1000.0 / hz:.3f} ms", Schema);
        Assert.Equal("Title: café & tea\n0.500 ms", program.Render(Data));
        var ex = Assert.Throws<ConfigException>(() => TemplateProgram.Compile("Header\n{missing + 1}", Schema));
        Assert.Equal(2, ex.Issues.Single().Line);
        Assert.Throws<ConfigException>(() => TemplateProgram.Compile("{1; print(2)}", Schema));
        // Exercise each reservation independently, before compiler diagnostics can mask it.
        foreach (var source in new[] { "{__ctData}", "{1 // comment}" })
        {
            var error = Assert.Throws<ConfigException>(() => TemplateProgram.Compile(source, Schema));
            Assert.Equal("Reserved template expression", error.Issues.Single().Message);
        }
        // Colons inside string literals must survive numeric format detection.
        Assert.Equal("a:b", TemplateProgram.Compile("{\"a:b\"}", Schema).Render(Data));
    }

    [Fact]
    public void BlocksHaveIndependentSourceMaps()
    {
        var tree = TemplateSyntax.Parse("{if ok}\n{for x in xs}{x}{end}{else if ready}yes{else}no{end}");
        Assert.Equal(2, tree[0].Alternatives.Length);
        Assert.Equal(2, tree[0].Body[1].Body[0].Token.Line);
        foreach (string invalid in new[] { "{end}", "{else}", "{if ok}{else}{else}{end}", "{for x in xs}{else if ok}{end}", "{if x}{end y}" })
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
