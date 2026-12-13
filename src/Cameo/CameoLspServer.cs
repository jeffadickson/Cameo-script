using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cameo.Runtime;
using Cameo.Runtime.Syntax;
using Cameo.Runtime.Types;
using Cameo.Runtime.Vm;

namespace Cameo;

/// <summary>
/// Lightweight JSON-RPC 2.0 Language Server Protocol (<c>cameo lsp</c>) over stdio streams,
/// backed directly by <see cref="CameoEngine"/> static analysis and <see cref="CameoFormatter"/>.
/// </summary>
public sealed class CameoLspServer
{
    private sealed class DocumentState
    {
        public required string Uri { get; init; }
        public required string FilePath { get; init; }
        public string Text { get; set; } = "";
        public ConfigSource? Contract { get; set; }
        public Chunk? Ast { get; set; }
        public CheckResult? Check { get; set; }
    }

    private static readonly string[] CameoKeywords =
    [
        "fn", "let", "var", "global", "readonly", "record", "union", "interface", "enum",
        "implements", "extends", "static", "match", "if", "else", "for", "in", "while",
        "return", "break", "continue", "try", "catch", "using", "use", "import", "export", "from",
        "with", "is", "as", "true", "false", "nil", "self"
    ];

    private readonly Stream _input;
    private readonly Stream _output;
    private readonly ICameoLspHostProvider? _hostProvider;
    private readonly Dictionary<string, DocumentState> _docs = new(StringComparer.Ordinal);
    private bool _shutdown;

    /// <summary>Creates a Language Server instance reading JSON-RPC frames from <paramref name="input"/> and writing responses to <paramref name="output"/>.</summary>
    public CameoLspServer(Stream input, Stream output) : this(input, output, null) { }

