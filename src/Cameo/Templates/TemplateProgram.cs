using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Cameo.Runtime;
using Cameo.Runtime.Syntax;
using Cameo.Runtime.Stdlib;
using Cameo.Runtime.Vm;

namespace Cameo.Templates;

/// <summary>A checked template with isolated execution. Simple string projections can
/// copy data directly. Expression evaluation uses a fresh hermetic VM.</summary>
public sealed partial class TemplateProgram
{
    private readonly bool checkedHtml;
    private readonly TextProjection? projection;
    private readonly Proto code;
    private readonly TemplateToken[] sites;
    private readonly JsonObject contract;
    private readonly string contractText;
    private readonly object gate = new();

    // Both the compiled contract and snapshot JSON are immutable. A successful
    // check belongs to this pair only. Weak keys let discarded inputs be collected.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<CameoConfig, object> validated = new();

    // One validator per program: JsonSchema.Net keeps every schema it builds in a global registry.
    private readonly Lazy<CompiledConfigSchema> compiledContract;

    private object ValidateSnapshot(CameoConfig model)
    {
        if (!model.ValidatedAgainst(contractText))
            compiledContract.Value.Validate(ConfigSource.Parse(model.Json));
        // The weak entry may hold plain strings, never a VM or rendered output.
        return (object?)projection?.Bind(model.Json) ?? gate;
    }

    private TemplateProgram(Proto code, TemplateToken[] sites, JsonObject contract, bool checkedHtml, TextProjection? projection)
    {
        this.checkedHtml = checkedHtml;
        this.projection = projection;
        this.code = code;
        this.sites = sites;
        this.contract = contract;
        contractText = contract.ToJsonString();
        compiledContract = new(() => ConfigSchema.Compile(contract));
    }

    private static CameoEngine Engine(string data, Action<long, string>? emit, long steps = 100_000, string locale = "invariant", bool numbers = true)
    {
        var policy = new TemplateLocale(locale, numbers);
        var engine = CameoEngine.CreateHermetic(maxSteps: steps);
        engine.State.Stdout = engine.State.Stderr = TextWriter.Null;
        engine.State.StdoutBytes = engine.State.StderrBytes = Stream.Null;
        engine.State.Stdin = TextReader.Null;
        if (emit == null)
        {
            // Only compilation needs host type declarations. The bytecode below
            // always calls these private functions with the same checked signatures.
            engine.DefineValue("__ctData", data);
            engine.Register("__ctOut", new Action<long,string>(static (_, _) => { }));
            engine.Register("__ctLocal", new Func<double,long,string>(policy.Number));
            engine.Register("__ctPlural", new Func<long,string>(policy.Category));
            engine.DeclareGlobal("global __ctTypst: function(integer, any)");
        }
        else
        {
            // Avoid reflective calls and boxed argument arrays for each emitted fragment.
            // CheckText decodes VM byte strings using the same UTF-8 convention as interop.
            var state = engine.State;
            state.Globals.SetStr("__ctData", LuaText.Encode(data));
            state.Register(state.Globals, "__ctOut", (ref CallContext call) =>
            {
                emit(call.CheckInt(0), call.CheckText(1));
                return 0;
            });
            state.Register(state.Globals, "__ctLocal", (ref CallContext call) =>
                call.Return(LuaText.Encode(policy.Number(call.CheckNumber(0), call.CheckInt(1)))));
            state.Register(state.Globals, "__ctPlural", (ref CallContext call) =>
                call.Return(policy.Category(call.CheckInt(0))));
        }
        return engine;
    }

    /// <summary>Compile a template using Cameo's own expression grammar, type checker and VM.</summary>
    public static TemplateProgram Compile(string text, JsonObject schema, string file = "template.cameot",
        IReadOnlyDictionary<string, string>? partials = null, IReadOnlyDictionary<string,string>? layouts = null)
        => CompileCore(text, schema, file, partials, layouts, null);

