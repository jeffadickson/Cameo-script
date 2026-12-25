using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using Cameo.Runtime.Stdlib;
using Cameo.Runtime.Vm;

namespace Cameo.Runtime.Interop;

/// <summary>
/// Userdata wrapper for a host .NET object exposed via <see cref="ScriptEngine.Expose"/>.
/// Supports live property reads/writes and bound method dispatch without passing <c>self</c>.
/// </summary>
internal sealed class HostObject : IUserdata
{
    internal readonly object Target;
    internal readonly string HostName;
    internal readonly Dictionary<string, NativeFunction> Methods;
    internal readonly Dictionary<string, Func<LuaState, Value>> Getters;
    internal readonly Dictionary<string, Action<LuaState, Value>> Setters;

    public HostObject(
        object target,
        string hostName,
        Table metatable,
        Dictionary<string, NativeFunction> methods,
        Dictionary<string, Func<LuaState, Value>> getters,
        Dictionary<string, Action<LuaState, Value>> setters)
    {
        Target = target;
        HostName = hostName;
        Metatable = metatable;
        Methods = methods;
        Getters = getters;
        Setters = setters;
    }

    public string TypeName => HostName;
    public Table? Metatable { get; set; }
}

/// <summary>
/// Nominal userdata wrapper for .NET types decorated with <see cref="HostHandleAttribute"/>.
/// Preserves distinct nominal identity across script type checking and runtime calls.
/// </summary>
internal sealed class HostHandleUserdata : IUserdata, IFreezable, IValueTransferable
{
    internal readonly string HandleTypeName;
    internal readonly Type ClrType;
    internal readonly object Handle;
    internal readonly string TextValue;

    public HostHandleUserdata(string handleTypeName, Type clrType, object handle, string textValue, Table metatable)
    {
        HandleTypeName = handleTypeName;
        ClrType = clrType;
        Handle = handle;
        TextValue = textValue;
        Metatable = metatable;
    }

    public string TypeName => HandleTypeName;
    public Table? Metatable { get; set; }
    public bool IsFrozen => true;
    public void Freeze(HashSet<object> visited) { }

    public Value TransferTo(LuaState target, Func<Value, Value> copyChild) =>
        Value.FromUserdata(new HostHandleUserdata(
            HandleTypeName,
            ClrType,
            Handle,
            TextValue,
            HostInterop.GetHostHandleMetatable(target, HandleTypeName)));

    public override string ToString() => TextValue;
}

/// <summary>
/// Typed .NET host interop (inspired by Starlark-cs): marshals C# delegates, objects, records,
/// nominal handles, closures, caller spans, and <c>Result&lt;T, E&gt;</c> into Cameo globals while
/// automatically generating matching static type declarations for the type checker.
/// </summary>
internal static class HostInterop
{
    private static int _recordCounter;

