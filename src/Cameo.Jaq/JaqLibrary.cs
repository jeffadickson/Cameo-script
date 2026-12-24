using System.Buffers;
using System.Text;
using Cameo.Runtime;
using Cameo.Runtime.Stdlib;
using Cameo.Runtime.Vm;
using JaqNet;
using JaqNet.Formats;

namespace Cameo.Jaq;

/// <summary>Configuration for the optional <c>jaq</c> library inside Cameo scripts.</summary>
public sealed class JaqLibraryOptions
{
    /// <summary>Expose pure-managed <c>JaqNet.Formats</c> helpers (YAML, TOML, XML). Defaults to <see langword="true"/>.</summary>
    public bool EnableFormats { get; init; } = true;

    /// <summary>Enable <see cref="JaqLibraries.Linq"/> by default on <c>jaq.compile</c>/<c>queryJson</c>/<c>eval</c>.</summary>
    public bool DefaultLinq { get; init; }

    /// <summary>Enable <see cref="JaqLibraries.Tensor"/> by default on <c>jaq.compile</c>/<c>queryJson</c>/<c>eval</c>.</summary>
    public bool DefaultTensor { get; init; }

    /// <summary>Default execution fuel limit for jaq runs when not overridden per call.</summary>
    public long DefaultMaxSteps { get; init; } = 1_000_000;

    /// <summary>Default output value count limit for jaq runs.</summary>
    public int DefaultMaxOutputs { get; init; } = 10_000;

    /// <summary>Default cumulative UTF-8 output byte limit for jaq runs.</summary>
    public int DefaultMaxOutputBytes { get; init; } = 10 * 1024 * 1024;

    /// <summary>Default recursion depth limit for jaq runs.</summary>
    public int DefaultMaxRecursionDepth { get; init; } = 64;
}

/// <summary>Immutable, thread-safe wrapper around a compiled <see cref="JaqFilter"/> transferable across Cameo workers.</summary>
public sealed class LuaJaqFilter : IUserdata, IFreezable, IValueTransferable
{
    private readonly LuaState _state;
    private readonly JaqFilter _filter;
    private readonly JaqLibraryOptions _options;

    internal LuaJaqFilter(LuaState state, JaqFilter filter, JaqLibraryOptions options)
    {
        _state = state;
        _filter = filter;
        _options = options;
    }

    /// <summary>The underlying compiled <see cref="JaqFilter"/>.</summary>
    public JaqFilter Filter => _filter;

    public string TypeName => "JaqFilter";
    public Table? Metatable { get => _state.MetaFor("JaqFilter"); set { } }
    public bool IsFrozen => true;
    public void Freeze(HashSet<object> visited) { }

    public Value TransferTo(LuaState target, Func<Value, Value> copyChild) =>
        Value.FromUserdata(new LuaJaqFilter(target, _filter, _options));

    internal JaqLibraryOptions Options => _options;
}

/// <summary>
/// Optional <c>jaq</c> library backed by <c>JaqNet</c> (plus optional <c>JaqNet.Formats</c>).
/// Safe in default, Sandboxed, and Hermetic modes: Hermetic/Sandboxed enforce <see cref="JaqOptions.Sandboxed"/>,
/// omit <c>jaq.queryFile</c>, freeze the module table, and propagate step/abort budgets.
/// </summary>
public static class JaqLibrary
{
    private const string TypeDeclarations = """
        global record JaqError
           message: string
           kind: string
        end

        global record JaqShapeResult
           json: string
           outputCount: integer
           truncated: boolean
           error: string
        end

        global record JaqFilter
           userdata
           code: function(self): string
           queryJson: function(self, string, ? table): Result<List<any>, JaqError>
           eval: function(self, any, ? table): Result<List<any>, JaqError>
           firstJson: function(self, string, ? table): Result<any, JaqError>
           first: function(self, any, ? table): Result<any, JaqError>
        end

        global record jaq
           compile: function(string, ? table): Result<JaqFilter, JaqError>
           queryJson: function(string, string, ? table): Result<List<any>, JaqError>
           eval: function(any, string, ? table): Result<List<any>, JaqError>
           shape: function(string, string, ? table): JaqShapeResult
           schema: function(string, ? integer, ? integer, ? integer): Result<string, JaqError>
           fromYaml: function(string): Result<List<any>, JaqError>
           toYaml: function(any): Result<string, JaqError>
           fromToml: function(string): Result<any, JaqError>
           toToml: function(any): Result<string, JaqError>
           fromXml: function(string): Result<List<any>, JaqError>
           toXml: function(any): Result<string, JaqError>
           queryFile: function(string, string, ? table): Result<List<any>, JaqError>
        end
        """;

