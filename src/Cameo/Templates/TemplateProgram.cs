using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Cameo.Runtime;
using Cameo.Runtime.Syntax;
using Cameo.Runtime.Stdlib;
using Cameo.Runtime.Vm;

namespace Cameo.Templates;

/// <summary>A checked Cameo bytecode program. Each render gets its own hermetic state.</summary>
public sealed partial class TemplateProgram
{
    private readonly Proto code;
    private readonly TemplateToken[] sites;
    private readonly JsonObject contract;
    private readonly object gate = new();

    private TemplateProgram(Proto code, TemplateToken[] sites, JsonObject contract)
    {
        this.code = code;
        this.sites = sites;
        this.contract = contract;
    }

    private static CameoEngine Engine(string data, Action<long, string> emit)
    {
        var engine = CameoEngine.CreateHermetic(maxSteps: 100_000);
        engine.State.Stdout = engine.State.Stderr = TextWriter.Null;
        engine.State.StdoutBytes = engine.State.StderrBytes = Stream.Null;
        engine.State.Stdin = TextReader.Null;
        engine.DefineValue("__ctData", data);
        engine.Register("__ctOut", emit);
        return engine;
    }

    /// <summary>Compile a template using Cameo's own expression grammar, type checker and VM.</summary>
    public static TemplateProgram Compile(string text, JsonObject schema, string file = "template.cameot")
    {
        var tree = TemplateSyntax.Parse(text, file);
        var spec = ConfigSchema.Closed(schema);
        var builder = new Generator();
        var origin = new TemplateToken("schema", "", file, 1, 1);
        string type = builder.Type(spec, origin);
        builder.Line($"let __ctRoot = json.decodeAs<{type}>(__ctData).value()", origin);
        foreach (var field in spec["properties"]!.AsObject())
            builder.Line($"let {field.Key} = __ctRoot.{field.Key}", origin);
        builder.Emit(tree);
        using var engine = Engine("{}", (_, _) => { });
        try
        {
            return new(engine.Compile(builder.Source.ToString(), file), builder.Map.ToArray(), ConfigSchema.Standard(spec));
        }
        catch (CameoCompileException ex)
        {
            var error = ex.Diagnostics.First();
            var site = builder.Map.ElementAtOrDefault(error.Line - 1) ?? origin;
            throw site.Error(LuaText.Decode(error.Message));
        }
    }

    /// <summary>Render an already validated configuration with fresh per-call bindings.</summary>
    public string Render(CameoConfig model)
    {
        ConfigSchema.Validate(ConfigSource.Parse(model.Json), contract);
        var result = new StringBuilder();
        void Emit(long id, string value)
        {
            var token = sites[checked((int)id)];
            string chunk = token.Kind == "text" ? token.Text : value;
            if (chunk.Length > 4_194_304 - result.Length) throw token.Error("Output limit exceeded");
            result.Append(chunk);
        }
        using var engine = Engine(model.Json, Emit);
        try
        {
            // Prototypes may acquire VM execution metadata. Never run one concurrently.
            lock (gate) engine.Runtime.RunWatched(code, []);
            return result.ToString();
        }
        catch (Exception ex) when (ex is LuaAbortException or LuaException or LuaExitException)
        {
            throw sites[0].Error("Template execution failed: " + ex.Message);
        }
    }

    private sealed partial class Generator
    {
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

        private static string Name(string name, TemplateToken site)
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

        private static string Display(TemplateToken site)
        {
            string body = site.Text;
            int colon = body.LastIndexOf(':');
            if (colon >= 0 && NumberPresentation.Valid(body[(colon + 1)..]))
                return "string.formatNumber(\"" + body[(colon + 1)..] + "\", " + Expression(body[..colon], site) + ")";
            return "tostring(" + Expression(body, site) + ")";
        }

        internal void Emit(IEnumerable<TemplateNode> nodes)
        {
            foreach (var node in nodes)
            {
                var tag = node.Token;
                switch (tag.Kind)
                {
                    case "text": Line($"__ctOut({Map.Count}, \"\")", tag); break;
                    case "print": Line($"__ctOut({Map.Count}, {Display(tag)})", tag); break;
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
                        var match = Regex.Match(tag.Text, @"\A(\w+)\s+in\s+(.+)\z");
                        if (!match.Success) throw tag.Error("Expected for item in collection");
                        string variable = Name(match.Groups[1].Value, tag);
                        Line($"for {variable} in {Expression(match.Groups[2].Value, tag)} {{", tag);
                        Emit(node.Body);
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
                        Emit(node.Body);
                        foreach (var branch in node.Alternatives)
                        {
                            Line("} else {", branch.Token);
                            if (branch.Token.Text.Length > 0)
                            {
                                if (++count > 24) throw branch.Token.Error("Too many conditional branches");
                                Open(branch.Token.Text[3..], branch.Token);
                            }
                            Emit(branch.Body);
                        }
                        while (count-- > 0) Line("}", tag);
                        break;
                    }
                    default: throw tag.Error("Unsupported directive " + tag.Kind);
                }
            }
        }
    }
}
