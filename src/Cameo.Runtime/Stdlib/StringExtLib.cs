using System.Text;
using Cameo.Runtime.Vm;

namespace Cameo.Runtime.Stdlib;

/// <summary>
/// Everyday string helpers that Lua leaves out, added to the <c>string</c> table (so they work
/// as methods: <c>s:split(",")</c>) and UTF-8-aware case mapping and slicing in <c>utf8</c>.
/// Separators and prefixes are literal text, not patterns.
/// </summary>
public static class StringExtLib
{
    public static void Open(LuaState L)
    {
        Table s = L.Globals.GetStr("string").AsTable;
        L.RegisterInstance<string>(s, "split", Split);
        L.RegisterInstance<string>(s, "lines", static (ref CallContext c) =>
        {
            string str = c.CheckString(0);
            var t = new Table();
            int pos = 0;
            while (pos < str.Length)
            {
                int nl = str.IndexOf('\n', pos);
                int end = nl < 0 ? str.Length : nl;
                int stop = end > pos && str[end - 1] == '\r' ? end - 1 : end;
                t.Append(Value.FromString(str.Substring(pos, stop - pos)));
                pos = end + 1;
            }
            return c.Return(Value.FromTable(t));
        });
        L.RegisterInstance<string>(s, "trim", static (ref CallContext c) => c.Return(Trim(c.CheckString(0), true, true, c.IsNoneOrNil(1) ? null : c.CheckString(1))));
        L.RegisterInstance<string>(s, "ltrim", static (ref CallContext c) => c.Return(Trim(c.CheckString(0), true, false, c.IsNoneOrNil(1) ? null : c.CheckString(1))));
        L.RegisterInstance<string>(s, "rtrim", static (ref CallContext c) => c.Return(Trim(c.CheckString(0), false, true, c.IsNoneOrNil(1) ? null : c.CheckString(1))));
        L.RegisterInstance<string>(s, "startswith", static (ref CallContext c) => c.Return(c.CheckString(0).StartsWith(c.CheckString(1), StringComparison.Ordinal)));
        L.RegisterInstance<string>(s, "endswith", static (ref CallContext c) => c.Return(c.CheckString(0).EndsWith(c.CheckString(1), StringComparison.Ordinal)));
        L.RegisterInstance<string>(s, "contains", static (ref CallContext c) => c.Return(c.CheckString(0).Contains(c.CheckString(1), StringComparison.Ordinal)));
        L.RegisterInstance<string>(s, "removeprefix", static (ref CallContext c) =>
        {
            string str = c.CheckString(0), pre = c.CheckString(1);
            return c.Return(pre.Length > 0 && str.StartsWith(pre, StringComparison.Ordinal) ? str.Substring(pre.Length) : str);
        });
        L.RegisterInstance<string>(s, "removesuffix", static (ref CallContext c) =>
        {
            string str = c.CheckString(0), suf = c.CheckString(1);
            return c.Return(suf.Length > 0 && str.EndsWith(suf, StringComparison.Ordinal) ? str.Substring(0, str.Length - suf.Length) : str);
        });
        L.RegisterInstance<string>(s, "count", static (ref CallContext c) =>
        {
            string str = c.CheckString(0), sub = c.CheckString(1);
            if (sub.Length == 0) return c.Return(Value.FromInt(str.Length + 1));
            long n = 0;
            int pos = 0;
            while (pos <= str.Length - sub.Length)
            {
                int at = str.IndexOf(sub, pos, StringComparison.Ordinal);
                if (at < 0) break;
                n++;
                pos = at + sub.Length;
            }
            return c.Return(Value.FromInt(n));
        });
        L.RegisterInstance<string>(s, "rsplit", RSplit);
        L.RegisterInstance<string>(s, "partition", static (ref CallContext c) =>
        {
            string str = c.CheckString(0), sep = c.CheckString(1);
            if (sep.Length == 0) throw c.ArgError(1, "separator must not be empty");
            int at = str.IndexOf(sep, StringComparison.Ordinal);
            if (at < 0) return c.Return(str, "", "");
            return c.Return(str.Substring(0, at), sep, str.Substring(at + sep.Length));
        });
        L.RegisterInstance<string>(s, "rpartition", static (ref CallContext c) =>
        {
            string str = c.CheckString(0), sep = c.CheckString(1);
            if (sep.Length == 0) throw c.ArgError(1, "separator must not be empty");
            int at = str.LastIndexOf(sep, StringComparison.Ordinal);
            if (at < 0) return c.Return("", "", str);
            return c.Return(str.Substring(0, at), sep, str.Substring(at + sep.Length));
        });
        L.RegisterInstance<string>(s, "capitalize", static (ref CallContext c) =>
        {
            string str = c.CheckString(0);
            if (str.Length == 0) return c.Return(str);
            var sb = new StringBuilder(str.Length);
            sb.Append(char.ToUpperInvariant(str[0]));
            for (int i = 1; i < str.Length; i++) sb.Append(char.ToLowerInvariant(str[i]));
            return c.Return(sb.ToString());
        });
        L.RegisterInstance<string>(s, "title", static (ref CallContext c) =>
        {
            string str = c.CheckString(0);
            if (str.Length == 0) return c.Return(str);
            var sb = new StringBuilder(str.Length);
            bool prevCased = false;
            foreach (char ch in str)
            {
                if (char.IsAsciiLetter(ch))
                {
                    sb.Append(prevCased ? char.ToLowerInvariant(ch) : char.ToUpperInvariant(ch));
                    prevCased = true;
                }
                else
                {
                    sb.Append(ch);
                    prevCased = false;
                }
            }
            return c.Return(sb.ToString());
        });
        L.RegisterInstance<string>(s, "isalpha", static (ref CallContext c) =>
        {
            string str = c.CheckString(0);
            if (str.Length == 0) return c.Return(false);
            foreach (char ch in str) if (!char.IsAsciiLetter(ch)) return c.Return(false);
            return c.Return(true);
        });
        L.RegisterInstance<string>(s, "isdigit", static (ref CallContext c) =>
        {
            string str = c.CheckString(0);
            if (str.Length == 0) return c.Return(false);
            foreach (char ch in str) if (!char.IsAsciiDigit(ch)) return c.Return(false);
            return c.Return(true);
        });
        L.RegisterInstance<string>(s, "isalnum", static (ref CallContext c) =>
        {
            string str = c.CheckString(0);
            if (str.Length == 0) return c.Return(false);
            foreach (char ch in str) if (!char.IsAsciiLetterOrDigit(ch)) return c.Return(false);
            return c.Return(true);
        });
        L.RegisterInstance<string>(s, "isspace", static (ref CallContext c) =>
        {
            string str = c.CheckString(0);
            if (str.Length == 0) return c.Return(false);
            foreach (char ch in str) if (!IsSpace(ch)) return c.Return(false);
            return c.Return(true);
        });
        L.RegisterInstance<string>(s, "islower", static (ref CallContext c) =>
        {
            string str = c.CheckString(0);
            bool hasCased = false;
            foreach (char ch in str)
            {
                if (char.IsAsciiLetterUpper(ch)) return c.Return(false);
                if (char.IsAsciiLetterLower(ch)) hasCased = true;
            }
            return c.Return(hasCased);
        });
        L.RegisterInstance<string>(s, "isupper", static (ref CallContext c) =>
        {
            string str = c.CheckString(0);
            bool hasCased = false;
            foreach (char ch in str)
            {
                if (char.IsAsciiLetterLower(ch)) return c.Return(false);
                if (char.IsAsciiLetterUpper(ch)) hasCased = true;
            }
            return c.Return(hasCased);
        });
        L.RegisterInstance<string>(s, "join", Join);
        L.RegisterInstance<string>(s, "replace", Replace);
        L.RegisterInstance<string>(s, "padStart", static (ref CallContext c) => Pad(ref c, left: true));
        L.RegisterInstance<string>(s, "padEnd", static (ref CallContext c) => Pad(ref c, left: false));
        L.RegisterInstance<string>(s, "indexOf", static (ref CallContext c) =>
        {
            string str = c.CheckString(0), sub = c.CheckString(1);
            int start = (int)Math.Clamp(c.OptInt(2, 0), int.MinValue, int.MaxValue);
            if (start < 0) start = Math.Max(0, str.Length + start);
            if (start > str.Length) return c.Return(Value.FromInt(-1));
            return c.Return(Value.FromInt(str.IndexOf(sub, start, StringComparison.Ordinal)));
        });
        L.RegisterInstance<string>(s, "lastIndexOf", static (ref CallContext c) =>
        {
            string str = c.CheckString(0), sub = c.CheckString(1);
            return c.Return(Value.FromInt(str.LastIndexOf(sub, StringComparison.Ordinal)));
        });

        Table u = L.Globals.GetStr("utf8").AsTable;
        L.Register(u, "upper", static (ref CallContext c) => c.Return(MapCase(c.CheckString(0), upper: true)));
        L.Register(u, "lower", static (ref CallContext c) => c.Return(MapCase(c.CheckString(0), upper: false)));
        L.Register(u, "sub", Utf8Sub);
    }

