using Cameo.Runtime.Vm;

namespace Cameo.Runtime.Stdlib;

/// <summary>
/// LINQ-style operations on sequences, in two forms: plain functions added to <c>table</c>
/// (<c>table.sortby(t, key)</c>) and the chainable <c>Query</c>
/// (<c>Query.from(t):where(f):select(g):orderBy(k):toList()</c>). The functions of <c>table</c>
/// build their result at once. A <c>Query</c> is a plan: rows are pulled, and callbacks run, only
/// when something asks for them (see <see cref="LuaQuery"/>). None changes the sequence it was given.
/// </summary>
public static partial class QueryLib
{
    internal static void Open(LuaState L, bool files)
    {
        Table t = L.Globals.GetStr("table").AsTable;
        L.Register(t, "sortby", static (ref CallContext c) => Out(ref c, SortBy(c.L, c.CheckTable(0), c.CheckFunction(1), c[2].IsTruthy)));
        L.Register(t, "groupby", static (ref CallContext c) => Out(ref c, GroupBy(c.L, c.CheckTable(0), c.CheckFunction(1))));
        L.Register(t, "distinct", static (ref CallContext c) => Out(ref c, Distinct(c.L, c.CheckTable(0), c.IsNoneOrNil(1) ? default : c.CheckFunction(1))));
        L.Register(t, "partition", static (ref CallContext c) =>
        {
            Table src = c.CheckTable(0);
            Value fn = c.CheckFunction(1);
            Table yes = new(), no = new();
            for (int i = 1, n = src.Length; i <= n; i++)
            {
                Value v = src.GetInt(i);
                (c.L.Call1(fn, v, i).IsTruthy ? yes : no).Append(v);
            }
            return c.Return(Value.FromTable(yes), Value.FromTable(no));
        });
        L.Register(t, "flatmap", static (ref CallContext c) => Out(ref c, FlatMap(c.L, c.CheckTable(0), c.CheckFunction(1))));
        L.Register(t, "zip", static (ref CallContext c) =>
        {
            Table a = c.CheckTable(0), b = c.CheckTable(1);
            int n = Math.Min(a.Length, b.Length);
            var dst = new Table(n, 0);
            for (int i = 1; i <= n; i++)
            {
                var pair = new Table(2, 0);
                pair.Append(a.GetInt(i));
                pair.Append(b.GetInt(i));
                dst.Append(Value.FromTable(pair));
            }
            return Out(ref c, dst);
        });
        L.Register(t, "take", static (ref CallContext c) => Out(ref c, Take(c.CheckTable(0), c.CheckInt(1))));
        L.Register(t, "skip", static (ref CallContext c) => Out(ref c, Skip(c.CheckTable(0), c.CheckInt(1))));
        L.Register(t, "first", static (ref CallContext c) => c.Return(First(c.L, c.CheckTable(0), Pred(ref c, 1), last: false)));
        L.Register(t, "last", static (ref CallContext c) => c.Return(First(c.L, c.CheckTable(0), Pred(ref c, 1), last: true)));
        L.Register(t, "any", static (ref CallContext c) => c.Return(Count(c.L, c.CheckTable(0), Pred(ref c, 1), stopAtFirst: true) > 0));
        L.Register(t, "all", static (ref CallContext c) => c.Return(All(c.L, c.CheckTable(0), c.CheckFunction(1))));
        L.Register(t, "count", static (ref CallContext c) => c.Return(Count(c.L, c.CheckTable(0), Pred(ref c, 1), stopAtFirst: false)));
        L.Register(t, "sumby", static (ref CallContext c) => c.Return(Sum(c.L, c.CheckTable(0), c.CheckFunction(1))));
        L.Register(t, "minby", static (ref CallContext c) => c.Return(Extreme(c.L, c.CheckTable(0), c.CheckFunction(1), min: true)));
        L.Register(t, "maxby", static (ref CallContext c) => c.Return(Extreme(c.L, c.CheckTable(0), c.CheckFunction(1), min: false)));

        var q = Table.Library(40);
        L.Register(q, "from", static (ref CallContext c) => c.Return(Value.FromUserdata(LuaQuery.Over(c.L, Sequence(ref c, 0)))));
        // range(first, last [, step]): the integers from first to last
        L.Register(q, "range", static (ref CallContext c) =>
        {
            long first = c.CheckInt(0), last = c.CheckInt(1), step = c.OptInt(2, 1);
            if (step == 0) throw c.ArgError(2, "step must not be zero");
            return c.Return(Value.FromUserdata(LuaQuery.Over(c.L, new RangeSource(first, last, step))));
        });
        if (files) OpenFiles(L, q);

        // Steps: each gives a new query and reads nothing.
        L.RegisterInstance<LuaQuery>(q, "where", static (ref CallContext c) => Step(ref c, QueryOp.Where));
        L.RegisterInstance<LuaQuery>(q, "select", static (ref CallContext c) => Step(ref c, QueryOp.Select));
        L.RegisterInstance<LuaQuery>(q, "flatMap", static (ref CallContext c) => Step(ref c, QueryOp.FlatMap));
        L.RegisterInstance<LuaQuery>(q, "groupBy", static (ref CallContext c) => Step(ref c, QueryOp.GroupBy));
        L.RegisterInstance<LuaQuery>(q, "distinct", static (ref CallContext c) => Then(ref c, new(c.L, Self(ref c), QueryOp.Distinct) { Fn = Pred(ref c, 1) }));
        L.RegisterInstance<LuaQuery>(q, "orderBy", static (ref CallContext c) => Order(ref c, false, false));
        L.RegisterInstance<LuaQuery>(q, "orderByDescending", static (ref CallContext c) => Order(ref c, true, false));
        L.RegisterInstance<LuaQuery>(q, "thenBy", static (ref CallContext c) => Order(ref c, false, true));
        L.RegisterInstance<LuaQuery>(q, "thenByDescending", static (ref CallContext c) => Order(ref c, true, true));
        L.RegisterInstance<LuaQuery>(q, "take", static (ref CallContext c) => Then(ref c, new(c.L, Self(ref c), QueryOp.Take) { Count = Math.Max(0, c.CheckInt(1)) }));
        L.RegisterInstance<LuaQuery>(q, "skip", static (ref CallContext c) => Then(ref c, new(c.L, Self(ref c), QueryOp.Skip) { Count = Math.Max(0, c.CheckInt(1)) }));
        L.RegisterInstance<LuaQuery>(q, "reverse", static (ref CallContext c) => Then(ref c, new(c.L, Self(ref c), QueryOp.Reverse)));
        L.RegisterInstance<LuaQuery>(q, "concat", static (ref CallContext c) => Then(ref c, new(c.L, Self(ref c), QueryOp.Concat) { Other = LuaQuery.Over(c.L, Sequence(ref c, 1)) }));
        // join(other, key, otherKey, result): result(item, otherItem) for each pair with equal keys, in the order of this query, then of the other. A nil key matches nothing.
        L.RegisterInstance<LuaQuery>(q, "join", static (ref CallContext c) => Then(ref c, new(c.L, Self(ref c), QueryOp.Join)
            { Other = LuaQuery.Over(c.L, Sequence(ref c, 1)), Fn = c.CheckFunction(2), Fn2 = c.CheckFunction(3), Fn3 = c.CheckFunction(4) }));
        // inMemory(): the steps after it run in the VM, not in the database
        L.RegisterInstance<LuaQuery>(q, "inMemory", static (ref CallContext c) => Then(ref c, new(c.L, Self(ref c), QueryOp.InMemory)));
        // explain(): the SQL of a query on a database, and the steps that run in the VM
        L.RegisterInstance<LuaQuery>(q, "explain", static (ref CallContext c) => c.Return(LuaText.Encode(Self(ref c).Explain())));

        // Results: each of these pulls the rows.
        L.RegisterInstance<LuaQuery>(q, "toList", static (ref CallContext c) => c.Return(Value.FromUserdata(List(c.L, Self(ref c)))));
        // tryList(): the list, or nil and what went wrong
        L.RegisterInstance<LuaQuery>(q, "tryList", static (ref CallContext c) =>
        {
            LuaState L = c.L; LuaQuery self = Self(ref c);
            try { return c.Return(Value.FromUserdata(List(L, self)), Value.Nil); }
            catch (LuaException e) when (e.Value.O is Table t && ReferenceEquals(t.Metatable, L.MetaFor("DbError"))) { return c.Return(Value.Nil, e.Value); }
        });
        L.RegisterInstance<LuaQuery>(q, "toTable", static (ref CallContext c) => Out(ref c, Self(ref c).ToTable()));
        // toMap(key [, value]): a table from key(item) to item (or to value(item)); later items win
        L.RegisterInstance<LuaQuery>(q, "toMap", static (ref CallContext c) =>
        {
            LuaState L = c.L; LuaQuery self = Self(ref c); Value key = c.CheckFunction(1), val = Pred(ref c, 2);
            var dst = new Table(); int i = 0;
            foreach (Value item in self.Rows())
            {
                Value k = L.Call1(key, item, ++i);
                if (k.IsNil) throw new LuaException($"Query.toMap: the key function returned nil for item {i}");
                dst.Set(k, val.IsNil ? item : L.Call1(val, item, i));
            }
            return Out(ref c, dst);
        });
        L.RegisterInstance<LuaQuery>(q, "toDict", static (ref CallContext c) =>
        {
            LuaState L = c.L; LuaQuery self = Self(ref c); Value key = c.CheckFunction(1), val = Pred(ref c, 2);
            var dict = new LuaDict(L, 0); int i = 0;
            foreach (Value item in self.Rows())
            {
                Value k = LuaDict.NormalizeKey(L.Call1(key, item, ++i));
                dict.Entries[k] = val.IsNil ? item : L.Call1(val, item, i);
            }
            return c.Return(Value.FromUserdata(dict));
        });
        L.RegisterInstance<LuaQuery>(q, "first", static (ref CallContext c) => c.Return(Self(ref c).First(Pred(ref c, 1))));
        L.RegisterInstance<LuaQuery>(q, "last", static (ref CallContext c) => c.Return(Self(ref c).Last(Pred(ref c, 1))));
        L.RegisterInstance<LuaQuery>(q, "any", static (ref CallContext c) => c.Return(Self(ref c).Any(Pred(ref c, 1))));
        L.RegisterInstance<LuaQuery>(q, "all", static (ref CallContext c) => c.Return(Self(ref c).All(c.CheckFunction(1))));
        L.RegisterInstance<LuaQuery>(q, "count", static (ref CallContext c) => c.Return(Self(ref c).CountRows(Pred(ref c, 1))));
        L.RegisterInstance<LuaQuery>(q, "sum", static (ref CallContext c) => c.Return(Self(ref c).Sum(Pred(ref c, 1))));
        L.RegisterInstance<LuaQuery>(q, "min", static (ref CallContext c) => c.Return(Self(ref c).Extreme(Pred(ref c, 1), min: true)));
        L.RegisterInstance<LuaQuery>(q, "max", static (ref CallContext c) => c.Return(Self(ref c).Extreme(Pred(ref c, 1), min: false)));
        L.RegisterInstance<LuaQuery>(q, "contains", static (ref CallContext c) => c.Return(Self(ref c).Contains(c[1])));
        // aggregate(fn, initial): fn(accumulator, item) over the items, left to right
        L.RegisterInstance<LuaQuery>(q, "aggregate", static (ref CallContext c) =>
        {
            LuaState L = c.L; LuaQuery self = Self(ref c); Value fn = c.CheckFunction(1), acc = c[2]; int i = 0;
            foreach (Value item in self.Rows()) acc = L.Call1(fn, acc, item, ++i);
            return c.Return(acc);
        });
        L.RegisterInstance<LuaQuery>(q, "forEach", static (ref CallContext c) =>
        {
            LuaState L = c.L; LuaQuery self = Self(ref c); Value fn = c.CheckFunction(1); int i = 0;
            foreach (Value item in self.Rows()) L.Call1(fn, item, ++i);
            return c.Return();
        });

        Table mt = L.QueryMeta;
        mt.SetStr("__index", q);
        mt.SetStr("__name", "Query");
        L.Register(mt, "__len", static (ref CallContext c) => c.Return(Self(ref c).CountRows(default)));
        // The number of items only when nothing has to run to know it.
        L.Register(mt, "__tostring", static (ref CallContext c) => c.Return(Self(ref c).KnownCount is { } n ? $"Query({n} items)" : "Query"));
        L.Register(L.MetaFor("QueryReader"), "__close", static (ref CallContext c) => { (c[0].O as QueryReader)?.Close(); return c.Return(); });
        L.Globals.SetStr("Query", q);
        L.LoadedModules.SetStr("Query", q);
    }

