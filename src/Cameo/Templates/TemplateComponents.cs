using System.Collections.Immutable;
using System.Text.RegularExpressions;

namespace Cameo.Templates;

public static partial class TemplateSyntax
{
    // Substitute once at the declaration site. Keep caller coordinates for supplied
    // blocks and component coordinates for values provided to typed slots.
    internal static ImmutableArray<TemplateNode> Fill(TemplateNode call, ImmutableArray<TemplateNode> nodes)
    {
        var supplied = new Dictionary<string, TemplateNode>(StringComparer.Ordinal);
        foreach (var node in call.Body)
        {
            if (node.Token.Kind == "text" && string.IsNullOrWhiteSpace(node.Token.Text)) continue;
            var parts = node.Token.Text.Split(' ', 2);
            if (node.Token.Kind != "block" || !supplied.TryAdd(parts[0], node))
                throw node.Token.Error("Expected unique named component blocks");
        }
        var result = ImmutableArray.CreateBuilder<TemplateNode>();
        foreach (var node in nodes)
        {
            var tag = node.Token;
            if (tag.Kind != "slot") { result.Add(node); continue; }
            var match = Regex.Match(tag.Text, @"\A([a-zA-Z_]\w*)(?:\s+with\s+(.+))?\z");
            if (!match.Success) throw tag.Error("Expected slot name or slot name with expression");
            string key = match.Groups[1].Value;
            if (!supplied.Remove(key, out var fill)) throw call.Token.Error("Missing or repeated slot " + key);
            var signature = Regex.Match(fill.Token.Text,
                @"\A[a-zA-Z_]\w*(?:\s+([a-zA-Z_]\w*)\s*:\s*(integer|number|boolean|string))?\z");
            if (!signature.Success || signature.Groups[1].Success != match.Groups[2].Success)
                throw fill.Token.Error("Slot binding must match the component value");
            if (signature.Groups[1].Success)
            {
                string name = signature.Groups[1].Value;
                if (name.StartsWith("__ct", StringComparison.Ordinal)) throw fill.Token.Error("Reserved slot name");
                string binding = name + ": " + signature.Groups[2].Value + " = " + match.Groups[2].Value;
                fill = fill with { Body = fill.Body.Insert(0, new(tag with { Kind = "slotBinding", Text = binding }, [], [])) };
            }
            result.Add(fill);
        }
        if (supplied.Count > 0) throw supplied.First().Value.Token.Error("Unused slot " + supplied.Keys.First());
        return result.ToImmutable();
    }

    private static TemplateNode Inherit(TemplateNode child, TemplateNode previous)
    {
        bool used = false;
        var body = child.Body.ToBuilder();
        for (int i = 0; i < body.Count; i++)
        {
            if (body[i].Token.Kind != "parent") continue;
            if (used) throw body[i].Token.Error("Repeated parent content");
            used = true;
            body[i] = previous;
        }
        return child with { Body = body.ToImmutable() };
    }
}