    /// <summary>Enables the <c>jaq</c> library on <paramref name="engine"/> and all child workers.</summary>
    public static void Enable(ScriptEngine engine, JaqLibraryOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        var opts = options ?? new JaqLibraryOptions();
        engine.DeclareGlobal(TypeDeclarations, "jaq.d.tl");
        engine.State.RegisterExtension(L => Open(L, opts));
    }

    /// <summary>Opens the <c>jaq</c> library on <paramref name="L"/>.</summary>
    public static void Open(LuaState L, JaqLibraryOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(L);
        var opts = options ?? new JaqLibraryOptions();
        bool restricted = L.IsHermetic || L.IsSandboxed;

        var filterMethods = new Table();
        L.RegisterInstance<LuaJaqFilter>(filterMethods, "code", static (ref CallContext c) =>
            c.Return(Value.FromText(CheckFilter(ref c, 0).Filter.Code)));
        L.RegisterInstance<LuaJaqFilter>(filterMethods, "queryJson", (ref CallContext c) =>
        {
            var f = CheckFilter(ref c, 0);
            string json = c.CheckText(1);
            Table? runOptsTbl = c.IsNoneOrNil(2) ? null : c.CheckTable(2);
            return ExecuteJson(ref c, f.Filter, json, f.Options, runOptsTbl, firstOnly: false);
        });
        L.RegisterInstance<LuaJaqFilter>(filterMethods, "firstJson", (ref CallContext c) =>
        {
            var f = CheckFilter(ref c, 0);
            string json = c.CheckText(1);
            Table? runOptsTbl = c.IsNoneOrNil(2) ? null : c.CheckTable(2);
            return ExecuteJson(ref c, f.Filter, json, f.Options, runOptsTbl, firstOnly: true);
        });
        L.RegisterInstance<LuaJaqFilter>(filterMethods, "eval", (ref CallContext c) =>
        {
            var f = CheckFilter(ref c, 0);
            c.CheckAny(1);
            Table? runOptsTbl = c.IsNoneOrNil(2) ? null : c.CheckTable(2);
            return ExecuteValue(ref c, f.Filter, c[1], f.Options, runOptsTbl, firstOnly: false);
        });
        L.RegisterInstance<LuaJaqFilter>(filterMethods, "first", (ref CallContext c) =>
        {
            var f = CheckFilter(ref c, 0);
            c.CheckAny(1);
            Table? runOptsTbl = c.IsNoneOrNil(2) ? null : c.CheckTable(2);
            return ExecuteValue(ref c, f.Filter, c[1], f.Options, runOptsTbl, firstOnly: true);
        });

        Table filterMeta = L.MetaFor("JaqFilter");
        filterMeta.SetStr("__index", Value.FromTable(filterMethods));
        filterMeta.SetStr("__metatable", Value.FromText("JaqFilter"));
        L.Register(filterMeta, "__tostring", static (ref CallContext c) =>
        {
            var f = CheckFilter(ref c, 0);
            return c.Return(Value.FromText($"JaqFilter({f.Filter.Code})"));
        });

        var errMeta = L.MetaFor("JaqError");
        L.Register(errMeta, "__tostring", static (ref CallContext c) =>
        {
            Table t = c.CheckTable(0);
            return c.Return(Value.FromText($"JaqError({t.GetStr("kind").ToText()}): {t.GetStr("message").ToText()}"));
        });

        var lib = new Table();
        L.Register(lib, "compile", (ref CallContext c) =>
        {
            string expr = c.CheckText(0);
            Table? optTbl = c.IsNoneOrNil(1) ? null : c.CheckTable(1);
            if (!TryCompile(c.L, expr, opts, optTbl, out var compiled, out var errVal))
                return ReturnErr(ref c, errVal);
            return ReturnOk(ref c, Value.FromUserdata(new LuaJaqFilter(c.L, compiled!, opts)));
        });
        L.Register(lib, "queryJson", (ref CallContext c) =>
        {
            string json = c.CheckText(0);
            string expr = c.CheckText(1);
            Table? optTbl = c.IsNoneOrNil(2) ? null : c.CheckTable(2);
            if (!TryCompile(c.L, expr, opts, optTbl, out var compiled, out var errVal))
                return ReturnErr(ref c, errVal);
            return ExecuteJson(ref c, compiled!, json, opts, optTbl, firstOnly: false);
        });
        L.Register(lib, "eval", (ref CallContext c) =>
        {
            c.CheckAny(0);
            string expr = c.CheckText(1);
            Table? optTbl = c.IsNoneOrNil(2) ? null : c.CheckTable(2);
            if (!TryCompile(c.L, expr, opts, optTbl, out var compiled, out var errVal))
                return ReturnErr(ref c, errVal);
            return ExecuteValue(ref c, compiled!, c[0], opts, optTbl, firstOnly: false);
        });
        L.Register(lib, "shape", (ref CallContext c) =>
        {
            string json = c.CheckText(0);
            string expr = c.CheckText(1);
            Table? optTbl = c.IsNoneOrNil(2) ? null : c.CheckTable(2);
            var libs = BuildLibraries(opts, optTbl);
            long maxSteps = ClampMaxSteps(c.L, GetLongOpt(optTbl, "maxSteps", opts.DefaultMaxSteps));
            var shapeOpts = new JaqShapeOptions
            {
                MaxOutputBytes = (int)Math.Clamp(GetLongOpt(optTbl, "maxOutputBytes", opts.DefaultMaxOutputBytes), 1, int.MaxValue),
                MaxOutputs = (int)Math.Clamp(GetLongOpt(optTbl, "maxOutputs", opts.DefaultMaxOutputs), 1, int.MaxValue),
                MaxRecursionDepth = (int)Math.Clamp(GetLongOpt(optTbl, "maxRecursionDepth", opts.DefaultMaxRecursionDepth), 1, int.MaxValue),
                MaxSteps = maxSteps,
                Indented = GetBoolOpt(optTbl, "indented", false),
                Libraries = libs,
            };
            var res = JaqShaper.Project(json, expr, shapeOpts);
            var tbl = new Table(0, 4);
            tbl.SetStr("json", Value.FromText(res.Json));
            tbl.SetStr("outputCount", Value.FromInt(res.OutputCount));
            tbl.SetStr("truncated", Value.FromBool(res.Truncated));
            tbl.SetStr("error", res.Error is null ? Value.Nil : Value.FromText(res.Error));
            return c.Return(Value.FromTable(tbl));
        });
        L.Register(lib, "schema", (ref CallContext c) =>
        {
            string json = c.CheckText(0);
            int maxDepth = c.IsNoneOrNil(1) ? 4 : (int)c.CheckInt(1);
            int maxKeys = c.IsNoneOrNil(2) ? 32 : (int)c.CheckInt(2);
            int sampleItems = c.IsNoneOrNil(3) ? 2 : (int)c.CheckInt(3);
            try
            {
                if (!JaqValue.TryParse(json, out var parsed))
                    return ReturnErr(ref c, MakeError(c.L, "parse", "invalid JSON input"));
                return ReturnOk(ref c, Value.FromText(JaqShaper.SummarizeSchema(parsed, maxDepth, maxKeys, sampleItems).ToString()));
            }
            catch (Exception ex) when (ex is not LuaAbortException)
            {
                return ReturnErr(ref c, MakeError(c.L, "schema", ex.Message));
            }
        });

        if (opts.EnableFormats)
        {
            L.Register(lib, "fromYaml", (ref CallContext c) => ReadFormat(ref c, JaqFormat.Yaml));
            L.Register(lib, "toYaml", (ref CallContext c) => WriteFormat(ref c, JaqFormat.Yaml));
            L.Register(lib, "fromToml", (ref CallContext c) => ReadFormatSingle(ref c, JaqFormat.Toml));
            L.Register(lib, "toToml", (ref CallContext c) => WriteFormat(ref c, JaqFormat.Toml));
            L.Register(lib, "fromXml", (ref CallContext c) => ReadFormat(ref c, JaqFormat.Xml));
            L.Register(lib, "toXml", (ref CallContext c) => WriteFormat(ref c, JaqFormat.Xml));
        }

        if (!restricted)
        {
            L.Register(lib, "queryFile", (ref CallContext c) =>
            {
                string path = c.CheckText(0);
                string expr = c.CheckText(1);
                Table? optTbl = c.IsNoneOrNil(2) ? null : c.CheckTable(2);
                if (!FsLib.TryReadAllText(c.L, path, out string text, out Value ioErr))
                    return ReturnErr(ref c, ioErr);
                if (!TryCompile(c.L, expr, opts, optTbl, out var compiled, out var errVal))
                    return ReturnErr(ref c, errVal);
                return ExecuteJson(ref c, compiled!, LuaText.Decode(text), opts, optTbl, firstOnly: false);
            });
        }

        L.Globals.SetStr("jaq", Value.FromTable(lib));
        L.LoadedModules.SetStr("jaq", Value.FromTable(lib));
    }

