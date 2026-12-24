using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tomlyn;
using Tomlyn.Model;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.Serialization;

namespace Cameo;

/// <summary>Portable JSON-shaped documents and allocation-free integer constants for C and C++.</summary>
public static partial class ConfigFormats
{
    // Accept JSON scalar spellings in YAML. Anchors and user tags are outside the portable profile.
    private static (JsonNode? Root, Dictionary<string, ConfigOrigin> Origins) YamlTree(string text, string file)
    {
        var origins = new Dictionary<string, ConfigOrigin>(StringComparer.Ordinal);
        var parser = new Parser(new StringReader(text));
        parser.Consume<StreamStart>();
        parser.Consume<DocumentStart>();
        JsonNode? Value(int depth, string path)
        {
            if (parser.Current is { } here) origins.TryAdd(path, new(file, (int)here.Start.Line, (int)here.Start.Column));
            if (depth > 64 || parser.Current is NodeEvent node && (!node.Anchor.IsEmpty || !node.Tag.IsEmpty))
                throw ConfigSchema.Invalid("Unsupported YAML depth, anchor or tag");
            if (parser.TryConsume<MappingStart>(out _))
            {
                var map = new JsonObject();
                while (!parser.TryConsume<MappingEnd>(out _))
                {
                    var key = parser.Consume<Scalar>();
                    if (!key.Anchor.IsEmpty || !key.Tag.IsEmpty || map.ContainsKey(key.Value))
                        throw ConfigSchema.Invalid("Invalid or duplicate YAML key");
                    string child = ConfigSource.Child(path, key.Value);
                    origins[child] = new(file, (int)key.Start.Line, (int)key.Start.Column);
                    map.Add(key.Value, Value(depth + 1, child));
                }
                return map;
            }
            if (parser.TryConsume<SequenceStart>(out _))
            {
                var list = new JsonArray();
                while (!parser.TryConsume<SequenceEnd>(out _)) list.Add(Value(depth + 1, path + "/" + list.Count));
                return list;
            }
            var token = parser.Consume<Scalar>();
            string s = token.Value;
            if (token.Style == ScalarStyle.Plain)
            {
                if (s is "" or "null") return null;
                if (s is "true" or "false") return s == "true";
                if (s[0] == '-' || char.IsAsciiDigit(s[0]))
                {
                    try { if (JsonNode.Parse(s) is JsonValue number && number.GetValueKind() == JsonValueKind.Number) return number; }
                    catch (JsonException) { /* Plain text such as 12 MHz. */ }
                }
            }
            return s;
        }
        var result = Value(0, "");
        parser.Consume<DocumentEnd>();
        parser.Consume<StreamEnd>();
        return (result, origins);
    }

    /// <summary>Load one mapping. Source coordinates refer to the given text in every format.</summary>
    public static ConfigSource Parse(string text, string file)
    {
        try
        {
            if (Path.GetExtension(file) is ".yaml" or ".yml")
            {
                if (Encoding.UTF8.GetByteCount(text) > ConfigSource.MaxInputBytes) throw ConfigSchema.Invalid("Input exceeds 4 MiB");
                var (root, origins) = YamlTree(text, file);
                return new(file, root as JsonObject ?? throw ConfigSchema.Invalid("Expected YAML mapping"), origins);
            }
            string json = Path.GetExtension(file) switch
            {
                ".toml" => JsonSerializer.Serialize(TomlSerializer.Deserialize<Dictionary<string, object>>(text)),
                ".json" => text,
                _ => throw ConfigSchema.Invalid("Expected JSON, YAML, TOML or Cameo")
            };
            var source = ConfigSource.Parse(json, file);
            return Path.GetExtension(file) == ".toml" ? source with { Origins = TomlOrigins(text, file) } : source;
        }
        catch (Exception ex) when (ex is not (ConfigException or OutOfMemoryException))
        {
            throw ConfigSchema.Invalid($"Invalid document {file}: {ex.Message}");
        }
    }

