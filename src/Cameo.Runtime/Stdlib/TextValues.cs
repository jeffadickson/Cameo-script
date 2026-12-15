using System.Text;
using Cameo.Runtime.Vm;

namespace Cameo.Runtime.Stdlib;

/// <summary>Immutable byte-backed values share VM strings, but never share a state's metatables.</summary>
internal abstract class TextValue(Table meta, string raw) : IUserdata
{
    internal string Raw { get; } = raw;
    public abstract string TypeName { get; }
    public Table? Metatable { get => meta; set { } }
    internal abstract TextValue Transfer(LuaState target);
}

internal sealed class BinaryValue(LuaState state, string raw) : TextValue(state.BytesMeta, raw)
{
    public override string TypeName => "bytes";
    internal override TextValue Transfer(LuaState target) => new BinaryValue(target, Raw);
}

internal sealed class ValidText(LuaState state, string raw, int runes, int units) : TextValue(state.Utf8Meta, raw)
{
    internal int Runes { get; } = runes;
    internal int Units { get; } = units;
    public override string TypeName => "utf8";
    internal override TextValue Transfer(LuaState target) => new ValidText(target, Raw, Runes, Units);
}

internal sealed class ScalarValue(LuaState state, int scalar) : TextValue(state.RuneMeta, LuaText.Encode(new Rune(scalar).ToString()))
{
    internal int Scalar { get; } = scalar;
    public override string TypeName => "rune";
    internal override TextValue Transfer(LuaState target) => new ScalarValue(target, Scalar);
}

/// <summary>Explicit boundaries between legacy byte strings, validated Unicode and opaque data.</summary>
internal static class TextValues
{
    internal static void Open(LuaState state, Table utf8)
    {
        var bytes = Table.Library(4);
        var rune = Table.Library(3);
        state.Globals.SetStr("bytes", bytes);
        state.LoadedModules.SetStr("bytes", bytes);
        state.Globals.SetStr("rune", rune);
        state.LoadedModules.SetStr("rune", rune);
        Bind<BinaryValue>(state, state.BytesMeta, bytes, "bytes");
        Bind<ValidText>(state, state.Utf8Meta, utf8, "utf8");
        Bind<ScalarValue>(state, state.RuneMeta, rune, "rune");
        state.Register(bytes, "new", static (ref CallContext c) =>
            c.Return(Value.FromUserdata(new BinaryValue(c.L, Raw(ref c)))));
        state.RegisterInstance<BinaryValue>(bytes, "byteLength", static (ref CallContext c) =>
            c.Return(Get<BinaryValue>(ref c, "bytes").Raw.Length));
        state.RegisterInstance<BinaryValue>(bytes, "decode", static (ref CallContext c) =>
            Validate(ref c, Get<BinaryValue>(ref c, "bytes").Raw));

        state.Register(utf8, "new", static (ref CallContext c) => Validate(ref c, Raw(ref c)));
        state.RegisterInstance<ValidText>(utf8, "byteLength", static (ref CallContext c) =>
            c.Return(Get<ValidText>(ref c, "utf8").Raw.Length));
        state.RegisterInstance<ValidText>(utf8, "runeLength", static (ref CallContext c) =>
            c.Return(Get<ValidText>(ref c, "utf8").Runes));
        state.RegisterInstance<ValidText>(utf8, "utf16Length", static (ref CallContext c) =>
            c.Return(Get<ValidText>(ref c, "utf8").Units));

        state.Register(rune, "new", static (ref CallContext c) =>
        {
            long cp = c.CheckInt(0);
            if (cp is < 0 or > 0x10ffff || !Rune.IsValid((int)cp))
                throw c.ArgError(0, "invalid Unicode scalar");
            return c.Return(Value.FromUserdata(new ScalarValue(c.L, (int)cp)));
        });
        state.RegisterInstance<ScalarValue>(rune, "codepoint", static (ref CallContext c) =>
            c.Return(Get<ScalarValue>(ref c, "rune").Scalar));
    }

    private static void Bind<T>(LuaState state, Table meta, Table library, string name) where T : TextValue
    {
        meta.SetStr("__index", library);
        meta.SetStr("__name", name);
        state.RegisterInstance<T>(library, "tostring", RawString<T>);
        state.Register(meta, "__tostring", RawString<T>);
        state.Register(meta, "__eq", static (ref CallContext c) =>
            c.Return(c[0].O is T a && c[1].O is T b && a.Raw == b.Raw));
    }

    private static int RawString<T>(ref CallContext c) where T : TextValue =>
        c.Return(Value.FromString(Get<T>(ref c, "text value").Raw));

    private static T Get<T>(ref CallContext c, string name) where T : TextValue =>
        c[0].O as T ?? throw c.TypeError(0, name);

    private static string Raw(ref CallContext c) =>
        c[0].IsString ? c[0].AsString : throw c.TypeError(0, "string");

    private static int Validate(ref CallContext c, string raw)
    {
        var (runes, units) = Count(ref c, raw);
        return c.Return(Value.FromUserdata(new ValidText(c.L, raw, runes, units)));
    }

    // Strict decoding rejects surrogate encodings, overlong sequences and values above U+10FFFF.
    // Position diagnostics follow Cameo's one-based byte indexing.
    private static (int Runes, int Units) Count(ref CallContext c, string raw)
    {
        int runes = 0, units = 0;
        for (int i = 0; i < raw.Length;)
        {
            int width = Utf8Lib.Decode(raw, i, true, out long scalar);
            if (width == 0) throw c.ArgError(0, $"invalid UTF-8 at byte {i + 1}");
            i += width;
            runes++;
            units += scalar > 0xffff ? 2 : 1;
        }
        return (runes, units);
    }

    internal static int RuneLength(ref CallContext c) => c.Return(Count(ref c, Raw(ref c)).Runes);
    internal static int Utf16Length(ref CallContext c) => c.Return(Count(ref c, Raw(ref c)).Units);
}
