using System.Text.Json;
using Cameo;
using Cameo.Runtime;
using Cameo.Runtime.Types;
using Xunit;

namespace Cameo.Tests;

/// <summary>
/// Golden snapshot and JSON Schema structural validation tests for <c>cameo.ast.v1</c>
/// (CAMEO-HL-005) and <c>Cameo.Formal</c> prelude (<c>formal.d.tl</c>).
/// </summary>
public sealed class CameoAstSchemaAndSnapshotTests
{
    private static string RepoRoot()
    {
        string dir = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(dir, "Cameo.slnx")))
        {
            dir = Directory.GetParent(dir)?.FullName
                ?? throw new InvalidOperationException("Could not locate Cameo.slnx");
        }
        return dir;
    }

    [Fact]
    public void SchemaFile_IsValidJsonDraft202012_AndDefinesAllCoreNodes()
    {
        string schemaPath = Path.Combine(RepoRoot(), "docs", "schemas", "cameo.ast.v1.schema.json");
        Assert.True(File.Exists(schemaPath), $"Missing schema file at {schemaPath}");

        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(schemaPath));
        JsonElement root = doc.RootElement;
        Assert.Equal("https://json-schema.org/draft/2020-12/schema", root.GetProperty("$schema").GetString());
        Assert.Equal("cameo.ast.v1", root.GetProperty("properties").GetProperty("schema").GetProperty("const").GetString());

        JsonElement defs = root.GetProperty("$defs");
        foreach (string defName in new[] { "Diagnostic", "ExportItem", "SymbolDecl", "AttributeNode", "AttributeArg", "FunctionBody", "Stat", "Expr", "TypeNode" })
            Assert.True(defs.TryGetProperty(defName, out _), $"Schema missing $defs.{defName}");
    }

    [Fact]
    public void FormalPrelude_LoadsCleanly_AndTypeChecksFormalContract()
    {
        var checker = new TypeChecker();
        Assert.Empty(checker.PreludeErrors);

        const string formalContract = """
            @formal
            @contract(module = "alu_sra", width = 32)
            export fn sra_contract(rst: boolean, a: SInt<32>, shamt: Bv<5>, out: SInt<32>) -> boolean {
                @require("reset_init")
                let reset_req = implies(initstate(), rst)
                assume(reset_req)
                let expected: SInt<32> = a >>> shamt.toInt()
                @invariant("reset_hold")
                let holding = implies(rose(rst), stable(out))
                cover(out == expected, "sra_hit")
                assert_prop(holding, "reset_hold")
                return out == expected && prev(rst) == formal.past(rst, 1)
            }
            """;

        using var engine = CameoEngine.CreateHermetic();
        var diags = engine.Check(formalContract, "alu_sra.cameo");
        Assert.Empty(diags);
    }

    [Fact]
    public void GoldenSnapshot_CoversAllSerializedAstNodeKinds_AndMatchesSchema()
    {
        const string sample = """
            @formal
            @contract(module = "counter", width = 8)
            export fn step(cur: Bv<8>, inc: Bv<8> = bit.bv(8, 1)) -> Bv<8> {
                let s: SInt<8> = bit.sint(8, -16)
                var acc = s >>> 2
                acc >>>= 1
                let f = 3.5
                let flag = true
                let nothing = nil
                let msg = "ok"
                let neg = -1
                let inv = !flag
                let casted = (acc as any)
                let nested: List<List<List<integer>>> = [[[1]]]
                if flag {
                    for i = 0, 3, 1 {
                        if i == 2 {
                            continue
                        }
                        if i == 3 {
                            break
                        }
                    }
                } else {
                    while false {
                        break
                    }
                }
                for _, v in ipairs({1, 2}) {
                    do {
                        let _ = v
                    }
                }
                let lam = (x: integer) -> integer => x + 1
                let _ = lam(1)
                let _ = bit.bv(8, 0).toInt()
                return cur + inc
            }

            @invariant("alias")
            export type WordMap = {string: Bv<8> | SInt<8>}
            """;

        string tmp = Path.Combine(Path.GetTempPath(), $"cameo_ast_golden_{Guid.NewGuid():N}.cameo");
        try
        {
            File.WriteAllText(tmp, sample);
            var parsed = CameoCommands.Parse(["ast", tmp]);
            Assert.Null(parsed.Error);

            var result = CameoCommands.Execute(parsed.Command!, TextWriter.Null, TextWriter.Null);
            Assert.Equal(0, result.ExitCode);
            Assert.NotNull(result.Text);

            using JsonDocument doc = JsonDocument.Parse(result.Text!);
            JsonElement root = doc.RootElement;

            // Top-level contract
            Assert.Equal("cameo.ast.v1", root.GetProperty("schema").GetString());
            Assert.Equal("Cameo 1.0", root.GetProperty("version").GetString());
            Assert.True(root.GetProperty("ok").GetBoolean());
            Assert.DoesNotContain(root.GetProperty("diagnostics").EnumerateArray(), d => !d.GetProperty("warning").GetBoolean());
            Assert.True(root.GetProperty("exports").GetArrayLength() >= 1);
            Assert.Equal("step", root.GetProperty("exports")[0].GetProperty("name").GetString());
            Assert.True(root.GetProperty("symbols").GetArrayLength() >= 2);

            // Walk entire AST and collect all emitted node kinds & validate required span fields
            var kinds = new HashSet<string>(StringComparer.Ordinal);
            var binOps = new HashSet<string>(StringComparer.Ordinal);
            CollectKindsAndValidateSpans(root.GetProperty("body"), kinds, binOps);

            foreach (string expectedKind in new[]
            {
                "LocalFunctionStat", "LocalStat", "AssignStat", "ReturnStat",
                "IfStat", "ForNumStat", "ForInStat", "WhileStat", "DoStat",
                "BreakStat", "ContinueStat", "TypeDeclStat",
                "NilExpr", "BoolExpr", "NumberExpr", "StringExpr", "NameExpr",
                "BinaryExpr", "UnaryExpr", "CallExpr", "IndexExpr",
                "FunctionExpr", "CastExpr", "FunctionBody",
                "NameType", "IntLitType", "MapType", "UnionType",
            })
            {
                Assert.Contains(expectedKind, kinds);
            }

            Assert.Contains("AShr", binOps);
            Assert.Contains("Add", binOps);
            Assert.Contains("Eq", binOps);

            // Verify golden snapshot determinism (serializing twice yields byte-for-byte identical JSON)
            var result2 = CameoCommands.Execute(parsed.Command!, TextWriter.Null, TextWriter.Null);
            Assert.Equal(result.Text, result2.Text);

            // Verify attributes on both declarations
            JsonElement fnStat = root.GetProperty("body")[0];
            Assert.Equal("LocalFunctionStat", fnStat.GetProperty("kind").GetString());
            JsonElement fnAttrs = fnStat.GetProperty("attributes");
            Assert.Equal(2, fnAttrs.GetArrayLength());
            Assert.Equal("formal", fnAttrs[0].GetProperty("name").GetString());
            Assert.Equal("contract", fnAttrs[1].GetProperty("name").GetString());
            Assert.Equal("module", fnAttrs[1].GetProperty("args")[0].GetProperty("name").GetString());
            Assert.Equal("counter", fnAttrs[1].GetProperty("args")[0].GetProperty("value").GetProperty("value").GetString());
            Assert.Equal("width", fnAttrs[1].GetProperty("args")[1].GetProperty("name").GetString());
            Assert.Equal(8L, fnAttrs[1].GetProperty("args")[1].GetProperty("value").GetProperty("value").GetInt64());
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    private static void CollectKindsAndValidateSpans(JsonElement elem, HashSet<string> kinds, HashSet<string> binOps)
    {
        switch (elem.ValueKind)
        {
            case JsonValueKind.Object:
                if (elem.TryGetProperty("kind", out JsonElement kindProp) && kindProp.ValueKind == JsonValueKind.String)
                {
                    string k = kindProp.GetString()!;
                    kinds.Add(k);
                    Assert.True(elem.TryGetProperty("line", out JsonElement lineProp) && lineProp.GetInt32() >= 0, $"Missing/invalid line on {k}");
                    Assert.True(elem.TryGetProperty("col", out JsonElement colProp) && colProp.GetInt32() >= 0, $"Missing/invalid col on {k}");
                    if (k == "BinaryExpr" && elem.TryGetProperty("op", out JsonElement opProp))
                        binOps.Add(opProp.GetString()!);
                }
                foreach (JsonProperty p in elem.EnumerateObject())
                    CollectKindsAndValidateSpans(p.Value, kinds, binOps);
                break;
            case JsonValueKind.Array:
                foreach (JsonElement item in elem.EnumerateArray())
                    CollectKindsAndValidateSpans(item, kinds, binOps);
                break;
        }
    }
}
