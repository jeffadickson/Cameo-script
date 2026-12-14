using System.Diagnostics;
using Cameo.Runtime.Vm;

namespace Cameo.Runtime.Stdlib;

/// <summary>
/// Go-inspired explicit cancellation/deadline propagation (<c>Context</c>) and
/// <c>errgroup</c>-style structured task scopes (<c>TaskScope</c>) built on top of Cameo's
/// cooperative <c>Future</c> scheduler.
/// </summary>
public static class ContextLib
{
    internal sealed class LuaContext : IUserdata
    {
        private readonly LuaState _state;
        private readonly List<LuaContext> _children = new();
        private FutureError? _err;

        public string TypeName => "Context";
        public Table? Metatable { get; set; }
        public LuaFuture Done { get; }
        public double? DeadlineSeconds { get; }
        public bool IsCancelled => _err != null;
        public FutureError? Error => _err;

        public LuaContext(LuaState state, Table meta, LuaContext? parent, double? deadlineSeconds)
        {
            _state = state;
            Metatable = meta;
            Done = new LuaFuture(state);
            DeadlineSeconds = deadlineSeconds;
            if (parent != null)
            {
                if (parent._err is { } pe)
                {
                    Cancel(pe);
                }
                else
                {
                    parent._children.Add(this);
                }
            }
        }

        public bool Cancel(FutureError? err = null)
        {
            if (_err != null) return false;
            _err = err ?? new FutureError(FutureErrorKind.Cancelled, "context cancelled");
            Done.Complete(Value.True);
            foreach (LuaContext child in _children)
                child.Cancel(_err);
            _children.Clear();
            return true;
        }
    }

    internal sealed class LuaTaskScope : IUserdata
    {
        public string TypeName => "TaskScope";
        public Table? Metatable { get; set; }
        public LuaContext Context { get; }
        public bool FailFast { get; }
        public List<LuaFuture> Children { get; } = new();
        // Only joinAll exposes separate handles. Keep both lists in spawn order.
        public List<LuaFuture>? Handles { get; init; }
        public FutureError? FirstError;

        public LuaTaskScope(Table meta, LuaContext ctx, bool failFast)
        {
            Metatable = meta;
            Context = ctx;
            FailFast = failFast;
        }

        public void CancelAll(FutureError? reason = null, bool forceFailChildren = false)
        {
            FutureError err = reason ?? new FutureError(FutureErrorKind.Cancelled, "cancelled");
            Context.Cancel(err);
            if (forceFailChildren)
            {
                foreach (LuaFuture f in Children)
                    if (!f.IsDone) f.Fail(new FutureError(FutureErrorKind.Cancelled, "cancelled"));
            }
        }
    }

