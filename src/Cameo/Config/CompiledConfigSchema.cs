using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;

namespace Cameo;

/// <summary>A private schema snapshot for resolving independent configuration documents.</summary>
public sealed class CompiledConfigSchema
{
    private readonly JsonObject spec;

    internal CompiledConfigSchema(JsonObject schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        try
        {
            spec = ConfigSchema.Closed(schema);
        }
        catch (Exception e) when (e is OverflowException or JsonSchemaException or JsonException or InvalidOperationException or FormatException or ArgumentException)
        {
            throw ConfigSchema.Invalid($"Invalid schema or value ({e.GetType().Name})");
        }
    }

    /// <summary>Resolve one document without retaining it or modifying its values or origins.</summary>
    public CameoConfig Resolve(ConfigSource input) => CameoConfig.Resolve(spec, input);
}
