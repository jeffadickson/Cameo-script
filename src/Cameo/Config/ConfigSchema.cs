using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;

namespace Cameo;

/// <summary>Closed JSON Schema subset with defaults and named, cross-field checks.</summary>
public static class ConfigSchema
{
    /// <summary>Capture and check a schema for repeated resolution. Later edits require a new compilation.</summary>
    public static CompiledConfigSchema Compile(JsonObject schema) => new(schema);

    /// <summary>Normalize a copy and reject unsupported keywords rather than ignoring a misspelled constraint.</summary>
    public static JsonObject Closed(JsonObject schema)
    {
        var copy = schema.DeepClone().AsObject();
        void Visit(JsonObject node)
        {
            foreach (string key in node.Select(k => k.Key))
                if (key is not ("type" or "properties" or "items" or "additionalProperties" or "required"
                    or "default" or "enum" or "const" or "minimum" or "maximum" or "exclusiveMinimum"
                    or "exclusiveMaximum" or "multipleOf" or "minLength" or "maxLength" or "pattern" or "minItems"
                    or "dependentRequired" or "oneOf" or "anyOf"
                    or "maxItems" or "uniqueItems" or "description" or "title" or "x-checks" or "x-derived" or "x-override" or "x-unit"))
                    throw Invalid($"Unknown schema keyword '{key}'");
            if (node["type"] is not JsonValue type || !type.TryGetValue<string>(out var kind) ||
                kind is not ("object" or "array" or "string" or "integer" or "number" or "boolean" or "null"))
                throw Invalid("Specify a supported type for each schema node");
            if (node.ContainsKey("x-derived") && (node["x-derived"] is not JsonObject || node.ContainsKey("default")))
                throw Invalid("Derived fields need an expression and cannot have defaults");
            if (node.ContainsKey("x-override") && node["x-override"]?.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
                throw Invalid("Expected a boolean override policy");
            if (node.ContainsKey("x-unit") && (kind is not ("number" or "integer") ||
                node["x-unit"] is not JsonValue unit || !unit.TryGetValue<string>(out string? symbol) || string.IsNullOrWhiteSpace(symbol)))
                throw Invalid("x-unit needs a numeric field and a unit symbol");
            if (node.Any(pair => pair.Value is null && pair.Key is not ("default" or "const")))
                throw Invalid("Expected a non-null constraint");
            if (kind != "object" && node.Any(p => p.Key is "properties" or "required" or "additionalProperties" or "x-checks"
                or "dependentRequired" or "oneOf" or "anyOf"))
                throw Invalid("Object keyword on a non-object field");
            if (kind != "array" && node.ContainsKey("items")) throw Invalid("items requires an array");
            if (node["x-derived"] is JsonObject expression &&
                (kind is not ("integer" or "number") ||
                 expression.Any(p => p.Key is not ("left" or "right" or "op" or "scale")) ||
                 expression["left"]?.GetValueKind() != JsonValueKind.String ||
                 expression["right"]?.GetValueKind() != JsonValueKind.String ||
                 expression["op"]?.GetValueKind() != JsonValueKind.String ||
                 expression.ContainsKey("scale") && expression["scale"]?.GetValueKind() != JsonValueKind.Number))
                throw Invalid("Invalid derived numeric expression");
            if (node.ContainsKey("pattern"))
            {
                if (kind != "string" || node["pattern"] is not JsonValue text || !text.TryGetValue<string>(out string? pattern))
                    throw Invalid("pattern needs a string field and a regular expression");
                try { _ = new System.Text.RegularExpressions.Regex(pattern, System.Text.RegularExpressions.RegexOptions.ECMAScript); }
                catch (ArgumentException e) { throw Invalid($"Invalid regular expression '{pattern}': {e.Message}"); }
            }
            if (kind == "object")
            {
                if (node.ContainsKey("properties") && node["properties"] is not JsonObject ||
                    node.ContainsKey("required") && (node["required"] is not JsonArray names ||
                        names.Any(n => n?.GetValueKind() != JsonValueKind.String)))
                    throw Invalid("Expected a property map and an array of required names");
                if (node.ContainsKey("x-checks") && (node["x-checks"] is not JsonArray checks ||
                    checks.Any(check => check is not JsonObject rule ||
                        rule.Any(p => p.Key is not ("left" or "right" or "id") || p.Value?.GetValueKind() != JsonValueKind.String) ||
                        !rule.ContainsKey("left") || !rule.ContainsKey("right"))))
                    throw Invalid("Expected named numeric comparisons");
                if (node["additionalProperties"] is not null && node["additionalProperties"]!.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
                    throw Invalid("additionalProperties must be a boolean");
                node["additionalProperties"] ??= false;
                node["properties"] ??= new JsonObject();
                CheckPresenceRules(node, node["properties"]!.AsObject());
                foreach (var field in node["properties"]!.AsObject())
                    Visit(field.Value as JsonObject ?? throw Invalid("Invalid property"));
            }
            if (kind == "array") Visit(node["items"] as JsonObject ?? throw Invalid("Array needs items"));
        }
        Visit(copy);
        if ((string?)copy["type"] != "object") throw Invalid("Schema must describe an object");
        return copy;
    }

    // Presence-only branches keep one unambiguous field type for generated code.
    // JsonSchema.Net evaluates these after composition, derivation and defaults.
    private static void CheckPresenceRules(JsonObject node, JsonObject fields)
    {
        void Names(JsonNode? value)
        {
            if (value is not JsonArray { Count: > 0 } names)
                throw Invalid("Expected a nonempty property list");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var name in names)
                if (name is not JsonValue item || !item.TryGetValue<string>(out var key) ||
                    !fields.ContainsKey(key) || !seen.Add(key))
                    throw Invalid("Presence rules require distinct declared property names");
        }

        if (node.ContainsKey("dependentRequired"))
        {
            if (node["dependentRequired"] is not JsonObject map)
                throw Invalid("Expected a dependentRequired map");
            foreach (var (trigger, names) in map)
            {
                if (!fields.ContainsKey(trigger)) throw Invalid("Unknown dependency trigger " + trigger);
                Names(names);
            }
        }
        foreach (string keyword in new[] { "oneOf", "anyOf" })
        {
            if (!node.ContainsKey(keyword)) continue;
            if (node[keyword] is not JsonArray { Count: > 0 } branches)
                throw Invalid("Expected a nonempty " + keyword + " list");
            foreach (var branch in branches)
            {
                if (branch is not JsonObject { Count: 1 } rule || !rule.ContainsKey("required"))
                    throw Invalid(keyword + " accepts required-only branches");
                Names(rule["required"]);
            }
        }
    }

    /// <summary>Project the standard constraints without claiming extension rules are portable.</summary>
    public static JsonObject Standard(JsonObject schema) => StripExtensions(Closed(schema));

    // Consume only a private, already closed copy after all extension checks.
    private static JsonObject StripExtensions(JsonObject copy)
    {
        static void Strip(JsonObject node)
        {
            foreach (var key in node.Select(p => p.Key).Where(k => k.StartsWith("x-", StringComparison.Ordinal)).ToArray())
                node.Remove(key);
            if (node["properties"] is JsonObject fields)
                foreach (var field in fields) Strip(field.Value!.AsObject());
            if (node["items"] is JsonObject item) Strip(item);
        }
        Strip(copy);
        return copy;
    }

    internal static ConfigException Invalid(string message) => new(new ConfigIssue("CC010", "", message, "schema"));

    /// <summary>Return a new tree. Defaults apply to absent properties, never to explicit null, false or zero.</summary>
    public static ConfigSource Validate(ConfigSource source, JsonObject schema) =>
        ValidateCore(source, schema, null, out _, out _);

    // Composition owns the merged tree, origins and closed schema. Public callers
    // retain their inputs even when defaults are applied before a later failure.
    internal static ConfigSource ValidateCore(ConfigSource source, JsonObject schema,
        Dictionary<string, ConfigOrigin>? ownedOrigins, out string contract, out JsonElement instance, CompiledConfigSchema? plan = null)
    {
        try
        {
            JsonObject spec = ownedOrigins is null && plan is null ? Closed(schema) : schema;
            var origins = ownedOrigins ?? source.Origins.ToDictionary(p => p.Key, p => p.Value);
            var data = ownedOrigins is null
                ? source with { Root = source.Root.DeepClone().AsObject(), Origins = origins }
                : source;
            var errors = data.CheckKeys(spec).ToList();
            void Defaults(JsonNode? value, JsonObject node, string path)
            {
                // Scalar schemas cannot introduce nested defaults. Avoid
                // materializing each element of a lazily parsed array.
                if (value is JsonArray list && node["items"] is JsonObject item &&
                    (item.ContainsKey("properties") || item.ContainsKey("items")))
                    for (int i = 0; i < list.Count; i++)
                        if (list[i] is JsonObject or JsonArray)
                            Defaults(list[i], item, ConfigSource.Child(path, i.ToString()));
                if (value is not JsonObject obj || node["properties"] is not JsonObject fields) return;
                foreach (var (key, child) in fields)
                {
                    var field = child!.AsObject();
                    string pointer = ConfigSource.Child(path, key);
                    if (field.ContainsKey("x-derived") && obj.ContainsKey(key))
                        throw new ConfigException(data.Problem("CC033", pointer, "Cannot assign a derived field"));
                    if (!obj.ContainsKey(key) && field.ContainsKey("default"))
                    {
                        obj[key] = field["default"]?.DeepClone();
                        origins[pointer] = new("schema", 1, 1, "default");
                    }
                    if (obj.ContainsKey(key)) Defaults(obj[key], field, pointer);
                }
                CameoConfig.Derive(obj, fields, path, origins);
                if (node["required"] is JsonArray required)
                    foreach (var name in required.Select(x => x!.GetValue<string>()))
                        if (!obj.ContainsKey(name)) errors.Add(data.Problem("CC011", ConfigSource.Child(path, name), "Required field missing"));
                if (node.ContainsKey("x-checks") && node["x-checks"] is not JsonArray) throw Invalid("Expected a list of checks");
                if (node["x-checks"] is JsonArray checks)
                    foreach (var rule in checks)
                    {
                        string left = (string?)rule?["left"] ?? throw Invalid("Missing left field");
                        string right = (string?)rule?["right"] ?? throw Invalid("Missing right field");
                        if (!fields.ContainsKey(left) || !fields.ContainsKey(right)) throw Invalid("Unknown check field");
                        if (!obj.ContainsKey(left) || !obj.ContainsKey(right)) continue;
                        if (obj[left] is not JsonValue a || obj[right] is not JsonValue b ||
                            !decimal.TryParse(a.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var x) ||
                            !decimal.TryParse(b.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var y))
                            throw Invalid("Comparison needs decimal operands");
                        if (x > y) errors.Add(data.Problem("CC012", ConfigSource.Child(path, left),
                                $"{(string?)rule?["id"] ?? "range"} requires {left} <= {right}"));
                    }
            }
            Defaults(data.Root, spec, "");
            contract = plan?.Contract ?? StripExtensions(spec).ToJsonString();
            var validator = plan?.Validator ?? JsonSchema.FromText(contract);
            instance = PlainJson.Element(data.Root);
            // Successful configurations need only a verdict. Preserve detailed
            // per-field diagnostics on failure, including any earlier key errors.
            // Keep library evaluation state private to a call even if a future
            // JsonSchema.Net release changes its internal caching strategy.
            EvaluationResults result;
            lock (validator)
            {
                if (errors.Count == 0 && (plan?.VerdictValidator(instance) ?? validator).Evaluate(instance,
                    new EvaluationOptions { OutputFormat = OutputFormat.Flag }).IsValid) return data;
                result = validator.Evaluate(instance, new EvaluationOptions { OutputFormat = OutputFormat.List });
            }
            foreach (var detail in result.Details ?? [])
                if (detail.Errors != null)
                    foreach (var error in detail.Errors)
                        if (error.Key is not ("required" or "additionalProperties" or "properties" or "items"))
                            errors.Add(data.Problem("CC013", detail.InstanceLocation.ToString(), $"Constraint failed: {error.Key}"));
            if (!result.IsValid && errors.Count == 0) errors.Add(data.Problem("CC013", "", "Invalid configuration"));
            if (errors.Count != 0) throw new ConfigException(errors.Distinct().ToArray());
            return data;
        }
        catch (Exception e) when (e is OverflowException or JsonSchemaException or JsonException or InvalidOperationException or FormatException or ArgumentException)
        {
            throw Invalid($"Invalid schema or value ({e.GetType().Name}: {e.Message.Split((char)10)[0].TrimEnd()})");
        }
    }
}
