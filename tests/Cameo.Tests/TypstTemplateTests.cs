using System.Text.Json.Nodes;
using Cameo.Runtime.Syntax;
using Cameo.Templates;
using Xunit;

namespace Cameo.Tests;

/// <summary><c>$$"…{{x}}…"</c> strings, the <c>#!cameo-typst</c> template mode and records from data files.</summary>
public sealed class TypstTemplateTests
{
    private static string Run(string source)
    {
        using var engine = CameoEngine.CreateHermetic();
        return engine.RunString(source)[0].ToText();
    }

    [Theory]
    [InlineData("""$$"a {b} {{1 + 1}} }} c" """, "a {b} 2 }} c")]
    [InlineData("""$$"{{{2}}}" """, "{2}")]
    [InlineData("""$$$"{{a}} {{{3}}}" """, "{{a}} 3")]
    [InlineData("""$$"{{3.14159:.2f}}" """, "3.14")]
    [InlineData("""$$'{{$$"in {{1}} {x}"}}' """, "in 1 {x}")]
    [InlineData("""$"{$$"{{"}"}} {y}"}" """, "} {y}")]
    public void Two_Dollars_Leave_Single_Braces_Alone(string source, string expected)
    {
        Assert.Equal(expected, Run("return " + source));
    }

    [Fact]
    public void Multi_Line_And_Tagged_Forms()
    {
        Assert.Equal("#set text(fill: red)\n#show: x => { 7 }\n", Run("return $$\"\"\"\n#set text(fill: red)\n#show: x => { {{7}} }\n\"\"\""));
        Assert.Equal("a {x} |1", Run("""
            fn tag(parts: List<string>, values: List<any>) -> string { return parts.join("|") .. tostring(values[0]) }
            return tag$$"a {x} {{1}}"
            """));
    }

    [Fact]
    public void Errors_In_Holes_Have_Exact_Positions()
    {
        using var engine = new CameoEngine();
        Diagnostic d = engine.Check("let a = $\"\"\"\nx {1}\n  {nope}\n\"\"\"\nprint(a)")[0];
        Assert.Equal((3, 4), (d.Line, d.Col));
        d = engine.Check("print($$\"\"\"\n  {{1 +}}\n\"\"\")")[0];
        Assert.Equal(2, d.Line);
        Assert.NotEmpty(engine.Check("print($$\"{{1}\")"));
    }

    [Theory]
    [InlineData("a ", TypstSlot.Markup)]
    [InlineData("#set text(fill: ", TypstSlot.Code)]
    [InlineData("#set text(fill: red)\n", TypstSlot.Markup)]
    [InlineData("#", TypstSlot.Code)]
    [InlineData("#f(x)", TypstSlot.Markup)]
    [InlineData("#f(x)[", TypstSlot.Markup)]
    [InlineData("#f(\"a ", TypstSlot.String)]
    [InlineData("#f(\"a \\\" ", TypstSlot.String)]
    [InlineData("#f(\"a\", ", TypstSlot.Code)]
    [InlineData("$ x + ", TypstSlot.Math)]
    [InlineData("$ x $ ", TypstSlot.Markup)]
    [InlineData("#let x = $a$; ", TypstSlot.Markup)]
    [InlineData("#let x = [a #b.c(1) ", TypstSlot.Markup)]
    [InlineData("#let f(x) = {\n let y = ", TypstSlot.Code)]
    [InlineData("#if a == 1 [b] else [c] ", TypstSlot.Markup)]
    [InlineData("#if a == 1 [b] else if b { ", TypstSlot.Code)]
    [InlineData("#if a == 1 [b]\n\n", TypstSlot.Markup)]
    [InlineData("#for x in (1, 2) [\n- ", TypstSlot.Markup)]
    [InlineData("#context [a] ", TypstSlot.Markup)]
    [InlineData("#context { ", TypstSlot.Code)]
    [InlineData("// note ", TypstSlot.Comment)]
    [InlineData("// note\n", TypstSlot.Markup)]
    [InlineData("/* a /* b */ ", TypstSlot.Comment)]
    [InlineData("see https://x.org/a//b ", TypstSlot.Markup)]
    [InlineData("see https://x.org/", TypstSlot.Url)]
    [InlineData("`raw ", TypstSlot.Raw)]
    [InlineData("```typ #f( `` ``` ", TypstSlot.Markup)]
    [InlineData("<fig:", TypstSlot.Label)]
    [InlineData("a < b ", TypstSlot.Markup)]
    [InlineData("@fig-", TypstSlot.Reference)]
    [InlineData("\\", TypstSlot.Escape)]
    [InlineData("\\# ", TypstSlot.Markup)]
    [InlineData("#let a", TypstSlot.Word)]
    [InlineData("it's [a #b", TypstSlot.Word)]
    [InlineData("\"quoted ", TypstSlot.Markup)]
    public void Scanner_Knows_The_Syntax(string before, TypstSlot expected)
    {
        var scanner = new TypstScanner();
        scanner.Feed(before);
        Assert.Equal(expected, scanner.Hole());
    }

