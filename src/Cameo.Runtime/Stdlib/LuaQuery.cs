using Cameo.Runtime.Vm;

namespace Cameo.Runtime.Stdlib;

internal enum QueryOp { Source, Where, Select, FlatMap, OrderBy, Distinct, GroupBy, Take, Skip, Reverse, Concat, Join, InMemory }

/// <summary>Where the rows of a query come from. It can be read any number of times.</summary>
internal abstract class QuerySource
{
    internal abstract string Name { get; }
    /// <summary>The number of rows when it is known without reading.</summary>
    internal virtual long? Count => null;
    internal abstract IEnumerable<Value> Read(LuaState L);
}

internal sealed class ItemsSource(Value[] items) : QuerySource
{
    internal override string Name => $"{items.Length} items";
    internal override long? Count => items.Length;
    internal override IEnumerable<Value> Read(LuaState L) => items;
}

internal sealed class RangeSource(long first, long last, long step) : QuerySource
{
    internal override string Name => $"range({first}, {last}{(step == 1 ? "" : ", " + step)})";
    internal override long? Count
    {
        get
        {
            if (step > 0 ? first > last : first < last) return 0;
            UInt128 n = (UInt128)(step > 0 ? (Int128)last - first : (Int128)first - last) / (UInt128)Int128.Abs(step) + 1;
            return n > long.MaxValue ? null : (long)n;
        }
    }
    internal override IEnumerable<Value> Read(LuaState L)
    {
        for (long i = first; step > 0 ? i <= last : i >= last; i += step)
        {
            if (L.PollStep()) L.CheckAbortOrStep();
            yield return i;
            if (step > 0 ? i > long.MaxValue - step : i < long.MinValue - step) yield break;
        }
    }
}

/// <summary>Another query used as a source (<c>Query.from(query)</c>, the argument of <c>concat</c> and <c>join</c>).</summary>
internal sealed class PlanSource(LuaQuery query) : QuerySource
{
    internal LuaQuery Query => query;
    internal override string Name => "query";
    internal override long? Count => query.KnownCount;
    internal override IEnumerable<Value> Read(LuaState L) => query.Rows();
}

/// <summary>The rows a loop is reading. Closing it releases the source.</summary>
internal sealed class QueryReader(LuaState state, IEnumerator<Value> rows) : IUserdata
{
    public string TypeName => "QueryReader";
    public Table? Metatable { get => state.MetaFor("QueryReader"); set { } }
    internal void Close() => rows.Dispose();
}

/// <summary>
/// A query (userdata): a source and the steps applied to it. It is a plan and holds no rows. Every
/// result (<c>toList</c>, <c>first</c>, a <c>for</c> loop, ...) reads the source again and runs the
/// callbacks for as many rows as it needs. Steps on a database table that mean the same in SQL become
/// part of one statement (<see cref="SqlPlan"/>); the rest run here.
/// </summary>
public sealed class LuaQuery : IUserdata
{
    private readonly LuaState _state;
    internal readonly QuerySource? Source;
    internal readonly LuaQuery Input = null!;
    internal readonly QueryOp Op;
    /// <summary>The callback of the step. A join has the key of its input, the key of the other side and the result.</summary>
    internal Value Fn, Fn2, Fn3;
    internal (Value Key, bool Descending)[] Keys = [];
    internal long Count;
    internal LuaQuery? Other;

    internal LuaQuery(LuaState state, LuaQuery input, QueryOp op) { _state = state; Input = input; Op = op; }
    private LuaQuery(LuaState state, QuerySource source) { _state = state; Source = source; }
    internal static LuaQuery Over(LuaState state, QuerySource source) => source is PlanSource p ? p.Query : new(state, source);

    public string TypeName => "Query";
    public Table? Metatable { get => _state.QueryMeta; set { } }

    /// <summary>The number of rows when it is known without reading a row or running a callback.</summary>
    internal long? KnownCount => Op switch
    {
        QueryOp.Source => Source!.Count,
        QueryOp.Take => Input.KnownCount is { } n ? Math.Min(n, Count) : null,
        QueryOp.Skip => Input.KnownCount is { } n ? Math.Max(0, n - Count) : null,
        QueryOp.Reverse or QueryOp.InMemory => Input.KnownCount,
        QueryOp.Concat => Input.KnownCount is { } a && Other!.KnownCount is { } b ? a + b : null,
        _ => null,
    };

    /// <summary>The steps from the source to this query.</summary>
    internal List<LuaQuery> Chain()
    {
        var chain = new List<LuaQuery>();
        for (LuaQuery? q = this; q != null; q = q.Op == QueryOp.Source ? null : q.Input) chain.Add(q);
        chain.Reverse();
        return chain;
    }