    // A compiled plan supplies its closed, read-only schema and the exact
    // standard contract. Give the program its own tree for fallback checks.
    internal static TemplateProgram CompileCore(string text, JsonObject schema, string file,
        IReadOnlyDictionary<string, string>? partials, IReadOnlyDictionary<string, string>? layouts,
        string? standardContract)
    {
        var tree = TemplateSyntax.Compose(text, file, layouts);
        var spec = standardContract is null ? ConfigSchema.Closed(schema) : schema;
        bool typst = TemplateSyntax.IsTypst(text);
        var builder = new Generator(partials, TemplateHtml.Enabled(text)) { TypstMode = typst };
        var origin = new TemplateToken("schema", "", file, 1, 1);
        string type = builder.Type(spec, origin);
        builder.Line($"let __ctRoot = json.decodeAs<{type}>(__ctData).value()", origin);
        if (typst && !spec["properties"]!.AsObject().ContainsKey("data")) builder.Line("let data = __ctRoot", origin);
        foreach (var field in spec["properties"]!.AsObject())
            builder.Line($"let {field.Key} = __ctRoot.{field.Key}", origin);
        builder.Emit(tree);
        using var engine = Engine("{}", null);
        if (typst) TypstLibrary.Enable(engine.Runtime);
        try
        {
            var bytecode = engine.Compile(builder.Source.ToString(), file);
            if (builder.Issues.Count > 0) throw new ConfigException(builder.Issues.ToArray());
            bool html = TemplateHtml.Enabled(text);
            var standard = standardContract is null
                ? ConfigSchema.Standard(spec)
                : JsonNode.Parse(standardContract)!.AsObject();
            return new(bytecode, builder.Map.ToArray(), standard, html,
                html || typst ? null : TextProjection.TryCompile(spec, tree))
            {
                typst = typst ? builder.Typst : null,
                Skeleton = typst ? builder.SkeletonText : null
            };
        }
        catch (CameoCompileException ex)
        {
            if (typst)
                throw new ConfigException([.. builder.Issues, .. ex.Diagnostics.Where(d => !d.IsWarning).Select(d =>
                {
                    var at = builder.Map.ElementAtOrDefault(d.Line - 1) ?? origin;
                    return new ConfigIssue("CTPL001", "", Friendly(LuaText.Decode(d.Message)), at.File, at.Line, at.Column);
                }).Distinct()]);
            var error = ex.Diagnostics.First();
            var site = builder.Map.ElementAtOrDefault(error.Line - 1) ?? origin;
            throw site.Error(LuaText.Decode(error.Message));
        }
    }

    /// <summary>Render an already validated configuration with fresh per-call bindings.</summary>
    public string Render(CameoConfig model, bool html = false) => RenderLocalized(model, "invariant", html);

    /// <summary>Apply an explicit locale to n0 through n9 and integer plural blocks only.</summary>
    public string RenderLocalized(CameoConfig model, string locale, bool html = false)
    {
        bool plain = projection != null && !html && locale == "invariant";
        if (plain && validated.TryGetValue(model, out var cached) && cached is TextProjection.Input ready)
        {
            int length = Volatile.Read(ref ready.PlainLength);
            if (length >= 0) return projection!.Render(ready, length);
        }

        using var buffer = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        WriteCore(model, buffer, html, 4_194_304, 100_000, default, locale);
        string result = buffer.ToString();
        if (plain && validated.TryGetValue(model, out cached) && cached is TextProjection.Input first &&
            first.StepBound < 100_000)
            Volatile.Write(ref first.PlainLength, result.Length);
        return result;
    }

    /// <summary>Stream to a caller-owned writer. Failure can leave a prefix in the writer.
    /// The output budget counts UTF-16 units after escaping, and VM steps count calls and loop back edges.</summary>
    public void Write(CameoConfig model, TextWriter output, bool html = false, int maxCharacters = 4_194_304,
        long maxSteps = 100_000, CancellationToken cancellation = default) =>
        WriteCore(model, output, html, maxCharacters, maxSteps, cancellation, "invariant");

