using System.Runtime.CompilerServices;
using System.Text;
using Cameo.Runtime.Vm;

namespace Cameo.Runtime.Stdlib;

/// <summary>Value equality comparer for <see cref="LuaDict"/> and <see cref="LuaSet"/> supporting Lua numeric equality plus structural value semantics for <see cref="LuaUnionValue"/> and Cameo <c>readonly record</c>s.</summary>
internal sealed class LuaValueKeyComparer : IEqualityComparer<Value>
{
    public static readonly LuaValueKeyComparer Instance = new();

    public bool Equals(Value x, Value y) => StructuralEquals(x, y, 0);

    public int GetHashCode(Value obj) => StructuralHashCode(obj, 0);

    internal static bool StructuralEquals(in Value x, in Value y, int depth)
    {
        if (x.RawEquals(y)) return true;
        if (depth > 32) return false;
        if (x.O is LuaUnionValue ux && y.O is LuaUnionValue uy)
        {
            if (ux.Tag != uy.Tag || ux.UnionId != uy.UnionId || ux.Fields.Length != uy.Fields.Length) return false;
            for (int i = 0; i < ux.Fields.Length; i++)
                if (!StructuralEquals(ux.Fields[i], uy.Fields[i], depth + 1)) return false;
            return true;
        }
        if (x.O is ResultLib.TaggedResult rx && y.O is ResultLib.TaggedResult ry)
            return rx.Success == ry.Success && StructuralEquals(rx.Payload, ry.Payload, depth + 1);
        if (x.Kind == ValueKind.Table && y.Kind == ValueKind.Table)
        {
            Table tx = x.AsTable, ty = y.AsTable;
            if (tx.Metatable is { IsReadonlyRecord: true } mx && ty.Metatable is { IsReadonlyRecord: true } my
                && mx.Class != null && my.Class != null && mx.Class.Id == my.Class.Id)
            {
                return ReadonlyTablesEqual(tx, ty, depth + 1);
            }
        }
        return false;
    }

    internal static bool ReadonlyTablesEqual(Table a, Table b, int depth)
    {
        int countA = 0;
        foreach (KeyValuePair<Value, Value> kv in a.Pairs())
        {
            countA++;
            Value bv = b.Get(kv.Key);
            if (bv.IsNil || !StructuralEquals(kv.Value, bv, depth)) return false;
        }
        int countB = 0;
        foreach (KeyValuePair<Value, Value> _ in b.Pairs()) countB++;
        return countA == countB;
    }

    internal static int StructuralHashCode(in Value v, int depth)
    {
        if (depth > 32) return 0;
        if (v.O is LuaUnionValue u)
        {
            var hc = new HashCode();
            hc.Add(u.UnionId, StringComparer.Ordinal);
            hc.Add(u.Tag);
            for (int i = 0; i < u.Fields.Length; i++)
                hc.Add(StructuralHashCode(u.Fields[i], depth + 1));
            return hc.ToHashCode();
        }
        if (v.O is ResultLib.TaggedResult r)
            return HashCode.Combine(r.Success ? 1 : 2, StructuralHashCode(r.Payload, depth + 1));
        if (v.Kind == ValueKind.Table && v.AsTable.Metatable is { IsReadonlyRecord: true } mt && mt.Class != null)
        {
            int acc = StringComparer.Ordinal.GetHashCode(mt.Class.Id);
            // Order-independent XOR/add mix over key/value hashes so field insertion order does not break hash equality.
            foreach (KeyValuePair<Value, Value> kv in v.AsTable.Pairs())
                acc ^= HashCode.Combine(StructuralHashCode(kv.Key, depth + 1), StructuralHashCode(kv.Value, depth + 1));
            return acc;
        }
        return v.GetHashCode();
    }
}

/// <summary>
/// Immutable algebraic discriminated union value (<c>union Name { Case(a: A), Unit }</c>)
/// with structural equality, deterministic formatting, value-based hashing, and cross-VM transfer.
/// </summary>
public sealed class LuaUnionValue : IUserdata, IFreezable, IValueTransferable
{
    private readonly LuaState _state;
    public string UnionName { get; }
    public string UnionId { get; }
    public string CaseName { get; }
    public int Tag { get; }
    public Value[] Fields { get; }

    public LuaUnionValue(LuaState state, string unionName, string unionId, string caseName, int tag, Value[] fields)
    {
        _state = state;
        UnionName = unionName;
        UnionId = unionId;
        CaseName = caseName;
        Tag = tag;
        Fields = fields;
    }

    public string TypeName => UnionName;
    public Table? Metatable { get => _state.UnionMeta; set { } }
    public bool IsFrozen => true;

    public void Freeze(HashSet<object> visited)
    {
        if (!visited.Add(this)) return;
        for (int i = 0; i < Fields.Length; i++)
            CollectionsLib.FreezeValue(Fields[i], visited);
    }

    public Value TransferTo(LuaState target, Func<Value, Value> copyChild)
    {
        var copy = new Value[Fields.Length];
        for (int i = 0; i < Fields.Length; i++) copy[i] = copyChild(Fields[i]);
        return Value.FromUserdata(new LuaUnionValue(target, UnionName, UnionId, CaseName, Tag, copy));
    }
}

/// <summary>
/// First-class C#-backed list (<c>List&lt;T&gt;</c>) with 1-based indexing, exact O(1) length
/// (safe with nil elements), unified Cameo dot methods, deep freezing, JSON array encoding,
/// and cross-VM value transfer.
/// </summary>
public sealed class LuaList : IUserdata, IFreezable, IValueTransferable
{
    private readonly LuaState _state;
    internal readonly List<Value> Items;
    internal bool Frozen;
    internal int Version;

    public LuaList(LuaState state, int capacity = 0)
    {
        _state = state;
        Items = capacity > 0 ? new List<Value>(capacity) : new List<Value>();
    }

    internal LuaList(LuaState state, List<Value> items, bool frozen = false)
    {
        _state = state;
        Items = items;
        Frozen = frozen;
    }

    public string TypeName => "List";
    public Table? Metatable { get => _state.ListMeta; set { } }
    public bool IsFrozen => Frozen;
    public int Count => Items.Count;
    /// <summary>The element at a zero-based position, for host functions that receive a List.</summary>
    public Value this[int index] => Items[index];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void CheckMutable() { if (Frozen) ThrowFrozen(); }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowFrozen() => throw new LuaException("cannot mutate frozen List");

    public void Freeze(HashSet<object> visited)
    {
        if (!visited.Add(this)) return;
        Frozen = true;
        for (int i = 0; i < Items.Count; i++)
            CollectionsLib.FreezeValue(Items[i], visited);
    }

    public Value TransferTo(LuaState target, Func<Value, Value> copyChild)
    {
        var copy = new List<Value>(Items.Count);
        for (int i = 0; i < Items.Count; i++) copy.Add(copyChild(Items[i]));
        return Value.FromUserdata(new LuaList(target, copy, Frozen));
    }
}

/// <summary>
/// First-class C#-backed insertion-ordered dictionary (<c>Dict&lt;K, V&gt;</c>) with exact O(1)
/// length, deterministic iteration order (Starlark-grade), unified Cameo dot methods, deep
/// freezing, JSON object encoding, and cross-VM value transfer.
/// </summary>
public sealed class LuaDict : IUserdata, IFreezable, IValueTransferable
{
    private readonly LuaState _state;
    internal readonly OrderedDictionary<Value, Value> Entries;
    internal bool Frozen;
    internal int Version;

    public LuaDict(LuaState state, int capacity = 0)
    {
        _state = state;
        Entries = capacity > 0
            ? new OrderedDictionary<Value, Value>(capacity, LuaValueKeyComparer.Instance)
            : new OrderedDictionary<Value, Value>(LuaValueKeyComparer.Instance);
    }

    internal LuaDict(LuaState state, OrderedDictionary<Value, Value> entries, bool frozen = false)
    {
        _state = state;
        Entries = entries;
        Frozen = frozen;
    }

    public string TypeName => "Dict";
    public Table? Metatable { get => _state.DictMeta; set { } }
    public bool IsFrozen => Frozen;
    public int Count => Entries.Count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void CheckMutable() { if (Frozen) ThrowFrozen(); }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowFrozen() => throw new LuaException("cannot mutate frozen Dict");

    internal static Value NormalizeKey(in Value key)
    {
        if (key.IsNil) throw new LuaException("Dict key cannot be nil");
        if (key.Kind == ValueKind.Float)
        {
            if (double.IsNaN(key.N)) throw new LuaException("Dict key cannot be NaN");
            if (LuaNumber.FloatToInteger(key.N, out long i)) return Value.FromInt(i);
        }
        return key;
    }

    public void Freeze(HashSet<object> visited)
    {
        if (!visited.Add(this)) return;
        Frozen = true;
        foreach (KeyValuePair<Value, Value> kv in Entries)
        {
            CollectionsLib.FreezeValue(kv.Key, visited);
            CollectionsLib.FreezeValue(kv.Value, visited);
        }
    }

    public Value TransferTo(LuaState target, Func<Value, Value> copyChild)
    {
        var copy = new OrderedDictionary<Value, Value>(Entries.Count, LuaValueKeyComparer.Instance);
        foreach (KeyValuePair<Value, Value> kv in Entries)
            copy[NormalizeKey(copyChild(kv.Key))] = copyChild(kv.Value);
        return Value.FromUserdata(new LuaDict(target, copy, Frozen));
    }
}

/// <summary>
/// First-class C#-backed insertion-ordered set (<c>Set&lt;T&gt;</c>) with exact O(1) lookup,
/// deterministic iteration order, set algebra (<c>|</c>, <c>&amp;</c>, <c>-</c>), deep freezing,
/// mutation-during-iteration guards, and cross-VM value transfer.
/// </summary>
public sealed class LuaSet : IUserdata, IFreezable, IValueTransferable
{
    private readonly LuaState _state;
    internal readonly OrderedDictionary<Value, byte> Items;
    internal bool Frozen;
    internal int Version;

    public LuaSet(LuaState state, int capacity = 0)
    {
        _state = state;
        Items = capacity > 0
            ? new OrderedDictionary<Value, byte>(capacity, LuaValueKeyComparer.Instance)
            : new OrderedDictionary<Value, byte>(LuaValueKeyComparer.Instance);
    }

    internal LuaSet(LuaState state, OrderedDictionary<Value, byte> items, bool frozen = false)
    {
        _state = state;
        Items = items;
        Frozen = frozen;
    }

    public string TypeName => "Set";
    public Table? Metatable { get => _state.SetMeta; set { } }
    public bool IsFrozen => Frozen;
    public int Count => Items.Count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void CheckMutable() { if (Frozen) ThrowFrozen(); }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowFrozen() => throw new LuaException("cannot mutate frozen Set");

    public void Freeze(HashSet<object> visited)
    {
        if (!visited.Add(this)) return;
        Frozen = true;
        foreach (KeyValuePair<Value, byte> kv in Items)
            CollectionsLib.FreezeValue(kv.Key, visited);
    }

    public Value TransferTo(LuaState target, Func<Value, Value> copyChild)
    {
        var copy = new OrderedDictionary<Value, byte>(Items.Count, LuaValueKeyComparer.Instance);
        foreach (KeyValuePair<Value, byte> kv in Items)
            copy[LuaDict.NormalizeKey(copyChild(kv.Key))] = 1;
        return Value.FromUserdata(new LuaSet(target, copy, Frozen));
    }
}

