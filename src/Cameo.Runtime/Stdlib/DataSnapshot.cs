using System.Runtime.CompilerServices;
using Cameo.Runtime.Vm;

namespace Cameo.Runtime.Stdlib;

/// <summary>Independent frozen data in one VM. Worker transfer can map globals or
/// copy closures, which would allow mutable state to escape a data snapshot.</summary>
internal sealed class DataSnapshot(LuaState state)
{
    private readonly Dictionary<object, Value> copies = new(ReferenceEqualityComparer.Instance);

    internal Value Create(Value source)
    {
        try { return Copy(source); }
        catch (InsufficientExecutionStackException) { throw new LuaException("snapshot is too deeply nested"); }
    }

    private Value Copy(Value value)
    {
        state.CheckAbort();
        if (value.Kind is ValueKind.Nil or ValueKind.Boolean or ValueKind.Integer or ValueKind.Float or ValueKind.String)
            return value;
        if (value.O != null && copies.TryGetValue(value.O, out var existing)) return existing;
        RuntimeHelpers.EnsureSufficientExecutionStack();
        // Publish shells only to this private memo before descent. A failed copy
        // cannot freeze any input or expose a partially populated container.
        switch (value.O)
        {
            case Table table when table.Metatable is null or { IsCameoInstanceMeta: true }:
                var record = new Table(table.ArrayCount, 0) { Metatable = table.Metatable };
                copies[table] = Value.FromTable(record);
                foreach (var pair in table.Pairs()) record.Set(Copy(pair.Key), Copy(pair.Value));
                record.Frozen = true;
                break;
            case LuaList list:
                var items = new LuaList(state, list.Items.Count) { Frozen = true };
                copies[list] = Value.FromUserdata(items);
                foreach (var item in list.Items) items.Items.Add(Copy(item));
                break;
            case LuaDict dict:
                var entries = new LuaDict(state, dict.Entries.Count) { Frozen = true };
                copies[dict] = Value.FromUserdata(entries);
                foreach (var pair in dict.Entries) entries.Entries.Add(Copy(pair.Key), Copy(pair.Value));
                break;
            case LuaSet set:
                var keys = new LuaSet(state, set.Items.Count) { Frozen = true };
                copies[set] = Value.FromUserdata(keys);
                foreach (var pair in set.Items) keys.Items.Add(Copy(pair.Key), pair.Value);
                break;
            case LuaUnionValue union:
                var fields = new Value[union.Fields.Length];
                copies[union] = Value.FromUserdata(new LuaUnionValue(state, union.UnionName,
                    union.UnionId, union.CaseName, union.Tag, fields));
                for (int i = 0; i < fields.Length; i++) fields[i] = Copy(union.Fields[i]);
                break;
            case ResultLib.TaggedResult result:
                // The payload may lead back to this immutable tag through a list.
                copies.TryAdd(result, result.TransferTo(state, Copy));
                break;
            default:
                throw new LuaException($"cannot snapshot {LuaState.TypeNameOf(value)}");
        }
        return copies[value.O!];
    }
}
