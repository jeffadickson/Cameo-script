using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Cameo.Runtime.Vm;

namespace Cameo.Runtime.Stdlib;

/// <summary>
/// <c>base64</c>, <c>hex</c> and <c>crypto</c>: encodings, hashes and secure random data, on
/// byte strings. Decoding returns the result, or nil and a typed <c>DecodeError</c>.
/// </summary>
public static class CodecLib
{
    private const int MaxMemWords = 16 * 1024 * 1024;

    public static void Open(LuaState L, bool hermetic = false, bool allowFileIo = false)
    {
        var errorMeta = new Table();
        errorMeta.SetStr("__name", "DecodeError");
        L.Register(errorMeta, "__tostring", static (ref CallContext c) =>
        {
            Table t = c.CheckTable(0);
            return c.Return($"DecodeError({t.GetStr("kind")}): {t.GetStr("message")}");
        });
        Value Error(string kind, string message)
        {
            var t = new Table(0, 2);
            t.SetStr("kind", kind);
            t.SetStr("message", message);
            t.Metatable = errorMeta;
            return Value.FromTable(t);
        }

        var base64 = new Table();
        // encode(s [, url]): url = true gives the URL-safe alphabet without padding
        L.Register(base64, "encode", static (ref CallContext c) =>
        {
            byte[] data = LuaText.ToBytes(c.CheckString(0));
            c.L.CheckStringLength((long)data.Length * 4 / 3 + 4);
            string text = Convert.ToBase64String(data);
            if (c[1].IsTruthy) text = text.TrimEnd('=').Replace('+', '-').Replace('/', '_');
            return c.Return(text);
        });
        // decode accepts both alphabets, with or without padding
        L.Register(base64, "decode", (ref CallContext c) =>
        {
            string text = c.CheckString(0).Replace('-', '+').Replace('_', '/').TrimEnd('=');
            foreach (char ch in text)
                if (!(char.IsAsciiLetterOrDigit(ch) || ch == '+' || ch == '/'))
                    return c.Return(Value.Nil, Error("invalid_base64", "invalid character in base64 text"));
            if (text.Length % 4 == 1) return c.Return(Value.Nil, Error("invalid_base64", "base64 text has an impossible length"));
            text = text.PadRight((text.Length + 3) / 4 * 4, '=');
            var buffer = new byte[text.Length / 4 * 3];
            if (!Convert.TryFromBase64String(text, buffer, out int n))
                return c.Return(Value.Nil, Error("invalid_base64", "invalid base64 text"));
            return c.Return(LuaText.FromBytes(buffer.AsSpan(0, n)), Value.Nil);
        });
        L.Globals.SetStr("base64", base64);
        L.LoadedModules.SetStr("base64", base64);

        var hex = Table.Library(allowFileIo ? 8 : 4);
        L.Register(hex, "encode", static (ref CallContext c) =>
        {
            byte[] data = LuaText.ToBytes(c.CheckString(0));
            c.L.CheckStringLength((long)data.Length * 2);
            return c.Return(Convert.ToHexStringLower(data));
        });
        L.Register(hex, "decode", (ref CallContext c) =>
        {
            string text = c.CheckString(0);
            if (text.Length % 2 != 0) return c.Return(Value.Nil, Error("invalid_hex", "hex text has an odd length"));
            var buffer = new byte[text.Length / 2];
            if (Convert.FromHexString(text, buffer, out _, out _) != System.Buffers.OperationStatus.Done)
                return c.Return(Value.Nil, Error("invalid_hex", "invalid character in hex text"));
            return c.Return(LuaText.FromBytes(buffer), Value.Nil);
        });
        L.Register(hex, "parseMem", (ref CallContext c) =>
        {
            string text = c.CheckString(0);
            return ParseMemCore(ref c, text, 1, Error);
        });
        L.Register(hex, "formatMem", static (ref CallContext c) =>
            c.Return(FormatMemCore(ref c, 0, 1)));

        if (allowFileIo)
        {
            L.Register(hex, "load", (ref CallContext c) =>
            {
                string path = c.CheckText(0);
                if (!FsLib.TryReadAllText(c.L, path, out string text, out Value ioErr))
                    return c.Return(Value.Nil, ioErr);
                return DecodeHexFileText(ref c, text, Error);
            });
            L.Register(hex, "save", static (ref CallContext c) =>
            {
                string path = c.CheckText(0);
                byte[] data = LuaText.ToBytes(c.CheckString(1));
                string formatted = FormatHexFileBytes(ref c, data, 2);
                if (!FsLib.TryWriteAllBytes(c.L, path, LuaText.ToBytes(formatted), out Value ioErr))
                    return c.Return(Value.Nil, ioErr);
                return c.Return(Value.True, Value.Nil);
            });
            L.Register(hex, "readmem", (ref CallContext c) =>
            {
                string path = c.CheckText(0);
                if (!FsLib.TryReadAllText(c.L, path, out string text, out Value ioErr))
                    return c.Return(Value.Nil, ioErr);
                return ParseMemCore(ref c, text, 1, Error);
            });
            L.Register(hex, "writemem", static (ref CallContext c) =>
            {
                string path = c.CheckText(0);
                string formatted = FormatMemCore(ref c, 1, 2);
                if (!FsLib.TryWriteAllBytes(c.L, path, LuaText.ToBytes(formatted), out Value ioErr))
                    return c.Return(Value.Nil, ioErr);
                return c.Return(Value.True, Value.Nil);
            });
        }
        L.Globals.SetStr("hex", hex);
        L.LoadedModules.SetStr("hex", hex);

        var crypto = Table.Library(hermetic ? 5 : 8);
        // hashes return lower-case hex, or the raw bytes when the second argument is true
        L.Register(crypto, "sha256", static (ref CallContext c) => Digest(ref c, SHA256.HashData(LuaText.ToBytes(c.CheckString(0)))));
        L.Register(crypto, "sha512", static (ref CallContext c) => Digest(ref c, SHA512.HashData(LuaText.ToBytes(c.CheckString(0)))));
        L.Register(crypto, "sha1", static (ref CallContext c) => Digest(ref c, SHA1.HashData(LuaText.ToBytes(c.CheckString(0)))));
        L.Register(crypto, "md5", static (ref CallContext c) => Digest(ref c, MD5.HashData(LuaText.ToBytes(c.CheckString(0)))));
        // hmac(algorithm, key, message [, raw])
        L.Register(crypto, "hmac", static (ref CallContext c) =>
        {
            string algorithm = c.CheckString(0);
            byte[] key = LuaText.ToBytes(c.CheckString(1)), message = LuaText.ToBytes(c.CheckString(2));
            byte[] mac = algorithm switch
            {
                "sha256" => HMACSHA256.HashData(key, message),
                "sha512" => HMACSHA512.HashData(key, message),
                "sha1" => HMACSHA1.HashData(key, message),
                "md5" => HMACMD5.HashData(key, message),
                _ => throw c.ArgError(0, "algorithm must be 'sha256', 'sha512', 'sha1' or 'md5'"),
            };
            return c.Return(c[3].IsTruthy ? LuaText.FromBytes(mac) : Convert.ToHexStringLower(mac));
        });
        if (!hermetic)
        {
            L.Register(crypto, "randomBytes", static (ref CallContext c) =>
            {
                long n = c.CheckInt(0);
                if (n < 0) throw c.ArgError(0, "count must not be negative");
                c.L.CheckStringLength(n);
                return c.Return(LuaText.FromBytes(RandomNumberGenerator.GetBytes((int)n)));
            });
            // randomInt(m, n): a cryptographically secure integer in [m, n]
            L.Register(crypto, "randomInt", static (ref CallContext c) =>
            {
                long m = c.CheckInt(0), n = c.CheckInt(1);
                if (m > n) throw c.ArgError(1, "interval is empty");
                UInt128 span = (UInt128)((Int128)n - m) + 1;
                Span<byte> buf = stackalloc byte[16];
                // rejection sampling: no modulo bias
                UInt128 limit = UInt128.MaxValue - UInt128.MaxValue % span;
                UInt128 r;
                do
                {
                    RandomNumberGenerator.Fill(buf);
                    r = System.Buffers.Binary.BinaryPrimitives.ReadUInt128LittleEndian(buf);
                } while (r >= limit);
                return c.Return((long)((Int128)m + (Int128)(r % span)));
            });
            L.Register(crypto, "uuid", static (ref CallContext c) => c.Return(Guid.NewGuid().ToString()));
        }
        L.Globals.SetStr("crypto", crypto);
        L.LoadedModules.SetStr("crypto", crypto);
    }

