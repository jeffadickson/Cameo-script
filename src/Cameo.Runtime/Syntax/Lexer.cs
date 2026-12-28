using System.Text;

namespace Cameo.Runtime.Syntax;

public enum TokenKind { Name, Keyword, Number, Quantity, String, Op, Eof, MacroQuote, Interp, Regex }

public sealed class Token
{
    public TokenKind Kind;
    /// <summary>Identifier/keyword/operator text, raw numeral text, or the decoded string value.</summary>
    public string Text = "";
    /// <summary>For Regex tokens: trailing flag letters (e.g. "im").</summary>
    public string? Flags;
    public int Line, Col;
    /// <summary>Source offsets [Pos, End).</summary>
    public int Pos, End;
    /// <summary>For MacroQuote tokens: true for a triple-backtick (statements) quote.</summary>
    public bool Triple;
    /// <summary>For Interp tokens: the literal pieces (decoded) and the source of each {expression}.</summary>
    public List<(bool IsExpr, string Text)>? Parts;
    /// <summary>For Interp tokens: where each hole's expression starts, in the order of the holes.</summary>
    public List<(int Line, int Col)>? Holes;
    public override string ToString() => Kind == TokenKind.Eof ? "<eof>" : Kind == TokenKind.String ? "\"" + Text + "\"" : Kind == TokenKind.Regex ? "/" + Text + "/" + (Flags ?? "") : Text;
}

public sealed record Diagnostic(string File, int Line, int Col, string Message, bool IsWarning = false)
{
    public override string ToString() => $"{File}:{Line}:{Col}: {(IsWarning ? "warning: " : "")}{Message}";
}

public sealed class CameoSyntaxException : Exception
{
    public Diagnostic Diagnostic { get; }
    public CameoSyntaxException(Diagnostic d) : base(d.ToString()) { Diagnostic = d; }
}

/// <summary>Tokenizer for Teal (Lua 5.4 lexical grammar plus '?').</summary>
public sealed class Lexer
{
    private static readonly HashSet<string> Keywords = new()
    {
        "and", "break", "do", "else", "elseif", "end", "false", "for", "function", "goto", "if", "in",
        "local", "nil", "not", "or", "repeat", "return", "then", "true", "until", "while",
    };

    private readonly string _src;
    private readonly string _file;
    private readonly bool _cameo;
    private readonly List<SourceComment>? _comments;
    private int _pos;
    private int _line = 1;
    private int _lineStart;
    private Token? _prev;

    public Lexer(string source, string fileName, bool cameo = false) : this(source, fileName, cameo, null) { }

    private Lexer(string source, string fileName, bool cameo, List<SourceComment>? comments)
    {
        _src = source;
        _file = fileName;
        _cameo = cameo;
        _comments = comments;
        // skip shebang
        if (_src.StartsWith("#!"))
            while (_pos < _src.Length && _src[_pos] != '\n') _pos++;
    }

    public static List<Token> Tokenize(string source, string fileName, bool cameo = false)
    {
        var lx = new Lexer(source, fileName, cameo, null);
        // Bound the initial estimate for large comments and string literals.
        var list = new List<Token>(Math.Min(source.Length / 3, 1024));
        while (true)
        {
            Token t = lx.Next();
            list.Add(t);
            if (t.Kind == TokenKind.Eof) return list;
        }
    }

    public static List<Token> Tokenize(string source, string fileName, bool cameo, out List<SourceComment> comments)
    {
        comments = new List<SourceComment>();
        var lx = new Lexer(source, fileName, cameo, comments);
        // Bound the initial estimate for large comments and string literals.
        var list = new List<Token>(Math.Min(source.Length / 3, 1024));
        while (true)
        {
            Token t = lx.Next();
            list.Add(t);
            if (t.Kind == TokenKind.Eof) return list;
        }
    }

    private CameoSyntaxException Error(string msg, int line, int col) => new(new Diagnostic(_file, line, col, msg));
    private CameoSyntaxException Error(string msg) => Error(msg, _line, _pos - _lineStart + 1);

    private char Cur => _pos < _src.Length ? _src[_pos] : '\0';
    private char Peek(int n = 1) => _pos + n < _src.Length ? _src[_pos + n] : '\0';