    private static LuaQuery Self(ref CallContext c) => c[0].O as LuaQuery ?? throw c.TypeError(0, "Query");
    private static int Then(ref CallContext c, LuaQuery q) => c.Return(Value.FromUserdata(q));
    private static int Step(ref CallContext c, QueryOp op) => Then(ref c, new(c.L, Self(ref c), op) { Fn = c.CheckFunction(1) });
    private static int Order(ref CallContext c, bool descending, bool then)
    {
        LuaQuery self = Self(ref c); Value key = c.CheckFunction(1);
        if (then && self.Op != QueryOp.OrderBy) throw new LuaException("Query.thenBy: must directly follow orderBy, orderByDescending or thenBy");
        return Then(ref c, new(c.L, then ? self.Input : self, QueryOp.OrderBy) { Keys = then ? [.. self.Keys, (key, descending)] : [(key, descending)] });
    }
    private static LuaList List(LuaState L, LuaQuery q)
    {
        var list = new LuaList(L, q.KnownCount is { } n ? (int)Math.Min(n, 4096) : 0);
        foreach (Value v in q.Rows(SqlUse.Whole)) { list.Items.Add(v); if ((list.Items.Count & 1023) == 0) L.CheckArrayLength(list.Items.Count); }
        return list;
    }

    // A list or table is copied, so that later changes to it do not reach the query. A query stays as it is.
    private static QuerySource Sequence(ref CallContext c, int arg)
    {
        if (c[arg].O is LuaQuery q) return new PlanSource(q);
        if (c[arg].O is LuaList list) return new ItemsSource(list.Items.ToArray());
        Table src = c.CheckTable(arg); var items = new Value[src.Length];
        for (int i = 0; i < items.Length; i++) items[i] = src.GetInt(i + 1);
        return new ItemsSource(items);
    }

