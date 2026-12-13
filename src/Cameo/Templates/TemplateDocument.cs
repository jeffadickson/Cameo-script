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

    /// <summary>Render the checked template, encoding inserted text when HTML is requested.</summary>
    public string Render(CameoConfig model, bool html = false) => program != null
        ? program.Render(model, html)
        : CameoTemplate.Render(liquid!, model, html, file);
}
