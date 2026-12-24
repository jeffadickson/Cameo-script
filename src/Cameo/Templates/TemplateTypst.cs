using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;
using Cameo.Runtime;
using Cameo.Runtime.Stdlib;
using Cameo.Runtime.Vm;

namespace Cameo.Templates;

public static partial class TemplateSyntax
{
    /// <summary>Whether the source starts with <c>#!cameo-typst</c>.</summary>
    public static bool IsTypst(string source) => source.StartsWith("#!cameo-typst\n", StringComparison.Ordinal)
        || source.StartsWith("#!cameo-typst\r\n", StringComparison.Ordinal);

    private static bool Directive(string kind) => kind is not ("text" or "print");

    // Typst mode: {{ }} belongs to Cameo and { } to Typst. A directive alone on its line removes that line.
    private static ImmutableArray<TemplateToken> ScanTypst(string source, string file)
    {
        var result = ImmutableArray.CreateBuilder<TemplateToken>();
        int at = 0, row = 1, col = 1;
        var text = new StringBuilder();
        TemplateToken? textAt = null;
        void Move(int to) { while (at < to) if (source[at++] == '\n') { row++; col = 1; } else col++; }
        TemplateToken Here(string kind = "text") => new(kind, "", file, row, col);
        void Flush()
        {
            if (text.Length > 0) result.Add(textAt! with { Text = text.ToString() });
            text.Clear();
            textAt = null;
        }
        void Literal(int to)
        {
            if (to == at) return;
            textAt ??= Here();
            text.Append(source, at, to - at);
            Move(to);
        }
        // Whether only blanks stand before the text built so far on this line and after `end`.
        bool Alone(int start, int end, out int next)
        {
            next = end;
            while (next < source.Length && source[next] is ' ' or '\t' or '\r') next++;
            if (next < source.Length && source[next] != '\n') return false;
            int back = start - 1;
            while (back >= 0 && source[back] is ' ' or '\t') back--;
            if (back >= 0 && source[back] != '\n') return false;
            if (next < source.Length) next++;
            return true;
        }
        void Trim(int start)
        {
            int blanks = 0;
            while (start - blanks > 0 && source[start - blanks - 1] is ' ' or '\t') blanks++;
            blanks = Math.Min(blanks, text.Length);
            text.Length -= blanks;
        }

        if (IsTypst(source)) Move(source.IndexOf('\n') + 1);
        while (at < source.Length)
        {
            int open = source.IndexOf("{{", at, StringComparison.Ordinal);
            if (open < 0) { Literal(source.Length); break; }
            Literal(open);
            var token = Here("print");
            if (result.Count >= 20_001) throw token.Error("Too many template tokens");
            var rest = source.AsSpan(open);
            if (rest.StartsWith("{{#--"))
            {
                int stop = source.IndexOf("--#}}", open + 5, StringComparison.Ordinal);
                if (stop < 0) throw token.Error("This comment is never closed. End it with --#}}");
                if (Alone(open, stop + 5, out int after)) { Trim(open); Move(after); } else Move(stop + 5);
                if (text.Length == 0) textAt = null;
                continue;
            }
            if (rest.StartsWith("{{#raw}}"))
            {
                int stop = source.IndexOf("{{/raw}}", open + 8, StringComparison.Ordinal);
                if (stop < 0) throw token.Error("Missing {{/raw}}");
                Flush();
                Move(open + 8);
                Literal(stop);
                Flush();
                Move(stop + 8);
                continue;
            }
            int depth = 0, end = open + 2;
            char quote = '\0';
            for (; ; end++)
            {
                if (end >= source.Length || end - open > 4096)
                    throw token.Error("This {{ is never closed. End the expression with }} (write {{\"{{\"}} for two literal braces)");
                char c = source[end];
                if (quote != '\0') { if (c == '\\') end++; else if (c == quote || c == '\n') quote = '\0'; }
                else if (c is '"' or '\'') quote = c;
                else if (c == '{') depth++;
                else if (c == '}' && depth > 0) depth--;
                else if (c == '}' && end + 1 < source.Length && source[end + 1] == '}') break;
            }
            string body = source[(open + 2)..end].ReplaceLineEndings(" ").Trim();
            int close = end + 2;
            bool before = body.StartsWith('~'), behind = body.EndsWith('~') && body.Length > 1;
            if (before) body = body[1..].TrimStart();
            if (behind) body = body[..^1].TrimEnd();
            if (body.Length == 0) throw token.Error("Empty expression. Write a value between {{ and }}");
            int space = body.AsSpan().IndexOfAny(' ', '\t');
            string keyword = space < 0 ? body : body[..space], tail = space < 0 ? "" : body[space..].Trim();
            if (body == "#parent") token = token with { Kind = "parent" };
            else if (body == "#between") token = token with { Kind = "between" };
            else if (space > 0 && keyword is "component" or "slot" or "indent" or "plural"
                || keyword is "for" or "if" or "else" or "end" or "let" or "include" or "block" or "extends" or "param")
                token = token with { Kind = keyword, Text = tail };
            else token = token with { Text = body };
            if (before) text.Length = text.ToString().TrimEnd().Length;
            if (Directive(token.Kind) && Alone(open, close, out int following)) { if (!before) Trim(open); close = following; }
            if (behind) while (close < source.Length && char.IsWhiteSpace(source[close])) close++;
            Flush();
            result.Add(token);
            Move(close);
        }
        Flush();
        return result.ToImmutable();
    }
}

