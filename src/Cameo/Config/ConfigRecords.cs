using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tomlyn.Syntax;

namespace Cameo;

public static partial class ConfigFormats
{
    private const int MaxRecordBytes = 256 * 1024 * 1024;

    /// <summary>Load every record of a data file: the elements of a JSON or YAML list, the rows of a CSV file, or one
    /// object. Positions refer to the file itself. A list may be up to 256 MiB.</summary>
    /// <param name="text">The content of the file.</param>
    /// <param name="file">Its name, which selects the format and appears in messages.</param>
    /// <param name="schema">Tells which CSV columns hold numbers. Without it a column with only numbers holds numbers.</param>
    public static IReadOnlyList<ConfigSource> ParseRecords(string text, string file, JsonObject? schema = null)
    {
        if (text.StartsWith('\uFEFF')) text = text[1..];
        string kind = Path.GetExtension(file).ToLowerInvariant();
        if (kind is ".csv" or ".tsv") return Csv(text, file, kind == ".tsv" ? '\t' : null, schema);
        if (kind == ".cameo") return Split(CameoConfig.Evaluate(text, file, 20_000_000, list: true));
        if (kind is ".yaml" or ".yml")
        {
            var (root, origins) = Guard(file, () => YamlTree(text, file));
            return root is JsonArray ? Split(new(file, new JsonObject { ["r"] = root },
                origins.ToDictionary(p => "/r" + p.Key, p => p.Value))) : [Object(root, origins, file)];
        }
        if (kind == ".json" && text.AsSpan().TrimStart().StartsWith("["))
        {
            // The wrapper only moves columns of the first line.
            const string wrap = "{\"r\":";
            ConfigSource all;
            try { all = ConfigSource.Parse(wrap + text + "}", file, MaxRecordBytes); }
            catch (ConfigException ex)
            {
                throw new ConfigException([.. ex.Issues.Select(i => i with { Path = Strip(i.Path), Column = i.Line == 1 ? Math.Max(1, i.Column - wrap.Length) : i.Column })]);
            }
            return Split(all with { Origins = all.Origins.ToDictionary(p => p.Key,
                p => p.Value.Line == 1 ? p.Value with { Column = Math.Max(1, p.Value.Column - wrap.Length) } : p.Value) });
        }
        return [Parse(text, file)];
    }

    private static string Strip(string path) => path.StartsWith("/r", StringComparison.Ordinal) ? path[2..] : path;

    private static ConfigSource Object(JsonNode? root, Dictionary<string, ConfigOrigin> origins, string file) =>
        new(file, root as JsonObject ?? throw new ConfigException(new ConfigIssue("CC003", "", "Expected an object root", file)), origins);

    // { "r": [ … ] } to one source per element.
    private static List<ConfigSource> Split(ConfigSource all)
    {
        if (all.Root is not { Count: 1 } || all.Root["r"] is not JsonArray list) return [all];
        var maps = Enumerable.Range(0, list.Count).Select(_ => new Dictionary<string, ConfigOrigin>(StringComparer.Ordinal)).ToArray();
        foreach (var (path, at) in all.Origins)
        {
            if (!path.StartsWith("/r/", StringComparison.Ordinal)) continue;
            int end = path.IndexOf('/', 3);
            int index = int.Parse(path.AsSpan(3, (end < 0 ? path.Length : end) - 3), CultureInfo.InvariantCulture);
            maps[index][end < 0 ? "" : path[end..]] = at;
        }
        var items = list.ToArray();
        list.Clear();
        var result = new List<ConfigSource>(items.Length);
        for (int i = 0; i < items.Length; i++)
        {
            if (items[i] is not JsonObject item)
            {
                var at = maps[i].GetValueOrDefault("") ?? new(all.File, 1, 1);
                throw new ConfigException(new ConfigIssue("CC003", "/" + i, "Each record must be an object", at.File, at.Line, at.Column));
            }
            result.Add(new(all.File, item, maps[i]));
        }
        return result;
    }