    // ------------------------------------------------------------------ plumbing

    private static int Out(ref CallContext c, Table t) => c.Return(Value.FromTable(t));
    private static Value Pred(ref CallContext c, int arg) => c.IsNoneOrNil(arg) ? default : c.CheckFunction(arg);

    // ------------------------------------------------------------------ operators

    private static Table Take(Table src, long count)
    {
        int n = (int)Math.Clamp(count, 0, src.Length);
        var dst = new Table(n, 0);
        for (int i = 1; i <= n; i++) dst.Append(src.GetInt(i));
        return dst;
    }

    private static Table Skip(Table src, long count)
    {
        int n = src.Length;
        var dst = new Table();
        for (long i = Math.Max(count, 0) + 1; i <= n; i++) dst.Append(src.GetInt(i));
        return dst;
    }

    private static Table FlatMap(LuaState L, Table src, Value fn)
    {
        var dst = new Table();
        for (int i = 1, n = src.Length; i <= n; i++)
        {
            Value inner = L.Call1(fn, src.GetInt(i), i);
            if (inner.IsNil) continue; // nothing for this item
            if (inner.O is LuaList list)
            {
                for (int j = 0; j < list.Items.Count; j++) dst.Append(list.Items[j]);
                continue;
            }
            Table t = inner.O is LuaQuery q ? q.ToTable() : inner.O as Table
                ?? throw new LuaException($"flatMap: the function returned a {LuaState.TypeNameOf(inner)} for item {i}, not a list");
            for (int j = 1, m = t.Length; j <= m; j++) dst.Append(t.GetInt(j));
        }
        return dst;
    }

