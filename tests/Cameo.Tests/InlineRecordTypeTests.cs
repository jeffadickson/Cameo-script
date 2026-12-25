using Cameo;
using Xunit;

namespace Cameo.Tests;

/// <summary>Record types written where they are used, tables as match arms, and other places where braces hold a table.</summary>
public sealed class InlineRecordTypeTests
{
    private static string Run(string source)
    {
        using var engine = new CameoEngine();
        return engine.RunString(source)[0].AsString;
    }

    private static string Fail(string source)
    {
        using var engine = new CameoEngine();
        return Assert.ThrowsAny<Exception>(() => engine.RunString(source)).Message;
    }

    [Fact]
    public void Functions_take_and_return_them() => Assert.Equal("25 nil 1", Run("""
        record P { x: number, y: number, name: string }
        fn far(p: { x: number, y: number }) -> { d: integer, note?: string } { return { d = 25 } }
        fn two() -> { a: integer }, integer { return { a = 1 }, 2 }
        let p: P = { x = 3, y = 4, name = "a" }
        let one, _ = two()
        return $"{far(p).d} {far({ x = 1, y = 2 }).note} {one.a}"
        """));

    [Fact]
    public void Lists_of_them_work() => Assert.Equal("cat1dog2", Run("""
        let l: List<{ word: string, n: integer }> = [{ word = "cat", n = 1 }, { word = "dog", n = 2 }]
        var s = ""
        for e in l { s = s .. e.word .. e.n }
        return s
        """));

    [Fact]
    public void Map_types_stay_map_types() => Assert.Equal("3", Run("""
        type Id = string
        let a: { Id: integer } = {}
        let b: { string: integer } = {}
        a["x"] = 1
        b["y"] = 2
        return tostring(a["x"] + b["y"])
        """));

    [Theory]
    [InlineData("f({ x = 1 })", "missing 'y'")]
    [InlineData("f({ x = 1, y = \"a\" })", "expected number")]
    public void Wrong_tables_are_reported(string call, string expected) =>
        Assert.Contains(expected, Fail("fn f(p: { x: number, y: number }) -> number { return p.x }\nreturn " + call));

    [Fact]
    public void A_match_arm_can_be_a_table() => Assert.Equal("2 z", Run("""
        let r = match 2 { 1 => { a = 1, b = "" }, _ => { a = 2, b = "z" } }
        return $"{r.a} {r.b}"
        """));

    [Fact]
    public void Match_arms_that_are_blocks_stay_blocks() => Assert.Equal("7", Run("""
        var total = 0
        let r = match 1 { 1 => { total = 5
            total + 2 }, _ => 0 }
        return tostring(r)
        """));

    [Fact]
    public void Arrow_functions_return_tables_and_take_defaults() => Assert.Equal("3 3 6", Run("""
        let g = (x: number) -> { x: number } => { x = x }
        let add = (x: integer, y: integer = 2) => x + y
        return $"{g(3).x} {add(1)} {add(1, 5)}"
        """));

    [Fact]
    public void Arrow_functions_return_functions() => Assert.Equal("5", Run("""
        let adder = (n: integer) -> fn(integer) -> integer => { return (k: integer) => k + n }
        return tostring(adder(2)(3))
        """));

    [Fact]
    public void Reserved_words_can_name_fields() => Assert.Equal("4 nil", Run("""
        record Range { start: integer, end: integer, repeat?: integer }
        let r: Range = { start = 1, end = 5 }
        return $"{r.end - r.start} {r.repeat}"
        """));

    [Theory]
    [InlineData("word,note\\ncat,\\\"\\\"\\n", "ok:")]
    [InlineData("word,note\\ncat,\\n", "row 1.note: the cell is empty")]
    [InlineData("word\\ncat\\n", "header: there is no column 'note'; the file has 'word'")]
    public void Csv_tells_empty_text_empty_cells_and_missing_columns_apart(string csv, string expected) => Assert.StartsWith(expected, Run($$"""
        record R { word: string, note: string }
        return match csv.decodeAs<R>("{{csv}}") { Ok(l) => "ok:" .. l[0].note, Err(e) => e.path .. ": " .. e.message }
        """));
}
