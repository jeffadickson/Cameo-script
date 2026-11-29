using Cameo;
using Cameo.Runtime.Vm;
using CsCheck;
using Xunit;

namespace Cameo.Tests;

public sealed class FunctionalCoreTests
{
    [Fact]
    public void Discriminated_unions_generic_Option_match_guards_structural_eq_hashing_and_parallel_map()
    {
        using var engine = CameoEngine.CreateHermetic();
        Value[] res = engine.RunString("""
            union Shape {
                Circle(radius: number),
                Rect(width: number, height: number),
                Point
            }

            union Option<T> {
                Some(value: T),
                None
            }

            fn area(s: Shape) -> number {
                return match s {
                    Shape.Circle(r) if r <= 0.0 => 0.0,
                    Shape.Circle(r) => 3.0 * r * r,
                    Rect(w, h) => w * h,
                    Point => 0.0
                }
            }

            fn unwrapOpt(o: Option<integer>, fallback: integer = -1) -> integer {
                return match o {
                    Option.Some(v) => v,
                    Option.None => fallback
                }
            }

            let c1 = Shape.Circle(2.0)
            let c2 = Shape.Circle(2.0)
            let r1 = Shape.Rect(height = 4.0, width = 3.0)
            let pt = Shape.Point

            let o1: Option<integer> = Option.Some(42)
            let o2: Option<integer> = Option.None

            // Structural equality + Dict/Set value hashing
            let labels = #{ c1: "disk", pt: "origin" }
            let unique = #[c1, c2, pt, Shape.Point]

            // Cross-worker transfer via parallel.map
            let areas = parallel.map([c1, r1, pt], (s: Shape) -> number => area(s))

            return area(c1), area(Shape.Circle(-5.0)), area(r1), area(pt),
                   unwrapOpt(o1), unwrapOpt(o2, fallback = 99),
                   c1 == c2, c1 != r1,
                   labels.get(c2), labels.get(Shape.Point), unique.len(),
                   tostring(r1), tostring(pt), isFrozen(c1),
                   json.encode(areas)
            """);

        Assert.Equal(12.0, res[0].AsDouble, 6);
        Assert.Equal(0.0, res[1].AsDouble, 6);
        Assert.Equal(12.0, res[2].AsDouble, 6);
        Assert.Equal(0.0, res[3].AsDouble, 6);
        Assert.Equal(42L, res[4].I);
        Assert.Equal(99L, res[5].I);
        Assert.True(res[6].AsBool);
        Assert.True(res[7].AsBool);
        Assert.Equal("disk", res[8].AsString);
        Assert.Equal("origin", res[9].AsString);
        Assert.Equal(2L, res[10].I);
        Assert.Equal("Rect(3.0, 4.0)", res[11].AsString);
        Assert.Equal("Point", res[12].AsString);
        Assert.True(res[13].AsBool);
        Assert.Equal("[12.0,12.0,0.0]", res[14].AsString);
    }

    [Fact]
    public void Expression_if_and_readonly_record_with_copy_update_work()
    {
        using var engine = CameoEngine.CreateHermetic();
        Value[] res = engine.RunString("""
            readonly record Point {
                x: integer
                y: integer
                fn distSq() -> integer { return self.x * self.x + self.y * self.y }
            }

            fn classify(n: integer) -> string {
                return if n < 0 {
                    let mag = -n
                    $"neg({mag})"
                } else if n == 0 {
                    "zero"
                } else {
                    "pos"
                }
            }

            // Flow narrowing inside expression-if
            fn strLenOrZero(v: string | integer) -> integer {
                return if v is string { #v } else { v * 0 }
            }

            let p1 = Point { x = 3, y = 4 }
            let p2 = Point { x = 3, y = 4 }
            let p3 = p1 with { x = 10 }
            let p4 = p1 with { x = 6 } with { y = 8 }

            // Structural equality + value hashing for readonly records
            let pointNames = #{ p1: "three-four" }
            let pointSet = #[p1, p2, p3]

            return classify(-7), classify(0), classify(5),
                   strLenOrZero("hello"), strLenOrZero(123),
                   p1 == p2, p1 != p3, isFrozen(p1), isFrozen(p3),
                   p1.x, p3.x, p3.y, p4.distSq(),
                   pointNames.get(p2), pointSet.len(), tostring(p1)
            """);

        Assert.Equal("neg(7)", res[0].AsString);
        Assert.Equal("zero", res[1].AsString);
        Assert.Equal("pos", res[2].AsString);
        Assert.Equal(5L, res[3].I);
        Assert.Equal(0L, res[4].I);
        Assert.True(res[5].AsBool);
        Assert.True(res[6].AsBool);
        Assert.True(res[7].AsBool);
        Assert.True(res[8].AsBool);
        Assert.Equal(3L, res[9].I);
        Assert.Equal(10L, res[10].I);
        Assert.Equal(4L, res[11].I);
        Assert.Equal(100L, res[12].I);
        Assert.Equal("three-four", res[13].AsString);
        Assert.Equal(2L, res[14].I);
        Assert.Equal("Point { x = 3, y = 4 }", res[15].AsString);
    }