    // A stable sort by key(item): items with equal keys keep their order. Keys are compared
    // with <, so they must all be numbers or all be strings (or have __lt).
    private static Table SortBy(LuaState L, Table src, Value keyFn, bool descending)
    {
        int n = src.Length;
        var keys = new Value[n];
        var order = new int[n];
        for (int i = 0; i < n; i++)
        {
            keys[i] = L.Call1(keyFn, src.GetInt(i + 1), i + 1);
            order[i] = i;
        }
        var scratch = new int[n];
        MergeSort(L, keys, order, scratch, 0, n, descending);
        var dst = new Table(n, 0);
        foreach (int i in order) dst.Append(src.GetInt(i + 1));
        return dst;
    }

    internal static void MergeSort(LuaState L, Value[] keys, int[] order, int[] scratch, int from, int to, bool descending)
    {
        if (to - from < 2) return;
        int mid = (from + to) >>> 1;
        MergeSort(L, keys, order, scratch, from, mid, descending);
        MergeSort(L, keys, order, scratch, mid, to, descending);
        int a = from, b = mid, k = from;
        while (a < mid && b < to)
        {
            // take from the right half only when it is strictly before the left: that keeps ties in order
            bool rightFirst = descending ? L.LessThan(keys[order[a]], keys[order[b]]) : L.LessThan(keys[order[b]], keys[order[a]]);
            scratch[k++] = rightFirst ? order[b++] : order[a++];
        }
        while (a < mid) scratch[k++] = order[a++];
        while (b < to) scratch[k++] = order[b++];
        Array.Copy(scratch, from, order, from, to - from);
    }

