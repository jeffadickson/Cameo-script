using System.Text;
using Cameo.Runtime.Compiler;
using Cameo.Runtime.Syntax;
using Cameo.Runtime.Types;
using Cameo.Runtime.Vm;

namespace Cameo.Runtime.Stdlib;

/// <summary>A query on a database, planned: the first <see cref="Steps"/> steps are one SQL statement, the others run in memory.</summary>
internal sealed class SqlPlan
{
    private readonly ISqlSession _db;
    private readonly string _sql;
    private readonly List<Value> _values;
    private readonly Func<ISqlRows, Value> _item;
    private readonly string? _reason;
    /// <summary>How many steps of the chain the statement covers, with the source.</summary>
    internal int Steps { get; }
    private SqlPlan(ISqlSession db, int steps, (string, List<Value>, Func<ISqlRows, Value>) rows, string? reason) { _db = db; Steps = steps; (_sql, _values, _item) = rows; _reason = reason; }

    /// <summary>Plans the longest prefix of the chain that means the same in SQL.</summary>
    internal static SqlPlan Build(LuaState L, ISqlSession db, List<LuaQuery> chain, SqlUse use, int most = int.MaxValue)
    {
        SqlTable table = Prepare(L, db, chain, out HashSet<string> names);
        for (bool allow = use == SqlUse.Whole; ; allow = false)
        {
            SqlTranslator t = new(L, db, allow, names) { Database = ((ISqlSource)chain[0].Source!).Database };
            SqlTranslator.Relation? now = null, best = null;
            int steps = 1;
            string? reason = table.Closed;
            // A statement as written gives its rows at once; numbering them first would only cost time when nothing but the first rows are wanted.
            if (reason == null && table.Text != null && chain.Skip(1).All(q => q.Op is QueryOp.Take or QueryOp.Skip)) most = 1;
            if (reason == null)
            {
                now = best = t.Base(table);
                for (int i = 1; i < chain.Count && i < most; i++)
                {
                    try { now = t.Step(now, chain[i]); }
                    catch (NotSqlException e) { reason = $"{chain[i].Title}: {e.Message}"; break; }
                    if (now.Readable) { best = now; steps = i + 1; }
                    else if (i == chain.Count - 1) reason = "groupBy: the items of the groups are needed";
                }
            }
            // Callbacks that run between two rows can change what a condition captured.
            if (allow && t.UsedVolatile && steps < chain.Count) continue;
            return new(db, steps, steps == 1 ? t.AsWritten(table) : t.Rows(best!), steps == chain.Count ? null : reason);
        }
    }

    /// <summary>A result computed by the database, or false when a step or the result has to run in memory.</summary>
    internal static bool TryResult(LuaState L, ISqlSession db, List<LuaQuery> chain, SqlResult result, out Value value)
    {
        value = default;
        SqlTable table = Prepare(L, db, chain, out HashSet<string> names);
        if (table.Closed != null) return false;
        try
        {
            SqlTranslator t = new(L, db, true, names) { Database = ((ISqlSource)chain[0].Source!).Database };
            SqlTranslator.Relation r = t.Base(table);
            for (int i = 1; i < chain.Count; i++) r = t.Step(r, chain[i]);
            var (sql, values) = t.Result(r, result);
            using ISqlRows rows = db.Open(sql, values);
            if (!rows.Next()) return false;
            value = rows.Get(0, truth: result == SqlResult.Any);
            return true;
        }
        catch (NotSqlException) { return false; }
        catch (SqlOverflowException) { return false; }
    }

    /// <summary>The rows of the statement. If a sum leaves 64 bits on the way, the rest comes from the same steps in memory.</summary>
    internal IEnumerable<Value> Read(LuaState L, List<LuaQuery> chain)
    {
        long given = 0;
        using (ISqlRows rows = _db.Open(_sql, _values))
            while (true)
            {
                Value v;
                try { if (!rows.Next()) yield break; v = _item(rows); }
                catch (SqlOverflowException) { break; }
                given++;
                yield return v;
            }
        SqlPlan plain = Build(L, _db, chain, SqlUse.Loop, most: 1);
        IEnumerable<Value> again = plain.Read(L, chain);
        for (int i = 1; i < Steps; i++) again = chain[i].Apply(again);
        foreach (Value v in again) if (given > 0) given--; else yield return v;
    }

    internal void Describe(StringBuilder text)
    {
        text.Append("SQL: ").Append(_sql).Append('\n');
        for (int i = 0; i < _values.Count; i++) text.Append(i == 0 ? "values: " : ", ").Append(_db.Dialect.Parameter(i + 1)).Append(" = ").Append(Show(_values[i])).Append(i == _values.Count - 1 ? "\n" : "");
        foreach (string check in _db.Checks) text.Append("checked first: ").Append(check).Append('\n');
        if (_reason != null) text.Append("because of ").Append(_reason).Append('\n');
    }
    private static string Show(in Value v)
    {
        if (!v.IsString) return v.ToString();
        string s = LuaText.Decode(v.AsString);
        return $"'{(s.Length > 60 ? s[..60] + "…" : s).Replace("\n", "\\n")}'";
    }

