using System.Collections.Immutable;
using System.Text;
using Cameo.Runtime.Compiler;
using Cameo.Runtime.Syntax;
using Cameo.Runtime.Vm;

namespace Cameo.Runtime.Stdlib;

/// <summary>A step whose meaning in SQL is not proven to be the same. It runs in memory.</summary>
internal sealed class NotSqlException(string reason) : Exception(reason);

/// <summary>A scalar SQL expression and what is known about its value.</summary>
internal sealed record SqlExpr(string Sql, SqlKinds Kinds)
{
    internal SqlAffinity Affinity;
    internal bool Binary = true;
    /// <summary>The column it is, for facts about the stored values.</summary>
    internal (SqlTable Table, SqlColumn Column)? Origin;
    internal double Low = double.NegativeInfinity, High = double.PositiveInfinity;
    internal bool IsValue;
    internal Value Value;
}

/// <summary>
/// Turns the steps of a query into one statement. A step is accepted only when the result is the same as
/// running its callback in the VM: same rows, same order, same values, and no error that SQL would hide.
/// Where that depends on the data (a NULL that would be an error in <c>&lt;</c>, text in a number column),
/// the data is checked in the same snapshot (<see cref="ISqlSession.Facts"/>). Callbacks are read from
/// their syntax tree, never run.
/// </summary>
internal sealed class SqlTranslator(LuaState L, ISqlSession db, bool allowVolatile, IReadOnlySet<string> names)
{
    private const double Exact = 1L << 53, Whole = 1L << 62;
    // Not 1 and 0: a bare number in GROUP BY or ORDER BY names a column.
    private const string Items = "items", Yes = "(1 = 1)", Never = "(1 = 0)";
    private readonly ISqlDialect _d = db.Dialect;
    private readonly List<Value> _values = [];
    private readonly List<string> _with = [];
    private int _aliases;
    /// <summary>The database of the query. A join needs both sides from it.</summary>
    internal required object Database { get; init; }
    /// <summary>True once a captured value that a loop body could change was used.</summary>
    internal bool UsedVolatile;

    // ------------------------------------------------------------------ shapes and relations

    internal abstract record Shape;
    /// <summary>A table with fields. <see cref="Origin"/> rows know all their columns; other records give nil for an unknown field.</summary>
    internal sealed record Fields(ImmutableArray<(string Name, SqlExpr Value)> All) : Shape;
    internal sealed record Scalar(SqlExpr Value) : Shape;
    internal sealed record Group(SqlExpr Key, Shape Item) : Shape;

    /// <summary>One SELECT under construction.</summary>
    internal sealed record Relation(string From, Shape Shape)
    {
        internal ImmutableArray<string> Where = [], Having = [];
        internal string? GroupBy;
        /// <summary>Order of the rows. It never ends in a tie.</summary>
        internal ImmutableArray<(string Sql, bool Descending)> Order = [];
        internal long? Limit;
        internal long Offset;
        internal ImmutableHashSet<string> NotNull = [];
        /// <summary>Nothing but a table or a parenthesis: can be joined as it is.</summary>
        internal bool Simple = true;
        internal bool Cut => Limit != null || Offset > 0;
        /// <summary>The rows can be handed to the script.</summary>
        internal bool Readable => Shape is not Group;
    }

    private static NotSqlException No(string reason) => new(reason);
    private string Bind(in Value v) { _values.Add(v); return $"\u0001{_values.Count - 1}\u0002"; }