    // ------------------------------------------------------------------ rows

    /// <summary>Reads the rows. They are produced one at a time; disposing the enumerator early releases the source.</summary>
    /// <remarks>Enumerate on the thread of the VM. A failure is a <see cref="LuaException"/>.</remarks>
    public IEnumerable<Value> Rows() => Rows(SqlUse.Loop);

    /// <summary>Rows for a result that runs no callback of its own while it reads.</summary>
    internal IEnumerable<Value> Rows(SqlUse use)
    {
        List<LuaQuery> chain = Chain();
        if (chain[0].Source is ISqlSource db) return RowsOf(db, chain, use);
        IEnumerable<Value> rows = chain[0].Source!.Read(_state);
        for (int i = 1; i < chain.Count; i++) rows = chain[i].Apply(rows);
        return rows;
    }

    // Planning and reading see one snapshot. It is released when the last row was read, on an error, and when the reader stops early.
    private IEnumerable<Value> RowsOf(ISqlSource db, List<LuaQuery> chain, SqlUse use)
    {
        using ISqlSession session = db.Begin(_state);
        SqlPlan plan = SqlPlan.Build(_state, session, chain, use);
        IEnumerable<Value> rows = plan.Read(_state, chain);
        for (int i = plan.Steps; i < chain.Count; i++) rows = chain[i].Apply(rows);
        foreach (Value v in rows) yield return v;
    }

    /// <summary>This step in memory.</summary>
    internal IEnumerable<Value> Apply(IEnumerable<Value> rows) => Op switch
    {
        QueryOp.Where => Where(rows),
        QueryOp.Select => Select(rows),
        QueryOp.FlatMap => FlatMap(rows),
        QueryOp.OrderBy => Sort(rows),
        QueryOp.Distinct => Distinct(rows),
        QueryOp.GroupBy => Group(rows),
        QueryOp.Take => TakeFirst(rows),
        QueryOp.Skip => SkipFirst(rows),
        QueryOp.Reverse => Backwards(rows),
        QueryOp.Concat => Append(rows),
        QueryOp.Join => Join(rows),
        _ => rows,
    };

    private IEnumerable<Value> Where(IEnumerable<Value> rows)
    {
        long i = 0;
        foreach (Value v in rows) if (_state.Call1(Fn, v, ++i).IsTruthy) yield return v;
    }

    private IEnumerable<Value> Select(IEnumerable<Value> rows)
    {
        long i = 0;
        foreach (Value item in rows)
        {
            Value v = _state.Call1(Fn, item, ++i);
            if (v.IsNil) throw new LuaException($"Query.select: the function returned nil for item {i} (a sequence cannot hold nil; use where to drop items)");
            yield return v;
        }
    }

    private IEnumerable<Value> FlatMap(IEnumerable<Value> rows)
    {
        long i = 0;
        foreach (Value item in rows)
        {
            Value inner = _state.Call1(Fn, item, ++i);
            if (inner.IsNil) continue; // nothing for this item
            if (inner.O is LuaList list) for (int j = 0; j < list.Items.Count; j++) yield return list.Items[j];
            else if (inner.O is LuaQuery q) foreach (Value v in q.Rows()) yield return v;
            else
            {
                Table t = inner.O as Table ?? throw new LuaException($"flatMap: the function returned a {LuaState.TypeNameOf(inner)} for item {i}, not a list");
                for (int j = 1, m = t.Length; j <= m; j++) yield return t.GetInt(j);
            }
        }
    }

    // A stable sort. Keys are compared with <, so they must all be numbers or all be strings (or have __lt).
    private IEnumerable<Value> Sort(IEnumerable<Value> rows)
    {
        Value[] items = Buffer(rows);
        var order = new int[items.Length];
        for (int i = 0; i < order.Length; i++) order[i] = i;
        var scratch = new int[items.Length];
        var keys = new Value[Keys.Length][];
        for (int k = 0; k < keys.Length; k++)
        {
            keys[k] = new Value[items.Length];
            for (int i = 0; i < items.Length; i++) keys[k][i] = _state.Call1(Keys[k].Key, items[i], i + 1);
        }
        // Sorting by the last key first makes every earlier key win over it.
        for (int k = keys.Length - 1; k >= 0; k--) QueryLib.MergeSort(_state, keys[k], order, scratch, 0, items.Length, Keys[k].Descending);
        foreach (int i in order) yield return items[i];
    }