    // ------------------------------------------------------------------ columns named in callbacks

    // Describes the source and refuses columns that it does not have, whichever way the steps run.
    private static SqlTable Prepare(LuaState L, ISqlSession db, List<LuaQuery> chain, out HashSet<string> names)
    {
        var source = (ISqlSource)chain[0].Source!;
        SqlTable table = source.Describe(db);
        names = [];
        bool rows = true;
        foreach (LuaQuery q in chain.Skip(1))
        {
            foreach (Value fn in q.Op == QueryOp.OrderBy ? q.Keys.Select(k => k.Key) : [q.Fn, q.Fn3])
                if (SqlTranslator.SourceOf(fn) is var (body, e))
                    if (rows) Columns(L, table, source, body, e, names); else Collect(e, names);
            if (q.Op is QueryOp.Select or QueryOp.FlatMap or QueryOp.GroupBy or QueryOp.Join or QueryOp.Concat) rows = false;
        }
        return table;
    }

    private static void Columns(LuaState L, SqlTable table, ISqlSource source, FunctionBody body, Expr e, HashSet<string> names)
    {
        if (body.Params.Count == 0) return;
        object? row = body.Params[0].Symbol;
        if (row is LocalSym { Reassigned: true }) return;
        foreach (Expr x in All(e))
        {
            if (x is not IndexExpr { Key: StringExpr { Value: var key } } ix) continue;
            names.Add(LuaText.Decode(key));
            Expr of = ix.Object;
            while (of is ParenExpr or CastExpr) of = of is ParenExpr p ? p.Inner : ((CastExpr)of).Inner;
            if (of is not NameExpr { Symbol: { } sym } || !ReferenceEquals(sym, row)) continue;
            string name = LuaText.Decode(key);
            if (table.Columns.Any(c => c.Name == name)) continue;
            throw SqlErrors.Make(L, "invalid", $"{(table.Text == null ? $"table {table.Name}" : "the statement")} has no column '{name}'{SqlErrors.Near(name, table.Columns.Select(c => c.Name))}", table.Name);
        }
    }
    private static void Collect(Expr e, HashSet<string> names) { foreach (Expr x in All(e)) if (x is IndexExpr { Key: StringExpr { Value: var key } }) names.Add(LuaText.Decode(key)); }

    private static IEnumerable<Expr> All(Expr root)
    {
        var open = new Stack<Expr>([root]);
        while (open.TryPop(out Expr? e))
        {
            yield return e;
            foreach (Expr c in AstWalk.Children(e)) open.Push(c);
            if (e is FunctionExpr f && SqlTranslator.Single(f.Body) is { } inner) open.Push(inner);
        }
    }
}

/// <summary>Database errors as values (<c>DbError</c>).</summary>
internal static class SqlErrors
{
    internal static LuaException Make(LuaState L, string kind, string message, string target)
    {
        var t = new Table(0, 3);
        t.SetStr("kind", kind);
        t.SetStr("message", LuaText.Encode(message));
        t.SetStr("target", LuaText.Encode(target));
        t.Metatable = L.MetaFor("DbError");
        return new LuaException(Value.FromTable(t), traced: false);
    }

    /// <summary>", did you mean 'x'?" for the closest name, or a list of the names, or nothing.</summary>
    internal static string Near(string name, IEnumerable<string> known)
    {
        string[] all = known.ToArray();
        string? best = all.FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
        int least = Math.Max(1, name.Length / 3) + 1;
        if (best == null) foreach (string k in all) { int d = Distance(name.ToLowerInvariant(), k.ToLowerInvariant(), least); if (d < least) { least = d; best = k; } }
        return best != null ? $", did you mean '{best}'?" : all.Length is > 0 and <= 12 ? $" (there are: {string.Join(", ", all)})" : "";
    }

    private static int Distance(string a, string b, int limit)
    {
        if (Math.Abs(a.Length - b.Length) >= limit || a.Length > 200 || b.Length > 200) return limit;
        // Insertions, deletions, replacements and swapped neighbours.
        int[] before = [], row = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) row[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            var next = new int[b.Length + 1];
            next[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                next[j] = Math.Min(Math.Min(row[j], next[j - 1]) + 1, row[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1]) next[j] = Math.Min(next[j], before[j - 2] + 1);
            }
            (before, row) = (row, next);
        }
        return row[b.Length];
    }
}