    public static void Open(LuaState L)
    {
        var ctxMethods = Table.Library(12);
        var ctxMeta = new Table();
        ctxMeta.SetStr("__index", Value.FromTable(ctxMethods));
        ctxMeta.SetStr("__name", Value.FromText("Context"));
        L.Register(ctxMeta, "__tostring", static (ref CallContext c) =>
        {
            LuaContext ctx = CheckCtx(ref c, 0);
            string state = ctx.IsCancelled ? FutureError.KindName(ctx.Error!.Kind) : "active";
            return c.Return($"Context({state})");
        });

        LuaContext MakeChild(LuaState state, LuaContext? parent, double? timeoutSeconds)
        {
            double? deadline = parent?.DeadlineSeconds;
            if (timeoutSeconds is { } sec)
            {
                if (!double.IsFinite(sec) || sec < 0 || sec > int.MaxValue / 1000.0)
                    throw new LuaException("Context timeout must be finite and between 0 and 2147483.647 seconds");
                double nowSec = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
                double d = nowSec + sec;
                deadline = deadline.HasValue ? Math.Min(deadline.Value, d) : d;
            }
            var child = new LuaContext(state, ctxMeta, parent, deadline);
            if (timeoutSeconds is { } tsec && !child.IsCancelled)
            {
                state.Scheduler.AddTimer(tsec, () =>
                    child.Cancel(new FutureError(FutureErrorKind.Timeout, "context deadline exceeded")));
            }
            return child;
        }

        Value MakeCancelFn(LuaContext ctx) => Value.FromFunction(new NativeFunction("cancel", (ref CallContext c) =>
            c.Return(ctx.Cancel())));

        L.Register(ctxMethods, "background", (ref CallContext c) =>
            c.Return(Value.FromUserdata(new LuaContext(c.L, ctxMeta, null, null))));

        L.Register(ctxMethods, "withCancel", (ref CallContext c) =>
        {
            LuaContext? parent = c.IsNoneOrNil(0) ? null : CheckCtx(ref c, 0);
            LuaContext child = MakeChild(c.L, parent, null);
            return c.Return(Value.FromUserdata(child), MakeCancelFn(child));
        });

        L.Register(ctxMethods, "withTimeout", (ref CallContext c) =>
        {
            LuaContext? parent;
            double seconds;
            if (c[0].O is LuaContext p)
            {
                parent = p;
                seconds = c.CheckNumber(1);
            }
            else if (c.IsNoneOrNil(0) && c.Count >= 2)
            {
                parent = null;
                seconds = c.CheckNumber(1);
            }
            else
            {
                parent = null;
                seconds = c.CheckNumber(0);
            }
            LuaContext child = MakeChild(c.L, parent, seconds);
            return c.Return(Value.FromUserdata(child), MakeCancelFn(child));
        });

        L.RegisterInstance<LuaContext>(ctxMethods, "isCancelled", static (ref CallContext c) =>
            c.Return(CheckCtx(ref c, 0).IsCancelled));
        L.RegisterInstance<LuaContext>(ctxMethods, "err", static (ref CallContext c) =>
        {
            LuaContext ctx = CheckCtx(ref c, 0);
            return c.Return(ctx.Error is { } e ? e.ToValue(c.L) : Value.Nil);
        });
        L.RegisterInstance<LuaContext>(ctxMethods, "deadline", static (ref CallContext c) =>
        {
            LuaContext ctx = CheckCtx(ref c, 0);
            return c.Return(ctx.DeadlineSeconds is { } d ? Value.FromFloat(d) : Value.Nil);
        });
        L.RegisterInstance<LuaContext>(ctxMethods, "cancel", static (ref CallContext c) =>
            c.Return(CheckCtx(ref c, 0).Cancel()));
        L.RegisterInstance<LuaContext>(ctxMethods, "done", static (ref CallContext c) =>
            c.Return(Value.FromUserdata(CheckCtx(ref c, 0).Done)));
        L.RegisterInstance<LuaContext>(ctxMethods, "deriveCancel", (ref CallContext c) =>
        {
            LuaContext parent = CheckCtx(ref c, 0);
            LuaContext child = MakeChild(c.L, parent, null);
            return c.Return(Value.FromUserdata(child), MakeCancelFn(child));
        });
        L.RegisterInstance<LuaContext>(ctxMethods, "deriveTimeout", (ref CallContext c) =>
        {
            LuaContext parent = CheckCtx(ref c, 0);
            double seconds = c.CheckNumber(1);
            LuaContext child = MakeChild(c.L, parent, seconds);
            return c.Return(Value.FromUserdata(child), MakeCancelFn(child));
        });
        L.RegisterInstance<LuaContext>(ctxMethods, "await", static (ref CallContext c) =>
        {
            LuaContext ctx = CheckCtx(ref c, 0);
            LuaFuture fut = c[1].O as LuaFuture ?? throw c.TypeError(1, "Future");
            if (ctx.Error is { } already)
                return c.Return(Value.Nil, already.ToValue(c.L));
            if (fut.IsDone)
                return FutureLib.WaitFor(ref c, fut, throws: false, timeout: -1);
            var race = new LuaFuture(c.L);
            fut.OnComplete(d =>
            {
                if (d.Error is { } e) race.Fail(e);
                else race.Complete(d.Value);
            });
            ctx.Done.OnComplete(_ =>
            {
                if (!race.IsDone)
                    race.Fail(ctx.Error ?? new FutureError(FutureErrorKind.Cancelled, "context cancelled"));
            });
            return FutureLib.WaitFor(ref c, race, throws: false, timeout: -1);
        });

        L.Register(ctxMethods, "select", static (ref CallContext c) =>
        {
            LuaContext ctx = CheckCtx(ref c, 0);
            List<LuaFuture> all = FutureLib.ExtractFutureList(ref c, 1);
            if (ctx.Error is { } already)
                return c.Return(Value.FromInt(-1), Value.Nil, already.ToValue(c.L));
            int winIdx = -1;
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i].IsDone) { winIdx = i; break; }
            }
            if (winIdx < 0)
            {
                bool settled = c.L.Scheduler.RunUntil(() =>
                {
                    if (ctx.IsCancelled) return true;
                    for (int i = 0; i < all.Count; i++)
                    {
                        if (all[i].IsDone) { winIdx = i; return true; }
                    }
                    return false;
                });
                if (ctx.IsCancelled)
                    return c.Return(Value.FromInt(-1), Value.Nil, ctx.Error!.ToValue(c.L));
                if (!settled || winIdx < 0)
                    return c.Return(Value.FromInt(-1), Value.Nil, new FutureError(FutureErrorKind.Deadlock, "nothing left to run that could complete any future").ToValue(c.L));
            }
            LuaFuture winner = all[winIdx];
            if (winner.Error is { } e)
                return c.Return(Value.FromInt(winIdx), Value.Nil, e.ToValue(c.L));
            return c.Return(Value.FromInt(winIdx), winner.Value, Value.Nil);
        });

        L.Globals.SetStr("Context", Value.FromTable(ctxMethods));
        L.LoadedModules.SetStr("Context", Value.FromTable(ctxMethods));

        // ---- TaskScope (structured concurrency / Go errgroup) ----
        var scopeMethods = Table.Library(5);
        var scopeMeta = new Table();
        scopeMeta.SetStr("__index", Value.FromTable(scopeMethods));
        scopeMeta.SetStr("__name", Value.FromText("TaskScope"));

        int RunScope(ref CallContext c, bool failFast, bool collect = false)
        {
            LuaContext? parent;
            Value fn;
            if (c[0].O is LuaContext p)
            {
                parent = p;
                fn = c.CheckFunction(1);
            }
            else
            {
                parent = null;
                fn = c.CheckFunction(0);
            }
            LuaContext childCtx = MakeChild(c.L, parent, null);
            var scope = new LuaTaskScope(scopeMeta, childCtx, failFast)
            {
                Handles = collect ? new() : null
            };
            Value bodyResult = Value.Nil;
            FutureError? bodyErr = null;
            try
            {
                if (!collect || !childCtx.IsCancelled)
                    bodyResult = c.L.Call1(fn, Value.FromUserdata(scope));
            }
            catch (LuaException ex)
            {
                bodyErr = FutureError.FromRaised(c.L, ex.Value);
                scope.FirstError ??= bodyErr;
                scope.CancelAll(bodyErr);
            }

            if (childCtx.IsCancelled)
                scope.CancelAll(childCtx.Error);

            // Join every spawned child before returning from the scope.
            if (scope.Children.Count > 0)
            {
                // First let cooperative tasks wake up on Context.Done and finish cleanly.
                // Settled futures cannot become pending again. Skip the joined
                // prefix but re-read Count because a child can spawn more work.
                int joined = 0;
                bool AllJoined()
                {
                    while (joined < scope.Children.Count)
                    {
                        if (!scope.Children[joined].IsDone || scope.Handles?[joined].IsDone == false) return false;
                        joined++;
                    }
                    return true;
                }
                bool allDone = c.L.Scheduler.RunUntil(AllJoined);
                if (!allDone)
                {
                    var stalled = collect ? new FutureError(FutureErrorKind.Deadlock, "no runnable task can complete this scope") : null;
                    // Wake context-aware waiters before marking unreachable
                    // children cancelled. Let their cleanup run inside the join.
                    if (collect) childCtx.Cancel(stalled);
                    if (!collect || !c.L.Scheduler.RunUntil(AllJoined))
                    {
                        scope.CancelAll(childCtx.Error, forceFailChildren: true);
                        if (scope.Handles != null)
                            foreach (var handle in scope.Handles)
                                if (!handle.IsDone) handle.Fail(childCtx.Error!);
                    }
                }
                if (failFast && scope.FirstError == null)
                {
                    foreach (LuaFuture child in scope.Children)
                    {
                        if (child.Error is { } ce)
                        {
                            scope.FirstError = ce;
                            break;
                        }
                    }
                }
            }

            if (scope.Handles is { } handles)
            {
                // Capture cancellation before normal scope teardown. The body
                // and its cancellation share one reason. Never count it twice.
                var reason = bodyErr ?? childCtx.Error;
                childCtx.Cancel();
                var errors = new LuaList(c.L);
                if (reason != null) errors.Items.Add(reason.ToValue(c.L));
                for (int i = 0; i < scope.Children.Count; i++)
                {
                    var failure = scope.Children[i].Error ?? handles[i].Error;
                    if (failure != null) errors.Items.Add(failure.ToValue(c.L));
                }
                c.L.CheckArrayLength(errors.Items.Count);
                bool success = errors.Items.Count == 0;
                return c.Return(ResultLib.CreateValue(c.L, success, success ? bodyResult : Value.FromUserdata(errors)));
            }

            // Ensure context is closed when the scope exits.
            childCtx.Cancel();

            FutureError? finalErr = bodyErr ?? (failFast ? scope.FirstError : null);
            if (finalErr != null)
                return c.Return(ResultLib.CreateValue(c.L, false, finalErr.ToValue(c.L)));
            return c.Return(ResultLib.CreateValue(c.L, true, bodyResult));
        }

        L.Register(scopeMethods, "joinAll", (ref CallContext c) => RunScope(ref c, failFast: false, collect: true));
        L.Register(scopeMethods, "run", (ref CallContext c) => RunScope(ref c, failFast: false));
        L.Register(scopeMethods, "errGroup", (ref CallContext c) => RunScope(ref c, failFast: true));

        L.RegisterInstance<LuaTaskScope>(scopeMethods, "ctx", static (ref CallContext c) =>
            c.Return(Value.FromUserdata(CheckScope(ref c, 0).Context)));
        L.RegisterInstance<LuaTaskScope>(scopeMethods, "spawn", static (ref CallContext c) =>
        {
            LuaTaskScope scope = CheckScope(ref c, 0);
            Value fn = c.CheckFunction(1);
            LuaFuture? handle = scope.Handles == null ? null : new LuaFuture(c.L);
            LuaFuture fut = FutureLib.StartTask(c.L, fn, c.ArgsFrom(2), handle);
            if (handle != null) scope.Handles!.Add(handle);
            scope.Children.Add(fut);
            if (scope.Context.IsCancelled)
                fut.Fail(scope.Context.Error ?? new FutureError(FutureErrorKind.Cancelled, "cancelled"));
            if (scope.FailFast)
            {
                fut.OnComplete(d =>
                {
                    if (d.Error is { } err && scope.FirstError == null)
                    {
                        scope.FirstError = err;
                        scope.CancelAll(err, forceFailChildren: false);
                    }
                });
            }
            return c.Return(Value.FromUserdata(handle ?? fut));
        });

        L.Globals.SetStr("TaskScope", Value.FromTable(scopeMethods));
        L.LoadedModules.SetStr("TaskScope", Value.FromTable(scopeMethods));
    }

    private static LuaContext CheckCtx(ref CallContext c, int i) =>
        c[i].O as LuaContext ?? throw c.TypeError(i, "Context");

    private static LuaTaskScope CheckScope(ref CallContext c, int i) =>
        c[i].O as LuaTaskScope ?? throw c.TypeError(i, "TaskScope");
}
