using System.Collections;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Cameo;

/// <summary>JSON without reflection, which a program compiled ahead of time does not have.</summary>
[JsonSerializable(typeof(JsonNode))]
[JsonSerializable(typeof(string))]
internal sealed partial class PlainJson : JsonSerializerContext
{
    /// <summary>A string as JSON text, quotes included.</summary>
    public static string Quote(string value) => JsonSerializer.Serialize(value, Default.String);

    /// <summary>The element form that schema validators read.</summary>
    public static JsonElement Element(JsonNode node) => JsonSerializer.SerializeToElement(node, Default.JsonNode);

    /// <summary>Tables, lists, texts, numbers, booleans and dates, as TOML and similar readers return them.</summary>
    public static JsonNode? Node(object? value)
    {
        switch (value)
        {
            case null: return null;
            case string s: return JsonValue.Create(s);
            case bool b: return JsonValue.Create(b);
            case long l: return JsonValue.Create(l);
            case int i: return JsonValue.Create(i);
            case double d: return JsonValue.Create(d);
            case decimal m: return JsonValue.Create(m);
            case IEnumerable<KeyValuePair<string, object>> table:
                var o = new JsonObject();
                foreach (var (key, item) in table) o[key] = Node(item);
                return o;
            case IEnumerable list:
                var a = new JsonArray();
                foreach (var item in list) a.Add(Node(item));
                return a;
            default: return JsonValue.Create(Convert.ToString(value, CultureInfo.InvariantCulture));
        }
    }

    /// <summary>A map whose order does not depend on how it was filled; null stays null.</summary>
    public static JsonNode? Node(IReadOnlyDictionary<string, string>? map)
    {
        if (map == null) return null;
        var o = new JsonObject();
        foreach (var (key, item) in map.OrderBy(x => x.Key, StringComparer.Ordinal)) o[key] = item;
        return o;
    }
}