/// <summary>Part of generated Typst source and the template token it came from.</summary>
public readonly record struct TypstSegment(int Start, TemplateToken Token);

/// <summary>Generated Typst source. <see cref="Issues"/> holds the values that could not be written; the text then has gaps.</summary>
public sealed record TypstOutput(string Text, IReadOnlyList<TypstSegment> Map, IReadOnlyList<ConfigIssue> Issues)
{
    /// <summary>The template position behind an offset of the generated text.</summary>
    public (string File, int Line, int Column) Locate(int offset)
    {
        int low = 0, high = Map.Count - 1;
        if (high < 0) return ("", 1, 1);
        while (low < high)
        {
            int mid = (low + high + 1) / 2;
            if (Map[mid].Start <= offset) low = mid; else high = mid - 1;
        }
        var (start, token) = Map[low];
        if (token.Kind != "text") return (token.File, token.Line, token.Column);
        int length = Math.Clamp(offset - start, 0, token.Text.Length), line = token.Line, column = token.Column;
        for (int i = 0; i < length; i++) if (token.Text[i] == '\n') { line++; column = 1; } else column++;
        return (token.File, line, column);
    }
}

// Placement of one inserted value. A unit follows directly when Unit is set; Trusted source is copied as it is.
internal sealed record TypstSite(TypstSlot Slot, bool Unit, bool Trusted);

public sealed partial class TemplateProgram
{
    private Dictionary<int, TypstSite>? typst;

    /// <summary>Generated text for syntax checks without data: first branches, one pass of each loop, dummy values.</summary>
    public TypstOutput? Skeleton { get; private set; }

    /// <summary>Whether this program writes Typst source.</summary>
    public bool IsTypst => typst != null;