    static LuaJaqFilter CheckFilter(ref CallContext c, int i) =>
        c[i].O as LuaJaqFilter ?? throw c.TypeError(i, "JaqFilter");

    static bool TryCompile(LuaState L, string expr, JaqLibraryOptions defaults, Table? optTbl, out JaqFilter? filter, out Value errVal)
    {
        bool restricted = L.IsHermetic || L.IsSandboxed;
        var jaqOpts = restricted ? JaqOptions.Sandboxed() : new JaqOptions();
        jaqOpts.Libraries = BuildLibraries(defaults, optTbl);

        bool useFormats = defaults.EnableFormats && GetBoolOpt(optTbl, "formats", defaults.EnableFormats);
        if (useFormats)
        {
            foreach (var fn in JaqFormats.Functions) jaqOpts.Functions.Add(fn);
        }

        if (optTbl is not null && optTbl.GetStr("vars").O is Table varsTbl)
        {
            try
            {
                foreach (var kv in varsTbl.Pairs())
                    jaqOpts.Variables[kv.Key.ToText()] = JaqValueBridge.FromCameo(L, kv.Value);
            }
            catch (Exception ex) when (ex is not LuaAbortException)
            {
                filter = null;
                errVal = MakeError(L, "vars", ex.Message);
                return false;
            }
        }

        if (!JaqFilter.TryCompile(expr, out filter, out var errors, jaqOpts))
        {
            errVal = MakeError(L, "compile", string.Join("; ", errors));
            return false;
        }
        errVal = Value.Nil;
        return true;
    }