    internal static void ValidateIdentifier(string name, string paramName)
    {
        if (string.IsNullOrEmpty(name))
            throw new ArgumentException("Identifier must be non-empty", paramName);
        if (!(char.IsAsciiLetter(name[0]) || name[0] == '_'))
            throw new ArgumentException($"Invalid script identifier '{name}'", paramName);
        for (int i = 1; i < name.Length; i++)
        {
            char c = name[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_'))
                throw new ArgumentException($"Invalid script identifier '{name}'", paramName);
        }
    }

    internal static string DefaultScriptMemberName(string clrName)
    {
        if (string.IsNullOrEmpty(clrName)) return clrName;
        if (clrName.Length == 1) return clrName.ToLowerInvariant();
        if (char.IsUpper(clrName[0]) && !char.IsUpper(clrName[1]))
            return char.ToLowerInvariant(clrName[0]) + clrName[1..];
        return char.ToLowerInvariant(clrName[0]) + clrName[1..];
    }

    // ------------------------------------------------------------------ Register (delegate)

    internal static (NativeFunction Fn, string Declaration) BindDelegate(
        LuaState state,
        string name,
        Delegate fn,
        bool asFuture,
        Types.IUnitDimensionResolver? unitResolver)
    {
        ValidateIdentifier(name, nameof(name));
        ArgumentNullException.ThrowIfNull(fn);

        MethodInfo method = fn.Method;
        ValidateMethodSignature(state, name, method, asFuture, unitResolver);

        var decl = new StringBuilder();
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        CollectMethodAuxTypes(state, method, decl, visiting, unitResolver);

        NativeFunction native = BuildNative(name, fn.Target, method, asFuture);
        string sig = BuildFunctionTypeSignature(state, method, asFuture);
        decl.Append($"global {name}: {sig}\n");
        return (native, decl.ToString());
    }

    // ------------------------------------------------------------------ Expose (object)

    internal static (HostObject Obj, string Declaration) BindObject(
        LuaState state,
        string name,
        object target,
        Types.IUnitDimensionResolver? unitResolver)
    {
        ValidateIdentifier(name, nameof(name));
        ArgumentNullException.ThrowIfNull(target);

        var (hostObj, fieldsDecl, auxDecl) = BuildExposedHostObjectCore(state, name, target, unitResolver, collectAuxDecls: true);

        int id = Interlocked.Increment(ref _recordCounter);
        string recName = $"__Host_{name}_{id}";
        var sb = new StringBuilder();
        if (auxDecl.Length > 0) sb.Append(auxDecl);
        sb.Append("global record ").Append(recName).Append('\n');
        foreach (string line in fieldsDecl) sb.Append(line).Append('\n');
        sb.Append("end\n");
        sb.Append("global ").Append(name).Append(": ").Append(recName).Append('\n');
        return (hostObj, sb.ToString());
    }

    private static (HostObject Obj, List<string> FieldsDecl, StringBuilder AuxDecl) BuildExposedHostObjectCore(
        LuaState state,
        string hostLabel,
        object target,
        Types.IUnitDimensionResolver? unitResolver,
        bool collectAuxDecls)
    {
        Type type = target.GetType();
        BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
        PropertyInfo[] allProps = type.GetProperties(flags)
            .Where(p => p.GetIndexParameters().Length == 0 && p.DeclaringType != typeof(object))
            .ToArray();
        MethodInfo[] allMethods = type.GetMethods(flags)
            .Where(m => !m.IsSpecialName && m.DeclaringType != typeof(object))
            .ToArray();

        bool optIn = allProps.Any(p => p.IsDefined(typeof(ExposeAttribute), true))
                  || allMethods.Any(m => m.IsDefined(typeof(ExposeAttribute), true));

        var methods = new Dictionary<string, NativeFunction>(StringComparer.Ordinal);
        var getters = new Dictionary<string, Func<LuaState, Value>>(StringComparer.Ordinal);
        var setters = new Dictionary<string, Action<LuaState, Value>>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var fieldsDecl = new List<string>();
        var auxDecl = new StringBuilder();
        var visiting = new HashSet<string>(StringComparer.Ordinal);

        foreach (PropertyInfo prop in allProps)
        {
            if (prop.IsDefined(typeof(HideAttribute), true)) continue;
            ExposeAttribute? attr = prop.GetCustomAttribute<ExposeAttribute>(true);
            if (optIn && attr == null) continue;

            string scriptName = attr?.Name ?? DefaultScriptMemberName(prop.Name);
            ValidateIdentifier(scriptName, prop.Name);
            if (!seen.Add(scriptName))
                throw new ArgumentException($"Duplicate exposed member name '{scriptName}' on {type.Name}; rename with [Expose(\"...\")] or mark [Hide]");
            if (prop.PropertyType.IsPointer || prop.PropertyType.IsByRefLike)
                throw new ArgumentException($"Unsupported property type '{prop.PropertyType.Name}' on {type.Name}.{prop.Name}");

            MethodInfo? getter = prop.GetGetMethod();
            if (getter == null)
                throw new ArgumentException($"Exposed property {type.Name}.{prop.Name} must have a public getter");

            UnitAttribute? propUnit = prop.GetCustomAttribute<UnitAttribute>(true);
            string memberLabel = $"{hostLabel}.{scriptName}";
            if (propUnit != null)
                ValidateUnitAttribute(state, memberLabel, prop.PropertyType, propUnit, unitResolver);

            getters[scriptName] = s =>
            {
                try
                {
                    object? raw = getter.Invoke(target, null);
                    return ToLuaValue(s, raw, prop.PropertyType);
                }
                catch (TargetInvocationException tie)
                {
                    throw WrapHostException(memberLabel, tie.InnerException ?? tie);
                }
                catch (Exception ex) when (ex is not LuaException and not LuaAbortException and not LuaExitException)
                {
                    throw WrapHostException(memberLabel, ex);
                }
            };

            MethodInfo? setter = prop.GetSetMethod();
            if (setter != null)
            {
                setters[scriptName] = (s, val) =>
                {
                    try
                    {
                        object? arg = FromLuaValue(s, val, prop.PropertyType, propUnit, memberLabel, 0);
                        setter.Invoke(target, [arg]);
                    }
                    catch (TargetInvocationException tie)
                    {
                        throw WrapHostException(memberLabel, tie.InnerException ?? tie);
                    }
                    catch (Exception ex) when (ex is not LuaException and not LuaAbortException and not LuaExitException)
                    {
                        throw WrapHostException(memberLabel, ex);
                    }
                };
            }

            if (collectAuxDecls)
                EnsureAuxiliaryTypeDeclared(state, prop.PropertyType, auxDecl, visiting, unitResolver);
            fieldsDecl.Add($"    {scriptName}: {ToTealReturnType(state, prop.PropertyType, propUnit)}");
        }

        foreach (MethodInfo method in allMethods)
        {
            if (method.IsDefined(typeof(HideAttribute), true)) continue;
            ExposeAttribute? attr = method.GetCustomAttribute<ExposeAttribute>(true);
            if (optIn && attr == null) continue;

            string scriptName = attr?.Name ?? DefaultScriptMemberName(method.Name);
            ValidateIdentifier(scriptName, method.Name);
            if (!seen.Add(scriptName))
                throw new ArgumentException($"Duplicate exposed member name '{scriptName}' on {type.Name}; overloads are not supported — rename with [Expose(\"...\")] or mark [Hide]");

            bool asFuture = attr?.AsFuture == true;
            string memberLabel = $"{hostLabel}.{scriptName}";
            ValidateMethodSignature(state, memberLabel, method, asFuture, unitResolver);
            if (collectAuxDecls)
                CollectMethodAuxTypes(state, method, auxDecl, visiting, unitResolver);
            methods[scriptName] = BuildNative(memberLabel, target, method, asFuture);
            fieldsDecl.Add($"    {scriptName}: {BuildFunctionTypeSignature(state, method, asFuture)}");
        }

        Table meta = GetHostObjectMetatable(state);
        var hostObj = new HostObject(target, hostLabel, meta, methods, getters, setters);
        return (hostObj, fieldsDecl, auxDecl);
    }

    private static Table GetHostObjectMetatable(LuaState state)
    {
        const string metaKey = "__host_object_meta";
        Table meta = state.MetaFor(metaKey);
        if (!meta.GetStr("__index").IsNil) return meta;

        meta.SetStr("__index", Value.FromFunction((ref CallContext c) =>
        {
            if (c[0].O is not HostObject h) return c.Return(Value.Nil);
            if (c[1].Kind != ValueKind.String) return c.Return(Value.Nil);
            string key = c[1].ToText();
            if (h.Methods.TryGetValue(key, out NativeFunction? fn))
                return c.Return(Value.FromFunction(fn));
            if (h.Getters.TryGetValue(key, out Func<LuaState, Value>? getter))
                return c.Return(getter(c.L));
            return c.Return(Value.Nil);
        }, "host.__index"));
        meta.SetStr("__newindex", Value.FromFunction((ref CallContext c) =>
        {
            if (c[0].O is not HostObject h)
                throw new LuaException("invalid host object receiver");
            string key = c[1].Kind == ValueKind.String ? c[1].ToText() : c[1].ToString();
            if (h.Setters.TryGetValue(key, out Action<LuaState, Value>? setter))
            {
                setter(c.L, c[2]);
                return 0;
            }
            if (h.Getters.ContainsKey(key) || h.Methods.ContainsKey(key))
                throw new LuaException($"cannot assign to read-only host member '{h.HostName}.{key}'");
            throw new LuaException($"unknown host member '{h.HostName}.{key}'");
        }, "host.__newindex"));
        meta.SetStr("__tostring", Value.FromFunction((ref CallContext c) =>
        {
            if (c[0].O is HostObject h) return c.ReturnText($"{h.HostName}(host)");
            return c.ReturnText("host");
        }, "host.__tostring"));

        return meta;
    }

    internal static Table GetHostHandleMetatable(LuaState state, string handleTypeName)
    {
        string metaKey = "__host_handle:" + handleTypeName;
        Table meta = state.MetaFor(metaKey);
        if (!meta.GetStr("__index").IsNil) return meta;

        meta.SetStr("__name", Value.FromText(handleTypeName));
        meta.SetStr("__index", Value.FromFunction((ref CallContext c) =>
        {
            if (c[0].O is not HostHandleUserdata hu || c[1].Kind != ValueKind.String)
                return c.Return(Value.Nil);
            return c[1].ToText() switch
            {
                "value" or "name" => c.ReturnText(hu.TextValue),
                _ => c.Return(Value.Nil),
            };
        }, $"{handleTypeName}.__index"));
        meta.SetStr("__tostring", Value.FromFunction((ref CallContext c) =>
        {
            if (c[0].O is HostHandleUserdata hu) return c.ReturnText(hu.TextValue);
            return c.ReturnText(handleTypeName);
        }, $"{handleTypeName}.__tostring"));
        meta.SetStr("__eq", Value.FromFunction((ref CallContext c) =>
            c.Return(c[0].O is HostHandleUserdata a && c[1].O is HostHandleUserdata b && a.ClrType == b.ClrType && string.Equals(a.TextValue, b.TextValue, StringComparison.Ordinal)),
            $"{handleTypeName}.__eq"));
        meta.SetStr("__concat", Value.FromFunction((ref CallContext c) =>
        {
            string a = c.L.ToStringMeta(c[0]);
            string b = c.L.ToStringMeta(c[1]);
            return c.Return(Value.FromString(string.Concat(a, b)));
        }, $"{handleTypeName}.__concat"));

        return meta;
    }

    // ------------------------------------------------------------------ DefineValue

    internal static (Value Val, string Declaration) BindValue(LuaState state, string name, object? value)
    {
        ValidateIdentifier(name, nameof(name));
        if (value == null)
            return (Value.Nil, $"global {name}: any\n");
        Type runtimeType = value.GetType();
        var auxDecl = new StringBuilder();
        EnsureAuxiliaryTypeDeclared(state, runtimeType, auxDecl, new HashSet<string>(StringComparer.Ordinal), null);
        Value v = ToLuaValue(state, value, runtimeType);
        string tealType = ToTealValueType(state, value, runtimeType);
        auxDecl.Append($"global {name}: {tealType}\n");
        return (v, auxDecl.ToString());
    }

    // ------------------------------------------------------------------ Method binding

    private static IHostTypeMarshaller? FindMarshaller(LuaState state, Type coreType)
    {
        if (state.HostTypeMarshallers == null) return null;
        foreach (IHostTypeMarshaller m in state.HostTypeMarshallers)
            if (m.CanMarshal(coreType)) return m;
        return null;
    }

    private static bool IsCallerSpanParam(ParameterInfo p) =>
        p.GetCustomAttribute<CallerSpanAttribute>(true) != null
        && (p.ParameterType == typeof(ScriptSourceSpan) || p.ParameterType == typeof(ScriptSourceSpan?));

    private static bool TryGetHostHandleAttribute(Type core, out HostHandleAttribute attr)
    {
        HostHandleAttribute? found = core.GetCustomAttribute<HostHandleAttribute>(true);
        if (found != null)
        {
            attr = found;
            return true;
        }
        attr = null!;
        return false;
    }

    private static bool IsHostRecordType(Type core) =>
        core.IsDefined(typeof(HostRecordAttribute), true);

    private static string GetHostRecordName(Type core)
    {
        HostRecordAttribute? attr = core.GetCustomAttribute<HostRecordAttribute>(true);
        string raw = !string.IsNullOrWhiteSpace(attr?.Name) ? attr.Name : core.Name;
        int tick = raw.IndexOf('`');
        if (tick >= 0) raw = raw[..tick];
        return raw;
    }

    private static bool IsExposedHostObjectType(Type core)
    {
        if (core.IsPrimitive || core.IsEnum || core == typeof(string) || core == typeof(decimal)
            || core == typeof(Value) || core == typeof(FloatArray) || core == typeof(LuaList)
            || core == typeof(LuaDict) || core == typeof(CameoCallback)
            || typeof(Delegate).IsAssignableFrom(core)
            || typeof(IEnumerable).IsAssignableFrom(core)
            || IsHostRecordType(core)
            || TryGetHostHandleAttribute(core, out _)
            || TryGetCameoResultTypes(core, out _, out _))
            return false;

        BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
        return core.GetProperties(flags).Any(p => p.IsDefined(typeof(ExposeAttribute), true))
            || core.GetMethods(flags).Any(m => !m.IsSpecialName && m.IsDefined(typeof(ExposeAttribute), true));
    }

    private static string GetExposedHostObjectTypeName(Type core)
    {
        string raw = core.Name;
        int tick = raw.IndexOf('`');
        if (tick >= 0) raw = raw[..tick];
        return raw;
    }

    private static PropertyInfo[] GetHostRecordProperties(Type recordType) =>
        recordType.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetIndexParameters().Length == 0
                     && p.DeclaringType != typeof(object)
                     && p.GetGetMethod() != null
                     && !p.IsDefined(typeof(HideAttribute), true)
                     && !string.Equals(p.Name, "EqualityContract", StringComparison.Ordinal))
            .ToArray();

