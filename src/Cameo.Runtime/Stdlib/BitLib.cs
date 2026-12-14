using System.Globalization;
using System.Numerics;
using Cameo.Runtime.Vm;

namespace Cameo.Runtime.Stdlib;

/// <summary>
/// Immutable, deterministic, arbitrary-width hardware bitvector (<c>Bv&lt;N&gt;</c> / <c>SInt&lt;N&gt;</c>).
/// Implements <see cref="IUserdata"/> and <see cref="IFreezable"/> (always frozen) for hermetic execution
/// and formal/embedded/cosim interoperability (CAMEO-HL-002 / CAMEO-HL-003).
/// </summary>
public sealed class BitVecValue : IUserdata, IFreezable
{
    public int Width { get; }
    public bool Signed { get; }
    /// <summary>Canonical unsigned bit pattern masked to <c>[0, 2^Width - 1]</c>.</summary>
    public BigInteger RawBits { get; }

    public string TypeName => Signed ? $"SInt<{Width}>" : $"Bv<{Width}>";
    public Table? Metatable { get; set; }
    public bool IsFrozen => true;
    public void Freeze(HashSet<object> visited) { }

    public BitVecValue(int width, bool signed, BigInteger value, Table? mt = null)
    {
        if (width < 1 || width > 65536)
            throw new LuaException($"bitvector width must be in 1..65536, got {width}");
        Width = width;
        Signed = signed;
        RawBits = Mask(value, width);
        Metatable = mt;
    }

    public static BigInteger Mask(BigInteger v, int width)
    {
        BigInteger mask = (BigInteger.One << width) - BigInteger.One;
        return v & mask;
    }

    /// <summary>Signed two's-complement numeric value.</summary>
    public BigInteger SignedValue
    {
        get
        {
            if (!Signed) return RawBits;
            BigInteger signBit = BigInteger.One << (Width - 1);
            return (RawBits & signBit) != 0 ? RawBits - (BigInteger.One << Width) : RawBits;
        }
    }

    public long ToInt64()
    {
        BigInteger v = Signed ? SignedValue : RawBits;
        if (v < long.MinValue || v > long.MaxValue)
            throw new LuaException($"{TypeName} value {v} does not fit in a 64-bit signed integer");
        return (long)v;
    }

    public int PopCount()
    {
        int count = 0;
        BigInteger v = RawBits;
        while (!v.IsZero)
        {
            count += BitOperations.PopCount((ulong)(v & ulong.MaxValue));
            v >>= 64;
        }
        return count;
    }

    public string ToHexString()
    {
        int hexDigits = (Width + 3) / 4;
        string raw = RawBits.ToString("x", CultureInfo.InvariantCulture);
        if (raw.Length > hexDigits) raw = raw[^hexDigits..];
        if (raw.Length < hexDigits) raw = raw.PadLeft(hexDigits, '0');
        return $"0x{raw}";
    }

    public override string ToString()
    {
        string prefix = Signed ? $"{Width}'sh" : $"{Width}'h";
        string hex = ToHexString()[2..];
        return prefix + hex;
    }

    public override bool Equals(object? obj) =>
        obj is BitVecValue other && Width == other.Width && Signed == other.Signed && RawBits == other.RawBits;

    public override int GetHashCode() => HashCode.Combine(Width, Signed, RawBits);
}

/// <summary>
/// Standard hardware bit-manipulation intrinsics (<c>bit.*</c>) and arbitrary-width bitvector
/// constructors (<c>bit.bv</c>, <c>bit.sint</c>) available in all profiles including <c>--hermetic</c>
/// (CAMEO-HL-002 / CAMEO-HL-003).
/// </summary>
public static class BitLib
{
    public const int MaxWidth = 65536;
    private const int MaxBigIntStringLength = 65536;

