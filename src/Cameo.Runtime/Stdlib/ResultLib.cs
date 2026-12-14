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

    /// <summary>Go-style contextual error wrapper preserving the typed cause chain.</summary>
    internal sealed class WrappedError(Table meta, string message, Value cause) : IUserdata, IFreezable, IValueTransferable
    {
        public string TypeName => "WrappedError";
        public Table? Metatable { get => meta; set { } }
        public string Message { get; } = message;
        public Value Cause { get; } = cause;
        public bool IsFrozen => true;

        public void Freeze(HashSet<object> visited)
        {
            if (!visited.Add(this)) return;
            CollectionsLib.FreezeValue(Cause, visited);
        }

        public Value TransferTo(LuaState target, Func<Value, Value> copyChild) =>
            Value.FromUserdata(new WrappedError(target.WrappedErrorMeta ?? meta, Message, copyChild(Cause)));

        public string FormatChain(LuaState L)
        {
            var sb = new System.Text.StringBuilder();
            Value cur = Value.FromUserdata(this);
            int depth = 0;
            while (!cur.IsNil && depth++ < 64)
            {
                if (sb.Length > 0) sb.Append(": ");
                if (cur.O is WrappedError we)
                {
                    sb.Append(we.Message);
                    cur = we.Cause;
                }
                else
                {
                    sb.Append(L.ToStringMeta(cur));
                    break;
                }
            }
            return sb.ToString();
        }
    }

    internal static void Open(LuaState state)
    {
        var methods = Table.Library(18);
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
        // WrappedError + Error module (Go-style contextual error wrapping: Error.wrap/unwrap/is/root/chain)
        var errMethods = Table.Library(6);
        var errMeta = new Table();
        errMeta.SetStr("__index", Value.FromTable(errMethods));
        errMeta.SetStr("__metatable", Value.FromText("WrappedError"));
        state.Register(errMeta, "__eq", static (ref CallContext c) =>
        {
            if (c[0].O is not WrappedError a || c[1].O is not WrappedError b) return c.Return(false);
            return c.Return(a.Message == b.Message && c.L.Equals(a.Cause, b.Cause));
        });
        state.Register(errMeta, "__tostring", static (ref CallContext c) =>
        {
            WrappedError we = CheckWrapped(ref c);
            return c.Return(we.FormatChain(c.L));
        });
        state.WrappedErrorMeta = errMeta;

        state.RegisterInstance<WrappedError>(errMethods, "message", static (ref CallContext c) => c.Return(CheckWrapped(ref c).Message));
        state.RegisterInstance<WrappedError>(errMethods, "cause", static (ref CallContext c) => c.Return(CheckWrapped(ref c).Cause));
        state.RegisterInstance<WrappedError>(errMethods, "unwrap", static (ref CallContext c) => c.Return(CheckWrapped(ref c).Cause));
        state.RegisterInstance<WrappedError>(errMethods, "kind", static (ref CallContext c) =>
        {
            Value cur = Value.FromUserdata(CheckWrapped(ref c));
            int depth = 0;
            while (cur.O is WrappedError we && depth++ < 64) cur = we.Cause;
            if (cur.O is Table t) return c.Return(t.GetStr("kind"));
            return c.Return(Value.Nil);
        });
        state.RegisterInstance<WrappedError>(errMethods, "is", static (ref CallContext c) =>
            c.Return(ErrorMatches(c.L, Value.FromUserdata(CheckWrapped(ref c)), c[1])));
        state.RegisterInstance<WrappedError>(errMethods, "chain", static (ref CallContext c) =>
            c.Return(Value.FromUserdata(BuildErrorChain(c.L, Value.FromUserdata(CheckWrapped(ref c))))));

        state.RegisterInstance<TaggedResult>(methods, "withContext", (ref CallContext c) =>
        {
            var result = Check(ref c);
            string msg = c.CheckString(1);
            if (result.Success) return c.Return(c[0]);
            var wrapped = new WrappedError(errMeta, msg, result.Payload);
            return c.Return(Value.FromUserdata(new TaggedResult(meta, false, Value.FromUserdata(wrapped))));
        });

        var errModule = Table.Library(5);
        state.Register(errModule, "wrap", (ref CallContext c) =>
        {
            string msg = c.CheckString(0);
            Value cause = c[1];
            return c.Return(Value.FromUserdata(new WrappedError(errMeta, msg, cause)));
        });
        state.Register(errModule, "unwrap", static (ref CallContext c) =>
            c.Return(c[0].O is WrappedError we ? we.Cause : Value.Nil));
        state.Register(errModule, "root", static (ref CallContext c) =>
        {
            Value cur = c[0];
            int depth = 0;
            while (cur.O is WrappedError we && depth++ < 64) cur = we.Cause;
            return c.Return(cur);
        });
        state.Register(errModule, "is", static (ref CallContext c) =>
            c.Return(ErrorMatches(c.L, c[0], c[1])));
        state.Register(errModule, "chain", static (ref CallContext c) =>
            c.Return(Value.FromUserdata(BuildErrorChain(c.L, c[0]))));
        state.Globals.SetStr("Error", Value.FromTable(errModule));
        state.LoadedModules.SetStr("Error", Value.FromTable(errModule));

        // Keep ordinary module edits away from instance dispatch. Lowered try
        // trusts the instance tag check before retyping an error-only result.
        var module = Table.Library(18);
        foreach (var entry in methods.Pairs()) module.Set(entry.Key, entry.Value);
        state.Globals.SetStr("Result", Value.FromTable(module));
        state.Register(state.Globals, "ok", (ref CallContext c) => Create(ref c, meta, true));
        state.Register(state.Globals, "err", (ref CallContext c) => Create(ref c, meta, false));
    }

    private static WrappedError CheckWrapped(ref CallContext c) =>
        c[0].O as WrappedError ?? throw c.TypeError(0, "WrappedError");

    private static bool ErrorMatches(LuaState L, Value err, Value target)
    {
        Value cur = err;
        int depth = 0;
        while (!cur.IsNil && depth++ < 64)
        {
            if (L.Equals(cur, target)) return true;
            if (target.IsString && cur.O is Table t)
            {
                Value k = t.GetStr("kind");
                if (k.IsString && k.AsString == target.AsString) return true;
            }
            if (cur.O is WrappedError we)
            {
                if (target.IsString && we.Message == target.AsString) return true;
                cur = we.Cause;
            }
            else break;
        }
        return false;
    }

    private static LuaList BuildErrorChain(LuaState L, Value err)
    {
        var list = new LuaList(L);
        Value cur = err;
        int depth = 0;
        while (!cur.IsNil && depth++ < 64)
        {
            if (cur.O is WrappedError we)
            {
                list.Items.Add(Value.FromText(we.Message));
                cur = we.Cause;
            }
            else
            {
                list.Items.Add(Value.FromText(L.ToStringMeta(cur)));
                break;
            }
        }
        return list;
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