    /// <summary>Writes Typst source. Text from the data appears only as escaped literals. All values that do not fit
    /// their place are reported together.</summary>
    /// <param name="model">The checked data.</param>
    /// <param name="locale">Default locale of <c>fmt</c>. Without it a string field <c>locale</c> of the data counts, then en-US.</param>
    /// <param name="maxSteps">Bound on calls and loop turns.</param>
    /// <param name="cancellation">Stops the run.</param>
    public TypstOutput RenderTypst(CameoConfig model, string? locale = null, long maxSteps = 20_000_000, CancellationToken cancellation = default)
    {
        if (typst == null) throw new InvalidOperationException("Not a #!cameo-typst template");
        if (!validated.TryGetValue(model, out _)) validated.GetValue(model, ValidateSnapshot);
        var text = new StringBuilder();
        var map = new List<TypstSegment>();
        var issues = new List<ConfigIssue>();
        int padding = 0;
        void Issue(TemplateToken site, string message)
        {
            var issue = new ConfigIssue("CTPL002", "", message, site.File, site.Line, site.Column);
            if (issues.Count < 200 && !issues.Contains(issue)) issues.Add(issue);
        }
        locale ??= System.Text.Json.Nodes.JsonNode.Parse(model.Json) is System.Text.Json.Nodes.JsonObject root &&
            root["locale"] is System.Text.Json.Nodes.JsonValue named && named.TryGetValue(out string? own) ? own : "en-US";
        string plural = PluralLocale(locale);
        using var engine = Engine(model.Json, static (_, _) => { }, maxSteps, plural, numbers: false);
        var state = engine.State;
        TypstLibrary.Open(state, () => locale);
        void Append(string s)
        {
            if (padding > 0) s = Regex.Replace(s, @"\n(?=[^\r\n])", "\n" + new string(' ', padding));
            if (text.Length + s.Length > 33_554_432) throw new LuaException("the generated document exceeds 32 Mi characters");
            text.Append(s);
        }
        state.Register(state.Globals, "__ctOut", (ref CallContext call) =>
        {
            var site = sites[(int)call.CheckInt(0)];
            if (site.Kind is "push" or "pop") { padding += (site.Kind == "push" ? 1 : -1) * TemplateSyntax.Indented(site).Width; return 0; }
            map.Add(new(text.Length, site));
            Append(site.Text);
            return 0;
        });
        state.Register(state.Globals, "__ctTypst", (ref CallContext call) =>
        {
            int id = (int)call.CheckInt(0);
            var (slot, unit, trusted) = typst[id];
            map.Add(new(text.Length, sites[id]));
            if (trusted)
            {
                if (call[1].IsString) Append(LuaText.Decode(call[1].AsString)); else Issue(sites[id], "The format :typst needs a string of Typst source");
            }
            else if (TypstLibrary.Write(text, call[1], slot, unit) is { } bad) { Issue(sites[id], bad); if (slot == TypstSlot.Code) text.Append("none"); }
            return 0;
        });
        using var registration = cancellation.Register(engine.Runtime.Cancel);
        try
        {
            lock (gate)
            {
                cancellation.ThrowIfCancellationRequested();
                engine.Runtime.RunWatched(code, []);
            }
        }
        catch (Exception ex) when (ex is LuaAbortException or LuaException or LuaExitException)
        {
            cancellation.ThrowIfCancellationRequested();
            // The VM puts "chunk:line:" in front, and each generated line belongs to one token.
            string message = ex.Message;
            var site = sites[0];
            if (Regex.Match(message, @"\A(.*?):(\d+): ", RegexOptions.Singleline) is { Success: true } m &&
                int.TryParse(m.Groups[2].Value, out int row) && row >= 1 && row <= sites.Length)
            {
                site = sites[row - 1];
                message = message[m.Length..];
            }
            if (ex is LuaAbortException) message = $"The template needs more than {maxSteps} steps. Look for an endless loop";
            Issue(site, Friendly(message));
        }
        return new(text.ToString(), map, issues);
    }

    private static string PluralLocale(string locale) => locale.Split('-', '_')[0] switch
    {
        "de" => "de-DE", "fr" => "fr-FR", "es" => "es-ES", "it" => "it-IT", "pl" => "pl-PL", "ru" => "ru-RU", "ja" => "ja-JP", "ar" => "ar-EG", _ => "en-US"
    };

    // Generated names mean nothing to the author.
    private static string Friendly(string message)
    {
        message = Regex.Replace(message, @"(of type |record )?__ctRecord\d+", m => m.Groups[1].Success ? "of the data" : "record");
        message = Regex.Replace(message, @"^in local declaration: __ct\w+: |__ct\w+: ", "");
        return message;
    }

    private sealed partial class Generator
    {
        internal readonly List<ConfigIssue> Issues = [];
        internal readonly Dictionary<int, TypstSite> Typst = [];
        private readonly StringBuilder skeleton = new();
        private readonly List<TypstSegment> skeletonMap = [];
        private TypstScanner? scanner;
        private int silent;