    private void NewLine()
    {
        // _pos is at '\n' or '\r'
        char c = _src[_pos++];
        if (_pos < _src.Length && (_src[_pos] == '\n' || _src[_pos] == '\r') && _src[_pos] != c) _pos++;
        _line++;
        _lineStart = _pos;
    }

    public Token Next()
    {
        SkipTrivia();
        var t = new Token { Line = _line, Col = _pos - _lineStart + 1, Pos = _pos };
        if (_pos >= _src.Length)
        {
            t.Kind = TokenKind.Eof;
            t.End = _pos;
            return t;
        }
        char c = Cur;
        if (char.IsAsciiLetter(c) || c == '_')
        {
            int s = _pos;
            while (char.IsAsciiLetterOrDigit(Cur) || Cur == '_') _pos++;
            var word = _src.AsSpan(s, _pos - s);
            bool keyword = Keywords.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(word, out var known);
            t.Text = known ?? word.ToString();
            t.Kind = keyword ? TokenKind.Keyword : TokenKind.Name;
        }
        else if (char.IsAsciiDigit(c) || (c == '.' && char.IsAsciiDigit(Peek())))
        {
            t.Text = ReadNumber(out bool isQuantity);
            // `1_000_000` is a million: the separators are for the eye, and only the source keeps them.
            if (_cameo && t.Text.Contains('_')) t.Text = t.Text.Replace("_", "");
            t.Kind = isQuantity ? TokenKind.Quantity : TokenKind.Number;
        }
        else if (_cameo && c == '-' && Peek() == '-')
        {
            throw Error("use '//' for line comments (or '/* ... */' for block comments) in Cameo; write '-(-x)' for double negation", t.Line, t.Col);
        }
        else if (_cameo && c == '$' && Peek() == '$' && DollarRun() is var dollars && Peek(dollars) is '"' or '\'')
        {
            // $$"...{{expr}}...": as many braces open a hole as there are dollar signs, and fewer are literal text
            _pos += dollars;
            t.Kind = TokenKind.Interp;
            t.Parts = AtTripleQuote() ? ReadInterpolatedTripleQuote(t, dollars) : ReadInterpolated(t, dollars);
        }
        else if (_cameo && c == '$' && Peek() == '"' && Peek(2) == '"' && Peek(3) == '"')
        {
            // $""" ... {expr} ... """: interpolated raw multi-line string in Cameo
            _pos++;
            t.Kind = TokenKind.Interp;
            t.Parts = ReadInterpolatedTripleQuote(t);
        }
        else if (_cameo && c == '"' && Peek() == '"' && Peek(2) == '"')
        {
            // """ ... """: raw multi-line string in Cameo (frees [[...]] for nested list literals)
            t.Kind = TokenKind.String;
            t.Text = ReadTripleQuotedString();
        }
        else if (c == '"' || c == '\'')
        {
            t.Kind = TokenKind.String;
            t.Text = ReadString(c);
        }
        else if (!_cameo && c == '$' && Peek() == '[' && LongBracketLevelAt(_pos + 1) >= 0)
        {
            // $[[ ... {expr} ... ]]: an interpolated long string (may span lines, no escapes)
            _pos++;
            t.Kind = TokenKind.Interp;
            t.Parts = ReadInterpolatedLong(t, LongBracketLevel());
        }
        else if (c == '$' && (Peek() == '"' || Peek() == '\''))
        {
            // interpolated string $"...{expr}..." (an extension): the parser takes it apart
            _pos++;
            t.Kind = TokenKind.Interp;
            t.Parts = ReadInterpolated(t);
        }
        else if (!_cameo && c == '[' && (Peek() == '[' || Peek() == '='))
        {
            int level = LongBracketLevel();
            if (level >= 0)
            {
                t.Kind = TokenKind.String;
                t.Text = ReadLongString(level, "string");
            }
            else
            {
                t.Kind = TokenKind.Op;
                t.Text = "[";
                _pos++;
            }
        }
        else if (c == '`')
        {
            // macro quote: `expr` or ```statements```; the content is parsed separately
            t.Kind = TokenKind.MacroQuote;
            t.Triple = Peek() == '`' && Peek(2) == '`';
            string delim = t.Triple ? "```" : "`";
            int start = _pos + delim.Length;
            int end = _src.IndexOf(delim, start, StringComparison.Ordinal);
            if (end < 0) throw Error("unfinished macro quote", t.Line, t.Col);
            t.Text = _src.Substring(start, end - start);
            for (int q = start; q < end; q++)
            {
                if (_src[q] == '\n') { _line++; _lineStart = q + 1; }
            }
            _pos = end + delim.Length;
        }
        else if (_cameo && c == '/' && Peek() is not ('/' or '*' or '=') && CanStartRegexLiteral())
        {
            t.Kind = TokenKind.Regex;
            t.Text = ReadRegex(t, out string flags);
            t.Flags = flags;
        }
        else
        {
            t.Kind = TokenKind.Op;
            t.Text = ReadOp();
        }
        t.End = _pos;
        _prev = t;
        return t;
    }