    private static readonly string Schema = """
        {"type":"object","required":["name","n","tags","lines"],"properties":{
          "name":{"type":"string"},"n":{"type":"number"},"tags":{"type":"array","items":{"type":"string"}},
          "lines":{"type":"array","items":{"type":"object","required":["qty","price"],"properties":{
            "qty":{"type":"number"},"price":{"type":"number"}}}}}}
        """;

    private const string Data = """{"name":"#a[","n":-1.5,"tags":["x","y"],"lines":[{"qty":3,"price":19.99},{"qty":1,"price":0.05}]}""";

    private static TypstOutput Render(string body, string? data = null, IReadOnlyDictionary<string, string>? partials = null)
    {
        var schema = ConfigSchema.Compile(JsonNode.Parse(Schema)!.AsObject());
        var program = schema.CompileTemplate("#!cameo-typst\n" + body, "t.cameot", partials);
        return program.RenderTypst(schema.Resolve(ConfigSource.Parse(data ?? Data)));
    }

    private static IReadOnlyList<ConfigIssue> Fails(string body) => Assert.Throws<ConfigException>(() => Render(body)).Issues;

    [Theory]
    [InlineData("= {{name}}!", "= #\"\\u{23}a\\u{5b}\";!")]
    [InlineData("#f({{name}}, {{n}}, w: {{lines[0].qty}}cm)", "#f(\"\\u{23}a\\u{5b}\", (-1.5), w: 3cm)")]
    [InlineData("#f(\"{{name}}.png\")", "#f(\"\\u{23}a\\u{5b}.png\")")]
    [InlineData("#let t = {{tags}}\n", "#let t = (\"x\", \"y\", )\n")]
    [InlineData("#let t = {{lines[1]}}\n", "#let t = (\"price\": 0.05, \"qty\": 1, )\n")]
    [InlineData("$ x^{{n}} $", "$ x^#((-1.5)); $")]
    [InlineData("{ {{\"}}\"}} }", "{ #\"\\u{7d}\\u{7d}\"; }")]
    [InlineData("a // {{name}}\n", "a // \n")]
    [InlineData("a\n  {{for t in tags}}\n- {{t}}\n  {{end}}\nb", "a\n- #\"x\";\n- #\"y\";\nb")]
    [InlineData("a\n{{#-- note --#}}\nb{{#-- x --#}}c", "a\nbc")]
    [InlineData("{{#raw}}{{x}} #y{{/raw}}", "{{x}} #y")]
    [InlineData("{{\"*b*\":typst}}", "*b*")]
    [InlineData("{{n:.2f}}|{{n:n2}}", "#\"-1.50\";|#\"\\u{2212}1.50\";")]
    [InlineData("{{fmt.sum(lines.map((l) => (dec(l.qty) * dec(l.price)).round(2)))}}", "#\"60.02\";")]
    [InlineData("{{fmt.running(lines.map((l) => dec(l.price)))[1]}}", "#\"20.04\";")]
    [InlineData("{{fmt.money(dec(\"-1234.505\"), \"EUR\", \"de-DE\")}}", "#\"\\u{2212}1.234,51\\u{a0}\\u{20ac}\";")]
    [InlineData("{{fmt.date(\"2026-03-05\", \"long\", \"es-ES\")}}", "#\"5 de marzo de 2026\";")]
    [InlineData("{{fmt.addDays(\"2026-12-31\", 30)}}", "#\"2027-01-30\";")]
    [InlineData("{{dec(0.1) + dec(0.2) == dec(\"0.3\")}}", "#\"true\";")]
    public void Values_Fit_Their_Place(string body, string expected)
    {
        var output = Render(body);
        Assert.Empty(output.Issues);
        Assert.Equal(expected, output.Text);
    }

