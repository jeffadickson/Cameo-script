using Cameo.Runtime.Vm;

namespace Cameo.Runtime.Interop;

/// <summary>
/// Wraps a Cameo/Lua closure or callable value captured by a host method parameter,
/// executing it synchronously on the owning <see cref="LuaState"/> with step-budget accounting.
/// </summary>
public sealed class CameoCallback
{
    public LuaState State { get; }
    public Value Function { get; }

    public CameoCallback(LuaState state, Value function)
    {
        State = state ?? throw new ArgumentNullException(nameof(state));
        Function = function;
    }

    public Value[] Invoke(params ReadOnlySpan<Value> args) => State.Call(Function, args);

    public Value Invoke1(params ReadOnlySpan<Value> args)
    {
        Value[] res = State.Call(Function, args);
        return res.Length > 0 ? res[0] : Value.Nil;
    }

    public T Invoke<T>(params object?[] args)
    {
        Value[] luaArgs = new Value[args.Length];
        for (int i = 0; i < args.Length; i++)
            luaArgs[i] = HostInterop.ToLuaValue(State, args[i], args[i]?.GetType() ?? typeof(object));
        Value[] results = State.Call(Function, luaArgs);
        Value retVal = results.Length > 0 ? results[0] : Value.Nil;
        object? converted = HostInterop.FromLuaValue(State, retVal, typeof(T), null, "callback", 0);
        return converted is null ? default! : (T)converted;
    }

    public void InvokeVoid(params object?[] args)
    {
        Value[] luaArgs = new Value[args.Length];
        for (int i = 0; i < args.Length; i++)
            luaArgs[i] = HostInterop.ToLuaValue(State, args[i], args[i]?.GetType() ?? typeof(object));
        State.Call(Function, luaArgs);
    }
}
