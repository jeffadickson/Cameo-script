using Cameo.Jit;
using Cameo.Runtime.Stdlib;
using Cameo.Runtime.Vm;
using Xunit;

namespace Cameo.Tests;

/// <summary>Fixes and small additions to the Cameo surface: each is run by the interpreter, by the JIT and in the hermetic profile.</summary>
public class CameoLanguageFixTests
{
    private static string Once(string source, CameoRuntimeOptions options, bool jit = false)
    {
        using var engine = new CameoEngine(options);
        if (jit) JitLibrary.Enable(engine.Runtime);
        var output = new StringWriter { NewLine = "\n" };
        engine.Runtime.State.Stdout = output;
        return engine.TryRunString(source, "test.cameo") switch
        {
            RunCompleted => output.ToString(),
            CompileFailed f => "compile: " + string.Join("\n", f.Diagnostics.Where(d => !d.IsWarning).Select(d => $"{d.Line}: {LuaText.Decode(d.Message)}")),
            RuntimeFailed f => output + "error: " + LuaText.Decode(f.Message),
            var other => other.ToString()!,
        };
    }

    private static string Run(string source)
    {
        string result = Once(source, new CameoRuntimeOptions());
        Assert.Equal(result, Once(source, new CameoRuntimeOptions(), jit: true));
        Assert.Equal(result, Once(source, new CameoRuntimeOptions { Libraries = CameoLibraries.Hermetic, AllowDebug = false }));
        return result;
    }

    private static void Prints(string expected, string source) => Assert.Equal(expected + "\n", Run(source));

    private static void Rejects(string expected, string source)
    {
        string result = Run(source);
        Assert.StartsWith("compile: ", result);
        Assert.Contains(expected, result);
    }

    [Fact]
    public void Bare_return_in_an_arrow_block_keeps_the_file_checked()
    {
        const string add = "let l: List<number> = [1.0]\nlet add = (t: number) => { for h in l { if h == t { return } } }\n";
        Rejects("3: in local declaration: x: got List<number>, expected string", add + "let x: string = l");
        Prints("0", add + "print(select('#', add(1.0)))");
        Prints("7", "let f = (n: integer) => { if n > 5 { return n }\n return 0 }\nlet r: integer = f(7)\nprint(r)");
        Rejects("expected string", "let f = (n: integer) => { if n > 5 { return n }\n return }\nlet r: string = f(7)");
    }

    [Fact]
    public void Arrow_result_types_may_end_in_several_angle_brackets()
    {
        Prints("2", "let f = (n: integer) -> List<List<integer>> => { return [[n], [n + 1]] }\nprint(f(1)[1][0])");
        Prints("1", "let f = (n: integer) -> List<List<List<integer>>> => [[[n]]]\nprint(f(1)[0][0][0])");
    }

    [Fact]
    public void Ipairs_yields_every_item_of_a_list_and_leaves_tables_alone()
    {
        Prints("0\tx\n1\ty", "for i, c in ipairs([\"x\", \"y\"]) { print(i, c) }");
        Prints("1\tx\n2\ty", "for i, c in ipairs({\"x\", \"y\"}) { print(i, c) }");
        Prints("3", "var n = 0\nfor _, _ in ipairs([1, nil, 3]) { n += 1 }\nprint(n)");
        Prints("0", "var n = 0\nfor _, _ in ipairs([]) { n += 1 }\nprint(n)");
        Prints("0\t1.5\n1\t2.5", "for i, x in ipairs(FloatArray.from([1.5, 2.5])) { print(i, x) }");
    }

    [Fact]
    public void Comprehensions_take_ranges()
    {
        Prints("0,1,2", "print([i for i in 0..3].join(\",\"))");
        Prints("1,2,3", "print([i for i in 1..=3].join(\",\"))");
        Prints("0", "print(#([i for i in 3..3]))");
        Prints("10,20,21", "print([i * 10 + j for i in 1..3 for j in 0..i].join(\",\"))");
        Prints("0,2", "let n: integer = 4\nprint([i for i in 0..n if i % 2 == 0].join(\",\"))");
        Prints("4", "let fs = [() => i for i in 0..5]\nprint(fs[4]())");
        Rejects("expected string", "let l: List<string> = [i for i in 0..3]");
    }