    private bool CanStartRegexLiteral()
    {
        if (_prev == null) return true;
        return _prev.Kind switch
        {
            TokenKind.Number or TokenKind.Quantity or TokenKind.String or TokenKind.Interp or TokenKind.Regex or TokenKind.Name => false,
            TokenKind.Keyword => _prev.Text is not ("true" or "false" or "nil" or "end"),
            TokenKind.Op => _prev.Text is not (")" or "]" or "}" or "..."),
            _ => true,
        };
    }

    private string ReadRegex(Token start, out string flags)
    {
        _pos++; // consume opening '/'
        var sb = new StringBuilder();
        bool inClass = false;
        bool closed = false;
        while (_pos < _src.Length)
        {
            char ch = _src[_pos++];
            if (ch == '\n' || ch == '\r')
                throw Error("unterminated regex literal", start.Line, start.Col);
            if (ch == '\\')
            {
                if (_pos >= _src.Length || _src[_pos] == '\n' || _src[_pos] == '\r')
                    throw Error("unterminated regex literal", start.Line, start.Col);
                char next = _src[_pos++];
                if (next == '/') sb.Append('/');
                else { sb.Append('\\'); sb.Append(next); }
                continue;
            }
            if (ch == '[' && !inClass) { inClass = true; sb.Append(ch); continue; }
            if (ch == ']' && inClass) { inClass = false; sb.Append(ch); continue; }
            if (ch == '/' && !inClass) { closed = true; break; }
            sb.Append(ch);
        }
        if (!closed) throw Error("unterminated regex literal", start.Line, start.Col);
        var fl = new StringBuilder();
        while (_pos < _src.Length && char.IsAsciiLetter(_src[_pos]))
            fl.Append(_src[_pos++]);
        flags = fl.ToString();
        return sb.ToString();
    }

    private void SkipTrivia()
    {
        while (_pos < _src.Length)
        {
            char c = _src[_pos];
            if (c == '\n' || c == '\r') NewLine();
            else if (c == ' ' || c == '\t' || c == '\f' || c == '\v') _pos++;
            else if (_cameo && c == '/' && Peek() == '/')
            {
                int startLine = _line, startCol = _pos - _lineStart + 1;
                _pos += 2;
                int bodyStart = _pos;
                while (_pos < _src.Length && _src[_pos] != '\n' && _src[_pos] != '\r') _pos++;
                _comments?.Add(new SourceComment(_src.Substring(bodyStart, _pos - bodyStart), startLine, startCol, IsBlock: false));
            }
            else if (_cameo && c == '/' && Peek() == '*')
            {
                int startLine = _line, startCol = _pos - _lineStart + 1;
                _pos += 2;
                int bodyStart = _pos;
                int bodyEnd = _pos;
                int depth = 1;
                while (_pos < _src.Length && depth > 0)
                {
                    char ch = _src[_pos];
                    if (ch == '\n' || ch == '\r') { NewLine(); continue; }
                    if (ch == '/' && Peek() == '*') { _pos += 2; depth++; continue; }
                    if (ch == '*' && Peek() == '/') { bodyEnd = _pos; _pos += 2; depth--; continue; }
                    _pos++;
                }
                if (depth > 0) throw Error("unfinished block comment", startLine, startCol);
                _comments?.Add(new SourceComment(_src.Substring(bodyStart, Math.Max(0, bodyEnd - bodyStart)), startLine, startCol, IsBlock: true));
            }
            else if (!_cameo && c == '-' && Peek() == '-')
            {
                int startLine = _line, startCol = _pos - _lineStart + 1;
                _pos += 2;
                if (Cur == '[')
                {
                    int level = LongBracketLevel();
                    if (level >= 0)
                    {
                        string text = ReadLongString(level, "comment");
                        _comments?.Add(new SourceComment(text, startLine, startCol, IsBlock: true));
                        continue;
                    }
                }
                int bodyStart = _pos;
                while (_pos < _src.Length && _src[_pos] != '\n' && _src[_pos] != '\r') _pos++;
                _comments?.Add(new SourceComment(_src.Substring(bodyStart, _pos - bodyStart), startLine, startCol, IsBlock: false));
            }
            else break;
        }
    }

