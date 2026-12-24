using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cameo.Embed;
using Cameo.Runtime;
using Cameo.Runtime.Interop;
using Cameo.Runtime.Stdlib;
using Cameo.Runtime.Vm;
using Xunit;

namespace Cameo.Tests;

/// <summary><c>tag$"..."</c> calls <c>tag(parts, values)</c> with static text and hole values kept apart.</summary>
public sealed class CameoTaggedTemplateTests
{
    private const string Show = """
        fn show(parts: List<string>, values: List<any>) -> string {
            return parts.map((p: string) => $"<{p}>").join("") .. $" {values.len()}"
        }

        """;

    private static string Run(string source, bool hermetic = false)
    {
        using CameoEngine engine = hermetic ? CameoEngine.CreateHermetic() : new CameoEngine();
        return engine.RunString(source)[0].ToText();
    }

    private static IReadOnlyList<Runtime.Syntax.Diagnostic> Check(string source)
    {
        using var engine = new CameoEngine();
        return engine.Check(source);
    }

    [Theory]
    [InlineData("show$\"\"", "<> 0")]
    [InlineData("show$\"plain\"", "<plain> 0")]
    [InlineData("show$\"{1}\"", "<><> 1")]
    [InlineData("show$\"{1}{2}\"", "<><><> 2")]
    [InlineData("show$\"a{1}b{nil}c\"", "<a><b><c> 2")]
    [InlineData("show$'it\\'s \"{1}\"'", "<it's \"><\"> 1")]
    [InlineData("show$\"\\t{{x}}\\u{41}100%{1}\"", "<\t{x}A100%><> 1")]
    [InlineData("show$\"\"\"\n  c:\\new {{x}} \"{1}\"\n\"\"\"", "<  c:\\new {x} \"><\"\n> 1")]
    [InlineData("show$\"a\".upper()", "<A> 0")]
    public void Splits_Static_Parts_From_Values(string template, string expected)
    {
        Assert.Equal(expected, Run(Show + "return " + template));
        Assert.Equal(expected, Run(Show + "return " + template, hermetic: true));
    }

    [Fact]
    public void Values_Are_Unconverted_Single_And_Formatted_Only_On_Request()
    {
        Assert.Equal("integer,float,string,string,table,integer,nil", Run("""
            fn kind(v: any) -> string {
                return if v is integer { "integer" } else if v is number { "float" } else { type(v) }
            }
            fn kinds(_parts: List<string>, values: List<any>) -> string { return values.map(kind).join(",") }

            fn two() -> (integer, integer) { return 1, 2 }
            fn none() { }
            let t: any = { x = 1 }
            return kinds$"{1} {1.5} {"s"} {2.345:.2f} {t} {two()} {none()}"
            """));
        Assert.Equal("2.35", Run("""
            fn first(_parts: List<string>, values: List<any>) -> string { return tostring(values[0]) }
            return first$"{2.346:.2f}"
            """));
    }

    [Fact]
    public void Evaluates_Tag_Then_Holes_Once_Left_To_Right()
    {
        Assert.Equal("tag 1 2 3 call", Run("""
            let log: List<string> = []
            fn note(n: integer) -> integer {
                log.push(tostring(n))
                return n
            }
            fn tag(_parts: List<string>, _values: List<any>) -> string {
                log.push("call")
                return log.join(" ")
            }
            record Holder {
                tag: function(List<string>, List<any>): string
            }
            fn holder() -> Holder {
                log.push("tag")
                return { tag = tag }
            }
            let h = holder()
            return h.tag$"{note(1)}{note(2)}{note(3)}"
            """));
    }

    [Fact]
    public void Many_Holes_Keep_Exact_Counts()
    {
        string holes = string.Concat(Enumerable.Repeat("{pair()}", 60));
        Assert.Equal("61 60", Run("""
            fn pair() -> (integer, integer) { return 1, 2 }
            fn count(parts: List<string>, values: List<any>) -> string { return $"{parts.len()} {values.len()}" }

            """ + $"return count$\"{holes}\""));
    }

    [Fact]
    public void Dotted_Tags_Dispatch_Like_Dot_Calls()
    {
        Assert.Equal("m:x n:1", Run("""
            record Doc {
                name: string
                fn markup(parts: List<string>, _values: List<any>) -> string {
                    return self.name .. ":" .. parts[0]
                }
            }
            fn count(_parts: List<string>, values: List<any>) -> string { return $"n:{values.len()}" }
            let doc: Doc = { name = "m" }
            let lib = { inner = { count = count } }
            return doc.markup$"x" .. " " .. lib.inner.count$"{1}"
            """));
    }

