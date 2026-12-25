using System.Text;
using Cameo;
using Xunit;

namespace Cameo.Tests;

/// <summary>
/// Every kind of value in every place a value can be. Each small program must give the text that its value gives on its own.
/// Faults hide where two features meet, so a new type or a new place is one more line in a table here.
/// </summary>
public sealed class EveryValueEveryPlaceTests
{
    // Declarations that every program starts with.
    private const string Declarations = """
        record P { name: string, n: integer, tag?: string
          get twice -> integer { return self.n * 2 }
          fn hi() -> string { return self.name .. self.n }
        }
        record Box { item: P, more: List<P> }
        enum Color { "red", "green" }
        union Shape { Circle(r: number), Nothing }

        """;

    // Name, type, an expression of that type, how to show the variable `v`, and the text that gives.
    private static readonly (string N, string T, string E, string Show, string Want)[] Kinds =
    [
        ("integer", "integer", "3", "tostring(v)", "3"), ("number", "number", "1.5", "tostring(v)", "1.5"), ("string", "string", "\"é\"", "v", "é"), ("boolean", "boolean", "false", "tostring(v)", "false"),
        ("record", "P", "{ name = \"a\", n = 2 }", "v.hi() .. v.twice .. tostring(v.tag)", "a24nil"), ("nested", "Box", "{ item = { name = \"a\", n = 2 }, more = [{ name = \"b\", n = 3 }] }", "v.item.hi() .. v.more[0].twice", "a26"),
        ("inline", "{ x: integer, y?: string }", "{ x = 4 }", "tostring(v.x) .. tostring(v.y)", "4nil"), ("list", "List<integer>", "[1, 2]", "tostring(#v) .. v[1]", "22"), ("listrec", "List<P>", "[{ name = \"a\", n = 1 }]", "v[0].hi()", "a1"),
        ("listinline", "List<{ x: integer }>", "[{ x = 9 }]", "tostring(v[0].x)", "9"), ("listnil", "List<string | nil>", "[\"a\", nil, \"c\"]", "tostring(#v) .. tostring(v[1]) .. v[2]", "3nilc"), ("empty", "List<string>", "[]", "tostring(#v)", "0"),
        ("optional", "string | nil", "nil", "tostring(v)", "nil"), ("optrec", "P | nil", "{ name = \"z\", n = 5 }", "tostring(v?.n)", "5"), ("table", "{string: integer}", "{ a = 1 }", "tostring(v.a)", "1"),
        ("enum", "Color", "\"green\"", "tostring(v == \"green\")", "true"), ("function", "(fn(integer) -> integer)", "(k: integer) => k + 1", "tostring(v(1))", "2"), ("shape", "Shape", "Shape.Circle(2)", "match v { Shape.Circle(r) => tostring(r), Shape.Nothing => \"no\" }", "2"), ("union", "integer | string", "\"u\"", "tostring(v)", "u"),
    ];

