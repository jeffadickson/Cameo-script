using System.Collections.Immutable;
using System.Text.RegularExpressions;

namespace Cameo.Templates;

public static partial class TemplateSyntax
{
    // Resolve overrides before code generation so diagnostics retain the defining file.
    internal static ImmutableArray<TemplateNode> Compose(string text, string file, IReadOnlyDictionary<string,string>? layouts)
    {
        bool typst = IsTypst(text);
        var active = new HashSet<string>(StringComparer.Ordinal);
        ImmutableArray<TemplateNode> Resolve(string source, string origin)
        {
            var nodes = Parse(source, origin, typst);
            var blocks = new Dictionary<string, TemplateNode>(StringComparer.Ordinal);
            var first = nodes.FirstOrDefault(n => n.Token.Kind != "text" || !string.IsNullOrWhiteSpace(n.Token.Text));
            bool extends = first?.Token.Kind == "extends";
            foreach (var node in nodes)
            {
                var tag = node.Token;
                if (tag.Kind == "block")
                {
                    if (!Regex.IsMatch(tag.Text, @"\A[A-Za-z_][A-Za-z0-9_]*\z") || !blocks.TryAdd(tag.Text, node))
                        throw tag.Error("Invalid or duplicate block " + tag.Text);
                }
                else if (extends && first != node && !(tag.Kind == "text" && string.IsNullOrWhiteSpace(tag.Text)))
                    throw tag.Error("Only named blocks may follow extends");
            }
            if (!extends) return nodes;
            var parent = first!.Token;
            if (!Regex.IsMatch(parent.Text, @"^""[a-zA-Z_][a-zA-Z0-9_]*""$") ||
                layouts == null || !layouts.TryGetValue(parent.Text[1..^1], out var layout))
                throw parent.Error("Unknown layout " + parent.Text);
            string name = parent.Text[1..^1];
            if (!active.Add(name) || active.Count > 8) throw parent.Error("Recursive or excessive layout inheritance");
            var result = Resolve(layout, name + ".layout.cameot").ToBuilder();
            for (int i = 0; i < result.Count; i++)
                if (result[i].Token.Kind == "block" && blocks.Remove(result[i].Token.Text, out var replacement))
                    result[i] = Inherit(replacement, result[i]);
            if (blocks.Count > 0) throw blocks.First().Value.Token.Error("No matching layout block");
            return result.ToImmutable();
        }
        return Resolve(text, file);
    }
}