    /// <summary>
    /// RailwayForge's <c>Result&lt;T, TError&gt;</c>, the result type of C# hosts that keep errors as values. It is known by
    /// name, so the runtime needs no reference to that library.
    /// </summary>
    private static bool IsRailwayResult(Type t) =>
        t is { IsGenericType: true, IsValueType: true, Name: "Result`2", Namespace: "RailwayForge" };

    private static (bool Ok, object? Payload) ReadResult(object value, Type type)
    {
        bool ok = (bool)type.GetProperty("IsOk")!.GetValue(value)!;
        if (!IsRailwayResult(type)) return (ok, type.GetProperty(ok ? "Value" : "Error")!.GetValue(value));
        // Its Value is the payload of either case. A default one is neither, which only a mistake in the host can cause.
        if (!(bool)type.GetProperty("HasValue")!.GetValue(value)!)
            throw new LuaException("the host returned a Result that was never set to a value or an error");
        return (ok, type.GetProperty("Value")!.GetValue(value));
    }

    private static object CreateResult(Type type, bool ok, object? okValue, object? errValue)
    {
        if (!IsRailwayResult(type)) return Activator.CreateInstance(type, ok, okValue, errValue)!;
        // Its two constructors take the value and the error. The open type tells them apart when both have the same type.
        Type open = type.GetGenericTypeDefinition();
        Type wanted = open.GetGenericArguments()[ok ? 0 : 1];
        int token = open.GetConstructors().Single(c => c.GetParameters() is [{ } p] && p.ParameterType == wanted).MetadataToken;
        return type.GetConstructors().Single(c => c.MetadataToken == token).Invoke([ok ? okValue : errValue]);
    }

    private static bool TryGetCameoResultTypes(Type t, out Type okType, out Type errType)
    {
        if (t.IsGenericType && (t.GetGenericTypeDefinition() == typeof(CameoResult<,>) || IsRailwayResult(t)))
        {
            Type[] args = t.GetGenericArguments();
            okType = args[0];
            errType = args[1];
            return true;
        }
        okType = typeof(object);
        errType = typeof(object);
        return false;
    }

    private static void ValidateUnitAttribute(
        LuaState state,
        string label,
        Type clrType,
        UnitAttribute unitAttr,
        Types.IUnitDimensionResolver? unitResolver)
    {
        Type core = Nullable.GetUnderlyingType(clrType) ?? clrType;
        bool validTarget = core == typeof(string)
            || IsFloatClrType(core)
            || FindMarshaller(state, core) != null
            || (TryGetSequenceElementType(core, out Type? elem) && IsFloatClrType(Nullable.GetUnderlyingType(elem) ?? elem));
        if (!validTarget)
            throw new ArgumentException($"[Unit(\"{unitAttr.Unit}\")] on '{label}' is only supported on floating-point numeric, numeric sequence, string, or quantity types (got '{clrType.Name}')");

        if (unitResolver != null && !unitResolver.TryResolveUnitDimension(unitAttr.Unit, out _, out string? err))
            throw new ArgumentException($"Invalid [Unit(\"{unitAttr.Unit}\")] on '{label}': {err}");
    }

    private static void ValidateMethodSignature(
        LuaState state,
        string label,
        MethodInfo method,
        bool asFuture,
        Types.IUnitDimensionResolver? unitResolver)
    {
        if (method.IsGenericMethodDefinition)
            throw new ArgumentException($"Generic method '{label}' cannot be exposed to scripts");

        foreach (ParameterInfo p in method.GetParameters())
        {
            Type pt = p.ParameterType;
            if (pt.IsByRef || pt.IsPointer || pt.IsByRefLike)
                throw new ArgumentException($"Unsupported parameter type '{pt.Name}' in '{label}' (parameter '{p.Name}')");
            if (IsCallerSpanParam(p))
            {
                if (p.GetCustomAttribute<UnitAttribute>(true) != null)
                    throw new ArgumentException($"[CallerSpan] parameter '{p.Name}' in '{label}' cannot have [Unit]");
                continue;
            }
            ValidateSupportedParamType(state, label, pt);
            UnitAttribute? uattr = p.GetCustomAttribute<UnitAttribute>(true);
            if (uattr != null)
                ValidateUnitAttribute(state, $"{label}({p.Name})", pt, uattr, unitResolver);
        }

        Type ret = method.ReturnType;
        if (ret.IsByRef || ret.IsPointer || ret.IsByRefLike)
            throw new ArgumentException($"Unsupported return type '{ret.Name}' in '{label}'");

        bool returnsTask = typeof(Task).IsAssignableFrom(ret);
        if (asFuture && !returnsTask)
            throw new ArgumentException($"Host function '{label}' has asFuture=true but returns '{ret.Name}' instead of Task or Task<T>");
        if (!asFuture && returnsTask)
            throw new ArgumentException($"Host function '{label}' returns '{ret.Name}'; pass asFuture: true to expose it as a Future");

        UnitAttribute? retUnit = method.ReturnParameter.GetCustomAttribute<UnitAttribute>(true);
        if (retUnit != null)
        {
            Type effectiveRet = asFuture && ret.IsGenericType && ret.GetGenericTypeDefinition() == typeof(Task<>)
                ? ret.GetGenericArguments()[0]
                : ret;
            ValidateUnitAttribute(state, $"{label}:return", effectiveRet, retUnit, unitResolver);
        }
    }

    private static void ValidateSupportedParamType(LuaState state, string label, Type pt)
    {
        Type core = Nullable.GetUnderlyingType(pt) ?? pt;
        if (core == typeof(bool) || core == typeof(string) || core == typeof(Value) ||
            core == typeof(FloatArray) || core == typeof(LuaList) || core == typeof(LuaDict) ||
            core == typeof(CameoCallback) ||
            IsIntegerClrType(core) || IsFloatClrType(core) ||
            IsHostRecordType(core) || TryGetHostHandleAttribute(core, out _) ||
            IsExposedHostObjectType(core) ||
            FindMarshaller(state, core) != null)
            return;
        if (TryGetCameoResultTypes(core, out Type okT, out Type errT))
        {
            if (okT != typeof(void)) ValidateSupportedParamType(state, label, okT);
            ValidateSupportedParamType(state, label, errT);
            return;
        }
        if (typeof(Delegate).IsAssignableFrom(core) && core != typeof(Delegate))
        {
            MethodInfo invoke = core.GetMethod("Invoke")!;
            foreach (ParameterInfo dp in invoke.GetParameters())
            {
                if (dp.ParameterType.IsByRef || dp.ParameterType.IsPointer || dp.ParameterType.IsByRefLike)
                    throw new ArgumentException($"Unsupported callback parameter type '{dp.ParameterType.Name}' in '{label}'");
                ValidateSupportedParamType(state, label, dp.ParameterType);
            }
            if (invoke.ReturnType != typeof(void))
                ValidateSupportedParamType(state, label, invoke.ReturnType);
            return;
        }
        if (TryGetSequenceElementType(core, out Type? elem))
        {
            ValidateSupportedParamType(state, label, elem);
            return;
        }
        if (TryGetStringDictionaryValueType(core, out Type? valType))
        {
            ValidateSupportedParamType(state, label, valType);
            return;
        }
        throw new ArgumentException($"Unsupported host interop parameter type '{pt.Name}' in '{label}'");
    }

    private static NativeFunction BuildNative(string label, object? target, MethodInfo method, bool asFuture)
    {
        ParameterInfo[] parameters = method.GetParameters();
        var isSpan = new bool[parameters.Length];
        var paramUnits = new UnitAttribute?[parameters.Length];
        var scriptToClrIndex = new List<int>(parameters.Length);
        int requiredScriptCount = 0;

        for (int i = 0; i < parameters.Length; i++)
        {
            isSpan[i] = IsCallerSpanParam(parameters[i]);
            paramUnits[i] = parameters[i].GetCustomAttribute<UnitAttribute>(true);
            if (!isSpan[i])
            {
                int scriptIdx = scriptToClrIndex.Count;
                scriptToClrIndex.Add(i);
                if (!parameters[i].HasDefaultValue)
                    requiredScriptCount = scriptIdx + 1;
            }
        }

        int totalScriptCount = scriptToClrIndex.Count;
        Type returnType = method.ReturnType;
        Type? taskResultType = asFuture && returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>)
            ? returnType.GetGenericArguments()[0]
            : null;
        PropertyInfo? taskResultProp = taskResultType != null ? returnType.GetProperty("Result") : null;

