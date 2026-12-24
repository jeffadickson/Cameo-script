using System.Text;
using Cameo.Runtime.Vm;

namespace Cameo.Runtime.Stdlib;

// Queries over files. The file is read as the rows are pulled, so its size does not matter.
public static partial class QueryLib
{
    private static void OpenFiles(LuaState L, Table q)
    {
        // csv(path [, {header = true, separator = ","}]): the records of a CSV file, as csv.load gives them
        L.Register(q, "csv", static (ref CallContext c) =>
        {
            bool header = true; char separator = ',';
            if (!c.IsNoneOrNil(1))
            {
                Table o = c.CheckTable(1);
                if (o.GetStr("header").IsBoolean) header = o.GetStr("header").AsBool;
                separator = TextToolsLib.Separator(ref c, o);
            }
            return c.Return(Value.FromUserdata(LuaQuery.Over(c.L, new CsvSource(c.CheckText(0), header, separator))));
        });
        // json(path): the elements of the list in a JSON file
        L.Register(q, "json", static (ref CallContext c) => c.Return(Value.FromUserdata(LuaQuery.Over(c.L, new JsonSource(c.CheckText(0))))));
        // jsonl(path): one JSON value per line
        L.Register(q, "jsonl", static (ref CallContext c) => c.Return(Value.FromUserdata(LuaQuery.Over(c.L, new JsonLinesSource(c.CheckText(0))))));
    }

    /// <summary>A text file read in pieces, as bytes in characters like every string of the VM.</summary>
    internal abstract class FileSource(string path) : QuerySource
    {
        internal override string Name => path;
        protected string Path => path;

        protected StreamReader Open(LuaState L)
        {
            if (!L.AuthorizeFile(path, write: false, out string full)) throw new LuaException(LuaText.Encode($"{path}: file access is not permitted by host file policy"));
            try
            {
                var r = new StreamReader(new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan), Encoding.Latin1, false, 1 << 15);
                return r;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                throw new LuaException(LuaText.Encode(e is FileNotFoundException or DirectoryNotFoundException ? $"there is no file {path}" : $"{path} cannot be read: {e.Message}"));
            }
        }
        protected LuaException Fail(long line, string message) => new(LuaText.Encode($"{path}:{line}: ") + message);
        protected static void SkipMark(TextReader r) { if (r.Peek() == 'ï') { r.Read(); if (r.Peek() == '»') { r.Read(); if (r.Peek() == '¿') r.Read(); } } }
    }

    /// <summary>Records of a CSV file, by the rules of <c>csv.decode</c>.</summary>
    internal sealed class CsvSource(string path, bool header, char separator) : FileSource(path)
    {
        internal override IEnumerable<Value> Read(LuaState L)
        {
            using StreamReader r = Open(L);
            SkipMark(r);
            List<string>? names = null;
            var record = new List<string>();
            var field = new StringBuilder();
            long line = 1, count = 0;
            bool more = true;
            while (more)
            {
                if (L.PollStep()) L.CheckAbortOrStep();
                record.Clear(); field.Clear();
                bool any = false;
                while (true)
                {
                    int ch = r.Read();
                    if (ch < 0) { more = false; break; }
                    if (ch == '"' && field.Length == 0)
                    {
                        long start = line;
                        while (true)
                        {
                            ch = r.Read();
                            if (ch < 0) throw Fail(start, $"unterminated quoted field starting on line {start}");
                            if (ch == '"') { if (r.Peek() != '"') break; r.Read(); }
                            else if (ch == '\n') line++;
                            field.Append((char)ch);
                            L.CheckStringLength(field.Length);
                        }
                        int next = r.Peek();
                        if (next >= 0 && next != separator && next != '\n' && next != '\r') throw Fail(line, $"text after a closing quote on line {line}");
                        any = true;
                        continue;
                    }
                    if (ch == separator) { record.Add(field.ToString()); field.Clear(); any = true; continue; }
                    if (ch is '\n' or '\r') { if (ch == '\r' && r.Peek() == '\n') r.Read(); line++; break; }
                    field.Append((char)ch);
                    if ((field.Length & 4095) == 0) L.CheckStringLength(field.Length);
                    any = true;
                }
                if (!any && field.Length == 0) continue; // a blank line is not a record
                record.Add(field.ToString());
                count++;
                if (header && names == null) { names = [.. record]; continue; }
                var row = new Table();
                if (names == null) foreach (string f in record) row.Append(Value.FromString(f));
                else
                {
                    if (record.Count > names.Count) throw Fail(line, $"record {count} has {record.Count} fields but the header has {names.Count}");
                    for (int k = 0; k < record.Count; k++) row.SetStr(names[k], Value.FromString(record[k]));
                }
                yield return Value.FromTable(row);
            }
        }
    }

    internal sealed class JsonLinesSource(string path) : FileSource(path)
    {
        internal override IEnumerable<Value> Read(LuaState L)
        {
            using StreamReader r = Open(L);
            SkipMark(r);
            var text = new StringBuilder();
            long line = 0;
            for (bool more = true; more;)
            {
                if (L.PollStep()) L.CheckAbortOrStep();
                text.Clear(); line++;
                int ch;
                while ((ch = r.Read()) >= 0 && ch != '\n') { text.Append((char)ch); if ((text.Length & 4095) == 0) L.CheckStringLength(text.Length); }
                more = ch >= 0;
                string s = text.ToString();
                if (s.AsSpan().Trim(" \t\r").Length == 0) continue;
                if (!JsonLib.TryDecode(L, s, out Value v, out string? message)) throw Fail(line, message!);
                yield return v;
            }
        }
    }

    /// <summary>Elements of a list in a JSON file. Only one is in memory at a time.</summary>
    internal sealed class JsonSource(string path) : FileSource(path)
    {
        internal override IEnumerable<Value> Read(LuaState L)
        {
            using StreamReader r = Open(L);
            SkipMark(r);
            long line = 1;
            int Next() { int c; do { c = r.Read(); if (c == '\n') line++; } while (c is ' ' or '\t' or '\n' or '\r'); return c; }
            int ch = Next();
            if (ch != '[') throw Fail(line, ch < 0 ? "the file is empty" : "the file does not hold a list ([...])");
            var text = new StringBuilder();
            ch = Next();
            if (ch != ']')
                while (true)
                {
                    if (L.PollStep()) L.CheckAbortOrStep();
                    // Find where the element ends; the decoder judges what is in it.
                    text.Clear();
                    long start = line;
                    int depth = 0;
                    bool quoted = false;
                    for (; ch >= 0; ch = r.Read())
                    {
                        if (ch == '\n') line++;
                        if (quoted) { if (ch == '\\') { text.Append((char)ch); if ((ch = r.Read()) < 0) break; } else if (ch == '"') quoted = false; }
                        else if (ch == '"') quoted = true;
                        else if (ch is '[' or '{') depth++;
                        else if (depth > 0) { if (ch is ']' or '}') depth--; }
                        else if (ch is ',' or ']') break;
                        text.Append((char)ch);
                        if ((text.Length & 4095) == 0) L.CheckStringLength(text.Length);
                    }
                    if (ch < 0) throw Fail(line, "the list does not end");
                    if (!JsonLib.TryDecode(L, text.ToString(), out Value v, out string? message)) throw Fail(start, message!);
                    yield return v;
                    if (ch == ']') break;
                    ch = Next();
                }
            if (Next() >= 0) throw Fail(line, "text after the list");
        }
    }
}