    private static bool IsSpace(char ch) => ch == ' ' || (ch >= '\t' && ch <= '\r');

    private static string Trim(string s, bool left, bool right, string? chars = null)
    {
        int a = 0, b = s.Length;
        if (chars == null)
        {
            if (left) while (a < b && IsSpace(s[a])) a++;
            if (right) while (b > a && IsSpace(s[b - 1])) b--;
        }
        else
        {
            if (left) while (a < b && chars.IndexOf(s[a]) >= 0) a++;
            if (right) while (b > a && chars.IndexOf(s[b - 1]) >= 0) b--;
        }
        return a == 0 && b == s.Length ? s : s.Substring(a, b - a);
    }

    // split(s [, sep [, max]]): pieces of s between occurrences of sep. Without sep, splits on
    // runs of whitespace and drops empty pieces. max bounds the number of splits.
    private static int Split(ref CallContext c)
    {
        string s = c.CheckString(0);
        long max = c.OptInt(2, long.MaxValue);
        var t = new Table();
        if (c.IsNoneOrNil(1))
        {
            int i = 0;
            while (true)
            {
                while (i < s.Length && IsSpace(s[i])) i++;
                if (i >= s.Length) break;
                if (max-- <= 0) { t.Append(Value.FromString(Trim(s.Substring(i), false, true))); break; }
                int start = i;
                while (i < s.Length && !IsSpace(s[i])) i++;
                t.Append(Value.FromString(s.Substring(start, i - start)));
            }
            return c.Return(Value.FromTable(t));
        }
        string sep = c.CheckString(1);
        if (sep.Length == 0) throw c.ArgError(1, "separator must not be empty");
        int pos = 0;
        while (max-- > 0)
        {
            int at = s.IndexOf(sep, pos, StringComparison.Ordinal);
            if (at < 0) break;
            t.Append(Value.FromString(s.Substring(pos, at - pos)));
            pos = at + sep.Length;
        }
        t.Append(Value.FromString(s.Substring(pos)));
        return c.Return(Value.FromTable(t));
    }

