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

    private CameoConfig(ConfigSource source, Dictionary<string, List<ConfigOrigin>> trace)
    {
        origins = source.Origins;
        history = trace;
        Json = Canonical(source.Root)!.ToJsonString();
    }

    internal static JsonNode? Canonical(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj.OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => KeyValuePair.Create(x.Key, Canonical(x.Value)))),
        JsonArray array => new JsonArray(array.Select(Canonical).ToArray()),
        _ => node?.DeepClone()
    };

    /// <summary>Evaluate a checked record in a fresh hermetic engine with no ambient search roots.</summary>
    public static ConfigSource Evaluate(string source, string file = "input.cameo", long steps = 1_000_000)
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
            string json = engine.State.Call(encode, done.Values[0])[0].AsString;
            return ConfigSource.Parse(json, file);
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
        ".json" => ConfigSource.Parse(Read(file), file),
        _ => throw ConfigSchema.Invalid("Expected a .json or .cameo input")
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