    /// <summary>Creates a Language Server instance with an optional host provider for domain globals, diagnostics, hover, definitions, and completions.</summary>
    public CameoLspServer(Stream input, Stream output, ICameoLspHostProvider? hostProvider)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _output = output ?? throw new ArgumentNullException(nameof(output));
        _hostProvider = hostProvider;
    }

    /// <summary>Runs the JSON-RPC message loop until <c>exit</c> or EOF. Returns 0 on clean shutdown.</summary>
    public int Run()
    {
        while (TryReadMessage(out string? body))
        {
            if (string.IsNullOrWhiteSpace(body)) continue;
            JsonNode? root;
            try { root = JsonNode.Parse(body); }
            catch (JsonException) { continue; }
            if (root is not JsonObject msg) continue;

            string? method = msg["method"]?.GetValue<string>();
            JsonNode? id = msg["id"];
            JsonObject? @params = msg["params"] as JsonObject;

            if (method == null) continue;

            if (method == "exit")
                return _shutdown ? 0 : 1;

            try
            {
                if (id != null)
                {
                    JsonNode? result = HandleRequest(method, @params);
                    SendResponse(id, result);
                }
                else
                {
                    HandleNotification(method, @params);
                }
            }
            catch (Exception ex) when (id != null)
            {
                SendError(id, -32603, ex.Message);
            }
        }
        return _shutdown ? 0 : 0;
    }

    private JsonNode? HandleRequest(string method, JsonObject? p) => method switch
    {
        "initialize" => HandleInitialize(),
        "shutdown" => HandleShutdown(),
        "textDocument/hover" => HandleHover(p),
        "textDocument/definition" => HandleDefinition(p),
        "textDocument/references" => HandleReferences(p),
        "textDocument/prepareRename" => HandlePrepareRename(p),
        "textDocument/rename" => HandleRename(p),
        "textDocument/codeAction" => HandleCodeAction(p),
        "textDocument/completion" => HandleCompletion(p),
        "textDocument/signatureHelp" => HandleSignatureHelp(p),
        "textDocument/formatting" => HandleFormatting(p),
        _ => null,
    };

    private void HandleNotification(string method, JsonObject? p)
    {
        switch (method)
        {
            case "initialized":
                break;
            case "textDocument/didOpen":
                if (p?["textDocument"] is JsonObject td)
                {
                    string? uri = td["uri"]?.GetValue<string>();
                    string text = td["text"]?.GetValue<string>() ?? "";
                    if (uri != null) UpdateAndPublish(uri, text);
                }
                break;
            case "textDocument/didChange":
                if (p?["textDocument"] is JsonObject ctd && p["contentChanges"] is JsonArray changes && changes.Count > 0)
                {
                    string? uri = ctd["uri"]?.GetValue<string>();
                    string? text = changes[^1]?["text"]?.GetValue<string>();
                    if (uri != null && text != null) UpdateAndPublish(uri, text);
                }
                break;
            case "textDocument/didSave":
                if (p?["textDocument"] is JsonObject std)
                {
                    string? uri = std["uri"]?.GetValue<string>();
                    if (uri != null)
                    {
                        string? text = p["text"]?.GetValue<string>();
                        if (text != null) UpdateAndPublish(uri, text);
                        else if (_docs.TryGetValue(uri, out DocumentState? existing)) UpdateAndPublish(uri, existing.Text);
                    }
                }
                break;
            case "textDocument/didClose":
                if (p?["textDocument"] is JsonObject xtd)
                {
                    string? uri = xtd["uri"]?.GetValue<string>();
                    if (uri != null)
                    {
                        _docs.Remove(uri);
                        PublishDiagnostics(uri, []);
                    }
                }
                break;
        }
    }

    private static JsonObject HandleInitialize() => new()
    {
        ["capabilities"] = new JsonObject
        {
            ["textDocumentSync"] = 1,
            ["hoverProvider"] = true,
            ["definitionProvider"] = true,
            ["referencesProvider"] = true,
            ["renameProvider"] = new JsonObject { ["prepareProvider"] = true },
            ["codeActionProvider"] = true,
            ["documentFormattingProvider"] = true,
            ["completionProvider"] = new JsonObject
            {
                ["triggerCharacters"] = new JsonArray(".")
            },
            ["signatureHelpProvider"] = new JsonObject
            {
                ["triggerCharacters"] = new JsonArray("(", ",")
            }
        },
        ["serverInfo"] = new JsonObject
        {
            ["name"] = "cameo-lsp",
            ["version"] = "1.0.0"
        }
    };

    private JsonNode? HandleShutdown()
    {
        _shutdown = true;
        return null;
    }

    // Use unsaved text and the sibling schema. Checking never evaluates a configuration program.
    private void UpdateAuthoring(string uri, string file, string text)
    {
        var doc = new DocumentState { Uri = uri, FilePath = file, Text = text };
        _docs[uri] = doc;
        var diagnostics = new JsonArray();
        try
        {
            bool config = file.EndsWith(".config.json", StringComparison.OrdinalIgnoreCase);
            string path = config ? file[..^".config.json".Length] + ".schema.json" : Templates.TemplateDocument.SchemaPath(file);
            if (File.Exists(path))
            {
                doc.Contract = ConfigSource.Parse(CameoConfig.Read(path), path);
                if (config) CameoConfig.Resolve(doc.Contract.Root, ConfigSource.Parse(text, file));
                else Templates.TemplateDocument.CheckTarget(file, path, text);
            }
        }
        catch (Exception ex) when (ex is ConfigException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            var lines = SplitLines(text);
            int row = Math.Clamp(ex is ConfigException problem ? problem.Issues[0].Line - 1 : 0, 0, lines.Length - 1);
            // Native template positions already count UTF-16 code units, as LSP requires.
            int first = 0, last = lines[row].Length;
            if (ex is ConfigException native && native.Issues[0] is { Code: "CCT002" or "CTPL001" } issue && issue.File == file)
            {
                first = Math.Clamp(issue.Column - 1, 0, last);
                int closing = lines[row].IndexOf('}', first);
                if (closing >= 0) last = closing + 1;
            }
            diagnostics.Add(new JsonObject { ["source"] = "cameo-config", ["severity"] = 1,
                ["message"] = ex.Message, ["range"] = LibraryRange(row, first, last) });
        }
        PublishDiagnostics(uri, diagnostics);
    }

    private void UpdateAndPublish(string uri, string text)
    {
        string filePath = UriToPath(uri);
        if (filePath.EndsWith(".cameot", StringComparison.OrdinalIgnoreCase) ||
            filePath.EndsWith(".config.json", StringComparison.OrdinalIgnoreCase))
        {
            UpdateAuthoring(uri, filePath, text);
            return;
        }
        var opts = new CameoRuntimeOptions { TypeCheck = true };
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            opts.ModulePaths.AddRange(LibraryPaths.ForDirectory(dir));

        using var engine = new CameoEngine(opts);
        _hostProvider?.ConfigureEngine(engine, uri, filePath);
        var (ast, check) = engine.Analyze(text, filePath);

        _docs[uri] = new DocumentState
        {
            Uri = uri,
            FilePath = filePath,
            Text = text,
            Ast = ast,
            Check = check
        };

        string[] lines = SplitLines(text);
        var diags = new JsonArray();
        foreach (Diagnostic d in check.Errors)
            diags.Add(ToLspDiagnostic(d, lines, severity: 1));
        foreach (Diagnostic w in check.Warnings)
            diags.Add(ToLspDiagnostic(w, lines, severity: 2));
        if (_hostProvider != null)
        {
            foreach (LspHostDiagnostic hd in _hostProvider.GetDiagnostics(uri, filePath, text, ast, check))
            {
                int l = Math.Max(0, hd.Line - 1);
                int sc = Math.Max(0, hd.StartCol - 1);
                int ec = Math.Max(sc + 1, hd.EndCol - 1);
                diags.Add(new JsonObject
                {
                    ["range"] = new JsonObject
                    {
                        ["start"] = new JsonObject { ["line"] = l, ["character"] = sc },
                        ["end"] = new JsonObject { ["line"] = l, ["character"] = ec }
                    },
                    ["severity"] = hd.Severity,
                    ["code"] = hd.Code,
                    ["source"] = hd.Source,
                    ["message"] = hd.Message
                });
            }
        }
        PublishDiagnostics(uri, diags);
    }

    private static JsonObject ToLspDiagnostic(Diagnostic d, string[] lines, int severity)
    {
        int line = Math.Clamp(d.Line - 1, 0, Math.Max(0, lines.Length - 1));
        string lineText = line < lines.Length ? lines[line] : "";
        int startCol = Utf16Column(lineText, d.Col);
        int endCol = startCol;
        while (endCol < lineText.Length && IsIdentChar(lineText[endCol])) endCol++;
        if (endCol == startCol) endCol = Math.Min(lineText.Length, startCol + 1);

        string msg = LuaText.Decode(d.Message);
        string code = d.IsWarning ? "CAMEOWARNING" : "CAMEOTYPE";
        int colon = msg.IndexOf(':');
        if (msg.StartsWith("CAMEO", StringComparison.Ordinal) && colon > 0)
        {
            code = msg[..colon];
            msg = msg[(colon + 1)..].TrimStart();
        }

        return new JsonObject
        {
            ["range"] = new JsonObject
            {
                ["start"] = new JsonObject { ["line"] = line, ["character"] = startCol },
                ["end"] = new JsonObject { ["line"] = line, ["character"] = endCol }
            },
            ["severity"] = severity,
            ["code"] = code,
            ["source"] = "cameo",
            ["message"] = msg
        };
    }

    private void PublishDiagnostics(string uri, JsonArray diagnostics)
    {
        SendNotification("textDocument/publishDiagnostics", new JsonObject
        {
            ["uri"] = uri,
            ["diagnostics"] = diagnostics
        });
    }

    private JsonNode? HandleHover(JsonObject? p)
    {
        if (!TryGetDocPos(p, out DocumentState? doc, out int line, out int ch)) return null;
        string[] lines = SplitLines(doc!.Text);
        if (line < 0 || line >= lines.Length) return null;
        string lineText = lines[line];

        string? detail = null;
        if (TryExtractIdent(lineText, ch, out string ident, out int start, out _))
        {
            // Member access hover: receiver.member
            if (start > 0 && lineText[start - 1] == '.' && TryExtractIdentBefore(lineText, start - 1, out string receiver))
            {
                TType? recvType = ResolveIdentifierType(doc, receiver, line + 1);
                if (recvType != null)
                {
                    TType? memberType = LookupMemberType(recvType, ident);
                    if (memberType != null)
                        detail = $"{receiver}.{ident}: {FormatType(memberType)}";
                }
            }

            if (detail == null)
            {
                SymbolDecl? sym = FindSymbol(doc, ident, line + 1);
                if (sym != null)
                    detail = FormatSymbolHover(sym);
                else if (doc.Check?.Globals != null && doc.Check.Globals.TryGetValue(ident, out var g))
                    detail = FormatGlobalHover(ident, g.Type, g.TypeDef);
            }
        }

        if (detail != null)
        {
            return new JsonObject
            {
                ["contents"] = new JsonObject
                {
                    ["kind"] = "markdown",
                    ["value"] = $"```cameo\n{detail}\n```"
                }
            };
        }

        string? hostMarkdown = _hostProvider?.ResolveHover(doc.Uri, doc.FilePath, doc.Text, line, ch);
        if (hostMarkdown == null) return null;
        return new JsonObject
        {
            ["contents"] = new JsonObject
            {
                ["kind"] = "markdown",
                ["value"] = hostMarkdown
            }
        };
    }

    private List<(int Line, int StartCol, int EndCol)> FindIdentifierOccurrences(DocumentState doc, string ident)
    {
        var hits = new List<(int Line, int StartCol, int EndCol)>();
        List<Token> toks;
        try { toks = Lexer.Tokenize(doc.Text, doc.FilePath, cameo: true); }
        catch { return hits; }

        for (int i = 0; i < toks.Count; i++)
        {
            Token tok = toks[i];
            if (tok.Kind != TokenKind.Name || tok.Text != ident) continue;
            // Skip member-access field names (`obj.ident` / `obj?.ident`) unless preceded by nothing or another context
            if (i > 0 && toks[i - 1].Kind == TokenKind.Op && toks[i - 1].Text is "." or "?.")
                continue;
            int line0 = Math.Max(0, tok.Line - 1);
            int startCol = Math.Max(0, tok.Col - 1);
            hits.Add((line0, startCol, startCol + ident.Length));
        }
        return hits;
    }

    private JsonNode? HandleReferences(JsonObject? p)
    {
        if (!TryGetDocPos(p, out DocumentState? doc, out int line, out int ch)) return new JsonArray();
        string[] lines = SplitLines(doc!.Text);
        if (line < 0 || line >= lines.Length) return new JsonArray();
        if (!TryExtractIdent(lines[line], ch, out string ident, out _, out _)) return new JsonArray();

        bool includeDecl = p?["context"]?["includeDeclaration"]?.GetValue<bool>() ?? true;
        SymbolDecl? decl = FindSymbol(doc, ident, line + 1);
        var arr = new JsonArray();
        foreach (var (ln, sc, ec) in FindIdentifierOccurrences(doc, ident))
        {
            if (!includeDecl && decl != null && ln == decl.Line - 1 && sc == Math.Max(0, decl.Col - 1))
                continue;
            arr.Add(new JsonObject
            {
                ["uri"] = doc.Uri,
                ["range"] = new JsonObject
                {
                    ["start"] = new JsonObject { ["line"] = ln, ["character"] = sc },
                    ["end"] = new JsonObject { ["line"] = ln, ["character"] = ec },
                }
            });
        }
        return arr;
    }

    private JsonNode? HandlePrepareRename(JsonObject? p)
    {
        if (!TryGetDocPos(p, out DocumentState? doc, out int line, out int ch)) return null;
        string[] lines = SplitLines(doc!.Text);
        if (line < 0 || line >= lines.Length) return null;
        if (!TryExtractIdent(lines[line], ch, out string ident, out int start, out int end)) return null;
        if (FindSymbol(doc, ident, line + 1) == null) return null;
        return new JsonObject
        {
            ["range"] = new JsonObject
            {
                ["start"] = new JsonObject { ["line"] = line, ["character"] = start },
                ["end"] = new JsonObject { ["line"] = line, ["character"] = end },
            },
            ["placeholder"] = ident,
        };
    }

    private JsonNode? HandleRename(JsonObject? p)
    {
        if (!TryGetDocPos(p, out DocumentState? doc, out int line, out int ch)) return null;
        string? newName = p?["newName"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(newName) || !(char.IsLetter(newName[0]) || newName[0] == '_')
            || !newName.All(c => char.IsLetterOrDigit(c) || c == '_'))
            return null;
        string[] lines = SplitLines(doc!.Text);
        if (line < 0 || line >= lines.Length) return null;
        if (!TryExtractIdent(lines[line], ch, out string ident, out _, out _)) return null;

        var edits = new JsonArray();
        foreach (var (ln, sc, ec) in FindIdentifierOccurrences(doc, ident))
        {
            edits.Add(new JsonObject
            {
                ["range"] = new JsonObject
                {
                    ["start"] = new JsonObject { ["line"] = ln, ["character"] = sc },
                    ["end"] = new JsonObject { ["line"] = ln, ["character"] = ec },
                },
                ["newText"] = newName,
            });
        }
        return new JsonObject
        {
            ["changes"] = new JsonObject
            {
                [doc.Uri] = edits,
            }
        };
    }

    private JsonNode? HandleCodeAction(JsonObject? p)
    {
        var actions = new JsonArray();
        string? uri = p?["textDocument"]?["uri"]?.GetValue<string>();
        if (uri == null || !_docs.TryGetValue(uri, out DocumentState? doc)) return actions;
        string[] lines = SplitLines(doc.Text);
        if (p?["context"]?["diagnostics"] is not JsonArray diags) return actions;

        foreach (JsonNode? dn in diags)
        {
            if (dn is not JsonObject d) continue;
            string msg = d["message"]?.GetValue<string>() ?? "";
            if (d["range"]?["start"] is not JsonObject st) continue;
            int line = st["line"]?.GetValue<int>() ?? -1;
            int col = st["character"]?.GetValue<int>() ?? -1;
            if (line < 0 || line >= lines.Length || col < 0) continue;
            string lineText = lines[line];

            void AddQuickFix(string title, int sCol, int eCol, string replacement)
            {
                actions.Add(new JsonObject
                {
                    ["title"] = title,
                    ["kind"] = "quickfix",
                    ["edit"] = new JsonObject
                    {
                        ["changes"] = new JsonObject
                        {
                            [uri] = new JsonArray
                            {
                                new JsonObject
                                {
                                    ["range"] = new JsonObject
                                    {
                                        ["start"] = new JsonObject { ["line"] = line, ["character"] = sCol },
                                        ["end"] = new JsonObject { ["line"] = line, ["character"] = eCol },
                                    },
                                    ["newText"] = replacement,
                                }
                            }
                        }
                    }
                });
            }

            if (msg.Contains("omit redundant 'readonly'", StringComparison.OrdinalIgnoreCase) &&
                col + 8 <= lineText.Length && lineText.Substring(col, 8) == "readonly")
            {
                int endCol = col + 8;
                while (endCol < lineText.Length && lineText[endCol] == ' ') endCol++;
                AddQuickFix("Remove redundant 'readonly'", col, endCol, "");
            }
            else if (msg.Contains("unused variable ", StringComparison.OrdinalIgnoreCase) ||
                     msg.Contains("unused argument ", StringComparison.OrdinalIgnoreCase))
            {
                if (TryExtractIdent(lineText, col, out string uname, out int sCol, out int eCol) && !uname.StartsWith('_'))
                    AddQuickFix($"Prefix unused '{uname}' with '_'", sCol, eCol, "_" + uname);
            }
        }
        return actions;
    }

    private static JsonObject LibraryRange(int line, int start, int end) => new()
    {
        ["start"] = new JsonObject { ["line"] = line, ["character"] = start },
        ["end"] = new JsonObject { ["line"] = line, ["character"] = end }
    };

    // Keep local and host resolution as the fallback for incomplete documents.
    private static JsonObject? LibraryDefinition(DocumentState doc, int line, string text, string ident, int start)
    {
        if (doc.Ast == null || Path.GetDirectoryName(doc.FilePath) is not string project) return null;
        foreach (var import in doc.Ast.Body.Stats.OfType<CameoImportStat>())
        {
            if (import.Line > line + 1) continue;
            bool member = start > 0 && text[start - 1] == '.' &&
                TryExtractIdentBefore(text, start - 1, out string receiver) && receiver == import.DefaultName?.Name;
            var binding = import.Named?.FirstOrDefault(n => n.LocalName.Name == ident ||
                (import.Line == line + 1 && n.ExportName == ident));
            bool onModule = import.Line == line + 1 && import.Module.Split('.').Contains(ident);
            if (!member && binding == null && !onModule && import.DefaultName?.Name != ident) continue;
            if (!onModule && FindSymbol(doc, member ? import.DefaultName!.Name : ident, line + 1) is { } local &&
                local.Line > import.Line) continue;
            string? path = LibraryCatalog.Resolve(project, import.Module);
            if (path == null) continue;
            try
            {
                LibraryExport? export = member || binding != null
                    ? LibraryApi.Read(path).FirstOrDefault(x => x.Name == (member ? ident : binding!.ExportName))
                    : null;
                if (export == null && (member || binding != null)) continue;
                int row = Math.Max(0, (export?.Line ?? 1) - 1);
                string declaration = File.ReadLines(path).Skip(row).FirstOrDefault() ?? "";
                int column = export == null ? 0 : Math.Max(0, declaration.IndexOf(export.Name, StringComparison.Ordinal));
                return new JsonObject
                {
                    ["uri"] = new Uri(path).AbsoluteUri,
                    ["range"] = LibraryRange(row, column, Math.Min(declaration.Length, column + (export?.Name.Length ?? 0)))
                };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CameoSyntaxException) { }
        }
        return null;
    }

    private JsonNode? HandleDefinition(JsonObject? p)
    {
        if (TryGetDocPos(p, out var template, out int row, out int column) && template?.Contract is { } schema)
        {
            var rows = SplitLines(template.Text);
            if (row < 0 || row >= rows.Length) return null;
            if (!TryExtractIdent(rows[row], column, out string field, out _, out _)) return null;
            var bindings = Templates.TemplateBindings.Visible(template.Text, schema.Root, row, column);
            if (bindings.TryGetValue(field, out var symbol))
            {
                int r = symbol.Site.Line - 1, c = symbol.Site.Column - 1;
                return new JsonObject { ["uri"] = template.Uri, ["range"] = LibraryRange(r, c, c + 1) };
            }
            if (!schema.Origins.TryGetValue(ConfigSource.Child("/properties", field), out var at)) return null;
            return new JsonObject { ["uri"] = new Uri(schema.File).AbsoluteUri,
                ["range"] = LibraryRange(at.Line - 1, 0, 0) };
        }
        if (!TryGetDocPos(p, out DocumentState? doc, out int line, out int ch)) return null;
        string[] lines = SplitLines(doc!.Text);
        if (line < 0 || line >= lines.Length) return null;
        if (TryExtractIdent(lines[line], ch, out string ident, out int start, out _))
        {
            if (LibraryDefinition(doc, line, lines[line], ident, start) is { } target) return target;
            SymbolDecl? sym = FindSymbol(doc, ident, line + 1);
            if (sym != null)
            {
                int defLine = Math.Max(0, sym.Line - 1);
                string defLineText = defLine < lines.Length ? lines[defLine] : "";
                int defCol = Utf16Column(defLineText, sym.Col);
                return new JsonObject
                {
                    ["uri"] = doc.Uri,
                    ["range"] = new JsonObject
                    {
                        ["start"] = new JsonObject { ["line"] = defLine, ["character"] = defCol },
                        ["end"] = new JsonObject { ["line"] = defLine, ["character"] = defCol + sym.Name.Length }
                    }
                };
            }
        }

        LspHostLocation? hostLoc = _hostProvider?.ResolveDefinition(doc.Uri, doc.FilePath, doc.Text, line, ch);
        if (hostLoc == null) return null;
        int hl = Math.Max(0, hostLoc.Line - 1);
        int hsc = Math.Max(0, hostLoc.StartCol - 1);
        int hec = Math.Max(hsc + 1, hostLoc.EndCol - 1);
        return new JsonObject
        {
            ["uri"] = hostLoc.Uri,
            ["range"] = new JsonObject
            {
                ["start"] = new JsonObject { ["line"] = hl, ["character"] = hsc },
                ["end"] = new JsonObject { ["line"] = hl, ["character"] = hec }
            }
        };
    }

    private JsonNode? HandleCompletion(JsonObject? p)
    {
        if (TryGetDocPos(p, out var template, out int row, out int column) && template?.Contract is { } schema)
        {
            var fields = new JsonArray();
            var bindings = Templates.TemplateBindings.Visible(template.Text, schema.Root, row, column);
            var rows = SplitLines(template.Text);
            string templatePrefix = row >= 0 && row < rows.Length ? rows[row][..Math.Clamp(column, 0, rows[row].Length)] : "";
            var member = System.Text.RegularExpressions.Regex.Match(templatePrefix, @"(\w+)\.\w*$");
            var scope = schema.Root;
            if (member.Success && bindings.TryGetValue(member.Groups[1].Value, out var binding) && binding.Schema != null)
                scope = binding.Schema;
            else
                foreach (var local in bindings.Values)
                    fields.Add(new JsonObject { ["label"] = local.Name, ["kind"] = 6, ["detail"] = local.Site.Kind });
            if (scope["properties"] is JsonObject props)
                foreach (var field in props)
                    if (field.Value is JsonObject def)
                        fields.Add(new JsonObject { ["label"] = field.Key, ["kind"] = 10,
                            ["detail"] = def["type"]?.ToString(), ["documentation"] = def["description"]?.ToString() });
            return fields;
        }
        if (!TryGetDocPos(p, out DocumentState? doc, out int line, out int ch)) return new JsonArray();
        string[] lines = SplitLines(doc!.Text);
        string lineText = line >= 0 && line < lines.Length ? lines[line] : "";
        int cursor = Math.Clamp(ch, 0, lineText.Length);

        var items = new JsonArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // A partial use path may not parse yet. Resolve it from the current
        // line so completion still works after a namespace separator.
        string before = lineText[..cursor].TrimStart();
        if (before.StartsWith("use ", StringComparison.Ordinal) &&
            Path.GetDirectoryName(doc.FilePath) is string project && Directory.Exists(project))
        {
            string typed = before[4..].TrimStart();
            if (typed.All(c => IsIdentChar(c) || c == '.'))
            {
                try
                {
                    foreach (var pair in LibraryCatalog.List(project))
                        if (pair.Key.StartsWith(typed, StringComparison.Ordinal))
                            items.Add(new JsonObject
                            {
                                ["label"] = pair.Key, ["kind"] = 9, ["detail"] = pair.Value,
                                ["textEdit"] = new JsonObject
                                {
                                    ["range"] = LibraryRange(line, cursor - typed.Length, cursor),
                                    ["newText"] = pair.Key
                                }
                            });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                return items;
            }
        }

        // Check if completing after `receiver.` (optionally with partial prefix).
        int scan = cursor;
        while (scan > 0 && IsIdentChar(lineText[scan - 1])) scan--;
        string prefix = lineText[scan..cursor];
        if (scan > 0 && lineText[scan - 1] == '.' && TryExtractIdentBefore(lineText, scan - 1, out string receiver))
        {
            // A trailing dot leaves the file without a complete AST. Parse
            // earlier standalone imports only, and never run their initializers.
            if (doc.Ast == null && Path.GetDirectoryName(doc.FilePath) is string root)
            {
                foreach (string candidate in lines.Take(line).Reverse())
                {
                    string statement = candidate.TrimStart();
                    if (!statement.StartsWith("use ", StringComparison.Ordinal) &&
                        !statement.StartsWith("import ", StringComparison.Ordinal)) continue;
                    try
                    {
                        var binding = Parser.ParseCameo(statement, doc.FilePath).Body.Stats
                            .OfType<CameoImportStat>().FirstOrDefault(i => i.DefaultName?.Name == receiver);
                        if (binding == null || LibraryCatalog.Resolve(root, binding.Module) is not string path) continue;
                        foreach (var export in LibraryApi.Read(path))
                            if (export.Name.StartsWith(prefix, StringComparison.Ordinal) && seen.Add(export.Name))
                                items.Add(new JsonObject { ["label"] = export.Name, ["detail"] = binding.Module });
                        return items;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CameoSyntaxException) { }
                }
            }
            TType? recvType = ResolveIdentifierType(doc, receiver, line + 1);
            if (recvType != null)
            {
                foreach (var (name, memberType, kind) in EnumerateMembers(recvType))
                {
                    if (!name.StartsWith(prefix, StringComparison.Ordinal) || !seen.Add(name)) continue;
                    items.Add(new JsonObject
                    {
                        ["label"] = name,
                        ["kind"] = kind,
                        ["detail"] = FormatType(memberType)
                    });
                }
            }
            return items;
        }

        if (_hostProvider != null)
        {
            foreach (LspHostCompletion hc in _hostProvider.GetCompletions(doc.Uri, doc.FilePath, doc.Text, line, ch))
            {
                if (!seen.Add(hc.Label)) continue;
                var obj = new JsonObject
                {
                    ["label"] = hc.Label,
                    ["kind"] = hc.Kind
                };
                if (hc.Detail != null) obj["detail"] = hc.Detail;
                if (hc.Documentation != null) obj["documentation"] = hc.Documentation;
                items.Add(obj);
            }
        }

        if (doc.Check?.Symbols != null)
        {
            foreach (SymbolDecl sym in doc.Check.Symbols)
            {
                if (sym.Name.StartsWith("__", StringComparison.Ordinal) || !sym.Name.StartsWith(prefix, StringComparison.Ordinal))
                    continue;
                if (!seen.Add(sym.Name)) continue;
                int kind = sym.Kind switch
                {
                    "function" => 3,
                    "type" => 22,
                    "argument" => 6,
                    _ => 6
                };
                items.Add(new JsonObject
                {
                    ["label"] = sym.Name,
                    ["kind"] = kind,
                    ["detail"] = FormatSymbolHover(sym)
                });
            }
        }
        if (doc.Check?.Globals != null)
        {
            foreach (var kv in doc.Check.Globals)
            {
                if (kv.Key.StartsWith("__", StringComparison.Ordinal) || !kv.Key.StartsWith(prefix, StringComparison.Ordinal))
                    continue;
                if (!seen.Add(kv.Key)) continue;
                TType? t = kv.Value.Type ?? kv.Value.TypeDef;
                int kind = t is FuncType or PolyType ? 3 : kv.Value.TypeDef != null ? 22 : 9;
                items.Add(new JsonObject
                {
                    ["label"] = kv.Key,
                    ["kind"] = kind,
                    ["detail"] = FormatGlobalHover(kv.Key, kv.Value.Type, kv.Value.TypeDef)
                });
            }
        }
        foreach (string kw in CameoKeywords)
        {
            if (!kw.StartsWith(prefix, StringComparison.Ordinal) || !seen.Add(kw)) continue;
            items.Add(new JsonObject { ["label"] = kw, ["kind"] = 14 });
        }
        return items;
    }

    private JsonNode? HandleSignatureHelp(JsonObject? p)
    {
        if (!TryGetDocPos(p, out DocumentState? doc, out int line, out int ch)) return null;
        string[] lines = SplitLines(doc!.Text);
        if (line < 0 || line >= lines.Length) return null;
        string lineText = lines[line];
        int cursor = Math.Clamp(ch, 0, lineText.Length);

        // Scan backward to find unmatched '(' and count top-level commas.
        int depth = 0, commas = 0, openPos = -1;
        for (int i = cursor - 1; i >= 0; i--)
        {
            char c = lineText[i];
            if (c is ')' or ']' or '}') depth++;
            else if (c is '[' or '{') { if (depth > 0) depth--; }
            else if (c == '(')
            {
                if (depth == 0) { openPos = i; break; }
                depth--;
            }
            else if (c == ',' && depth == 0) commas++;
        }
        if (openPos <= 0) return null;

        int endName = openPos;
        while (endName > 0 && char.IsWhiteSpace(lineText[endName - 1])) endName--;
        if (!TryExtractIdentBefore(lineText, endName, out string calleeName)) return null;
        int startName = endName - calleeName.Length;

        TType? fnType = null;
        if (startName > 0 && lineText[startName - 1] == '.' && TryExtractIdentBefore(lineText, startName - 1, out string receiver))
        {
            TType? rt = ResolveIdentifierType(doc, receiver, line + 1);
            if (rt != null) fnType = LookupMemberType(rt, calleeName);
        }
        else
        {
            fnType = ResolveIdentifierType(doc, calleeName, line + 1);
        }

        var funcs = new List<FuncType>();
        if (fnType is FuncType single) funcs.Add(single);
        else if (fnType is PolyType poly) funcs.AddRange(poly.Overloads);
        if (funcs.Count == 0) return null;

        var sigs = new JsonArray();
        foreach (FuncType ft in funcs)
        {
            int startIdx = ft.IsMethod && ft.Params.Count > 0 ? 1 : 0;
            var paramLabels = new List<string>();
            var paramObjs = new JsonArray();
            for (int i = startIdx; i < ft.Params.Count; i++)
            {
                string pname = ft.ParamNames != null && i < ft.ParamNames.Count && !string.IsNullOrEmpty(ft.ParamNames[i])
                    ? ft.ParamNames[i]!
                    : $"arg{i - startIdx + 1}";
                string opt = i < ft.Optional.Count && ft.Optional[i] ? "?" : "";
                string label = $"{pname}{opt}: {FormatType(ft.Params[i])}";
                paramLabels.Add(label);
                paramObjs.Add(new JsonObject { ["label"] = label });
            }
            string ret = ft.Returns.Count > 0 ? " -> " + string.Join(", ", ft.Returns.Select(FormatType)) : "";
            sigs.Add(new JsonObject
            {
                ["label"] = $"{calleeName}({string.Join(", ", paramLabels)}){ret}",
                ["parameters"] = paramObjs
            });
        }

        return new JsonObject
        {
            ["signatures"] = sigs,
            ["activeSignature"] = 0,
            ["activeParameter"] = commas
        };
    }

    private JsonNode? HandleFormatting(JsonObject? p)
    {
        string? uri = p?["textDocument"]?["uri"]?.GetValue<string>();
        if (uri == null || !_docs.TryGetValue(uri, out DocumentState? doc)) return new JsonArray();
        CameoFormatOutcome outcome = CameoFormatter.TryFormat(doc.Text, doc.FilePath);
        if (outcome.Diagnostic != null || outcome.Formatted == null || !outcome.Changed)
            return new JsonArray();

        string[] lines = SplitLines(doc.Text);
        int endLine = Math.Max(0, lines.Length - 1);
        int endCol = lines.Length > 0 ? lines[^1].Length : 0;
        return new JsonArray
        {
            new JsonObject
            {
                ["range"] = new JsonObject
                {
                    ["start"] = new JsonObject { ["line"] = 0, ["character"] = 0 },
                    ["end"] = new JsonObject { ["line"] = endLine, ["character"] = endCol }
                },
                ["newText"] = outcome.Formatted
            }
        };
    }

    // ------------------------------------------------------------------ symbol & type helpers

    private static SymbolDecl? FindSymbol(DocumentState doc, string name, int oneBasedLine)
    {
        if (doc.Check?.Symbols == null) return null;
        SymbolDecl? bestBefore = null;
        SymbolDecl? firstAny = null;
        foreach (SymbolDecl s in doc.Check.Symbols)
        {
            if (s.Name != name) continue;
            firstAny ??= s;
            if (s.Line <= oneBasedLine) bestBefore = s;
        }
        return bestBefore ?? firstAny;
    }

    private static TType? ResolveIdentifierType(DocumentState doc, string name, int oneBasedLine)
    {
        SymbolDecl? sym = FindSymbol(doc, name, oneBasedLine);
        if (sym != null) return sym.Type ?? sym.TypeDef;
        if (doc.Check?.Globals != null && doc.Check.Globals.TryGetValue(name, out var g))
            return g.Type ?? g.TypeDef;
        return null;
    }

    private static TType? LookupMemberType(TType owner, string member)
    {
        RecordType? rec = UnwrapRecord(owner);
        if (rec == null) return null;
        if (rec.Fields.TryGetValue(member, out TType? ft)) return ft;
        if (rec.Nested.TryGetValue(member, out TType? nt)) return nt;
        return null;
    }

    private static IEnumerable<(string Name, TType Type, int Kind)> EnumerateMembers(TType owner)
    {
        RecordType? rec = UnwrapRecord(owner);
        if (rec == null) yield break;
        foreach (string name in rec.FieldOrder)
        {
            if (name.StartsWith("__", StringComparison.Ordinal)) continue;
            if (rec.Fields.TryGetValue(name, out TType? ft))
            {
                int kind = ft is FuncType or PolyType ? 2 : 5;
                yield return (name, ft, kind);
            }
        }
        foreach (var kv in rec.Fields)
        {
            if (kv.Key.StartsWith("__", StringComparison.Ordinal) || rec.FieldOrder.Contains(kv.Key)) continue;
            int kind = kv.Value is FuncType or PolyType ? 2 : 5;
            yield return (kv.Key, kv.Value, kind);
        }
        foreach (var kv in rec.Nested)
            yield return (kv.Key, kv.Value, 22);
    }

    private static RecordType? UnwrapRecord(TType t) => t switch
    {
        RecordType r => r,
        InstType i => i.Def,
        QuantityType q => q.Def,
        _ => null
    };

    private static string FormatSymbolHover(SymbolDecl sym)
    {
        if (sym.Kind == "type" && sym.TypeDef != null)
        {
            if (sym.TypeDef is RecordType rec)
            {
                if (rec.IsAlgebraicUnion && rec.UnionCases != null)
                    return $"union {rec.Name} {{ {string.Join(", ", rec.UnionCases.Select(c => c.FieldTypes.Count == 0 ? c.Name : $"{c.Name}({string.Join(", ", c.FieldTypes.Select(FormatType))})"))} }}";
                string kw = rec.IsInterface ? "interface" : rec.IsReadonly ? "readonly record" : "record";
                return $"{kw} {rec.Name}";
            }
            if (sym.TypeDef is EnumType en)
                return $"enum {en.Name} {{ {string.Join(", ", en.Values.Select(v => $"\"{v}\""))} }}";
            return $"type {sym.Name} = {FormatType(sym.TypeDef)}";
        }
        string prefix = sym.Kind == "function" ? "fn" : sym.Kind == "argument" ? "param" : "let";
        return $"{prefix} {sym.Name}: {FormatType(sym.Type)}";
    }

    private static string FormatGlobalHover(string name, TType? type, TType? typeDef)
    {
        if (type != null) return $"{name}: {FormatType(type)}";
        if (typeDef != null) return $"type {name} = {FormatType(typeDef)}";
        return name;
    }

    private static string FormatType(TType? t) => t == null ? "any" : t.Show();

    // ------------------------------------------------------------------ text & framing helpers

    private bool TryGetDocPos(JsonObject? p, out DocumentState? doc, out int line, out int ch)
    {
        doc = null; line = 0; ch = 0;
        string? uri = p?["textDocument"]?["uri"]?.GetValue<string>();
        JsonObject? pos = p?["position"] as JsonObject;
        if (uri == null || pos == null || !_docs.TryGetValue(uri, out doc)) return false;
        line = pos["line"]?.GetValue<int>() ?? 0;
        ch = pos["character"]?.GetValue<int>() ?? 0;
        return true;
    }

    private static bool TryExtractIdent(string line, int col, out string ident, out int start, out int end)
    {
        ident = ""; start = 0; end = 0;
        if (line.Length == 0) return false;
        int idx = Math.Clamp(col, 0, line.Length);
        if (idx == line.Length || !IsIdentChar(line[idx]))
        {
            if (idx > 0 && IsIdentChar(line[idx - 1])) idx--;
            else return false;
        }
        start = idx;
        while (start > 0 && IsIdentChar(line[start - 1])) start--;
        end = idx + 1;
        while (end < line.Length && IsIdentChar(line[end])) end++;
        ident = line[start..end];
        return ident.Length > 0 && !char.IsAsciiDigit(ident[0]);
    }

    private static bool TryExtractIdentBefore(string line, int endExclusive, out string ident)
    {
        ident = "";
        int i = endExclusive;
        while (i > 0 && IsIdentChar(line[i - 1])) i--;
        if (i == endExclusive) return false;
        ident = line[i..endExclusive];
        return ident.Length > 0 && !char.IsAsciiDigit(ident[0]);
    }

    private static bool IsIdentChar(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';

    private static string[] SplitLines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');

    private static int Utf16Column(string line, int oneBasedByteCol)
    {
        int remaining = Math.Max(0, oneBasedByteCol - 1);
        int offset = 0;
        while (offset < line.Length && remaining > 0)
        {
            int width = Encoding.UTF8.GetByteCount(line.AsSpan(offset, 1));
            if (remaining < width) break;
            remaining -= width;
            offset++;
        }
        return offset;
    }

    private static string UriToPath(string uri)
    {
        if (Uri.TryCreate(uri, UriKind.Absolute, out Uri? parsed) && parsed.IsFile)
            return parsed.LocalPath;
        return uri;
    }

    private bool TryReadMessage(out string? body)
    {
        body = null;
        int contentLength = -1;
        var headerLine = new List<byte>(64);
        while (true)
        {
            headerLine.Clear();
            while (true)
            {
                int b = _input.ReadByte();
                if (b < 0) return false;
                if (b == '\n') break;
                if (b != '\r') headerLine.Add((byte)b);
            }
            if (headerLine.Count == 0) break;
            string line = Encoding.ASCII.GetString(headerLine.ToArray());
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                string raw = line["Content-Length:".Length..].Trim();
                if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int len))
                    contentLength = len;
            }
        }
        if (contentLength < 0) return false;
        byte[] buf = new byte[contentLength];
        int read = 0;
        while (read < contentLength)
        {
            int n = _input.Read(buf, read, contentLength - read);
            if (n <= 0) return false;
            read += n;
        }
        body = Encoding.UTF8.GetString(buf);
        return true;
    }

    private void SendResponse(JsonNode id, JsonNode? result)
    {
        var envelope = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id.DeepClone(),
            ["result"] = result
        };
        WriteMessage(envelope);
    }

    private void SendError(JsonNode id, int code, string message)
    {
        var envelope = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id.DeepClone(),
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message
            }
        };
        WriteMessage(envelope);
    }

    private void SendNotification(string method, JsonObject @params)
    {
        var envelope = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
            ["params"] = @params
        };
        WriteMessage(envelope);
    }

    private void WriteMessage(JsonObject obj)
    {
        byte[] payload = Encoding.UTF8.GetBytes(obj.ToJsonString());
        byte[] header = Encoding.ASCII.GetBytes($"Content-Length: {payload.Length}\r\n\r\n");
        _output.Write(header, 0, header.Length);
        _output.Write(payload, 0, payload.Length);
        _output.Flush();
    }
}