    public static void Open(LuaState L)
    {
        Table mt = CreateMetatable(L);
        var tbl = Table.Library(15);

        L.Register(tbl, "bv", (ref CallContext c) =>
        {
            int w = RequireWidth(ref c, 0, "bit.bv");
            BigInteger v = RequireBigInt(ref c, 1, "bit.bv");
            return c.Return(Value.FromUserdata(new BitVecValue(w, false, v, mt)));
        });
        L.Register(tbl, "sint", (ref CallContext c) =>
        {
            int w = RequireWidth(ref c, 0, "bit.sint");
            BigInteger v = RequireBigInt(ref c, 1, "bit.sint");
            return c.Return(Value.FromUserdata(new BitVecValue(w, true, v, mt)));
        });
        L.Register(tbl, "bits", (ref CallContext c) =>
        {
            if (c.Count < 3) throw new LuaException("bit.bits(x, hi, lo) requires 3 arguments");
            long hiLong = c.CheckInt(1);
            long loLong = c.CheckInt(2);
            if (loLong < 0 || hiLong < loLong) throw new LuaException($"bit.bits: invalid slice [{hiLong}:{loLong}] (require hi >= lo >= 0)");
            if (c[0].O is BitVecValue bv)
            {
                if (hiLong >= bv.Width) throw new LuaException($"bit.bits: slice [{hiLong}:{loLong}] out of bounds for {bv.TypeName}");
                int hi = (int)hiLong, lo = (int)loLong;
                int sliceW = hi - lo + 1;
                BigInteger sliced = BitVecValue.Mask(bv.RawBits >> lo, sliceW);
                return c.Return(Value.FromUserdata(new BitVecValue(sliceW, false, sliced, mt)));
            }
            long iv = c.CheckInt(0);
            if (hiLong >= 64) throw new LuaException($"bit.bits: slice [{hiLong}:{loLong}] out of bounds for 64-bit integer");
            int hi64 = (int)hiLong, lo64 = (int)loLong;
            int sliceW64 = hi64 - lo64 + 1;
            ulong u = (ulong)iv >> lo64;
            ulong mask = sliceW64 >= 64 ? ulong.MaxValue : ((1UL << sliceW64) - 1UL);
            return c.Return((long)(u & mask));
        });
        L.Register(tbl, "concat", (ref CallContext c) =>
        {
            if (c.Count == 0) throw new LuaException("bit.concat requires at least 1 argument");
            long totalW = 0;
            for (int i = 0; i < c.Count; i++)
            {
                if (c[i].O is not BitVecValue bv)
                    throw new LuaException($"bit.concat: argument #{i + 1} must be a bitvector (Bv<N> or SInt<N>)");
                totalW += bv.Width;
                if (totalW > MaxWidth)
                    throw new LuaException($"bit.concat: resulting width {totalW} exceeds maximum {MaxWidth}");
            }
            BigInteger acc = BigInteger.Zero;
            for (int i = 0; i < c.Count; i++)
            {
                var bv = (BitVecValue)c[i].O!;
                acc = (acc << bv.Width) | bv.RawBits;
            }
            return c.Return(Value.FromUserdata(new BitVecValue((int)totalW, false, acc, mt)));
        });
        L.Register(tbl, "rep", (ref CallContext c) =>
        {
            if (c.Count < 2) throw new LuaException("bit.rep(count, x) requires 2 arguments");
            long countLong = c.CheckInt(0);
            if (countLong < 1) throw new LuaException($"bit.rep: count must be >= 1, got {countLong}");
            if (c[1].O is not BitVecValue bv)
                throw new LuaException("bit.rep: second argument must be a bitvector (Bv<N> or SInt<N>)");
            if (countLong > MaxWidth / bv.Width)
                throw new LuaException($"bit.rep: resulting width exceeds maximum {MaxWidth}");
            int count = (int)countLong;
            BigInteger acc = BigInteger.Zero;
            for (int i = 0; i < count; i++) acc = (acc << bv.Width) | bv.RawBits;
            return c.Return(Value.FromUserdata(new BitVecValue(bv.Width * count, false, acc, mt)));
        });
        L.Register(tbl, "zext", (ref CallContext c) =>
        {
            if (c.Count < 2) throw new LuaException("bit.zext(x, width) requires 2 arguments");
            int targetW = RequireWidth(ref c, 1, "bit.zext");
            if (c[0].O is BitVecValue bv)
            {
                if (targetW < bv.Width) throw new LuaException($"bit.zext: target width {targetW} < source width {bv.Width}");
                return c.Return(Value.FromUserdata(new BitVecValue(targetW, false, bv.RawBits, mt)));
            }
            long iv = c.CheckInt(0);
            return c.Return(Value.FromUserdata(new BitVecValue(targetW, false, new BigInteger((ulong)iv), mt)));
        });
        L.Register(tbl, "sext", (ref CallContext c) =>
        {
            if (c.Count < 2) throw new LuaException("bit.sext(x, width) requires 2 arguments");
            int targetW = RequireWidth(ref c, 1, "bit.sext");
            if (c[0].O is BitVecValue bv)
            {
                if (targetW < bv.Width) throw new LuaException($"bit.sext: target width {targetW} < source width {bv.Width}");
                BigInteger signBit = BigInteger.One << (bv.Width - 1);
                BigInteger ext = (bv.RawBits & signBit) != 0 ? bv.RawBits - (BigInteger.One << bv.Width) : bv.RawBits;
                return c.Return(Value.FromUserdata(new BitVecValue(targetW, true, ext, mt)));
            }
            long iv = c.CheckInt(0);
            return c.Return(Value.FromUserdata(new BitVecValue(targetW, true, new BigInteger(iv), mt)));
        });
        L.Register(tbl, "popcnt", (ref CallContext c) =>
        {
            if (c.Count < 1) throw new LuaException("bit.popcnt(x) requires 1 argument");
            if (c[0].O is BitVecValue bv) return c.Return(bv.PopCount());
            long iv = c.CheckInt(0);
            return c.Return(BitOperations.PopCount((ulong)iv));
        });
        L.Register(tbl, "ashr", (ref CallContext c) =>
        {
            if (c.Count < 2) throw new LuaException("bit.ashr(x, shift) requires 2 arguments");
            long shift = c.CheckInt(1);
            if (c[0].O is BitVecValue bv)
            {
                BigInteger res = ShiftRightArithBv(bv, shift);
                return c.Return(Value.FromUserdata(new BitVecValue(bv.Width, bv.Signed, res, mt)));
            }
            long iv = c.CheckInt(0);
            return c.Return(LuaState.ShiftRightArith(iv, shift));
        });
        L.Register(tbl, "clz", static (ref CallContext c) =>
        {
            if (c.Count < 1) throw new LuaException("bit.clz(x) requires 1 argument");
            if (c[0].O is BitVecValue bv)
            {
                if (bv.RawBits.IsZero) return c.Return(bv.Width);
                return c.Return(bv.Width - (int)bv.RawBits.GetBitLength());
            }
            return c.Return(BitOperations.LeadingZeroCount(unchecked((ulong)c.CheckInt(0))));
        });
        L.Register(tbl, "ctz", static (ref CallContext c) =>
        {
            if (c.Count < 1) throw new LuaException("bit.ctz(x) requires 1 argument");
            if (c[0].O is BitVecValue bv)
            {
                if (bv.RawBits.IsZero) return c.Return(bv.Width);
                int count = 0;
                BigInteger v = bv.RawBits;
                while ((v & BigInteger.One).IsZero && count < bv.Width) { v >>= 1; count++; }
                return c.Return(count);
            }
            return c.Return(BitOperations.TrailingZeroCount(unchecked((ulong)c.CheckInt(0))));
        });
        L.Register(tbl, "rotl", (ref CallContext c) =>
        {
            if (c.Count < 2) throw new LuaException("bit.rotl(x, shift) requires 2 arguments");
            long shift = c.CheckInt(1);
            if (c[0].O is BitVecValue bv)
            {
                int k = (int)(((shift % bv.Width) + bv.Width) % bv.Width);
                BigInteger res = k == 0 ? bv.RawBits : BitVecValue.Mask((bv.RawBits << k) | (bv.RawBits >> (bv.Width - k)), bv.Width);
                return c.Return(Value.FromUserdata(new BitVecValue(bv.Width, bv.Signed, res, mt)));
            }
            ulong u = unchecked((ulong)c.CheckInt(0));
            return c.Return(unchecked((long)BitOperations.RotateLeft(u, (int)shift)));
        });
        L.Register(tbl, "rotr", (ref CallContext c) =>
        {
            if (c.Count < 2) throw new LuaException("bit.rotr(x, shift) requires 2 arguments");
            long shift = c.CheckInt(1);
            if (c[0].O is BitVecValue bv)
            {
                int k = (int)(((shift % bv.Width) + bv.Width) % bv.Width);
                BigInteger res = k == 0 ? bv.RawBits : BitVecValue.Mask((bv.RawBits >> k) | (bv.RawBits << (bv.Width - k)), bv.Width);
                return c.Return(Value.FromUserdata(new BitVecValue(bv.Width, bv.Signed, res, mt)));
            }
            ulong u = unchecked((ulong)c.CheckInt(0));
            return c.Return(unchecked((long)BitOperations.RotateRight(u, (int)shift)));
        });
        L.Register(tbl, "bswap", (ref CallContext c) =>
        {
            if (c.Count < 1) throw new LuaException("bit.bswap(x) requires 1 argument");
            if (c[0].O is BitVecValue bv)
            {
                if (bv.Width % 8 != 0) throw new LuaException($"bit.bswap: bitvector width {bv.Width} is not a multiple of 8");
                int nbytes = bv.Width / 8;
                BigInteger res = BigInteger.Zero;
                for (int i = 0; i < nbytes; i++)
                {
                    BigInteger b = (bv.RawBits >> (i * 8)) & 0xFF;
                    res |= b << ((nbytes - 1 - i) * 8);
                }
                return c.Return(Value.FromUserdata(new BitVecValue(bv.Width, bv.Signed, res, mt)));
            }
            long iv = c.CheckInt(0);
            return c.Return(System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(iv));
        });
        L.Register(tbl, "reverse", (ref CallContext c) =>
        {
            if (c.Count < 1) throw new LuaException("bit.reverse(x) requires 1 argument");
            if (c[0].O is BitVecValue bv)
            {
                BigInteger res = BigInteger.Zero;
                for (int i = 0; i < bv.Width; i++)
                    if (((bv.RawBits >> i) & BigInteger.One) != 0)
                        res |= BigInteger.One << (bv.Width - 1 - i);
                return c.Return(Value.FromUserdata(new BitVecValue(bv.Width, bv.Signed, res, mt)));
            }
            ulong u = unchecked((ulong)c.CheckInt(0));
            ulong r = 0;
            for (int i = 0; i < 64; i++) r = (r << 1) | ((u >> i) & 1UL);
            return c.Return(unchecked((long)r));
        });

        L.Globals.SetStr("bit", tbl);
        L.LoadedModules.SetStr("bit", tbl);
    }