    [Fact]
    public void Rich_match_supports_Result_Ok_Err_record_destructuring_ranges_and_exhaustiveness()
    {
        using var engine = CameoEngine.CreateHermetic();
        Value[] res = engine.RunString("""
            readonly record Packet {
                kind: string
                size: integer
            }

            fn parseSize(n: integer) -> Result<integer, string> {
                return if n >= 0 { ok(n) } else { err("negative") }
            }

            fn showResult(r: Result<integer, string>) -> string {
                return match r {
                    Ok(v) if v > 100 => $"big:{v}",
                    Ok(v) => $"ok:{v}",
                    Err(e) => $"err:{e}"
                }
            }

            fn grade(score: integer) -> string {
                return match score {
                    -100..0 => "invalid",
                    0..=59 => "F",
                    60..70 => "D",
                    70..=79 => "C",
                    80..=89 => "B",
                    90..=100 => "A",
                    _ => "out"
                }
            }

            fn routePacket(p: Packet) -> string {
                return match p {
                    Packet { kind = "SYN", size } if size == 0 => "handshake",
                    Packet { kind = "DATA", size } => $"payload:{size}",
                    Packet { kind } => $"other:{kind}"
                }
            }

            return showResult(parseSize(200)), showResult(parseSize(42)), showResult(parseSize(-1)),
                   grade(-5), grade(59), grade(60), grade(70), grade(95),
                   routePacket(Packet { kind = "SYN", size = 0 }),
                   routePacket(Packet { kind = "DATA", size = 512 }),
                   routePacket(Packet { kind = "FIN", size = 0 })
            """);

        Assert.Equal("big:200", res[0].AsString);
        Assert.Equal("ok:42", res[1].AsString);
        Assert.Equal("err:negative", res[2].AsString);
        Assert.Equal("invalid", res[3].AsString);
        Assert.Equal("F", res[4].AsString);
        Assert.Equal("D", res[5].AsString);
        Assert.Equal("C", res[6].AsString);
        Assert.Equal("A", res[7].AsString);
        Assert.Equal("handshake", res[8].AsString);
        Assert.Equal("payload:512", res[9].AsString);
        Assert.Equal("other:FIN", res[10].AsString);
    }

