using Cameo;
using Cameo.Jaq;
using Cameo.Runtime;
using Cameo.Runtime.Stdlib;
using Cameo.Runtime.Vm;
using Xunit;

namespace Cameo.Jaq.Tests;

public sealed class CameoJaqTests
{
    [Fact]
    public void Compiled_filter_reuse_queryJson_eval_and_first_work_with_type_checking()
    {
        using var engine = new CameoEngine();
        JaqLibrary.Enable(engine.Runtime);

        const string src = """
            let f = jaq.compile(".items[] | select(.price < 20) | .name").value()
            let jsonText = '{"items":[{"name":"pen","price":5},{"name":"bag","price":50},{"name":"pad","price":12}]}'
            let names = f.queryJson(jsonText).value()
            let first = f.firstJson(jsonText).value()
            let evaled = f.eval({ items = [{ name = "cup", price = 8 }, { name = "lamp", price = 40 }] }).value()
            let firstVal = f.first({ items = [{ name = "box", price = 2 }] }).value()
            return names.len(), names.get(0), names.get(1), first, evaled.len(), evaled.get(0), firstVal, f.code()
            """;

        Assert.Empty(engine.Check(src));
        Value[] r = engine.RunString(src);
        Assert.Equal(2, r[0].I);
        Assert.Equal("pen", r[1].ToText());
        Assert.Equal("pad", r[2].ToText());
        Assert.Equal("pen", r[3].ToText());
        Assert.Equal(1, r[4].I);
        Assert.Equal("cup", r[5].ToText());
        Assert.Equal("box", r[6].ToText());
        Assert.Contains("select(.price < 20)", r[7].ToText());
    }

    [Fact]
    public void Linq_and_tensor_libraries_work_with_Cameo_FloatArray()
    {
        using var engine = CameoEngine.CreateHermetic();
        JaqLibrary.Enable(engine.Runtime, new JaqLibraryOptions { DefaultLinq = true, DefaultTensor = true });

        const string src = """
            let q = FloatArray.from([1.0, 0.0, 0.0])
            let docs = [
                { id = "a", emb = FloatArray.from([1.0, 0.0, 0.0]) },
                { id = "b", emb = FloatArray.from([0.0, 1.0, 0.0]) },
                { id = "c", emb = FloatArray.from([0.9, 0.1, 0.0]) }
            ]
            let f = jaq.compile("map({id, score: (.emb | tcosine_similarity($q))}) | order_by_desc(.score) | take(2) | map(.id)", { vars = { q = q } }).value()
            let top = f.first(docs).value()
            return top
            """;

        Assert.Empty(engine.Check(src));
        Value[] r = engine.RunString(src);
        var list = Assert.IsType<LuaList>(r[0].O);
        Assert.Equal(["a", "c"], list.Items.Select(x => x.ToText()).ToArray());
    }

    [Fact]
    public void Shape_schema_and_formats_round_trip()
    {
        using var engine = CameoEngine.CreateHermetic();
        JaqLibrary.Enable(engine.Runtime);

        const string src = """
            let payload = '{"users":[{"id":1,"name":"Ada"},{"id":2,"name":"Bob"},{"id":3,"name":"Grace"}]}'
            let shaped = jaq.shape(payload, ".users[] | {id, name}", { maxOutputs = 2 })
            let schema = jaq.schema(payload).value()
            let yamlDocs = jaq.fromYaml("name: Cameo\ncount: 3\n").value()
            let yamlOut = jaq.toYaml(yamlDocs.get(0)).value()
            let tomlDoc = jaq.fromToml("title = \"demo\"\n[db]\nport = 5432\n").value()
            let tomlOut = jaq.toToml(tomlDoc).value()
            let xmlDocs = jaq.fromXml("<item id=\"1\">ok</item>").value()
            let xmlOut = jaq.toXml(xmlDocs.get(0)).value()
            return shaped.outputCount, shaped.truncated, shaped.json, schema, yamlOut, tomlOut, xmlOut
            """;

        Assert.Empty(engine.Check(src));
        Value[] r = engine.RunString(src);
        Assert.Equal(2, r[0].I);
        Assert.True(r[1].AsBool);
        Assert.Contains("\"Ada\"", r[2].ToText());
        Assert.Contains("\"users\"", r[3].ToText());
        Assert.Contains("Cameo", r[4].ToText());
        Assert.Contains("5432", r[5].ToText());
        Assert.Contains("<item", r[6].ToText());
    }

    [Fact]
    public void Hermetic_mode_sandboxes_env_imports_queryFile_freezes_module_and_transfers_filter_across_workers()
    {
        using var engine = CameoEngine.CreateHermetic(typeCheck: false);
        JaqLibrary.Enable(engine.Runtime);

        Value[] r = engine.RunString("""
            let noQueryFile = jaq.queryFile == nil
            let envRes = jaq.queryJson("null", "$ENV").value().get(0)
            let envIsEmpty = next(envRes) == nil
            let importErr = jaq.compile('import "foo" as f; .').isErr()
            let okMut, errMut = pcall(() => { jaq.compile = () => nil })
            let f = jaq.compile(". * 2").value()
            let results = parallel.map([1, 2, 3, 4], (x) => f.first(x).value())
            return noQueryFile, envIsEmpty, importErr, okMut, tostring(errMut), results
            """);

        Assert.True(r[0].AsBool);
        Assert.True(r[1].AsBool);
        Assert.True(r[2].AsBool);
        Assert.False(r[3].AsBool);
        Assert.Contains("frozen", r[4].ToText(), StringComparison.OrdinalIgnoreCase);
        var list = Assert.IsType<LuaList>(r[5].O);
        Assert.Equal([2L, 4L, 6L, 8L], list.Items.Select(x => x.I).ToArray());
    }

    [Fact]
    public void QueryFile_enforces_FilePolicy()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"cameo-jaq-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            string allowedFile = Path.Combine(tmp, "allowed.json");
            File.WriteAllText(allowedFile, """{"n": 42}""");

            using var allowedEngine = new CameoEngine(new CameoRuntimeOptions
            {
                FilePolicy = new FilePolicy([new FileRule(tmp, allowWrite: false)]),
            });
            JaqLibrary.Enable(allowedEngine.Runtime);
            allowedEngine.DefineValue("path", allowedFile);
            Value[] okRes = allowedEngine.RunString("""return jaq.queryFile(path, ".n").value().get(0)""");
            Assert.Equal(42, okRes[0].I);

            using var deniedEngine = new CameoEngine(new CameoRuntimeOptions
            {
                FilePolicy = FilePolicy.DenyAll,
            });
            JaqLibrary.Enable(deniedEngine.Runtime);
            deniedEngine.DefineValue("path", allowedFile);
            Value[] deniedRes = deniedEngine.RunString("""return jaq.queryFile(path, ".n").isErr()""");
            Assert.True(deniedRes[0].AsBool);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void MaxSteps_budget_aborts_runaway_jaq_query()
    {
        using var engine = CameoEngine.CreateHermetic(maxSteps: 50);
        JaqLibrary.Enable(engine.Runtime);
        var outcome = engine.TryRunString("""return jaq.queryJson("null", "[range(0; 100000)] | length")""");
        Assert.True(outcome is RunAborted { Reason: AbortReason.StepLimit }, $"Expected StepLimit abort, got {outcome}");
    }
}
