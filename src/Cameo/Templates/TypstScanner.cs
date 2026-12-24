namespace Cameo.Templates;

/// <summary>Where in Typst source an inserted value lands. Each place needs its own encoding.</summary>
public enum TypstSlot
{
    /// <summary>Running text.</summary>
    Markup,
    /// <summary>A code expression, for instance an argument.</summary>
    Code,
    /// <summary>Inside a quoted string.</summary>
    String,
    /// <summary>Inside an equation.</summary>
    Math,
    /// <summary>Inside a comment, where nothing is inserted.</summary>
    Comment,
    /// <summary>Inside raw text between backticks.</summary>
    Raw,
    /// <summary>Inside a <c>&lt;label&gt;</c>.</summary>
    Label,
    /// <summary>Inside an <c>@reference</c>.</summary>
    Reference,
    /// <summary>Inside a bare web address.</summary>
    Url,
    /// <summary>Directly after a backslash.</summary>
    Escape,
    /// <summary>Directly after an identifier or number in code.</summary>
    Word
}

/// <summary>Follows the static parts of Typst source and tells in which syntax the next inserted value stands.
/// Values never pass through the scanner, so data cannot change the result.</summary>
public sealed class TypstScanner
{
    private enum K : byte { Markup, Math, Paren, Brace, Statement, Header, Else, Atom, String, Raw, Line, Block, Url }

    // N counts nested brackets, comment depth or backticks. Sub is a state of the frame's own.
    private record struct Frame(K Kind, int N = 0, int Sub = 0);

    private readonly List<Frame> stack = [];
    private TypstSlot? tail;

    /// <summary>Starts in running text.</summary>
    public TypstScanner() => stack.Add(new(K.Markup));

    private TypstScanner(TypstScanner other) { stack.AddRange(other.stack); tail = other.tail; }

    /// <summary>An independent copy of the state.</summary>
    public TypstScanner Clone() => new(this);

    private Frame Top { get => stack[^1]; set => stack[^1] = value; }

    private static bool Word(char c) => char.IsLetterOrDigit(c) || c is '_' or '-';
    private static bool Start(char c) => char.IsLetter(c) || c == '_';

    /// <summary>Whether both scanners stand in the same syntax, so that either path can continue with the same text.</summary>
    public bool Same(TypstScanner other)
    {
        var a = Clone(); var b = other.Clone();
        a.Settle(); b.Settle();
        return a.stack.SequenceEqual(b.stack);
    }

    /// <summary>The current place in words, for messages.</summary>
    public string Place
    {
        get
        {
            var at = Clone(); at.Settle();
            return at.Top.Kind switch
            {
                K.Markup => at.stack.Count == 1 && at.Top.N == 0 ? "in running text" : "inside [ ]",
                K.Math => "inside $ $", K.Paren => "inside ( )", K.Brace => "inside { }",
                K.Statement => "inside a # statement", K.Header or K.Else or K.Atom => "inside a # expression",
                K.String => "inside a string", K.Raw => "inside raw text", K.Url => "inside a web address", _ => "inside a comment"
            };
        }
    }

    // An embedded expression that is complete ends where a value or a branch follows.
    private void Settle()
    {
        while (Top.Kind == K.Else || Top is { Kind: K.Atom, Sub: 1 }) stack.RemoveAt(stack.Count - 1);
    }

    /// <summary>The place of a value inserted now. The scanner continues as if a complete value stood there.</summary>
    public TypstSlot Hole()
    {
        Settle();
        var slot = tail ?? Top.Kind switch
        {
            K.Markup => TypstSlot.Markup, K.Math => TypstSlot.Math, K.String => TypstSlot.String,
            K.Raw => TypstSlot.Raw, K.Line or K.Block => TypstSlot.Comment, K.Url => TypstSlot.Url, _ => TypstSlot.Code
        };
        tail = null;
        if (Top.Kind == K.Atom) Top = Top with { Sub = 1 };
        return slot;
    }

