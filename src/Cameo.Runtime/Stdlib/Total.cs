using Cameo.Runtime.Vm;

namespace Cameo.Runtime.Stdlib;

/// <summary>Adds up the items of a list: whole numbers stay whole, and everything else that has a <c>+</c>, such as
/// Decimal or a quantity with a unit, is added with that <c>+</c>, so that sums of money stay exact.</summary>
internal struct Total(LuaState state, string message)
{
    private long _whole;
    private double _float;
    private bool _isFloat;
    private Value _other;

    /// <summary>The sum so far; 0 for a list without items.</summary>
    public readonly Value Value => !_other.IsNil ? _other : _isFloat ? Value.FromFloat(_float) : Value.FromInt(_whole);

    public void Add(Value v, int item)
    {
        if (_other.IsNil && !_isFloat && v.Kind == ValueKind.Integer) _whole = unchecked(_whole + v.I);
        else if (_other.IsNil && v.IsNumber)
        {
            if (!_isFloat) { _float = _whole; _isFloat = true; }
            _float += v.AsDouble;
        }
        else if (v.IsNumber) _other = state.Arith(OpCode.Add, _other, v);
        else if (v.Kind is ValueKind.Userdata or ValueKind.Table)
        {
            // The first one is added to itself to learn whether it has a `+` at all.
            Value sum;
            try { sum = state.Arith(OpCode.Add, _other.IsNil ? v : _other, v); }
            catch (LuaException) when (_other.IsNil) { throw Wrong(v, item); }
            _other = !_other.IsNil ? sum : item == 1 ? v : state.Arith(OpCode.Add, Value, v);
        }
        else throw Wrong(v, item);
    }

    private static string Name(Value v) => LuaState.TypeNameOf(v);
    private readonly LuaException Wrong(Value v, int item) => new(string.Format(message, item, Name(v)));
}