    private string ReadTripleQuotedString()
    {
        int startLine = _line, startCol = _pos - _lineStart + 1;
        _pos += 3; // consume opening """
        if (Cur == '\r' || Cur == '\n') NewLine();
        var sb = new StringBuilder();
        while (true)
        {
            if (_pos >= _src.Length) throw Error("unfinished multi-line string", startLine, startCol);
            if (_src[_pos] == '"' && Peek() == '"' && Peek(2) == '"')
            {
                _pos += 3;
                return sb.ToString();
            }
            char c = _src[_pos];
            if (c == '\n' || c == '\r')
            {
                NewLine();
                sb.Append('\n');
            }
            else
            {
                sb.Append(c);
                _pos++;
            }
        }
    }

    // At '[': returns the level of a long bracket opening ("[[" = 0, "[=[" = 1, ...) or -1.
    private int LongBracketLevel() => LongBracketLevelAt(_pos);

    private int LongBracketLevelAt(int at)
    {
        if (at >= _src.Length || _src[at] != '[') return -1;
        int p = at + 1;
        int level = 0;
        while (p < _src.Length && _src[p] == '=') { p++; level++; }
        return p < _src.Length && _src[p] == '[' ? level : -1;
    }

    private string ReadLongString(int level, string what)
    {
        int startLine = _line, startCol = _pos - _lineStart + 1;
        _pos += level + 2;
        // first newline is skipped
        if (Cur == '\r' || Cur == '\n') NewLine();
        var sb = new StringBuilder();
        while (true)
        {
            if (_pos >= _src.Length) throw Error($"unfinished long {what}", startLine, startCol);
            char c = _src[_pos];
            if (c == ']')
            {
                int p = _pos + 1, l = 0;
                while (p < _src.Length && _src[p] == '=') { p++; l++; }
                if (l == level && p < _src.Length && _src[p] == ']')
                {
                    _pos = p + 1;
                    return sb.ToString();
                }
                sb.Append(c);
                _pos++;
            }
            else if (c == '\n' || c == '\r')
            {
                NewLine();
                sb.Append('\n');
            }
            else
            {
                sb.Append(c);
                _pos++;
            }
        }
    }

    private static bool IsQuantityUnitStart(char c) =>
        char.IsAsciiLetter(c) || c is 'Ω' or 'µ' or '°';