    static JaqLibraries BuildLibraries(JaqLibraryOptions defaults, Table? optTbl)
    {
        bool linq = GetBoolOpt(optTbl, "linq", defaults.DefaultLinq);
        bool tensor = GetBoolOpt(optTbl, "tensor", defaults.DefaultTensor);
        return (linq ? JaqLibraries.Linq : JaqLibraries.None) | (tensor ? JaqLibraries.Tensor : JaqLibraries.None);
    }

    static int ExecuteJson(ref CallContext c, JaqFilter filter, string jsonText, JaqLibraryOptions defaults, Table? optTbl, bool firstOnly)
    {
        if (!JaqValue.TryParse(jsonText, out var input))
            return ReturnErr(ref c, MakeError(c.L, "parse", "invalid JSON input"));
        return ExecuteCore(ref c, filter, input, defaults, optTbl, firstOnly);
    }

    static int ExecuteValue(ref CallContext c, JaqFilter filter, in Value cameoValue, JaqLibraryOptions defaults, Table? optTbl, bool firstOnly)
    {
        JaqValue input;
        try
        {
            input = JaqValueBridge.FromCameo(c.L, cameoValue);
        }
        catch (Exception ex) when (ex is not LuaAbortException)
        {
            return ReturnErr(ref c, MakeError(c.L, "convert", ex.Message));
        }
        return ExecuteCore(ref c, filter, input, defaults, optTbl, firstOnly);
    }

    static int ExecuteCore(ref CallContext c, JaqFilter filter, JaqValue input, JaqLibraryOptions defaults, Table? optTbl, bool firstOnly)
    {
        var L = c.L;
        L.CheckAbort();
        long requestedSteps = GetLongOpt(optTbl, "maxSteps", defaults.DefaultMaxSteps);
        long maxSteps = ClampMaxSteps(L, requestedSteps);
        var runOpts = new JaqRunOptions
        {
            MaxSteps = maxSteps,
            MaxOutputs = (int)Math.Clamp(GetLongOpt(optTbl, "maxOutputs", defaults.DefaultMaxOutputs), 1, int.MaxValue),
            MaxOutputBytes = (int)Math.Clamp(GetLongOpt(optTbl, "maxOutputBytes", defaults.DefaultMaxOutputBytes), 1, int.MaxValue),
            MaxRecursionDepth = (int)Math.Clamp(GetLongOpt(optTbl, "maxRecursionDepth", defaults.DefaultMaxRecursionDepth), 1, int.MaxValue),
        };

        var list = firstOnly ? null : new LuaList(L);
        long consumed = 0;
        try
        {
            foreach (var r in filter.RunResults(input, runOpts))
            {
                L.CheckAbort();
                consumed++;
                if (r.IsError)
                {
                    if (L.StepBudget > 0 && r.ErrorMessage.Contains("maximum execution steps", StringComparison.Ordinal))
                    {
                        L.ConsumeSteps(L.StepsRemaining);
                        throw new LuaAbortException(AbortReason.StepLimit);
                    }
                    L.ConsumeSteps(consumed);
                    return ReturnErr(ref c, MakeError(L, "runtime", r.ErrorMessage));
                }
                if (r.IsHalt)
                {
                    L.ConsumeSteps(consumed);
                    return ReturnErr(ref c, MakeError(L, "halt", $"halted with code {r.HaltCode}"));
                }
                var converted = JaqValueBridge.ToCameo(L, r.Value);
                if (firstOnly)
                {
                    L.ConsumeSteps(consumed);
                    return ReturnOk(ref c, converted);
                }
                list!.Items.Add(converted);
            }
            L.ConsumeSteps(consumed);
            return firstOnly
                ? ReturnOk(ref c, JsonLib.GetNullSentinel(L))
                : ReturnOk(ref c, Value.FromUserdata(list!));
        }
        catch (JaqException ex)
        {
            if (L.StepBudget > 0 && ex.Message.Contains("maximum execution steps", StringComparison.Ordinal))
            {
                L.ConsumeSteps(L.StepsRemaining);
                throw new LuaAbortException(AbortReason.StepLimit);
            }
            L.ConsumeSteps(consumed);
            return ReturnErr(ref c, MakeError(L, "runtime", ex.Message));
        }
    }

