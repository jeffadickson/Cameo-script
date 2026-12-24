using System.Runtime.InteropServices;
using System.Text;
using Cameo.Runtime.Vm;
using static Cameo.Runtime.Stdlib.SqliteNative;

namespace Cameo.Runtime.Stdlib;

/// <summary>The SQL of SQLite.</summary>
internal sealed class SqliteDialect : ISqlDialect
{
    internal static readonly SqliteDialect Instance = new();
    public string Name => "SQLite";
    // A name in double quotes that no column has would be read as text. Names are always written with their table, where that does not happen.
    public string Quote(string identifier) => $"\"{identifier.Replace("\"", "\"\"")}\"";
    public string Parameter(int n) => "?" + n;
    public string Same(string a, string b) => $"{a} IS {b}";
    public string Plain(string expression) => "+" + expression;
    public string Bytewise(string expression) => expression + " COLLATE BINARY";
    public string ToReal(string expression) => $"CAST({expression} AS REAL)";
    public string Limit(string? count, string? offset) => $"LIMIT {count ?? "-1"}{(offset == null ? "" : " OFFSET " + offset)}";
    public string Materialized(string name, string statement) => $"{name} AS MATERIALIZED ({statement}\n)";
}

/// <summary>
/// A SQLite file opened by a script (userdata <c>Database</c>). It is opened read-only while a query reads it and
/// closed when the last query is done, unless <c>open()</c> asked to keep it.
/// </summary>
public sealed class LuaDatabase : IUserdata
{
    private readonly LuaState _state;
    private SqliteConnection? _connection;
    private int _leases, _lost;
    private bool _kept, _closed;
    internal string Name { get; }
    internal LuaDatabase(LuaState state, string path) { _state = state; Name = path; }

    /// <inheritdoc/>
    public string TypeName => "Database";
    /// <inheritdoc/>
    public Table? Metatable { get => _state.MetaFor("Database"); set { } }
    /// <summary>Whether the file is open now.</summary>
    internal bool IsOpen => _connection != null;

    internal ISqlSession Begin(LuaState L)
    {
        if (_closed) throw SqlErrors.Make(L, "closed", $"{Name}: the database was closed", Name);
        // Readers that a script left behind (a coroutine or an unchecked loop that stopped early) end here.
        int lost = Interlocked.Exchange(ref _lost, 0);
        if (lost > 0 && (_leases -= lost) <= 0) Drop();
        if (_connection == null) { _connection = SqliteConnection.Open(L, Name); (L.OpenDatabases ??= []).Add(this); }
        if (_leases == 0) try { _connection.BeginRead(); } catch { Release(); throw; }
        _leases++;
        return new Lease(this, _connection);
    }

    internal void Keep(LuaState L) { using ISqlSession _ = Begin(L); _kept = true; }
    internal void Close() { _closed = true; _kept = false; if (_leases == 0) Release(); }
    private void Release() { if (_leases == 0 && !_kept) Drop(); }
    /// <summary>Closes the file now, also under a reader: the engine is going away.</summary>
    internal void Drop() { _connection?.Dispose(); _connection = null; _leases = 0; _state.OpenDatabases?.Remove(this); }
    private void End(SqliteConnection c)
    {
        if (!ReferenceEquals(c, _connection) || --_leases > 0) return;
        c.EndRead();
        Release();
    }

    private sealed class Lease(LuaDatabase owner, SqliteConnection c) : ISqlSession
    {
        private bool _done;
        internal SqliteConnection Connection => c;
        public ISqlDialect Dialect => SqliteDialect.Instance;
        public bool BytewiseText => c.Utf8;
        public IReadOnlyList<string> Checks => c.Checks;
        public SqlFacts Facts(SqlTable table, SqlColumn column, bool exact, IReadOnlySet<string> alsoUsed) => c.Facts(table, column, exact, alsoUsed);
        public ISqlRows Open(string sql, IReadOnlyList<Value> values) => c.Run(sql, values);
        public void Dispose()
        {
            if (_done) return;
            _done = true;
            GC.SuppressFinalize(this);
            owner.End(c);
        }
        ~Lease() { if (!_done) Interlocked.Increment(ref owner._lost); }
    }

