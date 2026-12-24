using System.Collections.Immutable;
using System.Text;

namespace Cameo.Templates;

/// <summary>A native template token with one-based source coordinates in UTF-16 units.</summary>
public sealed record TemplateToken(string Kind, string Text, string File, int Line, int Column)
{
    internal ConfigException Error(string message) => new(new ConfigIssue("CTPL001", "", message, File, Line, Column));
}

/// <summary>Native template front end. Expression syntax belongs to the Cameo parser.</summary>
public static partial class TemplateSyntax
{
    internal static (int Width, TemplateToken Call) Indented(TemplateToken site)
    {
        int split = site.Text.IndexOf(' ');
        if (split < 1 || !int.TryParse(site.Text[..split], System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out int width) || width is < 1 or > 64)
            throw site.Error("Expected indent width 1 through 64 and a named partial");
        return (width, site with { Kind = "include", Text = site.Text[(split + 1)..].Trim() });
    }

    /// <summary>Scan bounded input, keeping quoted and nested braces inside expressions.</summary>
    public static ImmutableArray<TemplateToken> Scan(string source, string file = "template.cameot", bool typst = false)
    {
        var result = ImmutableArray.CreateBuilder<TemplateToken>();
        int at = 0, row = 1, col = 1;
        if (source.Length > 1_048_576) throw CameoTemplate.Error("Template exceeds 1 Mi characters", file);
        if (typst || IsTypst(source)) return ScanTypst(source, file);
        char Next()
        {
            char c = source[at++];
            if (c == '\n') { row++; col = 1; } else col++;
            return c;
        }
        if (TemplateHtml.Enabled(source) || source.StartsWith("#!cameo\n", StringComparison.Ordinal) || source.StartsWith("#!cameo\r\n", StringComparison.Ordinal))
            while (Next() != '\n') { }
        while (at < source.Length)
        {
            var token = new TemplateToken("text", "", file, row, col);
            if (result.Count >= 20_001) throw token.Error("Too many template tokens");
            if (source[at] != '{' || source.AsSpan(at).StartsWith("{{"))
            {
                var literal = new StringBuilder();
                while (at < source.Length)
                {
                    char c = source[at];
                    if (c is '{' or '}')
                    {
                        if (at + 1 == source.Length || source[at + 1] != c)
                        {
                            if (c == '}') throw new TemplateToken("", "", file, row, col).Error("Use }} for a literal brace");
                            break;
                        }
                        Next();
                    }
                    literal.Append(Next());
                }
                result.Add(token with { Text = literal.ToString() });
                continue;
            }

            Next();
            // Opaque regions can contain arbitrary braces and newlines. Advance
            // through the closing marker too so later diagnostics keep their coordinates.
            bool raw = source.AsSpan(at).StartsWith("#raw}");
            if (raw || source.AsSpan(at).StartsWith("#--"))
            {
                string close = raw ? "{/raw}" : "--#}";
                int first = at + (raw ? 5 : 3);
                int stop = source.IndexOf(close, first, StringComparison.Ordinal);
                if (stop < 0) throw token.Error("Missing " + close);
                if (raw) result.Add(token with { Text = source[first..stop] });
                while (at < stop + close.Length) Next();
                continue;
            }
            int start = at, depth = 0;
            char quote = '\0';
            while (at < source.Length)
            {
                char c = Next();
                if (c is '\n' or '\r' || at - start > 2049) throw token.Error("Expected a single-line expression up to 2048 characters");
                if (quote != '\0')
                {
                    if (c == '\\' && at < source.Length && source[at] is not ('\r' or '\n')) Next();
                    else if (c == quote) quote = '\0';
                }
                else if (c is '\'' or '"') quote = c;
                else if (c == '{') depth++;
                else if (c == '}' && depth-- == 0) break;
            }
            if (depth != -1) throw token.Error("Unclosed template expression");
            string body = source[start..(at - 1)].Trim();
            // Explicit trim markers affect adjacent output, never source coordinates.
            if (body.StartsWith('~'))
            {
                if (result.Count > 0 && result[^1].Kind == "text")
                    result[^1] = result[^1] with { Text = result[^1].Text.TrimEnd() };
                body = body[1..].TrimStart();
            }
            if (body.EndsWith('~'))
            {
                while (at < source.Length && char.IsWhiteSpace(source[at])) Next();
                body = body[..^1].TrimEnd();
            }
            if (body.Length == 0) throw token.Error("Empty expression");
            int space = body.AsSpan().IndexOfAny(' ', '\t');
            string keyword = space < 0 ? body : body[..space];
            if (body == "#parent") result.Add(token with { Kind = "parent" });
            else if (space > 0 && keyword is "component" or "slot" or "indent" or "plural")
                result.Add(token with { Kind = keyword, Text = body[keyword.Length..].Trim() });
            else if (body == "#between") result.Add(token with { Kind = "between" });
            else if (keyword is "for" or "if" or "else" or "end" or "let" or "include" or "block" or "extends" or "param")
                result.Add(token with { Kind = keyword, Text = body[keyword.Length..].Trim() });
            else result.Add(token with { Kind = "print", Text = body });
        }
        return result.ToImmutable();
    }
}
