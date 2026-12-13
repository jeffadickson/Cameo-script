using System.Text.Json.Nodes;

namespace Cameo;

/// <summary>Overrides are explicit at both the call site and the schema field.</summary>
public sealed record ConfigLayer(ConfigSource Source, bool Override = false);

public sealed partial class CameoConfig
{
    /// <summary>Unify facts, then apply authorized changes. Policies can reject the result but never write values.</summary>
    public static CameoConfig Compose(JsonObject schema, IEnumerable<ConfigLayer> layers,
        IEnumerable<JsonObject>? policies = null)
        => ComposeCore(ConfigSchema.Closed(schema), layers, policies, null);

    // Only the one-shot path owns a schema it can strip during validation.
    internal static CameoConfig ComposeCore(JsonObject spec, IEnumerable<ConfigLayer> layers,
        IEnumerable<JsonObject>? policies, CompiledConfigSchema? plan,
        IEnumerable<CompiledConfigSchema>? compiledPolicies = null)
    {
        var units = plan is null ? (ConfigUnits.HasUnits(spec) ? new ConfigUnits() : null) : plan.Units;
        var root = new JsonObject();
        var origins = new Dictionary<string, ConfigOrigin>();
        var trace = new Dictionary<string, List<ConfigOrigin>>();
        var data = new ConfigSource("configuration", root, origins);
        foreach (var layer in layers.OrderBy(x => x.Override))
        {
            var source = units?.Normalize(layer.Source, spec) ?? layer.Source;
            var missing = source.CheckKeys(spec);
            if (missing.Count != 0) throw new ConfigException(missing.ToArray());
            void Merge(JsonObject target, JsonObject incoming, JsonObject node, string parent)
            {
                foreach (var (key, value) in incoming)
                {
                    string path = ConfigSource.Child(parent, key);
                    var field = node["properties"]?[key] as JsonObject ?? new JsonObject();
                    if (field.ContainsKey("x-derived")) throw new ConfigException(source.Problem("CC033", path, "Cannot assign a derived field"));
                    bool exists = target.TryGetPropertyValue(key, out var before);
                    if (value is JsonObject sub && (!exists || before is JsonObject))
                    {
                        if (!exists) target[key] = new JsonObject();
                        Merge(target[key]!.AsObject(), sub, field, path);
                    }
                    else
                    {
                        if (exists && JsonNode.DeepEquals(before, value)) continue;
                        if (layer.Override && (bool?)field["x-override"] != true)
                            throw new ConfigException(source.Problem("CC031", path, "Override not authorized"));
                        if (exists && !layer.Override)
                        {
                            var old = origins[path];
                            throw new ConfigException(source.Problem("CC030", path, $"Conflicts with {old.File}:{old.Line}:{old.Column}"));
                        }
                        target[key] = value?.DeepClone();
                    }
                    var origin = source.Origins.GetValueOrDefault(path) ?? new ConfigOrigin(source.File, 1, 1);
                    origins[path] = layer.Override ? origin with { Kind = "override" } : origin;
                    if (!trace.TryGetValue(path, out var entries)) trace[path] = entries = [];
                    entries.Add(origins[path]);
                }
            }
            Merge(root, source.Root, spec, "");
        }
        var resolved = ConfigSchema.ValidateCore(data, spec, origins, out var contract, out var instance, plan);
        foreach (var policy in policies ?? []) ConfigSchema.Validate(resolved, policy);
        if (compiledPolicies is not null)
            foreach (var policy in compiledPolicies) policy.CheckPolicy(resolved);
        return new(resolved, trace, contract, instance);
    }

    // Operands are sibling fields. Resolve dependencies on demand and reject cycles.
    internal static void Derive(JsonObject obj, JsonObject fields, string parent, Dictionary<string, ConfigOrigin> origins)
    {
        var active = new HashSet<string>();
        decimal ReadNumber(string key)
        {
            Compute(key);
            if (obj[key] is JsonValue v && decimal.TryParse(v.ToJsonString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var number)) return number;
            throw ConfigSchema.Invalid($"Expected numeric operand {parent}/{key}");
        }
        void Compute(string name)
        {
            if (fields[name]?["x-derived"] is not JsonObject expr || obj.ContainsKey(name)) return;
            if (!active.Add(name) || active.Count > 64) throw ConfigSchema.Invalid($"Cycle or excessive depth at {parent}/{name}");
            string left = (string?)expr["left"] ?? throw ConfigSchema.Invalid("Missing left operand");
            string right = (string?)expr["right"] ?? throw ConfigSchema.Invalid("Missing right operand");
            decimal a = ReadNumber(left), b = ReadNumber(right);
            decimal result = (string?)expr["op"] switch
            {
                "+" => a + b, "-" => a - b, "*" => a * b,
                "/" when b != 0 => a / b,
                _ => throw ConfigSchema.Invalid($"Invalid operation or zero divisor at {parent}/{name}")
            };
            obj[name] = result * ((decimal?)expr["scale"] ?? 1m);
            origins[ConfigSource.Child(parent, name)] = new("schema", 1, 1, $"derived from {left}, {right}");
            active.Remove(name);
        }
        foreach (var field in fields) Compute(field.Key);
    }
}