    // rsplit(s [, sep [, max]]): right-to-left counterpart to split.
    private static int RSplit(ref CallContext c)
    {
        string s = c.CheckString(0);
        long max = c.OptInt(2, long.MaxValue);
        var pieces = new List<string>();
        if (c.IsNoneOrNil(1))
        {
            int i = s.Length;
            while (true)
            {
                while (i > 0 && IsSpace(s[i - 1])) i--;
                if (i <= 0) break;
                if (max-- <= 0) { pieces.Add(Trim(s.Substring(0, i), true, false)); break; }
                int end = i;
                while (i > 0 && !IsSpace(s[i - 1])) i--;
                pieces.Add(s.Substring(i, end - i));
            }
        }
        else
        {
            string sep = c.CheckString(1);
            if (sep.Length == 0) throw c.ArgError(1, "separator must not be empty");
            int end = s.Length;
            while (max-- > 0 && end >= sep.Length)
            {
                int at = s.LastIndexOf(sep, end - 1, StringComparison.Ordinal);
                if (at < 0) break;
                pieces.Add(s.Substring(at + sep.Length, end - (at + sep.Length)));
                end = at;
            }
            pieces.Add(s.Substring(0, end));
        }
        pieces.Reverse();
        var t = new Table(pieces.Count, 0);
        foreach (string piece in pieces) t.Append(Value.FromString(piece));
        return c.Return(Value.FromTable(t));
    }

    // join(sep, list): the reverse of split; elements are strings or numbers.
    private static int Join(ref CallContext c)
    {
        string sep = c.CheckString(0);
        Table t = c.CheckTable(1);
        int n = t.Length;
        var sb = new StringBuilder();
        for (int i = 1; i <= n; i++)
        {
            Value v = t.GetInt(i);
            if (!v.IsString && !v.IsNumber)
                throw c.ArgError(1, $"element {i} is a {LuaState.TypeNameOf(v)}, not a string or number");
            if (i > 1) sb.Append(sep);
            sb.Append(v.ToString());
            c.L.CheckStringLength(sb.Length);
        }
        return c.Return(sb.ToString());
    }

