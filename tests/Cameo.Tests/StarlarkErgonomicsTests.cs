using Cameo;
using Cameo.Embed;
using Cameo.Runtime.Vm;
using CsCheck;
using Xunit;

namespace Cameo.Tests;

public sealed class StarlarkErgonomicsTests
{
    [Fact]
    public void Default_parameter_values_and_named_arguments_work_across_functions_methods_and_host_interop()
    {
        using var engine = CameoEngine.CreateHermetic();
        engine.Register("scale", (double value, double factor = 2.0, double offset = 0.0) => value * factor + offset);

        Value[] res = engine.RunString("""
            fn build(name: string, retries: integer = 3, strict = true, tag: string = "dev") -> string {
                return $"{name}:r={retries}:s={strict}:t={tag}"
            }

            // Default referencing an earlier parameter (even when captured by a closure)
            fn makeAdder(base: integer, step: integer = base * 2) -> fn(integer) -> integer {
                return (x: integer) -> integer => base + step + x
            }

            record Config {
                prefix: string
                fn format(label: string, upper: boolean = false, sep: string = ":") -> string {
                    var body = label
                    if upper { body = label.upper() }
                    return $"{self.prefix}{sep}{body}"
                }
            }

            let c = Config { prefix = "sys" }
            let a = build("app")
            let b = build("app", tag = "prod", strict = false)
            let d = build(tag = "ci", name = "svc", retries = 5)
            let adder = makeAdder(10)
            let host1 = scale(5.0, offset = 1.5)
            let host2 = scale(offset = 10.0, factor = 3.0, value = 4.0)
            let meth = c.format("boot", sep = "/", upper = true)
            return a, b, d, adder(1), host1, host2, meth
            """);

        Assert.Equal("app:r=3:s=true:t=dev", res[0].AsString);
        Assert.Equal("app:r=3:s=false:t=prod", res[1].AsString);
        Assert.Equal("svc:r=5:s=true:t=ci", res[2].AsString);
        Assert.Equal(31L, res[3].I);
        Assert.Equal(11.5, res[4].AsDouble, 6);
        Assert.Equal(22.0, res[5].AsDouble, 6);
        Assert.Equal("sys/BOOT", res[6].AsString);
    }

    [Fact]
    public void Named_arguments_and_defaults_report_static_errors()
    {
        using var engine = CameoEngine.CreateHermetic();

        // Unknown named argument
        var d1 = engine.Check("""
            fn f(a: integer, b: integer = 1) -> integer { return a + b }
            let x = f(1, nope = 2)
            """);
        Assert.Contains(d1, d => d.Message.Contains("unknown named argument 'nope'"));

        // Duplicate argument (positional + named)
        var d2 = engine.Check("""
            fn f(a: integer, b: integer = 1) -> integer { return a + b }
            let x = f(1, a = 2)
            """);
        Assert.Contains(d2, d => d.Message.Contains("duplicate argument for parameter 'a'"));

        // Missing required parameter when named arg comes after
        var d3 = engine.Check("""
            fn f(a: integer, b: integer, c: integer = 1) -> integer { return a + b + c }
            let x = f(1, c = 5)
            """);
        Assert.Contains(d3, d => d.Message.Contains("missing required argument for parameter 'b'"));

        // Mismatched default value type
        var d4 = engine.Check("""
            fn f(a: integer = "bad") -> integer { return a }
            """);
        Assert.NotEmpty(d4);

        // Positional after named (syntax error)
        var d5 = engine.Check("""
            fn f(a: integer, b: integer) -> integer { return a + b }
            let x = f(a = 1, 2)
            """);
        Assert.Contains(d5, d => d.Message.Contains("positional argument cannot follow a named argument"));
    }

    [Fact]
    public void A_call_may_end_with_a_comma()
    {
        using var engine = CameoEngine.CreateHermetic();
        const string code = """
            fn f(a: integer, b: integer = 1) -> integer { return a + b }
            let x = f(
                1,
                b = 2,
            )
            let y = f(1, 2,)
            """;
        Assert.Empty(engine.Check(code));
        // A comma alone is still a mistake.
        Assert.NotEmpty(engine.Check(code + "\nlet z = f(,)"));
    }