    internal SqlTable Describe(ISqlSession session, string table) => ((Lease)session).Connection.Table(table);
    internal SqlTable Describe(ISqlSession session, SqlStatement statement) => ((Lease)session).Connection.Statement(statement);
    internal List<string> Tables(LuaState L) { using ISqlSession s = Begin(L); return ((Lease)s).Connection.Tables(); }
}

/// <summary>SQL written in a script, with its values.</summary>
internal sealed record SqlStatement(string Text, Value[] Values);

internal sealed class SqliteTable(LuaDatabase db, string name) : QuerySource, ISqlSource
{
    internal override string Name => name;
    public object Database => db;
    public ISqlSession Begin(LuaState L) => db.Begin(L);
    public SqlTable Describe(ISqlSession session) => db.Describe(session, name);
    internal override IEnumerable<Value> Read(LuaState L) => throw new InvalidOperationException();
}

internal sealed class SqliteStatement(LuaDatabase db, SqlStatement statement) : QuerySource, ISqlSource
{
    internal override string Name => "statement";
    public object Database => db;
    public ISqlSession Begin(LuaState L) => db.Begin(L);
    public SqlTable Describe(ISqlSession session) => db.Describe(session, statement);
    internal override IEnumerable<Value> Read(LuaState L) => throw new InvalidOperationException();
}

/// <summary>An open connection. It can only read: the file is opened read-only and everything but SELECT is refused.</summary>
internal sealed class SqliteConnection : IDisposable
{
    private const int WaitMs = 2000;
    private readonly LuaState _state;
    private readonly string _name;
    private IntPtr _db;
    private long _version = -1;
    private readonly Dictionary<object, SqlTable> _tables = [];
    private readonly Dictionary<(SqlColumn, bool), SqlFacts> _facts = [];
    internal List<string> Checks { get; } = [];
    internal bool Utf8 { get; private set; }

    [ThreadStatic] private static LuaState? t_running;
    [ThreadStatic] private static HashSet<string>? t_functions;
    // Kept in static fields: native code holds them for as long as a connection lives.
    private static readonly Progress s_progress = static _ => t_running is { AbortRequested: true } ? 1 : 0;
    private static readonly Authorizer s_authorizer = static (_, action, a, b, _, _) =>
    {
        const int Pragma = 19, Read = 20, Select = 21, Transaction = 22, Function = 31, Recursive = 33, Allow = 0, Deny = 1;
        if (action == Function) { t_functions?.Add((Marshal.PtrToStringUTF8(b) ?? "").ToLowerInvariant()); return Allow; }
        if (action == Pragma) return Marshal.PtrToStringUTF8(a)?.ToLowerInvariant() is "data_version" or "encoding" or "table_xinfo" or "table_list" or "index_list" or "index_info" or "trusted_schema" ? Allow : Deny;
        return action is Read or Select or Transaction or Recursive ? Allow : Deny;
    };

    private SqliteConnection(LuaState state, string name) { _state = state; _name = name; }