    // replace(s, old, new [, max]): literal replacement; returns the string and the number of replacements.
    private static int Replace(ref CallContext c)
    {
        string s = c.CheckString(0), old = c.CheckString(1), rep = c.CheckString(2);
        long max = c.OptInt(3, long.MaxValue);
        if (old.Length == 0) throw c.ArgError(1, "text to replace must not be empty");
        var sb = new StringBuilder();
        int pos = 0;
        long count = 0;
        while (count < max)
        {
            int at = s.IndexOf(old, pos, StringComparison.Ordinal);
            if (at < 0) break;
            sb.Append(s, pos, at - pos).Append(rep);
            c.L.CheckStringLength(sb.Length);
            pos = at + old.Length;
            count++;
        }
        if (count == 0) return c.Return(s, 0);
        sb.Append(s, pos, s.Length - pos);
        c.L.CheckStringLength(sb.Length);
        return c.Return(sb.ToString(), count);
    }

    // Decodes the sequence at s[i] (bytes held one per char). Returns its length, or 0 when
    // the bytes there are not valid UTF-8.
    private static int DecodeRune(string s, int i, out Rune rune)
    {
        Span<byte> buf = stackalloc byte[4];
        int n = Math.Min(4, s.Length - i);
        for (int k = 0; k < n; k++) buf[k] = (byte)s[i + k];
        return Rune.DecodeFromUtf8(buf.Slice(0, n), out rune, out int used) == System.Buffers.OperationStatus.Done ? used : 0;
    }

    // Unicode case mapping of UTF-8 text. Bytes that are not valid UTF-8 pass through unchanged.
    private static string MapCase(string s, bool upper)
    {
        bool ascii = true;
        foreach (char ch in s) if (ch >= 0x80) { ascii = false; break; }
        var sb = new StringBuilder(s.Length);
        Span<byte> outBuf = stackalloc byte[4];
        for (int i = 0; i < s.Length;)
        {
            char ch = s[i];
            if (ascii || ch < 0x80)
            {
                sb.Append(upper ? char.ToUpperInvariant(ch) : char.ToLowerInvariant(ch));
                i++;
                continue;
            }
            int len = DecodeRune(s, i, out Rune r);
            if (len == 0) { sb.Append(ch); i++; continue; }
            Rune mapped = upper ? Rune.ToUpperInvariant(r) : Rune.ToLowerInvariant(r);
            int n = mapped.EncodeToUtf8(outBuf);
            for (int k = 0; k < n; k++) sb.Append((char)outBuf[k]);
            i += len;
        }
        return sb.ToString();
    }

    // utf8.sub(s, i [, j]): like string.sub, counting characters instead of bytes. An invalid
    // byte counts as one character.
    private static int Utf8Sub(ref CallContext c)
    {
        string s = c.CheckString(0);
        long i = c.CheckInt(1), j = c.OptInt(2, -1);
        // byte offset of each character start
        var starts = new List<int>(s.Length);
        for (int p = 0; p < s.Length;)
        {
            starts.Add(p);
            int len = s[p] < 0x80 ? 1 : DecodeRune(s, p, out _);
            p += len == 0 ? 1 : len;
        }
        long n = starts.Count;
        if (i < 0) i = Math.Max(n + i + 1, 1); else if (i == 0) i = 1;
        if (j < 0) j = n + j + 1; else if (j > n) j = n;
        if (i > j) return c.Return("");
        int from = starts[(int)i - 1];
        int to = j == n ? s.Length : starts[(int)j];
        return c.Return(s.Substring(from, to - from));
    }

    private static int Pad(ref CallContext c, bool left)
    {
        string str = c.CheckString(0);
        long target = c.CheckInt(1);
        string fill = c.OptString(2, " ");
        if (target <= str.Length || fill.Length == 0) return c.Return(str);
        c.L.CheckStringLength(target);
        int need = (int)(target - str.Length);
        var sb = new StringBuilder((int)target);
        if (!left) sb.Append(str);
        int written = 0;
        while (written < need)
        {
            int take = Math.Min(fill.Length, need - written);
            sb.Append(fill, 0, take);
            written += take;
        }
        if (left) sb.Append(str);
        return c.Return(sb.ToString());
    }
}