    private static T Guard<T>(string file, Func<T> parse)
    {
        try { return parse(); }
        catch (YamlDotNet.Core.YamlException ex)
        {
            throw new ConfigException(new ConfigIssue("CC010", "", "Malformed YAML: " + ex.InnerException?.Message + ex.Message, file, (int)ex.Start.Line, (int)ex.Start.Column));
        }
    }

    // Positions of all assignments in a TOML document. The values come from the ordinary reader.
    private static Dictionary<string, ConfigOrigin> TomlOrigins(string text, string file)
    {
        var origins = new Dictionary<string, ConfigOrigin>(StringComparer.Ordinal) { [""] = new(file, 1, 1) };
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var document = Tomlyn.Parsing.SyntaxParser.Parse(text, file, true);
        void Add(string path, SyntaxNode node) =>
            origins.TryAdd(path, new(file, node.Span.Start.Line + 1, node.Span.Start.Column + 1));
        static string Part(SyntaxNode? key) => key switch
        {
            BareKeySyntax bare => bare.Key?.Text ?? "",
            StringValueSyntax quoted => quoted.Value ?? "",
            _ => key?.ToString()?.Trim() ?? ""
        };
        string Path(string parent, KeySyntax? key)
        {
            if (key == null) return parent;
            string path = parent;
            void Step(string name)
            {
                path = ConfigSource.Child(path, name);
                Add(path, key);
                // A name below an array of tables means its latest element.
                if (counts.TryGetValue(path, out int count)) path += "/" + (count - 1);
            }
            Step(Part(key.Key));
            foreach (var item in key.DotKeys) Step(Part(item.Key));
            return path;
        }
        void Visit(ValueSyntax? value, string path)
        {
            if (value is ArraySyntax array)
            {
                int i = 0;
                foreach (var item in array.Items)
                {
                    string child = path + "/" + i++;
                    if (item.Value is { } element) { Add(child, element); Visit(element, child); }
                }
            }
            else if (value is InlineTableSyntax table)
                foreach (var item in table.Items) if (item.KeyValue is { } pair) Visit(pair.Value, Once(Path(path, pair.Key), pair));
        }
        // The reader keeps the last of two equal keys in silence, but TOML forbids the second one.
        var assigned = new HashSet<string>(StringComparer.Ordinal);
        string Once(string path, SyntaxNode at) => assigned.Add(path) ? path : throw new ConfigException(new ConfigIssue("CC010",
            path, $"`{path.TrimStart('/').Replace('/', '.')}` is set twice", file, at.Span.Start.Line + 1, at.Span.Start.Column + 1));
        foreach (var pair in document.KeyValues) Visit(pair.Value, Once(Path("", pair.Key), pair));
        foreach (var table in document.Tables)
        {
            string path;
            if (table is TableArraySyntax && table.Name is { } name)
            {
                // All but the last part are ordinary names.
                string full = "";
                var parts = new List<string> { Part(name.Key) };
                parts.AddRange(name.DotKeys.Select(d => Part(d.Key)));
                for (int i = 0; i < parts.Count; i++)
                {
                    full = ConfigSource.Child(full, parts[i]);
                    Add(full, name);
                    if (i < parts.Count - 1 && counts.TryGetValue(full, out int seen)) full += "/" + (seen - 1);
                }
                int index = counts.GetValueOrDefault(full);
                counts[full] = index + 1;
                path = full + "/" + index;
                Add(path, name);
            }
            else path = Once(Path("", table.Name), table);
            foreach (var pair in table.Items) Visit(pair.Value, Once(Path(path, pair.Key), pair));
        }
        return origins;
    }