    [Fact]
    public void Static_checks_enforce_union_Result_bool_exhaustiveness_readonly_records_and_with_fields()
    {
        using var engine = CameoEngine.CreateHermetic();

        // Missing union case (only covered by guarded arm -> still non-exhaustive!)
        var d1 = engine.Check("""
            union Light { Red, Yellow, Green }
            fn f(l: Light) -> integer {
                return match l {
                    Light.Red => 1,
                    Light.Yellow if true => 2,
                    Light.Green => 3
                }
            }
            """);
        Assert.Contains(d1, d => d.Message.Contains("non-exhaustive match on union 'Light'") && d.Message.Contains("Yellow"));

        // Non-exhaustive Result match
        var d2 = engine.Check("""
            fn f(r: Result<integer, string>) -> integer {
                return match r {
                    Ok(v) => v
                }
            }
            """);
        Assert.Contains(d2, d => d.Message.Contains("non-exhaustive match on Result") && d.Message.Contains("Err"));

        // Non-exhaustive boolean match
        var d3 = engine.Check("""
            fn f(b: boolean) -> integer {
                return match b {
                    true => 1
                }
            }
            """);
        Assert.Contains(d3, d => d.Message.Contains("non-exhaustive match on boolean") && d.Message.Contains("false"));

        // Readonly record field mutation rejected at compile time
        var d4 = engine.Check("""
            readonly record Vec2 { x: integer, y: integer }
            let v = Vec2 { x = 1, y = 2 }
            v.x = 5
            """);
        Assert.Contains(d4, d => d.Message.Contains("readonly record 'Vec2'"));

        // Unknown field in `with` copy-update rejected
        var d5 = engine.Check("""
            readonly record Vec2 { x: integer, y: integer }
            let v = Vec2 { x = 1, y = 2 }
            let w = v with { z = 9 }
            """);
        Assert.Contains(d5, d => d.Message.Contains("no field 'z'"));

        // Expression-if without else rejected
        var d6 = engine.Check("""
            let x = if true { 1 }
            """);
        Assert.Contains(d6, d => d.Message.Contains("requires an 'else' branch"));
    }