/// <summary>
/// Registers C#-backed <c>List</c>, <c>Dict</c>, <c>Set</c>, deep <c>freeze</c>/<c>isFrozen</c>,
/// Cameo collection iterators (<c>__cameo_iter1</c>/<c>__cameo_iter2</c>), membership (<c>__cameo_in</c>),
/// slicing (<c>__cameo_slice</c>), and chunked deterministic <c>parallel.map</c>.
/// </summary>
public static class CollectionsLib
{
    public static void Open(LuaState L)
    {
        OpenList(L);
        OpenDict(L);
        OpenSet(L);
        OpenUnionMeta(L);
        OpenParallel(L);
        L.Register(L.Globals, "snapshot", static (ref CallContext c) =>
        {
            c.CheckAny(0);
            return c.Return(new DataSnapshot(c.L).Create(c[0]));
        });
        L.Register(L.Globals, "freeze", static (ref CallContext c) =>
        {
            c.CheckAny(0);
            FreezeValue(c[0], new HashSet<object>(ReferenceEqualityComparer.Instance));
            return c.Return(c[0]);
        });
        L.Register(L.Globals, "isFrozen", static (ref CallContext c) =>
            c.Return(IsValueFrozen(c[0])));
        L.Register(L.Globals, "__cameo_iter1", static (ref CallContext c) => Iter1(ref c));
        L.Register(L.Globals, "__cameo_iter2", static (ref CallContext c) => Iter2(ref c));
        L.Register(L.Globals, "__cameo_in", static (ref CallContext c) => ContainsOp(ref c));
        L.Register(L.Globals, "__cameo_slice", static (ref CallContext c) => SliceOp(ref c));
    }

