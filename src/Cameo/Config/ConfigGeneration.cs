using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Cameo;

/// <summary>Prepare all outputs first. Publish each by rename and retain recovery copies until completion.</summary>
public static class ConfigGeneration
{
    /// <summary>Generate flat output files under a caller-selected directory. Returns changed names only.</summary>
    public static IReadOnlyList<string> Generate(string manifest, string directory)
    {
        var root = ConfigSource.Parse(CameoConfig.Read(manifest), manifest);
        var spec = JsonNode.Parse("""
            {"type":"object","required":["schema","input","outputs"],"properties":{
              "schema":{"type":"string","minLength":1},"input":{"type":"string","minLength":1},
              "outputs":{"type":"array","minItems":1,"maxItems":64,"items":{"type":"object",
                "required":["template","file"],"properties":{"template":{"type":"string","minLength":1},
                "file":{"type":"string"},"html":{"type":"boolean"}}}}}}
            """)!.AsObject();
        var plan = JsonNode.Parse(CameoConfig.Resolve(spec, root).Json)!;
        string source = Path.GetDirectoryName(Path.GetFullPath(manifest))!;
        string Resolve(JsonNode? path) => Path.GetFullPath((string)path!, source);
        string schema = Resolve(plan["schema"]);
        var model = CameoConfig.Load(schema, Resolve(plan["input"]));
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new List<(string Name, string Destination, byte[] Data)>();
        long total = 0;
        foreach (var entry in plan["outputs"]!.AsArray())
        {
            string name = (string)entry!["file"]!;
            if (!Regex.IsMatch(name, @"\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,126}(?<!\.)\z") || !names.Add(name))
                throw ConfigSchema.Invalid($"Invalid or duplicate output {name}");
            string dest = Path.Combine(directory, name);
            if (Directory.Exists(dest) || new FileInfo(dest).LinkTarget != null)
                throw ConfigSchema.Invalid($"Expected a regular output file for {name}");
            string file = Resolve(entry["template"]);
            var data = Encoding.UTF8.GetBytes(CameoTemplate.Render(CameoTemplate.CheckFile(file, schema),
                model, (bool?)entry["html"] ?? false, file));
            if ((total += data.Length) > 32 * 1024 * 1024) throw ConfigSchema.Invalid("Output batch exceeds 32 MiB");
            if (!File.Exists(dest) || new FileInfo(dest).Length != data.Length || !File.ReadAllBytes(dest).SequenceEqual(data))
                pending.Add((name, dest, data));
        }
        if (pending.Count == 0) return [];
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
                string temp = Path.Combine(scratch, item.Name);
                string? backup = null;
                if (File.Exists(item.Destination))
                {
                    backup = Path.Combine(scratch, "." + item.Name);
                    File.Replace(temp, item.Destination, backup);
                }
                else File.Move(temp, item.Destination);
                completed.Push((item.Destination, backup));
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
        return pending.Select(item => item.Name).ToArray();
    }
}
