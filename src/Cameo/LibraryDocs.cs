using System.Text;
using Cameo.Runtime.Syntax;

namespace Cameo;

/// <summary>Generate a stable Markdown reference without executing a module.</summary>
public static class LibraryDocs
{
    /// <summary>Document explicit declarations and adjacent line comments in source order.</summary>
    public static string Markdown(string project, string name)
    {
        string path = LibraryApi.Find(project, name);
        string source = File.ReadAllText(path);
        var lines = source.ReplaceLineEndings("\n").Split('\n');
        var tokens = Lexer.Tokenize(source, path, cameo: true);
        var text = new StringBuilder($"# `{name}`\n\n");
        if (File.Exists(path + ".json"))
        {
            var manifest = LibraryManifest.Read(path, name);
            text.Append($"Version {manifest.Version}\n\n{manifest.Description}\n\n");
        }
        text.Append($"```swift\nuse {name}\n```\n");
        foreach (var item in LibraryApi.Read(path))
        {
            text.Append($"\n## `{item.Name}`\n\n");
            int row = item.Line - 1;
            int start = row;
            while (start > 0 && lines[start - 1].TrimStart().StartsWith("//", StringComparison.Ordinal)) start--;
            for (int j = start; j < row; j++)
                text.Append(lines[j].TrimStart().TrimStart('/').Trim()).Append('\n');
            if (start < row) text.Append('\n');
            // Token offsets avoid treating braces inside string defaults as the body.
            int index = tokens.FindIndex(t => t.Line == item.Line && t.Col == item.Column && t.Text == "export");
            if (index >= 0)
            {
                int depth = 0;
                int end = tokens[index].End;
                for (int i = index + 1; i < tokens.Count; i++)
                {
                    var token = tokens[i];
                    if (token.Kind == TokenKind.Eof || (depth == 0 && token.Line > tokens[index].Line &&
                        token.Kind != TokenKind.Op && tokens[i - 1].Text != "->")) break;
                    if (token.Kind == TokenKind.Op)
                    {
                        if (depth == 0 && token.Text is "{" or "=" or ";") break;
                        if (token.Text == "(") depth++;
                        if (token.Text == ")") depth--;
                    }
                    end = token.End;
                }
                text.Append("```swift\n").Append(source[tokens[index].Pos..end].ReplaceLineEndings("\n"))
                    .Append("\n```\n\n");
            }
            text.Append(item.HasRuntimeValue ? "Runtime binding" : "Type only")
                .Append($" · line {item.Line}\n");
        }
        return text.ToString();
    }
}
