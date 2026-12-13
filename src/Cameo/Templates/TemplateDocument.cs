namespace Cameo.Templates;

/// <summary>Checked file template. Liquid compatibility is selected before compiling the native program.</summary>
public sealed class TemplateDocument
{
    private static readonly TemplateCache Programs = new();
    private readonly TemplateProgram? program;
    private readonly string file;
    private readonly string? liquid;

    private TemplateDocument(string file, TemplateProgram? program, string? liquid) =>
        (this.file, this.program, this.liquid) = (file, program, liquid);

    /// <summary>True for templates compiled by the Cameo compiler.</summary>
    public bool IsNative => program != null;

    /// <summary>Check a file or an unsaved buffer. Model data is unnecessary for checking.</summary>
    public static TemplateDocument Load(string path, string schema, string? buffer = null)
    {
        string text = buffer ?? CameoConfig.Read(path);
        if (!Native(text))
            return new(path, null, CameoTemplate.CheckFile(path, schema, text));
        return new(path, Programs.GetFile(path, schema, text), null);
    }

    internal static bool Native(string text)
    {
        bool native = TemplateHtml.Enabled(text) || text.StartsWith("#!cameo\n", StringComparison.Ordinal) || text.StartsWith("#!cameo\r\n", StringComparison.Ordinal);
        bool legacy = text.StartsWith("#!liquid\n", StringComparison.Ordinal) || text.StartsWith("#!liquid\r\n", StringComparison.Ordinal);
        return native || !(legacy || text.Contains("{{") || text.Contains("{%"));
    }

    /// <summary>Preview a saved native template with sample data. Optional portable checks use the editor buffer.</summary>
    public static string Preview(string file, string schema, string input, string locale = "invariant")
    {
        var doc = Load(file, schema);
        if (doc.program == null) throw ConfigSchema.Invalid("Preview requires a native template");
        return doc.program.RenderLocalized(CameoConfig.Load(schema, input), locale);
    }

    /// <summary>Stream a native document to a new UTF-8 file. The destination appears only
    /// after successful evaluation and close. The input model is still materialized.</summary>
    public void WriteNewFile(CameoConfig model, string destination, int maxCharacters = 67_108_864,
        long maxSteps = 1_000_000, CancellationToken cancellation = default)
    {
        if (program == null) throw ConfigSchema.Invalid("Streaming requires a native template");
        if (maxCharacters < 0 || maxSteps < 1) throw ConfigSchema.Invalid("Invalid stream budget");
        if (string.IsNullOrWhiteSpace(destination) || destination.Contains('\0'))
            throw ConfigSchema.Invalid("Expected an output file");
        cancellation.ThrowIfCancellationRequested();
        string path = Path.GetFullPath(destination);
        string parent = Path.GetDirectoryName(path) ?? throw ConfigSchema.Invalid("Expected a file path");
        if (!Directory.Exists(parent)) throw new DirectoryNotFoundException(parent);
        if (File.Exists(path) || Directory.Exists(path)) throw new IOException("Output already exists");
        string staging = Path.Combine(parent, ".cameo-" + Guid.NewGuid().ToString("N") + ".tmp");
        // CreateNew establishes ownership before cleanup. Never remove another writer's file.
        var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stream)
            using (var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false, true), 32768))
                program.Write(model, writer, maxCharacters: maxCharacters, maxSteps: maxSteps, cancellation: cancellation);
            cancellation.ThrowIfCancellationRequested();
            File.Move(staging, path, overwrite: false);
        }
        catch
        {
            File.Delete(staging);
            throw;
        }
    }

    internal static string SchemaPath(string file)
    {
        foreach (var suffix in new[] { ".csharp.cameot", ".browser.cameot" })
            if (file.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return file[..^suffix.Length] + ".schema.json";
        return Path.ChangeExtension(file, ".schema.json");
    }

    internal static void CheckTarget(string file, string schema, string text)
    {
        if (file.EndsWith(".csharp.cameot", StringComparison.OrdinalIgnoreCase))
        {
            var snapshot = TemplateCache.ReadInputs(file, schema, text);
            _ = TemplateCSharp.Emit(text, snapshot.Schema, file, snapshot.Layouts, snapshot.Parts);
        }
        else if (file.EndsWith(".browser.cameot", StringComparison.OrdinalIgnoreCase))
        {
            var snapshot = TemplateCache.ReadInputs(file, schema, text);
            _ = TemplateJavaScript.Emit(text, snapshot.Schema, file, snapshot.Layouts);
        }
        else Load(file, schema, text);
    }

    /// <summary>Render the checked template, encoding inserted text when HTML is requested.</summary>
    public string Render(CameoConfig model, bool html = false) => program != null
        ? program.Render(model, html)
        : CameoTemplate.Render(liquid!, model, html, file);
}
