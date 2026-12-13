using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using System.Text;
using Fluid;

namespace Cameo;

public static partial class CameoTemplate
{
    // Restrict the statically checked surface to paths and simple loops.
    // Fluid still parses and executes the complete expanded template.
    private static readonly Regex Tags = new(@"\{\{[-]?(.*?)[-]?\}\}|\{%[-]?(.*?)[-]?%\}",
        RegexOptions.Singleline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex Name = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant);

    /// <summary>Check every branch against the schema, including branches unreachable for today's input.</summary>
    public static string Check(string template, JsonObject schema, IReadOnlyDictionary<string, string>? partials = null,
        string file = "template.cameot")
    {
        var root = ConfigSchema.Closed(schema);
        var output = new StringBuilder();
        var active = new HashSet<string>(StringComparer.Ordinal);
        var locals = new Stack<(string Name, JsonObject Type)>();
        int remaining = 10000;
        void Expand(string text, string origin)
        {
            if (!active.Add(origin) || active.Count > 16) throw Error("Recursive or excessively deep partial", origin);
            int start = 0, line = 1, depth = locals.Count;
            void Append(string chunk)
            {
                if (chunk.Length + output.Length > 1_048_576) throw Error("Expanded template exceeds limit", origin, line);
                output.Append(chunk);
            }
            JsonObject Resolve(string path)
            {
                var names = path.Split('.');
                JsonObject? current = locals.FirstOrDefault(pair => pair.Name == names[0]).Type;
                int first = current == null ? 0 : 1;
                current ??= root;
                for (int i = first; i < names.Length; ++i)
                {
                    if (!Name.IsMatch(names[i]) || current["properties"]?[names[i]] is not JsonObject next)
                        throw Error($"Undeclared path '{path}'", origin, line);
                    current = next;
                }
                return current;
            }
            if (text.Length > 1_048_576) throw Error("Template exceeds 1 Mi characters", origin);
            bool marked = text.StartsWith("#!cameo\n", StringComparison.Ordinal) || text.StartsWith("#!cameo\r\n", StringComparison.Ordinal);
            bool liquid = text.StartsWith("#!liquid\n", StringComparison.Ordinal) || text.StartsWith("#!liquid\r\n", StringComparison.Ordinal);
            if (marked || liquid)
            {
                text = text[(text.IndexOf('\n') + 1)..];
                line++;
            }
            if (marked || !liquid && !text.Contains("{%") && !text.Contains("{{"))
            {
                // Compile directly into the same bounded output buffer as checked Liquid.
                // The inclusion callback shares lexical loop bindings and the cycle guard.
                Translate(text, origin, line, locals, Resolve, Append, (key, row) =>
                {
                    if (partials == null || !partials.TryGetValue(key, out var part))
                        throw Error($"Unknown partial '{key}'", origin, row);
                    Expand(part, key);
                }, row =>
                {
                    line = row;
                    if (--remaining < 0) throw Error("Too many tags", origin, row);
                });
                active.Remove(origin);
                return;
            }
            foreach (Match tag in Tags.Matches(text))
            {
                if (--remaining < 0) throw Error("Too many tags", origin, line);
                Append(text[start..tag.Index]);
                line += text.AsSpan(start, tag.Index - start).Count('\n');
                start = tag.Index + tag.Length;
                bool print = tag.Groups[1].Success;
                string body = tag.Groups[print ? 1 : 2].Value.Trim();
                string[] words = body.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                bool include = false;
                if (print)
                {
                    var parts = body.Split('|', StringSplitOptions.TrimEntries);
                    var field = Resolve(parts[0]);
                    if (parts.Skip(1).Any(filter => filter is not ("upcase" or "downcase" or "strip" or "escape")) ||
                        parts.Length > 1 && (string?)field["type"] != "string")
                        throw Error("Expected a string and a supported text filter", origin, line);
                }
                else switch (words)
                {
                    case ["for", var variable, "in", var collection] when Name.IsMatch(variable):
                        if (Resolve(collection)["items"] is not JsonObject element)
                            throw Error("Expected an array", origin, line);
                        locals.Push((variable, element));
                        break;
                    case ["endfor"] when locals.Count > depth: locals.Pop(); break;
                    case ["if" or "unless" or "elsif", var condition]:
                        if ((string?)Resolve(condition)["type"] != "boolean") throw Error("Expected a boolean", origin, line);
                        break;
                    case ["else" or "endif" or "endunless"]: break;
                    case ["include", var literal] when literal.Length > 2 && literal[0] == '\'' && literal[^1] == '\'':
                        string key = literal[1..^1];
                        if (!Name.IsMatch(key) || partials == null || !partials.TryGetValue(key, out var part))
                            throw Error($"Unknown partial '{key}'", origin, line);
                        Expand(part, key);
                        include = true;
                        break;
                    default: throw Error("Unsupported typed template tag", origin, line);
                }
                if (!include) Append(tag.Value);
                line += tag.Value.AsSpan().Count('\n');
            }
            if (locals.Count != depth) throw Error("Unclosed loop", origin, line);
            Append(text[start..]);
            active.Remove(origin);
        }
        try { Expand(template, file); }
        catch (RegexMatchTimeoutException) { throw Error("Invalid or excessively complex tag", file); }
        string result = output.ToString();
        if (!Parser.TryParse(result, out _, out var diagnostic)) throw Error(diagnostic ?? "Invalid template", file);
        return result;
    }

    /// <summary>Use sibling files named NAME.partial.cameot as the only available includes.</summary>
    public static string CheckFile(string template, string schema, string? buffer = null)
    {
        string dir = Path.GetDirectoryName(Path.GetFullPath(template))!;
        var partials = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string path in Directory.EnumerateFiles(dir, "*.partial.cameot").Order(StringComparer.Ordinal))
        {
            if (partials.Count == 64) throw Error("Too many partials", template);
            partials.Add(Path.GetFileName(path)[..^".partial.cameot".Length], CameoConfig.Read(path));
        }
        return Check(buffer ?? CameoConfig.Read(template), ConfigSource.Parse(CameoConfig.Read(schema), schema).Root, partials, template);
    }
}
