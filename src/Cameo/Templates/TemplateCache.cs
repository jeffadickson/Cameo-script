using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Cameo.Templates;

/// <summary>A bounded, host-owned LRU of checked native programs. Models and rendered output never enter the key.</summary>
public sealed class TemplateCache
{
    private readonly int capacity;
    private readonly LinkedList<string> order = new();
    private readonly Dictionary<string, (LinkedListNode<string> Node, Lazy<TemplateProgram> Plan)> entries = new();

    /// <summary>Create a cache sized in compiled programs.</summary>
    public TemplateCache(int capacity = 16)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        this.capacity = capacity;
    }

    /// <summary>Compile once for a snapshot of source, schema, diagnostics filename and named dependencies.</summary>
    public TemplateProgram Get(string text, JsonObject schema, string file = "template.cameot",
        IReadOnlyDictionary<string,string>? partials = null, IReadOnlyDictionary<string,string>? layouts = null)
    {
        var contract = schema.DeepClone().AsObject();
        static Dictionary<string,string>? Snapshot(IReadOnlyDictionary<string,string>? sources) =>
            sources?.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        var parts = Snapshot(partials);
        var parents = Snapshot(layouts);
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(new JsonObject
        {
            ["file"] = file, ["text"] = text, ["contract"] = contract, ["parts"] = PlainJson.Node(parts), ["parents"] = PlainJson.Node(parents)
        }.ToJsonString())));
        Lazy<TemplateProgram> plan;
        lock (entries)
        {
            if (entries.TryGetValue(key, out var hit))
            {
                order.Remove(hit.Node);
                order.AddFirst(hit.Node);
                plan = hit.Plan;
            }
            else
            {
                plan = new(() => TemplateProgram.Compile(text, contract, file, parts, parents));
                entries.Add(key, (order.AddFirst(key), plan));
                if (entries.Count > capacity)
                {
                    entries.Remove(order.Last!.Value);
                    order.RemoveLast();
                }
            }
        }
        // Compilation is shared by identical requests without holding the cache lock.
        try { return plan.Value; }
        catch
        {
            lock (entries)
                if (entries.TryGetValue(key, out var old) && old.Plan == plan)
                {
                    order.Remove(old.Node);
                    entries.Remove(key);
                }
            throw;
        }
    }

    /// <summary>Read file inputs on each lookup so edits cannot reuse stale bytecode.</summary>
    public TemplateProgram GetFile(string template, string schema, string? buffer = null)
    {
        var inputs = ReadInputs(template, schema, buffer);
        return Get(inputs.Text, inputs.Schema, template, inputs.Parts, inputs.Layouts);
    }

    // Snapshot once so both compilation and source emission see the same dependencies.
    internal static (string Text, JsonObject Schema, Dictionary<string, string> Parts, Dictionary<string, string> Layouts)
        ReadInputs(string template, string schema, string? buffer = null)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(template))!;
        var parts = new Dictionary<string,string>(StringComparer.Ordinal);
        var layouts = new Dictionary<string,string>(StringComparer.Ordinal);
        long remaining = 4_194_304;
        foreach (var path in Directory.EnumerateFiles(directory, "*.cameot"))
        {
            string file = Path.GetFileName(path);
            bool layout = file.EndsWith(".layout.cameot", StringComparison.Ordinal);
            if (!layout && !file.EndsWith(".partial.cameot", StringComparison.Ordinal)) continue;
            if (parts.Count + layouts.Count >= 64) throw CameoTemplate.Error("Too many template dependencies", template);
            string text = CameoConfig.Read(path);
            if ((remaining -= text.Length) < 0) throw CameoTemplate.Error("Template dependencies exceed 4 Mi characters", template);
            string suffix = layout ? ".layout.cameot" : ".partial.cameot";
            (layout ? layouts : parts).Add(file[..^suffix.Length], text);
        }
        return (buffer ?? CameoConfig.Read(template), ConfigSource.Parse(CameoConfig.Read(schema), schema).Root,
            parts, layouts);
    }
}
