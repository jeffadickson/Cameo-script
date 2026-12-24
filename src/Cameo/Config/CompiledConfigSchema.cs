using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using Cameo.Templates;

namespace Cameo;

/// <summary>A private schema snapshot for resolving independent configuration documents.</summary>
/// <remarks>Concurrent resolution is supported. Keep input trees stable during each call.</remarks>
public sealed class CompiledConfigSchema
{
    private readonly JsonObject spec;
    internal string Contract { get; }
    internal JsonSchema Validator { get; }
    internal ConfigUnits? Units { get; }
    private readonly JsonSchema? arrayValidator;
    private readonly (string Key, JsonValueKind Kind)[] arrayChecks;

    // A plain string/boolean/null item has exactly one constraint. Check it on
    // the already serialized instance without an evaluation object per item.
    // JsonSchema.Net still checks every other keyword, including uniqueItems.
    // Keep the full validator for mismatches and detailed diagnostics.
    internal JsonSchema VerdictValidator(JsonElement instance)
    {
        if (arrayValidator is null) return Validator;
        foreach (var (key, kind) in arrayChecks)
        {
            if (!instance.TryGetProperty(key, out var array)) continue;
            if (array.ValueKind != JsonValueKind.Array) return Validator;
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind == kind) continue;
                if (kind == JsonValueKind.True && item.ValueKind == JsonValueKind.False) continue;
                return Validator;
            }
        }
        return arrayValidator;
    }

    internal CompiledConfigSchema(JsonObject schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        try
        {
            spec = ConfigSchema.Closed(schema);
            var standard = ConfigSchema.Standard(spec);
            Contract = standard.ToJsonString();
            Validator = JsonSchema.FromText(Contract);
            // Only specialize top-level arrays with a type-only item schema.
            // Work on the private projection after capturing the full contract.
            List<(string, JsonValueKind)>? checks = null;
            foreach (var (key, field) in standard["properties"]!.AsObject())
            {
                if (field?["items"] is not JsonObject { Count: 1 } item) continue;
                var kind = (string?)item["type"] switch
                {
                    "string" => JsonValueKind.String,
                    "boolean" => JsonValueKind.True,
                    "null" => JsonValueKind.Null,
                    _ => JsonValueKind.Undefined
                };
                if (kind == JsonValueKind.Undefined) continue;
                (checks ??= []).Add((key, kind));
                field.AsObject().Remove("items");
            }
            arrayChecks = checks?.ToArray() ?? [];
            if (checks != null) arrayValidator = JsonSchema.FromText(standard.ToJsonString());
            Units = ConfigUnits.HasUnits(spec) ? new ConfigUnits() : null;
        }
        catch (Exception e) when (e is OverflowException or JsonSchemaException or JsonException or InvalidOperationException or FormatException or ArgumentException)
        {
            throw ConfigSchema.Invalid($"Invalid schema or value ({e.GetType().Name})");
        }
    }

    /// <summary>Compile a reusable template against this captured schema, including optional partials and layouts.</summary>
    public TemplateProgram CompileTemplate(string text, string file = "template.cameot",
        IReadOnlyDictionary<string, string>? partials = null, IReadOnlyDictionary<string, string>? layouts = null) =>
        TemplateProgram.CompileCore(text, spec, file, partials, layouts, Contract);

    /// <summary>Merge facts and authorized overrides. Compiled policies check independent
    /// copies of the resolved data and cannot supply values to the returned snapshot.</summary>
    public CameoConfig Compose(IEnumerable<ConfigLayer> layers, IEnumerable<CompiledConfigSchema>? policies = null) =>
        CameoConfig.ComposeCore(spec, layers, null, this, policies);

    internal void CheckPolicy(ConfigSource resolved) => Validate(resolved);

    /// <summary>Return a checked copy with defaults, reporting every fault at its place in the input.</summary>
    public ConfigSource Validate(ConfigSource input) =>
        ConfigSchema.ValidateCore(input, spec, null, out _, out _, this);

    /// <summary>Resolve one document without retaining it or modifying its values or origins.</summary>
    public CameoConfig Resolve(ConfigSource input) => Compose([new(input)]);
}