    [Fact]
    public void A_string_compared_with_literals_still_joins()
    {
        Prints("bad b!", "fn f(n: string) -> string { if n == \"a\" || n == \"b\" { return \"bad \" .. n .. \"!\" }\n return n }\nprint(f(\"b\"))");
        Prints("b!", "fn f(n: string) -> string { return if n == \"a\" || n == \"b\" { n .. \"!\" } else { n } }\nprint(f(\"b\"))");
        Prints("2", "fn f(n: string) -> integer { if n == \"aa\" || n == \"bb\" { return #n }\n return 0 }\nprint(f(\"aa\"))");
    }

    [Fact]
    public void Balanced_matches_are_strings()
    {
        Prints("(ab)", "let m: string = string.match(\"(ab)c\", \"^%b()\")\nprint(m)");
        Prints("(ab)\tc", "let a, b = string.match(\"(ab)c\", \"^(%b())(.)\")\nlet s: string = a\nprint(s, b)");
        Prints("(ab)c", "let a, b = string.match(\"(ab)c\", \"^(%b())(.)\")\nprint(a .. b)");
    }

    [Fact]
    public void Coalescing_belongs_to_the_end_of_a_range()
    {
        const string f = "fn f(n?: integer) -> integer { var s = 0\n for _ in 0..n ?? 24 { s += 1 }\n return s }\n";
        Prints("24\t3", f + "print(f(), f(3))");
        Prints("5", "fn f(n?: integer) -> integer { return #([i for i in n ?? 1..6]) }\nprint(f())");
    }

    [Fact]
    public void Return_of_a_call_drops_the_values_that_are_not_declared()
    {
        Prints("bb\t1", "fn f(s: string) -> string { return string.gsub(s, \"a\", \"b\") }\nprint(f(\"aa\"), select('#', f(\"aa\")))");
        Prints("bb", "let f = (s: string) -> string => { return string.gsub(s, \"a\", \"b\") }\nprint(f(\"aa\"))");
        Rejects("excess return values", "fn f() -> string { return \"a\", \"b\" }");
        Rejects("got integer, expected string", "fn f(s: string) -> string { return string.find(s, \"a\") }");
    }

    [Fact]
    public void Top_level_functions_see_each_other()
    {
        const string parity = """
            fn isEven(n: integer) -> boolean { if n == 0 { return true }
                return isOdd(n - 1) }
            fn isOdd(n: integer) -> boolean { if n == 0 { return false }
                return isEven(n - 1) }

            """;
        Prints("true\tfalse", parity + "print(isEven(10), isEven(7))");
        Rejects("argument 1: got string \"x\", expected integer", "fn a() { b(\"x\") }\nfn b(n: integer) { print(n) }\na()");
        Rejects("expected string", "fn a() { let s: string = b()\n print(s) }\nfn b() -> integer { return 1 }\na()");
        Prints("5", "record P { n: integer\n fn twice() -> integer { return add(self.n, self.n) } }\nlet p: P = { n = 2 }\n"
            + "fn add(a: integer, b: integer = 1) -> integer { return a + b + 1 }\nprint(p.twice())");
        Prints("2", "fn a() -> integer { return b(k = 2) }\nfn b(j: integer = 1, k: integer = 1) -> integer { return j * k }\nprint(a())");
    }