    // Tomlyn's untyped converter requires native containers for nested tables and lists.
    private static TomlTable Table(JsonElement value)
    {
        var table = new TomlTable();
        foreach (var field in value.EnumerateObject()) table.Add(field.Name, Convert(field.Value, true)!);
        return table;
    }

    private static TomlArray List(JsonElement value)
    {
        var array = new TomlArray();
        foreach (var item in value.EnumerateArray()) array.Add(Convert(item, true)!);
        return array;
    }

    private static object? Convert(JsonElement value, bool toml) => value.ValueKind switch
    {
        JsonValueKind.Object when toml => Table(value),
        JsonValueKind.Array when toml => List(value),
        JsonValueKind.Object => value.EnumerateObject().ToDictionary(p => p.Name, p => Convert(p.Value, toml)),
        JsonValueKind.Array => value.EnumerateArray().Select(x => Convert(x, toml)).ToList(),
        JsonValueKind.String => value.GetString(),
        JsonValueKind.True or JsonValueKind.False => value.GetBoolean(),
        JsonValueKind.Number when value.TryGetInt64(out long n) => n,
        JsonValueKind.Number when double.IsFinite(value.GetDouble()) => value.GetDouble(),
        JsonValueKind.Null when !toml => null,
        _ => throw ConfigSchema.Invalid("Unrepresentable scalar in output format")
    };

    /// <summary>Reject lossy document conversions by checking the result against the input tree.</summary>
    public static string Export(CameoConfig model, string format)
    {
        if (format == "json") return model.Json + "\n";
        using var doc = JsonDocument.Parse(model.Json);
        if (format == "header") return Header(doc.RootElement);
        try
        {
            var data = Convert(doc.RootElement, format == "toml")!;
            string text = format switch
            {
                "toml" => TomlSerializer.Serialize((TomlTable)data),
                // YamlDotNet escapes characters beyond U+FFFF, such as emoji; write them as themselves.
                "yaml" => System.Text.RegularExpressions.Regex.Replace(
                    new SerializerBuilder().WithQuotingNecessaryStrings().Build().Serialize(data),
                    @"(?<!\\)((?:\\\\)*)\\U([0-9A-F]{8})", m => int.Parse(m.Groups[2].ValueSpan, System.Globalization.NumberStyles.HexNumber) is > 0xFFFF and <= 0x10FFFF and int scalar
                        ? m.Groups[1].Value + char.ConvertFromUtf32(scalar) : m.Value),
                _ => throw ConfigSchema.Invalid("Expected json, yaml, toml or header")
            };
            if (!JsonNode.DeepEquals(JsonNode.Parse(model.Json), Parse(text, "export." + format).Root))
                throw ConfigSchema.Invalid("Lossy conversion refused");
            return text;
        }
        catch (Exception ex) when (ex is not (ConfigException or OutOfMemoryException))
        {
            throw ConfigSchema.Invalid($"Conversion failed: {ex.Message}");
        }
    }

    private static string Header(JsonElement data)
    {
        var result = new StringBuilder("#pragma once\n#include <stdint.h>\n");
        foreach (var field in data.EnumerateObject())
        {
            if (field.Name.Length == 0 || field.Name.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_') ||
                field.Name.Contains("__", StringComparison.Ordinal) || field.Name.StartsWith('_'))
                throw ConfigSchema.Invalid("Expected portable names in header");
            string literal = field.Value.ValueKind switch
            {
                JsonValueKind.True => "1",
                JsonValueKind.False => "0",
                JsonValueKind.Number when field.Value.TryGetUInt64(out ulong u) => $"UINT64_C({u})",
                JsonValueKind.Number when field.Value.TryGetInt64(out long n) => n == long.MinValue ? "INT64_MIN" : $"(-INT64_C({-n}))",
                _ => throw ConfigSchema.Invalid("Header requires flat integer and boolean fields")
            };
            result.Append($"#define CAMEO_{field.Name} {literal}\n");
        }
        return result.ToString();
    }
}