    private void WriteCore(CameoConfig model, TextWriter output, bool html, int maxCharacters,
        long maxSteps, CancellationToken cancellation, string locale)
    {
        ArgumentNullException.ThrowIfNull(output);
        html |= checkedHtml;
        if (maxCharacters < 0 || maxSteps < 1) throw sites[0].Error("Invalid template budget");
        cancellation.ThrowIfCancellationRequested();
        if (!validated.TryGetValue(model, out var input)) input = validated.GetValue(model, ValidateSnapshot);
        int remaining = maxCharacters, padding = 0;
        bool lineStart = true;
        Exception? failure = null;
        void Emit(TemplateToken token, string value)
        {
            if (token.Kind is "push" or "pop")
            {
                padding += (token.Kind == "push" ? 1 : -1) * TemplateSyntax.Indented(token).Width;
                return;
            }
            // Encode a single field before applying the enclosing HTML text policy.
            string chunk = token.Kind switch
            {
                "text" => token.Text,
                "csv" => "\"" + value.Replace("\"", "\"\"") + "\"",
                "jsstr" or "jsonstr" => System.Text.Json.JsonSerializer.Serialize(value),
                "cssstr" => TemplateHtml.Css(value),
                "url" => Uri.EscapeDataString(value),
                _ => value
            };
            if (html && token.Kind is not ("text" or "jsstr" or "cssstr")) chunk = System.Text.Encodings.Web.HtmlEncoder.Default.Encode(chunk);
            try
            {
                cancellation.ThrowIfCancellationRequested();
                if (chunk.Length > remaining) throw token.Error("Output limit exceeded");
                remaining -= chunk.Length;
                if (padding == 0)
                {
                    if (chunk.Length > 0) lineStart = chunk[^1] is '\n' or '\r';
                    output.Write(chunk);
                    return;
                }
                // A logical line can span many callbacks. Charge actual prefix
                // bytes as UTF-16 spaces and leave blank lines untouched.
                int from = 0;
                while (from < chunk.Length)
                {
                    if (lineStart && chunk[from] is not ('\r' or '\n'))
                    {
                        if (padding > remaining) throw token.Error("Output limit exceeded");
                        remaining -= padding;
                        output.Write(new string(' ', padding));
                    }
                    int end = chunk.AsSpan(from).IndexOfAny('\r', '\n');
                    lineStart = end >= 0;
                    int size = lineStart ? end + 1 : chunk.Length - from;
                    output.Write(chunk.AsSpan(from, size));
                    from += size;
                }
            }
            catch (Exception ex)
            {
                // Host interop may convert delegate errors into LuaException. Retain the writer's original failure.
                failure = ex;
                throw;
            }
        }
        // Keep the VM authoritative for tight budgets, including partial writes.
        if (input is TextProjection.Input bound && maxSteps > bound.StepBound)
        {
            if (locale != "invariant") _ = new TemplateLocale(locale);
            cancellation.ThrowIfCancellationRequested();
            projection!.Write(bound, Emit, cancellation);
            return;
        }
        using var engine = Engine(model.Json, (id, value) => Emit(sites[checked((int)id)], value), maxSteps, locale);
        using var registration = cancellation.Register(engine.Runtime.Cancel);
        try
        {
            // Prototypes may acquire VM execution metadata. Never run one concurrently.
            lock (gate)
            {
                cancellation.ThrowIfCancellationRequested();
                engine.Runtime.RunWatched(code, []);
            }
        }
        catch (Exception) when (failure != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
        catch (Exception ex) when (ex is LuaAbortException or LuaException or LuaExitException)
        {
            cancellation.ThrowIfCancellationRequested();
            throw sites[0].Error("Template execution failed: " + ex.Message);
        }
    }

    // These suffixes only apply to a checked string. Quoted colons and ordinary
    // expression syntax are left to the Cameo expression parser.
    internal static (string Body, string Format) SplitDisplay(string text)
    {
        int colon = text.LastIndexOf(':');
        if (colon >= 0)
        {
            string suffix = text[(colon + 1)..];
            if (suffix is "url" or "csv" or "jsonstr" or "cssstr" or "jsstr" || suffix is ['n', >= '0' and <= '9'] || NumberPresentation.Valid(suffix))
                return (text[..colon].TrimEnd(), suffix);
        }
        return (text, "");
    }

    // The index counts visits, independent of the collection's underlying keys.
    internal static (string? Index, string Item, string Collection) Loop(TemplateToken tag)
    {
        var m = Regex.Match(tag.Text, @"\A(?:(\w+)\s*,\s*)?(\w+)\s+in\s+(.+)\z");
        if (!m.Success) throw tag.Error("Expected for [index,] item in collection");
        string? index = m.Groups[1].Success ? Generator.Name(m.Groups[1].Value, tag) : null;
        string item = Generator.Name(m.Groups[2].Value, tag);
        if (index == item) throw tag.Error("Loop names must differ");
        return (index, item, m.Groups[3].Value);
    }

    internal static IEnumerable<string> Arguments(string args) => Generator.Arguments(args);

    private sealed partial class Generator(IReadOnlyDictionary<string, string>? partials, bool checkedHtml)
    {
        private readonly HashSet<string> active = new(StringComparer.Ordinal);
        private readonly Dictionary<string, System.Collections.Immutable.ImmutableArray<TemplateNode>> parsed = new(StringComparer.Ordinal);
        private int includes;

        // Parameters are bound in a child scope. Evaluate all actuals in the caller
        // before introducing any parameter names, including names shadowing locals.
        private void Include(TemplateNode invocation)
        {
            var call = invocation.Token;
            var match = Regex.Match(call.Text, @"^""([a-zA-Z_]\w*)""(?:\s+with\s+(.+))?$");
            string key = match.Groups[1].Value;
            if (!match.Success || partials == null || !partials.TryGetValue(key, out var source))
                throw call.Error("Expected a known named partial");
            if (!active.Add(key) || active.Count > 16 || ++includes > 1000)
                throw call.Error("Recursive or excessive partial expansion");
            if (!parsed.TryGetValue(key, out var nodes)) parsed[key] = nodes = TemplateSyntax.Parse(source, key + ".partial.cameot", TypstMode);
            if (call.Kind == "component") nodes = TemplateSyntax.Fill(invocation, nodes);
            var args = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in Arguments(match.Groups[2].Value))
            {
                int eq = pair.IndexOf('=');
                if (eq < 1) throw call.Error("Expected name = expression");
                string name = Name(pair[..eq].Trim(), call);
                if (!args.TryAdd(name, "__ctArg" + Map.Count)) throw call.Error("Duplicate argument " + name);
                Line($"let {args[name]} = {Expression(pair[(eq + 1)..].Trim(), call)}", call);
            }
            Line("if true {", call);
            int i = 0;
            while (i < nodes.Length && nodes[i].Token.Kind == "param")
            {
                var token = nodes[i++].Token;
                var parts = token.Text.Split(':', StringSplitOptions.TrimEntries);
                if (parts.Length != 2 || parts[1] is not ("integer" or "number" or "string" or "boolean"))
                    throw token.Error("Expected param name: scalarType");
                string name = Name(parts[0], token);
                if (!args.Remove(name, out var local)) throw call.Error("Missing parameter " + name);
                Line($"let {name}: {parts[1]} = {local}", token);
                if (i < nodes.Length && nodes[i].Token is { Kind: "text" } gap && string.IsNullOrWhiteSpace(gap.Text)) i++;
            }
            if (args.Count != 0) throw call.Error("Unknown parameter " + args.Keys.First());
            Emit(nodes.Skip(i));
            Line("}", call);
            active.Remove(key);
        }

        internal static IEnumerable<string> Arguments(string args)
        {
            if (args.Length == 0) yield break;
            int depth = 0, start = 0;
            char quote = '\0';
            for (int i = 0; i < args.Length; i++)
            {
                char c = args[i];
                if (quote != '\0')
                {
                    if (c == '\\') i++;
                    else if (c == quote) quote = '\0';
                }
                else if (c is '\'' or '"') quote = c;
                else if (c is '(' or '[' or '{') depth++;
                else if (c is ')' or ']' or '}') depth--;
                else if (c == ',' && depth == 0) { yield return args[start..i]; start = i + 1; }
            }
            yield return args[start..];
        }

        internal readonly StringBuilder Source = new();
        internal readonly List<TemplateToken> Map = [];
        private int records;

        internal void Line(string source, TemplateToken site)
        {
            if (Map.Count >= 30000 || Source.Length + source.Length > 4_194_304)
                throw site.Error("Generated template exceeds compilation budget");
            Map.Add(site);
            Source.Append(source).Append('\n');
        }

        internal static string Name(string name, TemplateToken site)
        {
            if (name.Length > 128 || name.StartsWith("__ct", StringComparison.Ordinal) ||
                !Regex.IsMatch(name, @"\A[A-Za-z_][A-Za-z0-9_]*\z"))
                throw site.Error("Expected a Cameo identifier");
            return name;
        }

        // Schema names are validated before entering generated code. Neither literal
        // template content nor configuration values are spliced into source.
        internal string Type(JsonObject schema, TemplateToken site)
        {
            string kind = (string)schema["type"]!;
            if (kind == "array") return "List<" + Type(schema["items"]!.AsObject(), site) + ">";
            if (kind is "integer" or "string" or "number" or "boolean") return kind;
            if (kind != "object") throw site.Error("Unsupported template schema type " + kind);
            string record = "__ctRecord" + records++;
            var fields = schema["properties"]!.AsObject()
                .Select(p => Name(p.Key, site) + ": " + Type(p.Value!.AsObject(), site)).ToArray();
            Line("record " + record + " {", site);
            foreach (string field in fields) Line(field, site);
            Line("}", site);
            return record;
        }

        private static string Expression(string source, TemplateToken site)
        {
            if (source.Contains("__ct", StringComparison.Ordinal) || source.Contains("//", StringComparison.Ordinal))
                throw site.Error("Reserved template expression");
            try { _ = Parser.ParseExpression(LuaText.Encode(source), site.File, cameo: true); }
            catch (CameoSyntaxException ex) { throw site.Error(LuaText.Decode(ex.Diagnostic.Message)); }
            return "(" + source + ")";
        }

        private void Display(TemplateToken site)
        {
            var (body, format) = SplitDisplay(site.Text);
            if (!checkedHtml && format is "jsstr" or "cssstr") throw site.Error("Script and CSS fields require #!cameo-html");
            string value = Expression(body, site);
            if (format is "url" or "csv" or "jsonstr" or "cssstr" or "jsstr")
            {
                // Scope the typed temporary so repeated insertions do not consume locals.
                Line("if true {", site);
                Line("let __ctField: string = " + value, site);
                Line($"__ctOut({Map.Count}, __ctField)", site with { Kind = format });
                Line("}", site);
                return;
            }
            if (format is ['n', >= '0' and <= '9'])
            {
                Line("if true {", site);
                Line("let __ctField: number = " + value, site);
                Line($"__ctOut({Map.Count}, __ctLocal(__ctField, {format[1]}))", site);
                Line("}", site);
                return;
            }
            string display = format.Length == 0 ? "tostring(" + value + ")" :
                "string.formatNumber(\"" + format + "\", " + value + ")";
            Line($"__ctOut({Map.Count}, {display})", site);
        }

        internal void Emit(IEnumerable<TemplateNode> nodes)
        {
            if (checkedHtml) TemplateHtml.Check(nodes);
            var list = nodes as IReadOnlyList<TemplateNode> ?? nodes.ToArray();
            for (int i = 0; i < list.Count; i++)
            {
                var node = list[i];
                char next = i + 1 < list.Count && list[i + 1].Token is { Kind: "text", Text: [var c, ..] } ? c : '\0';
                Guarded(node.Token, () => Emit(node, next));
            }
        }

        private void Emit(TemplateNode node, char next)
        {
                var tag = node.Token;
                switch (tag.Kind)
                {
                    case "text": Line($"__ctOut({Map.Count}, \"\")", tag); Static(tag); break;
                    case "print": if (TypstMode) DisplayTypst(tag, next); else Display(tag); break;
                    case "block":
                        Line("if true {", tag);
                        Emit(node.Body);
                        Line("}", tag);
                        break;
                    case "indent":
                        Line($"__ctOut({Map.Count}, \"\")", tag with { Kind = "push" });
                        Include(node with { Token = TemplateSyntax.Indented(tag).Call });
                        Line($"__ctOut({Map.Count}, \"\")", tag with { Kind = "pop" });
                        break;
                    case "component":
                    case "include": Include(node); break;
                    case "slotBinding":
                    {
                        int equals = tag.Text.IndexOf('=');
                        Line("let " + tag.Text[..equals] + "= " + Expression(tag.Text[(equals + 1)..].Trim(), tag), tag);
                        break;
                    }
                    case "let":
                    {
                        int equals = tag.Text.IndexOf('=');
                        if (equals < 1) throw tag.Error("Expected let name = expression");
                        string name = Name(tag.Text[..equals].Trim(), tag);
                        Line($"let {name} = {Expression(tag.Text[(equals + 1)..].Trim(), tag)}", tag);
                        break;
                    }
                    case "for":
                    {
                        var (index, item, collection) = Loop(tag);
                        string counter = "__ctCount" + Map.Count;
                        bool count = index != null || node.Alternatives.Length > 0;
                        var before = scanner?.Clone();
                        if (count)
                        {
                            Line("if true {", tag);
                            Line($"var {counter} = 0", tag);
                        }
                        Line($"for {item} in {Expression(collection, tag)} {{", tag);
                        if (index != null) Line($"let {index} = {counter}", tag);
                        // A separator runs before the next item, so no lookahead or buffering is needed.
                        foreach (var branch in node.Alternatives.Where(b => b.Token.Kind == "between"))
                        {
                            Line($"if {counter} > 0 {{", branch.Token);
                            silent++;
                            Emit(branch.Body);
                            silent--;
                            if (before != null) Balanced(branch.Token, before, "The separator of this loop");
                            Line("}", branch.Token);
                        }
                        if (count) Line($"{counter} += 1", tag);
                        Emit(node.Body);
                        if (before != null) Balanced(tag, before, "The body of this loop");
                        Line("}", tag);
                        foreach (var branch in node.Alternatives.Where(b => b.Token.Kind == "else"))
                        {
                            Line($"if {counter} == 0 {{", branch.Token);
                            silent++;
                            Emit(branch.Body);
                            silent--;
                            if (before != null) Balanced(branch.Token, before, "This else");
                            Line("}", branch.Token);
                        }
                        if (count) Line("}", tag);
                        break;
                    }
                    case "plural":
                    {
                        var before = scanner?.Clone();
                        Line("if true {", tag);
                        Line($"let __ctCardinal: integer = {Expression(tag.Text, tag)}", tag);
                        Line("let __ctCategory = __ctPlural(__ctCardinal)", tag);
                        Line("if __ctCategory == \"one\" {", tag);
                        Emit(node.Body);
                        if (before != null) Balanced(tag, before, "This plural form");
                        foreach (var alt in node.Alternatives)
                        {
                            // Category names are restricted to fixed tokens by the tree parser.
                            Line(alt.Token.Text.Length == 0 ? "} else {" :
                                "} else if __ctCategory == \"" + alt.Token.Text + "\" {", alt.Token);
                            silent++;
                            Emit(alt.Body);
                            silent--;
                            if (before != null) Balanced(alt.Token, before, "This plural form");
                        }
                        Line("}", tag);
                        Line("}", tag);
                        break;
                    }
                    case "if":
                    {
                        // Explicit boolean annotations avoid inheriting truthiness for numbers.
                        int count = 1;
                        void Open(string value, TemplateToken site)
                        {
                            string test = "__ctCondition" + Map.Count;
                            Line($"let {test}: boolean = {Expression(value, site)}", site);
                            Line($"if {test} {{", site);
                        }
                        Open(tag.Text, tag);
                        var before = scanner?.Clone();
                        Emit(node.Body);
                        var arm = scanner;
                        // Without an else the text continues where the block began.
                        bool open = node.Alternatives.Length == 0 || node.Alternatives[^1].Token.Text.Length > 0;
                        if (before != null && open) Balanced(tag, before, "This if block");
                        foreach (var branch in node.Alternatives)
                        {
                            Line("} else {", branch.Token);
                            if (branch.Token.Text.Length > 0)
                            {
                                if (++count > 24) throw branch.Token.Error("Too many conditional branches");
                                Open(branch.Token.Text[3..], branch.Token);
                            }
                            silent++;
                            if (before != null) scanner = before.Clone();
                            Emit(branch.Body);
                            silent--;
                            if (before != null) Balanced(branch.Token, open ? before : arm!, "This branch does not match the first one: it");
                        }
                        while (count-- > 0) Line("}", tag);
                        break;
                    }
                    default: throw tag.Error("Unsupported directive " + tag.Kind);
                }
        }
    }
}