    [Fact]
    public void Set_literals_algebra_freezing_iteration_guard_and_parallel_map_work()
    {
        using var engine = CameoEngine.CreateHermetic();
        Value[] res = engine.RunString("""
            let a = #[1, 2, 3, 2]
            let b = #[3, 4, 5]
            let u = a | b
            let inter = a & b
            let diff = a - b
            let sameOrderless = #[3, 1, 2] == a
            let sub = #[1, 3].isSubset(a)
            let emptySet: Set<string> = #[]
            let sq = #[x * x for x in [1, 2, 3, 2] if x >= 2]

            let mutSet = #[10, 20]
            let okIterMut, errIterMut = pcall(() => {
                for v in mutSet {
                    mutSet.add(99)
                }
            })

            freeze(u)
            let okFreezeMut, errFreezeMut = pcall(() => { u.add(99) })
            let mapped = parallel.map(u, (x: integer) -> integer => x * 10)
            return a.len(), json.encode(u), json.encode(inter), json.encode(diff),
                   sameOrderless, sub, emptySet.isEmpty(), json.encode(sq),
                   okIterMut, tostring(errIterMut), okFreezeMut, tostring(errFreezeMut),
                   json.encode(mapped), tostring(inter)
            """);

        Assert.Equal(3L, res[0].I);
        Assert.Equal("[1,2,3,4,5]", res[1].AsString);
        Assert.Equal("[3]", res[2].AsString);
        Assert.Equal("[1,2]", res[3].AsString);
        Assert.True(res[4].AsBool);
        Assert.True(res[5].AsBool);
        Assert.True(res[6].AsBool);
        Assert.Equal("[4,9]", res[7].AsString);
        Assert.False(res[8].AsBool);
        Assert.Contains("modified during iteration", res[9].AsString, StringComparison.OrdinalIgnoreCase);
        Assert.False(res[10].AsBool);
        Assert.Contains("frozen", res[11].AsString, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("[10,20,30,40,50]", res[12].AsString);
        Assert.Equal("#[3]", res[13].AsString);
    }

    [Fact]
    public void Dict_literals_comprehensions_multi_clause_comprehensions_in_slicing_and_operators_work()
    {
        using var engine = CameoEngine.CreateHermetic();
        Value[] res = engine.RunString("""
            let base = #{ "a": 1, "b": 2 }
            let extra = #{ "b": 20, "c": 3 }
            let merged = base | extra
            let nested = #{ "inner": #{ "k": 42 } }
            let emptyDict: Dict<string, integer> = #{}

            // Dict comprehension
            let squares = #{ x: x * x for x in [1, 2, 3, 4] if x % 2 == 0 }

            // Multi-clause list comprehension
            let pairs = [a * 10 + b for a in [1, 2] for b in [3, 4] if a + b != 5]

            // Membership operators: in / !in
            let inList = 2 in [1, 2, 3]
            let notInList = 9 !in [1, 2, 3]
            let inDict = "b" in merged
            let notInDict = "z" !in merged
            let inSet = "x" in #["x", "y"]
            let inStr = "meo" in "cameo"
            let notInStr = "xyz" !in "cameo"

            // Slicing: 0-based half-open [start:end]
            let xs = [10, 20, 30, 40, 50]
            let s1 = xs[1:4]
            let s2 = xs[:2]
            let s3 = xs[3:]
            let s4 = xs[:]
            let s5 = xs[-2:]
            let strSlice = "abcdef"[1:5]

            // List concatenation
            let cat = [1, 2] + [3, 4]

            return merged.get("a"), merged.get("b"), merged.get("c"),
                   nested.get("inner").get("k"), emptyDict.isEmpty(),
                   squares.get(2), squares.get(4), squares.len(),
                   json.encode(pairs),
                   inList && notInList && inDict && notInDict && inSet && inStr && notInStr,
                   json.encode(s1), json.encode(s2), json.encode(s3), json.encode(s4), json.encode(s5),
                   strSlice, json.encode(cat)
            """);

        Assert.Equal(1L, res[0].I);
        Assert.Equal(20L, res[1].I);
        Assert.Equal(3L, res[2].I);
        Assert.Equal(42L, res[3].I);
        Assert.True(res[4].AsBool);
        Assert.Equal(4L, res[5].I);
        Assert.Equal(16L, res[6].I);
        Assert.Equal(2L, res[7].I);
        Assert.Equal("[13,24]", res[8].AsString);
        Assert.True(res[9].AsBool);
        Assert.Equal("[20,30,40]", res[10].AsString);
        Assert.Equal("[10,20]", res[11].AsString);
        Assert.Equal("[40,50]", res[12].AsString);
        Assert.Equal("[10,20,30,40,50]", res[13].AsString);
        Assert.Equal("[40,50]", res[14].AsString);
        Assert.Equal("bcde", res[15].AsString);
        Assert.Equal("[1,2,3,4]", res[16].AsString);
    }

    [Fact]
    public void Cameo_embed_rejects_dynamic_set_dict_and_slice_literals()
    {
        var r1 = EmbedCompiler.Compile("let d = #{ \"a\": 1 }\nreturn 0");
        Assert.False(r1.Success);
        Assert.Contains(r1.Diagnostics, d => d.Code == "CAMEOEMB001");

        var r2 = EmbedCompiler.Compile("let s = #[1, 2]\nreturn 0");
        Assert.False(r2.Success);
        Assert.Contains(r2.Diagnostics, d => d.Code == "CAMEOEMB001");

        var r3 = EmbedCompiler.Compile("let a = {1, 2, 3}\nlet b = a[1:2]\nreturn 0");
        Assert.False(r3.Success);
        Assert.Contains(r3.Diagnostics, d => d.Code == "CAMEOEMB001");
    }

    [Fact]
    public void Property_set_algebra_laws_hold()
    {
        Gen.Int[-10, 10].Array[0, 6].Select(
            Gen.Int[-10, 10].Array[0, 6],
            Gen.Int[-10, 10].Array[0, 6]
        ).Sample((a, b, c) =>
        {
            string sa = string.Join(", ", a);
            string sb = string.Join(", ", b);
            string sc = string.Join(", ", c);
            using var engine = CameoEngine.CreateHermetic();
            Value[] res = engine.RunString($$"""
                let A: Set<integer> = #[{{sa}}]
                let B: Set<integer> = #[{{sb}}]
                let C: Set<integer> = #[{{sc}}]
                let commUnion = (A | B) == (B | A)
                let commInter = (A & B) == (B & A)
                let assocUnion = ((A | B) | C) == (A | (B | C))
                let dist = (A & (B | C)) == ((A & B) | (A & C))
                let diffPartition = ((A - B) | (A & B)) == A
                return commUnion && commInter && assocUnion && dist && diffPartition
                """);
            Assert.True(res[0].AsBool);
        }, iter: 40, threads: 1);
    }

    [Fact]
    public void Zero_based_indexing_and_half_open_slicing_across_List_FloatArray_and_Tuple()
    {
        using var engine = CameoEngine.CreateHermetic();
        Value[] res = engine.RunString("""
            let xs: List<integer> = [10, 20, 30, 40]
            xs.insert(0, 5)
            let removed = xs.remove(2)
            let idx30 = xs.indexOf(30)
            let [a0, a1] = xs
            let en = xs.enumerate()
            let firstPair = en[0]
            let fa = FloatArray.from([1.0, 2.0, 3.0, 4.0, 5.0])
            let faSlice = fa[1:4]
            let faMin, faMinAt = fa.min()
            let faMax, faMaxAt = fa.max()
            let tup: {string, integer} = {"k", 99}
            return xs[0], removed, idx30, a0, a1,
                   firstPair[0], firstPair[1],
                   fa[0], #faSlice, faSlice[0], faSlice[2],
                   faMinAt, faMaxAt,
                   tup[0], tup[1]
            """);

        Assert.Equal(5L, res[0].I);
        Assert.Equal(20L, res[1].I);
        Assert.Equal(2L, res[2].I);
        Assert.Equal(5L, res[3].I);
        Assert.Equal(10L, res[4].I);
        Assert.Equal(0L, res[5].I);
        Assert.Equal(5L, res[6].I);
        Assert.Equal(1.0, res[7].N, 6);
        Assert.Equal(3L, res[8].I);
        Assert.Equal(2.0, res[9].N, 6);
        Assert.Equal(4.0, res[10].N, 6);
        Assert.Equal(0L, res[11].I);
        Assert.Equal(4L, res[12].I);
        Assert.Equal("k", res[13].AsString);
        Assert.Equal(99L, res[14].I);
    }
}
