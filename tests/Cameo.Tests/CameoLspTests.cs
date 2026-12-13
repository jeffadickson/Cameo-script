using System.Text;
using System.Text.Json.Nodes;
using Cameo.Runtime.Vm;
using Xunit;

namespace Cameo.Tests;

public sealed class CameoLspTests
{
    [Fact]
    public void TemplateUsesSiblingSchemaAndUnsavedBuffer()
    {
        string dir = Directory.CreateTempSubdirectory("cameot-").FullName;
        try
        {
            string file = Path.Combine(dir, "capture.schema.json");
            File.WriteAllText(file, "{\"type\":\"object\",\"properties\":{\n\"hz\":{\"type\":\"integer\"}}}");
            string uri = new Uri(Path.Combine(dir, "capture.cameot")).AbsoluteUri;
            using var input = new MemoryStream();
            using var output = new MemoryStream();
            void Send(string method, JsonObject p, int? id = null)
            {
                var msg = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = p };
                if (id.HasValue) msg["id"] = id.Value;
                input.Write(Frame(msg));
            }
            JsonObject Position() => new()
            {
                ["textDocument"] = new JsonObject { ["uri"] = uri },
                ["position"] = new JsonObject { ["line"] = 0, ["character"] = 4 }
            };
            Send("initialize", new(), 1);
            Send("textDocument/didOpen", new()
            {
                ["textDocument"] = new JsonObject { ["uri"] = uri, ["text"] = "{{ hz }}\n{{ missing }}" }
            });
            Send("textDocument/completion", Position(), 2);
            Send("textDocument/definition", Position(), 3);
            Send("textDocument/didChange", new()
            {
                ["textDocument"] = new JsonObject { ["uri"] = uri },
                ["contentChanges"] = new JsonArray { new JsonObject { ["text"] = "{let period = 1.0 / hz}\n{period:.2f}" } }
            });
            var cursor = Position();
            cursor["position"]!["line"] = 1;
            Send("textDocument/completion", cursor, 5);
            Send("textDocument/definition", PositionAtBinding(), 6);
            JsonObject PositionAtBinding() => new()
            {
                ["textDocument"] = new JsonObject { ["uri"] = uri },
                ["position"] = new JsonObject { ["line"] = 1, ["character"] = 3 }
            };
            Send("textDocument/didOpen", new()
            {
                ["textDocument"] = new JsonObject { ["uri"] = new Uri(Path.Combine(dir, "capture.config.json")).AbsoluteUri,
                    ["text"] = "{\"hzz\": 1}" }
            });
            Send("textDocument/didOpen", new()
            {
                ["textDocument"] = new JsonObject { ["uri"] = new Uri(Path.Combine(dir, "capture.csharp.cameot")).AbsoluteUri,
                    ["text"] = "{math.sqrt(hz):.2f}" }
            });
            Send("textDocument/didOpen", new()
            {
                ["textDocument"] = new JsonObject { ["uri"] = new Uri(Path.Combine(dir, "capture.browser.cameot")).AbsoluteUri,
                    ["text"] = "{hz + 1}" }
            });
            File.WriteAllText(Path.Combine(dir, "box.partial.cameot"), "{slot body with hz}");
            Send("textDocument/didChange", new()
            {
                ["textDocument"] = new JsonObject { ["uri"] = uri },
                ["contentChanges"] = new JsonArray { new JsonObject { ["text"] = "{component \"box\"}{block body n: integer}{n}{end}{block extra}x{end}{end}" } }
            });
            Send("shutdown", new(), 4);
            Send("exit", new());
            input.Position = 0;
            Assert.Equal(0, new CameoLspServer(input, output).Run());
            var frames = ParseFrames(output.ToArray());
            Assert.Contains(frames, frame => frame.ToJsonString().Contains("Unused slot extra"));
            Assert.Contains(frames, frame => frame.ToJsonString().Contains("Unsupported portable expression"));
            Assert.Contains(frames, frame => frame.ToJsonString().Contains("Browser target expects simple field paths"));
            JsonNode Result(int id) => frames.Single(x => x["id"]?.GetValue<int>() == id)["result"]!;
            Assert.Contains(Result(2).AsArray(), item => item!["label"]!.GetValue<string>() == "hz");
            Assert.Equal(new Uri(file).AbsoluteUri, Result(3)["uri"]!.GetValue<string>());
            Assert.Equal(1, Result(3)["range"]!["start"]!["line"]!.GetValue<int>());
            Assert.Contains(Result(5).AsArray(), item => item!["label"]!.GetValue<string>() == "period");
            Assert.Equal(uri, Result(6)["uri"]!.GetValue<string>());
            Assert.Contains(frames, frame => frame.ToJsonString().Contains("Undeclared path"));
            Assert.Contains(frames, frame => frame.ToJsonString().Contains("Unknown field"));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void LibraryCompletionsAndDefinitionsUseProjectRoots()
    {
        string dir = Directory.CreateTempSubdirectory("cameo-lsp-").FullName;
        try
        {
            string lib = Directory.CreateDirectory(Path.Combine(dir, "lib", "eng")).FullName;
            string file = Path.Combine(lib, "wave.cameo");
            File.WriteAllText(file, "// rate\nexport let hz = 42");
            string uri = new Uri(Path.Combine(dir, "main.cameo")).AbsoluteUri;
            using var input = new MemoryStream();
            using var output = new MemoryStream();
            void Send(string method, JsonObject p, int? id = null)
            {
                var msg = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = p };
                if (id.HasValue) msg["id"] = id.Value;
                input.Write(Frame(msg));
            }
            JsonObject Position(int row, int col) => new()
            {
                ["textDocument"] = new JsonObject { ["uri"] = uri },
                ["position"] = new JsonObject { ["line"] = row, ["character"] = col }
            };
            Send("initialize", new(), 1);
            Send("textDocument/didOpen", new()
            {
                ["textDocument"] = new JsonObject { ["uri"] = uri, ["text"] = "use eng.wave as wf\nreturn wf.hz" }
            });
            Send("textDocument/completion", Position(0, 8), 2);
            Send("textDocument/definition", Position(1, 11), 3);
            Send("textDocument/didChange", new()
            {
                ["textDocument"] = new JsonObject { ["uri"] = uri, ["version"] = 2 },
                ["contentChanges"] = new JsonArray { new JsonObject { ["text"] = "use eng.wave as wf\nreturn wf." } }
            });
            Send("textDocument/completion", Position(1, 10), 5);
            Send("shutdown", new(), 4);
            Send("exit", new());
            input.Position = 0;
            Assert.Equal(0, new CameoLspServer(input, output).Run());
            var frames = ParseFrames(output.ToArray());
            JsonNode Result(int id) => frames.Single(x => x["id"]?.GetValue<int>() == id)["result"]!;
            Assert.Contains(Result(2).AsArray(), item => item!["label"]!.GetValue<string>() == "eng.wave");
            Assert.Contains(Result(5).AsArray(), item => item!["label"]!.GetValue<string>() == "hz");
            Assert.Equal(new Uri(file).AbsoluteUri, Result(3)["uri"]!.GetValue<string>());
            Assert.Equal(1, Result(3)["range"]!["start"]!["line"]!.GetValue<int>());
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    private static byte[] Frame(JsonObject msg)
    {
        byte[] body = Encoding.UTF8.GetBytes(msg.ToJsonString());
        byte[] hdr = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
        byte[] all = new byte[hdr.Length + body.Length];
        Buffer.BlockCopy(hdr, 0, all, 0, hdr.Length);
        Buffer.BlockCopy(body, 0, all, hdr.Length, body.Length);
        return all;
    }

    private static List<JsonObject> ParseFrames(byte[] data)
    {
        var list = new List<JsonObject>();
        int pos = 0;
        while (pos < data.Length)
        {
            int hdrEnd = -1;
            for (int i = pos; i + 3 < data.Length; i++)
            {
                if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                {
                    hdrEnd = i;
                    break;
                }
            }
            if (hdrEnd < 0) break;
            string hdr = Encoding.ASCII.GetString(data, pos, hdrEnd - pos);
            int len = int.Parse(hdr.Split(':')[1].Trim());
            string body = Encoding.UTF8.GetString(data, hdrEnd + 4, len);
            list.Add(JsonNode.Parse(body)!.AsObject());
            pos = hdrEnd + 4 + len;
        }
        return list;
    }

    [Fact]
    public void Lsp_handles_initialize_diagnostics_hover_definition_completion_signature_help_and_formatting()
    {
        const string source = """
            readonly record Point {
                x: integer
                y: integer
            }
            union Shape {
                Dot(p: Point),
                Empty
            }
            fn add(a: integer, b: integer = 10) -> integer {
                return a + b
            }
            let origin = Point { x = 1, y = 2 }
            let sum = add(origin.x, 3)
            let sh = Shape.Dot(origin)
            """;

        const string uri = "file:///workspace/sample.cameo";
        using var input = new MemoryStream();
        using var output = new MemoryStream();

        void Write(JsonObject obj)
        {
            byte[] f = Frame(obj);
            input.Write(f, 0, f.Length);
        }

        Write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "initialize", ["params"] = new JsonObject() });
        Write(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "initialized", ["params"] = new JsonObject() });
        Write(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "textDocument/didOpen",
            ["params"] = new JsonObject
            {
                ["textDocument"] = new JsonObject
                {
                    ["uri"] = uri,
                    ["languageId"] = "cameo",
                    ["version"] = 1,
                    ["text"] = source
                }
            }
        });
        // Hover on `origin` (line 12, col 15 -> `origin.x`)
        Write(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 2,
            ["method"] = "textDocument/hover",
            ["params"] = new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = uri },
                ["position"] = new JsonObject { ["line"] = 12, ["character"] = 15 }
            }
        });
        // Hover on `origin.x` (line 12, col 21 -> `x`)
        Write(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 3,
            ["method"] = "textDocument/hover",
            ["params"] = new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = uri },
                ["position"] = new JsonObject { ["line"] = 12, ["character"] = 21 }
            }
        });
        // Go to definition on `add` (line 12, col 11)
        Write(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 4,
            ["method"] = "textDocument/definition",
            ["params"] = new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = uri },
                ["position"] = new JsonObject { ["line"] = 12, ["character"] = 11 }
            }
        });
        // Completion after `origin.` (line 12, col 21)
        Write(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 5,
            ["method"] = "textDocument/completion",
            ["params"] = new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = uri },
                ["position"] = new JsonObject { ["line"] = 12, ["character"] = 21 }
            }
        });
        // Signature help inside `add(origin.x, 3)` at second arg (line 12, col 24)
        Write(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 6,
            ["method"] = "textDocument/signatureHelp",
            ["params"] = new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = uri },
                ["position"] = new JsonObject { ["line"] = 12, ["character"] = 24 }
            }
        });
        // Update with a type error and poor indentation to test diagnostics + formatting
        Write(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "textDocument/didChange",
            ["params"] = new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = uri, ["version"] = 2 },
                ["contentChanges"] = new JsonArray { new JsonObject { ["text"] = "fn f() -> integer {\nreturn \"oops\"\n}\n" } }
            }
        });
        Write(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 7,
            ["method"] = "textDocument/formatting",
            ["params"] = new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = uri } }
        });
        Write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 8, ["method"] = "shutdown", ["params"] = new JsonObject() });
        Write(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "exit", ["params"] = new JsonObject() });

        input.Position = 0;
        int exitCode = new CameoLspServer(input, output).Run();
        Assert.Equal(0, exitCode);

        List<JsonObject> frames = ParseFrames(output.ToArray());

        JsonObject initResp = frames.Single(f => f["id"]?.GetValue<int>() == 1);
        Assert.Equal("cameo-lsp", initResp["result"]!["serverInfo"]!["name"]!.GetValue<string>());
        Assert.True(initResp["result"]!["capabilities"]!["hoverProvider"]!.GetValue<bool>());

        JsonObject hoverOrigin = frames.Single(f => f["id"]?.GetValue<int>() == 2);
        Assert.Contains("Point", hoverOrigin["result"]!["contents"]!["value"]!.GetValue<string>());

        JsonObject hoverField = frames.Single(f => f["id"]?.GetValue<int>() == 3);
        Assert.Contains("integer", hoverField["result"]!["contents"]!["value"]!.GetValue<string>());

        JsonObject defAdd = frames.Single(f => f["id"]?.GetValue<int>() == 4);
        Assert.Equal(8, defAdd["result"]!["range"]!["start"]!["line"]!.GetValue<int>());

        JsonObject compOrigin = frames.Single(f => f["id"]?.GetValue<int>() == 5);
        var labels = compOrigin["result"]!.AsArray().Select(n => n!["label"]!.GetValue<string>()).ToList();
        Assert.Contains("x", labels);
        Assert.Contains("y", labels);

        JsonObject sigHelp = frames.Single(f => f["id"]?.GetValue<int>() == 6);
        Assert.Equal(1, sigHelp["result"]!["activeParameter"]!.GetValue<int>());
        string sigLabel = sigHelp["result"]!["signatures"]![0]!["label"]!.GetValue<string>();
        Assert.Contains("a: integer", sigLabel);
        Assert.Contains("b?: integer", sigLabel);

        var diagNotifications = frames.Where(f => f["method"]?.GetValue<string>() == "textDocument/publishDiagnostics").ToList();
        Assert.Equal(2, diagNotifications.Count);
        Assert.DoesNotContain(diagNotifications[0]["params"]!["diagnostics"]!.AsArray(), d => d!["severity"]!.GetValue<int>() == 1);
        Assert.Contains(diagNotifications[1]["params"]!["diagnostics"]!.AsArray(), d => d!["severity"]!.GetValue<int>() == 1);

        JsonObject fmtResp = frames.Single(f => f["id"]?.GetValue<int>() == 7);
        string formatted = fmtResp["result"]![0]!["newText"]!.GetValue<string>();
        Assert.Contains("    return \"oops\"", formatted);
    }

    [Fact]
    public void Cli_parses_lsp_command_and_engine_reports_cameo_1_0_version()
    {
        CameoCommandParse parsed = CameoCommands.Parse(["lsp"]);
        Assert.Null(parsed.Error);
        Assert.IsType<CameoLspCommand>(parsed.Command);
        Assert.Contains(CameoCommands.Descriptions, d => d.Id == "cameo.lsp");

        CameoCommandParse bad = CameoCommands.Parse(["lsp", "--extra"]);
        Assert.NotNull(bad.Error);

        using var engine = CameoEngine.CreateHermetic();
        Value[] res = engine.RunString("return _VERSION");
        Assert.Equal("Cameo 1.0", res[0].AsString);
    }

    [Fact]
    public void Formatter_preserves_and_is_idempotent_on_all_v1_constructs()
    {
        const string messy = """
            readonly record Box {
            x: integer
            y: integer
            }
            union Msg {
            Ping(n: integer),
            Pong
            }
            fn eval(m: Msg, scale: integer = 2) -> integer {
            let d = #{ "a": 1, "b": 2 }
            let s = #[1, 2, 3]
            let v = if 1 in s && !(9 in s) { d.getOr("a", 0) } else { 0 }
            let b = Box { x = v, y = 2 } with { y = scale }
            return match m {
            Msg.Ping(n) if n > 0 => n * b.y,
            Msg.Ping(_) => 0,
            Msg.Pong => b.x
            }
            }
            """;

        string once = CameoFormatter.Format(messy, "v1.cameo");
        string twice = CameoFormatter.Format(once, "v1.cameo");
        Assert.Equal(once, twice);
        Assert.Contains("    x: integer", once);
        Assert.Contains("    return match m {", once);
        Assert.Contains("        Msg.Ping(n) if n > 0 => n * b.y,", once);
    }
}
