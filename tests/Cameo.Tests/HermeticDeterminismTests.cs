using Cameo;
using Cameo.Runtime.Vm;
using CsCheck;
using Xunit;

namespace Cameo.Tests;

public sealed class HermeticDeterminismTests
{
    [Fact]
    public void Hermetic_tostring_never_emits_object_hashes_and_formats_records_deterministically()
    {
        const string src = """
            record Point {
                x: integer
                y: integer
                fn sum() -> integer { return self.x + self.y }
            }
            fn helper(v: integer) -> integer { return v + 1 }
            let p = Point { x = 3, y = 4 }
            let raw = { a = 1 }
            return tostring(p), tostring(raw), tostring(helper), tostring(print)
            """;

        using var e1 = CameoEngine.CreateHermetic();
        using var e2 = CameoEngine.CreateHermetic();
        Value[] r1 = e1.RunString(src);
        Value[] r2 = e2.RunString(src);

        Assert.Equal("Point { x = 3, y = 4 }", r1[0].AsString);
        Assert.Equal("<table>", r1[1].AsString);
        Assert.StartsWith("<function", r1[2].AsString);
        Assert.Equal("<function print>", r1[3].AsString);

        for (int i = 0; i < r1.Length; i++)
        {
            Assert.Equal(r1[i].AsString, r2[i].AsString);
            Assert.DoesNotContain("0x", r1[i].AsString, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Hermetic_mode_freezes_stdlib_modules_and_omits_load_setmetatable_collectgarbage()
    {
        using var engine = CameoEngine.CreateHermetic(typeCheck: false);
        Value[] res = engine.RunString("""
            let noLoad = load == nil
            let noLoadstring = loadstring == nil
            let noSetMeta = setmetatable == nil
            let noGc = collectgarbage == nil
            let okMath, eMath = pcall(() => { math.abs = () => 0 })
            let okStr, eStr = pcall(() => { string.upper = () => "" })
            let okList, eList = pcall(() => { List.new = () => nil })
            let okUnits, eUnits = pcall(() => { units.qty = () => nil })
            let okSafe, eSafe = pcall(() => { safenum.dec64 = () => nil })
            let okG, eG = pcall(() => { _G.math = 123 })
            let okPkg, ePkg = pcall(() => { package.searchers[1] = () => nil })
            return noLoad, noLoadstring, noSetMeta, noGc,
                   okMath, okStr, okList, okUnits, okSafe, okG, okPkg,
                   tostring(eMath), tostring(eG)
            """);

        Assert.True(res[0].AsBool);
        Assert.True(res[1].AsBool);
        Assert.True(res[2].AsBool);
        Assert.True(res[3].AsBool);
        for (int i = 4; i <= 10; i++)
            Assert.False(res[i].AsBool, $"mutation #{i} should have failed in hermetic mode");
        Assert.Contains("frozen", res[11].AsString, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("frozen", res[12].AsString, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void List_and_Dict_reject_mutation_during_iteration_and_allow_mutation_after_break()
    {
        using var engine = CameoEngine.CreateHermetic();
        Value[] res = engine.RunString("""
            let xs = [1, 2, 3]
            let ok1, e1 = pcall(() => {
                for x in xs {
                    xs.push(x + 10)
                }
            })

            let ys = [10, 20, 30]
            let ok2, e2 = pcall(() => {
                for i, y in ys {
                    ys.pop()
                }
            })

            let d: Dict<string, integer> = Dict.new()
            d.set("a", 1)
            d.set("b", 2)
            let ok3, e3 = pcall(() => {
                for k, v in d {
                    d.set("c", 3)
                }
            })

            let d2: Dict<string, integer> = Dict.new()
            d2.set("a", 1)
            d2.set("b", 2)
            let ok4, e4 = pcall(() => {
                for k in d2 {
                    d2.delete(k)
                }
            })

            // Early break must NOT leave the collection stuck unmutable.
            let zs = [1, 2, 3]
            for z in zs {
                if z == 2 { break }
            }
            zs.push(4)

            return ok1, tostring(e1), ok2, tostring(e2), ok3, tostring(e3), ok4, tostring(e4), zs.len()
            """);

        Assert.False(res[0].AsBool);
        Assert.Contains("modified during iteration", res[1].AsString, StringComparison.OrdinalIgnoreCase);
        Assert.False(res[2].AsBool);
        Assert.Contains("modified during iteration", res[3].AsString, StringComparison.OrdinalIgnoreCase);
        Assert.False(res[4].AsBool);
        Assert.Contains("modified during iteration", res[5].AsString, StringComparison.OrdinalIgnoreCase);
        Assert.False(res[6].AsBool);
        Assert.Contains("modified during iteration", res[7].AsString, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(4L, res[8].I);
    }

    [Fact]
    public void Property_hermetic_runs_are_byte_identical_across_independent_engines()
    {
        Gen.Int[-100, 100].Array[1, 8].Sample(xs =>
        {
            string items = string.Join(", ", xs);
            string src = $$"""
                record Item {
                    id: integer
                    val: integer
                    fn scaled() -> integer { return self.val * 3 + self.id }
                }
                let src = [{{items}}]
                let recs = [Item { id = i, val = v } for i, v in src]
                let d: Dict<string, integer> = Dict.new()
                for r in recs {
                    d.set(tostring(r), r.scaled())
                }
                return tostring(recs), tostring(d), json.encode(src)
                """;
            using var e1 = CameoEngine.CreateHermetic();
            using var e2 = CameoEngine.CreateHermetic();
            Value[] a = e1.RunString(src);
            Value[] b = e2.RunString(src);
            Assert.Equal(a[0].AsString, b[0].AsString);
            Assert.Equal(a[1].AsString, b[1].AsString);
            Assert.Equal(a[2].AsString, b[2].AsString);
            Assert.DoesNotContain("0x", a[0].AsString, StringComparison.OrdinalIgnoreCase);
        }, iter: 30, threads: 1);
    }
}