    // {T} is the type, {E} the expression and {S} the text of `v`.
    private static readonly (string N, string Code)[] Places =
    [
        ("let", "let v: {T} = {E}\nreturn {S}"), ("var", "var v: {T} = {E}\nv = {E}\nreturn {S}"), ("param", "fn f(v: {T}) -> string { return {S} }\nreturn f({E})"), ("return", "fn f() -> {T} { return {E} }\nlet v = f()\nreturn {S}"),
        ("arrow param", "let f = (v: {T}) => {S}\nreturn f({E})"), ("arrow return", "let f = () -> {T} => { return {E} }\nlet v = f()\nreturn {S}"), ("default", "fn f(v: {T} = {E}) -> string { return {S} }\nreturn f()"),
        ("named argument", "fn f(k: integer, v: {T}) -> string { return {S} }\nreturn f(k = 1, v = {E})"), ("arrow default", "let f = (v: {T} = {E}) => {S}\nreturn f()"),
        ("field", "record H { v: {T} }\nlet h: H = { v = {E} }\nlet v = h.v\nreturn {S}"), ("inline field", "let h: { v: {T}, k: integer } = { v = {E}, k = 1 }\nlet v = h.v\nreturn {S}"), ("one inline field", "fn f() -> { v: {T} } { return { v = {E} } }\nlet v = f().v\nreturn {S}"),
        ("list item", "let l: List<{T}> = [{E}, {E}]\nlet v = l[1]\nreturn {S}"), ("loop", "let l: List<{T}> = [{E}]\nvar s = \"none\"\nfor v in l { s = {S} }\nreturn s"), ("comprehension", "let l: List<{T}> = [{E}]\nlet r = [{S} for v in l]\nreturn if #r == 1 { r[0] } else { \"wrong length\" }"),
        ("list map", "let l: List<{T}> = [{E}]\nreturn l.map((v) => {S})[0]"), ("map value", "let m: { string: {T} } = { a = {E} }\nlet v = m.a\nreturn {S}"), ("match arm", "fn f(k: integer) -> {T} { return match k { 1 => {E}, _ => {E} } }\nlet v = f(1)\nreturn {S}"),
        ("match block", "fn f(k: integer) -> {T} { return match k { 1 => { let w: {T} = {E}\n w }, _ => {E} } }\nlet v = f(1)\nreturn {S}"), ("condition", "fn f(k: integer) -> {T} { return if k == 1 { {E} } else { {E} } }\nlet v = f(1)\nreturn {S}"), ("if value", "let k = 1\nlet v: {T} = if k == 1 { {E} } else { {E} }\nreturn {S}"),
        ("closure", "let v: {T} = {E}\nlet f = () => {S}\nreturn f()"), ("generic", "fn same<T>(x: T) -> T { return x }\nlet w: {T} = {E}\nlet v = same(w)\nreturn {S}"), ("generic record", "record G<T> { it: T }\nlet g: G<{T}> = { it = {E} }\nlet v = g.it\nreturn {S}"),
        ("result", "fn f() -> Result<{T}, string> { return ok({E}) }\nreturn match f() { Ok(v) => {S}, Err(e) => e }"), ("interpolated", "let v: {T} = {E}\nreturn $\"{{S}}\""), ("two results", "fn f() -> integer, {T} { return 1, {E} }\nlet _, v = f()\nreturn {S}"),
        ("alias", "type A = {T}\nlet v: A = {E}\nreturn {S}"), ("copy with", "record H { v: {T}, k: integer }\nlet h: H = { v = {E}, k = 1 }\nlet h2 = h with { k = 2 }\nlet v = h2.v\nreturn {S}"), ("method", "record H { v: {T}\n fn show() -> string { let v = self.v\n return {S} } }\nlet h: H = { v = {E} }\nreturn h.show()"),
        ("thread of calls", "fn g(v: {T}) -> {T} { return v }\nlet v = g(g({E}))\nreturn {S}"),
    ];

    public static TheoryData<string> PlaceNames => new(Places.Select(p => p.N));

    [Theory]
    [MemberData(nameof(PlaceNames))]
    public void Values_keep_their_meaning(string place)
    {
        string template = Places.First(p => p.N == place).Code;
        var wrong = new List<string>();
        foreach (var k in Kinds)
        {
            string code = Declarations + template.Replace("{T}", k.T).Replace("{E}", k.E).Replace("{S}", k.Show);
            try
            {
                using var engine = new CameoEngine();
                string got = Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(engine.RunString(code)[0].AsString));
                if (got != k.Want) wrong.Add($"{k.N}: got {got}, expected {k.Want}");
            }
            catch (Exception e) when (e is not OutOfMemoryException) { wrong.Add($"{k.N}: {e.Message}"); }
        }
        Assert.True(wrong.Count == 0, $"{place}:\n" + string.Join("\n", wrong));
    }
}