    /// <summary>Recursively freezes tables and <see cref="IFreezable"/> userdata values.</summary>
    public static void FreezeValue(in Value v, HashSet<object> visited)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (v.Kind == ValueKind.Table)
        {
            Table t = v.AsTable;
            if (!visited.Add(t)) return;
            t.Frozen = true;
            foreach (KeyValuePair<Value, Value> kv in t.Pairs())
            {
                FreezeValue(kv.Key, visited);
                FreezeValue(kv.Value, visited);
            }
        }
        else if (v.Kind == ValueKind.Userdata && v.O is IFreezable f)
        {
            f.Freeze(visited);
        }
        else if (v.Kind == ValueKind.Userdata && v.O is ResultLib.TaggedResult r)
        {
            if (visited.Add(r)) FreezeValue(r.Payload, visited);
        }
    }

    public static bool IsValueFrozen(in Value v) => v.Kind switch
    {
        ValueKind.Nil or ValueKind.Boolean or ValueKind.Integer or ValueKind.Float or ValueKind.String or ValueKind.Function => true,
        ValueKind.Table => v.AsTable.Frozen,
        ValueKind.Userdata when v.O is IFreezable f => f.IsFrozen,
        ValueKind.Userdata when v.O is Utf16String or ResultLib.TaggedResult => true,
        _ => false,
    };

    // ------------------------------------------------------------------ List<T>

    private static LuaList CheckList(ref CallContext c, int i)
    {
        if (c[i].O is LuaList l) return l;
        throw c.TypeError(i, "List");
    }

    private static void OpenList(LuaState L)
    {
        var lib = Table.Library(58);
        L.Register(lib, "new", static (ref CallContext c) =>
        {
            int cap = c.IsNoneOrNil(0) ? 0 : (int)Math.Clamp(c.CheckInt(0), 0, 1 << 24);
            return c.Return(Value.FromUserdata(new LuaList(c.L, cap)));
        });
        L.Register(lib, "of", static (ref CallContext c) =>
        {
            var list = new LuaList(c.L, c.Count);
            for (int i = 0; i < c.Count; i++) list.Items.Add(c[i]);
            return c.Return(Value.FromUserdata(list));
        });
        L.Register(lib, "from", static (ref CallContext c) =>
        {
            if (c[0].O is LuaList src)
                return c.Return(Value.FromUserdata(new LuaList(c.L, new List<Value>(src.Items))));
            if (c[0].O is LuaSet set)
            {
                var list = new LuaList(c.L, set.Items.Count);
                foreach (var kv in set.Items) list.Items.Add(kv.Key);
                return c.Return(Value.FromUserdata(list));
            }
            if (c[0].O is FloatArray fa)
            {
                var list = new LuaList(c.L, fa.Data.Length);
                foreach (double d in fa.Data) list.Items.Add(Value.FromFloat(d));
                return c.Return(Value.FromUserdata(list));
            }
            Table t = c.CheckTable(0);
            int n = t.Length;
            var res = new LuaList(c.L, n);
            for (int i = 1; i <= n; i++) res.Items.Add(t.GetInt(i));
            return c.Return(Value.FromUserdata(res));
        });
        L.Register(lib, "range", static (ref CallContext c) =>
        {
            long first = c.CheckInt(0), last = c.CheckInt(1), step = c.OptInt(2, 1);
            if (step == 0) throw c.ArgError(2, "step must not be zero");
            var res = new LuaList(c.L);
            for (long i = first; step > 0 ? i <= last : i >= last; i += step)
            {
                if (c.L.PollStep()) c.L.CheckAbortOrStep();
                res.Items.Add(Value.FromInt(i));
                c.L.CheckArrayLength(res.Items.Count);
                if (step > 0 ? i > long.MaxValue - step : i < long.MinValue - step) break;
            }
            return c.Return(Value.FromUserdata(res));
        });

        L.RegisterInstance<LuaList>(lib, "push", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            l.CheckMutable();
            for (int i = 1; i < c.Count; i++)
            {
                if (c.L.Profile is { } profile && l.Items.Count == l.Items.Capacity) profile.ListGrowths++;
                l.Items.Add(c[i]);
            }
            if (c.Count > 1) l.Version++;
            return c.Return(Value.FromInt(l.Items.Count));
        });
        L.RegisterInstance<LuaList>(lib, "pop", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            l.CheckMutable();
            if (l.Items.Count == 0) return c.Return(Value.Nil);
            int last = l.Items.Count - 1;
            Value v = l.Items[last];
            l.Items.RemoveAt(last);
            l.Version++;
            return c.Return(v);
        });
        L.RegisterInstance<LuaList>(lib, "len", static (ref CallContext c) =>
            c.Return(Value.FromInt(CheckList(ref c, 0).Items.Count)));
        L.RegisterInstance<LuaList>(lib, "isEmpty", static (ref CallContext c) =>
            c.Return(CheckList(ref c, 0).Items.Count == 0));
        L.RegisterInstance<LuaList>(lib, "get", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            long i = c.CheckInt(1);
            if ((ulong)i >= (ulong)l.Items.Count) return c.Return(Value.Nil);
            return c.Return(l.Items[(int)i]);
        });
        L.RegisterInstance<LuaList>(lib, "set", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            l.CheckMutable();
            long i = c.CheckInt(1);
            if ((ulong)i >= (ulong)l.Items.Count)
                throw c.ArgError(1, $"index {i} out of range 0..{l.Items.Count - 1}");
            l.Items[(int)i] = c[2];
            l.Version++;
            return c.Return();
        });
        L.RegisterInstance<LuaList>(lib, "insert", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            l.CheckMutable();
            long pos = c.CheckInt(1);
            if (pos < 0 || pos > l.Items.Count)
                throw c.ArgError(1, $"position {pos} out of range 0..{l.Items.Count}");
            l.Items.Insert((int)pos, c[2]);
            l.Version++;
            return c.Return();
        });
        L.RegisterInstance<LuaList>(lib, "remove", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            l.CheckMutable();
            if (l.Items.Count == 0) return c.Return(Value.Nil);
            long pos = c.OptInt(1, l.Items.Count - 1);
            if (pos < 0 || pos >= l.Items.Count)
                throw c.ArgError(1, $"position {pos} out of range 0..{l.Items.Count - 1}");
            Value v = l.Items[(int)pos];
            l.Items.RemoveAt((int)pos);
            l.Version++;
            return c.Return(v);
        });
        L.RegisterInstance<LuaList>(lib, "clear", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            l.CheckMutable();
            l.Items.Clear();
            l.Version++;
            return c.Return();
        });
        L.RegisterInstance<LuaList>(lib, "contains", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            Value target = c[1];
            for (int i = 0; i < l.Items.Count; i++)
                if (c.L.Equals(l.Items[i], target)) return c.Return(true);
            return c.Return(false);
        });
        L.RegisterInstance<LuaList>(lib, "indexOf", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            Value target = c[1];
            for (int i = 0; i < l.Items.Count; i++)
                if (c.L.Equals(l.Items[i], target)) return c.Return(Value.FromInt(i));
            return c.Return(Value.Nil);
        });
        L.RegisterInstance<LuaList>(lib, "slice", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            int n = l.Items.Count;
            long a = c.IsNoneOrNil(1) ? 0 : c.CheckInt(1);
            long b = c.IsNoneOrNil(2) ? n : c.CheckInt(2);
            if (a < 0) a = n + a;
            if (b < 0) b = n + b;
            int from = (int)Math.Clamp(a, 0, n);
            int to = (int)Math.Clamp(b, 0, n);
            var res = new LuaList(c.L, Math.Max(0, to - from));
            for (int i = from; i < to; i++) res.Items.Add(l.Items[i]);
            return c.Return(Value.FromUserdata(res));
        });
        L.RegisterInstance<LuaList>(lib, "join", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            string sep = c.OptString(1, "");
            var sb = new StringBuilder();
            for (int i = 0; i < l.Items.Count; i++)
            {
                if (i > 0) sb.Append(sep);
                sb.Append(c.L.ToStringMeta(l.Items[i]));
                c.L.CheckStringLength(sb.Length);
            }
            return c.Return(sb.ToString());
        });
        L.RegisterInstance<LuaList>(lib, "reverse", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            l.CheckMutable();
            l.Items.Reverse();
            l.Version++;
            return c.Return(c[0]);
        });
        L.RegisterInstance<LuaList>(lib, "reversed", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            var copy = new List<Value>(l.Items);
            copy.Reverse();
            return c.Return(Value.FromUserdata(new LuaList(c.L, copy)));
        });
        L.RegisterInstance<LuaList>(lib, "sort", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            l.CheckMutable();
            Value comp = c.IsNoneOrNil(1) ? Value.Nil : c.CheckFunction(1);
            var arr = l.Items.ToArray();
            LuaState state = c.L;
            MergeSort(state, arr, comp);
            l.Items.Clear();
            l.Items.AddRange(arr);
            l.Version++;
            return c.Return(c[0]);
        });
        L.RegisterInstance<LuaList>(lib, "sorted", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            Value comp = c.IsNoneOrNil(1) ? Value.Nil : c.CheckFunction(1);
            var arr = l.Items.ToArray();
            MergeSort(c.L, arr, comp);
            var copy = new List<Value>(arr.Length);
            copy.AddRange(arr);
            return c.Return(Value.FromUserdata(new LuaList(c.L, copy)));
        });
        L.RegisterInstance<LuaList>(lib, "sum", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            long isum = 0;
            double fsum = 0;
            bool isFloat = false;
            for (int i = 0; i < l.Items.Count; i++)
            {
                if (c.L.PollStep()) c.L.CheckAbortOrStep();
                Value v = l.Items[i];
                if (!isFloat && v.Kind == ValueKind.Integer) isum = unchecked(isum + v.I);
                else if (v.IsNumber)
                {
                    if (!isFloat) { fsum = isum; isFloat = true; }
                    fsum += v.AsDouble;
                }
                else throw new LuaException($"List.sum: item {i + 1} is {LuaState.TypeNameOf(v)}, expected number");
            }
            return c.Return(isFloat ? Value.FromFloat(fsum) : Value.FromInt(isum));
        });
        L.RegisterInstance<LuaList>(lib, "min", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            if (l.Items.Count == 0) return c.Return(Value.Nil);
            Value best = l.Items[0];
            for (int i = 1; i < l.Items.Count; i++)
            {
                if (c.L.PollStep()) c.L.CheckAbortOrStep();
                if (c.L.LessThan(l.Items[i], best)) best = l.Items[i];
            }
            return c.Return(best);
        });
        L.RegisterInstance<LuaList>(lib, "max", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            if (l.Items.Count == 0) return c.Return(Value.Nil);
            Value best = l.Items[0];
            for (int i = 1; i < l.Items.Count; i++)
            {
                if (c.L.PollStep()) c.L.CheckAbortOrStep();
                if (c.L.LessThan(best, l.Items[i])) best = l.Items[i];
            }
            return c.Return(best);
        });
        L.RegisterInstance<LuaList>(lib, "map", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            Value fn = c.CheckFunction(1);
            var res = new LuaList(c.L, l.Items.Count);
            for (int i = 0; i < l.Items.Count; i++)
            {
                if (c.L.PollStep()) c.L.CheckAbortOrStep();
                res.Items.Add(c.L.Call1(fn, l.Items[i], Value.FromInt(i)));
            }
            return c.Return(Value.FromUserdata(res));
        });
        L.RegisterInstance<LuaList>(lib, "filter", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            Value fn = c.CheckFunction(1);
            var res = new LuaList(c.L);
            for (int i = 0; i < l.Items.Count; i++)
            {
                if (c.L.PollStep()) c.L.CheckAbortOrStep();
                if (c.L.Call1(fn, l.Items[i], Value.FromInt(i)).IsTruthy)
                    res.Items.Add(l.Items[i]);
            }
            return c.Return(Value.FromUserdata(res));
        });
        L.RegisterInstance<LuaList>(lib, "reduce", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            Value acc = c[1];
            Value fn = c.CheckFunction(2);
            for (int i = 0; i < l.Items.Count; i++)
            {
                if (c.L.PollStep()) c.L.CheckAbortOrStep();
                acc = c.L.Call1(fn, acc, l.Items[i], Value.FromInt(i));
            }
            return c.Return(acc);
        });
        L.RegisterInstance<LuaList>(lib, "fold", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            Value acc = c[1];
            Value fn = c.CheckFunction(2);
            for (int i = 0; i < l.Items.Count; i++)
            {
                if (c.L.PollStep()) c.L.CheckAbortOrStep();
                acc = c.L.Call1(fn, acc, l.Items[i], Value.FromInt(i));
            }
            return c.Return(acc);
        });
        L.RegisterInstance<LuaList>(lib, "scan", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            Value acc = c[1];
            Value fn = c.CheckFunction(2);
            var res = new LuaList(c.L, l.Items.Count + 1);
            res.Items.Add(acc);
            for (int i = 0; i < l.Items.Count; i++)
            {
                if (c.L.PollStep()) c.L.CheckAbortOrStep();
                acc = c.L.Call1(fn, acc, l.Items[i], Value.FromInt(i));
                res.Items.Add(acc);
            }
            return c.Return(Value.FromUserdata(res));
        });
        L.RegisterInstance<LuaList>(lib, "flatMap", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            Value fn = c.CheckFunction(1);
            var res = new LuaList(c.L);
            for (int i = 0; i < l.Items.Count; i++)
            {
                if (c.L.PollStep()) c.L.CheckAbortOrStep();
                Value inner = c.L.Call1(fn, l.Items[i], Value.FromInt(i));
                if (inner.IsNil) continue;
                if (inner.O is LuaList il) res.Items.AddRange(il.Items);
                else if (inner.O is LuaSet iset) { foreach (var kv in iset.Items) res.Items.Add(kv.Key); }
                else if (inner.O is LuaQuery iq) { for (int j = 1, m = iq.Items.Length; j <= m; j++) res.Items.Add(iq.Items.GetInt(j)); }
                else if (inner.Kind == ValueKind.Table) { Table t = inner.AsTable; for (int j = 1, m = t.Length; j <= m; j++) res.Items.Add(t.GetInt(j)); }
                else throw new LuaException($"List.flatMap: callback returned {LuaState.TypeNameOf(inner)} for item {i + 1}, expected List or table");
            }
            return c.Return(Value.FromUserdata(res));
        });
        L.RegisterInstance<LuaList>(lib, "zip", static (ref CallContext c) =>
        {
            LuaList a = CheckList(ref c, 0);
            LuaList b = CheckList(ref c, 1);
            int n = Math.Min(a.Items.Count, b.Items.Count);
            var res = new LuaList(c.L, n);
            for (int i = 0; i < n; i++)
            {
                if (c.L.PollStep()) c.L.CheckAbortOrStep();
                var pair = new Table(2, 0);
                pair.SetInt(1, a.Items[i]);
                pair.SetInt(2, b.Items[i]);
                res.Items.Add(Value.FromTable(pair));
            }
            return c.Return(Value.FromUserdata(res));
        });
        L.RegisterInstance<LuaList>(lib, "enumerate", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            var res = new LuaList(c.L, l.Items.Count);
            for (int i = 0; i < l.Items.Count; i++)
            {
                if (c.L.PollStep()) c.L.CheckAbortOrStep();
                var pair = new Table(2, 0);
                pair.SetInt(1, Value.FromInt(i));
                pair.SetInt(2, l.Items[i]);
                res.Items.Add(Value.FromTable(pair));
            }
            return c.Return(Value.FromUserdata(res));
        });
        L.RegisterInstance<LuaList>(lib, "take", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            long count = c.CheckInt(1);
            int n = (int)Math.Clamp(count, 0, l.Items.Count);
            var res = new LuaList(c.L, n);
            for (int i = 0; i < n; i++) res.Items.Add(l.Items[i]);
            return c.Return(Value.FromUserdata(res));
        });
        L.RegisterInstance<LuaList>(lib, "skip", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            long count = c.CheckInt(1);
            int start = (int)Math.Clamp(count, 0, l.Items.Count);
            var res = new LuaList(c.L, l.Items.Count - start);
            for (int i = start; i < l.Items.Count; i++) res.Items.Add(l.Items[i]);
            return c.Return(Value.FromUserdata(res));
        });
        L.RegisterInstance<LuaList>(lib, "chunk", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            long rawSize = c.CheckInt(1);
            if (rawSize <= 0) throw c.ArgError(1, "chunk size must be positive");
            int size = (int)Math.Min(rawSize, int.MaxValue);
            var res = new LuaList(c.L);
            for (int i = 0; i < l.Items.Count; i += size)
            {
                if (c.L.PollStep()) c.L.CheckAbortOrStep();
                int end = Math.Min(i + size, l.Items.Count);
                var part = new LuaList(c.L, end - i);
                for (int j = i; j < end; j++) part.Items.Add(l.Items[j]);
                res.Items.Add(Value.FromUserdata(part));
            }
            return c.Return(Value.FromUserdata(res));
        });
        L.RegisterInstance<LuaList>(lib, "windowed", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            long rawSize = c.CheckInt(1);
            if (rawSize <= 0) throw c.ArgError(1, "window size must be positive");
            int size = (int)Math.Min(rawSize, int.MaxValue);
            var res = new LuaList(c.L);
            if (size <= l.Items.Count)
            {
                for (int i = 0; i <= l.Items.Count - size; i++)
                {
                    if (c.L.PollStep()) c.L.CheckAbortOrStep();
                    var win = new LuaList(c.L, size);
                    for (int j = 0; j < size; j++) win.Items.Add(l.Items[i + j]);
                    res.Items.Add(Value.FromUserdata(win));
                }
            }
            return c.Return(Value.FromUserdata(res));
        });
        L.RegisterInstance<LuaList>(lib, "distinct", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            var res = new LuaList(c.L);
            var seen = new HashSet<Value>(LuaValueKeyComparer.Instance);
            bool seenNil = false;
            for (int i = 0; i < l.Items.Count; i++)
            {
                if (c.L.PollStep()) c.L.CheckAbortOrStep();
                Value v = l.Items[i];
                if (v.IsNil)
                {
                    if (!seenNil) { seenNil = true; res.Items.Add(v); }
                }
                else if (seen.Add(LuaDict.NormalizeKey(v)))
                {
                    res.Items.Add(v);
                }
            }
            return c.Return(Value.FromUserdata(res));
        });
        L.RegisterInstance<LuaList>(lib, "distinctBy", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            Value fn = c.CheckFunction(1);
            var res = new LuaList(c.L);
            var seen = new HashSet<Value>(LuaValueKeyComparer.Instance);
            bool seenNil = false;
            for (int i = 0; i < l.Items.Count; i++)
            {
                if (c.L.PollStep()) c.L.CheckAbortOrStep();
                Value key = c.L.Call1(fn, l.Items[i], Value.FromInt(i));
                if (key.IsNil)
                {
                    if (!seenNil) { seenNil = true; res.Items.Add(l.Items[i]); }
                }
                else if (seen.Add(LuaDict.NormalizeKey(key)))
                {
                    res.Items.Add(l.Items[i]);
                }
            }
            return c.Return(Value.FromUserdata(res));
        });
        L.RegisterInstance<LuaList>(lib, "groupBy", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            Value fn = c.CheckFunction(1);
            var dict = new LuaDict(c.L);
            for (int i = 0; i < l.Items.Count; i++)
            {
                if (c.L.PollStep()) c.L.CheckAbortOrStep();
                Value item = l.Items[i];
                Value k = LuaDict.NormalizeKey(c.L.Call1(fn, item, Value.FromInt(i)));
                if (!dict.Entries.TryGetValue(k, out Value bucketVal) || bucketVal.O is not LuaList bucket)
                {
                    bucket = new LuaList(c.L);
                    dict.Entries[k] = Value.FromUserdata(bucket);
                }
                bucket.Items.Add(item);
            }
            return c.Return(Value.FromUserdata(dict));
        });
        L.RegisterInstance<LuaList>(lib, "partition", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            Value fn = c.CheckFunction(1);
            var yes = new LuaList(c.L);
            var no = new LuaList(c.L);
            for (int i = 0; i < l.Items.Count; i++)
            {
                if (c.L.PollStep()) c.L.CheckAbortOrStep();
                Value item = l.Items[i];
                (c.L.Call1(fn, item, Value.FromInt(i)).IsTruthy ? yes : no).Items.Add(item);
            }
            return c.Return(Value.FromUserdata(yes), Value.FromUserdata(no));
        });
        L.RegisterInstance<LuaList>(lib, "sortBy", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            Value fn = c.CheckFunction(1);
            bool desc = c[2].IsTruthy;
            int n = l.Items.Count;
            var keys = new Value[n];
            var order = new int[n];
            for (int i = 0; i < n; i++)
            {
                if (c.L.PollStep()) c.L.CheckAbortOrStep();
                keys[i] = c.L.Call1(fn, l.Items[i], Value.FromInt(i));
                order[i] = i;
            }
            // Stable merge sort on indices so equal keys preserve original order.
            if (n > 1)
            {
                var buf = new int[n];
                for (int width = 1; width < n; width <<= 1)
                {
                    for (int lo = 0; lo < n; lo += width << 1)
                    {
                        int mid = Math.Min(lo + width, n);
                        int hi = Math.Min(lo + (width << 1), n);
                        int a = lo, b = mid, k = lo;
                        while (a < mid && b < hi)
                        {
                            if (c.L.PollStep()) c.L.CheckAbortOrStep();
                            bool bBeforeA = desc
                                ? c.L.LessThan(keys[order[a]], keys[order[b]])
                                : c.L.LessThan(keys[order[b]], keys[order[a]]);
                            buf[k++] = bBeforeA ? order[b++] : order[a++];
                        }
                        while (a < mid) buf[k++] = order[a++];
                        while (b < hi) buf[k++] = order[b++];
                    }
                    Array.Copy(buf, order, n);
                }
            }
            var res = new LuaList(c.L, n);
            for (int i = 0; i < n; i++) res.Items.Add(l.Items[order[i]]);
            return c.Return(Value.FromUserdata(res));
        });
        L.RegisterInstance<LuaList>(lib, "minBy", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            Value fn = c.CheckFunction(1);
            if (l.Items.Count == 0) return c.Return(Value.Nil);
            Value bestItem = l.Items[0];
            Value bestKey = c.L.Call1(fn, bestItem, Value.FromInt(0));
            for (int i = 1; i < l.Items.Count; i++)
            {
                if (c.L.PollStep()) c.L.CheckAbortOrStep();
                Value key = c.L.Call1(fn, l.Items[i], Value.FromInt(i));
                if (c.L.LessThan(key, bestKey)) { bestKey = key; bestItem = l.Items[i]; }
            }
            return c.Return(bestItem);
        });
        L.RegisterInstance<LuaList>(lib, "maxBy", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            Value fn = c.CheckFunction(1);
            if (l.Items.Count == 0) return c.Return(Value.Nil);
            Value bestItem = l.Items[0];
            Value bestKey = c.L.Call1(fn, bestItem, Value.FromInt(0));
            for (int i = 1; i < l.Items.Count; i++)
            {
                if (c.L.PollStep()) c.L.CheckAbortOrStep();
                Value key = c.L.Call1(fn, l.Items[i], Value.FromInt(i));
                if (c.L.LessThan(bestKey, key)) { bestKey = key; bestItem = l.Items[i]; }
            }
            return c.Return(bestItem);
        });
        L.RegisterInstance<LuaList>(lib, "sumBy", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            Value fn = c.CheckFunction(1);
            long isum = 0;
            double fsum = 0;
            bool isFloat = false;
            for (int i = 0; i < l.Items.Count; i++)
            {
                if (c.L.PollStep()) c.L.CheckAbortOrStep();
                Value v = c.L.Call1(fn, l.Items[i], Value.FromInt(i));
                if (!isFloat && v.Kind == ValueKind.Integer) isum = unchecked(isum + v.I);
                else if (v.IsNumber)
                {
                    if (!isFloat) { fsum = isum; isFloat = true; }
                    fsum += v.AsDouble;
                }
                else throw new LuaException($"List.sumBy: callback returned {LuaState.TypeNameOf(v)} for item {i + 1}, expected number");
            }
            return c.Return(isFloat ? Value.FromFloat(fsum) : Value.FromInt(isum));
        });
        L.RegisterInstance<LuaList>(lib, "find", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            Value fn = c.CheckFunction(1);
            for (int i = 0; i < l.Items.Count; i++)
            {
                if (c.L.PollStep()) c.L.CheckAbortOrStep();
                if (c.L.Call1(fn, l.Items[i], Value.FromInt(i)).IsTruthy) return c.Return(l.Items[i]);
            }
            return c.Return(Value.Nil);
        });
        L.RegisterInstance<LuaList>(lib, "first", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            if (c.IsNoneOrNil(1)) return c.Return(l.Items.Count > 0 ? l.Items[0] : Value.Nil);
            Value fn = c.CheckFunction(1);
            for (int i = 0; i < l.Items.Count; i++)
            {
                if (c.L.PollStep()) c.L.CheckAbortOrStep();
                if (c.L.Call1(fn, l.Items[i], Value.FromInt(i)).IsTruthy) return c.Return(l.Items[i]);
            }
            return c.Return(Value.Nil);
        });
        L.RegisterInstance<LuaList>(lib, "last", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            if (c.IsNoneOrNil(1)) return c.Return(l.Items.Count > 0 ? l.Items[^1] : Value.Nil);
            Value fn = c.CheckFunction(1);
            for (int i = l.Items.Count - 1; i >= 0; i--)
            {
                if (c.L.PollStep()) c.L.CheckAbortOrStep();
                if (c.L.Call1(fn, l.Items[i], Value.FromInt(i)).IsTruthy) return c.Return(l.Items[i]);
            }
            return c.Return(Value.Nil);
        });
        L.RegisterInstance<LuaList>(lib, "count", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            if (c.IsNoneOrNil(1)) return c.Return(Value.FromInt(l.Items.Count));
            Value fn = c.CheckFunction(1);
            long total = 0;
            for (int i = 0; i < l.Items.Count; i++)
            {
                if (c.L.PollStep()) c.L.CheckAbortOrStep();
                if (c.L.Call1(fn, l.Items[i], Value.FromInt(i)).IsTruthy) total++;
            }
            return c.Return(Value.FromInt(total));
        });
        L.RegisterInstance<LuaList>(lib, "toDict", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            Value keyFn = c.CheckFunction(1);
            Value valFn = c.IsNoneOrNil(2) ? Value.Nil : c.CheckFunction(2);
            var dict = new LuaDict(c.L, l.Items.Count);
            for (int i = 0; i < l.Items.Count; i++)
            {
                if (c.L.PollStep()) c.L.CheckAbortOrStep();
                Value item = l.Items[i];
                Value k = LuaDict.NormalizeKey(c.L.Call1(keyFn, item, Value.FromInt(i)));
                Value v = valFn.IsNil ? item : c.L.Call1(valFn, item, Value.FromInt(i));
                dict.Entries[k] = v;
            }
            return c.Return(Value.FromUserdata(dict));
        });
        L.RegisterInstance<LuaList>(lib, "toSet", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            var set = new LuaSet(c.L, l.Items.Count);
            for (int i = 0; i < l.Items.Count; i++)
            {
                if (c.L.PollStep()) c.L.CheckAbortOrStep();
                set.Items[LuaDict.NormalizeKey(l.Items[i])] = 0;
            }
            return c.Return(Value.FromUserdata(set));
        });
        L.RegisterInstance<LuaList>(lib, "any", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            Value fn = c.CheckFunction(1);
            for (int i = 0; i < l.Items.Count; i++)
            {
                if (c.L.PollStep()) c.L.CheckAbortOrStep();
                if (c.L.Call1(fn, l.Items[i], Value.FromInt(i)).IsTruthy) return c.Return(true);
            }
            return c.Return(false);
        });
        L.RegisterInstance<LuaList>(lib, "all", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            Value fn = c.CheckFunction(1);
            for (int i = 0; i < l.Items.Count; i++)
            {
                if (c.L.PollStep()) c.L.CheckAbortOrStep();
                if (!c.L.Call1(fn, l.Items[i], Value.FromInt(i)).IsTruthy) return c.Return(false);
            }
            return c.Return(true);
        });
        L.RegisterInstance<LuaList>(lib, "extend", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            l.CheckMutable();
            if (c[1].O is LuaList other)
            {
                c.L.CheckArrayLength((long)l.Items.Count + other.Items.Count);
                if (ReferenceEquals(l, other)) l.Items.AddRange(other.Items.ToArray());
                else l.Items.AddRange(other.Items);
            }
            else
            {
                Table t = c.CheckTable(1);
                int n = t.Length;
                for (int i = 1; i <= n; i++) l.Items.Add(t.GetInt(i));
            }
            l.Version++;
            return c.Return(c[0]);
        });
        L.RegisterInstance<LuaList>(lib, "clone", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            return c.Return(Value.FromUserdata(new LuaList(c.L, new List<Value>(l.Items))));
        });
        L.RegisterInstance<LuaList>(lib, "toTable", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            var t = new Table(l.Items.Count, 0);
            for (int i = 0; i < l.Items.Count; i++) t.SetInt(i + 1, l.Items[i]);
            return c.Return(Value.FromTable(t));
        });
        L.RegisterInstance<LuaList>(lib, "freeze", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            l.Freeze(new HashSet<object>(ReferenceEqualityComparer.Instance));
            return c.Return(c[0]);
        });
        L.RegisterInstance<LuaList>(lib, "isFrozen", static (ref CallContext c) =>
            c.Return(CheckList(ref c, 0).Frozen));
        L.RegisterInstance<LuaList>(lib, "parallelMap", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            Value fn = c.CheckFunction(1);
            LuaList result = ParallelMapList(c.L, l.Items, fn);
            return c.Return(Value.FromUserdata(result));
        });

        Table mt = L.ListMeta;
        mt.SetStr("__name", "List");
        L.Register(mt, "__len", static (ref CallContext c) => c.Return(Value.FromInt(CheckList(ref c, 0).Items.Count)));
        L.Register(mt, "__index", (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            Value k = c[1];
            if (k.Kind == ValueKind.String) return c.Return(lib.GetStr(k.AsString));
            if (k.TryToInteger(out long i))
                return c.Return((ulong)i < (ulong)l.Items.Count ? l.Items[(int)i] : Value.Nil);
            return c.Return(Value.Nil);
        });
        L.Register(mt, "__newindex", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            l.CheckMutable();
            Value k = c[1];
            if (k.IsString || !k.TryToInteger(out long i))
                throw new LuaException($"attempt to set field '{k}' of a List");
            if (i >= 0 && i < l.Items.Count) { l.Items[(int)i] = c[2]; l.Version++; return 0; }
            if (i == l.Items.Count) { l.Items.Add(c[2]); l.Version++; return 0; }
            throw new LuaException($"index {i} is outside the List (length {l.Items.Count})");
        });
        L.Register(mt, "__pairs", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            int startVersion = l.Version;
            Value iter = Value.FromFunction((ref CallContext ic) =>
            {
                LuaList list = CheckList(ref ic, 0);
                if (list.Version != startVersion) throw new LuaException("List was modified during iteration");
                long idx = ic[1].IsNil ? 0 : ic.CheckInt(1) + 1;
                if (idx < 0 || idx >= list.Items.Count) return ic.Return(Value.Nil);
                return ic.Return(Value.FromInt(idx), list.Items[(int)idx]);
            }, "list_iter");
            return c.Return(iter, c[0], Value.Nil);
        });
        L.Register(mt, "__eq", static (ref CallContext c) =>
        {
            if (c[0].O is not LuaList a || c[1].O is not LuaList b) return c.Return(false);
            if (ReferenceEquals(a, b)) return c.Return(true);
            if (a.Items.Count != b.Items.Count) return c.Return(false);
            for (int i = 0; i < a.Items.Count; i++)
                if (!c.L.Equals(a.Items[i], b.Items[i])) return c.Return(false);
            return c.Return(true);
        });
        L.Register(mt, "__add", static (ref CallContext c) =>
        {
            LuaList a = CheckList(ref c, 0);
            LuaList b = CheckList(ref c, 1);
            long total = (long)a.Items.Count + b.Items.Count;
            c.L.CheckArrayLength(total);
            var combined = new List<Value>((int)total);
            combined.AddRange(a.Items);
            combined.AddRange(b.Items);
            return c.Return(Value.FromUserdata(new LuaList(c.L, combined)));
        });
        L.Register(mt, "__tostring", static (ref CallContext c) =>
        {
            LuaList l = CheckList(ref c, 0);
            var sb = new StringBuilder("[");
            for (int i = 0; i < l.Items.Count; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(c.L.ToStringMeta(l.Items[i]));
                if (sb.Length > 4096) { sb.Append(", ..."); break; }
            }
            sb.Append(']');
            return c.Return(sb.ToString());
        });

        var initialArgs = new LuaList(L);
        for (int i = 0; i < L.ScriptArgs.Length; i++) initialArgs.Items.Add(Value.FromText(L.ScriptArgs[i]));
        L.Globals.SetStr("args", Value.FromUserdata(initialArgs));
        L.Globals.SetStr("List", lib);
        L.LoadedModules.SetStr("List", lib);
    }

    // ------------------------------------------------------------------ Dict<K, V>

    private static LuaDict CheckDict(ref CallContext c, int i)
    {
        if (c[i].O is LuaDict d) return d;
        throw c.TypeError(i, "Dict");
    }

    private static void OpenDict(LuaState L)
    {
        var lib = Table.Library(21);
        L.Register(lib, "new", static (ref CallContext c) =>
        {
            int cap = c.IsNoneOrNil(0) ? 0 : (int)Math.Clamp(c.CheckInt(0), 0, 1 << 24);
            return c.Return(Value.FromUserdata(new LuaDict(c.L, cap)));
        });
        L.Register(lib, "from", static (ref CallContext c) =>
        {
            if (c[0].O is LuaDict src)
            {
                var copy = new OrderedDictionary<Value, Value>(src.Entries.Count, LuaValueKeyComparer.Instance);
                foreach (KeyValuePair<Value, Value> kv in src.Entries) copy[kv.Key] = kv.Value;
                return c.Return(Value.FromUserdata(new LuaDict(c.L, copy)));
            }
            Table t = c.CheckTable(0);
            var dict = new LuaDict(c.L);
            foreach (KeyValuePair<Value, Value> kv in t.Pairs())
                dict.Entries[LuaDict.NormalizeKey(kv.Key)] = kv.Value;
            return c.Return(Value.FromUserdata(dict));
        });

        L.RegisterInstance<LuaDict>(lib, "get", static (ref CallContext c) =>
        {
            LuaDict d = CheckDict(ref c, 0);
            if (c[1].IsNil) return c.Return(Value.Nil);
            Value k = LuaDict.NormalizeKey(c[1]);
            return c.Return(d.Entries.TryGetValue(k, out Value v) ? v : Value.Nil);
        });
        L.RegisterInstance<LuaDict>(lib, "getOr", static (ref CallContext c) =>
        {
            LuaDict d = CheckDict(ref c, 0);
            if (c[1].IsNil) return c.Return(c[2]);
            Value k = LuaDict.NormalizeKey(c[1]);
            return c.Return(d.Entries.TryGetValue(k, out Value v) ? v : c[2]);
        });
        L.RegisterInstance<LuaDict>(lib, "set", static (ref CallContext c) =>
        {
            LuaDict d = CheckDict(ref c, 0);
            d.CheckMutable();
            Value k = LuaDict.NormalizeKey(c[1]);
            d.Entries[k] = c[2];
            d.Version++;
            return c.Return(c[0]);
        });
        L.RegisterInstance<LuaDict>(lib, "has", static (ref CallContext c) =>
        {
            LuaDict d = CheckDict(ref c, 0);
            if (c[1].IsNil) return c.Return(false);
            if (c[1].Kind == ValueKind.Float && double.IsNaN(c[1].N)) return c.Return(false);
            return c.Return(d.Entries.ContainsKey(LuaDict.NormalizeKey(c[1])));
        });
        L.RegisterInstance<LuaDict>(lib, "delete", static (ref CallContext c) =>
        {
            LuaDict d = CheckDict(ref c, 0);
            d.CheckMutable();
            if (c[1].IsNil) return c.Return(false);
            bool removed = d.Entries.Remove(LuaDict.NormalizeKey(c[1]));
            if (removed) d.Version++;
            return c.Return(removed);
        });
        L.RegisterInstance<LuaDict>(lib, "pop", static (ref CallContext c) =>
        {
            LuaDict d = CheckDict(ref c, 0);
            d.CheckMutable();
            if (!c[1].IsNil && !(c[1].Kind == ValueKind.Float && double.IsNaN(c[1].N)))
            {
                Value k = LuaDict.NormalizeKey(c[1]);
                if (d.Entries.TryGetValue(k, out Value existing))
                {
                    d.Entries.Remove(k);
                    d.Version++;
                    return c.Return(existing);
                }
            }
            return c.Return(c.Count >= 3 ? c[2] : Value.Nil);
        });
        L.RegisterInstance<LuaDict>(lib, "setDefault", static (ref CallContext c) =>
        {
            LuaDict d = CheckDict(ref c, 0);
            Value k = LuaDict.NormalizeKey(c[1]);
            if (d.Entries.TryGetValue(k, out Value existing))
                return c.Return(existing);
            d.CheckMutable();
            Value def = c.Count >= 3 ? c[2] : Value.Nil;
            d.Entries[k] = def;
            d.Version++;
            return c.Return(def);
        });
        L.RegisterInstance<LuaDict>(lib, "clear", static (ref CallContext c) =>
        {
            LuaDict d = CheckDict(ref c, 0);
            d.CheckMutable();
            d.Entries.Clear();
            d.Version++;
            return c.Return();
        });
        L.RegisterInstance<LuaDict>(lib, "len", static (ref CallContext c) =>
            c.Return(Value.FromInt(CheckDict(ref c, 0).Entries.Count)));
        L.RegisterInstance<LuaDict>(lib, "isEmpty", static (ref CallContext c) =>
            c.Return(CheckDict(ref c, 0).Entries.Count == 0));
        L.RegisterInstance<LuaDict>(lib, "keys", static (ref CallContext c) =>
        {
            LuaDict d = CheckDict(ref c, 0);
            var list = new LuaList(c.L, d.Entries.Count);
            foreach (KeyValuePair<Value, Value> kv in d.Entries) list.Items.Add(kv.Key);
            return c.Return(Value.FromUserdata(list));
        });
        L.RegisterInstance<LuaDict>(lib, "values", static (ref CallContext c) =>
        {
            LuaDict d = CheckDict(ref c, 0);
            var list = new LuaList(c.L, d.Entries.Count);
            foreach (KeyValuePair<Value, Value> kv in d.Entries) list.Items.Add(kv.Value);
            return c.Return(Value.FromUserdata(list));
        });
        L.RegisterInstance<LuaDict>(lib, "items", static (ref CallContext c) =>
        {
            LuaDict d = CheckDict(ref c, 0);
            var list = new LuaList(c.L, d.Entries.Count);
            foreach (KeyValuePair<Value, Value> kv in d.Entries)
            {
                var pair = new Table(2, 0);
                pair.SetInt(1, kv.Key);
                pair.SetInt(2, kv.Value);
                list.Items.Add(Value.FromTable(pair));
            }
            return c.Return(Value.FromUserdata(list));
        });
        L.RegisterInstance<LuaDict>(lib, "merge", static (ref CallContext c) =>
        {
            LuaDict a = CheckDict(ref c, 0);
            var merged = new OrderedDictionary<Value, Value>(a.Entries.Count, LuaValueKeyComparer.Instance);
            foreach (KeyValuePair<Value, Value> kv in a.Entries) merged[kv.Key] = kv.Value;
            if (c[1].O is LuaDict b)
                foreach (KeyValuePair<Value, Value> kv in b.Entries) merged[kv.Key] = kv.Value;
            else
                foreach (KeyValuePair<Value, Value> kv in c.CheckTable(1).Pairs())
                    merged[LuaDict.NormalizeKey(kv.Key)] = kv.Value;
            return c.Return(Value.FromUserdata(new LuaDict(c.L, merged)));
        });
        L.RegisterInstance<LuaDict>(lib, "update", static (ref CallContext c) =>
        {
            LuaDict a = CheckDict(ref c, 0);
            a.CheckMutable();
            if (c[1].O is LuaDict b)
            {
                if (!ReferenceEquals(a, b))
                    foreach (KeyValuePair<Value, Value> kv in b.Entries) a.Entries[kv.Key] = kv.Value;
            }
            else
            {
                foreach (KeyValuePair<Value, Value> kv in c.CheckTable(1).Pairs())
                    a.Entries[LuaDict.NormalizeKey(kv.Key)] = kv.Value;
            }
            a.Version++;
            return c.Return(c[0]);
        });
        L.RegisterInstance<LuaDict>(lib, "clone", static (ref CallContext c) =>
        {
            LuaDict d = CheckDict(ref c, 0);
            var copy = new OrderedDictionary<Value, Value>(d.Entries.Count, LuaValueKeyComparer.Instance);
            foreach (KeyValuePair<Value, Value> kv in d.Entries) copy[kv.Key] = kv.Value;
            return c.Return(Value.FromUserdata(new LuaDict(c.L, copy)));
        });
        L.RegisterInstance<LuaDict>(lib, "toTable", static (ref CallContext c) =>
        {
            LuaDict d = CheckDict(ref c, 0);
            var t = new Table(0, d.Entries.Count);
            foreach (KeyValuePair<Value, Value> kv in d.Entries) t.Set(kv.Key, kv.Value);
            return c.Return(Value.FromTable(t));
        });
        L.RegisterInstance<LuaDict>(lib, "freeze", static (ref CallContext c) =>
        {
            LuaDict d = CheckDict(ref c, 0);
            d.Freeze(new HashSet<object>(ReferenceEqualityComparer.Instance));
            return c.Return(c[0]);
        });
        L.RegisterInstance<LuaDict>(lib, "isFrozen", static (ref CallContext c) =>
            c.Return(CheckDict(ref c, 0).Frozen));

        Table mt = L.DictMeta;
        mt.SetStr("__name", "Dict");
        L.Register(mt, "__len", static (ref CallContext c) => c.Return(Value.FromInt(CheckDict(ref c, 0).Entries.Count)));
        L.Register(mt, "__index", (ref CallContext c) =>
        {
            LuaDict d = CheckDict(ref c, 0);
            Value k = c[1];
            if (k.Kind == ValueKind.String)
            {
                Value method = lib.GetStr(k.AsString);
                if (!method.IsNil) return c.Return(method);
            }
            if (k.IsNil || (k.Kind == ValueKind.Float && double.IsNaN(k.N))) return c.Return(Value.Nil);
            return c.Return(d.Entries.TryGetValue(LuaDict.NormalizeKey(k), out Value v) ? v : Value.Nil);
        });
        L.Register(mt, "__newindex", static (ref CallContext c) =>
        {
            LuaDict d = CheckDict(ref c, 0);
            d.CheckMutable();
            Value k = LuaDict.NormalizeKey(c[1]);
            if (c[2].IsNil) d.Entries.Remove(k);
            else d.Entries[k] = c[2];
            d.Version++;
            return 0;
        });
        L.Register(mt, "__pairs", static (ref CallContext c) =>
        {
            LuaDict d = CheckDict(ref c, 0);
            int startVersion = d.Version;
            var snap = new KeyValuePair<Value, Value>[d.Entries.Count];
            int idx = 0;
            foreach (KeyValuePair<Value, Value> kv in d.Entries) snap[idx++] = kv;
            int pos = 0;
            Value iter = Value.FromFunction((ref CallContext ic) =>
            {
                if (d.Version != startVersion) throw new LuaException("Dict was modified during iteration");
                if (pos >= snap.Length) return ic.Return(Value.Nil);
                var kv = snap[pos++];
                return ic.Return(kv.Key, kv.Value);
            }, "dict_iter");
            return c.Return(iter, c[0], Value.Nil);
        });
        L.Register(mt, "__eq", static (ref CallContext c) =>
        {
            if (c[0].O is not LuaDict a || c[1].O is not LuaDict b) return c.Return(false);
            if (ReferenceEquals(a, b)) return c.Return(true);
            if (a.Entries.Count != b.Entries.Count) return c.Return(false);
            foreach (KeyValuePair<Value, Value> kv in a.Entries)
                if (!b.Entries.TryGetValue(kv.Key, out Value bv) || !c.L.Equals(kv.Value, bv)) return c.Return(false);
            return c.Return(true);
        });
        L.Register(mt, "__bor", static (ref CallContext c) =>
        {
            LuaDict a = CheckDict(ref c, 0);
            var merged = new OrderedDictionary<Value, Value>(a.Entries.Count, LuaValueKeyComparer.Instance);
            foreach (KeyValuePair<Value, Value> kv in a.Entries) merged[kv.Key] = kv.Value;
            if (c[1].O is LuaDict b)
                foreach (KeyValuePair<Value, Value> kv in b.Entries) merged[kv.Key] = kv.Value;
            else
                foreach (KeyValuePair<Value, Value> kv in c.CheckTable(1).Pairs())
                    merged[LuaDict.NormalizeKey(kv.Key)] = kv.Value;
            return c.Return(Value.FromUserdata(new LuaDict(c.L, merged)));
        });
        L.Register(mt, "__tostring", static (ref CallContext c) =>
        {
            LuaDict d = CheckDict(ref c, 0);
            var sb = new StringBuilder("{");
            int i = 0;
            foreach (KeyValuePair<Value, Value> kv in d.Entries)
            {
                if (i++ > 0) sb.Append(", ");
                sb.Append(c.L.ToStringMeta(kv.Key)).Append(" = ").Append(c.L.ToStringMeta(kv.Value));
                if (sb.Length > 4096) { sb.Append(", ..."); break; }
            }
            sb.Append('}');
            return c.Return(sb.ToString());
        });

        L.Globals.SetStr("Dict", lib);
        L.LoadedModules.SetStr("Dict", lib);
    }

    // ------------------------------------------------------------------ Set<T>

    private static LuaSet CheckSet(ref CallContext c, int i)
    {
        if (c[i].O is LuaSet s) return s;
        throw c.TypeError(i, "Set");
    }

    private static void OpenSet(LuaState L)
    {
        var lib = Table.Library(21);
        L.Register(lib, "new", static (ref CallContext c) =>
        {
            int cap = c.IsNoneOrNil(0) ? 0 : (int)Math.Clamp(c.CheckInt(0), 0, 1 << 24);
            return c.Return(Value.FromUserdata(new LuaSet(c.L, cap)));
        });
        L.Register(lib, "of", static (ref CallContext c) =>
        {
            var set = new LuaSet(c.L, c.Count);
            for (int i = 0; i < c.Count; i++)
                set.Items[LuaDict.NormalizeKey(c[i])] = 1;
            return c.Return(Value.FromUserdata(set));
        });
        L.Register(lib, "from", static (ref CallContext c) =>
        {
            if (c[0].O is LuaSet srcSet)
            {
                var copy = new OrderedDictionary<Value, byte>(srcSet.Items.Count, LuaValueKeyComparer.Instance);
                foreach (KeyValuePair<Value, byte> kv in srcSet.Items) copy[kv.Key] = 1;
                return c.Return(Value.FromUserdata(new LuaSet(c.L, copy)));
            }
            if (c[0].O is LuaList srcList)
            {
                var set = new LuaSet(c.L, srcList.Items.Count);
                for (int i = 0; i < srcList.Items.Count; i++)
                    set.Items[LuaDict.NormalizeKey(srcList.Items[i])] = 1;
                return c.Return(Value.FromUserdata(set));
            }
            Table t = c.CheckTable(0);
            int n = t.Length;
            var res = new LuaSet(c.L, n);
            for (int i = 1; i <= n; i++)
                res.Items[LuaDict.NormalizeKey(t.GetInt(i))] = 1;
            return c.Return(Value.FromUserdata(res));
        });

        L.RegisterInstance<LuaSet>(lib, "add", static (ref CallContext c) =>
        {
            LuaSet s = CheckSet(ref c, 0);
            s.CheckMutable();
            for (int i = 1; i < c.Count; i++)
                s.Items[LuaDict.NormalizeKey(c[i])] = 1;
            if (c.Count > 1) s.Version++;
            return c.Return(c[0]);
        });
        L.RegisterInstance<LuaSet>(lib, "delete", static (ref CallContext c) =>
        {
            LuaSet s = CheckSet(ref c, 0);
            s.CheckMutable();
            if (c[1].IsNil) return c.Return(false);
            bool removed = s.Items.Remove(LuaDict.NormalizeKey(c[1]));
            if (removed) s.Version++;
            return c.Return(removed);
        });
        L.RegisterInstance<LuaSet>(lib, "has", static (ref CallContext c) =>
        {
            LuaSet s = CheckSet(ref c, 0);
            if (c[1].IsNil || (c[1].Kind == ValueKind.Float && double.IsNaN(c[1].N))) return c.Return(false);
            return c.Return(s.Items.ContainsKey(LuaDict.NormalizeKey(c[1])));
        });
        L.RegisterInstance<LuaSet>(lib, "len", static (ref CallContext c) =>
            c.Return(Value.FromInt(CheckSet(ref c, 0).Items.Count)));
        L.RegisterInstance<LuaSet>(lib, "isEmpty", static (ref CallContext c) =>
            c.Return(CheckSet(ref c, 0).Items.Count == 0));
        L.RegisterInstance<LuaSet>(lib, "clear", static (ref CallContext c) =>
        {
            LuaSet s = CheckSet(ref c, 0);
            s.CheckMutable();
            s.Items.Clear();
            s.Version++;
            return c.Return();
        });
        L.RegisterInstance<LuaSet>(lib, "clone", static (ref CallContext c) =>
        {
            LuaSet s = CheckSet(ref c, 0);
            var copy = new OrderedDictionary<Value, byte>(s.Items.Count, LuaValueKeyComparer.Instance);
            foreach (KeyValuePair<Value, byte> kv in s.Items) copy[kv.Key] = 1;
            return c.Return(Value.FromUserdata(new LuaSet(c.L, copy)));
        });
        L.RegisterInstance<LuaSet>(lib, "union", static (ref CallContext c) =>
            c.Return(Value.FromUserdata(SetUnion(c.L, CheckSet(ref c, 0), CheckSet(ref c, 1)))));
        L.RegisterInstance<LuaSet>(lib, "intersect", static (ref CallContext c) =>
            c.Return(Value.FromUserdata(SetIntersect(c.L, CheckSet(ref c, 0), CheckSet(ref c, 1)))));
        L.RegisterInstance<LuaSet>(lib, "diff", static (ref CallContext c) =>
            c.Return(Value.FromUserdata(SetDiff(c.L, CheckSet(ref c, 0), CheckSet(ref c, 1)))));
        L.RegisterInstance<LuaSet>(lib, "isSubset", static (ref CallContext c) =>
        {
            LuaSet a = CheckSet(ref c, 0);
            LuaSet b = CheckSet(ref c, 1);
            if (a.Items.Count > b.Items.Count) return c.Return(false);
            foreach (KeyValuePair<Value, byte> kv in a.Items)
                if (!b.Items.ContainsKey(kv.Key)) return c.Return(false);
            return c.Return(true);
        });
        L.RegisterInstance<LuaSet>(lib, "toList", static (ref CallContext c) =>
        {
            LuaSet s = CheckSet(ref c, 0);
            var list = new LuaList(c.L, s.Items.Count);
            foreach (KeyValuePair<Value, byte> kv in s.Items) list.Items.Add(kv.Key);
            return c.Return(Value.FromUserdata(list));
        });
        L.RegisterInstance<LuaSet>(lib, "toTable", static (ref CallContext c) =>
        {
            LuaSet s = CheckSet(ref c, 0);
            var t = new Table(s.Items.Count, 0);
            int idx = 1;
            foreach (KeyValuePair<Value, byte> kv in s.Items) t.SetInt(idx++, kv.Key);
            return c.Return(Value.FromTable(t));
        });
        L.RegisterInstance<LuaSet>(lib, "freeze", static (ref CallContext c) =>
        {
            LuaSet s = CheckSet(ref c, 0);
            s.Freeze(new HashSet<object>(ReferenceEqualityComparer.Instance));
            return c.Return(c[0]);
        });
        L.RegisterInstance<LuaSet>(lib, "isFrozen", static (ref CallContext c) =>
            c.Return(CheckSet(ref c, 0).Frozen));

        Table mt = L.SetMeta;
        mt.SetStr("__name", "Set");
        L.Register(mt, "__len", static (ref CallContext c) => c.Return(Value.FromInt(CheckSet(ref c, 0).Items.Count)));
        L.Register(mt, "__index", (ref CallContext c) =>
        {
            Value k = c[1];
            return k.Kind == ValueKind.String ? c.Return(lib.GetStr(k.AsString)) : c.Return(Value.Nil);
        });
        L.Register(mt, "__eq", static (ref CallContext c) =>
        {
            if (c[0].O is not LuaSet a || c[1].O is not LuaSet b) return c.Return(false);
            if (ReferenceEquals(a, b)) return c.Return(true);
            if (a.Items.Count != b.Items.Count) return c.Return(false);
            foreach (KeyValuePair<Value, byte> kv in a.Items)
                if (!b.Items.ContainsKey(kv.Key)) return c.Return(false);
            return c.Return(true);
        });
        L.Register(mt, "__bor", static (ref CallContext c) =>
            c.Return(Value.FromUserdata(SetUnion(c.L, CheckSet(ref c, 0), CheckSet(ref c, 1)))));
        L.Register(mt, "__band", static (ref CallContext c) =>
            c.Return(Value.FromUserdata(SetIntersect(c.L, CheckSet(ref c, 0), CheckSet(ref c, 1)))));
        L.Register(mt, "__sub", static (ref CallContext c) =>
            c.Return(Value.FromUserdata(SetDiff(c.L, CheckSet(ref c, 0), CheckSet(ref c, 1)))));
        L.Register(mt, "__pairs", static (ref CallContext c) =>
        {
            LuaSet s = CheckSet(ref c, 0);
            int startVersion = s.Version;
            var snap = new Value[s.Items.Count];
            int idx = 0;
            foreach (KeyValuePair<Value, byte> kv in s.Items) snap[idx++] = kv.Key;
            int pos = 0;
            Value iter = Value.FromFunction((ref CallContext ic) =>
            {
                if (s.Version != startVersion) throw new LuaException("Set was modified during iteration");
                if (pos >= snap.Length) return ic.Return(Value.Nil);
                int cur = pos++;
                return ic.Return(Value.FromInt(cur), snap[cur]);
            }, "set_iter");
            return c.Return(iter, c[0], Value.Nil);
        });
        L.Register(mt, "__tostring", static (ref CallContext c) =>
        {
            LuaSet s = CheckSet(ref c, 0);
            var sb = new StringBuilder("#[");
            int i = 0;
            foreach (KeyValuePair<Value, byte> kv in s.Items)
            {
                if (i++ > 0) sb.Append(", ");
                sb.Append(c.L.ToStringMeta(kv.Key));
                if (sb.Length > 4096) { sb.Append(", ..."); break; }
            }
            sb.Append(']');
            return c.Return(sb.ToString());
        });

        L.Globals.SetStr("Set", lib);
        L.LoadedModules.SetStr("Set", lib);
    }

    private static LuaSet SetUnion(LuaState L, LuaSet a, LuaSet b)
    {
        var res = new OrderedDictionary<Value, byte>(a.Items.Count + b.Items.Count, LuaValueKeyComparer.Instance);
        foreach (KeyValuePair<Value, byte> kv in a.Items) res[kv.Key] = 1;
        foreach (KeyValuePair<Value, byte> kv in b.Items) res[kv.Key] = 1;
        return new LuaSet(L, res);
    }

    private static LuaSet SetIntersect(LuaState L, LuaSet a, LuaSet b)
    {
        var res = new OrderedDictionary<Value, byte>(Math.Min(a.Items.Count, b.Items.Count), LuaValueKeyComparer.Instance);
        foreach (KeyValuePair<Value, byte> kv in a.Items)
            if (b.Items.ContainsKey(kv.Key)) res[kv.Key] = 1;
        return new LuaSet(L, res);
    }

    private static LuaSet SetDiff(LuaState L, LuaSet a, LuaSet b)
    {
        var res = new OrderedDictionary<Value, byte>(a.Items.Count, LuaValueKeyComparer.Instance);
        foreach (KeyValuePair<Value, byte> kv in a.Items)
            if (!b.Items.ContainsKey(kv.Key)) res[kv.Key] = 1;
        return new LuaSet(L, res);
    }

    internal static bool ReadonlyRecordEquals(LuaState L, Table a, Table b)
    {
        int countA = 0;
        foreach (KeyValuePair<Value, Value> kv in a.Pairs())
        {
            countA++;
            Value bv = b.Get(kv.Key);
            if (bv.IsNil || !L.Equals(kv.Value, bv)) return false;
        }
        int countB = 0;
        foreach (KeyValuePair<Value, Value> _ in b.Pairs()) countB++;
        return countA == countB;
    }

    private static void OpenUnionMeta(LuaState L)
    {
        Table mt = L.UnionMeta;
        mt.SetStr("__name", "Union");
        L.Register(mt, "__eq", static (ref CallContext c) =>
        {
            if (c[0].O is not LuaUnionValue a || c[1].O is not LuaUnionValue b) return c.Return(false);
            if (ReferenceEquals(a, b)) return c.Return(true);
            if (a.Tag != b.Tag || a.UnionId != b.UnionId || a.Fields.Length != b.Fields.Length) return c.Return(false);
            for (int i = 0; i < a.Fields.Length; i++)
                if (!c.L.Equals(a.Fields[i], b.Fields[i])) return c.Return(false);
            return c.Return(true);
        });
        L.Register(mt, "__tostring", static (ref CallContext c) =>
        {
            if (c[0].O is not LuaUnionValue u) return c.Return("<union>");
            if (u.Fields.Length == 0) return c.Return(u.CaseName);
            var sb = new StringBuilder(u.CaseName).Append('(');
            for (int i = 0; i < u.Fields.Length; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(c.L.ToStringMeta(u.Fields[i]));
                if (sb.Length > 4096) { sb.Append(", ..."); break; }
            }
            sb.Append(')');
            return c.Return(sb.ToString());
        });
    }

    // ------------------------------------------------------------------ parallel.map (chunked deterministic worker pool)

    private static void OpenParallel(LuaState L)
    {
        var lib = new Table();
        L.Register(lib, "map", static (ref CallContext c) =>
        {
            IReadOnlyList<Value> items = ExtractItems(ref c, 0);
            Value fn = c.CheckFunction(1);
            LuaList result = ParallelMapList(c.L, items, fn);
            return c.Return(Value.FromUserdata(result));
        });
        L.Globals.SetStr("parallel", lib);
        L.LoadedModules.SetStr("parallel", lib);
    }

    private static IReadOnlyList<Value> ExtractItems(ref CallContext c, int argIndex)
    {
        Value src = c[argIndex];
        if (src.O is LuaList list) return list.Items;
        if (src.O is LuaSet set)
        {
            var arr = new Value[set.Items.Count];
            int k = 0;
            foreach (KeyValuePair<Value, byte> kv in set.Items) arr[k++] = kv.Key;
            return arr;
        }
        if (src.O is FloatArray fa)
        {
            var arr = new Value[fa.Data.Length];
            for (int i = 0; i < fa.Data.Length; i++) arr[i] = Value.FromFloat(fa.Data[i]);
            return arr;
        }
        Table t = c.CheckTable(argIndex);
        int n = t.Length;
        var items = new Value[n];
        for (int i = 0; i < n; i++) items[i] = t.GetInt(i + 1);
        return items;
    }

    private sealed class ChunkWork
    {
        public required LuaState Worker;
        public required Value Fn;
        public required Value[] Inputs;
        public required int Offset;
        public Value[]? Outputs;
        public Value? ErrorValue;
        public AbortReason? Aborted;
        public string? Crash;
    }

    /// <summary>
    /// Runs <paramref name="fn"/> over <paramref name="items"/> across at most
    /// <see cref="VmLimits.MaxParallelWorkers"/> isolated worker VMs, returning a deterministic-order
    /// <see cref="LuaList"/> and inheriting all parent safety policies and budgets.
    /// </summary>
    internal static LuaList ParallelMapList(LuaState L, IReadOnlyList<Value> items, Value fn)
    {
        int n = items.Count;
        if (n == 0) return new LuaList(L, 0);

        int chunkCount = Math.Min(n, Math.Max(1, L.Limits.MaxParallelWorkers));
        var chunks = new ChunkWork[chunkCount];
        int created = 0;
        try
        {
            for (int ci = 0; ci < chunkCount; ci++)
            {
                int start = (int)((long)ci * n / chunkCount);
                int end = (int)((long)(ci + 1) * n / chunkCount);
                int len = end - start;
                LuaState W = L.NewWorker(isolated: L.IsSandboxed || L.IsHermetic);
                created++;
                var send = new ValueTransfer(L, W);
                if (!send.TryCopy(fn, out Value wfn, out string? fnErr))
                    throw new LuaException("parallel.map: function: " + fnErr);
                var winputs = new Value[len];
                for (int j = 0; j < len; j++)
                {
                    if (!send.TryCopy(items[start + j], out winputs[j], out string? itemErr))
                        throw new LuaException($"parallel.map: item {start + j + 1}: {itemErr}");
                }
                chunks[ci] = new ChunkWork { Worker = W, Fn = wfn, Inputs = winputs, Offset = start };
            }

            // Execute each chunk on its own worker thread via the parent's worker limiter.
            using var done = new CountdownEvent(chunkCount);
            for (int ci = 0; ci < chunkCount; ci++)
            {
                ChunkWork work = chunks[ci];
                L.StartWorker(work.Worker, () =>
                {
                    try
                    {
                        var outs = new Value[work.Inputs.Length];
                        for (int j = 0; j < work.Inputs.Length; j++)
                        {
                            if (work.Worker.PollStep()) work.Worker.CheckAbortOrStep();
                            outs[j] = work.Worker.Call1(work.Fn, work.Inputs[j]);
                        }
                        work.Outputs = outs;
                    }
                    catch (LuaAbortException e)
                    {
                        work.Aborted = e.Reason;
                        foreach (ChunkWork sibling in chunks) sibling?.Worker.RequestAbort(e.Reason);
                    }
                    catch (LuaException e)
                    {
                        work.ErrorValue = e.Value;
                        foreach (ChunkWork sibling in chunks) sibling?.Worker.RequestAbort(AbortReason.Cancelled);
                    }
                    catch (LuaExitException)
                    {
                        work.Crash = "os.exit was called in parallel.map";
                        foreach (ChunkWork sibling in chunks) sibling?.Worker.RequestAbort(AbortReason.Cancelled);
                    }
                    catch (Exception e)
                    {
                        work.Crash = LuaText.Encode(e.Message);
                        foreach (ChunkWork sibling in chunks) sibling?.Worker.RequestAbort(AbortReason.Cancelled);
                    }
                    finally
                    {
                        done.Signal();
                    }
                });
            }

            // Wait while remaining responsive to parent cancellation/watchdog aborts.
            while (!done.Wait(10))
            {
                if (L.AbortRequested)
                {
                    foreach (ChunkWork w in chunks) w.Worker.RequestAbort(AbortReason.Cancelled);
                    done.Wait();
                    L.CheckAbort();
                }
            }

            // A later chunk can fail before an earlier one even starts.
            // Preserve parent cancellation, then the initiating error in
            // chunk order, ahead of cancellation sent to sibling workers.
            L.CheckAbort();
            bool cancelled = false;
            foreach (ChunkWork w in chunks)
            {
                if (w.Aborted == AbortReason.Cancelled) { cancelled = true; continue; }
                if (w.Aborted is { } reason) throw new LuaAbortException(reason);
                if (w.ErrorValue is { } errVal)
                {
                    var recv = new ValueTransfer(w.Worker, L);
                    Value copy = recv.TryCopy(errVal, out Value cv, out _) ? cv : Value.FromString(w.Worker.ToStringMeta(errVal));
                    throw new LuaException(copy);
                }
                if (w.Crash != null) throw new LuaException("parallel.map: " + w.Crash);
            }
            if (cancelled) throw new LuaAbortException(AbortReason.Cancelled);

            var result = new List<Value>(n);
            for (int ci = 0; ci < chunkCount; ci++)
            {
                ChunkWork w = chunks[ci];
                var recv = new ValueTransfer(w.Worker, L);
                Value[] outs = w.Outputs!;
                for (int j = 0; j < outs.Length; j++)
                {
                    if (!recv.TryCopy(outs[j], out Value rv, out string? rErr))
                        throw new LuaException($"parallel.map: result {w.Offset + j + 1}: {rErr}");
                    result.Add(rv);
                }
            }
            return new LuaList(L, result);
        }
        finally
        {
            for (int i = 0; i < created; i++)
                if (chunks[i]?.Worker is { } w) L.WorkerFinished(w);
        }
    }

    // ------------------------------------------------------------------ Cameo collection iterators

    // __cameo_iter1(iterable): 1-variable `for x in iterable` — yields values for List/Array/FloatArray/Query, keys for Dict/Map, or passes through a function.
    private static int Iter1(ref CallContext c)
    {
        Value src = c[0];
        if (src.Kind == ValueKind.Function)
            return c.Return(src, c.Count > 1 ? c[1] : Value.Nil, c.Count > 2 ? c[2] : Value.Nil);
        if (src.O is LuaList list)
        {
            int startVersion = list.Version;
            int idx = 0;
            Value iter = Value.FromFunction((ref CallContext ic) =>
            {
                if (list.Version != startVersion) throw new LuaException("List was modified during iteration");
                return idx < list.Items.Count ? ic.Return(list.Items[idx++]) : ic.Return(Value.Nil);
            }, "cameo_iter");
            return c.Return(iter, Value.Nil, Value.Nil);
        }
        if (src.O is LuaDict dict)
        {
            int startVersion = dict.Version;
            var keys = new Value[dict.Entries.Count];
            int k = 0;
            foreach (KeyValuePair<Value, Value> kv in dict.Entries) keys[k++] = kv.Key;
            int idx = 0;
            Value iter = Value.FromFunction((ref CallContext ic) =>
            {
                if (dict.Version != startVersion) throw new LuaException("Dict was modified during iteration");
                return idx < keys.Length ? ic.Return(keys[idx++]) : ic.Return(Value.Nil);
            }, "cameo_iter");
            return c.Return(iter, Value.Nil, Value.Nil);
        }
        if (src.O is LuaSet set)
        {
            int startVersion = set.Version;
            var vals = new Value[set.Items.Count];
            int k = 0;
            foreach (KeyValuePair<Value, byte> kv in set.Items) vals[k++] = kv.Key;
            int idx = 0;
            Value iter = Value.FromFunction((ref CallContext ic) =>
            {
                if (set.Version != startVersion) throw new LuaException("Set was modified during iteration");
                return idx < vals.Length ? ic.Return(vals[idx++]) : ic.Return(Value.Nil);
            }, "cameo_iter");
            return c.Return(iter, Value.Nil, Value.Nil);
        }
        if (src.O is FloatArray fa)
        {
            int idx = 0;
            Value iter = Value.FromFunction((ref CallContext ic) =>
                idx < fa.Data.Length ? ic.Return(Value.FromFloat(fa.Data[idx++])) : ic.Return(Value.Nil), "cameo_iter");
            return c.Return(iter, Value.Nil, Value.Nil);
        }
        if (src.O is LuaQuery q)
        {
            Table items = q.Items;
            int len = items.Length;
            int idx = 1;
            Value iter = Value.FromFunction((ref CallContext ic) =>
                idx <= len ? ic.Return(items.GetInt(idx++)) : ic.Return(Value.Nil), "cameo_iter");
            return c.Return(iter, Value.Nil, Value.Nil);
        }
        if (src.Kind == ValueKind.Table)
        {
            Table t = src.AsTable;
            int len = t.Length;
            if (len > 0)
            {
                int idx = 1;
                Value iter = Value.FromFunction((ref CallContext ic) =>
                {
                    if (idx > len) return ic.Return(Value.Nil);
                    Value v = t.GetInt(idx++);
                    return v.IsNil ? ic.Return(Value.Nil) : ic.Return(v);
                }, "cameo_iter");
                return c.Return(iter, Value.Nil, Value.Nil);
            }
            // Empty or map table: iterate keys
            Value cursor = Value.Nil;
            Value iterMap = Value.FromFunction((ref CallContext ic) =>
            {
                if (!t.Next(cursor, out Value nk, out _)) return ic.Return(Value.Nil);
                cursor = nk;
                return ic.Return(nk);
            }, "cameo_iter");
            return c.Return(iterMap, Value.Nil, Value.Nil);
        }
        throw new LuaException($"cannot iterate over {LuaState.TypeNameOf(src)}");
    }

    // __cameo_iter2(iterable): 2-variable `for k, v in iterable` — yields (i, v) for List/Set/Array/FloatArray/Query, (k, v) for Dict/Table, or passes through a function.
    private static int Iter2(ref CallContext c)
    {
        Value src = c[0];
        if (src.Kind == ValueKind.Function)
            return c.Return(src, c.Count > 1 ? c[1] : Value.Nil, c.Count > 2 ? c[2] : Value.Nil);
        if (src.O is LuaList list)
        {
            int startVersion = list.Version;
            int idx = 0;
            Value iter = Value.FromFunction((ref CallContext ic) =>
            {
                if (list.Version != startVersion) throw new LuaException("List was modified during iteration");
                if (idx >= list.Items.Count) return ic.Return(Value.Nil);
                int cur = idx++;
                return ic.Return(Value.FromInt(cur), list.Items[cur]);
            }, "cameo_iter");
            return c.Return(iter, Value.Nil, Value.Nil);
        }
        if (src.O is LuaDict dict)
        {
            int startVersion = dict.Version;
            var snap = new KeyValuePair<Value, Value>[dict.Entries.Count];
            int k = 0;
            foreach (KeyValuePair<Value, Value> kv in dict.Entries) snap[k++] = kv;
            int idx = 0;
            Value iter = Value.FromFunction((ref CallContext ic) =>
            {
                if (dict.Version != startVersion) throw new LuaException("Dict was modified during iteration");
                if (idx >= snap.Length) return ic.Return(Value.Nil);
                var kv = snap[idx++];
                return ic.Return(kv.Key, kv.Value);
            }, "cameo_iter");
            return c.Return(iter, Value.Nil, Value.Nil);
        }
        if (src.O is LuaSet set)
        {
            int startVersion = set.Version;
            var vals = new Value[set.Items.Count];
            int k = 0;
            foreach (KeyValuePair<Value, byte> kv in set.Items) vals[k++] = kv.Key;
            int idx = 0;
            Value iter = Value.FromFunction((ref CallContext ic) =>
            {
                if (set.Version != startVersion) throw new LuaException("Set was modified during iteration");
                if (idx >= vals.Length) return ic.Return(Value.Nil);
                int cur = idx++;
                return ic.Return(Value.FromInt(cur), vals[cur]);
            }, "cameo_iter");
            return c.Return(iter, Value.Nil, Value.Nil);
        }
        if (src.O is FloatArray fa)
        {
            int idx = 0;
            Value iter = Value.FromFunction((ref CallContext ic) =>
            {
                if (idx >= fa.Data.Length) return ic.Return(Value.Nil);
                int cur = idx++;
                return ic.Return(Value.FromInt(cur), Value.FromFloat(fa.Data[cur]));
            }, "cameo_iter");
            return c.Return(iter, Value.Nil, Value.Nil);
        }
        if (src.O is LuaQuery q)
        {
            Table items = q.Items;
            int len = items.Length;
            int idx = 0;
            Value iter = Value.FromFunction((ref CallContext ic) =>
            {
                if (idx >= len) return ic.Return(Value.Nil);
                int cur = idx++;
                return ic.Return(Value.FromInt(cur), items.GetInt(cur + 1));
            }, "cameo_iter");
            return c.Return(iter, Value.Nil, Value.Nil);
        }
        if (src.Kind == ValueKind.Table)
        {
            Table t = src.AsTable;
            Value cursor = Value.Nil;
            Value iter = Value.FromFunction((ref CallContext ic) =>
            {
                if (!t.Next(cursor, out Value nk, out Value nv)) return ic.Return(Value.Nil);
                cursor = nk;
                return ic.Return(nk, nv);
            }, "cameo_iter");
            return c.Return(iter, Value.Nil, Value.Nil);
        }
        throw new LuaException($"cannot iterate over {LuaState.TypeNameOf(src)}");
    }

    // __cameo_in(elem, container): Cameo `elem in container` membership check.
    private static int ContainsOp(ref CallContext c)
    {
        Value elem = c[0];
        Value container = c[1];
        if (container.O is LuaSet set)
        {
            if (elem.IsNil || (elem.Kind == ValueKind.Float && double.IsNaN(elem.N))) return c.Return(false);
            return c.Return(set.Items.ContainsKey(LuaDict.NormalizeKey(elem)));
        }
        if (container.O is LuaDict dict)
        {
            if (elem.IsNil || (elem.Kind == ValueKind.Float && double.IsNaN(elem.N))) return c.Return(false);
            return c.Return(dict.Entries.ContainsKey(LuaDict.NormalizeKey(elem)));
        }
        if (container.O is LuaList list)
        {
            for (int i = 0; i < list.Items.Count; i++)
                if (c.L.Equals(list.Items[i], elem)) return c.Return(true);
            return c.Return(false);
        }
        if (container.IsString)
        {
            if (!elem.IsString) throw new LuaException($"'in' on string requires a string needle, got {LuaState.TypeNameOf(elem)}");
            return c.Return(container.AsString.Contains(elem.AsString, StringComparison.Ordinal));
        }
        if (container.Kind == ValueKind.Table)
        {
            Table t = container.AsTable;
            if (!elem.IsNil && !t.Get(elem).IsNil) return c.Return(true);
            // For sequence tables, also check element membership if not found as key.
            int n = t.Length;
            for (int i = 1; i <= n; i++)
                if (c.L.Equals(t.GetInt(i), elem)) return c.Return(true);
            return c.Return(false);
        }
        throw new LuaException($"cannot test membership ('in') on {LuaState.TypeNameOf(container)}");
    }

    // __cameo_slice(obj, start, end): Cameo 0-based half-open slice `obj[start:end]`.
    private static int SliceOp(ref CallContext c)
    {
        Value obj = c[0];
        if (obj.O is LuaList list)
        {
            int n = list.Items.Count;
            long a = c.IsNoneOrNil(1) ? 0 : c.CheckInt(1);
            long b = c.IsNoneOrNil(2) ? n : c.CheckInt(2);
            if (a < 0) a = n + a;
            if (b < 0) b = n + b;
            int from = (int)Math.Clamp(a, 0, n);
            int to = (int)Math.Clamp(b, 0, n);
            var res = new LuaList(c.L, Math.Max(0, to - from));
            for (int i = from; i < to; i++) res.Items.Add(list.Items[i]);
            return c.Return(Value.FromUserdata(res));
        }
        if (obj.O is FloatArray fa)
        {
            int n = fa.Data.Length;
            long a = c.IsNoneOrNil(1) ? 0 : c.CheckInt(1);
            long b = c.IsNoneOrNil(2) ? n : c.CheckInt(2);
            if (a < 0) a = n + a;
            if (b < 0) b = n + b;
            int from = (int)Math.Clamp(a, 0, n);
            int to = (int)Math.Clamp(b, 0, n);
            double[] slice = from >= to ? [] : fa.Data.AsSpan(from, to - from).ToArray();
            return c.Return(Value.FromUserdata(new FloatArray(c.L, slice)));
        }
        if (obj.IsString)
        {
            string s = obj.AsString;
            int n = s.Length;
            long a = c.IsNoneOrNil(1) ? 0 : c.CheckInt(1);
            long b = c.IsNoneOrNil(2) ? n : c.CheckInt(2);
            if (a < 0) a = n + a;
            if (b < 0) b = n + b;
            int from = (int)Math.Clamp(a, 0, n);
            int to = (int)Math.Clamp(b, 0, n);
            if (from >= to) return c.Return("");
            return c.Return(s.Substring(from, to - from));
        }
        if (obj.Kind == ValueKind.Table)
        {
            Table t = obj.AsTable;
            int n = t.Length;
            long a = c.IsNoneOrNil(1) ? 0 : c.CheckInt(1);
            long b = c.IsNoneOrNil(2) ? n : c.CheckInt(2);
            if (a < 0) a = n + a;
            if (b < 0) b = n + b;
            int from = (int)Math.Clamp(a, 0, n);
            int to = (int)Math.Clamp(b, 0, n);
            var res = new Table(Math.Max(0, to - from), 0);
            for (int i = from; i < to; i++) res.Append(t.GetInt(i + 1));
            return c.Return(Value.FromTable(res));
        }
        throw new LuaException($"cannot slice {LuaState.TypeNameOf(obj)}");
    }

    // Stable merge sort matching TableLib semantics.
    private static void MergeSort(LuaState L, Value[] a, Value comp)
    {
        if (a.Length <= 1) return;
        var tmp = new Value[a.Length];
        SortRange(L, a, tmp, 0, a.Length, comp);
    }

    private static void SortRange(LuaState L, Value[] a, Value[] tmp, int lo, int hi, Value comp)
    {
        if (hi - lo <= 1) return;
        int mid = lo + ((hi - lo) >> 1);
        SortRange(L, a, tmp, lo, mid, comp);
        SortRange(L, a, tmp, mid, hi, comp);
        int i = lo, j = mid, k = lo;
        while (i < mid && j < hi)
        {
            bool rightLess = comp.IsNil ? L.LessThan(a[j], a[i]) : L.Call1(comp, a[j], a[i]).IsTruthy;
            tmp[k++] = rightLess ? a[j++] : a[i++];
        }
        while (i < mid) tmp[k++] = a[i++];
        while (j < hi) tmp[k++] = a[j++];
        Array.Copy(tmp, lo, a, lo, hi - lo);
    }
}