        return new NativeFunction(label, (ref CallContext c) =>
        {
            if (c.Count < requiredScriptCount)
                throw new LuaException($"{label}: expected at least {requiredScriptCount} argument(s), got {c.Count}");
            if (c.Count > totalScriptCount)
                throw new LuaException($"{label}: expected at most {totalScriptCount} argument(s), got {c.Count}");

            object?[] args = new object?[parameters.Length];
            int scriptCursor = 0;
            for (int i = 0; i < parameters.Length; i++)
            {
                ParameterInfo p = parameters[i];
                if (isSpan[i])
                {
                    ScriptSourceSpan? loc = c.L.GetCallerLocation(1);
                    args[i] = Nullable.GetUnderlyingType(p.ParameterType) != null
                        ? loc
                        : (loc ?? default);
                    continue;
                }

                int argIdx = scriptCursor++;
                if (argIdx >= c.Count || (c[argIdx].IsNil && p.HasDefaultValue))
                {
                    args[i] = p.DefaultValue;
                }
                else
                {
                    args[i] = FromLuaValue(c.L, c[argIdx], p.ParameterType, paramUnits[i], label, argIdx);
                }
            }

            object? result;
            try
            {
                result = method.Invoke(target, args);
            }
            catch (TargetInvocationException tie)
            {
                throw WrapHostException(label, tie.InnerException ?? tie);
            }
            catch (Exception ex) when (ex is not LuaException and not LuaAbortException and not LuaExitException)
            {
                throw WrapHostException(label, ex);
            }

            if (asFuture)
            {
                if (result is not Task task)
                    throw new LuaException($"{label}: async host function returned null Task");
                LuaFuture fut = WrapHostTask(c.L, task, taskResultType, taskResultProp, label);
                return c.Return(Value.FromUserdata(fut));
            }

            if (returnType == typeof(void))
                return 0;

            try
            {
                return c.Return(ToLuaValue(c.L, result, returnType));
            }
            catch (Exception ex) when (ex is not LuaException and not LuaAbortException and not LuaExitException)
            {
                throw WrapHostException(label, ex);
            }
        });
    }

    private static LuaFuture WrapHostTask(
        LuaState state,
        Task task,
        Type? resultType,
        PropertyInfo? resultProp,
        string label)
    {
        var future = new LuaFuture(state);
        int epoch = state.Scheduler.BeginExternal();
        task.ContinueWith(t => state.Scheduler.PostExternal(() =>
        {
            if (!state.Scheduler.EndExternal(epoch)) return;
            if (t.IsCanceled)
            {
                future.Fail(new FutureError(FutureErrorKind.Cancelled, "cancelled"));
            }
            else if (t.IsFaulted)
            {
                Exception baseEx = t.Exception!.GetBaseException();
                future.Fail(new FutureError(FutureErrorKind.Failed, LuaText.Encode($"{label}: {baseEx.Message}")));
            }
            else if (resultType == null || resultProp == null)
            {
                future.Complete(Value.Nil);
            }
            else
            {
                try
                {
                    object? raw = resultProp.GetValue(t);
                    future.Complete(ToLuaValue(state, raw, resultType));
                }
                catch (Exception ex)
                {
                    future.Fail(new FutureError(FutureErrorKind.Failed, LuaText.Encode($"{label}: {ex.Message}")));
                }
            }
        }), TaskScheduler.Default);
        return future;
    }

    private static LuaException WrapHostException(string label, Exception ex)
    {
        if (ex is LuaException le) return le;
        return new LuaException($"{label}: {ex.Message}");
    }

    // ------------------------------------------------------------------ Auxiliary declarations

    private static void CollectMethodAuxTypes(
        LuaState state,
        MethodInfo method,
        StringBuilder sb,
        HashSet<string> visiting,
        Types.IUnitDimensionResolver? unitResolver)
    {
        foreach (ParameterInfo p in method.GetParameters())
        {
            if (IsCallerSpanParam(p)) continue;
            EnsureAuxiliaryTypeDeclared(state, p.ParameterType, sb, visiting, unitResolver);
        }
        if (method.ReturnType != typeof(void))
            EnsureAuxiliaryTypeDeclared(state, method.ReturnType, sb, visiting, unitResolver);
    }

    private static void EnsureAuxiliaryTypeDeclared(
        LuaState state,
        Type clrType,
        StringBuilder sb,
        HashSet<string> visiting,
        Types.IUnitDimensionResolver? unitResolver)
    {
        Type core = Nullable.GetUnderlyingType(clrType) ?? clrType;
        if (core == typeof(void) || core == typeof(bool) || core == typeof(string) || core == typeof(Value) ||
            core == typeof(FloatArray) || core == typeof(LuaList) || core == typeof(LuaDict) ||
            core == typeof(CameoCallback) || IsIntegerClrType(core) || IsFloatClrType(core))
            return;

        if (core.IsGenericType && core.GetGenericTypeDefinition() == typeof(Task<>))
        {
            EnsureAuxiliaryTypeDeclared(state, core.GetGenericArguments()[0], sb, visiting, unitResolver);
            return;
        }
        if (core == typeof(Task)) return;

        if (TryGetCameoResultTypes(core, out Type okType, out Type errType))
        {
            EnsureAuxiliaryTypeDeclared(state, okType, sb, visiting, unitResolver);
            EnsureAuxiliaryTypeDeclared(state, errType, sb, visiting, unitResolver);
            return;
        }
        if (typeof(Delegate).IsAssignableFrom(core) && core != typeof(Delegate))
        {
            MethodInfo invoke = core.GetMethod("Invoke")!;
            foreach (ParameterInfo dp in invoke.GetParameters())
                EnsureAuxiliaryTypeDeclared(state, dp.ParameterType, sb, visiting, unitResolver);
            if (invoke.ReturnType != typeof(void))
                EnsureAuxiliaryTypeDeclared(state, invoke.ReturnType, sb, visiting, unitResolver);
            return;
        }
        if (TryGetSequenceElementType(core, out Type? elem))
        {
            EnsureAuxiliaryTypeDeclared(state, elem, sb, visiting, unitResolver);
            return;
        }
        if (TryGetGenericDictionaryTypes(core, out Type? k, out Type? v))
        {
            EnsureAuxiliaryTypeDeclared(state, k, sb, visiting, unitResolver);
            EnsureAuxiliaryTypeDeclared(state, v, sb, visiting, unitResolver);
            return;
        }

        state.DeclaredHostTypes ??= new HashSet<string>(StringComparer.Ordinal);

        if (TryGetHostHandleAttribute(core, out HostHandleAttribute hAttr))
        {
            ValidateIdentifier(hAttr.Name, core.Name);
            if (state.DeclaredHostTypes.Contains(hAttr.Name) || !visiting.Add(hAttr.Name)) return;
            sb.Append($"global record {hAttr.Name}\n");
            sb.Append("    userdata\n");
            sb.Append("    value: string\n");
            sb.Append("    name: string\n");
            sb.Append($"    metamethod __tostring: function({hAttr.Name}): string\n");
            sb.Append($"    metamethod __eq: function({hAttr.Name}, {hAttr.Name}): boolean\n");
            sb.Append($"    metamethod __concat: function({hAttr.Name} | string, {hAttr.Name} | string): string\n");
            sb.Append("end\n");
            state.DeclaredHostTypes.Add(hAttr.Name);
            visiting.Remove(hAttr.Name);
            return;
        }

        if (IsHostRecordType(core))
        {
            string recName = GetHostRecordName(core);
            ValidateIdentifier(recName, core.Name);
            if (state.DeclaredHostTypes.Contains(recName) || !visiting.Add(recName)) return;

            PropertyInfo[] props = GetHostRecordProperties(core);
            foreach (PropertyInfo p in props)
                EnsureAuxiliaryTypeDeclared(state, p.PropertyType, sb, visiting, unitResolver);

            sb.Append($"global record {recName}\n");
            foreach (PropertyInfo p in props)
            {
                string fieldName = DefaultScriptMemberName(p.Name);
                UnitAttribute? u = p.GetCustomAttribute<UnitAttribute>(true);
                sb.Append($"    {fieldName}: {ToTealReturnType(state, p.PropertyType, u)}\n");
            }
            sb.Append("end\n");
            state.DeclaredHostTypes.Add(recName);
            visiting.Remove(recName);
            return;
        }

        if (IsExposedHostObjectType(core))
        {
            string recName = GetExposedHostObjectTypeName(core);
            ValidateIdentifier(recName, core.Name);
            if (state.DeclaredHostTypes.Contains(recName) || !visiting.Add(recName)) return;

            BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
            PropertyInfo[] allProps = core.GetProperties(flags)
                .Where(p => p.GetIndexParameters().Length == 0 && p.DeclaringType != typeof(object))
                .ToArray();
            MethodInfo[] allMethods = core.GetMethods(flags)
                .Where(m => !m.IsSpecialName && m.DeclaringType != typeof(object))
                .ToArray();
            bool optIn = allProps.Any(p => p.IsDefined(typeof(ExposeAttribute), true))
                      || allMethods.Any(m => m.IsDefined(typeof(ExposeAttribute), true));

            var fields = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (PropertyInfo prop in allProps)
            {
                if (prop.IsDefined(typeof(HideAttribute), true)) continue;
                ExposeAttribute? attr = prop.GetCustomAttribute<ExposeAttribute>(true);
                if (optIn && attr == null) continue;
                string scriptName = attr?.Name ?? DefaultScriptMemberName(prop.Name);
                ValidateIdentifier(scriptName, prop.Name);
                if (!seen.Add(scriptName)) continue;
                UnitAttribute? u = prop.GetCustomAttribute<UnitAttribute>(true);
                EnsureAuxiliaryTypeDeclared(state, prop.PropertyType, sb, visiting, unitResolver);
                fields.Add($"    {scriptName}: {ToTealReturnType(state, prop.PropertyType, u)}");
            }
            foreach (MethodInfo method in allMethods)
            {
                if (method.IsDefined(typeof(HideAttribute), true)) continue;
                ExposeAttribute? attr = method.GetCustomAttribute<ExposeAttribute>(true);
                if (optIn && attr == null) continue;
                string scriptName = attr?.Name ?? DefaultScriptMemberName(method.Name);
                ValidateIdentifier(scriptName, method.Name);
                if (!seen.Add(scriptName)) continue;
                bool asFuture = attr?.AsFuture == true;
                ValidateMethodSignature(state, $"{recName}.{scriptName}", method, asFuture, unitResolver);
                CollectMethodAuxTypes(state, method, sb, visiting, unitResolver);
                fields.Add($"    {scriptName}: {BuildFunctionTypeSignature(state, method, asFuture)}");
            }

            sb.Append($"global record {recName}\n");
            foreach (string line in fields) sb.Append(line).Append('\n');
            sb.Append("end\n");
            state.DeclaredHostTypes.Add(recName);
            visiting.Remove(recName);
        }
    }

    // ------------------------------------------------------------------ Value marshalling

    internal static object? FromLuaValue(LuaState state, Value v, Type targetType, UnitAttribute? unitAttr, string label, int argIndex)
    {
        Type? nullableInner = Nullable.GetUnderlyingType(targetType);
        if (v.IsNil)
        {
            if (nullableInner != null || !targetType.IsValueType) return null;
            throw new LuaException($"{label}: bad argument #{argIndex + 1} (expected {targetType.Name}, got nil)");
        }

        Type core = nullableInner ?? targetType;

        if (core == typeof(Value)) return v;
        if (core == typeof(bool))
        {
            if (v.Kind != ValueKind.Boolean)
                throw new LuaException($"{label}: bad argument #{argIndex + 1} (expected boolean, got {v.TypeName})");
            return v.I != 0;
        }
        if (core == typeof(string))
        {
            if (v.Kind == ValueKind.String) return v.ToText();
            if (unitAttr != null && state.HostTypeMarshallers != null)
            {
                foreach (IHostTypeMarshaller m in state.HostTypeMarshallers)
                {
                    if (m.TryFormatQuantityOrRange(state, v, unitAttr, out string formatted, out string? err))
                        return formatted;
                    if (err != null)
                        throw new LuaException($"{label}: bad argument #{argIndex + 1} ({err})");
                }
            }
            if (v.O is HostHandleUserdata hu && TryGetHostHandleAttribute(hu.ClrType, out var hh) && hh.AllowString)
                return hu.TextValue;
            throw new LuaException($"{label}: bad argument #{argIndex + 1} (expected string, got {v.TypeName})");
        }
        if (core == typeof(FloatArray))
        {
            if (v.O is FloatArray fa) return fa;
            throw new LuaException($"{label}: bad argument #{argIndex + 1} (expected FloatArray, got {v.TypeName})");
        }
        if (core == typeof(LuaList))
        {
            if (v.O is LuaList ll) return ll;
            throw new LuaException($"{label}: bad argument #{argIndex + 1} (expected List, got {v.TypeName})");
        }
        if (core == typeof(LuaDict))
        {
            if (v.O is LuaDict ld) return ld;
            throw new LuaException($"{label}: bad argument #{argIndex + 1} (expected Dict, got {v.TypeName})");
        }
        if (core == typeof(CameoCallback))
        {
            if (v.Kind != ValueKind.Function && state.GetMetamethod(v, Meta.Call).IsNil)
                throw new LuaException($"{label}: bad argument #{argIndex + 1} (expected function, got {v.TypeName})");
            return new CameoCallback(state, v);
        }
        if (typeof(Delegate).IsAssignableFrom(core) && core != typeof(Delegate))
        {
            if (v.Kind != ValueKind.Function && state.GetMetamethod(v, Meta.Call).IsNil)
                throw new LuaException($"{label}: bad argument #{argIndex + 1} (expected function, got {v.TypeName})");
            return CreateDelegateAdapter(state, v, core, label);
        }
        if (TryGetHostHandleAttribute(core, out HostHandleAttribute handleAttr))
        {
            if (v.O is HostHandleUserdata hu)
            {
                if (hu.ClrType == core) return hu.Handle;
                throw new LuaException($"{label}: bad argument #{argIndex + 1} (expected {handleAttr.Name}, got {hu.HandleTypeName})");
            }
            if (handleAttr.AllowString && v.Kind == ValueKind.String)
                return ConstructHandleFromString(core, v.ToText(), label, argIndex);
            throw new LuaException($"{label}: bad argument #{argIndex + 1} (expected {handleAttr.Name}, got {LuaState.TypeNameOf(v)})");
        }
        if (TryGetCameoResultTypes(core, out Type okType, out Type errType))
        {
            if (!ResultLib.TryUnwrap(v, out bool isOk, out Value payload))
                throw new LuaException($"{label}: bad argument #{argIndex + 1} (expected Result, got {LuaState.TypeNameOf(v)})");
            object? okVal = isOk && okType != typeof(void)
                ? FromLuaValue(state, payload, okType, null, label, argIndex)
                : (okType.IsValueType ? Activator.CreateInstance(okType) : null);
            object? errVal = !isOk
                ? FromLuaValue(state, payload, errType, null, label, argIndex)
                : (errType.IsValueType ? Activator.CreateInstance(errType) : null);
            return CreateResult(core, isOk, okVal, errVal);
        }
        if (IsIntegerClrType(core))
        {
            if (!v.TryToInteger(out long iv))
                throw new LuaException($"{label}: bad argument #{argIndex + 1} (expected integer, got {v.TypeName})");
            return ConvertInteger(iv, core, label, argIndex);
        }
        if (IsFloatClrType(core))
        {
            if (unitAttr != null)
            {
                if (v.O is IHostQuantity hq)
                {
                    if (!hq.TryConvertToUnit(unitAttr.Unit, out double qv, out string? err))
                        throw new LuaException($"{label}: bad argument #{argIndex + 1} ({err})");
                    return ConvertFloat(qv, core);
                }
                if (unitAttr.AllowString && v.Kind == ValueKind.String && state.HostTypeMarshallers != null)
                {
                    string rawText = v.ToText();
                    string? lastErr = null;
                    foreach (IHostTypeMarshaller m in state.HostTypeMarshallers)
                    {
                        if (m.TryParseQuantityString(state, rawText, unitAttr, out double parsed, out string? perr))
                            return ConvertFloat(parsed, core);
                        if (perr != null) lastErr = perr;
                    }
                    if (!unitAttr.AllowNumber || !double.TryParse(rawText, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _))
                        throw new LuaException($"{label}: bad argument #{argIndex + 1} ({lastErr ?? $"invalid quantity string '{rawText}'"})");
                }
                if (!unitAttr.AllowNumber)
                    throw new LuaException($"{label}: bad argument #{argIndex + 1} (expected SharpUnits.Quantity<\"{unitAttr.Unit}\">, got {v.TypeName})");
            }
            if (!v.TryToDouble(out double dv))
                throw new LuaException($"{label}: bad argument #{argIndex + 1} (expected {(unitAttr != null ? $"number or SharpUnits.Quantity<\"{unitAttr.Unit}\">" : "number")}, got {v.TypeName})");
            return ConvertFloat(dv, core);
        }
        if (FindMarshaller(state, core) is { } marshaller)
        {
            return marshaller.FromLuaValue(state, v, core, unitAttr, label, argIndex);
        }
        if (IsHostRecordType(core))
        {
            return ConvertRecordFromLua(state, v, core, label, argIndex);
        }
        if (TryGetSequenceElementType(core, out Type? elemType))
        {
            return ConvertSequenceFromLua(state, v, core, elemType, unitAttr, label, argIndex);
        }
        if (TryGetStringDictionaryValueType(core, out Type? valType))
        {
            return ConvertDictionaryFromLua(state, v, core, valType, label, argIndex);
        }

        throw new LuaException($"{label}: cannot convert argument #{argIndex + 1} to {targetType.Name}");
    }

    private static Delegate CreateDelegateAdapter(LuaState state, Value fn, Type delegateType, string label)
    {
        MethodInfo invoke = delegateType.GetMethod("Invoke")!;
        ParameterInfo[] ps = invoke.GetParameters();
        var paramExprs = new ParameterExpression[ps.Length];
        var paramTypes = new Type[ps.Length];
        var boxed = new Expression[ps.Length];
        for (int i = 0; i < ps.Length; i++)
        {
            paramTypes[i] = ps[i].ParameterType;
            paramExprs[i] = Expression.Parameter(ps[i].ParameterType, ps[i].Name ?? $"p{i}");
            boxed[i] = Expression.Convert(paramExprs[i], typeof(object));
        }

        MethodInfo dispatch = typeof(HostInterop).GetMethod(nameof(InvokeLuaDelegate), BindingFlags.NonPublic | BindingFlags.Static)!;
        Expression argsArray = Expression.NewArrayInit(typeof(object), boxed);
        Expression call = Expression.Call(
            dispatch,
            Expression.Constant(state),
            Expression.Constant(fn),
            Expression.Constant(paramTypes),
            Expression.Constant(invoke.ReturnType),
            Expression.Constant(label),
            argsArray);

        Expression body = invoke.ReturnType == typeof(void)
            ? call
            : Expression.Convert(call, invoke.ReturnType);
        return Expression.Lambda(delegateType, body, paramExprs).Compile();
    }

    private static object? InvokeLuaDelegate(
        LuaState state,
        Value fn,
        Type[] paramTypes,
        Type returnType,
        string label,
        object?[] args)
    {
        Value[] luaArgs = new Value[args.Length];
        for (int i = 0; i < args.Length; i++)
            luaArgs[i] = ToLuaValue(state, args[i], paramTypes[i]);
        Value[] results = state.Call(fn, luaArgs);
        if (returnType == typeof(void)) return null;
        Value retVal = results.Length > 0 ? results[0] : Value.Nil;
        return FromLuaValue(state, retVal, returnType, null, label, 0);
    }

    private static object ConstructHandleFromString(Type core, string text, string label, int argIndex)
    {
        ConstructorInfo? ctor = core.GetConstructor([typeof(string)]);
        if (ctor != null) return ctor.Invoke([text]);
        throw new LuaException($"{label}: handle type '{core.Name}' requires a public (string) constructor for argument #{argIndex + 1}");
    }

    private static object ConvertRecordFromLua(LuaState state, Value v, Type recordType, string label, int argIndex)
    {
        Func<string, (bool Found, Value Val)> lookup;
        if (v.O is Table tbl)
        {
            lookup = key =>
            {
                Value val = tbl.GetStr(key);
                return (!val.IsNil, val);
            };
        }
        else if (v.O is LuaDict ld)
        {
            lookup = key =>
            {
                bool ok = ld.Entries.TryGetValue(Value.FromText(key), out Value val);
                return (ok && !val.IsNil, val);
            };
        }
        else
        {
            throw new LuaException($"{label}: bad argument #{argIndex + 1} (expected {GetHostRecordName(recordType)} record/table, got {LuaState.TypeNameOf(v)})");
        }

        // Prefer best matching parameterized constructor (C# positional records).
        ConstructorInfo[] ctors = recordType.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .OrderByDescending(c => c.GetParameters().Length)
            .ToArray();
        PropertyInfo[] props = GetHostRecordProperties(recordType);

        foreach (ConstructorInfo ctor in ctors)
        {
            ParameterInfo[] cps = ctor.GetParameters();
            if (cps.Length == 0)
            {
                object inst = ctor.Invoke(null);
                foreach (PropertyInfo prop in props)
                {
                    if (!prop.CanWrite) continue;
                    string camel = DefaultScriptMemberName(prop.Name);
                    var (found, val) = lookup(camel);
                    if (!found) (found, val) = lookup(prop.Name);
                    if (found)
                        prop.SetValue(inst, FromLuaValue(state, val, prop.PropertyType, prop.GetCustomAttribute<UnitAttribute>(true), label, argIndex));
                }
                return inst;
            }

            object?[] ctorArgs = new object?[cps.Length];
            bool allMatched = true;
            for (int i = 0; i < cps.Length; i++)
            {
                ParameterInfo cp = cps[i];
                string pname = cp.Name ?? "";
                string camel = DefaultScriptMemberName(pname);
                var (found, val) = lookup(camel);
                if (!found && pname.Length > 0) (found, val) = lookup(pname);
                if (found)
                {
                    PropertyInfo? matchingProp = props.FirstOrDefault(p => string.Equals(p.Name, pname, StringComparison.OrdinalIgnoreCase));
                    UnitAttribute? u = matchingProp?.GetCustomAttribute<UnitAttribute>(true) ?? cp.GetCustomAttribute<UnitAttribute>(true);
                    ctorArgs[i] = FromLuaValue(state, val, cp.ParameterType, u, label, argIndex);
                }
                else if (cp.HasDefaultValue)
                {
                    ctorArgs[i] = cp.DefaultValue;
                }
                else if (Nullable.GetUnderlyingType(cp.ParameterType) != null || !cp.ParameterType.IsValueType)
                {
                    ctorArgs[i] = null;
                }
                else
                {
                    allMatched = false;
                    break;
                }
            }
            if (allMatched)
                return ctor.Invoke(ctorArgs);
        }

        throw new LuaException($"{label}: bad argument #{argIndex + 1} (cannot construct {GetHostRecordName(recordType)} from table)");
    }

    private static object ConvertFloat(double dv, Type core)
    {
        if (core == typeof(double)) return dv;
        if (core == typeof(float)) return (float)dv;
        return (decimal)dv;
    }

    private static object ConvertInteger(long iv, Type core, string label, int argIndex)
    {
        try
        {
            if (core == typeof(long)) return iv;
            if (core == typeof(int)) return checked((int)iv);
            if (core == typeof(short)) return checked((short)iv);
            if (core == typeof(sbyte)) return checked((sbyte)iv);
            if (core == typeof(byte)) return checked((byte)iv);
            if (core == typeof(ushort)) return checked((ushort)iv);
            if (core == typeof(uint)) return checked((uint)iv);
        }
        catch (OverflowException)
        {
            throw new LuaException($"{label}: argument #{argIndex + 1} ({iv}) is out of range for {core.Name}");
        }
        throw new LuaException($"{label}: unsupported integer type {core.Name}");
    }

    private static object ConvertSequenceFromLua(
        LuaState state,
        Value v,
        Type core,
        Type elemType,
        UnitAttribute? unitAttr,
        string label,
        int argIndex)
    {
        var items = new List<object?>();
        if (v.O is LuaList list)
        {
            for (int i = 0; i < list.Items.Count; i++)
            {
                if (state.PollStep()) state.CheckAbortOrStep();
                items.Add(FromLuaValue(state, list.Items[i], elemType, unitAttr, label, argIndex));
            }
        }
        else if (v.O is Table tbl)
        {
            int len = tbl.Length;
            for (int i = 1; i <= len; i++)
            {
                if (state.PollStep()) state.CheckAbortOrStep();
                items.Add(FromLuaValue(state, tbl.GetInt(i), elemType, unitAttr, label, argIndex));
            }
        }
        else if (v.O is FloatArray fa && (elemType == typeof(double) || elemType == typeof(float)) && (unitAttr == null || unitAttr.AllowNumber))
        {
            for (int i = 0; i < fa.Data.Length; i++)
            {
                if (state.PollStep()) state.CheckAbortOrStep();
                items.Add(elemType == typeof(double) ? fa.Data[i] : (float)fa.Data[i]);
            }
        }
        else
        {
            throw new LuaException($"{label}: bad argument #{argIndex + 1} (expected List or sequence table, got {v.TypeName})");
        }

        if (core.IsArray)
        {
            Array arr = Array.CreateInstance(elemType, items.Count);
            for (int i = 0; i < items.Count; i++) arr.SetValue(items[i], i);
            return arr;
        }

        IList typedList = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(elemType), items.Count)!;
        foreach (object? item in items) typedList.Add(item);
        return typedList;
    }

    private static object ConvertDictionaryFromLua(LuaState state, Value v, Type core, Type valType, string label, int argIndex)
    {
        IDictionary dict = (IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(string), valType))!;
        if (v.O is LuaDict luaDict)
        {
            foreach (KeyValuePair<Value, Value> kv in luaDict.Entries)
            {
                if (state.PollStep()) state.CheckAbortOrStep();
                if (kv.Key.Kind != ValueKind.String)
                    throw new LuaException($"{label}: bad argument #{argIndex + 1} (dictionary key must be string, got {kv.Key.TypeName})");
                dict[kv.Key.ToText()] = FromLuaValue(state, kv.Value, valType, null, label, argIndex);
            }
        }
        else if (v.O is Table tbl)
        {
            Value key = Value.Nil;
            while (tbl.Next(key, out Value nextKey, out Value nextVal))
            {
                if (state.PollStep()) state.CheckAbortOrStep();
                if (nextKey.Kind != ValueKind.String)
                    throw new LuaException($"{label}: bad argument #{argIndex + 1} (table key must be string, got {nextKey.TypeName})");
                dict[nextKey.ToText()] = FromLuaValue(state, nextVal, valType, null, label, argIndex);
                key = nextKey;
            }
        }
        else
        {
            throw new LuaException($"{label}: bad argument #{argIndex + 1} (expected Dict or table, got {v.TypeName})");
        }
        return dict;
    }

    internal static Value ToLuaValue(LuaState state, object? value, Type declaredType)
    {
        if (value == null) return Value.Nil;
        if (value is Value v) return v;
        if (value is bool b) return Value.FromBool(b);
        if (value is string s) return Value.FromText(s);
        if (value is FloatArray fa) return Value.FromUserdata(fa);
        if (value is LuaList ll) return Value.FromUserdata(ll);
        if (value is LuaDict ld) return Value.FromUserdata(ld);
        if (value is CameoCallback cb) return cb.Function;
        if (value is IUserdata ud) return Value.FromUserdata(ud);

        switch (value)
        {
            case sbyte x: return Value.FromInt(x);
            case byte x: return Value.FromInt(x);
            case short x: return Value.FromInt(x);
            case ushort x: return Value.FromInt(x);
            case int x: return Value.FromInt(x);
            case uint x: return Value.FromInt(x);
            case long x: return Value.FromInt(x);
            case float x: return Value.FromFloat(x);
            case double x: return Value.FromFloat(x);
            case decimal x: return Value.FromFloat((double)x);
        }

        Type actualType = value.GetType();
        if (TryGetHostHandleAttribute(actualType, out HostHandleAttribute handleAttr))
        {
            string text = value is IHostHandle hh ? hh.HandleValue : (value.ToString() ?? "");
            return Value.FromUserdata(new HostHandleUserdata(
                handleAttr.Name,
                actualType,
                value,
                text,
                GetHostHandleMetatable(state, handleAttr.Name)));
        }
        if (TryGetCameoResultTypes(actualType, out Type okType, out Type errType))
        {
            (bool isOk, object? rawPayload) = ReadResult(value, actualType);
            Type payloadClrType = isOk ? okType : errType;
            Value luaPayload = ToLuaValue(state, rawPayload, payloadClrType);
            return ResultLib.CreateValue(state, isOk, luaPayload);
        }
        if (FindMarshaller(state, actualType) is { } marshaller)
        {
            return marshaller.ToLuaValue(state, value, declaredType);
        }
        if (IsHostRecordType(actualType))
        {
            var tbl = new Table();
            foreach (PropertyInfo prop in GetHostRecordProperties(actualType))
            {
                object? propVal = prop.GetValue(value);
                tbl.SetStr(DefaultScriptMemberName(prop.Name), ToLuaValue(state, propVal, prop.PropertyType));
            }
            CollectionsLib.FreezeValue(Value.FromTable(tbl), new HashSet<object>(ReferenceEqualityComparer.Instance));
            return Value.FromTable(tbl);
        }
        if (IsExposedHostObjectType(actualType))
        {
            var (hostObj, _, _) = BuildExposedHostObjectCore(
                state,
                GetExposedHostObjectTypeName(actualType),
                value,
                null,
                collectAuxDecls: false);
            return Value.FromUserdata(hostObj);
        }

        if (value is IDictionary nonGenDict)
        {
            var dict = new LuaDict(state);
            foreach (DictionaryEntry de in nonGenDict)
            {
                if (state.PollStep()) state.CheckAbortOrStep();
                Value k = LuaDict.NormalizeKey(ToLuaValue(state, de.Key, de.Key?.GetType() ?? typeof(object)));
                Value val = ToLuaValue(state, de.Value, de.Value?.GetType() ?? typeof(object));
                dict.Entries[k] = val;
            }
            return Value.FromUserdata(dict);
        }

        if (TryGetGenericDictionaryTypes(actualType, out Type? kType, out Type? vType))
        {
            var dict = new LuaDict(state);
            foreach (object? entry in (IEnumerable)value)
            {
                if (state.PollStep()) state.CheckAbortOrStep();
                PropertyInfo kp = entry!.GetType().GetProperty("Key")!;
                PropertyInfo vp = entry.GetType().GetProperty("Value")!;
                Value k = LuaDict.NormalizeKey(ToLuaValue(state, kp.GetValue(entry), kType));
                Value val = ToLuaValue(state, vp.GetValue(entry), vType);
                dict.Entries[k] = val;
            }
            return Value.FromUserdata(dict);
        }

        if (value is IEnumerable seq)
        {
            var list = new LuaList(state);
            foreach (object? elem in seq)
            {
                if (state.PollStep()) state.CheckAbortOrStep();
                list.Items.Add(ToLuaValue(state, elem, elem?.GetType() ?? typeof(object)));
            }
            return Value.FromUserdata(list);
        }

        throw new LuaException($"cannot convert host value of type '{declaredType.Name}' to script value");
    }

    // ------------------------------------------------------------------ Static Teal/Cameo type declarations

    internal static string EscapeTealString(string s) =>
        s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    private static readonly HashSet<string> s_reservedParamNames = new(StringComparer.Ordinal)
    {
        "and", "break", "do", "else", "elseif", "end", "false", "for", "function", "goto",
        "if", "in", "local", "nil", "not", "or", "repeat", "return", "then", "true", "until", "while", "self",
    };

    private static bool IsValidTealParamName(string name)
    {
        if (name.Length == 0 || s_reservedParamNames.Contains(name)) return false;
        if (!(char.IsAsciiLetter(name[0]) || name[0] == '_')) return false;
        for (int i = 1; i < name.Length; i++)
            if (!(char.IsAsciiLetterOrDigit(name[i]) || name[i] == '_')) return false;
        return true;
    }

    private static string BuildFunctionTypeSignature(LuaState state, MethodInfo method, bool asFuture)
    {
        ParameterInfo[] ps = method.GetParameters();
        var parts = new List<string>(ps.Length);
        for (int i = 0; i < ps.Length; i++)
        {
            if (IsCallerSpanParam(ps[i])) continue;
            UnitAttribute? uattr = ps[i].GetCustomAttribute<UnitAttribute>(true);
            string t = ToTealParamType(state, ps[i].ParameterType, uattr);
            string? pname = ps[i].Name;
            bool validName = !string.IsNullOrEmpty(pname) && IsValidTealParamName(pname);
            parts.Add(validName
                ? (ps[i].HasDefaultValue ? $"{pname}?: {t}" : $"{pname}: {t}")
                : (ps[i].HasDefaultValue ? $"? {t}" : t));
        }
        string args = string.Join(", ", parts);
        UnitAttribute? retUnit = method.ReturnParameter.GetCustomAttribute<UnitAttribute>(true);

        if (asFuture)
        {
            Type ret = method.ReturnType;
            if (ret.IsGenericType && ret.GetGenericTypeDefinition() == typeof(Task<>))
            {
                string inner = ToTealReturnType(state, ret.GetGenericArguments()[0], retUnit);
                return $"function({args}): Future<{inner}>";
            }
            return $"function({args}): Future<any>";
        }

        if (method.ReturnType == typeof(void))
            return $"function({args})";
        return $"function({args}): {ToTealReturnType(state, method.ReturnType, retUnit)}";
    }

    private static string FormatFloatWithUnit(UnitAttribute unitAttr)
    {
        string qty = $"SharpUnits.Quantity<\"{EscapeTealString(unitAttr.Unit)}\">";
        if (unitAttr.AllowString && unitAttr.AllowNumber)
            return $"number | string | {qty}";
        if (unitAttr.AllowString)
            return $"string | {qty}";
        return unitAttr.AllowNumber ? $"number | {qty}" : qty;
    }

    private static string FormatStringWithUnit(UnitAttribute unitAttr)
    {
        string escaped = EscapeTealString(unitAttr.Unit);
        string qty = $"SharpUnits.Quantity<\"{escaped}\">";
        if (unitAttr.AllowRange)
            return $"string | {qty} | SharpUnits.QuantityRange<\"{escaped}\">";
        return $"string | {qty}";
    }

    private static string ToTealParamType(LuaState state, Type pt, UnitAttribute? unitAttr)
    {
        Type? nullableInner = Nullable.GetUnderlyingType(pt);
        Type core = nullableInner ?? pt;
        string baseType = ToTealParamCoreType(state, core, unitAttr);
        return nullableInner != null ? $"{baseType} | nil" : baseType;
    }

    private static string ToTealParamCoreType(LuaState state, Type core, UnitAttribute? unitAttr)
    {
        if (core == typeof(bool)) return "boolean";
        if (IsIntegerClrType(core)) return "integer";
        if (IsFloatClrType(core))
            return unitAttr != null ? FormatFloatWithUnit(unitAttr) : "number";
        if (core == typeof(string))
            return unitAttr != null ? FormatStringWithUnit(unitAttr) : "string";
        if (core == typeof(FloatArray)) return "FloatArray";
        if (core == typeof(LuaList)) return "List<any>";
        if (core == typeof(LuaDict)) return "Dict<any, any>";
        if (core == typeof(Value)) return "any";
        if (core == typeof(CameoCallback)) return "function(...: any): any";
        if (typeof(Delegate).IsAssignableFrom(core) && core != typeof(Delegate))
        {
            MethodInfo invoke = core.GetMethod("Invoke")!;
            ParameterInfo[] dps = invoke.GetParameters();
            var dpStrings = new string[dps.Length];
            for (int i = 0; i < dps.Length; i++)
            {
                UnitAttribute? du = dps[i].GetCustomAttribute<UnitAttribute>(true);
                dpStrings[i] = ToTealReturnType(state, dps[i].ParameterType, du);
            }
            string dargs = string.Join(", ", dpStrings);
            if (invoke.ReturnType == typeof(void))
                return $"function({dargs})";
            UnitAttribute? ru = invoke.ReturnParameter.GetCustomAttribute<UnitAttribute>(true);
            return $"function({dargs}): {ToTealParamType(state, invoke.ReturnType, ru)}";
        }
        if (TryGetHostHandleAttribute(core, out HostHandleAttribute handleAttr))
            return handleAttr.AllowString ? $"string | {handleAttr.Name}" : handleAttr.Name;
        if (IsHostRecordType(core))
            return GetHostRecordName(core);
        if (IsExposedHostObjectType(core))
            return GetExposedHostObjectTypeName(core);
        if (TryGetCameoResultTypes(core, out Type okType, out Type errType))
            return $"Result<{CoreToTealType(state, okType, null)}, {CoreToTealType(state, errType, null)}>";
        if (FindMarshaller(state, core) is { } marshaller)
            return marshaller.GetTealType(core, unitAttr);
        if (TryGetSequenceElementType(core, out Type? elem))
        {
            Type elemCore = Nullable.GetUnderlyingType(elem) ?? elem;
            string e = unitAttr != null && IsFloatClrType(elemCore)
                ? FormatFloatWithUnit(unitAttr)
                : ToTealReturnType(state, elem, null);
            return $"List<{e}> | {{{e}}}";
        }
        if (TryGetStringDictionaryValueType(core, out Type? val))
        {
            string v = ToTealReturnType(state, val, null);
            return $"Dict<string, {v}> | {{string: {v}}}";
        }
        return "any";
    }

    private static string ToTealReturnType(LuaState state, Type rt, UnitAttribute? unitAttr)
    {
        Type? nullableInner = Nullable.GetUnderlyingType(rt);
        Type core = nullableInner ?? rt;
        string baseType = CoreToTealType(state, core, unitAttr);
        return nullableInner != null ? $"{baseType} | nil" : baseType;
    }

    private static string ToTealValueType(LuaState state, object value, Type runtimeType)
    {
        if (value is FloatArray) return "FloatArray";
        if (value is LuaList) return "List<any>";
        if (value is LuaDict) return "Dict<any, any>";
        if (FindMarshaller(state, runtimeType) is { } marshaller)
            return marshaller.GetTealValueType(value, runtimeType);
        return CoreToTealType(state, runtimeType, null);
    }

    private static string CoreToTealType(LuaState state, Type core, UnitAttribute? unitAttr)
    {
        if (core == typeof(bool)) return "boolean";
        if (IsIntegerClrType(core)) return "integer";
        if (IsFloatClrType(core)) return "number";
        if (core == typeof(string)) return "string";
        if (core == typeof(FloatArray)) return "FloatArray";
        if (core == typeof(LuaList)) return "List<any>";
        if (core == typeof(LuaDict)) return "Dict<any, any>";
        if (core == typeof(Value)) return "any";
        if (TryGetHostHandleAttribute(core, out HostHandleAttribute handleAttr)) return handleAttr.Name;
        if (IsHostRecordType(core)) return GetHostRecordName(core);
        if (IsExposedHostObjectType(core)) return GetExposedHostObjectTypeName(core);
        if (TryGetCameoResultTypes(core, out Type okType, out Type errType))
            return $"Result<{CoreToTealType(state, okType, null)}, {CoreToTealType(state, errType, null)}>";
        if (FindMarshaller(state, core) is { } marshaller)
            return marshaller.GetTealType(core, unitAttr);
        if (TryGetGenericDictionaryTypes(core, out Type? k, out Type? v))
            return $"Dict<{CoreToTealType(state, k, null)}, {CoreToTealType(state, v, null)}>";
        if (typeof(IDictionary).IsAssignableFrom(core))
            return "Dict<any, any>";
        if (TryGetSequenceElementType(core, out Type? elem))
            return $"List<{CoreToTealType(state, elem, null)}>";
        return "any";
    }

    private static bool IsIntegerClrType(Type t) =>
        t == typeof(sbyte) || t == typeof(byte) || t == typeof(short) || t == typeof(ushort) ||
        t == typeof(int) || t == typeof(uint) || t == typeof(long);

    private static bool IsFloatClrType(Type t) =>
        t == typeof(float) || t == typeof(double) || t == typeof(decimal);

    private static bool TryGetSequenceElementType(Type t, out Type elemType)
    {
        if (t == typeof(string) || t == typeof(FloatArray) || typeof(IDictionary).IsAssignableFrom(t))
        {
            elemType = typeof(object);
            return false;
        }
        if (t.IsArray && t.GetArrayRank() == 1)
        {
            elemType = t.GetElementType()!;
            return true;
        }
        if (t.IsGenericType)
        {
            Type def = t.GetGenericTypeDefinition();
            if (def == typeof(IEnumerable<>) || def == typeof(IReadOnlyList<>) || def == typeof(IReadOnlyCollection<>) ||
                def == typeof(IList<>) || def == typeof(ICollection<>) || def == typeof(List<>))
            {
                elemType = t.GetGenericArguments()[0];
                return true;
            }
        }
        foreach (Type iface in t.GetInterfaces())
        {
            if (iface.IsGenericType && iface.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            {
                if (TryGetGenericDictionaryTypes(t, out _, out _))
                {
                    elemType = typeof(object);
                    return false;
                }
                elemType = iface.GetGenericArguments()[0];
                return true;
            }
        }
        elemType = typeof(object);
        return false;
    }

    private static bool TryGetStringDictionaryValueType(Type t, out Type valType)
    {
        if (TryGetGenericDictionaryTypes(t, out Type? k, out Type? v) && k == typeof(string))
        {
            valType = v;
            return true;
        }
        valType = typeof(object);
        return false;
    }

    private static bool TryGetGenericDictionaryTypes(Type t, out Type keyType, out Type valType)
    {
        if (t.IsGenericType)
        {
            Type def = t.GetGenericTypeDefinition();
            if (def == typeof(IDictionary<,>) || def == typeof(IReadOnlyDictionary<,>) || def == typeof(Dictionary<,>))
            {
                Type[] args = t.GetGenericArguments();
                keyType = args[0];
                valType = args[1];
                return true;
            }
        }
        foreach (Type iface in t.GetInterfaces())
        {
            if (iface.IsGenericType)
            {
                Type def = iface.GetGenericTypeDefinition();
                if (def == typeof(IDictionary<,>) || def == typeof(IReadOnlyDictionary<,>))
                {
                    Type[] args = iface.GetGenericArguments();
                    keyType = args[0];
                    valType = args[1];
                    return true;
                }
            }
        }
        keyType = typeof(object);
        valType = typeof(object);
        return false;
    }
}
