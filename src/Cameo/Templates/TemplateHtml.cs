using System.Text;
using System.Text.RegularExpressions;

namespace Cameo.Templates;

/// <summary>Conservative HTML fragment grammar. Static markup is trusted.
/// Every control-flow arm and partial must return to HTML text context.</summary>
internal static class TemplateHtml
{
    internal static bool Enabled(string source) => source.StartsWith("#!cameo-html\n", StringComparison.Ordinal)
        || source.StartsWith("#!cameo-html\r\n", StringComparison.Ordinal);

    internal static string Css(string value)
    {
        var result = new StringBuilder("\"");
        foreach (var rune in value.EnumerateRunes())
            result.Append('\\').Append(rune.Value.ToString("x", System.Globalization.CultureInfo.InvariantCulture)).Append(' ');
        return result.Append('"').ToString();
    }

    // Only fixed tokens enter the skeletal markup. Neither values nor expressions
    // can affect parsing. Control characters used for slots are forbidden in text.
    internal static void Check(IEnumerable<TemplateNode> nodes)
    {
        var tokens = new Queue<TemplateToken>();
        var buffer = new StringBuilder();
        TemplateToken? origin = null;
        foreach (var node in nodes)
        {
            var site = node.Token;
            origin ??= site;
            if (site.Kind == "text")
            {
                if (site.Text.IndexOf('\0') >= 0) throw site.Error("NUL in HTML fragment");
                buffer.Append(site.Text);
            }
            else
            {
                tokens.Enqueue(site);
                buffer.Append('\0');
            }
        }
        if (origin == null) return;
        string html = buffer.ToString();
        int pos = 0;
        var stack = new Stack<string>();
        ConfigException Invalid() => (tokens.TryPeek(out var tok) ? tok : origin).Error("Unsupported or unbalanced checked HTML fragment");
        void Field(string context)
        {
            var site = tokens.Dequeue();
            if (site.Kind != "print")
            {
                if (context != "text") throw site.Error("Directives require HTML text context");
                return;
            }
            var format = TemplateProgram.SplitDisplay(site.Text).Format;
            if (context is "url" or "cssstr" or "jsstr" ? format != context : format is "jsstr" or "cssstr")
                throw site.Error("Invalid insertion for " + context + " context");
        }
        while (pos < html.Length)
        {
            char c = html[pos++];
            if (c == '\0') { Field("text"); continue; }
            if (c != '<') continue;
            int end = html.IndexOf('>', pos);
            if (end < 0) throw Invalid();
            string tag = html[pos..end];
            pos = end + 1;
            if (tag.StartsWith('/'))
            {
                if (!stack.TryPop(out var name) || tag[1..] != name) throw Invalid();
                continue;
            }
            if (tag is "script" or "style" or "script type=\"application/json\"")
            {
                string close = tag == "style" ? "</style>" : "</script>";
                int finish = html.IndexOf(close, pos, StringComparison.Ordinal);
                if (finish < 0) throw Invalid();
                string code = html[pos..finish].Trim();
                if (code.Contains('\0'))
                {
                    bool ok = tag switch
                    {
                        "script" => Regex.IsMatch(code, @"\Aconst [a-zA-Z_]\w* = \x00;\z"),
                        "style" => Regex.IsMatch(code, @"\A:root\s*\{\s*--[a-zA-Z0-9-]+:\s*\x00;\s*\}\z"),
                        _ => code == "\0"
                    };
                    if (!ok) throw Invalid();
                    Field(tag == "style" ? "cssstr" : "jsstr");
                }
                else if (code.Contains('<')) throw Invalid();
                pos = finish + close.Length;
                continue;
            }
            var head = Regex.Match(tag, @"\A[a-z][a-z0-9]*");
            if (!head.Success || !Allowed.Contains(head.Value)) throw Invalid();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int offset = head.Length;
            while (offset < tag.Length)
            {
                var attribute = Attribute.Match(tag, offset);
                if (!attribute.Success) throw Invalid();
                offset += attribute.Length;
                string key = attribute.Groups[1].Value, value = attribute.Groups[3].Value;
                if (!seen.Add(key) || key.StartsWith("on", StringComparison.Ordinal) || key is "style" or "srcdoc") throw Invalid();
                if (!value.Contains('\0')) continue;
                bool url = key is "href" or "src" or "action";
                if (url)
                {
                    // Keep the origin and path prefix literal. Require a local path.
                    if (!Regex.IsMatch(value, @"\A/[a-zA-Z0-9_-]+[/#?]") || value.Contains('\\')) throw Invalid();
                }
                else if (key is not ("class" or "id" or "title" or "alt" or "value" or "name") &&
                         !key.StartsWith("data-", StringComparison.Ordinal) && !key.StartsWith("aria-", StringComparison.Ordinal))
                    throw Invalid();
                foreach (char ch in value) if (ch == '\0') Field(url ? "url" : "attribute");
            }
            if (head.Value is not ("br" or "hr" or "img" or "input")) stack.Push(head.Value);
        }
        if (stack.Count != 0) throw Invalid();
    }

    private static readonly Regex Attribute = new("""\G\s+([a-z][a-z0-9-]*)=(["'])([^<>"']*)\2""");
    private static readonly HashSet<string> Allowed = new(
        "a article aside b blockquote br button caption code div em footer form h1 h2 h3 h4 h5 h6 header hr i img input label li main nav ol p pre section small span strong table tbody td tfoot th thead tr ul".Split(' '),
        StringComparer.Ordinal);
}