    private static int DecodeHexFileText(ref CallContext c, string text, Func<string, string, Value> makeError)
    {
        int i = text.StartsWith("ï»¿", StringComparison.Ordinal) ? 3 : 0;
        var sb = new StringBuilder(text.Length);
        while (i < text.Length)
        {
            char ch = text[i];
            if (ch is ' ' or '\t' or '\r' or '\n') { i++; continue; }
            if (ch == '#' || (ch == '/' && i + 1 < text.Length && text[i + 1] == '/'))
            {
                while (i < text.Length && text[i] != '\n') i++;
                continue;
            }
            sb.Append(ch);
            i++;
        }
        string clean = sb.ToString();
        if (clean.Length % 2 != 0) return c.Return(Value.Nil, makeError("invalid_hex", "hex file has an odd number of hex digits"));
        var buffer = new byte[clean.Length / 2];
        if (Convert.FromHexString(clean, buffer, out _, out _) != System.Buffers.OperationStatus.Done)
            return c.Return(Value.Nil, makeError("invalid_hex", "invalid character in hex file"));
        return c.Return(LuaText.FromBytes(buffer), Value.Nil);
    }

    private static string FormatHexFileBytes(ref CallContext c, byte[] data, int optionsArgIndex)
    {
        int bytesPerLine = 0;
        bool uppercase = false;
        string separator = "";
        if (!c.IsNoneOrNil(optionsArgIndex))
        {
            Table o = c.CheckTable(optionsArgIndex);
            Value bpl = o.GetStr("bytesPerLine");
            if (!bpl.IsNil)
            {
                if (!bpl.TryToInteger(out long n) || n < 0)
                    throw c.ArgError(optionsArgIndex, "field 'bytesPerLine' must be a non-negative integer");
                bytesPerLine = (int)Math.Min(n, int.MaxValue);
            }
            uppercase = o.GetStr("uppercase").IsTruthy;
            Value sep = o.GetStr("separator");
            if (!sep.IsNil)
            {
                if (!sep.IsString) throw c.ArgError(optionsArgIndex, "field 'separator' must be a string");
                separator = sep.AsString;
            }
        }

        if (data.Length == 0) return "";
        string alphabet = uppercase ? "0123456789ABCDEF" : "0123456789abcdef";
        long estimated = (long)data.Length * (2 + separator.Length) + (bytesPerLine > 0 ? (data.Length / bytesPerLine + 2) : 0);
        c.L.CheckStringLength(estimated);

        var sb = new StringBuilder((int)Math.Min(estimated, int.MaxValue));
        for (int i = 0; i < data.Length; i++)
        {
            bool lineStart = bytesPerLine > 0 ? (i % bytesPerLine == 0) : (i == 0);
            if (!lineStart && separator.Length > 0) sb.Append(separator);
            byte b = data[i];
            sb.Append(alphabet[b >> 4]);
            sb.Append(alphabet[b & 0xF]);
            if (bytesPerLine > 0 && ((i + 1) % bytesPerLine == 0 || i + 1 == data.Length))
                sb.Append('\n');
        }
        return sb.ToString();
    }