    [Fact]
    public void Export_and_import_work_for_readonly_records_and_unions()
    {
        string dir = Path.Combine(Path.GetTempPath(), "cameo-union-mod-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "shapes.cameo"), """
                export readonly record Vec2 {
                    x: integer
                    y: integer
                }

                export union Cmd {
                    Move(delta: Vec2),
                    Reset
                }
                """);
            using var engine = CameoEngine.CreateHermetic(modulePaths: [dir]);
            Value[] res = engine.RunString("""
                import { Vec2, Cmd } from "shapes"
                let v = Vec2 { x = 2, y = 3 }
                let c = Cmd.Move(v with { x = 5 })
                return match c {
                    Cmd.Move(d) => d.x * 10 + d.y,
                    Cmd.Reset => 0
                }
                """);
            Assert.Equal(53L, res[0].I);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Property_readonly_record_and_union_structural_equality_matches_dict_and_set_hashing()
    {
        Gen.Int[-50, 50].Select(Gen.Int[-50, 50]).Sample((x, y) =>
        {
            using var engine = CameoEngine.CreateHermetic();
            Value[] res = engine.RunString($$"""
                readonly record Pair { a: integer, b: integer }
                union Val { Num(n: integer), PairVal(p: Pair), Empty }
                let p1 = Pair { a = {{x}}, b = {{y}} }
                let p2 = Pair { b = {{y}}, a = {{x}} }
                let u1 = Val.PairVal(p1)
                let u2 = Val.PairVal(p2)
                let s = #[u1, u2]
                let d = #{ u1: 77 }
                return p1 == p2, u1 == u2, s.len(), d.get(u2)
                """);
            Assert.True(res[0].AsBool);
            Assert.True(res[1].AsBool);
            Assert.Equal(1L, res[2].I);
            Assert.Equal(77L, res[3].I);
        }, iter: 30, threads: 1);
    }

    [Fact]
    public void Embed_profile_allows_if_expression_and_scalar_union_and_rejects_heap_union_and_with()
    {
        var ok = Cameo.Embed.EmbedCompiler.Compile("""
            export fn clamp(x: integer) -> integer {
                return if x < 0 { 0 } else if x > 10 { 10 } else { x }
            }
            """);
        Assert.True(ok.Success, string.Join("; ", ok.Diagnostics));

        var okScalarUnion = Cameo.Embed.EmbedCompiler.Compile("""
            union State { Idle, Active(code: integer) }
            export fn run(x: integer) -> integer {
                let s = if x == 0 { State.Idle } else { State.Active(x) }
                return match s {
                    State.Idle => 0,
                    State.Active(c) => c + 1
                }
            }
            """);
        Assert.True(okScalarUnion.Success, string.Join("; ", okScalarUnion.Diagnostics));

        var badHeapUnion = Cameo.Embed.EmbedCompiler.Compile("""
            union Box { Items(xs: List<integer>), Empty }
            export fn run() -> integer { return 1 }
            """);
        Assert.False(badHeapUnion.Success);
        Assert.Contains(badHeapUnion.Diagnostics, d => d.Code == "CAMEOEMB001");

        var badRecursiveUnion = Cameo.Embed.EmbedCompiler.Compile("""
            union Tree { Leaf(v: integer), Node(left: Tree, right: Tree) }
            export fn run() -> integer { return 1 }
            """);
        Assert.False(badRecursiveUnion.Success);
        Assert.Contains(badRecursiveUnion.Diagnostics, d => d.Code == "CAMEOEMB001");

        var badWith = Cameo.Embed.EmbedCompiler.Compile("""
            record Pt { x: integer, y: integer }
            export fn run() -> integer {
                let p: Pt = { x = 1, y = 2 }
                let q = p with { x = 3 }
                return q.x
            }
            """);
        Assert.False(badWith.Success);
        Assert.Contains(badWith.Diagnostics, d => d.Code == "CAMEOEMB001");
    }

    [Fact]
    public void Cohesion_polish_patterns_with_enums_list_helpers_and_parallel_record_union_transfer()
    {
        using var engine = CameoEngine.CreateHermetic();
        Value[] res = engine.RunString("""
            enum Mode { "idle", "active" }
            readonly record Box { mode: Mode, value: integer }
            union Tok { Num(n: integer), Tag(s: string), End }

            let b = Box { mode = "idle", value = 10 } with { mode = "active" }
            let seed = ok(b) as Result<Box, string>
            let matchedTok = match Tok.Num(0) {
                Tok.Num(0) => "zero",
                Tok.Num(n) => "num:" .. tostring(n),
                other => tostring(other)
            }
            let matchedRes = match seed {
                Ok(x) => {
                    let v = x.value
                    if v == 10 { "ten:" .. x.mode } else { "other" }
                },
                Err(e) => e
            }

            let rng = List.range(1, 5)
            let rev = rng.reversed()
            let srt = [3, 1, 2].sorted()
            let fromSet = List.from(#[9, 4]).sorted()

            let parBoxes = parallel.map([1, 2, 3], (n: integer) -> Box => Box { mode = "active", value = n * 10 })
            let parToks = parallel.map([1, 2], (n: integer) -> Tok => Tok.Num(n))

            return matchedTok, matchedRes, rng.sum(), rng.min(), rng.max(),
                   rev.join(","), srt.join(","), fromSet.join(","),
                   parBoxes.get(1) == Box { mode = "active", value = 20 },
                   parToks.get(0) == Tok.Num(1)
            """);

        Assert.Equal("zero", res[0].AsString);
        Assert.Equal("ten:active", res[1].AsString);
        Assert.Equal(15L, res[2].I);
        Assert.Equal(1L, res[3].I);
        Assert.Equal(5L, res[4].I);
        Assert.Equal("5,4,3,2,1", res[5].AsString);
        Assert.Equal("1,2,3", res[6].AsString);
        Assert.Equal("4,9", res[7].AsString);
        Assert.True(res[8].AsBool);
        Assert.True(res[9].AsBool);
    }

    [Fact]
    public void Records_are_immutable_by_default_and_mut_record_opts_into_mutation()
    {
        using var engine = CameoEngine.CreateHermetic();

        // Plain `record` is immutable by default: structural ==, hashable, copy-update `with`, auto-frozen.
        Value[] res = engine.RunString("""
            record Vec2 { x: integer, y: integer }
            mut record Counter { count: integer }

            let a = Vec2 { x = 3, y = 4 }
            let b = Vec2 { x = 3, y = 4 }
            let c = a with { x = 10 }
            let s = #[a, b, c]

            let ctr: Counter = { count = 1 }
            ctr.count = ctr.count + 5

            return a == b, c.x, c.y, s.len(), isFrozen(a), ctr.count
            """);
        Assert.True(res[0].AsBool);
        Assert.Equal(10L, res[1].I);
        Assert.Equal(4L, res[2].I);
        Assert.Equal(2L, res[3].I);
        Assert.True(res[4].AsBool);
        Assert.Equal(6L, res[5].I);

        // Mutating a default `record` field fails static type checking.
        var diags = engine.Check("""
            record Vec2 { x: integer, y: integer }
            let a = Vec2 { x = 1, y = 2 }
            a.x = 9
            """);
        Assert.NotEmpty(diags);
    }
}

