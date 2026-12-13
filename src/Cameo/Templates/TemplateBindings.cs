using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Cameo.Templates;

/// <summary>Lexical bindings for an incomplete editor buffer. Compilation remains authoritative.</summary>
internal static class TemplateBindings
{
    internal sealed record Binding(string Name, TemplateToken Site, JsonObject? Schema);

    internal static Dictionary<string,Binding> Visible(string text, JsonObject schema, int line, int column)
    {
        var result = new Dictionary<string,Binding>(StringComparer.Ordinal);
        int offset = 0;
        for (int i = 0; i < line; i++)
        {
            int next = text.IndexOf('\n', offset);
            if (next < 0) return result;
            offset = next + 1;
        }
        int cursor = offset + Math.Clamp(column, 0, text.Length - offset);
        // Only complete directives before the cursor can introduce a binding.
        int last = text[..cursor].LastIndexOf('}');
        if (last < 0) return result;
        var scopes = new Stack<List<Binding>>();
        scopes.Push([]);
        try
        {
            foreach (var token in TemplateSyntax.Scan(text[..(last + 1)]))
            {
                if (token.Kind == "between" && scopes.Count > 1)
                {
                    // Drop body locals but retain the loop names for the following item.
                    scopes.Peek().RemoveAll(binding => binding.Site.Kind != "for");
                }
                if (token.Kind is "end" or "else" && scopes.Count > 1) scopes.Pop();
                if (token.Kind is "if" or "else" or "for" or "block" or "component" or "plural") scopes.Push([]);
                if (token.Kind == "block")
                {
                    var signature = Regex.Match(token.Text, @"^\w+\s+(\w+)\s*:");
                    if (signature.Success) scopes.Peek().Add(new(signature.Groups[1].Value, token, null));
                }
                if (token.Kind is not ("for" or "let" or "param")) continue;
                var textToMatch = token.Text;
                if (token.Kind == "for")
                {
                    var loop = TemplateProgram.Loop(token);
                    if (loop.Index != null) scopes.Peek().Add(new(loop.Index, token, null));
                    textToMatch = loop.Item + " in " + loop.Collection;
                }
                var match = Regex.Match(textToMatch, @"^([A-Za-z_]\w*)\s*(?:in\s+|=|:)\s*(.*)$");
                if (!match.Success) continue;
                JsonObject? field = null;
                if (token.Kind == "for")
                {
                    var names = match.Groups[2].Value.Split('.');
                    field = scopes.SelectMany(s => s).FirstOrDefault(b => b.Name == names[0])?.Schema ??
                        schema["properties"]?[names[0]] as JsonObject;
                    foreach (string name in names.Skip(1)) field = field?["properties"]?[name] as JsonObject;
                    field = field?["items"] as JsonObject;
                }
                scopes.Peek().Add(new(match.Groups[1].Value, token, field));
            }
        }
        catch (Exception ex) when (ex is ConfigException or InvalidOperationException) { return result; }
        foreach (var binding in scopes.Reverse().SelectMany(s => s)) result[binding.Name] = binding;
        return result;
    }
}