    [Fact]
    public void Statements_see_a_function_from_its_definition_on()
    {
        Rejects("1: unknown variable: later", "later()\nfn later() { print(1) }");
        Assert.Contains("attempt to call a nil value (upvalue 'later')", Run("fn a() { later() }\na()\nfn later() { print(1) }"));
        Prints("outer", "let name = () -> string => \"outer\"\nfn a() -> string { return name() }\nprint(a())\ndo { fn name() -> string { return \"inner\" } }");
        Prints("1", "fn a(later: integer) -> integer { return later }\nfn later() { }\nprint(a(1))\nlater()");
    }

    [Fact]
    public void Forward_functions_work_without_the_checker_and_warn_about_nothing()
    {
        const string source = "fn a(n: integer) -> integer { return if n == 0 { 0 } else { b(n - 1) } }\nfn b(n: integer) -> integer { return a(n) + 1 }\nprint(a(3))";
        Assert.Equal("3\n", Once(source, new CameoRuntimeOptions { TypeCheck = false }));
        using var engine = new CameoEngine();
        Assert.Empty(engine.Check(source, "test.cameo"));
    }

    [Fact]
    public void Literals_are_checked_against_the_expected_enum()
    {
        const string head = "enum Head { \"open\" \"filled\" }\n";
        Prints("2\topen", head + "let up = true\nlet h: List<Head> = [\"open\", \"filled\"]\nlet s: Head = if up { \"open\" } else { \"filled\" }\nprint(#h, s)");
        Prints("open", head + "record R { side: Head }\nlet n = 1\nlet r: R = { side = match n { 1 => \"open\", _ => \"filled\" } }\nprint(r.side)");
        Rejects("is not a member of Head", head + "let h: List<Head> = [\"opn\"]");
        Rejects("is not a member of Head", head + "let up = true\nlet s: Head = if up { \"open\" } else { \"x\" }");
        Rejects("is not a Head", head + "let t: string = tostring(1)\nlet h: List<Head> = [t]");
    }

    [Theory]
    [InlineData("1_000_000", "1000000")]
    [InlineData("1_000 + 1", "1001")]
    [InlineData("-12_345", "-12345")]
    [InlineData("1_000.5", "1000.5")]
    [InlineData("0.000_5", "0.0005")]
    [InlineData("1_0e1_0 == 10e10", "true")]
    [InlineData("0xFF_FF", "65535")]
    [InlineData("#([i for i in 0..1_0])", "10")]
    [InlineData("$\"{1_000:d}\"", "1000")]
    [InlineData("1_500mV == 1.5V", "true")]
    public void Underscores_separate_the_digits_of_a_number(string code, string expected) => Prints(expected, $"print({code})");

    [Theory]
    [InlineData("1_")]
    [InlineData("1__000")]
    [InlineData("1_000_")]
    [InlineData("1_a")]
    [InlineData("0x_FF")]
    [InlineData("1_.5")]
    public void An_underscore_in_a_number_needs_a_digit_on_each_side(string number) => Rejects("malformed number near", $"let x = {number}");

    [Fact]
    public void Lua_has_no_underscores_in_numbers_and_the_formatter_keeps_them()
    {
        Assert.Throws<Cameo.Runtime.Syntax.CameoSyntaxException>(() => Cameo.Runtime.Syntax.Lexer.Tokenize("local x = 1_000", "a.lua"));
        Assert.Contains("1_000_000", CameoFormatter.Format("let x = 1_000_000\n", "a.cameo"));
    }

    [Theory]
    [InlineData("let p: P = { topp = 1.0 }", "unknown field topp, did you mean 'top'?")]
    [InlineData("let p: P = { top = 1.0 }\nprint(p.topp)", "invalid key 'topp' in record 'p' of type P, did you mean 'top'?")]
    [InlineData("let p: P = { top = 1.0 }\nlet q = p with { tpo = 2.0 }", "has no field 'tpo', did you mean 'top'?")]
    [InlineData("fn f(width: number) { }\nf(widht = 2.0)", "unknown named argument 'widht', did you mean 'width'?")]
    [InlineData("print((\"a\").uper())", "did you mean 'upper'?")]
    public void Unknown_names_come_with_a_suggestion(string code, string expected) => Rejects(expected, "record P { top: number }\n" + code);