    // Items with a key not seen before, in order of first appearance.
    private static Table Distinct(LuaState L, Table src, Value keyFn)
    {
        var seen = new Table();
        var dst = new Table();
        for (int i = 1, n = src.Length; i <= n; i++)
        {
            Value item = src.GetInt(i);
            Value key = keyFn.IsNil ? item : L.Call1(keyFn, item, i);
            if (key.IsNil || (key.IsFloat && double.IsNaN(key.N))) { dst.Append(item); continue; } // cannot be table keys: never equal to anything
            if (!seen.Get(key).IsNil) continue;
            seen.Set(key, Value.True);
            dst.Append(item);
        }
        return dst;
    }

    // For `table.groupby`: a table from key to list of items, in order of first appearance.
    private static Table GroupBy(LuaState L, Table src, Value keyFn)
    {
        var byKey = new Table();
        for (int i = 1, n = src.Length; i <= n; i++)
        {
            Value item = src.GetInt(i);
            Value key = L.Call1(keyFn, item, i);
            if (key.IsNil || (key.IsFloat && double.IsNaN(key.N))) throw new LuaException($"groupBy: the key function returned {key} for item {i}");
            Value list = byKey.Get(key);
            if (list.IsNil)
            {
                list = Value.FromTable(new Table());
                byKey.Set(key, list);
            }
            list.AsTable.Append(item);
        }
        return byKey;
    }

    private static Value First(LuaState L, Table src, Value pred, bool last)
    {
        int n = src.Length;
        for (int k = 0; k < n; k++)
        {
            int i = last ? n - k : k + 1;
            Value v = src.GetInt(i);
            if (pred.IsNil || L.Call1(pred, v, i).IsTruthy) return v;
        }
        return default;
    }

    private static long Count(LuaState L, Table src, Value pred, bool stopAtFirst)
    {
        int n = src.Length;
        if (pred.IsNil) return n;
        long count = 0;
        for (int i = 1; i <= n; i++)
        {
            if (!L.Call1(pred, src.GetInt(i), i).IsTruthy) continue;
            count++;
            if (stopAtFirst) break;
        }
        return count;
    }

    private static bool All(LuaState L, Table src, Value pred)
    {
        for (int i = 1, n = src.Length; i <= n; i++)
            if (!L.Call1(pred, src.GetInt(i), i).IsTruthy) return false;
        return true;
    }

    // Sum of fn(item) (or of the items): an integer while everything is an integer, like `+`.
    private static Value Sum(LuaState L, Table src, Value fn)
    {
        Value acc = Value.FromInt(0);
        for (int i = 1, n = src.Length; i <= n; i++)
        {
            Value v = src.GetInt(i);
            acc = L.Arith(OpCode.Add, acc, fn.IsNil ? v : L.Call1(fn, v, i));
        }
        return acc;
    }

    // The item whose fn(item) (or the item itself) is smallest/largest; the first one on a tie; nil when empty.
    private static Value Extreme(LuaState L, Table src, Value fn, bool min)
    {
        Value best = default, bestKey = default;
        for (int i = 1, n = src.Length; i <= n; i++)
        {
            Value v = src.GetInt(i);
            Value key = fn.IsNil ? v : L.Call1(fn, v, i);
            if (i == 1 || (min ? L.LessThan(key, bestKey) : L.LessThan(bestKey, key))) { best = v; bestKey = key; }
        }
        return best;
    }
}
