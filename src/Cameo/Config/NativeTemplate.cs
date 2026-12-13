using System.Text.Json.Nodes;
using Cameo.Runtime.Stdlib;

namespace Cameo;

public static partial class CameoTemplate
{
    // Keep control blocks local to their file. Included templates may read the
    // caller's loop item but cannot close the caller's loop or conditional.
    private readonly record struct Block(bool Loop, int Line, bool HasElse = false);

    private static void Translate(string text, string file, int line,
        Stack<(string Name, JsonObject Type)> locals, Func<string, JsonObject> resolve,
        Action<string> append, Action<string, int> include, Action<int> count)
    {
        var blocks = new Stack<Block>();
        int column = 1;
        ConfigException Fail(string message, int? row = null) =>
            new(new ConfigIssue("CCT002", "", message, file, row ?? line, row == null ? column : 1));

        static bool Identifier(string value) => Name.IsMatch(value) &&
            value is not ("true" or "false" or "nil" or "null" or "blank" or "empty" or "forloop");

        JsonObject Field(string path)
        {
            if (path.Length > 512 || !path.Split('.').All(Identifier))
                throw Fail($"Expected a field path, got '{path}'");
            try { return resolve(path); }
            catch (ConfigException ex) { throw Fail(ex.Issues[0].Message); }
        }

        string Condition(string path)
        {
            bool negate = path.StartsWith('!');
            if (negate) path = path[1..];
            if ((string?)Field(path)["type"] != "boolean") throw Fail($"Expected a boolean at '{path}'");
            return negate ? path + " == false" : path;
        }

        void Print(string body)
        {
            int colon = body.IndexOf(':');
            string path = colon < 0 ? body : body[..colon].TrimEnd();
            string? type = (string?)Field(path)["type"];
            if (type is "array" or "object") throw Fail($"Select a scalar field or iterate over '{path}'");
            if (colon >= 0)
            {
                string spec = body[(colon + 1)..].Trim();
                if (!NumberPresentation.Valid(spec)) throw Fail($"Invalid numeric format '{spec}'");
                if (type is not ("integer" or "number") || spec == "," && type != "integer")
                    throw Fail($"Format '{spec}' does not apply to {type}");
                // The runtime's format grammar excludes quotes and Liquid operators.
                path += " | cameo_format: '" + spec + "'";
            }
            append("{{ " + path + " }}");
        }

        void Tag(string tag) => append("{% " + tag + " %}");
        int start = 0;
        for (int i = 0; i < text.Length;)
        {
            char ch = text[i];
            if (ch == '\n') { line++; column = 1; i++; continue; }
            if (ch is not ('{' or '}')) { column++; i++; continue; }
            count(line);
            append(text[start..i]);
            if (i + 1 < text.Length && text[i + 1] == ch)
            {
                // Emit braces as values so adjacent text cannot introduce Liquid tags.
                append(ch == '{' ? "{{ '{' }}" : "{{ '}' }}");
                start = i += 2;
                column += 2;
                continue;
            }
            if (ch == '}') throw Fail("Unexpected '}'. Use '}}' for a literal brace");
            int end = text.AsSpan(i + 1).IndexOfAny('}', '\n', '{');
            if (end < 0 || text[i + 1 + end] != '}') throw Fail("Unclosed template expression");
            if (end > 1024) throw Fail("Template expression exceeds 1024 characters");
            string body = text.Substring(i + 1, end).Trim();
            var words = body.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            switch (words)
            {
                case ["for", var variable, "in", var path] when Identifier(variable):
                    if (Field(path)["items"] is not JsonObject item) throw Fail($"Expected an array at '{path}'");
                    if (locals.Any(pair => pair.Name == variable)) throw Fail($"Loop variable '{variable}' already active");
                    locals.Push((variable, item));
                    blocks.Push(new(true, line));
                    Tag($"for {variable} in {path}");
                    break;
                case ["if", var condition]:
                    blocks.Push(new(false, line));
                    Tag("if " + Condition(condition));
                    break;
                case ["else", "if", var alternative] when blocks.TryPeek(out var branch) && !branch.Loop && !branch.HasElse:
                    Tag("elsif " + Condition(alternative));
                    break;
                case ["else"] when blocks.TryPeek(out var current) && !current.Loop && !current.HasElse:
                    blocks.Pop();
                    blocks.Push(current with { HasElse = true });
                    Tag("else");
                    break;
                case ["end"] when blocks.TryPop(out var closed):
                    if (closed.Loop) locals.Pop();
                    Tag(closed.Loop ? "endfor" : "endif");
                    break;
                case ["include", var key] when key.Length > 2 && key[0] == '"' && key[^1] == '"' && Name.IsMatch(key[1..^1]):
                    include(key[1..^1], line);
                    break;
                case ["for" or "if" or "else" or "end" or "include", ..]:
                    throw Fail($"Unexpected or malformed directive '{body}'");
                default: Print(body); break;
            }
            if (blocks.Count > 24 || locals.Count > 24) throw Fail("Template nesting exceeds 24 blocks");
            start = i += end + 2;
            column += end + 2;
        }
        if (blocks.TryPeek(out var open)) throw Fail("Missing {end} for this block", open.Line);
        append(text[start..]);
    }
}
