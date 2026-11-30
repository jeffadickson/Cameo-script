using Cameo.Runtime.Vm;

namespace Cameo.Runtime.Stdlib;

/// <summary>Immutable tagged results used by the Cameo prelude.</summary>
internal static class ResultLib
{
    // The tag is independent of payload nil/false, and scripts cannot forge or mutate it.
    internal sealed class TaggedResult(Table meta, bool success, Value payload) : IUserdata, IFreezable, IValueTransferable
    {
        public string TypeName => "Result";
        public Table? Metatable { get => meta; set { } }
        public bool Success { get; } = success;
        public Value Payload { get; } = payload;
        public bool IsFrozen => true;

        public void Freeze(HashSet<object> visited)
        {
            if (!visited.Add(this)) return;
            CollectionsLib.FreezeValue(Payload, visited);
        }

        public Value TransferTo(LuaState target, Func<Value, Value> copyChild) =>
            Value.FromUserdata(new TaggedResult(target.ResultMeta ?? meta, Success, copyChild(Payload)));
    }

    internal static void Open(LuaState state)
    {
        var methods = new Table();
        var meta = new Table();
        meta.SetStr("__index", Value.FromTable(methods));
        meta.SetStr("__metatable", Value.FromText("Result"));
        state.Register(meta, "__eq", static (ref CallContext c) =>
        {
            if (c[0].O is not TaggedResult a || c[1].O is not TaggedResult b) return c.Return(false);
            return c.Return(a.Success == b.Success && c.L.Equals(a.Payload, b.Payload));
        });
        state.Register(meta, "__tostring", static (ref CallContext c) =>
        {
            TaggedResult r = Check(ref c);
            return c.Return((r.Success ? "Ok(" : "Err(") + c.L.ToStringMeta(r.Payload) + ")");
        });
        state.ResultMeta = meta;
        state.Register(methods, "fromPair", (ref CallContext c) =>
        {
            // The explicit bridge follows the existing value/error ABI: only
            // nil means success. A false companion is a genuine error value.
            Value issue = c[1];
            return c.Return(Value.FromUserdata(new TaggedResult(meta, issue.IsNil, issue.IsNil ? c[0] : issue)));
        });
        state.Register(methods, "ok", (ref CallContext c) => Create(ref c, meta, true));
        state.Register(methods, "err", (ref CallContext c) => Create(ref c, meta, false));
        state.Register(methods, "all", (ref CallContext c) =>
        {
            var okValues = new LuaList(c.L);
            if (c[0].O is LuaList list)
            {
                for (int i = 0; i < list.Items.Count; i++)
                {
                    if (c.L.PollStep()) c.L.CheckAbortOrStep();
                    if (list.Items[i].O is not TaggedResult r)
                        throw c.ArgError(0, $"Result.all: item {i + 1} is {LuaState.TypeNameOf(list.Items[i])}, expected Result");
                    if (!r.Success) return c.Return(list.Items[i]);
                    okValues.Items.Add(r.Payload);
                }
            }
            else
            {
                Table t = c.CheckTable(0);
                for (int i = 1, n = t.Length; i <= n; i++)
                {
                    if (c.L.PollStep()) c.L.CheckAbortOrStep();
                    Value item = t.GetInt(i);
                    if (item.O is not TaggedResult r)
                        throw c.ArgError(0, $"Result.all: item {i} is {LuaState.TypeNameOf(item)}, expected Result");
                    if (!r.Success) return c.Return(item);
                    okValues.Items.Add(r.Payload);
                }
            }
            return c.Return(Value.FromUserdata(new TaggedResult(meta, true, Value.FromUserdata(okValues))));
        });
        state.Register(methods, "partition", static (ref CallContext c) =>
        {
            var oks = new LuaList(c.L);
            var errs = new LuaList(c.L);
            if (c[0].O is LuaList list)
            {
                for (int i = 0; i < list.Items.Count; i++)
                {
                    if (c.L.PollStep()) c.L.CheckAbortOrStep();
                    if (list.Items[i].O is not TaggedResult r)
                        throw c.ArgError(0, $"Result.partition: item {i + 1} is {LuaState.TypeNameOf(list.Items[i])}, expected Result");
                    (r.Success ? oks : errs).Items.Add(r.Payload);
                }
            }
            else
            {
                Table t = c.CheckTable(0);
                for (int i = 1, n = t.Length; i <= n; i++)
                {
                    if (c.L.PollStep()) c.L.CheckAbortOrStep();
                    Value item = t.GetInt(i);
                    if (item.O is not TaggedResult r)
                        throw c.ArgError(0, $"Result.partition: item {i} is {LuaState.TypeNameOf(item)}, expected Result");
                    (r.Success ? oks : errs).Items.Add(r.Payload);
                }
            }
            return c.Return(Value.FromUserdata(oks), Value.FromUserdata(errs));
        });
        state.RegisterInstance<TaggedResult>(methods, "isOk", static (ref CallContext c) => c.Return(Check(ref c).Success));
        state.RegisterInstance<TaggedResult>(methods, "isErr", static (ref CallContext c) => c.Return(!Check(ref c).Success));
        state.RegisterInstance<TaggedResult>(methods, "value", static (ref CallContext c) =>
        {
            var result = Check(ref c);
            return result.Success ? c.Return(result.Payload) : throw c.ArgError(0, "expected an ok Result");
        });
        state.RegisterInstance<TaggedResult>(methods, "issue", static (ref CallContext c) =>
        {
            var result = Check(ref c);
            return result.Success ? throw c.ArgError(0, "expected an err Result") : c.Return(result.Payload);
        });
        state.RegisterInstance<TaggedResult>(methods, "unwrapOr", static (ref CallContext c) =>
        {
            var result = Check(ref c);
            return c.Return(result.Success ? result.Payload : c[1]);
        });
        state.RegisterInstance<TaggedResult>(methods, "unwrapOrElse", static (ref CallContext c) =>
        {
            var result = Check(ref c);
            Value fn = c.CheckFunction(1);
            return c.Return(result.Success ? result.Payload : c.L.Call1(fn, result.Payload));
        });
        state.RegisterInstance<TaggedResult>(methods, "map", (ref CallContext c) =>
        {
            var result = Check(ref c);
            Value fn = c.CheckFunction(1);
            if (!result.Success) return c.Return(c[0]);
            return c.Return(Value.FromUserdata(new TaggedResult(meta, true, c.L.Call1(fn, result.Payload))));
        });
        state.RegisterInstance<TaggedResult>(methods, "mapErr", (ref CallContext c) =>
        {
            var result = Check(ref c);
            Value fn = c.CheckFunction(1);
            if (result.Success) return c.Return(c[0]);
            return c.Return(Value.FromUserdata(new TaggedResult(meta, false, c.L.Call1(fn, result.Payload))));
        });
        state.RegisterInstance<TaggedResult>(methods, "andThen", static (ref CallContext c) =>
        {
            var result = Check(ref c);
            Value fn = c.CheckFunction(1);
            if (!result.Success) return c.Return(c[0]);
            Value next = c.L.Call1(fn, result.Payload);
            if (next.O is not TaggedResult)
                throw new LuaException($"Result.andThen: callback returned {LuaState.TypeNameOf(next)}, expected Result");
            return c.Return(next);
        });
        state.RegisterInstance<TaggedResult>(methods, "orElse", static (ref CallContext c) =>
        {
            var result = Check(ref c);
            Value fn = c.CheckFunction(1);
            if (result.Success) return c.Return(c[0]);
            Value next = c.L.Call1(fn, result.Payload);
            if (next.O is not TaggedResult)
                throw new LuaException($"Result.orElse: callback returned {LuaState.TypeNameOf(next)}, expected Result");
            return c.Return(next);
        });
        state.RegisterInstance<TaggedResult>(methods, "tap", static (ref CallContext c) =>
        {
            var result = Check(ref c);
            Value fn = c.CheckFunction(1);
            if (result.Success) c.L.Call1(fn, result.Payload);
            return c.Return(c[0]);
        });
        state.RegisterInstance<TaggedResult>(methods, "tapErr", static (ref CallContext c) =>
        {
            var result = Check(ref c);
            Value fn = c.CheckFunction(1);
            if (!result.Success) c.L.Call1(fn, result.Payload);
            return c.Return(c[0]);
        });
        // Keep ordinary module edits away from instance dispatch. Lowered try
        // trusts the instance tag check before retyping an error-only result.
        var module = new Table();
        foreach (var entry in methods.Pairs()) module.Set(entry.Key, entry.Value);
        state.Globals.SetStr("Result", Value.FromTable(module));
        state.Register(state.Globals, "ok", (ref CallContext c) => Create(ref c, meta, true));
        state.Register(state.Globals, "err", (ref CallContext c) => Create(ref c, meta, false));
    }

    private static int Create(ref CallContext c, Table meta, bool success)
    {
        // Use the first slot, with nil padding for an empty pack. This matches the
        // checker's scalar interpretation of a call used as the payload.
        return c.Return(Value.FromUserdata(new TaggedResult(meta, success, c[0])));
    }

    private static TaggedResult Check(ref CallContext c) =>
        c[0].O as TaggedResult ?? throw c.TypeError(0, "Result");

    internal static Value CreateValue(LuaState state, bool success, Value payload)
    {
        if (state.ResultMeta == null) Open(state);
        return Value.FromUserdata(new TaggedResult(state.ResultMeta!, success, payload));
    }

    internal static bool TryUnwrap(Value v, out bool success, out Value payload)
    {
        if (v.O is TaggedResult tr)
        {
            success = tr.Success;
            payload = tr.Payload;
            return true;
        }
        success = false;
        payload = default;
        return false;
    }
}