    private static int ParseMemCore(ref CallContext c, string text, int optionsArgIndex, Func<string, string, Value> makeError)
    {
        bool binary = false;
        long start = 0;
        int? fixedLength = null;
        long fill = 0;
        int maxWords = Math.Min(MaxMemWords, c.L.Limits.MaxArrayLength);
        if (!c.IsNoneOrNil(optionsArgIndex))
        {
            Table o = c.CheckTable(optionsArgIndex);
            Value radixVal = o.GetStr("radix");
            if (!radixVal.IsNil)
            {
                if (!radixVal.IsString) throw c.ArgError(optionsArgIndex, "field 'radix' must be 'hex' or 'bin'");
                string r = radixVal.AsString;
                if (r == "hex") binary = false;
                else if (r == "bin") binary = true;
                else throw c.ArgError(optionsArgIndex, "field 'radix' must be 'hex' or 'bin'");
            }
            Value startVal = o.GetStr("start");
            if (!startVal.IsNil)
            {
                if (!startVal.TryToInteger(out start) || start < 0)
                    throw c.ArgError(optionsArgIndex, "field 'start' must be a non-negative integer");
            }
            Value lenVal = o.GetStr("length");
            if (!lenVal.IsNil)
            {
                if (!lenVal.TryToInteger(out long len) || len < 0 || len > maxWords)
                    throw c.ArgError(optionsArgIndex, $"field 'length' must be an integer between 0 and {maxWords}");
                fixedLength = (int)len;
            }
            Value fillVal = o.GetStr("fill");
            if (!fillVal.IsNil)
            {
                if (!fillVal.TryToInteger(out fill))
                    throw c.ArgError(optionsArgIndex, "field 'fill' must be an integer");
            }
        }

        Value fillValue = Value.FromInt(fill);
        var words = fixedLength.HasValue ? new List<Value>(fixedLength.Value) : new List<Value>();
        if (fixedLength.HasValue)
        {
            for (int k = 0; k < fixedLength.Value; k++)
            {
                if ((k & 0x3FF) == 0 && c.L.PollStep()) c.L.CheckAbortOrStep();
                words.Add(fillValue);
            }
        }

        int i = text.StartsWith("ï»¿", StringComparison.Ordinal) ? 3 : 0;
        int line = 1;
        long cursor = 0;
        var tok = new StringBuilder();

        while (i < text.Length)
        {
            if (c.L.PollStep()) c.L.CheckAbortOrStep();
            char ch = text[i];
            if (ch is ' ' or '\t' or '\r' or '\n')
            {
                if (ch == '\n') line++;
                i++;
                continue;
            }
            if (ch == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                i += 2;
                while (i < text.Length && text[i] != '\n') i++;
                continue;
            }
            if (ch == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                int startLine = line;
                i += 2;
                bool closed = false;
                while (i + 1 < text.Length)
                {
                    if (text[i] == '\n') line++;
                    if (text[i] == '*' && text[i + 1] == '/') { i += 2; closed = true; break; }
                    i++;
                }
                if (!closed) return c.Return(Value.Nil, makeError("invalid_mem", $"unterminated block comment starting on line {startLine}"));
                continue;
            }

            tok.Clear();
            while (i < text.Length)
            {
                char tc = text[i];
                if (tc is ' ' or '\t' or '\r' or '\n') break;
                if (tc == '/' && i + 1 < text.Length && (text[i + 1] == '/' || text[i + 1] == '*')) break;
                tok.Append(tc);
                i++;
            }
            string token = tok.ToString();
            if (token.Length == 0) continue;

            if (token[0] == '@')
            {
                string addrText = token[1..].Replace("_", "");
                if (addrText.Length == 0 || !ulong.TryParse(addrText, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong rawAddr))
                    return c.Return(Value.Nil, makeError("invalid_mem", $"invalid address directive '{token}' on line {line}"));
                if (rawAddr > (ulong)long.MaxValue || (long)rawAddr < start)
                    return c.Return(Value.Nil, makeError("invalid_mem", $"address '{token}' on line {line} is below start address 0x{start:x}"));
                long rel = (long)rawAddr - start;
                if (rel > maxWords)
                    return c.Return(Value.Nil, makeError("invalid_mem", $"address '{token}' on line {line} exceeds maximum memory depth ({maxWords})"));
                cursor = rel;
                continue;
            }

            string digits = token.Replace("_", "");
            ulong parsed;
            if (binary)
            {
                if (digits.StartsWith("0b", StringComparison.OrdinalIgnoreCase)) digits = digits[2..];
                if (digits.Length == 0 || digits.Length > 64)
                    return c.Return(Value.Nil, makeError("invalid_mem", $"invalid binary word '{token}' on line {line}"));
                parsed = 0;
                foreach (char bch in digits)
                {
                    if (bch != '0' && bch != '1')
                        return c.Return(Value.Nil, makeError("invalid_mem", $"invalid binary word '{token}' on line {line}"));
                    parsed = (parsed << 1) | (uint)(bch - '0');
                }
            }
            else
            {
                if (digits.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) digits = digits[2..];
                if (digits.Length == 0 || digits.Length > 16 || !ulong.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out parsed))
                    return c.Return(Value.Nil, makeError("invalid_mem", $"invalid hex word '{token}' on line {line}"));
            }

            if (fixedLength.HasValue && cursor >= fixedLength.Value)
                return c.Return(Value.Nil, makeError("invalid_mem", $"word at address 0x{start + cursor:x} on line {line} exceeds length {fixedLength.Value}"));
            if (cursor >= maxWords)
                return c.Return(Value.Nil, makeError("invalid_mem", $"memory image exceeds maximum depth of {maxWords} words"));

            int idx = (int)cursor;
            while (words.Count <= idx)
            {
                if ((words.Count & 0x3FF) == 0 && c.L.PollStep()) c.L.CheckAbortOrStep();
                words.Add(fillValue);
            }
            words[idx] = Value.FromInt(unchecked((long)parsed));
            cursor++;
        }