    [Fact]
    public void Nested_Templates_In_Holes()
    {
        Assert.Equal("<a [b [c}] it's] d>", Run(""""
            fn join(parts: List<string>, values: List<any>) -> string {
                var out = parts[0]
                for i in 0..values.len() { out = out .. tostring(values[i]) .. parts[i + 1] }
                return out
            }
            fn box(parts: List<string>, values: List<any>) -> string { return $"[{join(parts, values)}]" }
            return join$"""<a {box$"""b {box$"c}}"} it's"""} d>"""
            """"));
        Assert.Equal("A1", Run("return $\"\\u{41}{1}\""));
        // Ordinary interpolation shares the same hole scanner.
        Assert.Equal("don't }", Run("return $\"{$\"{$\"don't\"} }}\"}\""));
        Assert.Equal("multi\nline", Run("return $\"{\"\"\"multi\nline\"\"\"}\""));
    }

    [Fact]
    public void Pipeline_Calls_The_Result_Of_A_Tagged_Stage()
    {
        Assert.Equal("5+", Run("""
            fn suffix(parts: List<string>, _values: List<any>) -> function(integer): string {
                return (n: integer) => tostring(n) .. parts[0]
            }
            return 5 |> suffix$"+"
            """));
    }

    [Theory]
    [InlineData("let n = 1\nlet s =  n$\"x\"\nreturn s", 2, 10, "not a function: integer; a template tag is called with")]
    [InlineData("fn f(_s: string) { }\nf$\"x\"", 2, 1, "got List<string>, expected string; a template tag is called with")]
    [InlineData("fn f(_p: List<string>) { }\nf$\"x\"", 2, 1, "wrong number of arguments (given 2, expects 1); a template tag")]
    [InlineData("let d = { n = 1 }\nd.n$\"x\"", 2, 1, "not a function: integer; a template tag")]
    [InlineData("nope$\"x\"", 1, 1, "unknown variable: nope")]
    [InlineData("fn f(_p: List<string>, _v: List<string>) { }\nf$\"{1}\"", 2, 5, "expected string")]
    [InlineData("fn f(_p: List<string>, _v: List<any>) -> integer { return 1 }\nlet s: string = f$\"x\"\nreturn s", 2, 17, "expected string")]
    [InlineData("print $\"x\"", 1, 7, "no space is allowed between a template tag and its string")]
    [InlineData("print()$\"x\"", 1, 8, "a template tag must be a name or a dotted path")]
    [InlineData("print$\"{1 +}\"", 1, 12, "in interpolated '{1 +}'")]
    [InlineData("print$\"{}\"", 1, 6, "empty '{}'")]
    [InlineData("print$\"{print$\"x}\"", 1, 6, "unfinished")]
    public void Errors_Are_Positioned(string source, int line, int col, string message)
    {
        var first = Check(source)[0];
        Assert.Contains(message, first.Message);
        Assert.Equal((line, col), (first.Line, first.Col));
    }

    [Fact]
    public void Strict_Check_Accepts_Heterogeneous_Values_And_Infers_The_Result()
    {
        using var engine = new CameoEngine();
        engine.Runtime.StrictCheck = true;
        Assert.Empty(engine.Check("""
            fn size(parts: List<string>, values: List<any>) -> integer { return parts.len() + values.len() }
            let n: integer = size$"{1} {"a"} {true} {nil} {[1]}"
            print(n)
            """));
    }

    [Fact]
    public void Runs_Without_Checking_And_In_Workers()
    {
        using var raw = new CameoEngine(new CameoRuntimeOptions { TypeCheck = false });
        Assert.Equal("<a><b> 1", raw.RunString(Show.Replace("(p: string)", "(p)") + "return show$\"a{1}b\"")[0].ToText());
        Assert.Equal("a1b,a2b", Run("""
            fn work(n: integer) -> string {
                let tag = (parts: List<string>, values: List<any>) -> string => parts.join(tostring(values[0]))
                return tag$"a{n}b"
            }
            return [1, 2].parallelMap(work).join(",")
            """, hermetic: true));
    }

    // ---- hosts ------------------------------------------------------------------------------

    private sealed class Content(LuaState state, string text) : IUserdata, IValueTransferable
    {
        public string Text => text;
        public string TypeName => "Content";
        public Table? Metatable { get => state.MetaFor("Content"); set { } }
        public Value TransferTo(LuaState target, Func<Value, Value> copyChild) => Value.FromUserdata(new Content(target, text));
        public static string Render(Value v) => v.O is Content c ? c.Text : v.ToText();
    }

    private sealed class ContentMarshaller : IHostTypeMarshaller
    {
        public bool CanMarshal(Type t) => t == typeof(Content);
        public string GetTealType(Type t, UnitAttribute? unit) => "Content";
        public string GetTealValueType(object value, Type t) => "Content";
        public object? FromLuaValue(LuaState state, Value v, Type t, UnitAttribute? unit, string label, int index) =>
            v.O as Content ?? throw new LuaException($"{label}: bad argument #{index + 1} (expected Content)");
        public Value ToLuaValue(LuaState state, object value, Type t) => Value.FromUserdata(value);
    }

    private static void InstallContent(CameoEngine engine)
    {
        engine.State.RegisterExtension(static state =>
            state.MetaFor("Content").SetStr("__add", Value.FromFunction((ref CallContext c) =>
                c.Return(Value.FromUserdata(new Content(c.L, Content.Render(c[0]) + Content.Render(c[1])))), "Content.__add")));
        engine.State.RegisterHostTypeMarshaller(new ContentMarshaller());
        engine.DeclareGlobal("""
            global record Content
                userdata
                metamethod __add: function(Content | string, Content | string): Content
            end
            """);
    }

    private static string Weave(IReadOnlyList<string> parts, Func<int, Value> value)
    {
        var sb = new StringBuilder(parts[0]);
        for (int i = 1; i < parts.Count; i++)
        {
            Value v = value(i - 1);
            sb.Append(v.O is Content c ? $"[{c.Text}]" : v.ToString()).Append(parts[i]);
        }
        return sb.ToString();
    }

    private const string HostScript = """
        let inner = typst$"*{42}*"
        let body: Content = typst$"a {inner} b {"s"}" + "!" + inner
        return body
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Registered_Host_Tag_Receives_And_Returns_Typed_Userdata(bool hermetic)
    {
        using CameoEngine engine = hermetic ? CameoEngine.CreateHermetic() : new CameoEngine();
        InstallContent(engine);
        engine.Register("typst", (string[] parts, Value[] values) => new Content(engine.State, Weave(parts, i => values[i])));
        Assert.Equal("a [*42*] b s!*42*", ((Content)engine.RunString(HostScript)[0].O!).Text);
        Assert.Contains("Content", engine.Check("let n: integer = typst$\"x\"\nprint(n)")[0].Message);
        Assert.NotEmpty(engine.Check("print(typst$\"x\" + 1)"));
    }

    [Fact]
    public void Low_Level_Host_Tag_Reads_Lists_By_Index()
    {
        using var engine = new CameoEngine();
        InstallContent(engine);
        engine.DeclareGlobal("global typst: function(parts: List<string>, values: List<any>): Content");
        engine.State.SetGlobal("typst", Value.FromFunction((ref CallContext c) =>
        {
            var parts = (LuaList)c[0].O!;
            var values = (LuaList)c[1].O!;
            string[] text = [.. Enumerable.Range(0, parts.Count).Select(i => parts[i].ToText())];
            return c.Return(Value.FromUserdata(new Content(c.L, Weave(text, i => values[i]))));
        }, "typst"));
        Assert.Equal("a [*42*] b s!*42*", ((Content)engine.RunString(HostScript)[0].O!).Text);
    }

    // ---- tooling ----------------------------------------------------------------------------

    [Fact]
    public void Formatter_Preserves_Literals_Verbatim()
    {
        const string source = "fn f() {\nlet a = doc.markup$\"\"\"\n  = {x}\n\t\\raw {{y}}  \n      \"\"\"\n return a\n}\n";
        const string expected = "fn f() {\n    let a = doc.markup$\"\"\"\n  = {x}\n\t\\raw {{y}}  \n      \"\"\"\n    return a\n}\n";
        Assert.Equal(expected, CameoFormatter.Format(source));
        Assert.Equal(expected, CameoFormatter.Format(expected));
    }

    [Fact]
    public void Ast_Json_Spells_Out_The_Template()
    {
        string file = Path.Combine(Path.GetTempPath(), $"cameo-tag-{Guid.NewGuid():N}.cameo");
        File.WriteAllText(file, "let x = 1\nprint(doc.tag$\"a{x}\")\nprint($\"a{x}\")\n");
        try
        {
            var result = CameoCommands.Execute(CameoCommands.Parse(["ast", "--no-check", file]).Command!, TextWriter.Null, TextWriter.Null);
            using JsonDocument doc = JsonDocument.Parse(result.Text!);
            JsonElement stats = doc.RootElement.GetProperty("body");
            JsonElement tagged = stats[1].GetProperty("call").GetProperty("args")[0];
            Assert.Equal("CallExpr", tagged.GetProperty("kind").GetString());
            Assert.Equal(2, tagged.GetProperty("args").GetArrayLength());
            Assert.Equal(["a", ""], tagged.GetProperty("template").GetProperty("parts").EnumerateArray().Select(p => p.GetProperty("value").GetString()));
            Assert.Equal("x", Assert.Single(tagged.GetProperty("template").GetProperty("values").EnumerateArray()).GetProperty("name").GetString());
            Assert.False(stats[2].GetProperty("call").TryGetProperty("template", out _));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void Embed_Rejects_Tagged_Templates()
    {
        var result = EmbedCompiler.Compile("""
            fn tag(parts: any, values: any) -> integer { return 1 }
            let x = tag$"a{1}"
            """, "tag.cameo");
        Assert.False(result.Success);
        var d = Assert.Single(result.Diagnostics, d => d.Message.Contains("Tagged template"));
        Assert.Equal(("CAMEOEMB001", 2), (d.Code, d.Line));
    }

    [Fact]
    public void Language_Server_Handles_Tagged_Templates()
    {
        const string uri = "file:///tagged.cameo";
        const string valid = "fn tag(parts: List<string>, values: List<any>) -> integer { return parts.len() + values.len() }\nlet total = tag$\"a {1}\"\nprint(total)\n";
        using var input = new MemoryStream();
        void Send(string method, JsonObject p, int? id = null)
        {
            var msg = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = p };
            if (id.HasValue) msg["id"] = id.Value;
            byte[] body = Encoding.UTF8.GetBytes(msg.ToJsonString());
            input.Write(Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n"));
            input.Write(body);
        }
        JsonObject At(int line, int ch) => new()
        {
            ["textDocument"] = new JsonObject { ["uri"] = uri },
            ["position"] = new JsonObject { ["line"] = line, ["character"] = ch },
        };
        Send("initialize", [], 1);
        Send("textDocument/didOpen", new()
        {
            ["textDocument"] = new JsonObject { ["uri"] = uri, ["languageId"] = "cameo", ["version"] = 1, ["text"] = valid },
        });
        Send("textDocument/hover", At(1, 13), 2);
        Send("textDocument/hover", At(2, 7), 3);
        Send("textDocument/definition", At(1, 13), 4);
        Send("textDocument/didChange", new()
        {
            ["textDocument"] = new JsonObject { ["uri"] = uri },
            ["contentChanges"] = new JsonArray { new JsonObject { ["text"] = valid + "print(tag$\"b {tot}\")\n" } },
        });
        Send("textDocument/completion", At(3, 17), 5);
        Send("textDocument/didChange", new()
        {
            ["textDocument"] = new JsonObject { ["uri"] = uri },
            ["contentChanges"] = new JsonArray { new JsonObject { ["text"] = valid + "print(tag$\"b {tot\n" } },
        });
        Send("textDocument/completion", At(3, 17), 8);
        Send("textDocument/hover", At(1, 13), 6);
        Send("shutdown", [], 7);
        Send("exit", []);
        input.Position = 0;
        using var output = new MemoryStream();
        new CameoLspServer(input, output).Run();
        string text = Encoding.UTF8.GetString(output.ToArray());
        var replies = text.Split("Content-Length: ", StringSplitOptions.RemoveEmptyEntries)
            .Select(f => JsonNode.Parse(f[f.IndexOf('{')..])!.AsObject()).ToList();
        JsonNode? Reply(int id)
        {
            JsonObject r = Assert.Single(replies, r => r["id"]?.GetValue<int>() == id);
            Assert.Null(r["error"]);
            return r["result"];
        }
        Assert.Empty(replies.First(r => r["method"]?.GetValue<string>() == "textDocument/publishDiagnostics")["params"]!["diagnostics"]!.AsArray());
        Assert.Contains("integer", Reply(2)!.ToJsonString());
        Assert.Contains("integer", Reply(3)!.ToJsonString());
        Assert.NotNull(Reply(4));
        Assert.Contains("\"total\"", Reply(5)!.ToJsonString());
        Reply(6);
        Reply(8);
    }
}