    // Items with a key not seen before, in order of first appearance.
    private IEnumerable<Value> Distinct(IEnumerable<Value> rows)
    {
        var seen = new Table();
        long i = 0;
        foreach (Value item in rows)
        {
            i++;
            Value key = Fn.IsNil ? item : _state.Call1(Fn, item, i);
            if (Usable(key)) // others cannot be table keys: never equal to anything
            {
                if (!seen.Get(key).IsNil) continue;
                seen.Set(key, Value.True);
            }
            yield return item;
        }
    }

    // {key=, items=} records in order of first appearance.
    private IEnumerable<Value> Group(IEnumerable<Value> rows)
    {
        var byKey = new Table();
        var groups = new List<Value>();
        long i = 0;
        foreach (Value item in rows)
        {
            Value key = _state.Call1(Fn, item, ++i);
            if (!Usable(key)) throw new LuaException($"groupBy: the key function returned {key} for item {i}");
            Value list = byKey.Get(key);
            if (list.IsNil)
            {
                list = Value.FromTable(new Table());
                byKey.Set(key, list);
                var g = new Table(0, 2);
                g.SetStr("key", key);
                g.SetStr("items", list);
                groups.Add(Value.FromTable(g));
            }
            list.AsTable.Append(item);
        }
        foreach (Value g in groups) yield return g;
    }

    private static bool Usable(in Value key) => !key.IsNil && !(key.IsFloat && double.IsNaN(key.N));

    private IEnumerable<Value> TakeFirst(IEnumerable<Value> rows)
    {
        long left = Count;
        if (left == 0) yield break;
        foreach (Value v in rows)
        {
            yield return v;
            if (--left == 0) yield break; // the next row is not asked for
        }
    }

    private IEnumerable<Value> SkipFirst(IEnumerable<Value> rows)
    {
        long left = Count;
        foreach (Value v in rows) if (left > 0) left--; else yield return v;
    }

    private IEnumerable<Value> Backwards(IEnumerable<Value> rows)
    {
        Value[] items = Buffer(rows);
        for (int i = items.Length - 1; i >= 0; i--) yield return items[i];
    }

    private IEnumerable<Value> Append(IEnumerable<Value> rows)
    {
        foreach (Value v in rows) yield return v;
        foreach (Value v in Other!.Rows()) yield return v;
    }

    private IEnumerable<Value> Join(IEnumerable<Value> rows)
    {
        var byKey = new Table();
        long n = 0;
        foreach (Value right in Other!.Rows())
        {
            Value key = _state.Call1(Fn2, right, ++n);
            if (!Usable(key)) continue;
            if (byKey.Get(key).O is not Table same) byKey.Set(key, Value.FromTable(same = new Table()));
            same.Append(right);
        }
        long i = 0;
        foreach (Value left in rows)
        {
            Value key = _state.Call1(Fn, left, ++i);
            if (!Usable(key) || byKey.Get(key).O is not Table same) continue;
            for (int j = 1, m = same.Length; j <= m; j++)
            {
                Value v = _state.Call1(Fn3, left, same.GetInt(j));
                if (v.IsNil) throw new LuaException($"Query.join: the function returned nil for item {i} (a sequence cannot hold nil; use where to drop items)");
                yield return v;
            }
        }
    }

    private Value[] Buffer(IEnumerable<Value> rows)
    {
        var items = new List<Value>();
        foreach (Value v in rows)
        {
            items.Add(v);
            if ((items.Count & 1023) == 0) _state.CheckArrayLength(items.Count);
        }
        return items.ToArray();
    }

    // ------------------------------------------------------------------ results

    // This query with one more step, for results that a database can compute from it.
    private LuaQuery With(QueryOp op, Value fn = default) => new(_state, this, op) { Fn = fn };
    private LuaQuery Matching(in Value pred) => pred.IsNil ? this : With(QueryOp.Where, pred);

    // The result computed by the database, when all steps and the result itself can be.
    private bool TrySql(SqlResult result, out Value value)
    {
        value = default;
        List<LuaQuery> chain = Chain();
        if (chain[0].Source is not ISqlSource db) return false;
        using ISqlSession session = db.Begin(_state);
        return SqlPlan.TryResult(_state, session, chain, result, out value);
    }

    // The only row of a query, when the database can do all of it.
    private bool TryRow(out Value value)
    {
        value = default;
        List<LuaQuery> chain = new LuaQuery(_state, this, QueryOp.Take) { Count = 1 }.Chain();
        if (chain[0].Source is not ISqlSource db) return false;
        using ISqlSession session = db.Begin(_state);
        SqlPlan plan = SqlPlan.Build(_state, session, chain, SqlUse.Whole);
        if (plan.Steps < chain.Count) return false;
        foreach (Value v in plan.Read(_state, chain)) value = v;
        return true;
    }

