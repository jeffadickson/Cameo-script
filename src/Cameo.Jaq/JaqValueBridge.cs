using Cameo.Runtime.Stdlib;
using Cameo.Runtime.Vm;
using JaqNet;

namespace Cameo.Jaq;

/// <summary>
/// Deterministic value conversion between <see cref="JaqValue"/> and Cameo runtime <see cref="Value"/>s.
/// </summary>
internal static class JaqValueBridge
{
    public static Value ToCameo(LuaState L, JaqValue v)
    {
        switch (v.Kind)
        {
            case JaqKind.Null:
                return JsonLib.GetNullSentinel(L);
            case JaqKind.Boolean:
                return Value.FromBool(v.GetBoolean());
            case JaqKind.Number:
                return v.TryGetInt64(out long i) ? Value.FromInt(i) : Value.FromFloat(v.GetDouble());
            case JaqKind.String:
                return Value.FromString(LuaText.FromBytes(v.GetUtf8Bytes().ToArray()));
            case JaqKind.Array:
                {
                    int n = v.Count;
                    var list = new LuaList(L, n);
                    foreach (var item in v.EnumerateArray())
                        list.Items.Add(ToCameo(L, item));
                    return Value.FromUserdata(list);
                }
            case JaqKind.Object:
                {
                    var tbl = new Table(0, v.Count);
                    foreach (var (k, val) in v.EnumerateObject())
                        tbl.Set(ToCameo(L, k), ToCameo(L, val));
                    return Value.FromTable(tbl);
                }
            default:
                return JsonLib.GetNullSentinel(L);
        }
    }

    public static JaqValue FromCameo(LuaState L, in Value v)
    {
        var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
        return FromCameoCore(L, v, visited);
    }

    static JaqValue FromCameoCore(LuaState L, in Value v, HashSet<object> visited)
    {
        if (v.IsNil || JsonLib.IsNullSentinel(L, v)) return JaqValue.Null;

        switch (v.Kind)
        {
            case ValueKind.Boolean:
                return JaqValue.FromBoolean(v.AsBool);
            case ValueKind.Integer:
                return JaqValue.FromInt64(v.I);
            case ValueKind.Float:
                return JaqValue.FromDouble(v.N);
            case ValueKind.String:
                return JaqValue.FromUtf8(LuaText.ToBytes(v.AsString));
            case ValueKind.Userdata:
                if (v.O is FloatArray fa)
                    return JaqTensor.FromSpan(fa.Data);
                if (v.O is LuaList list)
                {
                    if (!visited.Add(list)) throw new InvalidOperationException("cannot convert cyclic List to JaqValue");
                    try
                    {
                        var items = new JaqValue[list.Items.Count];
                        for (int i = 0; i < list.Items.Count; i++)
                            items[i] = FromCameoCore(L, list.Items[i], visited);
                        return JaqValue.FromArray(items);
                    }
                    finally { visited.Remove(list); }
                }
                if (v.O is LuaDict dict)
                {
                    if (!visited.Add(dict)) throw new InvalidOperationException("cannot convert cyclic Dict to JaqValue");
                    try
                    {
                        var pairs = new KeyValuePair<JaqValue, JaqValue>[dict.Entries.Count];
                        int idx = 0;
                        foreach (var kv in dict.Entries)
                            pairs[idx++] = new(JaqValue.FromString(KeyToString(kv.Key)), FromCameoCore(L, kv.Value, visited));
                        return JaqValue.FromObject(pairs);
                    }
                    finally { visited.Remove(dict); }
                }
                throw new InvalidOperationException($"cannot convert userdata of type '{LuaState.TypeNameOf(v)}' to JaqValue");
            case ValueKind.Table:
                {
                    Table t = v.AsTable;
                    if (!visited.Add(t)) throw new InvalidOperationException("cannot convert cyclic table to JaqValue");
                    try
                    {
                        Table? arrMeta = JsonLib.GetArrayMeta(L);
                        bool isArray = arrMeta is not null && ReferenceEquals(t.Metatable, arrMeta);
                        if (!isArray && IsPureSequence(t))
                            isArray = true;
                        if (isArray)
                        {
                            int n = t.Length;
                            var items = new JaqValue[n];
                            for (int i = 1; i <= n; i++)
                                items[i - 1] = FromCameoCore(L, t.GetInt(i), visited);
                            return JaqValue.FromArray(items);
                        }
                        var entries = new List<KeyValuePair<JaqValue, JaqValue>>();
                        foreach (var kv in t.Pairs())
                            entries.Add(new(JaqValue.FromString(KeyToString(kv.Key)), FromCameoCore(L, kv.Value, visited)));
                        return JaqValue.FromObject(entries);
                    }
                    finally { visited.Remove(t); }
                }
            default:
                throw new InvalidOperationException($"cannot convert value of type '{LuaState.TypeNameOf(v)}' to JaqValue");
        }
    }

    static bool IsPureSequence(Table t)
    {
        int n = t.Length;
        if (n == 0) return false;
        int count = 0;
        foreach (var kv in t.Pairs())
        {
            count++;
            if (!kv.Key.TryToInteger(out long k) || kv.Key.IsString || k < 1 || k > n)
                return false;
        }
        return count == n;
    }

    static string KeyToString(in Value k) => k.Kind switch
    {
        ValueKind.String => k.ToText(),
        ValueKind.Integer => k.I.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ValueKind.Float => k.N.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
        ValueKind.Boolean => k.AsBool ? "true" : "false",
        _ => throw new InvalidOperationException($"unsupported object key type '{LuaState.TypeNameOf(k)}' for JaqValue"),
    };
}