    internal Relation Base(SqlTable t)
    {
        string alias = "t" + _aliases++, from;
        ImmutableArray<(string, bool)> order;
        if (t.Text == null) { from = $"{_d.Quote(t.Name)} AS {alias}"; order = [.. t.Key.Select(k => ($"{alias}.{k}", false))]; }
        else
        {
            // Computed once, on its own, and numbered as it comes: what is built on it cannot change which rows it gives or their order.
            string q = _d.Quote("#q" + _with.Count); // a name the statement does not use
            _with.Add(_d.Materialized(q, t.Text.Contains('\u0001') ? Rebase(t) : t.Text));
            from = $"(SELECT *, row_number() OVER () AS {_d.Quote("#")} FROM {q}) AS {alias}";
            order = [($"{alias}.{_d.Quote("#")}", false)];
        }
        return new(from, new Fields([.. t.Columns.Select(c => (c.Name, new SqlExpr($"{alias}.{_d.Quote(c.Name)}", c.Kinds) { Affinity = c.Affinity, Binary = c.Binary, Origin = (t, c) }))])) { Order = order };
    }
    /// <summary>The source alone: a table in its own order, or a statement exactly as it was given.</summary>
    internal (string, List<Value>, Func<ISqlRows, Value>) AsWritten(SqlTable t)
    {
        if (t.Text == null && t.Closed == null) return Rows(Base(t));
        string sql = t.Text == null ? $"SELECT * FROM {_d.Quote(t.Name)}" : Rebase(t);
        var names = t.Columns.Select(c => Value.FromString(LuaText.Encode(c.Name))).ToArray();
        var (text, values) = Finish(sql);
        return (text, values, row =>
        {
            var item = new Table(0, names.Length);
            for (int i = 0; i < names.Length; i++) item.Set(names[i], row.Get(i, false));
            return Value.FromTable(item);
        });
    }
    private string Rebase(SqlTable t)
    {
        int at = _values.Count;
        _values.AddRange(t.Values);
        return Placeholder.Replace(t.Text!, m => $"\u0001{int.Parse(m.Groups[1].ValueSpan) + at}\u0002");
    }
    internal static readonly System.Text.RegularExpressions.Regex Placeholder = new("\u0001([0-9]+)\u0002");

    // The relation as a subquery, so that a step can apply to its finished rows. With `number`, its order becomes one column.
    private Relation Wrap(Relation r, bool number = false, string? extra = null)
    {
        var select = new List<string>();
        SqlExpr Export(SqlExpr e, string alias)
        {
            if (e.IsValue) return e;
            string c = "c" + select.Count;
            select.Add($"{e.Sql} AS {c}");
            SqlKinds k = r.NotNull.Contains(e.Sql) ? e.Kinds & ~SqlKinds.Null : e.Kinds;
            return e with { Sql = $"{alias}.{c}", Kinds = k };
        }
        string t = "t" + _aliases++;
        var known = r.NotNull;
        Shape shape = Map(r.Shape, e => Export(e, t));
        ImmutableArray<(string, bool)> order;
        if (number) { select.Add($"row_number() OVER (ORDER BY {OrderText(r)}) AS o0"); order = [(t + ".o0", false)]; }
        else order = [.. r.Order.Select((o, i) => { select.Add($"{o.Sql} AS o{i}"); return ($"{t}.o{i}", o.Descending); })];
        if (extra != null) select.Add(extra);
        // Facts from earlier conditions stay true for the exported columns: they are part of the kinds now.
        return new($"({Text(r, select, ordered: r.Cut)}) AS {t}", shape) { Order = order };
    }

    private static Shape Map(Shape s, Func<SqlExpr, SqlExpr> f) => s switch
    {
        Fields x => new Fields([.. x.All.Select(p => (p.Name, f(p.Value)))]),
        Scalar x => new Scalar(f(x.Value)),
        Group x => new Group(f(x.Key), Map(x.Item, f)),
        _ => s,
    };

    private Relation Flat(Relation r) => r.Cut || r.GroupBy != null ? Wrap(r) : r;
    private static string OrderText(Relation r) => string.Join(", ", r.Order.Select(o => o.Descending ? o.Sql + " DESC" : o.Sql));

    private string Text(Relation r, IEnumerable<string> select, bool ordered)
    {
        var s = new StringBuilder("SELECT ").AppendJoin(", ", select).Append(" FROM ").Append(r.From);
        if (r.Where.Length > 0) s.Append(" WHERE ").AppendJoin(" AND ", r.Where);
        if (r.GroupBy != null) s.Append(" GROUP BY ").Append(r.GroupBy);
        if (r.Having.Length > 0) s.Append(" HAVING ").AppendJoin(" AND ", r.Having);
        if (ordered && r.Order.Length > 0) s.Append(" ORDER BY ").Append(OrderText(r));
        if (r.Cut) s.Append(' ').Append(_d.Limit(r.Limit is { } n ? Bind(n) : null, r.Offset > 0 ? Bind(r.Offset) : null));
        return s.ToString();
    }

    /// <summary>The finished statement: placeholders numbered in the order in which they appear.</summary>
    internal (string Sql, List<Value> Values) Finish(string sql)
    {
        if (_with.Count > 0) sql = $"WITH {string.Join(", ", _with)} {sql}";
        var used = new List<Value>();
        var number = new Dictionary<int, int>();
        sql = Placeholder.Replace(sql, m =>
        {
            int i = int.Parse(m.Groups[1].ValueSpan);
            if (!number.TryGetValue(i, out int n)) { used.Add(_values[i]); number[i] = n = used.Count; }
            return _d.Parameter(n);
        });
        return (sql, used);
    }

    /// <summary>The statement for the rows, and how to build an item from a row.</summary>
    internal (string Sql, List<Value> Values, Func<ISqlRows, Value> Item) Rows(Relation r)
    {
        var select = new List<string>();
        Func<ISqlRows, Value> item;
        Func<ISqlRows, Value> Column(SqlExpr e)
        {
            if (e.IsValue) { Value v = e.Value; return _ => v; }
            int i = select.Count;
            bool truth = (e.Kinds & SqlKinds.Bool) != 0;
            select.Add(e.Sql);
            return row => row.Get(i, truth);
        }
        if (r.Shape is Scalar s) item = Column(s.Value);
        else
        {
            var all = ((Fields)r.Shape).All.Select(f => (Value.FromString(LuaText.Encode(f.Name)), Column(f.Value))).ToArray();
            item = row =>
            {
                var t = new Table(0, all.Length);
                foreach (var (name, get) in all) t.Set(name, get(row));
                return Value.FromTable(t);
            };
        }
        if (select.Count == 0) select.Add("1");
        var (sql, values) = Finish(Text(r, select, ordered: true));
        return (sql, values, item);
    }

    internal (string Sql, List<Value> Values) Result(Relation r, SqlResult result)
    {
        if (result == SqlResult.Any) return Finish($"SELECT EXISTS ({Text(r, ["1"], ordered: false)})");
        if (result == SqlResult.Count) return Finish(r.Cut || r.GroupBy != null ? $"SELECT count(*) FROM ({Text(r, ["1"], ordered: false)}) AS n" : Text(r, ["count(*)"], ordered: false));
        r = Flat(r);
        if (r.Shape is not Scalar s) throw No("sum of rows that are not numbers");
        SqlExpr x = Need(s.Value, SqlKinds.Int, r.NotNull, "sum", "is not always an integer (SQL adds real numbers in another order)");
        return Finish(Text(r, [$"coalesce(sum({x.Sql}), 0)"], ordered: false));
    }

    // ------------------------------------------------------------------ steps

    internal Relation Step(Relation r, LuaQuery q)
    {
        switch (q.Op)
        {
            case QueryOp.Where:
                {
                    bool having = r.Shape is Group;
                    if (!having || r.Cut) { if (having) throw No("where on groups after take or skip"); r = Flat(r); }
                    var f = Lambda(q.Fn, 1);
                    Truth t = Condition(f.Body, f.With(r.Shape), r.NotNull);
                    string sql = q.Negated ? "NOT " + t.Sql : t.Sql;
                    r = r with { NotNull = r.NotNull.Union(q.Negated ? t.IfFalse : t.IfTrue), Simple = false };
                    return having ? r with { Having = r.Having.Add(sql) } : r with { Where = r.Where.Add(sql) };
                }
            case QueryOp.Select:
                {
                    var f = Lambda(q.Fn, 1);
                    Shape shape = Build(f.Body, f.With(r.Shape), r.NotNull);
                    if (shape is Scalar s) shape = new Scalar(Need(s.Value, SqlKinds.Any & ~SqlKinds.Null | SqlKinds.Bool, r.NotNull, "select", "can be nil"));
                    return r with { Shape = shape };
                }
            case QueryOp.OrderBy:
                {
                    if (r.Cut) r = r.Shape is Group ? throw No("orderBy on groups after take or skip") : Wrap(r);
                    var order = new List<(string, bool)>();
                    foreach (var (key, descending) in q.Keys)
                    {
                        SqlExpr k;
                        if (key.IsNil) k = r.Shape is Scalar own ? own.Value : throw No("the items are not numbers or text");
                        else { var f = Lambda(key, 1); k = Expression(f.Body, f.With(r.Shape), r.NotNull); }
                        k = Sortable(k, r.NotNull, "orderBy");
                        if (!k.IsValue) order.Add((Text(k), descending));
                    }
                    return r with { Order = [.. order, .. r.Order], Simple = false };
                }
            case QueryOp.Take: return r with { Limit = Math.Min(r.Limit ?? long.MaxValue, q.Count), Simple = false };
            case QueryOp.Skip:
                if (q.Count > long.MaxValue - r.Offset) throw No("skip is too large");
                return r with { Offset = r.Offset + q.Count, Limit = r.Limit is { } l ? Math.Max(0, l - q.Count) : null, Simple = false };
            case QueryOp.Reverse:
                if (r.Cut) r = r.Shape is Group ? throw No("reverse on groups after take or skip") : Wrap(r);
                return r with { Order = [.. r.Order.Select(o => (o.Sql, !o.Descending))], Simple = false };
            case QueryOp.Distinct: return Distinct(r, q);
            case QueryOp.GroupBy:
                {
                    if (r.Shape is Group) throw No("groupBy on groups");
                    r = OneOrder(Flat(r));
                    var f = Lambda(q.Fn, 1);
                    SqlExpr key = Representative(Expression(f.Body, f.With(r.Shape), r.NotNull), r.NotNull, "groupBy");
                    return r with { Shape = new Group(key, r.Shape), GroupBy = Text(key), Order = [FirstOf(r)], Simple = false };
                }
            case QueryOp.Join: return Join(r, q);
            case QueryOp.InMemory: throw No("asked for with inMemory()");
            default: throw No($"{q.Title} has no SQL form here");
        }
    }

    private Relation OneOrder(Relation r) => r.Order.Length == 1 ? r : Wrap(r, number: true);
    // The place of the first row of a group, which is the place of the group.
    private static (string, bool) FirstOf(Relation r) => (r.Order[0].Descending ? $"max({r.Order[0].Sql})" : $"min({r.Order[0].Sql})", r.Order[0].Descending);

    private Relation Distinct(Relation r, LuaQuery q)
    {
        if (r.Shape is Group) throw No("distinct on groups");
        if (q.Fn.IsNil && r.Shape is Fields) return r; // rows are tables, and no two tables are the same one
        r = Flat(r);
        if (q.Fn.IsNil)
        {
            r = OneOrder(r);
            SqlExpr v = Representative(((Scalar)r.Shape).Value, r.NotNull, "distinct");
            return r with { GroupBy = v.IsValue ? "NULL" : Text(v), Shape = new Scalar(v), Order = [FirstOf(r)], Simple = false };
        }
        var f = Lambda(q.Fn, 1);
        SqlExpr key = OneText(Expression(f.Body, f.With(r.Shape), r.NotNull), r.NotNull, "distinct");
        if ((Kinds(key, r.NotNull) & SqlKinds.Bool) != 0 && (Kinds(key, r.NotNull) & SqlKinds.Number) != 0) throw No("distinct: the key mixes truth values and numbers");
        bool nil = (Kinds(key, r.NotNull) & SqlKinds.Null) != 0;
        Relation w = Wrap(r, extra: $"row_number() OVER (PARTITION BY {Text(key)} ORDER BY {OrderText(r)}) AS r, {key.Sql} IS NULL AS n");
        string t = w.Order[0].Sql[..w.Order[0].Sql.IndexOf('.')];
        return w with { Where = [nil ? $"({t}.r = 1 OR {t}.n)" : $"{t}.r = 1"], Simple = false }; // a nil key is never equal to anything
    }

    private Relation Join(Relation left, LuaQuery q)
    {
        List<LuaQuery> chain = q.Other!.Chain();
        if (chain[0].Source is not ISqlSource other || !ReferenceEquals(other.Database, Database)) throw No("join: the other side is not from the same open database");
        SqlTable table = other.Describe(db);
        if (table.Closed is { } why) throw No(why);
        Relation right = Base(table);
        for (int i = 1; i < chain.Count; i++) right = Step(right, chain[i]);
        if (left.Shape is Group || right.Shape is Group) throw No("join of groups");
        left = Flat(left);
        if (!right.Simple) right = Wrap(right);
        var fl = Lambda(q.Fn, 1); var fr = Lambda(q.Fn2, 1);
        SqlExpr a = Expression(fl.Body, fl.With(left.Shape), left.NotNull), b = Expression(fr.Body, fr.With(right.Shape), right.NotNull);
        SqlKinds ka = ExactKinds(a, left.NotNull) & ~SqlKinds.Null, kb = ExactKinds(b, right.NotNull) & ~SqlKinds.Null;
        bool ints = ka is SqlKinds.Int or SqlKinds.None && kb is SqlKinds.Int or SqlKinds.None, texts = ka is SqlKinds.Text or SqlKinds.None && kb is SqlKinds.Text or SqlKinds.None;
        if (!ints && !(texts && db.BytewiseText)) throw No("join: the keys are not all integers or all text");
        var (x, y) = Aligned(a, ka, b, kb);
        // The result is built from both sides.
        var result = Lambda(q.Fn3, 2);
        ImmutableHashSet<string> known = left.NotNull.Union(right.NotNull).Add(a.Sql).Add(b.Sql);
        Shape shape = Build(result.Body, result.With(left.Shape, right.Shape), known);
        if (shape is Scalar s) shape = new Scalar(Need(s.Value, SqlKinds.Any & ~SqlKinds.Null | SqlKinds.Bool, known, "join", "can be nil"));
        return new($"{left.From} JOIN {right.From} ON {x} = {y}", shape) { Where = left.Where, Order = [.. left.Order, .. right.Order], NotNull = known, Simple = false };
    }

    // ------------------------------------------------------------------ callbacks

    internal sealed record Function(Closure Closure, FunctionBody Source, Expr Body, ImmutableDictionary<object, Shape> Scope)
    {
        internal Function With(params ReadOnlySpan<Shape> items)
        {
            var scope = Scope;
            for (int i = 0; i < items.Length && i < Source.Params.Count; i++) scope = scope.SetItem(Source.Params[i].Symbol!, items[i]);
            return this with { Scope = scope };
        }
    }

    /// <summary>The syntax tree of a callback that is one expression, or null.</summary>
    internal static (FunctionBody Source, Expr Body)? SourceOf(in Value fn) =>
        (fn.O as Closure)?.Proto.Source is { } body && Single(body) is { } e ? (body, e) : null;
    internal static Expr? Single(FunctionBody body) =>
        !body.IsVarArg && !body.IsCameoMethod && !body.PrependIgnoredSelf && body.Params.All(p => p.Default == null)
        && body.Body.Stats is [ReturnStat { Values: [var e], CameoErrorPropagation: false }] ? e : null;

    private static Function Lambda(in Value fn, int parameters)
    {
        if (SourceOf(fn) is not var (source, body)) throw No(fn.O is Closure ? "the function has more than one expression" : "the function is not written in the script");
        if (source.Params.Count > parameters) throw No("the function uses the position of the item");
        return new((Closure)fn.O!, source, body, ImmutableDictionary.Create<object, Shape>(ReferenceEqualityComparer.Instance));
    }

    private static Expr Bare(Expr e)
    {
        while (true)
        {
            if (e.Macro != null) throw No("a macro");
            if (e is ParenExpr p) e = p.Inner; else if (e is CastExpr c) e = c.Inner; else return e;
        }
    }

    // The value of something outside the callback: a constant for the statement.
    private bool Captured(Expr e, Function f, out Value v)
    {
        e = Bare(e);
        v = default;
        if (e is NameExpr { Symbol: LocalSym sym })
        {
            if (f.Scope.ContainsKey(sym)) return false;
            var info = (FuncInfo)f.Source.ScopeInfo!;
            if (!info.UpvalueIndex.TryGetValue(sym, out int i)) throw No($"'{sym.Name}'");
            v = f.Closure.Upvals[i].Value;
            if (sym.Reassigned) Volatile(sym.Name);
            return true;
        }
        if (e is IndexExpr { Key: StringExpr key, ConstIntEnumValue: null } ix && Captured(ix.Object, f, out Value o))
        {
            if (o.IsNil && ix.IsOptional) return true;
            if (o.O is not Table t || t.Guarded || t.Metatable?.Getters != null) throw No($"'{key.Value}' of something that is not a plain table");
            v = t.GetStr(key.Value);
            if (v.IsNil && t.Metatable != null) throw No($"'{key.Value}' of an object");
            if (!t.Frozen) Volatile(key.Value);
            return true;
        }
        return false;
    }
    private void Volatile(string name)
    {
        if (!allowVolatile) throw No($"'{name}' could change while the rows are read (use a `let` made before the query)");
        UsedVolatile = true;
    }

    private Shape Build(Expr e, Function f, ImmutableHashSet<string> known)
    {
        e = Bare(e);
        if (e is NameExpr { Symbol: { } sym } && f.Scope.TryGetValue(sym, out Shape? whole)) return whole;
        if (e is not TableExpr t) return new Scalar(Expression(e, f, known));
        if (t.CameoMetatableVar != null) throw No("a record with methods");
        var fields = ImmutableArray.CreateBuilder<(string, SqlExpr)>();
        foreach (TableItem item in t.Items)
        {
            if (item.Key == null || Bare(item.Key) is not StringExpr name) throw No("a table without field names");
            if (fields.Any(x => LuaText.Encode(x.Item1) == name.Value)) throw No("a field given twice");
            fields.Add((LuaText.Decode(name.Value), Expression(item.Value, f, known)));
        }
        return new Fields(fields.ToImmutable());
    }

    private SqlExpr Constant(in Value v)
    {
        SqlKinds k = v.Kind switch
        {
            ValueKind.Nil => SqlKinds.Null, ValueKind.Boolean => SqlKinds.Bool, ValueKind.Integer => SqlKinds.Int, ValueKind.String => SqlKinds.Text,
            ValueKind.Float when !double.IsNaN(v.N) => SqlKinds.Real, // NaN is NULL in SQL
            ValueKind.Float => throw No("NaN"), _ => throw No($"a captured {LuaState.TypeNameOf(v)}"),
        };
        double n = v.IsInteger ? v.I : v.IsFloat ? v.N : double.NaN;
        return new(k == SqlKinds.Null ? "NULL" : Bind(v), k) { IsValue = true, Value = v, Low = Down(n), High = Up(n) };
    }
    private static double Down(double d) => Math.Abs(d) < Exact || double.IsInfinity(d) ? d : Math.BitDecrement(d);
    private static double Up(double d) => Math.Abs(d) < Exact || double.IsInfinity(d) ? d : Math.BitIncrement(d);

    private SqlExpr Expression(Expr e, Function f, ImmutableHashSet<string> known)
    {
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        e = Bare(e);
        switch (e)
        {
            case NilExpr: return Constant(default);
            case BoolExpr b: return Constant(b.Value);
            case StringExpr s: return Constant(Value.FromString(s.Value));
            case NumberExpr n: return Constant(n.IsInteger ? n.IntValue : Value.FromFloat(n.FloatValue));
            case IndexExpr { ConstIntEnumValue: { } i }: return Constant(i);
            case NameExpr { Symbol: null } g: throw No($"the global '{g.Name}'");
        }
        if (Captured(e, f, out Value outside)) return Constant(outside);
        switch (e)
        {
            case NameExpr n:
                return f.Scope[n.Symbol!] is Scalar own ? own.Value : throw No("a whole row as a value");
            case IndexExpr { Key: StringExpr key } ix when Bare(ix.Object) is NameExpr { Symbol: { } sym } && f.Scope.TryGetValue(sym, out Shape? shape):
                string field = LuaText.Decode(key.Value);
                if (shape is Fields row) { foreach (var (name, value) in row.All) if (name == field) return value; return Constant(default); }
                if (shape is Group g) return field == "key" ? g.Key : throw No("the items of a group");
                throw No($"'{field}' of a value that is not a row");
            case BinaryExpr { Op: BinaryOp.And or BinaryOp.Or } b when IsTruth(b): return new(Condition(b, f, known).Sql, SqlKinds.Bool);
            case BinaryExpr { Op: BinaryOp.Coalesce } b:
                {
                    SqlExpr x = Expression(b.Left, f, known), y = Expression(b.Right, f, known);
                    SqlKinds kx = Kinds(x, known), ky = Kinds(y, known);
                    if ((kx & SqlKinds.Null) == 0) return x;
                    if (((kx | ky) & SqlKinds.Bool) != 0 && ((kx | ky) & SqlKinds.Any & ~SqlKinds.Null) != 0) throw No("?? between a truth value and another");
                    return new($"coalesce({x.Sql}, {y.Sql})", kx & ~SqlKinds.Null | ky) { Low = Math.Min(Range(x).Low, Range(y).Low), High = Math.Max(Range(x).High, Range(y).High) };
                }
            case BinaryExpr { Op: BinaryOp.Concat } b:
                {
                    SqlExpr x = Need(Expression(b.Left, f, known), SqlKinds.Text, known, "..", "is not always text"), y = Need(Expression(b.Right, f, known), SqlKinds.Text, known, "..", "is not always text");
                    if (!db.BytewiseText) throw No("text of a database that is not UTF-8");
                    return new($"({x.Sql} || {y.Sql})", SqlKinds.Text);
                }
            case BinaryExpr { Op: BinaryOp.Add or BinaryOp.Sub or BinaryOp.Mul or BinaryOp.Div } b: return Arithmetic(b.Op, Expression(b.Left, f, known), Expression(b.Right, f, known), known);
            case UnaryExpr { Op: UnaryOp.Neg } u:
                {
                    SqlExpr x = Expression(u.Operand, f, known);
                    if (x.IsValue && x.Value.IsNumber) return Constant(L.Arith(OpCode.Mul, x.Value, -1));
                    return Arithmetic(BinaryOp.Mul, x, Constant(-1), known, negate: true);
                }
            case CameoIfExpr i: return Choice(i, 0, f, known);
            case UnaryExpr { Op: UnaryOp.Len } or CallExpr or MethodCallExpr when Aggregate(e, f, known) is { } a: return a;
        }
        if (IsTruth(e)) return new(Condition(e, f, known).Sql, SqlKinds.Bool);
        throw No(e switch { CallExpr or MethodCallExpr => "a call", FunctionExpr => "a function", BinaryExpr b => $"the operator {b.Op}", _ => "an expression without a SQL form" });
    }

    private SqlExpr Choice(CameoIfExpr e, int at, Function f, ImmutableHashSet<string> known)
    {
        CameoIfBranch b = e.Branches[at];
        if (b.BlockBody != null) throw No("a block in an if");
        if (b.Cond == null) return Expression(b.ExprBody, f, known);
        if (at + 1 == e.Branches.Count) throw No("an if without else");
        Truth t = Condition(b.Cond, f, known);
        ImmutableHashSet<string> yes = known.Union(t.IfTrue), no = known.Union(t.IfFalse);
        SqlExpr x = Expression(b.ExprBody, f, yes), y = Choice(e, at + 1, f, no);
        SqlKinds k = Kinds(x, yes) | Kinds(y, no);
        if ((k & SqlKinds.Bool) != 0 && (k & SqlKinds.Any & ~SqlKinds.Null) != 0) throw No("an if that gives a truth value or another");
        return new($"CASE WHEN {t.Sql} THEN {x.Sql} ELSE {y.Sql} END", k) { Low = Math.Min(Range(x).Low, Range(y).Low), High = Math.Max(Range(x).High, Range(y).High) };
    }

    // Integers must stay within 64 bits (the VM wraps, SQL turns to reals) and reals must stay finite (NaN is NULL in SQL).
    private SqlExpr Arithmetic(BinaryOp op, SqlExpr a, SqlExpr b, ImmutableHashSet<string> known, bool negate = false)
    {
        const string why = "is not always a number";
        string name = negate ? "-" : op switch { BinaryOp.Add => "+", BinaryOp.Sub => "-", BinaryOp.Mul => "*", _ => "/" };
        a = Need(a, SqlKinds.Number, known, name, why); b = Need(b, SqlKinds.Number, known, name, why);
        SqlKinds ka = ExactKinds(a, known), kb = ExactKinds(b, known);
        if (negate && ka != SqlKinds.Int && ka != SqlKinds.None) { if (ka != SqlKinds.Real) throw No("- of integers and reals"); b = Constant(Value.FromFloat(-1)); kb = SqlKinds.Real; }
        var (al, ah) = Range(a); var (bl, bh) = Range(b);
        double[] ends = op switch
        {
            BinaryOp.Add => [al + bl, ah + bh], BinaryOp.Sub => [al - bh, ah - bl], BinaryOp.Mul => [al * bl, al * bh, ah * bl, ah * bh],
            _ => bl <= 0 && bh >= 0 ? throw No("a divisor that can be 0") : [al / bl, al / bh, ah / bl, ah / bh],
        };
        double low = ends.Min(), high = ends.Max();
        if (double.IsNaN(low) || double.IsNaN(high) || double.IsInfinity(low) || double.IsInfinity(high)) throw No($"{name} could leave the range of numbers");
        bool div = op == BinaryOp.Div, ints = !div && (ka & SqlKinds.Int) != 0 && (kb & SqlKinds.Int) != 0;
        if (ints && (low < -Whole || high > Whole)) throw No($"{name} could leave 64 bits");
        SqlKinds k = div ? SqlKinds.Real : (ints ? SqlKinds.Int : 0) | ((ka | kb) & SqlKinds.Real);
        return new($"({(div ? _d.ToReal(a.Sql) : a.Sql)} {(negate ? "*" : name)} {b.Sql})", k == 0 ? SqlKinds.Int : k) { Low = Down(low), High = Up(high) };
    }

    // ------------------------------------------------------------------ conditions

    /// <summary>A condition that is never NULL, with the expressions that are not NULL when it holds and when it does not.</summary>
    private readonly record struct Truth(string Sql, ImmutableHashSet<string> IfTrue, ImmutableHashSet<string> IfFalse);
    private static readonly ImmutableHashSet<string> Nothing = [];

    // Whether the value of the expression is true or false whatever its operands are.
    private static bool IsTruth(Expr e)
    {
        while (e is ParenExpr or CastExpr) e = e is ParenExpr p ? p.Inner : ((CastExpr)e).Inner;
        return e switch
        {
            BoolExpr or CameoRangeCheckExpr or UnaryExpr { Op: UnaryOp.Not } => true,
            BinaryExpr { Op: BinaryOp.Eq or BinaryOp.Ne or BinaryOp.Lt or BinaryOp.Le or BinaryOp.Gt or BinaryOp.Ge or BinaryOp.In or BinaryOp.NotIn } => true,
            BinaryExpr { Op: BinaryOp.And or BinaryOp.Or } b => IsTruth(b.Left) && IsTruth(b.Right),
            _ => false,
        };
    }

    private Truth Condition(Expr e, Function f, ImmutableHashSet<string> known)
    {
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        e = Bare(e);
        switch (e)
        {
            case UnaryExpr { Op: UnaryOp.Not } u: { Truth t = Condition(u.Operand, f, known); return new($"(NOT {t.Sql})", t.IfFalse, t.IfTrue); }
            case BinaryExpr { Op: BinaryOp.And } b:
                {
                    Truth x = Condition(b.Left, f, known), y = Condition(b.Right, f, known.Union(x.IfTrue));
                    return new($"({x.Sql} AND {y.Sql})", x.IfTrue.Union(y.IfTrue), x.IfFalse.Intersect(y.IfFalse));
                }
            case BinaryExpr { Op: BinaryOp.Or } b:
                {
                    Truth x = Condition(b.Left, f, known), y = Condition(b.Right, f, known.Union(x.IfFalse));
                    return new($"({x.Sql} OR {y.Sql})", x.IfTrue.Intersect(y.IfTrue), x.IfFalse.Union(y.IfFalse));
                }
            case BinaryExpr { Op: BinaryOp.Eq or BinaryOp.Ne } b:
                {
                    Truth t = Same(Expression(b.Left, f, known), Expression(b.Right, f, known), known);
                    return b.Op == BinaryOp.Eq ? t : new(t.Sql.EndsWith(" IS NULL)") ? t.Sql[..^5] + "NOT NULL)" : $"(NOT {t.Sql})", t.IfFalse, t.IfTrue);
                }
            case BinaryExpr { Op: BinaryOp.Lt or BinaryOp.Le or BinaryOp.Gt or BinaryOp.Ge } b:
                return new(Compare(b.Op switch { BinaryOp.Lt => "<", BinaryOp.Le => "<=", BinaryOp.Gt => ">", _ => ">=" }, Expression(b.Left, f, known), Expression(b.Right, f, known), known), Nothing, Nothing);
            case CameoRangeCheckExpr r:
                {
                    SqlExpr v = Expression(r.Value, f, known);
                    string sql = $"({Compare(">=", v, Expression(r.Low, f, known), known)} AND {Compare(r.Inclusive ? "<=" : "<", v, Expression(r.High, f, known), known)})";
                    return new(r.Negated ? $"(NOT {sql})" : sql, Nothing, Nothing);
                }
            case BinaryExpr { Op: BinaryOp.In or BinaryOp.NotIn } b:
                {
                    Truth t = In(Expression(b.Left, f, known), b.Right, f, known);
                    return b.Op == BinaryOp.In ? t : new($"(NOT {t.Sql})", t.IfFalse, t.IfTrue);
                }
        }
        // Any other value: only nil and false are false. 0 and "" are true.
        SqlExpr x1 = Expression(e, f, known);
        if (x1.IsValue) return new(x1.Value.IsTruthy ? Yes : Never, Nothing, Nothing);
        SqlKinds k = x1.Kinds;
        bool nullable = (k & SqlKinds.Null) != 0 && !known.Contains(x1.Sql);
        if ((k & SqlKinds.Bool) != 0) return new(nullable ? $"coalesce({x1.Sql}, 0)" : x1.Sql, Nothing, Nothing);
        return nullable ? new($"({x1.Sql} IS NOT NULL)", [x1.Sql], Nothing) : new(Yes, Nothing, Nothing);
    }

    private Truth In(SqlExpr x, Expr container, Function f, ImmutableHashSet<string> known)
    {
        var items = new List<SqlExpr>();
        container = Bare(container);
        if (container is CameoListExpr { Spreads: null } list) foreach (Expr item in list.Items) items.Add(Expression(item, f, known));
        else if (Captured(container, f, out Value v) && v.O is LuaList l) { if (!l.Frozen) Volatile("the list"); foreach (Value item in l.Items) items.Add(Constant(item)); }
        else throw No("in: not a list");
        if (items.Count > 500) throw No("in: more than 500 values");
        if (items.Count == 0) return new(Never, Nothing, Nothing);
        return new($"({string.Join(" OR ", items.Select(i => Same(x, i, known).Sql))})", items.All(i => (Kinds(i, known) & SqlKinds.Null) == 0) ? [x.Sql] : Nothing, Nothing);
    }

    // ==, which never fails: values of different types differ.
    private Truth Same(SqlExpr a, SqlExpr b, ImmutableHashSet<string> known)
    {
        if (a.IsValue && !b.IsValue) (a, b) = (b, a);
        if (a.IsValue && b.IsValue) return new(L.Equals(a.Value, b.Value) ? Yes : Never, Nothing, Nothing);
        if (b.IsValue && b.Value.IsNil) return new($"({a.Sql} IS NULL)", Nothing, [a.Sql]);
        SqlKinds ka = StaticKinds(a, known), kb = StaticKinds(b, known);
        if (((ka | kb) & SqlKinds.Text) != 0 && (ka & (SqlKinds.Text | SqlKinds.Blob)) != 0 && (kb & (SqlKinds.Text | SqlKinds.Blob)) != 0)
        {
            // Bytes equal to a text are the same string to the VM, but not to SQL.
            if (((ka | kb) & SqlKinds.Blob) != 0) { ka = Kinds(a, known); kb = Kinds(b, known); }
            if (((ka | kb) & SqlKinds.Blob) != 0 && !(ka == SqlKinds.Blob && kb == SqlKinds.Blob)) throw No("== between text and binary data");
            if (!db.BytewiseText) throw No("== on text of a database that is not UTF-8");
        }
        if ((ka & SqlKinds.Bool) != 0 != ((kb & SqlKinds.Bool) != 0))
        {
            if (((ka | kb) & SqlKinds.Int) != 0 || ((ka | kb) & SqlKinds.Real) != 0) { if (((ka & kb) & SqlKinds.Null) == 0) return new(Never, Nothing, Nothing); throw No("== between a truth value and a number"); }
        }
        if ((ka & kb) == 0 && !((ka & SqlKinds.Number) != 0 && (kb & SqlKinds.Number) != 0)) return new(Never, Nothing, Nothing); // different types and never both nil
        BigReal(a, ka, b, kb, known);
        var (x, y) = Aligned(a, ka, b, kb);
        bool plain = ((ka | kb) & SqlKinds.Null) == 0;
        return new(plain ? $"({x} = {y})" : $"({_d.Same(x, y)})", (kb & SqlKinds.Null) == 0 ? [a.Sql] : (ka & SqlKinds.Null) == 0 ? [b.Sql] : Nothing, Nothing);
    }

    private string Compare(string op, SqlExpr a, SqlExpr b, ImmutableHashSet<string> known)
    {
        a = Sortable(a, known, op); b = Sortable(b, known, op);
        SqlKinds ka = Kinds(a, known), kb = Kinds(b, known);
        bool ta = (ka & SqlKinds.Text) != 0, tb = (kb & SqlKinds.Text) != 0;
        if (ta != tb && ka != 0 && kb != 0) throw No($"{op} between text and a number");
        BigReal(a, ka, b, kb, known);
        var (x, y) = Aligned(a, ka, b, kb);
        return $"({x} {op} {y})";
    }

    // A real column rounds an integer that it is compared with through an index.
    private void BigReal(SqlExpr a, SqlKinds ka, SqlExpr b, SqlKinds kb, ImmutableHashSet<string> known)
    {
        if ((a.Affinity == SqlAffinity.Real && (kb & SqlKinds.Int) != 0 && Big(b)) || (b.Affinity == SqlAffinity.Real && (ka & SqlKinds.Int) != 0 && Big(a)))
            throw No("a comparison of reals with integers beyond 2^53");
        bool Big(SqlExpr e) { if ((ExactKinds(e, known) & SqlKinds.Int) == 0) return false; var (l, h) = Range(e); return l < -Exact || h > Exact; }
    }

    // The operands so written that SQL compares them as they are stored.
    private (string, string) Aligned(SqlExpr a, SqlKinds ka, SqlExpr b, SqlKinds kb)
    {
        bool Converts(SqlExpr x, SqlKinds other, SqlExpr y) => x.Affinity switch
        {
            SqlAffinity.Numeric or SqlAffinity.Real => (other & SqlKinds.Text) != 0, // text that looks like a number would become one
            SqlAffinity.Text => (other & SqlKinds.Number) != 0 && y.Affinity is SqlAffinity.None or SqlAffinity.Unknown, // and a number text
            SqlAffinity.Unknown => true, _ => false,
        };
        // Both sides or none: without the conversion of one side, that of the other would apply.
        bool plain = Converts(a, kb, b) || Converts(b, ka, a);
        string x = plain && a.Affinity != SqlAffinity.None ? _d.Plain(a.Sql) : a.Sql, y = plain && b.Affinity != SqlAffinity.None ? _d.Plain(b.Sql) : b.Sql;
        if ((!a.Binary || !b.Binary) && ((ka | kb) & SqlKinds.Text) != 0) x = _d.Bytewise(x);
        return (x, y);
    }

    // ------------------------------------------------------------------ facts

    private static SqlKinds StaticKinds(SqlExpr e, ImmutableHashSet<string> known) => known.Contains(e.Sql) ? e.Kinds & ~SqlKinds.Null : e.Kinds;
    private SqlKinds Kinds(SqlExpr e, ImmutableHashSet<string> known, bool exact = false)
    {
        SqlKinds k = StaticKinds(e, known);
        if (e.Origin is var (t, c) && (k & (k - 1)) != 0) k &= db.Facts(t, c, exact, names).Kinds;
        return k;
    }
    private SqlKinds ExactKinds(SqlExpr e, ImmutableHashSet<string> known)
    {
        SqlKinds k = Kinds(e, known);
        return (k & SqlKinds.Number) == SqlKinds.Number ? Kinds(e, known, exact: true) : k;
    }
    private (double Low, double High) Range(SqlExpr e)
    {
        if (e.Origin is not var (t, c)) return (e.Low, e.High) is var r && double.IsNaN(r.Low) ? (double.NegativeInfinity, double.PositiveInfinity) : r;
        SqlFacts f = db.Facts(t, c, true, names);
        return (Down(f.Low), Up(f.High));
    }

    private SqlExpr Need(SqlExpr e, SqlKinds allowed, ImmutableHashSet<string> known, string step, string problem)
    {
        SqlKinds k = StaticKinds(e, known);
        if ((k & ~allowed) != 0) k = Kinds(e, known);
        if ((k & ~allowed) != 0 && (k & ~allowed & ~SqlKinds.Number) == 0) k = Kinds(e, known, exact: true);
        if ((k & ~allowed) != 0) throw No($"{step}: {(e.Origin is var (_, c) ? $"column {c.Name}" : "the value")} {problem}{((k & SqlKinds.Null) != 0 && (allowed & SqlKinds.Null) == 0 && !problem.Contains("nil") ? " (it holds NULL)" : "")}");
        return e with { Kinds = k };
    }

    // Values that < accepts: all numbers or all text, never nil.
    private SqlExpr Sortable(SqlExpr e, ImmutableHashSet<string> known, string step)
    {
        e = Need(e, SqlKinds.Number | SqlKinds.Text, known, step, "is not always a number or text");
        if ((e.Kinds & SqlKinds.Text) != 0 && (e.Kinds & SqlKinds.Number) != 0 && ((e = Need(e, Kinds(e, known), known, step, "")).Kinds & SqlKinds.Text) != 0 && (e.Kinds & SqlKinds.Number) != 0)
            throw No($"{step}: numbers and text in one column");
        if ((e.Kinds & SqlKinds.Text) != 0 && !db.BytewiseText) throw No($"{step}: text of a database that is not UTF-8 has another order");
        return e;
    }

    private SqlExpr OneText(SqlExpr e, ImmutableHashSet<string> known, string step)
    {
        SqlKinds k = Kinds(e, known);
        if ((k & SqlKinds.Text) != 0 && (k & SqlKinds.Blob) != 0) throw No($"{step}: text and binary data in one column");
        if ((k & SqlKinds.Text) != 0 && !db.BytewiseText) throw No($"{step}: text of a database that is not UTF-8");
        return e with { Kinds = k };
    }

    // A value that stands for all rows equal to it: they must be identical, not only equal (1 and 1.0, 0.0 and -0.0).
    private SqlExpr Representative(SqlExpr e, ImmutableHashSet<string> known, string step)
    {
        e = e with { Kinds = ExactKinds(e, known) };
        if (e.Kinds is SqlKinds.Int or SqlKinds.Bool or SqlKinds.None || (e.Kinds == SqlKinds.Text && db.BytewiseText)) return e;
        throw No($"{step}: the key is not always {((e.Kinds & SqlKinds.Null) != 0 ? "there (NULL)" : "an integer or always text")}");
    }

    private string Text(SqlExpr e) => e.Binary || (e.Kinds & SqlKinds.Text) == 0 ? e.Sql : _d.Bytewise(e.Sql);

    // ------------------------------------------------------------------ aggregates of a group

    // #g.items, table.count(g.items, f), table.sumby(g.items, f) and Query.from(g.items) followed by where, select and count, sum, any, min or max.
    private SqlExpr? Aggregate(Expr e, Function f, ImmutableHashSet<string> known)
    {
        if (e is UnaryExpr { Op: UnaryOp.Len } len) return ItemsOf(len.Operand, f) != null ? Counted(null) : null;
        if (Call(e) is not var (target, name, args)) return null;
        if (target is NameExpr { Symbol: null, Name: "table" } && args.Count > 0 && ItemsOf(args[0], f) is { } plain && IsLibrary("table", name))
            return name switch
            {
                "count" => Counted(args.Count > 1 ? Condition(Inner(args[1], f, plain, out var cf), cf, known).Sql : null),
                "sumby" when args.Count == 2 => Summed(Expression(Inner(args[1], f, plain, out var sf), sf, known), null, known),
                _ => null,
            };
        // The chain back to Query.from(g.items)
        var steps = new List<(string Name, List<Expr> Args)> { (name, args) };
        Expr at = Bare(target);
        while (Call(at) is var (inner, n, a) && !(inner is NameExpr { Symbol: null, Name: "Query" } && n == "from")) { steps.Add((n, a)); at = Bare(inner); }
        if (Call(at) is not var (_, _, source) || source.Count != 1 || ItemsOf(source[0], f) is not { } shape || !IsLibrary("Query", "from")) return null;
        steps.Reverse();
        string? only = null;
        ImmutableHashSet<string> have = known;
        for (int i = 0; i < steps.Count; i++)
        {
            var (step, arg) = steps[i];
            bool last = i == steps.Count - 1;
            if (last && step == "sum" && arg.Count == 1) shape = new Scalar(Expression(Inner(arg[0], f, shape, out var g), g, have));
            else if ((step == "where" || (last && step is "count" or "any")) && arg.Count == 1)
            {
                Truth t = Condition(Inner(arg[0], f, shape, out var g), g, have);
                only = only == null ? t.Sql : $"({only} AND {t.Sql})";
                have = have.Union(t.IfTrue);
            }
            else if (step == "select" && arg.Count == 1 && !last)
            {
                shape = Build(Inner(arg[0], f, shape, out var g), g, have);
                if (shape is Scalar s) shape = new Scalar(Need(s.Value, SqlKinds.Any & ~SqlKinds.Null | SqlKinds.Bool, have, "select", "can be nil"));
                continue;
            }
            else if (!last || arg.Count != 0) return null;
            if (!last) continue;
            switch (step)
            {
                case "count": return Counted(only);
                case "any": return only == null ? new(Yes, SqlKinds.Bool) : new($"(count(CASE WHEN {only} THEN 1 END) > 0)", SqlKinds.Bool);
                case "sum" when shape is Scalar s: return Summed(s.Value, only, have);
                case "min" or "max" when shape is Scalar s:
                    SqlExpr x = Representative(s.Value, have, step);
                    if (x.Kinds is not (SqlKinds.Int or SqlKinds.Text or SqlKinds.None)) return null;
                    return new($"{step}({(only == null ? Text(x) : $"CASE WHEN {only} THEN {Text(x)} END")})", only == null ? x.Kinds : x.Kinds | SqlKinds.Null);
            }
        }
        return null;
    }

    private static SqlExpr Counted(string? only) => new(only == null ? "count(*)" : $"count(CASE WHEN {only} THEN 1 END)", SqlKinds.Int) { Low = only == null ? 1 : 0, High = long.MaxValue };
    private SqlExpr Summed(SqlExpr x, string? only, ImmutableHashSet<string> known)
    {
        x = Need(x, SqlKinds.Int, known, "sum", "is not always an integer (SQL adds real numbers in another order)");
        return new(only == null ? $"sum({x.Sql})" : $"sum(CASE WHEN {only} THEN {x.Sql} ELSE 0 END)", SqlKinds.Int) { Low = long.MinValue, High = long.MaxValue };
    }

    private Shape? ItemsOf(Expr e, Function f) =>
        Bare(e) is IndexExpr { Key: StringExpr { Value: Items } } ix && Bare(ix.Object) is NameExpr { Symbol: { } sym } && f.Scope.GetValueOrDefault(sym) is Group g ? g.Item : null;

    private static Expr Inner(Expr e, Function outer, Shape item, out Function f)
    {
        if (Bare(e) is not FunctionExpr { Body: var body } || Single(body) is not { } single || body.Params.Count > 1) throw No("an aggregate with a function that is not one expression");
        f = (outer with { Source = body, Body = single }).With(item) with { Source = outer.Source };
        return single;
    }

    private static (Expr Target, string Name, List<Expr> Args)? Call(Expr e) => e switch
    {
        CallExpr { IsOptional: false, ArgNames: null, ExtensionCalleeRef: null, IsNewTypeCast: false, IsTaggedTemplate: false } c when Bare(c.Callee) is IndexExpr { Key: StringExpr k, IsOptional: false } ix => (Bare(ix.Object), k.Value, c.Args),
        MethodCallExpr { ArgNames: null } m => (Bare(m.Object), m.Name, m.Args),
        _ => null,
    };

    // The global is still the library's own function.
    private bool IsLibrary(string module, string name) =>
        L.Globals.GetStr(module).O is Table t && t.GetStr(name).O is NativeFunction { } fn && fn.Name == name && (module != "Query" || ReferenceEquals(t, L.QueryMeta.GetStr("__index").O));
}