    // RFC 4180 with the separator taken from the header. A dotted column name builds a nested object.
    private static List<ConfigSource> Csv(string text, string file, char? separator, JsonObject? schema)
    {
        var rows = new List<List<(string Text, int Line, int Column)>>();
        int first = text.IndexOf('\n');
        string header = first < 0 ? text : text[..first];
        char cut = separator ?? new[] { ',', ';', '\t' }.MaxBy(c => header.Count(h => h == c));
        int at = 0, line = 1, start = 0;
        var row = new List<(string, int, int)>();
        while (at < text.Length)
        {
            int cellLine = line, column = at - start + 1;
            var cell = new StringBuilder();
            if (text[at] == '"')
            {
                for (at++; ; at++)
                {
                    if (at >= text.Length) throw new ConfigException(new ConfigIssue("CC004", "", "This quoted cell is never closed", file, cellLine, column));
                    if (text[at] == '"') { if (at + 1 < text.Length && text[at + 1] == '"') at++; else { at++; break; } }
                    if (text[at] == '\n') { line++; start = at + 1; }
                    cell.Append(text[at]);
                }
                if (at < text.Length && text[at] != cut && text[at] is not ('\r' or '\n'))
                    throw new ConfigException(new ConfigIssue("CC004", "", "Text after a closing quote. Double a quote inside a quoted cell", file, line, at - start + 1));
            }
            else while (at < text.Length && text[at] != cut && text[at] is not ('\r' or '\n')) cell.Append(text[at++]);
            row.Add((cell.ToString(), cellLine, column));
            if (at < text.Length && text[at] == cut)
            {
                at++;
                if (at < text.Length && text[at] is not ('\r' or '\n')) continue;
                row.Add(("", line, at - start + 1));
            }
            if (at < text.Length && text[at] == '\r') at++;
            if (at < text.Length && text[at] == '\n') { at++; line++; start = at; }
            if (row.Count > 1 || row[0].Item1.Length > 0) rows.Add(row);
            row = [];
        }
        if (rows.Count == 0) throw new ConfigException(new ConfigIssue("CC003", "", "The file has no header row", file));
        var names = rows[0].Select(c => c.Text.Trim()).ToArray();
        var issues = new List<ConfigIssue>();
        for (int i = 0; i < names.Length; i++)
            if (names[i].Length == 0 || Array.IndexOf(names, names[i]) != i)
                issues.Add(new("CC002", "", names[i].Length == 0 ? "Empty column name" : $"Column '{names[i]}' appears twice", file, rows[0][i].Line, rows[0][i].Column));
        foreach (var r in rows.Skip(1))
            if (r.Count != names.Length)
                issues.Add(new("CC004", "", $"This row has {r.Count} cells and the header has {names.Length}", file, r[0].Line, 1));
        if (issues.Count > 0) throw new ConfigException([.. issues]);
        string[]?[] paths = [.. names.Select(n => n.Split('.'))];
        string? Kind(int c)
        {
            if (schema == null)
            {
                bool any = false;
                foreach (var r in rows.Skip(1))
                {
                    if (r[c].Text.Length == 0) continue;
                    if (Scalar(r[c].Text, "number") == null) return "string";
                    any = true;
                }
                return any ? "number" : "string";
            }
            JsonNode? node = schema;
            foreach (string part in paths[c]!) node = node?["properties"]?[part];
            return (string?)node?["type"];
        }
        string?[] kinds = [.. Enumerable.Range(0, names.Length).Select(Kind)];
        var result = new List<ConfigSource>(rows.Count - 1);
        foreach (var r in rows.Skip(1))
        {
            var root = new JsonObject();
            var origins = new Dictionary<string, ConfigOrigin>(StringComparer.Ordinal) { [""] = new(file, r[0].Line, 1) };
            for (int c = 0; c < names.Length; c++)
            {
                var (cell, cellLine, column) = r[c];
                // An empty cell in a column of numbers is a missing value.
                if (cell.Length == 0 && kinds[c] != "string") continue;
                var target = root;
                string path = "";
                foreach (string part in paths[c]![..^1])
                {
                    path = ConfigSource.Child(path, part);
                    origins.TryAdd(path, new(file, cellLine, column));
                    if (target[part] is not JsonObject inner) target[part] = inner = [];
                    target = inner;
                }
                string leaf = paths[c]![^1];
                origins[ConfigSource.Child(path, leaf)] = new(file, cellLine, column);
                target[leaf] = Scalar(cell, kinds[c]) ?? JsonValue.Create(cell);
            }
            result.Add(new(file, root, origins));
        }
        return result;
    }

