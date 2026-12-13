using Fluid;
using Fluid.Values;
using Cameo.Runtime.Stdlib;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;

namespace Cameo;

/// <summary>Bounded Liquid templates over validated JSON models. A render has no filesystem provider.</summary>
public static partial class CameoTemplate
{
    private static readonly FluidParser Parser = new();
    private static readonly TemplateOptions Options = new TemplateOptionsBuilder()
        .WithCultureInfo(CultureInfo.InvariantCulture)
        .WithStrictVariables().WithStrictFilters()
        .AddFilter("cameo_format", (input, args, context) =>
        {
            string spec = args.At(0).ToStringValue(context);
            if (!NumberPresentation.Valid(spec)) throw new FormatException("Invalid numeric format");
            var number = input.ToNumberValue(context);
            string formatted = spec == ","
                ? number.ToString("N0", CultureInfo.InvariantCulture)
                : NumberPresentation.RenderNumber(spec, (double)number);
            return new ValueTask<FluidValue>(StringValue.Create(formatted));
        })
        .WithMaxRecursion(24).WithMaxSteps(100_000).WithMaxCollectionSize(10_000)
        .WithMaxOutputSize(4_194_304).Build();

    internal static ConfigException Error(string message, string file, int line = 1) =>
        new(new ConfigIssue("CCT001", "", message, file, line));

    /// <summary>Render text or explicitly HTML-escaped output. No raw host objects are exposed.</summary>
    public static string Render(string template, CameoConfig model, bool html = false, string file = "template.cameot")
    {
        if (template.Length > 1_048_576) throw Error("Template exceeds 1 Mi characters", file);
        if (!Parser.TryParse(template, out var parsed, out var error)) throw Error(error ?? "Invalid template", file);
        try
        {
            var context = new TemplateContext(JsonNode.Parse(model.Json)!.AsObject(), Options)
            {
                Now = () => DateTimeOffset.UnixEpoch,
                TimeZone = TimeZoneInfo.Utc
            };
            return html ? parsed.Render(context, HtmlEncoder.Default) : parsed.Render(context);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            throw Error($"Template evaluation failed: {e.Message}", file);
        }
    }

    /// <summary>Validate the input before rendering any text.</summary>
    public static string RenderFile(string template, string schema, string input, bool html = false) =>
        Templates.TemplateDocument.Load(template, schema).Render(CameoConfig.Load(schema, input), html);
}
