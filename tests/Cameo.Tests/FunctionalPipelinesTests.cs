using CsCheck;
using Cameo.Runtime;
using Cameo.Runtime.Syntax;
using Cameo.Runtime.Vm;
using Xunit;

namespace Cameo.Tests;

public sealed class FunctionalPipelinesTests
{
    [Fact]
    public void Pipe_placeholder_substitutes_arbitrary_slots_and_preserves_named_args()
    {
        using var engine = CameoEngine.CreateHermetic();
        Value[] res = engine.RunString("""
            fn sub(a: integer, b: integer) -> integer { return a - b }
            fn tag(prefix: string, body: string, suffix: string = "!") -> string {
                return prefix .. ":" .. body .. suffix
            }

            let a = 3 |> sub(10, _)
            let b = 10 |> sub(_, 3)
            let c = "ok" |> tag("srv", _, suffix = ".")
            let d = "srv" |> tag("ok", suffix = "?")
            return a, b, c, d
            """);
        Assert.Equal(7L, res[0].I);
        Assert.Equal(7L, res[1].I);
        Assert.Equal("srv:ok.", res[2].AsString);
        Assert.Equal("srv:ok?", res[3].AsString);

        var ex = Assert.Throws<CameoCompileException>(() => engine.RunString("""
            fn add(a: integer, b: integer) -> integer { return a + b }
            return 1 |> add(_, _)
            """));
        Assert.Contains("at most once", ex.Message);
    }

    [Fact]
    public void Forward_function_composition_checks_types_and_preserves_bitwise_shift()
    {
        using var engine = CameoEngine.CreateHermetic();
        Value[] res = engine.RunString("""
            fn inc(x: integer) -> integer { return x + 1 }
            fn dbl(x: integer) -> integer { return x * 2 }
            fn show(x: integer) -> string { return "v=" .. tostring(x) }

            let pipeline = inc >> dbl >> show
            let piped = [1, 2, 3].map(inc >> dbl)
            let shifted = 64 >> 2
            return pipeline(4), piped.join(","), shifted
            """);
        Assert.Equal("v=10", res[0].AsString);
        Assert.Equal("4,6,8", res[1].AsString);
        Assert.Equal(16L, res[2].I);

        var ex = Assert.Throws<CameoCompileException>(() => engine.RunString("""
            fn toStr(x: integer) -> string { return tostring(x) }
            fn addOne(x: integer) -> integer { return x + 1 }
            let bad = toStr >> addOne
            return bad(1)
            """));
        Assert.Contains("cannot compose functions", ex.Message);
    }

    [Fact]
    public void Result_monadic_combinators_all_partition_equality_and_parallel_transfer_work()
    {
        using var engine = CameoEngine.CreateHermetic();
        Value[] res = engine.RunString("""
            fn parsePos(s: string) -> Result<integer, string> {
                let n = tonumber(s)
                if n == nil { return err("nan:" .. s) }
                let i = math.tointeger(n)
                if i == nil || i <= 0 { return err("nonpos:" .. s) }
                return ok(i)
            }
            fn halfEven(n: integer) -> Result<integer, string> {
                return if n % 2 == 0 { ok(math.floor(n / 2)) } else { err("odd:" .. tostring(n)) }
            }

            let seen: List<integer> = []
            let seenErr: List<string> = []
            let good = parsePos("12")
                .tap((v) => { seen.push(v) })
                .andThen(halfEven)
                .map((v) => v + 10)
            let bad = parsePos("7")
                .andThen(halfEven)
                .tapErr((e) => { seenErr.push(e) })
                .orElse((e) => ok(99))
            let fallback = parsePos("-5").unwrapOrElse((e) => #e)

            let allOk = Result.all([parsePos("2"), parsePos("4"), parsePos("6")])
            let allErr = Result.all([parsePos("2"), parsePos("bad"), parsePos("6")])
            let oks, errs = Result.partition([parsePos("2"), parsePos("x"), parsePos("8"), parsePos("-1")])

            let eqOk = Result.ok(42) == Result.ok(42)
            let eqErr = Result.err("a") == Result.err("a")
            let neq = Result.ok(42) == Result.err(42)
            let rs = #[Result.ok(1), Result.ok(1), Result.err("e")]
            let transferred = parallel.map([1, 2, 3], (x: integer) -> Result<integer, string> => {
                return if x % 2 == 0 { Result.ok(x * 10) } else { Result.err("odd") }
            })
            let tOks, tErrs = Result.partition(transferred)

            return good.value(), seen.get(0), bad.value(), seenErr.get(0), fallback,
                   allOk.value().join(","), allErr.issue(),
                   oks.join(","), errs.join(","),
                   eqOk, eqErr, neq, rs.len(), tostring(Result.ok(5)), tostring(Result.err("no")),
                   tOks.join(","), tErrs.len()
            """);
        Assert.Equal(16L, res[0].I);
        Assert.Equal(12L, res[1].I);
        Assert.Equal(99L, res[2].I);
        Assert.Equal("odd:7", res[3].AsString);
        Assert.Equal(9L, res[4].I);
        Assert.Equal("2,4,6", res[5].AsString);
        Assert.Equal("nan:bad", res[6].AsString);
        Assert.Equal("2,8", res[7].AsString);
        Assert.Equal("nan:x,nonpos:-1", res[8].AsString);
        Assert.True(res[9].AsBool);
        Assert.True(res[10].AsBool);
        Assert.False(res[11].AsBool);
        Assert.Equal(2L, res[12].I);
        Assert.Equal("Ok(5)", res[13].AsString);
        Assert.Equal("Err(no)", res[14].AsString);
        Assert.Equal("20", res[15].AsString);
        Assert.Equal(2L, res[16].I);
    }

