using System.Text.Json.Nodes;
using SharpUnits.Interop.Lua;

namespace Cameo;

/// <summary>Normalize explicit quantities before comparing independent facts.</summary>
internal sealed class ConfigUnits
{
    private readonly LuaUnitsBridge bridge = new();
    private readonly Lock conversionGate = new();
    // Resolve lazily to preserve the source path on invalid symbols. Only
    // declared schema targets are retained, never input quantities.
    private readonly Dictionary<string, SharpUnits.SymbolicUnit> targets = new(StringComparer.Ordinal);

    // Unit-free layers can be read directly. Merge clones each retained value.
    internal static bool HasUnits(JsonObject spec) =>
        spec.ContainsKey("x-unit") ||
        spec["items"] is JsonObject item && HasUnits(item) ||
        spec["properties"] is JsonObject fields && fields.Any(pair => HasUnits(pair.Value!.AsObject()));

    internal ConfigSource Normalize(ConfigSource input, JsonObject schema)
    {
        var root = input.Root.DeepClone().AsObject();
        void Walk(JsonNode? data, JsonObject spec, string pointer)
        {
            if (data is JsonArray list && spec["items"] is JsonObject item)
                for (int i = 0; i < list.Count; i++)
                {
                    string index = ConfigSource.Child(pointer, i.ToString());
                    if (item.ContainsKey("x-unit")) list[i] = Convert(list[i], item, index);
                    else Walk(list[i], item, index);
                }
            if (data is not JsonObject obj || spec["properties"] is not JsonObject fields) return;
            foreach (var (key, child) in fields)
            {
                if (!obj.TryGetPropertyValue(key, out var value)) continue;
                string path = ConfigSource.Child(pointer, key);
                if (child!.AsObject().ContainsKey("x-unit")) obj[key] = Convert(value, child.AsObject(), path);
                else Walk(value, child.AsObject(), path);
            }
        }

        JsonNode? Convert(JsonNode? value, JsonObject field, string path)
        {
            string unit = field["x-unit"]!.GetValue<string>();
            try
            {
                double number;
                // Only this bridge and its target table are shared. Walking and
                // cloning documents proceeds independently on other callers.
                lock (conversionGate)
                {
                    if (!targets.TryGetValue(unit, out var target))
                        targets.Add(unit, target = bridge.Unit(unit));
                    if (value is not JsonValue scalar || !scalar.TryGetValue<string>(out string? text))
                        return value?.DeepClone(); // Bare numbers use the declared unit.
                    var quantity = bridge.Parse(text);
                    if (quantity.Unit.Dimension != target.Dimension) throw new ArgumentException();
                    number = quantity.In(target).Value;
                }
                if (!double.IsFinite(number)) throw new OverflowException();
                if ((string?)field["type"] == "integer")
                {
                    // SharpUnits uses binary64. Reject fractional conversions and unsafe integer magnitudes.
                    if (Math.Truncate(number) != number || Math.Abs(number) > 9007199254740991d)
                        throw new OverflowException();
                    return JsonValue.Create((long)number);
                }
                return JsonValue.Create(number);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                throw new ConfigException(input.Problem("CC040", path, $"Expected a finite quantity convertible to {unit}"));
            }
        }
        Walk(root, schema, "");
        return input with { Root = root };
    }
}