    internal static SqliteConnection Open(LuaState L, string path)
    {
        if (!L.AllowDatabase) throw SqlErrors.Make(L, "permission_denied", "database access is not enabled for this program (the host decides; for the command line: --allow-db)", path);
        if (!L.AuthorizeDatabase(path, out string full)) throw SqlErrors.Make(L, "permission_denied", $"{path}: the host does not let scripts open this file (by default only files under the project folder)", path);
        if (!Available) throw SqlErrors.Make(L, "unavailable", OperatingSystem.IsWindows() ? "winsqlite3.dll is missing from this Windows" : "libsqlite3 is not installed on this system", path);
        if (!File.Exists(full))
        {
            string[] near = [];
            try { near = Directory.Exists(Path.GetDirectoryName(full)) ? [.. Directory.EnumerateFiles(Path.GetDirectoryName(full)!).Take(500).Select(Path.GetFileName).OfType<string>()] : []; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            string hint = SqlErrors.Near(Path.GetFileName(full), near);
            throw SqlErrors.Make(L, "not_found", Directory.Exists(full) ? $"{path} is a folder, not a database" : $"there is no file {path}{(hint.StartsWith(", did") ? hint : "")}", path);
        }
        var c = new SqliteConnection(L, path);
        int code = sqlite3_open_v2(Zero(full), out c._db, OpenReadOnly | OpenFullMutex, IntPtr.Zero);
        try
        {
            if (code != Ok) throw c.Failure(code);
            sqlite3_busy_timeout(c._db, WaitMs);
            sqlite3_limit(c._db, 7 /* attached databases */, 0);
            sqlite3_progress_handler(c._db, 5000, s_progress, IntPtr.Zero);
            sqlite3_set_authorizer(c._db, s_authorizer, IntPtr.Zero);
            if (sqlite3_libversion_number() >= 3031000) c.Execute("PRAGMA trusted_schema = OFF"); // views of a foreign file cannot call functions with side effects
            c.Utf8 = c.Row("PRAGMA encoding")[0].ToText() == "UTF-8";
            return c;
        }
        catch { c.Dispose(); throw; }
    }

    private static byte[] Zero(string s) => Encoding.UTF8.GetBytes(s + "\0");

    // ------------------------------------------------------------------ snapshot

    internal void BeginRead()
    {
        Execute("BEGIN");
        Execute("SELECT 1 FROM sqlite_master LIMIT 1"); // takes the snapshot
        long version = Row("PRAGMA data_version")[0].I;
        if (version != _version) { _tables.Clear(); _facts.Clear(); Checks.Clear(); }
        _version = version;
    }
    // Ending can only fail when a reader was left open. Closing the connection then ends the snapshot.
    internal void EndRead() { try { Execute("COMMIT"); } catch (LuaException) { _version = -1; } }

    // Statements first: SQLite keeps the file open while one is left.
    public void Dispose() { foreach (Rows r in _open.ToArray()) r.Dispose(); Shut(); GC.SuppressFinalize(this); }
    ~SqliteConnection() => Shut();
    private readonly List<Rows> _open = [];
    private void Shut() { IntPtr db = Interlocked.Exchange(ref _db, IntPtr.Zero); if (db != IntPtr.Zero) sqlite3_close_v2(db); }

    // ------------------------------------------------------------------ statements

    private Exception Failure(int code)
    {
        string message = _db == IntPtr.Zero ? "out of memory" : Marshal.PtrToStringUTF8(sqlite3_errmsg(_db)) ?? "";
        int basic = code & 255;
        if (basic == Error && message == "integer overflow") return new SqlOverflowException();
        if (basic == Interrupted) { try { _state.CheckAbortOrStep(); } catch (Exception e) { return e; } }
        var (kind, text) = basic switch
        {
            Busy or Locked => ("locked", $"{_name} is locked by another program (waited {WaitMs / 1000} s)"),
            NotADatabase => ("invalid", $"{_name} is not a SQLite database"),
            Corrupt => ("failed", $"{_name} is damaged: {message}"),
            CantOpen => ("unavailable", $"{_name} cannot be opened: {message}"),
            Interrupted => ("cancelled", "cancelled"),
            Error => ("invalid", $"{_name}: {message}{Suggest(message)}"),
            _ => ("failed", $"{_name}: {message}"),
        };
        return SqlErrors.Make(_state, kind, text, _name);
    }

    private string Suggest(string message)
    {
        const string table = "no such table: ", column = "no such column: ";
        try
        {
            if (message.StartsWith(table)) return SqlErrors.Near(message[table.Length..], Tables());
            if (message.StartsWith(column))
            {
                string name = message[column.Length..];
                string hint = SqlErrors.Near(name[(name.LastIndexOf('.') + 1)..], Tables().Take(200).SelectMany(t => Table(t).Columns).Select(c => c.Name).Distinct());
                return hint.StartsWith(", did") ? hint : "";
            }
        }
        catch (LuaException) { }
        return "";
    }

    internal Rows Prepare(string sql, out int rest)
    {
        byte[] text = Zero(sql);
        GCHandle pin = GCHandle.Alloc(text, GCHandleType.Pinned);
        try
        {
            IntPtr start = pin.AddrOfPinnedObject();
            t_running = _state;
            int code = sqlite3_prepare_v2(_db, start, text.Length, out IntPtr statement, out IntPtr tail);
            if (code != Ok) throw Failure(code);
            rest = (int)(tail - start);
            var rows = new Rows(this, statement);
            _open.Add(rows);
            return rows;
        }
        finally { pin.Free(); }
    }

    internal ISqlRows Run(string sql, IReadOnlyList<Value> values)
    {
        Rows rows = Prepare(sql, out _);
        try { rows.Bind(values); return rows; }
        catch { rows.Dispose(); throw; }
    }
    private void Execute(string sql) { using Rows r = Prepare(sql, out _); while (r.Next()) { } }
    private Value[] Row(string sql, params Value[] values)
    {
        using Rows r = Prepare(sql, out _);
        r.Bind(values);
        return r.Next() ? r.All() : [];
    }
    private List<Value[]> All(string sql, params Value[] values)
    {
        using Rows r = Prepare(sql, out _);
        r.Bind(values);
        var all = new List<Value[]>();
        while (r.Next()) all.Add(r.All());
        return all;
    }

    /// <summary>A prepared statement and its current row.</summary>
    internal sealed class Rows(SqliteConnection owner, IntPtr statement) : ISqlRows
    {
        private byte[] _bytes = [];
        internal IntPtr Handle => statement;
        internal int Columns { get; } = statement == IntPtr.Zero ? 0 : sqlite3_column_count(statement);

        internal void Bind(IReadOnlyList<Value> values)
        {
            for (int i = 0; i < values.Count; i++)
            {
                Value v = values[i];
                int code;
                switch (v.Kind)
                {
                    case ValueKind.Boolean: code = sqlite3_bind_int64(statement, i + 1, v.AsBool ? 1 : 0); break;
                    case ValueKind.Integer: code = sqlite3_bind_int64(statement, i + 1, v.I); break;
                    case ValueKind.Float: code = sqlite3_bind_double(statement, i + 1, v.N); break;
                    case ValueKind.String: byte[] b = LuaText.ToBytes(v.AsString); code = sqlite3_bind_text(statement, i + 1, b.Length == 0 ? [0] : b, b.Length, Transient); break;
                    default: code = sqlite3_bind_null(statement, i + 1); break;
                }
                if (code != Ok) throw owner.Failure(code);
            }
        }

        public bool Next()
        {
            if (statement == IntPtr.Zero) throw SqlErrors.Make(owner._state, "closed", $"{owner._name}: the database was closed while its rows were read", owner._name);
            t_running = owner._state;
            if (owner._state.PollStep()) owner._state.CheckAbortOrStep();
            int code = sqlite3_step(statement);
            GC.KeepAlive(this);
            return code switch { SqliteNative.Row => true, Done => false, _ => throw owner.Failure(code) };
        }

        public Value Get(int column, bool truth)
        {
            switch (sqlite3_column_type(statement, column))
            {
                case Integer: long i = sqlite3_column_int64(statement, column); return truth ? Value.FromBool(i != 0) : Value.FromInt(i);
                case Float: return Value.FromFloat(sqlite3_column_double(statement, column));
                case SqliteNative.Null: return default;
                case Blob: return Bytes(sqlite3_column_blob(statement, column), sqlite3_column_bytes(statement, column));
                default: return Bytes(sqlite3_column_text(statement, column), sqlite3_column_bytes(statement, column));
            }
        }
        private Value Bytes(IntPtr at, int n)
        {
            if (n == 0 || at == IntPtr.Zero) return Value.FromString("");
            if (_bytes.Length < n) { owner._state.CheckStringLength(n); _bytes = new byte[Math.Max(n, 256)]; }
            Marshal.Copy(at, _bytes, 0, n);
            GC.KeepAlive(this);
            return Value.FromString(LuaText.FromBytes(_bytes.AsSpan(0, n)));
        }

        internal Value[] All() { var r = new Value[Columns]; for (int i = 0; i < r.Length; i++) r[i] = Get(i, false); return r; }
        internal string Name(int column) => Marshal.PtrToStringUTF8(sqlite3_column_name(statement, column)) ?? "";

        public void Dispose() { Shut(); owner._open.Remove(this); GC.SuppressFinalize(this); }
        ~Rows() => Shut();
        private void Shut() { IntPtr s = Interlocked.Exchange(ref statement, IntPtr.Zero); if (s != IntPtr.Zero) sqlite3_finalize(s); }
    }

    // ------------------------------------------------------------------ schema

    internal List<string> Tables() => [.. All("SELECT name FROM sqlite_master WHERE type IN ('table', 'view') AND name NOT LIKE 'sqlite\\_%' ESCAPE '\\' ORDER BY name").Select(r => r[0].ToText())];

    internal SqlTable Table(string name)
    {
        if (_tables.TryGetValue(name, out SqlTable? known)) return known;
        Value key = Value.FromText(name);
        // Names are compared exactly, as everywhere in the language.
        Value[] found = Row("SELECT type, sql FROM sqlite_master WHERE name = ?1 AND type IN ('table', 'view')", key);
        if (found.Length == 0) throw SqlErrors.Make(_state, "invalid", $"{_name} has no table '{name}'{SqlErrors.Near(name, Tables())}", _name);
        var t = new SqlTable { Name = name };
        bool newer = sqlite3_libversion_number() >= 3037000, strict = false, plain = found[0].ToText() == "table", keyed = false;
        if (newer) { foreach (Value[] r in All("SELECT type, wr, strict FROM pragma_table_list(?1) WHERE schema = 'main'", key)) { plain = r[0].ToText() == "table"; keyed = r[1].I != 0; strict = r[2].I != 0; } }
        else if (plain) { string sql = found[1].ToText(); plain = !sql.Contains("VIRTUAL", StringComparison.OrdinalIgnoreCase); keyed = sql.Contains("WITHOUT", StringComparison.OrdinalIgnoreCase); }
        var first = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (plain) foreach (Value[] r in All("SELECT i.name FROM pragma_index_list(?1) AS l JOIN pragma_index_info(l.name) AS i WHERE i.seqno = 0 AND l.partial = 0", key)) if (!r[0].IsNil) first.Add(r[0].ToText());
        var primary = new SortedList<long, string>();
        foreach (Value[] r in All("SELECT name, type, \"notnull\", pk FROM pragma_table_xinfo(?1) WHERE hidden <> 1 ORDER BY cid", key))
        {
            var c = new SqlColumn(r[0].ToText());
            string type = r[1].ToText().ToUpperInvariant();
            long pk = r[3].I;
            if (pk > 0) primary[pk] = c.Name;
            if (plain)
            {
                // https://sqlite.org/datatype3.html#determination_of_column_affinity
                c.Affinity = type.Contains("INT") ? SqlAffinity.Numeric : type.Contains("CHAR") || type.Contains("CLOB") || type.Contains("TEXT") ? SqlAffinity.Text
                    : type.Contains("BLOB") || type.Length == 0 || (strict && type == "ANY") ? SqlAffinity.None : type.Contains("REAL") || type.Contains("FLOA") || type.Contains("DOUB") ? SqlAffinity.Real : SqlAffinity.Numeric;
                c.Kinds = strict ? type switch { "INT" or "INTEGER" => SqlKinds.Int, "REAL" => SqlKinds.Real, "TEXT" => SqlKinds.Text, "BLOB" => SqlKinds.Blob, _ => SqlKinds.Any } | SqlKinds.Null
                    : c.Affinity switch { SqlAffinity.Text => SqlKinds.Null | SqlKinds.Text | SqlKinds.Blob, SqlAffinity.Real => SqlKinds.Any & ~SqlKinds.Int, _ => SqlKinds.Any };
                if (r[2].I != 0) c.Kinds &= ~SqlKinds.Null;
                c.Binary = sqlite3_table_column_metadata(_db, Zero("main"), Zero(name), Zero(c.Name), out _, out IntPtr collation, out _, out _, out _) == Ok && string.Equals(Marshal.PtrToStringUTF8(collation), "BINARY", StringComparison.OrdinalIgnoreCase);
                c.Indexed = first.Contains(c.Name);
            }
            t.Columns.Add(c);
        }
        if (!plain) t.Closed = $"{name} is a view or a virtual table, whose rows have no fixed order (write the statement with query() instead)";
        else if (keyed) t.Key = [.. primary.Values.Select(SqliteDialect.Instance.Quote)];
        else
        {
            // One name of the row number that no column took.
            string? row = new[] { "rowid", "_rowid_", "oid" }.FirstOrDefault(n => !t.Columns.Any(c => c.Name.Equals(n, StringComparison.OrdinalIgnoreCase)));
            if (row == null) t.Closed = "the row number is hidden by columns with its names"; else t.Key = [row];
            // INTEGER PRIMARY KEY is the row number itself: always there and always an integer.
            if (primary.Count == 1 && row != null && t.Columns.First(c => c.Name == primary.Values[0]) is var id && IsRowNumber(name, id.Name)) { id.Kinds = SqlKinds.Int; id.Indexed = false; }
        }
        if (t.Columns.Any(c => c.Name.Any(char.IsControl)) || name.Any(char.IsControl)) t.Closed = "a name with control characters";
        return _tables[name] = t;
    }

    // Only the exact type INTEGER makes the key an alias of the row number, and "INTEGER PRIMARY KEY DESC" does not. An alias has no index of its own.
    private bool IsRowNumber(string table, string column) =>
        Row("SELECT upper(type) FROM pragma_table_xinfo(?1) WHERE name = ?2", Value.FromText(table), Value.FromText(column)) is [var type] && type.ToText() == "INTEGER"
        && Row("SELECT count(*) FROM pragma_index_list(?1) WHERE origin = 'pk'", Value.FromText(table))[0].I == 0;

    // Functions that give the same result whenever they are called with the same arguments.
    private static readonly HashSet<string> s_pure = [.. """
        abs avg cast ceil ceiling char coalesce concat concat_ws count cume_dist dense_rank exp first_value floor format glob group_concat hex if ifnull iif instr lag last_value lead length like likelihood likely ln log log10 log2 lower
        ltrim max min mod nth_value ntile nullif octet_length percent_rank pi pow power printf quote rank replace round row_number rtrim sign sqrt string_agg substr substring sum total trim trunc typeof unhex unicode unlikely upper zeroblob
        json json_array json_array_length json_extract json_object json_type json_valid json_group_array json_group_object -> ->>
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)];

    internal SqlTable Statement(SqlStatement s)
    {
        if (_tables.TryGetValue(s, out SqlTable? known)) return known;
        string marked = Mark(s.Text, out int marks);
        if (marks != s.Values.Length) throw SqlErrors.Make(_state, "invalid", $"the statement has {marks} '?' but {s.Values.Length} value{(s.Values.Length == 1 ? " was" : "s were")} given", _name);
        string plain = SqlTranslator.Placeholder.Replace(marked, "?");
        t_functions = [];
        try
        {
            using Rows r = Prepare(plain, out int rest);
            byte[] all = Encoding.UTF8.GetBytes(plain);
            if (rest < all.Length)
            {
                using Rows more = Prepare(Encoding.UTF8.GetString(all.AsSpan(rest)), out _);
                if (more.Handle != IntPtr.Zero) throw SqlErrors.Make(_state, "invalid", "only one statement can be given", _name);
            }
            if (r.Columns == 0 || sqlite3_stmt_readonly(r.Handle) == 0) throw SqlErrors.Make(_state, "invalid", "the statement does not give rows: only SELECT can be used", _name);
            var t = new SqlTable { Name = "statement", Values = s.Values };
            for (int i = 0; i < r.Columns; i++) t.Columns.Add(new(r.Name(i)));
            // What follows the statement (a semicolon, a comment) cannot stay when it becomes part of a larger one.
            string text = Encoding.UTF8.GetString(all.AsSpan(0, rest)).TrimEnd();
            if (text.EndsWith(';')) text = text[..^1];
            t.Text = Mark(text, out _);
            string? changing = t_functions.FirstOrDefault(f => !s_pure.Contains(f));
            t.Closed = changing != null ? $"{changing}() may give another result each time" : t.Columns.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() < t.Columns.Count ? "two columns have the same name"
                : t.Columns.Any(c => c.Name == "#" || c.Name.Any(char.IsControl)) ? "a column name that cannot be used" : s.Text.Contains("#q") ? "a name that queries use themselves" : sqlite3_libversion_number() < 3035000 ? "this SQLite is older than 3.35" : null;
            return _tables[s] = t;
        }
        finally { t_functions = null; }
    }

    // Every ? outside strings, quoted names and comments becomes a marker with its number.
    private string Mark(string sql, out int count)
    {
        if (sql.AsSpan().IndexOfAny('\0', '\u0001', '\u0002') >= 0) throw SqlErrors.Make(_state, "invalid", "the statement contains control characters", _name);
        count = 0;
        var b = new StringBuilder(sql.Length + 8);
        for (int i = 0; i < sql.Length; i++)
        {
            char ch = sql[i];
            int end = -1;
            if (ch is '\'' or '"' or '`') { for (end = i + 1; end < sql.Length; end++) if (sql[end] == ch) { if (end + 1 < sql.Length && sql[end + 1] == ch) end++; else break; } end = Math.Min(end, sql.Length - 1); }
            else if (ch == '[') { end = sql.IndexOf(']', i); if (end < 0) end = sql.Length - 1; }
            else if (ch == '-' && i + 1 < sql.Length && sql[i + 1] == '-') { end = sql.IndexOf('\n', i); if (end < 0) end = sql.Length - 1; }
            else if (ch == '/' && i + 1 < sql.Length && sql[i + 1] == '*') { end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal); end = end < 0 ? sql.Length - 1 : end + 1; }
            if (end >= 0) { b.Append(sql, i, end - i + 1); i = end; continue; }
            if (ch == '?' && i + 1 < sql.Length && char.IsAsciiDigit(sql[i + 1]) || (ch is '@' or ':' or '$' && i + 1 < sql.Length && (char.IsLetter(sql[i + 1]) || sql[i + 1] == '_') && (i == 0 || !(char.IsLetterOrDigit(sql[i - 1]) || sql[i - 1] is '_' or '$'))))
                throw SqlErrors.Make(_state, "invalid", "values are marked with a plain ?, in the order in which they are given", _name);
            if (ch == '?') b.Append('\u0001').Append(count++).Append('\u0002'); else b.Append(ch);
        }
        return b.ToString();
    }

    // ------------------------------------------------------------------ facts

    internal SqlFacts Facts(SqlTable t, SqlColumn c, bool exact, IReadOnlySet<string> alsoUsed)
    {
        if (_facts.TryGetValue((c, true), out SqlFacts f) || (!exact && _facts.TryGetValue((c, false), out f))) return f;
        string Q(SqlColumn x) => $"t.{SqliteDialect.Instance.Quote(x.Name)}";
        string table = SqliteDialect.Instance.Quote(t.Name);
        if (!exact && c.Indexed && t.Text == null)
        {
            // Values are ordered NULL, numbers, text, binary: the ends of the index tell which there are.
            string from = $"SELECT 1 FROM {table} AS t WHERE {Q(c)}";
            Value[] r = Row($"SELECT EXISTS ({from} IS NULL), EXISTS ({from} >= '' AND {Q(c)} < x''), EXISTS ({from} >= x'')");
            SqlKinds k = SqlKinds.Number | (r[0].I != 0 ? SqlKinds.Null : 0) | (r[1].I != 0 ? SqlKinds.Text : 0) | (r[2].I != 0 ? SqlKinds.Blob : 0);
            Checks.Add($"what {t.Name}.{c.Name} holds (by its index)");
            return _facts[(c, false)] = new(k & c.Kinds);
        }
        // One pass for all columns that may be asked for next.
        List<SqlColumn> all = [c, .. t.Columns.Where(x => x != c && alsoUsed.Contains(x.Name) && (x.Kinds & (x.Kinds - 1)) != 0 && (!x.Indexed || t.Text != null) && !_facts.ContainsKey((x, true)))];
        if (all.Count > 100) all.RemoveRange(100, all.Count - 100);
        var select = string.Join(", ", all.Select(x => $"max(typeof({Q(x)}) = 'null'), max(typeof({Q(x)}) = 'integer'), max(typeof({Q(x)}) = 'real'), max(typeof({Q(x)}) = 'text'), max(typeof({Q(x)}) = 'blob'), min({Q(x)}), max({Q(x)})"));
        string sql = t.Text == null ? $"SELECT {select} FROM {table} AS t" : $"WITH {SqliteDialect.Instance.Materialized("\"#q\"", SqlTranslator.Placeholder.Replace(t.Text, "?"))} SELECT {select} FROM \"#q\" AS t";
        Value[] v = Row(sql, t.Values);
        for (int i = 0; i < all.Count; i++)
        {
            bool Has(int j) => v[i * 7 + j] is { IsNil: false } x && x.I != 0;
            SqlKinds k = (Has(0) ? SqlKinds.Null : 0) | (Has(1) ? SqlKinds.Int : 0) | (Has(2) ? SqlKinds.Real : 0) | (Has(3) ? SqlKinds.Text : 0) | (Has(4) ? SqlKinds.Blob : 0);
            static double Number(Value x) => x.IsInteger ? x.I : x.IsFloat ? x.N : 0;
            _facts[(all[i], true)] = new(k, Number(v[i * 7 + 5]), Number(v[i * 7 + 6]));
        }
        Checks.Add($"what {t.Name}.{string.Join(", ", all.Select(x => x.Name))} hold{(all.Count == 1 ? "s" : "")} (reads the {(t.Text == null ? "table" : "rows")} once)");
        return _facts[(c, true)];
    }
}
