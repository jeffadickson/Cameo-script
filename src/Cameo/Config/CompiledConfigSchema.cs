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

    internal CompiledConfigSchema(JsonObject schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        try
        {
            spec = ConfigSchema.Closed(schema);
            Contract = ConfigSchema.Standard(spec).ToJsonString();
            Validator = JsonSchema.FromText(Contract);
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

    internal void CheckPolicy(ConfigSource resolved) =>
        ConfigSchema.ValidateCore(resolved, spec, null, out _, out _, this);

    /// <summary>Resolve one document without retaining it or modifying its values or origins.</summary>
    public CameoConfig Resolve(ConfigSource input) => Compose([new(input)]);
}