    [Fact]
    public void List_functional_combinators_and_Query_interop_work()
    {
        using var engine = CameoEngine.CreateHermetic();
        Value[] res = engine.RunString("""
            readonly record Item { id: integer, grp: string, score: integer }
            let items = [
                Item { id = 1, grp = "a", score = 20 },
                Item { id = 2, grp = "b", score = 10 },
                Item { id = 3, grp = "a", score = 10 },
                Item { id = 4, grp = "b", score = 30 }
            ]

            let nums = [1, 2, 3, 4, 5]
            let folded = nums.fold(0, (acc, x) => acc + x)
            let scanned = nums.scan(0, (acc, x) => acc + x)
            let flat = [1, 2, 3].flatMap((x) => [x, x * 10])
            let zipped = ["a", "b", "c"].zip([10, 20]).map((p) => p[0] .. tostring(p[1]))
            let en = ["x", "y"].enumerate().map((p) => tostring(p[0]) .. ":" .. p[1])
            let sliced = nums.skip(1).take(3)
            let chunks = nums.chunk(2).map((c) => c.join("-"))
            let wins = nums.windowed(3).map((w) => w.join("-"))
            let dist = [3, 1, 3, 2, 1].distinct()
            let distGrp = items.distinctBy((it) => it.grp).map((it) => it.id)
            let grouped = items.groupBy((it) => it.grp)
            let hi, lo = items.partition((it) => it.score >= 20)
            let sorted = items.sortBy((it) => it.score).map((it) => it.id)
            let sortedDesc = items.sortBy((it) => it.score, true).map((it) => it.id)
            let minIt = items.minBy((it) => it.score)
            let maxIt = items.maxBy((it) => it.score)
            let total = items.sumBy((it) => it.score)
            let found = items.find((it) => it.grp == "b")
            let firstA = items.first((it) => it.grp == "a")
            let lastB = items.last((it) => it.grp == "b")
            let cntHi = items.count((it) => it.score >= 20)
            let byId = items.toDict((it) => it.id, (it) => it.score)
            let grpSet = items.map((it) => it.grp).toSet()

            let qList = Query.from(nums).where((x) => x % 2 == 1).toCameoList()
            let qDict = Query.from(items).toDict((it) => it.id, (it) => it.grp)

            return folded, scanned.join(","), flat.join(","), zipped.join(","), en.join(","),
                   sliced.join(","), chunks.join("|"), wins.join("|"), dist.join(","),
                   distGrp.join(","), grouped.get("a").len(), hi.len(), lo.len(),
                   sorted.join(","), sortedDesc.join(","),
                   minIt.id, maxIt.id, total, found.id, firstA.id, lastB.id, cntHi,
                   byId.get(4), grpSet.len(), qList.join(","), qDict.get(3)
            """);

        Assert.Equal(15L, res[0].I);
        Assert.Equal("0,1,3,6,10,15", res[1].AsString);
        Assert.Equal("1,10,2,20,3,30", res[2].AsString);
        Assert.Equal("a10,b20", res[3].AsString);
        Assert.Equal("0:x,1:y", res[4].AsString);
        Assert.Equal("2,3,4", res[5].AsString);
        Assert.Equal("1-2|3-4|5", res[6].AsString);
        Assert.Equal("1-2-3|2-3-4|3-4-5", res[7].AsString);
        Assert.Equal("3,1,2", res[8].AsString);
        Assert.Equal("1,2", res[9].AsString);
        Assert.Equal(2L, res[10].I);
        Assert.Equal(2L, res[11].I);
        Assert.Equal(2L, res[12].I);
        Assert.Equal("2,3,1,4", res[13].AsString); // stable sort preserves id 2 before id 3
        Assert.Equal("4,1,2,3", res[14].AsString); // stable descending sort preserves id 2 before id 3
        Assert.Equal(2L, res[15].I);
        Assert.Equal(4L, res[16].I);
        Assert.Equal(70L, res[17].I);
        Assert.Equal(2L, res[18].I);
        Assert.Equal(1L, res[19].I);
        Assert.Equal(4L, res[20].I);
        Assert.Equal(2L, res[21].I);
        Assert.Equal(30L, res[22].I);
        Assert.Equal(2L, res[23].I);
        Assert.Equal("1,3,5", res[24].AsString);
        Assert.Equal("a", res[25].AsString);
    }

