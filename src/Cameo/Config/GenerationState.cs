using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Cameo;

/// <summary>One generated file, its input set and the work needed to publish it.</summary>
public sealed record GenerationChange(string File, string[] Dependencies, bool Changed, bool Reused,
    string Fingerprint, string OutputHash, int Bytes);

/// <summary>Optional sidecar for deterministic native builds. Inputs and existing
/// output bytes must both match before the renderer can be skipped.</summary>
internal sealed class GenerationState
{
    private const string Marker = "cameo-dependencies-1";
    internal const string Filename = ".cameo-dependencies.json";
    private readonly Dictionary<string, GenerationChange> previous = new(StringComparer.Ordinal);
    internal readonly List<GenerationChange> Items = [];
    internal readonly string Destination;
    private readonly bool enabled;
    private readonly string root;
    private readonly string schemaFile;
    private readonly string inputFile;
    private readonly string normalized;
    private readonly Dictionary<string, string> digests = new(StringComparer.Ordinal);

    internal GenerationState(string directory, bool enabled, string root, string schema, string input, string normalized)
    {
        this.root = root;
        this.enabled = enabled;
        this.normalized = normalized;
        schemaFile = schema;
        inputFile = input;
        Destination = Path.Combine(directory, Filename);
        if (!enabled) return;
        if (Directory.Exists(Destination) || new FileInfo(Destination).LinkTarget != null)
            throw ConfigSchema.Invalid("Expected regular dependency sidecar");
        if (!File.Exists(Destination)) return;
        try
        {
            var stored = JsonNode.Parse(CameoConfig.Read(Destination));
            if (stored?["format"]?.GetValue<string>() != Marker || stored["outputs"] is not JsonArray rows || rows.Count > 64)
                throw ConfigSchema.Invalid("Unrecognized generation sidecar");
            foreach (var row in rows)
            {
                var entry = row?.Deserialize<GenerationChange>();
                if (entry == null || string.IsNullOrEmpty(entry.File) || entry.Bytes < 0 || !previous.TryAdd(entry.File, entry))
                    throw ConfigSchema.Invalid("Invalid sidecar entry");
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            throw ConfigSchema.Invalid("Invalid dependency sidecar");
        }
    }

    private string Hash(string path)
    {
        if (!digests.TryGetValue(path, out var hash))
        {
            using var stream = File.OpenRead(path);
            digests[path] = hash = Convert.ToHexString(SHA256.HashData(stream));
        }
        return hash;
    }

    internal byte[]? Prepare(string name, string dest, string file, bool html, Func<byte[]> render)
    {
        var deps = new SortedSet<string>(StringComparer.Ordinal) { schemaFile, inputFile };
        bool native = Templates.TemplateDocument.Native(CameoConfig.Read(file));
        string folder = Path.GetDirectoryName(file)!;
        void Visit(string current, int depth)
        {
            if (depth > 24 || deps.Count > 67) throw ConfigSchema.Invalid("Dependency graph exceeds limits");
            if (!deps.Add(current) || !native) return;
            foreach (var token in Templates.TemplateSyntax.Scan(CameoConfig.Read(current), current))
            {
                if (token.Kind is not ("include" or "component" or "extends" or "indent")) continue;
                var match = System.Text.RegularExpressions.Regex.Match(token.Kind == "indent" ? Templates.TemplateSyntax.Indented(token).Call.Text : token.Text, @"^""([a-zA-Z_]\w*)""");
                if (!match.Success) throw token.Error("Expected a named dependency");
                var suffix = token.Kind == "extends" ? ".layout.cameot" : ".partial.cameot";
                string dep = Path.Combine(folder, match.Groups[1].Value + suffix);
                if (!File.Exists(dep)) throw token.Error("Missing dependency " + dep);
                Visit(dep, depth + 1);
            }
        }
        Visit(file, 0);
        var names = deps.Select(path => Path.GetRelativePath(root, path).Replace('\\', '/')).ToArray();
        var key = JsonSerializer.SerializeToUtf8Bytes(new
        {
            engine = typeof(Templates.TemplateProgram).Module.ModuleVersionId, names, html, normalized,
            hashes = deps.Select(Hash).ToArray()
        });
        string fingerprint = Convert.ToHexString(SHA256.HashData(key));
        bool exists = File.Exists(dest);
        if (enabled && native && previous.TryGetValue(name, out var old) && old.Fingerprint == fingerprint &&
            exists && new FileInfo(dest).Length == old.Bytes && Hash(dest) == old.OutputHash)
        {
            Items.Add(old with { Reused = true, Changed = false, Dependencies = names });
            return null;
        }
        var bytes = render();
        var digest = Convert.ToHexString(SHA256.HashData(bytes));
        bool changed = !exists || new FileInfo(dest).Length != bytes.Length || Hash(dest) != digest;
        Items.Add(new(name, names, changed, false, fingerprint, digest, bytes.Length));
        return changed ? bytes : null;
    }

    internal byte[]? Update()
    {
        if (!enabled) return null;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = Marker,
            outputs = Items.Select(entry => entry with { Reused = false, Changed = false })
        });
        if (bytes.Length > 1_048_576) throw ConfigSchema.Invalid("Dependency sidecar exceeds 1 MiB");
        return File.Exists(Destination) && File.ReadAllBytes(Destination).SequenceEqual(bytes) ? null : bytes;
    }
}