    [Fact]
    public void Unknown_names_without_a_near_one_come_without()
    {
        string result = Run("record P { top: number }\nlet p: P = { top = 1.0 }\nprint(p.colour)");
        Assert.Contains("invalid key 'colour'", result);
        Assert.DoesNotContain("did you mean", result);
    }

    private const string Vec = """
        record Vec { x: number
            y: number
            operator +(o: Vec) -> Vec { return Vec { x = self.x + o.x, y = self.y + o.y } }
            operator *(k: number) -> Vec { return Vec { x = self.x * k, y = self.y * k } }
            operator -() -> Vec { return Vec { x = -self.x, y = -self.y } }
            operator <(o: Vec) -> boolean { return self.length < o.length }
            get length -> number { return math.sqrt(self.x ** 2 + self.y ** 2) }
        }
        let a = Vec { x = 3.0, y = 4.0 }
        let b = Vec { x = 1.0, y = 1.0 }

        """;

    [Fact]
    public void Records_define_operators()
    {
        Prints("8.0\t10.0", Vec + "let c = (a + b) * 2.0\nprint(c.x, c.y)");
        Prints("-3.0\ttrue\tfalse", Vec + "print((-a).x, a > b, a < b)");
        Prints("true", Vec + "print(a + b == b + a)");
        Prints("4", "record Box<T> { items: List<T>\n operator +(o: Box<T>) -> Box<T> { return Box { items = [...self.items, ...o.items] } } }\n"
            + "let x: Box<integer> = Box { items = [1, 2] }\nprint(#(x + x).items)");
        Rejects("expected Vec", Vec + "print(a + 1)");
        Rejects("cannot use operator '-'", Vec + "print(a - b)");
        Rejects("got Vec, expected string", Vec + "let s: string = a + b");
        Rejects("got string", "record V { x: number\n operator +(o: V) -> V { return \"no\" } }");
    }

    [Theory]
    [InlineData("operator ==(o: V) -> boolean { return true }", "operator '==' cannot be defined")]
    [InlineData("operator >(o: V) -> boolean { return true }", "define operator '<' instead")]
    [InlineData("operator +(o) -> V { return self }", "needs a type for its operand")]
    [InlineData("operator +(o: V) { }", "needs one declared result")]
    [InlineData("operator /() -> V { return self }", "cannot be defined with 0 operands")]
    [InlineData("get d { return 1 }", "needs a type")]
    public void Malformed_members_are_explained(string member, string expected) => Rejects(expected, "record V { x: number\n " + member + " }");

    [Fact]
    public void Operator_and_get_stay_ordinary_names() =>
        Prints("1\t2\t3", "record R { get: integer\n operator: integer\n fn getter() -> integer { return 3 } }\nlet r: R = { get = 1, operator = 2 }\nprint(r.get, r.operator, r.getter())");

    [Fact]
    public void Records_compute_properties()
    {
        Prints("5.0", Vec + "print(a.length)");
        Prints("4.0", Vec + "print((a with { x = 0.0 }).length)");
        Prints("4\t6", "mut record R { n: integer\n get twice -> integer { return self.n * 2 } }\nlet r: R = { n = 2 }\nlet before = r.twice\nr.n = 3\nprint(before, r.twice)");
        Rejects("'length' is a computed property", Vec + "let c = Vec { x = 1.0, y = 1.0, length = 2.0 }");
        Rejects("'length' is a computed property", Vec + "let c = a with { length = 2.0 }");
        Rejects("got number, expected string", Vec + "let s: string = a.length");
        Rejects("property 'twice' is read-only", "mut record R { n: integer\n get twice -> integer { return 1 } }\nlet r: R = { n = 2 }\nr.twice = 3");
    }

