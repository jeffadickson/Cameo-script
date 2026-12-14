using System.Diagnostics;
using Cameo.Runtime.Vm;

namespace Cameo.Runtime.Stdlib;

/// <summary>
/// Go-inspired table-driven subtests, assertions, and adaptive-N microbenchmarks (<c>test</c> module).
/// Available in <c>Hermetic</c>, <c>Sandboxed</c>, <c>Extended</c>, and <c>All</c> profiles
/// (note: <c>test.bench</c> uses wall-clock timing and is omitted in <c>--hermetic</c>).
/// </summary>
public static class TestLib
{
    public static void Open(LuaState L, bool hermetic)
    {
        var mod = Table.Library(7);
        int passed = 0;
        int failed = 0;
        var cases = new List<(string Name, bool Passed, string? Error)>();

        L.Register(mod, "expect", static (ref CallContext c) =>
        {
            if (!c[0].IsTruthy)
            {
                string msg = c.IsNoneOrNil(1) ? "expectation failed" : c.CheckString(1);
                throw new LuaException(Value.FromText(msg));
            }
            return c.Return(true);
        });

        L.Register(mod, "expectEq", static (ref CallContext c) =>
        {
            Value actual = c[0];
            Value expected = c[1];
            if (!c.L.Equals(actual, expected))
            {
                string prefix = c.IsNoneOrNil(2) ? "" : c.CheckString(2) + ": ";
                throw new LuaException(Value.FromText(
                    $"{prefix}expected {c.L.ToStringMeta(expected)}, got {c.L.ToStringMeta(actual)}"));
            }
            return c.Return(true);
        });

        L.Register(mod, "expectErr", static (ref CallContext c) =>
        {
            if (!ResultLib.TryUnwrap(c[0], out bool ok, out _) || ok)
            {
                string msg = c.IsNoneOrNil(1) ? "expected an Err Result" : c.CheckString(1);
                throw new LuaException(Value.FromText(msg));
            }
            return c.Return(true);
        });

        L.Register(mod, "case", (ref CallContext c) =>
        {
            string name = c.CheckString(0);
            Value fn = c.CheckFunction(1);
            try
            {
                c.L.Call(fn, ReadOnlySpan<Value>.Empty);
                passed++;
                cases.Add((name, true, null));
                return c.Return(true, Value.Nil);
            }
            catch (LuaException ex)
            {
                string msg = c.L.ToStringMeta(ex.Value);
                failed++;
                cases.Add((name, false, msg));
                return c.Return(false, Value.FromText($"{name}: {msg}"));
            }
        });

        L.Register(mod, "table", (ref CallContext c) =>
        {
            LuaState st = c.L;
            string group = c.CheckString(0);
            Value rowsVal = c[1];
            Value fn = c.CheckFunction(2);
            var failures = new LuaList(st);
            int idx = 0;

            void RunRow(Value row)
            {
                string label = $"{group}[{idx}]";
                if (row.O is Table rt)
                {
                    Value rn = rt.GetStr("name");
                    if (rn.IsString) label = $"{group}/{rn.AsString}";
                }
                idx++;
                try
                {
                    st.Call(fn, [row]);
                    passed++;
                    cases.Add((label, true, null));
                }
                catch (LuaException ex)
                {
                    string msg = $"{label}: {st.ToStringMeta(ex.Value)}";
                    failed++;
                    cases.Add((label, false, msg));
                    failures.Items.Add(Value.FromText(msg));
                }
            }

            if (rowsVal.O is LuaList ll)
            {
                for (int i = 0; i < ll.Items.Count; i++) RunRow(ll.Items[i]);
            }
            else if (rowsVal.O is Table t)
            {
                for (int i = 1, n = t.Length; i <= n; i++) RunRow(t.GetInt(i));
            }
            else
            {
                throw c.ArgError(1, "expected List or table of test rows");
            }
            return c.Return(failures.Items.Count == 0, Value.FromUserdata(failures));
        });

        L.Register(mod, "summary", (ref CallContext c) =>
        {
            var t = new Table();
            t.SetStr("passed", Value.FromInt(passed));
            t.SetStr("failed", Value.FromInt(failed));
            t.SetStr("total", Value.FromInt(passed + failed));
            return c.Return(Value.FromTable(t));
        });

        if (!hermetic)
        {
            L.Register(mod, "bench", static (ref CallContext c) =>
            {
                string name = c.CheckString(0);
                Value fn = c.CheckFunction(1);
                double minMs = c.IsNoneOrNil(2) ? 20.0 : c.CheckNumber(2);
                if (minMs <= 0) minMs = 1.0;

                long n = 1;
                double elapsedMs;
                var sw = new Stopwatch();
                while (true)
                {
                    sw.Restart();
                    c.L.Call(fn, [Value.FromInt(n)]);
                    sw.Stop();
                    elapsedMs = sw.Elapsed.TotalMilliseconds;
                    if (elapsedMs >= minMs || n >= 10_000_000) break;
                    long next = elapsedMs <= 0.001 ? n * 10 : Math.Max(n * 2, (long)(n * (minMs / elapsedMs) * 1.2));
                    n = Math.Min(10_000_000, Math.Max(n + 1, next));
                }
                double nsPerOp = n > 0 ? (elapsedMs * 1_000_000.0) / n : 0.0;
                var res = new Table();
                res.SetStr("name", Value.FromText(name));
                res.SetStr("iterations", Value.FromInt(n));
                res.SetStr("totalMs", Value.FromFloat(elapsedMs));
                res.SetStr("nsPerOp", Value.FromFloat(nsPerOp));
                return c.Return(Value.FromTable(res));
            });
        }

        L.Globals.SetStr("test", Value.FromTable(mod));
        L.LoadedModules.SetStr("test", Value.FromTable(mod));
    }
}
