using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cameo.Runtime;
using Cameo.Runtime.Vm;

namespace Cameo;

/// <summary>Validated immutable configuration snapshot shared by the CLI and .NET hosts.</summary>
public sealed partial class CameoConfig
{
    /// <summary>Deterministic JSON with object keys in ordinal order. Array order remains significant.</summary>
    public string Json { get; }
    /// <summary>Bind the checked result to a host type.</summary>
    public T Bind<T>() => JsonSerializer.Deserialize<T>(Json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    private readonly string? validatedContract;

    // Compare complete standard schema text, never mutable node identity or a hash.
    // Oversized output must still encounter the normal ConfigSource input limit.
    internal bool ValidatedAgainst(string contract) => validatedContract == contract;

    private CameoConfig(ConfigSource source, Dictionary<string, List<ConfigOrigin>> trace,
        string contract, JsonElement instance)
    {
        origins = source.Origins;
        history = trace;
        if (IsOrdered(instance))
        {
            // Publish exactly what JsonSchema.Net evaluated. Bound the extra
            // retained schema text per snapshot, including embedded defaults.
            Json = Letters(instance.GetRawText());
            if (contract.Length <= 4096 && Encoding.UTF8.GetByteCount(Json) <= ConfigSource.MaxInputBytes)
                validatedContract = contract;
        }
        else Json = Letters(Canonical(source.Root)!.ToJsonString());
    }

    // Write letters outside ASCII as themselves instead of \u escapes. Control characters,
    // line separators, lone surrogates and the HTML-sensitive ASCII characters stay escaped.
    internal static string Letters(string json)
    {
        if (!json.Contains("\\u", StringComparison.Ordinal)) return json;
        var text = new StringBuilder(json.Length);
        for (int i = 0; i < json.Length; i++)
        {
            if (json[i] != '\\') { text.Append(json[i]); continue; }
            int first = Unit(i), second = char.IsHighSurrogate((char)Math.Max(0, first)) ? Unit(i + 6) : -1;
            if (second >= 0 && char.IsLowSurrogate((char)second)) { text.Append((char)first).Append((char)second); i += 11; }
            else if (first >= 0xA0 && !char.IsSurrogate((char)first) && first is not (0x2028 or 0x2029)) { text.Append((char)first); i += 5; }
            else text.Append(json[i]).Append(json[++i]);
        }
        return text.ToString();

        int Unit(int at) => at + 6 <= json.Length && json[at] == '\\' && json[at + 1] == 'u' &&
            ushort.TryParse(json.AsSpan(at + 2, 4), System.Globalization.NumberStyles.AllowHexSpecifier, null, out ushort value) ? value : -1;
    }

    private static bool IsOrdered(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            string? previous = null;
            foreach (var property in node.EnumerateObject())
            {
                string name = property.Name;
                if (string.CompareOrdinal(previous, name) >= 0 || !IsOrdered(property.Value)) return false;
                previous = name;
            }
        }
        else if (node.ValueKind == JsonValueKind.Array)
            foreach (var element in node.EnumerateArray())
                if (!IsOrdered(element)) return false;
        return true;
    }

    internal static JsonNode? Canonical(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj.OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => KeyValuePair.Create(x.Key, Canonical(x.Value)))),
        JsonArray array => new JsonArray(array.Select(Canonical).ToArray()),
        _ => node?.DeepClone()
    };

    /// <summary>Evaluate a checked record in a fresh hermetic engine with no ambient search roots.</summary>
    public static ConfigSource Evaluate(string source, string file = "input.cameo", long steps = 1_000_000) =>
        Evaluate(source, file, steps, false);

    // With `list` a returned list becomes { "r": [ … ] }.
    internal static ConfigSource Evaluate(string source, string file, long steps, bool list)
    {
        ConfigException Failure(string message) => new(new ConfigIssue("CC020", "", message, file));
        if (steps < 1 || Encoding.UTF8.GetByteCount(source) > 4 * 1024 * 1024) throw Failure("Invalid source or step budget");
        using var engine = CameoEngine.CreateHermetic(maxSteps: steps);
        engine.State.Stdout = engine.State.Stderr = TextWriter.Null;
        engine.State.StdoutBytes = engine.State.StderrBytes = Stream.Null;
        engine.State.Stdin = TextReader.Null;
        var encode = engine.State.Globals.GetStr("json").AsTable.GetStr("encode");
        var run = engine.TryRunString(source, file);
        if (run.Value is CompileFailed bad) throw new ConfigException(bad.Diagnostics.Select(d =>
            new ConfigIssue("CC021", "", d.Message, d.File, d.Line, d.Col)).ToArray());
        if (run.Value is RunAborted abort) throw Failure($"Evaluation stopped: {abort.Reason}");
        if (run.Value is not RunCompleted { Values.Length: 1 } done)
            throw Failure("A configuration must evaluate successfully and return exactly one record");
        try
        {
            string json = LuaText.Decode(engine.State.Call(encode, done.Values[0])[0].AsString);
            return ConfigSource.Parse(list && json.StartsWith('[') ? "{\"r\":" + json + "}" : json, file);
        }
        catch (Exception ex) when (ex is LuaException or LuaAbortException or InvalidOperationException)
        {
            throw Failure("Expected an acyclic JSON-compatible record");
        }
    }

    internal static string Read(string path)
    {
        using var input = File.OpenRead(path);
        if (input.Length > 4 * 1024 * 1024) throw ConfigSchema.Invalid("File exceeds 4 MiB");
        using var reader = new StreamReader(input, new UTF8Encoding(false, true));
        try { return reader.ReadToEnd(); }
        catch (DecoderFallbackException) { throw ConfigSchema.Invalid("Expected UTF-8 text"); }
    }

    internal static ConfigSource Layer(string file) => Path.GetExtension(file) switch
    {
        ".cameo" => Evaluate(Read(file), file),
        _ => ConfigFormats.Parse(Read(file), file)
    };

    /// <summary>Resolve one explicitly named schema and configuration source.</summary>
    public static CameoConfig Load(string schema, string input, params string[] options)
    {
        var layers = new List<ConfigLayer> { new(Layer(input)) };
        var policies = new List<JsonObject>();
        for (int i = 0; i < options.Length; i += 2)
        {
            if (i + 1 >= options.Length) throw ConfigSchema.Invalid("Expected a layer path");
            string path = options[i + 1];
            switch (options[i])
            {
                case "--with": layers.Add(new(Layer(path))); break;
                case "--override": layers.Add(new(Layer(path), true)); break;
                case "--policy": policies.Add(ConfigSource.Parse(Read(path), path).Root); break;
                default: throw ConfigSchema.Invalid("Expected --with, --override or --policy");
            }
        }
        return Compose(ConfigSource.Parse(Read(schema), schema).Root, layers, policies);
    }

    /// <summary>Validate a layer before making any data available to consumers.</summary>
    public static CameoConfig Resolve(JsonObject schema, ConfigSource input) =>
        Compose(schema, [new(input)]);
}