        internal bool TypstMode { get => scanner != null; init => scanner = value ? new() : null; }

        internal TypstOutput SkeletonText => new(skeleton.ToString(), skeletonMap, []);

        // One faulty tag must not hide the others.
        private void Guarded(TemplateToken tag, Action emit)
        {
            if (scanner == null) { emit(); return; }
            var before = scanner.Clone();
            try { emit(); }
            catch (ConfigException ex)
            {
                Issues.AddRange(ex.Issues);
                scanner = before;
                if (tag.Kind == "let" && tag.Text.IndexOf('=') is > 0 and var eq && Regex.IsMatch(tag.Text[..eq].Trim(), @"\A[A-Za-z_]\w*\z"))
                    Line($"let {tag.Text[..eq].Trim()}: any = nil", tag);
                if (tag.Kind == "print") scanner.Hole();
            }
        }

        private void Static(TemplateToken tag)
        {
            if (scanner == null) return;
            scanner.Feed(tag.Text);
            Sketch(tag, tag.Text);
        }

        private void Sketch(TemplateToken tag, string text)
        {
            if (silent > 0) return;
            skeletonMap.Add(new(skeleton.Length, tag));
            skeleton.Append(text);
        }

        // Every path through a block must end where it began, or the text after it would mean two things.
        private void Balanced(TemplateToken tag, TypstScanner before, string what)
        {
            if (scanner!.Same(before)) return;
            string start = before.Place, end = scanner.Place;
            scanner = before.Clone();
            Issues.Add(new("CTPL003", "", $"{what} starts {start} and ends {end}. " +
                (end.Contains("statement") ? "End the # statement with ; or a new line" : "Open and close brackets, strings and $ in the same block"), tag.File, tag.Line, tag.Column));
        }

        private void DisplayTypst(TemplateToken site, char next)
        {
            var (body, format) = SplitDisplay(site.Text);
            bool trusted = false;
            if (format.Length == 0 && site.Text.EndsWith(":typst", StringComparison.Ordinal)) { trusted = true; body = site.Text[..^6].TrimEnd(); }
            var slot = scanner!.Hole();
            string? wrong = slot switch
            {
                TypstSlot.Raw => "Raw text between backticks cannot take a value. Write #raw({{" + body + "}}) instead",
                TypstSlot.Label => "A <label> cannot take a value. Write #label({{" + body + "}}) instead",
                TypstSlot.Reference => "A reference cannot take a value. Write #ref(label({{" + body + "}})) instead, or \\@ for an @ sign",
                TypstSlot.Url => "A web address in running text cannot take a value. Write #link(\"https://…\") and put the value inside the string",
                TypstSlot.Escape => "A value cannot follow a backslash. Write \\\\ for a backslash",
                TypstSlot.Word => "A value cannot be joined to a name or number. Put a space or an operator before {{" + body + "}}",
                _ => null
            };
            if (wrong != null && !trusted) throw site.Error(wrong);
            bool unit = slot == TypstSlot.Code && (char.IsLetterOrDigit(next) || next is '%' or '_');
            string value = Expression(body, site);
            if (format.Length > 0)
                value = format switch
                {
                    "url" or "csv" or "jsonstr" => throw site.Error($"The format :{format} is not for Typst. Leave it out: values are escaped for the place they stand in"),
                    ['n', var digit and >= '0' and <= '9'] => $"fmt.number({value}, {digit})",
                    "jsstr" or "cssstr" => throw site.Error($"The format :{format} is not for Typst. Leave it out"),
                    _ => $"string.formatNumber(\"{format}\", {value})"
                };
            Typst[Map.Count] = new(slot, unit, trusted);
            Line($"__ctTypst({Map.Count}, {value})", site with { Kind = "print" });
            Sketch(site, trusted ? "" : slot switch
            {
                TypstSlot.Markup => "#\"x\";", TypstSlot.Code => unit ? "1" : "\"x\"", TypstSlot.String => "x", TypstSlot.Math => "#(1);", _ => ""
            });
        }
    }
}