    static long ClampMaxSteps(LuaState L, long requested)
    {
        if (requested <= 0) requested = 1;
        if (L.StepBudget <= 0) return requested;
        long remaining = L.StepsRemaining;
        if (remaining <= 0)
        {
            L.CheckAbortOrStep();
            return 1;
        }
        return Math.Min(requested, remaining);
    }

    static int ReadFormat(ref CallContext c, JaqFormat format)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(c.CheckText(0));
        try
        {
            var list = new LuaList(c.L);
            foreach (var v in JaqFormats.Read(format, bytes, slurp: false))
                list.Items.Add(JaqValueBridge.ToCameo(c.L, v));
            return ReturnOk(ref c, Value.FromUserdata(list));
        }
        catch (Exception ex) when (ex is not LuaAbortException)
        {
            return ReturnErr(ref c, MakeError(c.L, "format", ex.Message));
        }
    }

    static int ReadFormatSingle(ref CallContext c, JaqFormat format)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(c.CheckText(0));
        try
        {
            foreach (var v in JaqFormats.Read(format, bytes, slurp: false))
                return ReturnOk(ref c, JaqValueBridge.ToCameo(c.L, v));
            return ReturnOk(ref c, JsonLib.GetNullSentinel(c.L));
        }
        catch (Exception ex) when (ex is not LuaAbortException)
        {
            return ReturnErr(ref c, MakeError(c.L, "format", ex.Message));
        }
    }

    static int WriteFormat(ref CallContext c, JaqFormat format)
    {
        c.CheckAny(0);
        try
        {
            var val = JaqValueBridge.FromCameo(c.L, c[0]);
            var buf = new ArrayBufferWriter<byte>();
            JaqFormats.Write(format, val, buf, new JaqWriteOptions());
            return ReturnOk(ref c, Value.FromText(Encoding.UTF8.GetString(buf.WrittenSpan)));
        }
        catch (Exception ex) when (ex is not LuaAbortException)
        {
            return ReturnErr(ref c, MakeError(c.L, "format", ex.Message));
        }
    }

    static bool GetBoolOpt(Table? tbl, string key, bool fallback)
    {
        if (tbl is null) return fallback;
        var v = tbl.GetStr(key);
        return v.IsNil ? fallback : v.IsTruthy;
    }

    static long GetLongOpt(Table? tbl, string key, long fallback)
    {
        if (tbl is null) return fallback;
        var v = tbl.GetStr(key);
        return v.TryToInteger(out long n) && !v.IsString ? n : fallback;
    }

    static Value MakeError(LuaState L, string kind, string message)
    {
        var t = new Table(0, 2);
        t.SetStr("kind", Value.FromText(kind));
        t.SetStr("message", Value.FromText(message));
        t.Metatable = L.MetaFor("JaqError");
        return Value.FromTable(t);
    }

    static int ReturnOk(ref CallContext c, Value value) =>
        c.L.ResultMeta is not null
            ? c.Return(ResultLib.CreateValue(c.L, true, value))
            : c.Return(value, Value.Nil);

    static int ReturnErr(ref CallContext c, Value err) =>
        c.L.ResultMeta is not null
            ? c.Return(ResultLib.CreateValue(c.L, false, err))
            : c.Return(Value.Nil, err);
}
