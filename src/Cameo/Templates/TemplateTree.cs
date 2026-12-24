using System.Collections.Immutable;

namespace Cameo.Templates;

/// <summary>One instruction or a nested block. Alternative branches belong to their opening if or loop.</summary>
public sealed record TemplateNode(TemplateToken Token, ImmutableArray<TemplateNode> Body, ImmutableArray<TemplateNode> Alternatives);

public static partial class TemplateSyntax
{
    /// <summary>Build a source-preserving tree and reject mismatched blocks before code generation.</summary>
    public static ImmutableArray<TemplateNode> Parse(string source, string file = "template.cameot", bool typst = false)
    {
        var tokens = Scan(source, file, typst);
        int index = 0;
        ImmutableArray<TemplateNode> Read(int depth)
        {
            var nodes = ImmutableArray.CreateBuilder<TemplateNode>();
            while (index < tokens.Length)
            {
                var tag = tokens[index];
                if (tag.Kind is "end" or "else" or "between") break;
                index++;
                if (tag.Kind is not ("for" or "if" or "block" or "component" or "plural"))
                {
                    nodes.Add(new(tag, [], []));
                    continue;
                }
                if (depth == 24) throw tag.Error("Template nesting exceeds 24 blocks");
                if (tag.Text.Length == 0) throw tag.Error("Missing " + tag.Kind + " argument");
                var body = Read(depth + 1);
                var branches = ImmutableArray.CreateBuilder<TemplateNode>();
                if (tag.Kind == "for" && index < tokens.Length && tokens[index].Kind == "between")
                {
                    var separator = tokens[index++];
                    branches.Add(new(separator, Read(depth + 1), []));
                }
                bool final = false;
                while (index < tokens.Length && tokens[index].Kind == "else")
                {
                    var branch = tokens[index++];
                    if (tag.Kind == "plural" && branch.Text.Length != 0)
                    {
                        if (final || branch.Text is not ("zero" or "two" or "few" or "many") ||
                            branches.Any(b => b.Token.Text == branch.Text))
                            throw branch.Error("Unexpected or duplicate plural category");
                        branches.Add(new(branch, Read(depth + 1), []));
                        continue;
                    }
                    if (final || (tag.Kind != "if" && (tag.Kind is not ("for" or "plural") || branch.Text.Length != 0))) throw branch.Error("Unexpected else");
                    final = branch.Text.Length == 0;
                    if (!final && !branch.Text.StartsWith("if ", StringComparison.Ordinal))
                        throw branch.Error("Expected else or else if");
                    branches.Add(new(branch, Read(depth + 1), []));
                }
                if (index == tokens.Length) throw tag.Error("Missing {end} for " + tag.Kind);
                var end = tokens[index++];
                if (end.Text.Length != 0) throw end.Error("Unexpected text after end");
                nodes.Add(new(tag, body, branches.ToImmutable()));
            }
            return nodes.ToImmutable();
        }
        var root = Read(0);
        if (index != tokens.Length) throw tokens[index].Error("Unexpected " + tokens[index].Kind);
        return root;
    }
}