    private static bool IsQuantityUnitPart(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is 'Ω' or 'µ' or '°';

    private string ReadNumber(out bool isQuantity)
    {
        isQuantity = false;
        int s = _pos;
        bool isHex = Cur == '0' && (Peek() == 'x' || Peek() == 'X');
        if (isHex)
        {
            _pos += 2;
            while (true)
            {
                char c = Cur;
                if (char.IsAsciiHexDigit(c) || (c == '.' && (!_cameo || Peek() != '.')) || (AtSeparator() && char.IsAsciiHexDigit(_src[_pos - 1]) && char.IsAsciiHexDigit(Peek()))) _pos++;
                else if ((c == 'p' || c == 'P'))
                {
                    _pos++;
                    if (Cur == '+' || Cur == '-') _pos++;
                }
                else break;
            }
        }
        else
        {
            while (true)
            {
                char c = Cur;
                if (char.IsAsciiDigit(c) || (c == '.' && (!_cameo || Peek() != '.')) || (AtSeparator() && char.IsAsciiDigit(_src[_pos - 1]) && char.IsAsciiDigit(Peek()))) _pos++;
                else if (c == 'e' || c == 'E')
                {
                    char next = Peek();
                    if (char.IsAsciiDigit(next) || ((next == '+' || next == '-') && char.IsAsciiDigit(Peek(2))))
                    {
                        _pos++;
                        if (Cur == '+' || Cur == '-') _pos++;
                    }
                    else if (!_cameo || next == '+' || next == '-')
                    {
                        _pos++;
                        if (Cur == '+' || Cur == '-') _pos++;
                    }
                    else break;
                }
                else break;
            }
        }

        if (_cameo && !isHex && IsQuantityUnitStart(Cur))
        {
            while (IsQuantityUnitPart(Cur)) _pos++;
            if (Cur == '_')
            {
                while (char.IsAsciiLetterOrDigit(Cur) || Cur == '_') _pos++;
                throw Error("malformed number near '" + _src.Substring(s, _pos - s) + "'");
            }
            isQuantity = true;
            return _src.Substring(s, _pos - s);
        }

        if (char.IsAsciiLetter(Cur) || Cur == '_')
        {
            while (char.IsAsciiLetterOrDigit(Cur) || Cur == '_') _pos++;
            throw Error("malformed number near '" + _src.Substring(s, _pos - s) + "'");
        }
        return _src.Substring(s, _pos - s);
    }

    /// <summary>An underscore that may stand in a number: only in Cameo, and only with a digit on each side.</summary>
    private bool AtSeparator() => _cameo && Cur == '_';

    private string ReadString(char quote)
    {
        int startLine = _line, startCol = _pos - _lineStart + 1;
        _pos++;
        var sb = new StringBuilder();
        while (true)
        {
            if (_pos >= _src.Length) throw Error("unfinished string", startLine, startCol);
            char c = _src[_pos];
            if (c == quote) { _pos++; break; }
            if (c == '\n' || c == '\r') throw Error("unfinished string", startLine, startCol);
            if (c != '\\') { sb.Append(c); _pos++; continue; }
            _pos++;
            c = Cur;
            switch (c)
            {
                case 'n': sb.Append('\n'); _pos++; break;
                case 't': sb.Append('\t'); _pos++; break;
                case 'r': sb.Append('\r'); _pos++; break;
                case 'a': sb.Append('\a'); _pos++; break;
                case 'b': sb.Append('\b'); _pos++; break;
                case 'f': sb.Append('\f'); _pos++; break;
                case 'v': sb.Append('\v'); _pos++; break;
                case '\\': sb.Append('\\'); _pos++; break;
                case '"': sb.Append('"'); _pos++; break;
                case '\'': sb.Append('\''); _pos++; break;
                case '\n': case '\r': NewLine(); sb.Append('\n'); break;
                case 'x':
                    {
                        _pos++;
                        int v = 0;
                        for (int i = 0; i < 2; i++)
                        {
                            int h = Vm.LuaNumber.HexVal(Cur);
                            if (h < 0) throw Error("hexadecimal digit expected");
                            v = v * 16 + h;
                            _pos++;
                        }
                        sb.Append((char)v);
                        break;
                    }
                case 'z':
                    _pos++;
                    while (_pos < _src.Length && char.IsWhiteSpace(_src[_pos]))
                    {
                        if (_src[_pos] == '\n' || _src[_pos] == '\r') NewLine(); else _pos++;
                    }
                    break;
                case 'u':
                    {
                        _pos++;
                        if (Cur != '{') throw Error("missing '{' in \\u{xxxx}");
                        _pos++;
                        long v = 0;
                        int digits = 0;
                        while (Vm.LuaNumber.HexVal(Cur) >= 0)
                        {
                            v = v * 16 + Vm.LuaNumber.HexVal(Cur);
                            if (v > 0x7FFFFFFF) throw Error("UTF-8 value too large");
                            _pos++;
                            digits++;
                        }
                        if (digits == 0) throw Error("hexadecimal digit expected");
                        if (Cur != '}') throw Error("missing '}' in \\u{xxxx}");
                        _pos++;
                        Vm.LuaText.AppendUtf8(sb, v); // strings are bytes: emit the UTF-8 encoding
                        break;
                    }
                default:
                    if (char.IsAsciiDigit(c))
                    {
                        int v = 0;
                        for (int i = 0; i < 3 && char.IsAsciiDigit(Cur); i++)
                        {
                            v = v * 10 + (Cur - '0');
                            _pos++;
                        }
                        if (v > 255) throw Error("decimal escape too large");
                        sb.Append((char)v);
                    }
                    else throw Error("invalid escape sequence '\\" + c + "'");
                    break;
            }
        }
        return sb.ToString();
    }

    // Compound assignment (+=, ..=, ...) is an extension to Teal.
    private static readonly string[] CameoOps4 = { ">>>=" };
    private static readonly string[] Ops3 = { "...", "..=", "//=", "<<=", ">>=" };
    private static readonly string[] Ops2 = { "==", "~=", "!=", "|>", "??", "?.", "<=", ">=", "//", "::", "<<", ">>", "..", "+=", "-=", "*=", "/=", "%=", "^=", "&=", "|=" };
    private static readonly string[] CameoOps3 = { "...", "..=", "+/-", "~/=", "**=", "<<=", ">>=", ">>>" };
    private static readonly string[] CameoOps2 = { "==", "!=", "~=", "&&", "||", "|>", "??", "?.", "<=", ">=", "~/", "**", "::", "<<", ">>", "..", "+=", "-=", "*=", "/=", "%=", "^=", "&=", "|=" };
    private const string Ops1 = "+-*/%^#&~|<>=(){}[];:,.?!$@";

    // At the opening quote of $"...". Splits the string into literal pieces and {expression}
    // sources. Inside an expression, quotes and nested braces belong to the expression, so
    // $"{t["key"]}" and $"{f({1, 2})}" work; {{ and }} are literal braces.
    private List<(bool IsExpr, string Text)> ReadInterpolated(Token t, int dollars = 1)
    {
        char quote = Cur;
        _pos++;
        var parts = new List<(bool, string)>();
        var literal = new StringBuilder(); // source text of the current literal piece, escapes included
        void Flush()
        {
            if (literal.Length == 0) return;
            // escapes are decoded exactly as in an ordinary string
            var sub = new Lexer(quote + literal.ToString() + quote, _file) { _line = t.Line };
            parts.Add((false, sub.ReadString(quote)));
            literal.Clear();
        }
        while (true)
        {
            if (_pos >= _src.Length || Cur == '\n' || Cur == '\r') throw Error("unfinished string", t.Line, t.Col);
            char c = Cur;
            if (c == quote) { _pos++; break; }
            if (c == '\\')
            {
                literal.Append(c);
                _pos++;
                if (_pos < _src.Length)
                {
                    if (Cur == '\n' || Cur == '\r') { literal.Append('\n'); NewLine(); }
                    else
                    {
                        // The braces of \u{XXXX} belong to the escape.
                        int length = EscapeLength();
                        literal.Append(_src, _pos, length);
                        _pos += length;
                    }
                }
                continue;
            }
            if (dollars > 1)
            {
                int extra = LiteralBraces(c, dollars);
                if (extra > 0) { literal.Append(c, extra); _pos += extra; continue; }
                Flush();
                parts.Add((true, ReadHole(t, dollars)));
                continue;
            }
            if (c == '}')
            {
                if (Peek() != '}') throw Error("'}' without '{' in an interpolated string (write '}}' for a literal brace)", t.Line, t.Col);
                literal.Append('}');
                _pos += 2;
                continue;
            }
            if (c != '{') { literal.Append(c); _pos++; continue; }
            if (Peek() == '{') { literal.Append('{'); _pos += 2; continue; }
            Flush();
            parts.Add((true, ReadHole(t)));
        }
        Flush();
        return parts;
    }

    /// <summary>The offset just past a <c>$$"..."</c> string that starts at <paramref name="start"/>.</summary>
    public static int SkipDollarString(string source, int start)
    {
        var lexer = new Lexer(source, "", true, null) { _pos = start };
        lexer.SkipNestedInterpolated(new Token(), lexer.DollarRun());
        return lexer._pos;
    }

    // The number of '$' in a row, starting at the cursor.
    private int DollarRun()
    {
        int n = 1;
        while (Peek(n) == '$') n++;
        return n;
    }

    // With two or more dollar signs: how many characters at the cursor are literal text before the
    // next hole. Zero means that a hole starts here. The innermost braces of a long run open it.
    private int LiteralBraces(char c, int dollars)
    {
        if (c != '{') return 1;
        int run = 1;
        while (Peek(run) == '{') run++;
        return run < dollars ? run : run - dollars;
    }

    // At the '{' of a hole: returns the source of its expression and moves past the closing '}'.
    private string ReadHole(Token t, int dollars = 1)
    {
        int start = _pos + dollars;
        (t.Holes ??= []).Add((_line, start - _lineStart + 1));
        SkipHole(t, dollars);
        string source = _src.Substring(start, _pos - dollars - start);
        if (source.Trim().Length == 0) throw Error("empty '{}' in an interpolated string", t.Line, t.Col);
        return source;
    }

    // Quotes and nested braces inside a hole belong to its expression. In Cameo that includes raw
    // triple-quoted strings and interpolated strings with holes of their own, to any depth.
    private void SkipHole(Token t, int dollars = 1)
    {
        _pos += dollars;
        int depth = 1;
        while (true)
        {
            if (_pos >= _src.Length) throw Error("unfinished '{' in an interpolated string (write '{{' for a literal brace)", t.Line, t.Col);
            char e = Cur;
            if (e == '\n' || e == '\r') { NewLine(); continue; }
            if (_cameo && e == '$' && DollarRun() is var nested && Peek(nested) is '"' or '\'')
            {
                SkipNestedInterpolated(t, nested);
                continue;
            }
            if (_cameo && AtTripleQuote())
            {
                _pos += 3;
                while (!AtTripleQuote())
                {
                    if (_pos >= _src.Length) throw UnfinishedNested(t);
                    if (Cur is '\n' or '\r') NewLine(); else _pos++;
                }
                _pos += 3;
                continue;
            }
            if (e == '"' || e == '\'')
            {
                _pos++;
                while (_pos < _src.Length && Cur != e && Cur != '\n' && Cur != '\r')
                {
                    if (Cur == '\\') _pos++;
                    _pos++;
                }
                if (_pos >= _src.Length || Cur != e) throw UnfinishedNested(t);
                _pos++;
                continue;
            }
            _pos++;
            if (e == '{') depth++;
            else if (e == '}' && --depth == 0)
            {
                for (int i = 1; i < dollars; i++, _pos++)
                    if (_pos >= _src.Length || Cur != '}') throw Error($"a hole opened by '{new string('{', dollars)}' must be closed by '{new string('}', dollars)}'", t.Line, t.Col);
                return;
            }
        }
    }

    // After a backslash: how much source the escape takes, up to the '}' of \u{XXXX}.
    private int EscapeLength()
    {
        if (Cur != 'u' || Peek() != '{') return 1;
        int n = 2;
        while (Vm.LuaNumber.HexVal(Peek(n)) >= 0) n++;
        return Peek(n) == '}' ? n + 1 : 1;
    }

    private bool AtTripleQuote() => Cur == '"' && Peek() == '"' && Peek(2) == '"';

    private CameoSyntaxException UnfinishedNested(Token t) => Error("unfinished string in an interpolated expression", t.Line, t.Col);

    // At the '$' of an interpolated string inside a hole. Its contents are validated when the hole is parsed.
    private void SkipNestedInterpolated(Token t, int dollars)
    {
        _pos += dollars;
        char quote = Cur;
        bool triple = AtTripleQuote();
        _pos += triple ? 3 : 1;
        while (true)
        {
            if (_pos >= _src.Length) throw UnfinishedNested(t);
            char c = Cur;
            if (triple ? AtTripleQuote() : c == quote) { _pos += triple ? 3 : 1; return; }
            if (c == '{' && dollars > 1)
            {
                int literal = LiteralBraces(c, dollars);
                if (literal > 0) _pos += literal; else SkipHole(t, dollars);
                continue;
            }
            if (c == '{' && Peek() != '{') { SkipHole(t); continue; }
            if (c == '{') { _pos += 2; continue; }
            if (!triple && c == '\\') { _pos++; if (_pos >= _src.Length) throw UnfinishedNested(t); c = Cur; if (c == 'u') { _pos += EscapeLength(); continue; } }
            else if (!triple && c is '\n' or '\r') throw UnfinishedNested(t);
            if (c is '\n' or '\r') NewLine(); else _pos++;
        }
    }

    // At the '[' of $[[ ... ]]. Like a long string, the text is taken as written (no escapes,
    // a first line break is dropped); {expr} is interpolated and {{ }} are literal braces.
    private List<(bool IsExpr, string Text)> ReadInterpolatedLong(Token t, int level)
    {
        _pos += level + 2;
        return ReadInterpolatedDelimited(t, "]" + new string('=', level) + "]", "unfinished long string");
    }

    // At the opening '"' of $""" ... """. Raw multi-line interpolated string in Cameo.
    private List<(bool IsExpr, string Text)> ReadInterpolatedTripleQuote(Token t, int dollars = 1)
    {
        _pos += 3;
        return ReadInterpolatedDelimited(t, "\"\"\"", "unfinished multi-line string", dollars);
    }

    private List<(bool IsExpr, string Text)> ReadInterpolatedDelimited(Token t, string close, string eofError, int dollars = 1)
    {
        if (Cur == '\r' || Cur == '\n') NewLine();
        var parts = new List<(bool, string)>();
        var literal = new StringBuilder();
        while (true)
        {
            if (_pos >= _src.Length) throw Error(eofError, t.Line, t.Col);
            if (string.CompareOrdinal(_src, _pos, close, 0, close.Length) == 0) { _pos += close.Length; break; }
            char c = Cur;
            if (c == '\n' || c == '\r') { literal.Append('\n'); NewLine(); continue; }
            if (dollars > 1)
            {
                int extra = LiteralBraces(c, dollars);
                if (extra > 0) { literal.Append(c, extra); _pos += extra; continue; }
                if (literal.Length > 0) { parts.Add((false, literal.ToString())); literal.Clear(); }
                parts.Add((true, ReadHole(t, dollars)));
                continue;
            }
            if (c == '}')
            {
                if (Peek() != '}') throw Error("'}' without '{' in an interpolated string (write '}}' for a literal brace)", _line, _pos - _lineStart + 1);
                literal.Append('}');
                _pos += 2;
                continue;
            }
            if (c != '{') { literal.Append(c); _pos++; continue; }
            if (Peek() == '{') { literal.Append('{'); _pos += 2; continue; }
            if (literal.Length > 0) { parts.Add((false, literal.ToString())); literal.Clear(); }
            parts.Add((true, ReadHole(t)));
        }
        if (literal.Length > 0) parts.Add((false, literal.ToString()));
        return parts;
    }

    // Share only grammar-owned spellings. User identifiers are never interned.
    private static readonly string[] SingleOperators = Ops1.Select(c => c.ToString()).ToArray();

    private string ReadOp()
    {
        if (_cameo && Cur == '~' && Peek() == '/' && _prev is { Kind: TokenKind.Op, Text: "=" or "!" } && _prev.End == _pos)
        {
            _pos++;
            return "~";
        }
        if (_cameo)
        {
            foreach (string op in CameoOps4)
                if (string.CompareOrdinal(_src, _pos, op, 0, 4) == 0) { _pos += 4; return op; }
        }
        string[] ops3 = _cameo ? CameoOps3 : Ops3;
        string[] ops2 = _cameo ? CameoOps2 : Ops2;
        foreach (string op in ops3)
            if (string.CompareOrdinal(_src, _pos, op, 0, 3) == 0) { _pos += 3; return op; }
        foreach (string op in ops2)
            if (string.CompareOrdinal(_src, _pos, op, 0, 2) == 0) { _pos += 2; return op; }
        char c = Cur;
        if (_cameo && c == '\u00C2' && Peek() == '\u00B1') { _pos += 2; return "±"; }
        if (_cameo && (c == '@' || c == '±')) { _pos++; return c.ToString(); }
        int index = Ops1.IndexOf(c);
        if (index >= 0) { _pos++; return SingleOperators[index]; }
        throw Error($"unexpected character '{c}'");
    }
}