        return c.Return(Value.FromUserdata(new LuaList(c.L, words)), Value.Nil);
    }

    private static string FormatMemCore(ref CallContext c, int wordsArgIndex, int optionsArgIndex)
    {
        Value wordsVal = c[wordsArgIndex];
        List<Value> items;
        if (wordsVal.O is LuaList list)
        {
            items = list.Items;
        }
        else if (wordsVal.O is Table tbl)
        {
            int count = tbl.Length;
            items = new List<Value>(count);
            for (int k = 1; k <= count; k++) items.Add(tbl.GetInt(k));
        }
        else
        {
            throw c.ArgError(wordsArgIndex, "List or table of integers expected");
        }

        bool binary = false;
        int width = -1;
        int wordsPerLine = 1;
        long start = 0;
        bool uppercase = false;
        if (!c.IsNoneOrNil(optionsArgIndex))
        {
            Table o = c.CheckTable(optionsArgIndex);
            Value radixVal = o.GetStr("radix");
            if (!radixVal.IsNil)
            {
                if (!radixVal.IsString) throw c.ArgError(optionsArgIndex, "field 'radix' must be 'hex' or 'bin'");
                string r = radixVal.AsString;
                if (r == "hex") binary = false;
                else if (r == "bin") binary = true;
                else throw c.ArgError(optionsArgIndex, "field 'radix' must be 'hex' or 'bin'");
            }
            Value widthVal = o.GetStr("width");
            if (!widthVal.IsNil)
            {
                if (!widthVal.TryToInteger(out long w) || w < 1 || w > 64)
                    throw c.ArgError(optionsArgIndex, "field 'width' must be an integer between 1 and 64");
                width = (int)w;
            }
            Value wplVal = o.GetStr("wordsPerLine");
            if (!wplVal.IsNil)
            {
                if (!wplVal.TryToInteger(out long wpl) || wpl < 1)
                    throw c.ArgError(optionsArgIndex, "field 'wordsPerLine' must be a positive integer");
                wordsPerLine = (int)Math.Min(wpl, int.MaxValue);
            }
            Value startVal = o.GetStr("start");
            if (!startVal.IsNil)
            {
                if (!startVal.TryToInteger(out start) || start < 0)
                    throw c.ArgError(optionsArgIndex, "field 'start' must be a non-negative integer");
            }
            uppercase = o.GetStr("uppercase").IsTruthy;
        }

        if (width < 0) width = binary ? 8 : 32;
        ulong mask = width == 64 ? ulong.MaxValue : ((1UL << width) - 1UL);
        int hexDigits = (width + 3) / 4;
        string hexFormat = (uppercase ? "X" : "x") + hexDigits.ToString(CultureInfo.InvariantCulture);

        var sb = new StringBuilder();
        if (start != 0)
        {
            sb.Append('@').Append(start.ToString(uppercase ? "X" : "x", CultureInfo.InvariantCulture)).Append('\n');
        }
        for (int i = 0; i < items.Count; i++)
        {
            if (!items[i].TryToInteger(out long raw))
                throw c.ArgError(wordsArgIndex, $"element {i} is not an integer");
            ulong masked = unchecked((ulong)raw) & mask;
            if (i % wordsPerLine != 0) sb.Append(' ');
            if (binary)
            {
                for (int bit = width - 1; bit >= 0; bit--)
                    sb.Append(((masked >> bit) & 1UL) != 0 ? '1' : '0');
            }
            else
            {
                sb.Append(masked.ToString(hexFormat, CultureInfo.InvariantCulture));
            }
            if ((i + 1) % wordsPerLine == 0 || i + 1 == items.Count)
                sb.Append('\n');
            c.L.CheckStringLength(sb.Length);
        }
        return sb.ToString();
    }

    private static int Digest(ref CallContext c, byte[] hash) =>
        c.Return(c[1].IsTruthy ? LuaText.FromBytes(hash) : Convert.ToHexStringLower(hash));
}