    internal Table ToTable()
    {
        var t = new Table();
        foreach (Value v in Rows(SqlUse.Whole)) { t.Append(v); if ((t.Length & 1023) == 0) _state.CheckArrayLength(t.Length); }
        return t;
    }

    internal Value First(in Value pred)
    {
        foreach (Value v in new LuaQuery(_state, Matching(pred), QueryOp.Take) { Count = 1 }.Rows(SqlUse.Whole)) return v;
        return default;
    }

    internal Value Last(Value pred)
    {
        if (With(QueryOp.Reverse).Matching(pred).TryRow(out Value found)) return found;
        Value[] items = Buffer(Rows());
        for (int i = items.Length; i > 0; i--) if (pred.IsNil || _state.Call1(pred, items[i - 1], i).IsTruthy) return items[i - 1];
        return default;
    }

    internal bool Any(in Value pred)
    {
        LuaQuery q = Matching(pred);
        if (q.KnownCount is { } n) return n > 0;
        if (q.TrySql(SqlResult.Any, out Value v)) return v.IsTruthy;
        foreach (Value _ in q.Rows()) return true;
        return false;
    }

    internal bool All(Value pred)
    {
        if (new LuaQuery(_state, this, QueryOp.Where) { Fn = pred, Negated = true } is var failing && failing.TrySql(SqlResult.Any, out Value v)) return !v.IsTruthy;
        long i = 0;
        foreach (Value item in Rows()) if (!_state.Call1(pred, item, ++i).IsTruthy) return false;
        return true;
    }
    /// <summary>On a <c>where</c> used to compute <c>all</c>: keeps the rows for which the callback is false.</summary>
    internal bool Negated;

    internal long CountRows(in Value pred)
    {
        LuaQuery q = Matching(pred);
        if (q.KnownCount is { } n) return n;
        if (q.TrySql(SqlResult.Count, out Value v)) return v.I;
        long count = 0;
        foreach (Value _ in q.Rows()) count++;
        return count;
    }

    // Sum of fn(item) (or of the items): an integer while everything is an integer, like `+`.
    internal Value Sum(Value fn)
    {
        if ((fn.IsNil ? this : With(QueryOp.Select, fn)).TrySql(SqlResult.Sum, out Value sum)) return sum;
        Value acc = Value.FromInt(0);
        long i = 0;
        foreach (Value v in Rows()) acc = _state.Arith(OpCode.Add, acc, fn.IsNil ? v : _state.Call1(fn, v, ++i));
        return acc;
    }

    // The item whose fn(item) (or the item itself) is smallest/largest; the first one on a tie; nil when empty.
    internal Value Extreme(Value fn, bool min)
    {
        if (new LuaQuery(_state, this, QueryOp.OrderBy) { Keys = [(fn, !min)] }.TryRow(out Value found)) return found;
        Value best = default, bestKey = default;
        long i = 0;
        foreach (Value v in Rows())
        {
            Value key = fn.IsNil ? v : _state.Call1(fn, v, ++i);
            if (best.IsNil || (min ? _state.LessThan(key, bestKey) : _state.LessThan(bestKey, key))) { best = v; bestKey = key; }
        }
        return best;
    }

    internal bool Contains(Value item)
    {
        foreach (Value v in Rows()) if (_state.Equals(v, item)) return true;
        return false;
    }

    // ------------------------------------------------------------------ explain

    internal string Explain()
    {
        List<LuaQuery> chain = Chain();
        var text = new System.Text.StringBuilder();
        int done = 1;
        if (chain[0].Source is ISqlSource db)
        {
            using ISqlSession session = db.Begin(_state);
            SqlPlan plan = SqlPlan.Build(_state, session, chain, SqlUse.Whole);
            plan.Describe(text);
            done = plan.Steps;
        }
        else text.Append("source: ").Append(chain[0].Source!.Name).Append('\n');
        text.Append("in memory: ").Append(done == chain.Count ? "nothing" : string.Join(", ", chain.Skip(done).Select(q => q.Title))).Append('\n');
        return text.ToString();
    }

    internal string Title => Op switch
    {
        QueryOp.Where => "where", QueryOp.Select => "select", QueryOp.FlatMap => "flatMap", QueryOp.OrderBy => Keys.Length > 1 ? "orderBy + thenBy" : "orderBy",
        QueryOp.Distinct => "distinct", QueryOp.GroupBy => "groupBy", QueryOp.Take => $"take({Count})", QueryOp.Skip => $"skip({Count})", QueryOp.Reverse => "reverse",
        QueryOp.Concat => "concat", QueryOp.Join => "join", QueryOp.InMemory => "inMemory", _ => "source",
    };
}
