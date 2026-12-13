using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Cameo;

/// <summary>Prepare all outputs first. Publish each by rename and retain recovery copies until completion.</summary>
public static class ConfigGeneration
{
    /// <summary>Generate flat output files under a caller-selected directory. Returns changed names only.</summary>
    public static IReadOnlyList<string> Generate(string manifest, string directory) =>
        Build(manifest, directory, publish: true).Where(x => x.Changed).Select(x => x.File).ToArray();

    /// <summary>Generate with cooperative cancellation. The optional callback runs
    /// synchronously after each provisional rename. Cancellation rolls those renames back.</summary>
    public static IReadOnlyList<string> Generate(string manifest, string directory,
        CancellationToken cancellation, Action<string>? onProvisionalWrite = null) =>
        Build(manifest, directory, true, cancellation, onProvisionalWrite).Where(x => x.Changed).Select(x => x.File).ToArray();

    /// <summary>Resolve and compare all outputs without creating any directories or publishing data.</summary>
    public static IReadOnlyList<GenerationChange> Plan(string manifest, string directory) =>
        Build(manifest, directory, publish: false);

    private static IReadOnlyList<GenerationChange> Build(string manifest, string directory, bool publish,
        CancellationToken cancellation = default, Action<string>? onProvisionalWrite = null)
    {
        cancellation.ThrowIfCancellationRequested();
        var root = ConfigSource.Parse(CameoConfig.Read(manifest), manifest);
        var spec = JsonNode.Parse("""
            {"type":"object","required":["schema","input","outputs"],"properties":{
              "schema":{"type":"string","minLength":1},"input":{"type":"string","minLength":1},
              "incremental":{"type":"boolean"},
              "outputs":{"type":"array","minItems":1,"maxItems":64,"items":{"type":"object",
                "required":["template","file"],"properties":{"template":{"type":"string","minLength":1},
                "file":{"type":"string"},"html":{"type":"boolean"}}}}}}
            """)!.AsObject();
        var plan = JsonNode.Parse(CameoConfig.Resolve(spec, root).Json)!;
        string source = Path.GetDirectoryName(Path.GetFullPath(manifest))!;
        string Resolve(JsonNode? path) => Path.GetFullPath((string)path!, source);
        string schema = Resolve(plan["schema"]);
        var input = Resolve(plan["input"]);
        var model = CameoConfig.Load(schema, input);
        var state = new GenerationState(directory, (bool?)plan["incremental"] ?? false, source, schema, input, model.Json);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new List<(string Name, string Destination, byte[] Data)>();
        long total = 0;
        foreach (var entry in plan["outputs"]!.AsArray())
        {
            cancellation.ThrowIfCancellationRequested();
            string name = (string)entry!["file"]!;
            if (!Regex.IsMatch(name, @"\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,126}(?<!\.)\z") || !names.Add(name))
                throw ConfigSchema.Invalid($"Invalid or duplicate output {name}");
            string dest = Path.Combine(directory, name);
            if (Directory.Exists(dest) || new FileInfo(dest).LinkTarget != null)
                throw ConfigSchema.Invalid($"Expected a regular output file for {name}");
            string file = Resolve(entry["template"]);
            bool html = (bool?)entry["html"] ?? false;
            var data = state.Prepare(name, dest, file, html, () =>
                Encoding.UTF8.GetBytes(Templates.TemplateDocument.Load(file, schema).Render(model, html)));
            if ((total += state.Items[^1].Bytes) > 32 * 1024 * 1024) throw ConfigSchema.Invalid("Output batch exceeds 32 MiB");
            if (data != null) pending.Add((name, dest, data));
        }
        var sidecar = state.Update();
        if (!publish) return state.Items;
        if (sidecar != null) pending.Add((GenerationState.Filename, state.Destination, sidecar));
        if (pending.Count == 0) return state.Items;
        Directory.CreateDirectory(directory);
        string scratch = Path.Combine(directory, ".cameo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        var completed = new Stack<(string Path, string? Backup)>();
        bool clean = true;
        try
        {
            foreach (var item in pending) File.WriteAllBytes(Path.Combine(scratch, item.Name), item.Data);
            foreach (var item in pending)
            {
                cancellation.ThrowIfCancellationRequested();
                string temp = Path.Combine(scratch, item.Name);
                string? backup = null;
                if (File.Exists(item.Destination))
                {
                    // The one-dot namespace includes the pending dependency manifest.
                    // User outputs cannot start with a dot, so two dots keep backups separate.
                    backup = Path.Combine(scratch, ".." + item.Name);
                    File.Replace(temp, item.Destination, backup);
                }
                else File.Move(temp, item.Destination);
                completed.Push((item.Destination, backup));
                if (item.Name != GenerationState.Filename) onProvisionalWrite?.Invoke(item.Name);
                cancellation.ThrowIfCancellationRequested();
            }
        }
        catch
        {
            clean = false;
            while (completed.TryPop(out var done))
            {
                if (done.Backup == null) File.Delete(done.Path);
                else File.Move(done.Backup, done.Path, true);
            }
            clean = true;
            throw;
        }
        finally { if (clean) Directory.Delete(scratch, true); }
        return state.Items;
    }
}
