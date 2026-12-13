using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using System.Text.Json;

namespace Cameo;

/// <summary>A changed pointer. Values are omitted so diagnostics can be shared safely.</summary>
public sealed record ConfigChange(string Path, string Change);

public sealed partial class CameoConfig
{
    private readonly IReadOnlyDictionary<string, ConfigOrigin> origins;
    private readonly Dictionary<string, List<ConfigOrigin>> history;

    /// <summary>Assignment history at the pointer or nearest containing assignment.</summary>
    public IReadOnlyList<ConfigOrigin> Explain(string pointer)
    {
        JsonNode? current = JsonNode.Parse(Json);
        if (!pointer.StartsWith('/')) throw ConfigSchema.Invalid("Expected a JSON pointer starting with /");
        foreach (var raw in pointer[1..].Split('/'))
        {
            string key = raw.Replace("~1", "/").Replace("~0", "~");
            if (current is JsonObject obj && obj.TryGetPropertyValue(key, out var child)) current = child;
            else if (current is JsonArray array && int.TryParse(key, out int i) && i >= 0 && i < array.Count) current = array[i];
            else throw ConfigSchema.Invalid($"Unknown configuration path {pointer}");
        }
        while (!origins.ContainsKey(pointer) && pointer.Contains('/')) pointer = pointer[..pointer.LastIndexOf('/')];
        if (history.TryGetValue(pointer, out var entries)) return entries.AsReadOnly();
        return origins.TryGetValue(pointer, out var at) ? [at] : [];
    }

    /// <summary>Compare normalized snapshots. Object ordering is immaterial. List order matters.</summary>
    public IReadOnlyList<ConfigChange> Diff(CameoConfig other)
    {
        var changes = new List<ConfigChange>();
        void Compare(JsonNode? first, JsonNode? second, string path)
        {
            if (JsonNode.DeepEquals(first, second)) return;
            if (first is JsonObject a && second is JsonObject b)
            {
                foreach (var key in a.Select(x => x.Key).Union(b.Select(x => x.Key)).Order(StringComparer.Ordinal))
                {
                    string ptr = ConfigSource.Child(path, key);
                    if (!a.ContainsKey(key)) changes.Add(new(ptr, "added"));
                    else if (!b.ContainsKey(key)) changes.Add(new(ptr, "removed"));
                    else Compare(a[key], b[key], ptr);
                }
            }
            else changes.Add(new(path, "changed"));
        }
        Compare(JsonNode.Parse(Json), JsonNode.Parse(other.Json), "");
        return changes;
    }
}