    [Fact]
    public void Deep_tail_recursion_runs_in_constant_stack_in_interpreter_and_jit()
    {
        const string source = """
            fn sumDown(n: integer, acc: integer) -> integer {
                if n <= 0 { return acc }
                return sumDown(n - 1, acc + n)
            }
            return sumDown(100000, 0)
            """;

        using var interpEngine = CameoEngine.CreateHermetic();
        Value[] interpRes = interpEngine.RunString(source);
        Assert.Equal(5000050000L, interpRes[0].I);

        using var jitEngine = new CameoEngine();
        Value[] jitRes = jitEngine.RunString("""
            fn sumDown(n: integer, acc: integer) -> integer {
                if n <= 0 { return acc }
                return sumDown(n - 1, acc + n)
            }
            let compiled = jit.compile(sumDown)
            return compiled(100000, 0)
            """);
        Assert.Equal(5000050000L, jitRes[0].I);
    }

    [Fact]
    public void Property_functor_composition_and_partition_invariants_hold()
    {
        Gen.Int[-25, 25].Array[0, 12].Sample(xs =>
        {
            string items = string.Join(", ", xs);
            using var engine = CameoEngine.CreateHermetic();
            Value[] res = engine.RunString($$"""
                let xs: List<integer> = [{{items}}]
                fn f(x: integer) -> integer { return x * 3 - 2 }
                fn g(x: integer) -> integer { return x + 7 }

                let composed = xs.map(f >> g)
                let sequential = xs.map(f).map(g)
                let evens, odds = xs.partition((x) => x % 2 == 0)
                let results = xs.map((x: integer) -> Result<integer, integer> => {
                    return if x >= 0 { Result.ok(x) } else { Result.err(x) }
                })
                let oks, errs = Result.partition(results)
                let allRes = Result.all(results)
                let allConsistent = if errs.len() == 0 {
                    allRes.isOk() && allRes.value() == oks
                } else {
                    allRes.isErr() && allRes.issue() == errs.get(0)
                }

                return composed == sequential,
                       evens.len() + odds.len() == xs.len(),
                       oks.len() + errs.len() == xs.len(),
                       allConsistent
                """);
            Assert.True(res[0].AsBool);
            Assert.True(res[1].AsBool);
            Assert.True(res[2].AsBool);
            Assert.True(res[3].AsBool);
        }, iter: 30, threads: 1);
    }
}