    private static Table CreateMetatable(LuaState L)
    {
        var mt = Table.Library(16);
        var methods = Table.Library(8);
        L.Register(methods, "toInt", static (ref CallContext c) => c.Return(RequireBv(ref c, 0, "toInt").ToInt64()));
        L.Register(methods, "toHex", static (ref CallContext c) => c.Return(Value.FromText(RequireBv(ref c, 0, "toHex").ToHexString())));
        L.Register(methods, "popcnt", static (ref CallContext c) => c.Return(RequireBv(ref c, 0, "popcnt").PopCount()));
        L.Register(methods, "bits", (ref CallContext c) =>
        {
            var bv = RequireBv(ref c, 0, "bits");
            long hiLong = c.CheckInt(1);
            long loLong = c.CheckInt(2);
            if (loLong < 0 || hiLong < loLong || hiLong >= bv.Width)
                throw new LuaException($"BitVec.bits: slice [{hiLong}:{loLong}] out of bounds for {bv.TypeName}");
            int hi = (int)hiLong, lo = (int)loLong;
            int w = hi - lo + 1;
            return c.Return(Value.FromUserdata(new BitVecValue(w, false, BitVecValue.Mask(bv.RawBits >> lo, w), mt)));
        });
        L.Register(methods, "zext", (ref CallContext c) =>
        {
            var bv = RequireBv(ref c, 0, "zext");
            int w = RequireWidth(ref c, 1, "zext");
            if (w < bv.Width) throw new LuaException($"BitVec.zext: target width {w} < {bv.Width}");
            return c.Return(Value.FromUserdata(new BitVecValue(w, false, bv.RawBits, mt)));
        });
        L.Register(methods, "sext", (ref CallContext c) =>
        {
            var bv = RequireBv(ref c, 0, "sext");
            int w = RequireWidth(ref c, 1, "sext");
            if (w < bv.Width) throw new LuaException($"BitVec.sext: target width {w} < {bv.Width}");
            BigInteger signBit = BigInteger.One << (bv.Width - 1);
            BigInteger ext = (bv.RawBits & signBit) != 0 ? bv.RawBits - (BigInteger.One << bv.Width) : bv.RawBits;
            return c.Return(Value.FromUserdata(new BitVecValue(w, true, ext, mt)));
        });
        L.Register(methods, "asSigned", (ref CallContext c) =>
        {
            var bv = RequireBv(ref c, 0, "asSigned");
            return c.Return(Value.FromUserdata(new BitVecValue(bv.Width, true, bv.RawBits, mt)));
        });
        L.Register(methods, "asUnsigned", (ref CallContext c) =>
        {
            var bv = RequireBv(ref c, 0, "asUnsigned");
            return c.Return(Value.FromUserdata(new BitVecValue(bv.Width, false, bv.RawBits, mt)));
        });

        L.Register(mt, "__index", (ref CallContext c) =>
        {
            var bv = RequireBv(ref c, 0, "__index");
            string key = c[1].ToText();
            if (key == "width") return c.Return(bv.Width);
            if (key == "signed") return c.Return(bv.Signed);
            return c.Return(methods.Get(c[1]));
        });
        L.Register(mt, "__tostring", static (ref CallContext c) => c.Return(Value.FromText(RequireBv(ref c, 0, "__tostring").ToString())));
        L.Register(mt, "__eq", static (ref CallContext c) =>
            c.Return(c[0].O is BitVecValue x && c[1].O is BitVecValue y && x.Equals(y)));
        L.Register(mt, "__lt", static (ref CallContext c) =>
        {
            var (x, y) = RequireSameBv(ref c, "<");
            return c.Return(x.Signed ? x.SignedValue < y.SignedValue : x.RawBits < y.RawBits);
        });
        L.Register(mt, "__le", static (ref CallContext c) =>
        {
            var (x, y) = RequireSameBv(ref c, "<=");
            return c.Return(x.Signed ? x.SignedValue <= y.SignedValue : x.RawBits <= y.RawBits);
        });
        L.Register(mt, "__add", (ref CallContext c) =>
        {
            var (x, y) = RequireSameBv(ref c, "+");
            return c.Return(Value.FromUserdata(new BitVecValue(x.Width, x.Signed, x.RawBits + y.RawBits, mt)));
        });
        L.Register(mt, "__sub", (ref CallContext c) =>
        {
            var (x, y) = RequireSameBv(ref c, "-");
            return c.Return(Value.FromUserdata(new BitVecValue(x.Width, x.Signed, x.RawBits - y.RawBits, mt)));
        });
        L.Register(mt, "__mul", (ref CallContext c) =>
        {
            var (x, y) = RequireSameBv(ref c, "*");
            return c.Return(Value.FromUserdata(new BitVecValue(x.Width, x.Signed, x.RawBits * y.RawBits, mt)));
        });
        L.Register(mt, "__band", (ref CallContext c) =>
        {
            var (x, y) = RequireSameBv(ref c, "&");
            return c.Return(Value.FromUserdata(new BitVecValue(x.Width, x.Signed, x.RawBits & y.RawBits, mt)));
        });
        L.Register(mt, "__bor", (ref CallContext c) =>
        {
            var (x, y) = RequireSameBv(ref c, "|");
            return c.Return(Value.FromUserdata(new BitVecValue(x.Width, x.Signed, x.RawBits | y.RawBits, mt)));
        });
        L.Register(mt, "__bxor", (ref CallContext c) =>
        {
            var (x, y) = RequireSameBv(ref c, "^");
            return c.Return(Value.FromUserdata(new BitVecValue(x.Width, x.Signed, x.RawBits ^ y.RawBits, mt)));
        });
        L.Register(mt, "__bnot", (ref CallContext c) =>
        {
            var x = RequireBv(ref c, 0, "~");
            return c.Return(Value.FromUserdata(new BitVecValue(x.Width, x.Signed, ~x.RawBits, mt)));
        });
        L.Register(mt, "__unm", (ref CallContext c) =>
        {
            var x = RequireBv(ref c, 0, "-");
            return c.Return(Value.FromUserdata(new BitVecValue(x.Width, x.Signed, -x.RawBits, mt)));
        });
        L.Register(mt, "__shl", (ref CallContext c) =>
        {
            var x = RequireBv(ref c, 0, "<<");
            long n = ExtractShift(ref c, 1);
            BigInteger res = (n >= x.Width || n <= -x.Width) ? BigInteger.Zero
                : n < 0 ? (x.RawBits >> (int)(-n))
                : (x.RawBits << (int)n);
            return c.Return(Value.FromUserdata(new BitVecValue(x.Width, x.Signed, res, mt)));
        });
        L.Register(mt, "__shr", (ref CallContext c) =>
        {
            var x = RequireBv(ref c, 0, ">>");
            long n = ExtractShift(ref c, 1);
            BigInteger res = (n >= x.Width || n <= -x.Width) ? BigInteger.Zero
                : n < 0 ? (x.RawBits << (int)(-n))
                : (x.RawBits >> (int)n);
            return c.Return(Value.FromUserdata(new BitVecValue(x.Width, x.Signed, res, mt)));
        });
        L.Register(mt, "__ashr", (ref CallContext c) =>
        {
            var x = RequireBv(ref c, 0, ">>>");
            long n = ExtractShift(ref c, 1);
            return c.Return(Value.FromUserdata(new BitVecValue(x.Width, x.Signed, ShiftRightArithBv(x, n), mt)));
        });
        return mt;
    }