    [Fact]
    public void Computed_properties_cannot_be_assigned_without_the_checker_either() =>
        Assert.Contains("cannot assign to computed property 'twice'",
            Once("mut record R { n: integer\n get twice -> integer { return 1 } }\nlet r: R = R { n = 2 }\nr.twice = 3", new CameoRuntimeOptions { TypeCheck = false }));

    private const string Group = """
        record Style { stroke?: string
            width?: number }
        fn circle(at: number, r: number = 1.0, ..look: Style) -> string { return $"{at} {r} {look.stroke} {look.width}" }

        """;

    [Theory]
    [InlineData("print(circle(5.0))", "5.0 1.0 nil nil")]
    [InlineData("print(circle(5.0, 2.0))", "5.0 2.0 nil nil")]
    [InlineData("print(circle(5.0, stroke = \"red\"))", "5.0 1.0 red nil")]
    [InlineData("print(circle(width = 3.0, at = 5.0, stroke = \"red\"))", "5.0 1.0 red 3.0")]
    [InlineData("let s: Style = { stroke = \"blue\", width = 1.0 }\nprint(circle(5.0, 2.0, s), circle(5.0, look = s, width = 9.0), s.width)", "5.0 2.0 blue 1.0\t5.0 1.0 blue 9.0\t1.0")]
    [InlineData("fn later() -> string { return circle(5.0, stroke = \"red\") }\nprint(later())", "5.0 1.0 red nil")]
    public void Parameter_groups_take_the_fields_as_arguments(string code, string expected) => Prints(expected, Group + code);

    [Theory]
    [InlineData("circle(5.0, strok = \"red\")", "unknown named argument 'strok', did you mean 'stroke'?")]
    [InlineData("circle(5.0, stroke = 1)", "expected string")]
    [InlineData("circle(5.0, width = 1.0, width = 2.0)", "duplicate argument for parameter 'width'")]
    [InlineData("circle()", "missing required argument for parameter 'at'")]
    [InlineData("fn f(..s: integer) { }", "needs a record type")]
    [InlineData("fn f(..s: Style, a: integer) { }", "a parameter group is the last parameter")]
    [InlineData("record N { n: integer }\nfn f(..s: N) { }\nf()", "missing required field 'n'")]
    public void Parameter_groups_are_checked(string code, string expected) => Rejects(expected, Group + code);

    [Fact]
    public void Methods_and_imported_types_of_functions_keep_their_group() =>
        Prints("red\tnone", "record S { c?: string }\nrecord R { n: integer\n fn paint(..s: S) -> string { return s.c ?? \"none\" } }\nlet r: R = { n = 1 }\nprint(r.paint(c = \"red\"), r.paint())");

    [Fact]
    public void Caller_names_the_line_of_the_call()
    {
        Prints("test.cameo:3\ttest.cameo:3", "fn lib() -> string { let at = caller()\n return at }\nlet a = lib()\nprint(a, a)");
        Prints("test.cameo:5", "fn inner() -> string { let at = caller(2)\n return at }\nfn outer() -> string { let at = inner()\n return at }\nlet a = outer()\nprint(a)");
        Prints("?", "print(caller())");
        Assert.Contains("level must be at least 1", Run("print(caller(0))"));
    }

    [Fact]
    public void The_embedded_profile_takes_forward_functions_and_rejects_metatable_members()
    {
        Assert.Empty(Embed.EmbedCompiler.Compile("fn a(x: integer) -> integer { return b(x) + 1 }\nfn b(x: integer) -> integer { return x * 2 }\nexport fn main(x: integer) -> integer { return a(x) }", "t.cameo").Diagnostics);
        var rejected = Embed.EmbedCompiler.Compile("record V { x: integer\n operator -() -> V { return self } }\nexport fn main(x: integer) -> integer { return x }", "t.cameo");
        Assert.Contains(rejected.Diagnostics, d => d.Code == "CAMEOEMB001" && d.Message.StartsWith("Operators and computed properties", StringComparison.Ordinal));
    }
}