    // Leave the top frame and tell the one below that a complete value has ended.
    private void Close()
    {
        var closed = Top.Kind;
        stack.RemoveAt(stack.Count - 1);
        if (Top.Kind == K.Atom) Top = Top with { Sub = 1 };
        else if (Top.Kind == K.Header && closed is (K.Markup or K.Brace))
        {
            if (Top.Sub == 1) Top = new(K.Else); else stack.RemoveAt(stack.Count - 1);
        }
    }

    /// <summary>Reads static text.</summary>
    public void Feed(string s)
    {
        tail = null;
        int i = 0;
        char At(int k) => k < s.Length ? s[k] : '\0';
        bool Opens(string t) => string.CompareOrdinal(s, i, t, 0, t.Length) == 0;
        while (i < s.Length)
        {
            char c = s[i];
            var top = Top;
            switch (top.Kind)
            {
                case K.String:
                    if (c == '\\') { i++; if (i == s.Length) tail = TypstSlot.Escape; else i++; }
                    else { i++; if (c == '"') Close(); }
                    continue;
                case K.Raw:
                {
                    if (c != '`') { i++; continue; }
                    int run = 1;
                    while (At(i + run) == '`') run++;
                    i += run;
                    if (run >= top.N) Close();
                    continue;
                }
                case K.Line:
                    if (c == '\n') stack.RemoveAt(stack.Count - 1); else i++;
                    continue;
                case K.Block:
                    if (Opens("*/")) { i += 2; if (top.N == 1) stack.RemoveAt(stack.Count - 1); else Top = top with { N = top.N - 1 }; }
                    else if (Opens("/*")) { i += 2; Top = top with { N = top.N + 1 }; }
                    else i++;
                    continue;
                case K.Url:
                    if (c is '(' or '[') { Top = top with { N = top.N + 1 }; i++; }
                    else if (c is (')' or ']') && top.N > 0) { Top = top with { N = top.N - 1 }; i++; }
                    else if (char.IsAsciiLetterOrDigit(c) || "!#$%&*+,-./:;=?@_~'".Contains(c)) i++;
                    else stack.RemoveAt(stack.Count - 1);
                    continue;
                case K.Else:
                    if (char.IsWhiteSpace(c)) i++;
                    else if (Opens("else") && !Word(At(i + 4))) { i += 4; Top = new(K.Header); }
                    else stack.RemoveAt(stack.Count - 1);
                    continue;
                case K.Atom:
                    Atom(top);
                    continue;
            }

            // Comments, strings and raw text read the same in markup, equations and code, apart from quotes in markup.
            if (c == '/' && At(i + 1) == '/') { stack.Add(new(K.Line)); i += 2; continue; }
            if (c == '/' && At(i + 1) == '*') { stack.Add(new(K.Block, 1)); i += 2; continue; }
            if (c == '"' && top.Kind != K.Markup) { stack.Add(new(K.String)); i++; continue; }
            if (c == '`' && top.Kind != K.Math) { Backticks(); continue; }
            if (c == '<' && top.Kind != K.Math && Start(At(i + 1)))
            {
                int end = i + 1;
                while (end < s.Length && (Word(s[end]) || s[end] is ':' or '.')) end++;
                if (end == s.Length) tail = TypstSlot.Label;
                i = At(end) == '>' || end == s.Length ? Math.Min(end + 1, s.Length) : i + 1;
                continue;
            }
            if (top.Kind is K.Markup or K.Math)
            {
                if (c == '\\')
                {
                    i++;
                    if (i == s.Length) tail = TypstSlot.Escape; else i++;
                }
                else if (c == '#') { stack.Add(new(K.Atom)); i++; }
                else if (c == '$') { i++; if (top.Kind == K.Math) Close(); else stack.Add(new(K.Math)); }
                else if (top.Kind == K.Math) i++;
                else if (c == '@')
                {
                    i++;
                    while (i < s.Length && (Word(s[i]) || s[i] is ':' or '.')) i++;
                    if (i == s.Length) tail = TypstSlot.Reference;
                }
                else if (Opens("http://") || Opens("https://")) { stack.Add(new(K.Url)); i += 7; }
                else if (c == '[') { Top = top with { N = top.N + 1 }; i++; }
                else if (c == ']')
                {
                    i++;
                    if (top.N > 0) Top = top with { N = top.N - 1 };
                    else if (stack.Count > 1) Close();
                }
                else i++;
                continue;
            }

            bool line = top.Kind is K.Statement or K.Header;
            if (line && c is ('\n' or ')' or '}' or ']')) { stack.RemoveAt(stack.Count - 1); continue; }
            if (c == '(') { stack.Add(new(K.Paren)); i++; }
            else if (c == '{') { stack.Add(new(K.Brace)); i++; }
            else if (c == '[') { stack.Add(new(K.Markup)); i++; }
            else if (c == '$') { stack.Add(new(K.Math)); i++; }
            else if (c == ')' && top.Kind == K.Paren || c == '}' && top.Kind == K.Brace) { i++; Close(); }
            else if (c == ';' && line) { i++; stack.RemoveAt(stack.Count - 1); }
            else if (Start(c) || char.IsAsciiDigit(c))
            {
                int from = i;
                while (i < s.Length && (Word(s[i]) || s[i] == '.' && char.IsAsciiDigit(c) && char.IsAsciiDigit(At(i + 1)))) i++;
                if (i == s.Length) tail = TypstSlot.Word;
                else if (top is { Kind: K.Header, N: 0 } && s.AsSpan(from, i - from) is "if") Top = top with { Sub = 1 };
                if (top.Kind == K.Header && Top.Kind == K.Header) Top = Top with { N = 1 };
            }
            else i++;
        }

        void Backticks()
        {
            int run = 1;
            while (At(i + run) == '`') run++;
            i += run;
            if (run == 2) { if (Top.Kind == K.Atom) Top = Top with { Sub = 1 }; }
            else stack.Add(new(K.Raw, run));
        }

        // After '#': one value with its calls and fields, or a statement that runs to the end of the line.
        void Atom(Frame top)
        {
            char c = s[i];
            if (top.Sub == 1)
            {
                if (c == '(') { stack.Add(new(K.Paren)); i++; }
                else if (c == '[') { stack.Add(new(K.Markup)); i++; }
                else if (c == '.' && Start(At(i + 1)))
                {
                    i++;
                    while (i < s.Length && Word(s[i])) i++;
                    if (i == s.Length) tail = TypstSlot.Word;
                }
                else { if (c == ';') i++; stack.RemoveAt(stack.Count - 1); }
                return;
            }
            if (top.Sub == 2 && char.IsWhiteSpace(c)) { i++; return; }
            if (Start(c))
            {
                int from = i;
                while (i < s.Length && Word(s[i])) i++;
                switch (s[from..i])
                {
                    case "let" or "set" or "show" or "import" or "include" or "return" or "break" or "continue": Top = new(K.Statement); break;
                    case "if": Top = new(K.Header, 1, 1); break;
                    case "for" or "while": Top = new(K.Header, 1); break;
                    case "context": Top = top with { Sub = 2 }; break;
                    default: Top = top with { Sub = 1 }; if (i == s.Length) tail = TypstSlot.Word; break;
                }
            }
            else if (char.IsAsciiDigit(c))
            {
                while (i < s.Length && (Word(s[i]) || s[i] == '%' || s[i] == '.' && char.IsAsciiDigit(At(i + 1)))) i++;
                Top = top with { Sub = 1 };
                if (i == s.Length) tail = TypstSlot.Word;
            }
            else if (c == '"') { stack.Add(new(K.String)); i++; }
            else if (c == '(') { stack.Add(new(K.Paren)); i++; }
            else if (c == '{') { stack.Add(new(K.Brace)); i++; }
            else if (c == '[') { stack.Add(new(K.Markup)); i++; }
            else if (c == '$') { stack.Add(new(K.Math)); i++; }
            else if (c == '`') Backticks();
            else stack.RemoveAt(stack.Count - 1);
        }
    }
}
