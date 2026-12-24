using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Cameo;

/// <summary>One configuration diagnostic. Paths are escaped JSON pointers and positions are one-based.</summary>
public sealed record ConfigIssue(string Code, string Path, string Message, string File, int Line = 1, int Column = 1);

/// <summary>Collects independent configuration failures without exposing input values.</summary>
public sealed class ConfigException(params ConfigIssue[] issues) : Exception(string.Join("\n", issues.Select(x =>
    $"{x.File}:{x.Line}:{x.Column} {x.Code} {x.Path}: {x.Message}")))
{
    /// <summary>Machine-readable failures.</summary>
    public IReadOnlyList<ConfigIssue> Issues { get; } = issues;
}

/// <summary>Original file position of an assignment.</summary>
public sealed record ConfigOrigin(string File, int Line, int Column, string Kind = "input");

/// <summary>One parsed layer. Preserve source locations independently of JSON value equality.</summary>
public sealed record ConfigSource(string File, JsonObject Root, IReadOnlyDictionary<string, ConfigOrigin> Origins)
{
    internal static string Child(string parent, string key) =>
        parent + "/" + key.Replace("~", "~0").Replace("/", "~1");

    internal ConfigIssue Problem(string code, string path, string message)
    {
        string lookup = path;
        while (!Origins.ContainsKey(lookup) && lookup.Contains('/')) lookup = lookup[..lookup.LastIndexOf('/')];
        var at = Origins.GetValueOrDefault(lookup) ?? new ConfigOrigin(File, 1, 1);
        return new(code, path, message, at.File, at.Line, at.Column);
    }

    internal const int MaxInputBytes = 4 * 1024 * 1024;

    /// <summary>Parse one bounded UTF-8 object, retaining both locations for duplicate names.</summary>
    public static ConfigSource Parse(string text, string file = "input.json") => Parse(text, file, MaxInputBytes);

    internal static ConfigSource Parse(string text, string file, int limit)
    {
        if (Encoding.UTF8.GetByteCount(text) > limit)
            throw new ConfigException(new ConfigIssue("CC001", "", "Input exceeds 4 MiB", file));
        byte[] data = Encoding.UTF8.GetBytes(text);
        var origins = new Dictionary<string, ConfigOrigin>(StringComparer.Ordinal);
        int cursor = 0, line = 1, start = 0;
        try
        {
            var reader = new Utf8JsonReader(data);
            // Scan for origins and duplicates first. Materialize one document
            // below so scalar tokens share JSON storage instead of each owning
            // a separate JsonDocument, metadata buffer and UTF-8 payload.
            void Scan(ref Utf8JsonReader r, string path, int offset)
            {
                // Advance monotonically, counting UTF-8 byte columns like JsonException.
                while (cursor < offset) if (data[cursor++] == 10) { line++; start = cursor; }
                // Only estimate after seeing a substantial document. A bounded
                // comma count avoids repeated dictionary growth for flat lists.
                // Quoted commas can overestimate but never affect parsing.
                if (origins.Count == 32 && data.Length >= 512)
                {
                    int separators = data.AsSpan(0, Math.Min(data.Length, 16_384)).Count((byte)',');
                    origins.EnsureCapacity(Math.Min(512, separators + 2));
                }
                var at = new ConfigOrigin(file, line, offset - start + 1);
                if (!origins.TryAdd(path, at))
                {
                    var previous = origins[path];
                    throw new ConfigException(new ConfigIssue("CC002", path,
                        $"Duplicate key, first declared at {previous.Line}:{previous.Column}", file, line, at.Column));
                }
                if (r.TokenType == JsonTokenType.StartObject)
                {
                    while (r.Read() && r.TokenType != JsonTokenType.EndObject)
                    {
                        int key = (int)r.TokenStartIndex;
                        string name = r.GetString()!;
                        if (!r.Read()) throw new JsonException();
                        Scan(ref r, Child(path, name), key);
                    }
                }
                else if (r.TokenType == JsonTokenType.StartArray)
                {
                    int index = 0;
                    while (r.Read() && r.TokenType != JsonTokenType.EndArray)
                        Scan(ref r, Child(path, (index++).ToString()), (int)r.TokenStartIndex);
                }
            }
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                throw new ConfigException(new ConfigIssue("CC003", "", "Expected an object root", file));
            Scan(ref reader, "", (int)reader.TokenStartIndex);
            if (reader.Read()) throw new JsonException();
            return new(file, JsonNode.Parse(data)!.AsObject(), origins);
        }
        catch (JsonException ex)
        {
            throw new ConfigException(new ConfigIssue("CC004", "", "Malformed JSON", file,
                (int)(ex.LineNumber ?? 0) + 1, (int)(ex.BytePositionInLine ?? 0) + 1));
        }
    }

    /// <summary>Check declared keys at every object boundary. Extension maps opt into extra names.</summary>
    public IReadOnlyList<ConfigIssue> CheckKeys(JsonObject schema)
    {
        var errors = new List<ConfigIssue>();
        void Walk(JsonNode? node, JsonObject spec, string path)
        {
            // Only containers can have declared child keys. Element type
            // mismatches remain the responsibility of schema validation.
            if (node is JsonArray list && spec["items"] is JsonObject item &&
                (item.ContainsKey("properties") || item.ContainsKey("items")))
                for (int i = 0; i < list.Count; ++i)
                    if (list[i] is JsonObject or JsonArray)
                        Walk(list[i], item, Child(path, i.ToString()));
            if (node is not JsonObject obj || spec["properties"] is not JsonObject fields) return;
            foreach (var (key, value) in obj)
            {
                string child = Child(path, key);
                if (fields[key] is JsonObject field) Walk(value, field, child);
                else if (spec["additionalProperties"]?.GetValue<bool>() != true)
                    errors.Add(Problem("CC005", child, "Unknown field"));
            }
        }
        Walk(Root, schema, "");
        return errors;
    }
}