    private static BigInteger ShiftRightArithBv(BitVecValue x, long n)
    {
        if (n < 0) return n <= -x.Width ? BigInteger.Zero : BitVecValue.Mask(x.RawBits << (int)(-n), x.Width);
        if (!x.Signed) return n >= x.Width ? BigInteger.Zero : (x.RawBits >> (int)n);
        if (n >= x.Width) return x.SignedValue < 0 ? BitVecValue.Mask(-1, x.Width) : BigInteger.Zero;
        return BitVecValue.Mask(x.SignedValue >> (int)n, x.Width);
    }

    private static BitVecValue RequireBv(ref CallContext c, int idx, string fn)
    {
        if (idx >= c.Count || c[idx].O is not BitVecValue bv)
            throw new LuaException($"{fn}: expected bitvector argument #{idx + 1}");
        return bv;
    }

    private static (BitVecValue X, BitVecValue Y) RequireSameBv(ref CallContext c, string op)
    {
        var x = RequireBv(ref c, 0, op);
        var y = RequireBv(ref c, 1, op);
        if (x.Width != y.Width || x.Signed != y.Signed)
            throw new LuaException($"bitvector mismatch in '{op}': {x.TypeName} vs {y.TypeName}");
        return (x, y);
    }

    private static long ExtractShift(ref CallContext c, int idx)
    {
        if (idx < c.Count && c[idx].O is BitVecValue sbv) return sbv.ToInt64();
        return c.CheckInt(idx);
    }

    private static int RequireWidth(ref CallContext c, int idx, string fn)
    {
        long w = c.CheckInt(idx);
        if (w < 1 || w > MaxWidth) throw new LuaException($"{fn}: width must be in 1..{MaxWidth}, got {w}");
        return (int)w;
    }

    private static BigInteger RequireBigInt(ref CallContext c, int idx, string fn)
    {
        if (idx >= c.Count) throw new LuaException($"{fn}: missing value argument #{idx + 1}");
        Value v = c[idx];
        if (v.O is BitVecValue bv) return bv.Signed ? bv.SignedValue : bv.RawBits;
        if (v.IsString)
        {
            string s = v.AsString.Trim();
            if (s.Length > MaxBigIntStringLength)
                throw new LuaException($"{fn}: numeric string length {s.Length} exceeds maximum {MaxBigIntStringLength}");
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                if (BigInteger.TryParse("0" + s[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var hex))
                    return hex;
            }
            else if (BigInteger.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dec))
            {
                return dec;
            }
        }
        if (v.TryToInteger(out long iv)) return new BigInteger(iv);
        throw new LuaException($"{fn}: expected integer, bitvector, or hex/decimal string for argument #{idx + 1}");
    }
}