    private static JsonNode? Scalar(string cell, string? kind)
    {
        if (kind == "boolean") return cell is "true" or "false" ? cell == "true" : null;
        if (kind is not ("number" or "integer")) return null;
        string s = cell.Trim();
        if (s.Length == 0 || s[0] != '-' && !char.IsAsciiDigit(s[0])) return null;
        try { return JsonNode.Parse(s) is JsonValue v && v.GetValueKind() == JsonValueKind.Number ? v : null; }
        catch (JsonException) { return null; }
    }
}

/// <summary>Schemas from sample data.</summary>
public static class ConfigInference
{
    /// <summary>Derive a schema from sample records. A field must be present in all of them and keep one type.</summary>
    /// <remarks>Integers widen to numbers. Findings point at the record that differs.</remarks>
    public static JsonObject Infer(IReadOnlyList<ConfigSource> records)
    {
        var issues = new List<ConfigIssue>();
        JsonObject Merge(List<(ConfigSource Source, JsonNode? Node, string Path)> samples)
        {
            string? kind = null;
            foreach (var (source, node, path) in samples)
            {
                string own = node switch
                {
                    JsonObject => "object",
                    JsonArray => "array",
                    null => "null",
                    _ => node.GetValueKind() switch
                    {
                        JsonValueKind.String => "string",
                        JsonValueKind.Number => node.ToJsonString().AsSpan().IndexOfAny('.', 'e', 'E') < 0 && long.TryParse(node.ToJsonString(), out _) ? "integer" : "number",
                        _ => "boolean"
                    }
                };
                if (own == "null") issues.Add(source.Problem("CC014", path, "This value is null. Give it a value, or write a schema with a default and leave the field out"));
                else if (kind == null || kind == own) kind = own;
                else if (kind is "integer" or "number" && own is "integer" or "number") kind = "number";
                else issues.Add(source.Problem("CC014", path, $"This is a {own}, but the same field is a {kind} elsewhere"));
            }
            var spec = new JsonObject { ["type"] = kind ?? "string" };
            if (kind == "array")
                spec["items"] = Merge([.. samples.Where(s => s.Node is JsonArray).SelectMany(s => ((JsonArray)s.Node!).Select((n, i) => (s.Source, n, ConfigSource.Child(s.Path, i.ToString(CultureInfo.InvariantCulture)))))]);
            if (kind == "object")
            {
                var objects = samples.Where(s => s.Node is JsonObject).ToList();
                var fields = new JsonObject();
                foreach (string name in objects.SelectMany(s => ((JsonObject)s.Node!).Select(p => p.Key)).Distinct().ToList())
                {
                    foreach (var s in objects.Where(s => !((JsonObject)s.Node!).ContainsKey(name)))
                        issues.Add(s.Source.Problem("CC011", ConfigSource.Child(s.Path, name), "Field missing here, but present elsewhere. If it is optional, write a schema with a default"));
                    fields[name] = Merge([.. objects.Where(s => ((JsonObject)s.Node!).ContainsKey(name)).Select(s => (s.Source, ((JsonObject)s.Node!)[name], ConfigSource.Child(s.Path, name)))]);
                }
                spec["properties"] = fields;
                spec["required"] = new JsonArray([.. fields.Select(f => (JsonNode)f.Key)]);
            }
            return spec;
        }
        var result = Merge([.. records.Select(r => (r, (JsonNode?)r.Root, ""))]);
        return issues.Count > 0 ? throw new ConfigException([.. issues]) : result;
    }
}