    [Fact]
    public void Reports_All_Template_Errors_With_Lines()
    {
        var issues = Fails("""
            {{nope}}
            #f(`{{name}}`)
            {{name.x}} {{1 +}}
            <a{{name}}>
            {{if n > 0}}#f({{end}}
            {{for t in tags}}
              {{t + 1}}
            {{end}}
            """);
        Assert.Equal([2, 3, 4, 4, 5, 6, 8], issues.Select(i => i.Line).Order());
        Assert.All(issues, i => Assert.Equal("t.cameot", i.File));
        Assert.DoesNotContain(issues, i => i.Message.Contains("__ct"));
    }

    [Fact]
    public void Reports_All_Values_That_Do_Not_Fit()
    {
        var output = Render("a\n{{lines}}\n{{tags}}\n{{fmt.date(name)}}\n");
        Assert.Equal([3, 4, 5], output.Issues.Select(i => i.Line));
    }

    [Fact]
    public void Generated_Offsets_Map_Back_Through_Partials()
    {
        var output = Render("one\n{{include \"p\"}}\n{{name}} #oops(\n", partials: new Dictionary<string, string> { ["p"] = "x\n#bad\n" });
        Assert.Equal(("p.partial.cameot", 2, 1), output.Locate(output.Text.IndexOf("#bad", StringComparison.Ordinal)));
        Assert.Equal(("t.cameot", 4, 10), output.Locate(output.Text.IndexOf("#oops", StringComparison.Ordinal)));
    }

    [Fact]
    public void Records_Keep_Positions_In_Every_Format()
    {
        static (int, int) At(ConfigSource s, string path) => (s.Origins[path].Line, s.Origins[path].Column);
        var json = ConfigFormats.ParseRecords("[{\"a\": 1},\n {\"a\": 2, \"b\": [3]}]", "x.json");
        Assert.Equal(2, json.Count);
        Assert.Equal((1, 3), At(json[0], "/a"));
        Assert.Equal((2, 17), At(json[1], "/b/0"));
        var yaml = ConfigFormats.ParseRecords("- a: 1\n- a: 2\n  b:\n    - 3\n", "x.yaml");
        Assert.Equal((4, 7), At(yaml[1], "/b/0"));
        var toml = ConfigFormats.ParseRecords("a = 1\n[t]\nb.c = 2\n[[l]]\nx = 1\n[[l]]\nx = [1,\n 2]\n", "x.toml")[0];
        Assert.Equal((3, 1), At(toml, "/t/b/c"));
        Assert.Equal((7, 1), At(toml, "/l/1/x"));
        Assert.Equal((8, 2), At(toml, "/l/1/x/1"));
        var csv = ConfigFormats.ParseRecords("a;b.c;zip\r\n1;\"x\n\"\"y\";007\r\n2.5;z;1\r\n", "x.csv");
        Assert.Equal("""{"a":1,"b":{"c":"x\n\u0022y"},"zip":"007"}""", csv[0].Root.ToJsonString());
        Assert.Equal((4, 1), At(csv[1], "/a"));
        var issue = Assert.Throws<ConfigException>(() => ConfigInference.Infer(ConfigFormats.ParseRecords("[{\"a\":1},\n{\"b\":1,\"a\":\"x\"}]", "x.json"))).Issues;
        Assert.Equal([1, 2], issue.Select(i => i.Line).Order());
    }
}
