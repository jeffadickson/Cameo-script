using System.Text;
using Cameo.Runtime.Vm;

namespace Cameo.Runtime.Stdlib;

/// <summary>
/// Pure, deterministic in-memory byte buffer (<c>BytesBuffer</c>) implementing Cameo's
/// Go-inspired structural <c>Reader</c>, <c>Writer</c>, and <c>Closer</c> interfaces,
/// plus <c>BytesBuffer.copy(dst, src)</c> / <c>io.copy(dst, src)</c>.
/// Safe in <c>--hermetic</c> and <c>--sandboxed</c> profiles (zero OS I/O).
/// </summary>
public static class BytesBufferLib
{
    public sealed class LuaBytesBuffer : IUserdata, IFreezable, IValueTransferable
    {
        private readonly MemoryStream _stream = new();
        private long _readPos;
        private bool _closed;
        private bool _frozen;

        public string TypeName => "BytesBuffer";
        public Table? Metatable { get; set; }
        public bool IsFrozen => _frozen;
        public bool IsClosed => _closed;

        public LuaBytesBuffer(Table meta, string? initial = null)
        {
            Metatable = meta;
            if (!string.IsNullOrEmpty(initial))
            {
                byte[] bytes = LuaText.ToBytes(initial);
                _stream.Write(bytes, 0, bytes.Length);
            }
        }

        public void Freeze(HashSet<object> visited)
        {
            if (!visited.Add(this)) return;
            _frozen = true;
        }

        public Value TransferTo(LuaState target, Func<Value, Value> copyChild)
        {
            var copy = new LuaBytesBuffer(target.BytesBufferMeta ?? Metatable!, ToText());
            copy._readPos = _readPos;
            copy._closed = _closed;
            if (_frozen) copy._frozen = true;
            return Value.FromUserdata(copy);
        }

        public bool Write(string data)
        {
            if (_frozen) throw new LuaException("attempt to mutate a frozen BytesBuffer");
            if (_closed) throw new LuaException("attempt to write to a closed BytesBuffer");
            byte[] bytes = LuaText.ToBytes(data);
            _stream.Position = _stream.Length;
            _stream.Write(bytes, 0, bytes.Length);
            return true;
        }

        public string? Read(int? maxBytes)
        {
            if (_closed) throw new LuaException("attempt to read from a closed BytesBuffer");
            long avail = _stream.Length - _readPos;
            if (avail <= 0) return null;
            int count = maxBytes.HasValue ? (int)Math.Min(Math.Max(0, maxBytes.Value), avail) : (int)avail;
            if (count == 0) return "";
            byte[] buf = new byte[count];
            _stream.Position = _readPos;
            int got = _stream.Read(buf, 0, count);
            _readPos += got;
            return LuaText.FromBytes(buf.AsSpan(0, got));
        }

        public string ToText()
        {
            byte[] arr = _stream.GetBuffer();
            return LuaText.FromBytes(arr.AsSpan(0, (int)_stream.Length));
        }

        public long Length => _stream.Length;
        public long Remaining => Math.Max(0, _stream.Length - _readPos);

        public void Rewind()
        {
            if (_closed) throw new LuaException("attempt to rewind a closed BytesBuffer");
            _readPos = 0;
        }

        public void Clear()
        {
            if (_frozen) throw new LuaException("attempt to mutate a frozen BytesBuffer");
            if (_closed) throw new LuaException("attempt to clear a closed BytesBuffer");
            _stream.SetLength(0);
            _readPos = 0;
        }

        public bool Close()
        {
            _closed = true;
            return true;
        }
    }

    public static void Open(LuaState L)
    {
        var methods = Table.Library(10);
        var meta = Table.Library(5);
        meta.SetStr("__index", Value.FromTable(methods));
        meta.SetStr("__name", Value.FromText("BytesBuffer"));
        L.Register(meta, "__tostring", static (ref CallContext c) => c.Return(Check(ref c, 0).ToText()));
        L.Register(meta, "__len", static (ref CallContext c) => c.Return(Check(ref c, 0).Length));
        L.Register(meta, "__close", static (ref CallContext c) => { Check(ref c, 0).Close(); return c.Return(); });
        L.BytesBufferMeta = meta;

        L.Register(methods, "new", (ref CallContext c) =>
        {
            string? init = c.IsNoneOrNil(0) ? null : c.CheckString(0);
            return c.Return(Value.FromUserdata(new LuaBytesBuffer(meta, init)));
        });
        L.Register(methods, "copy", CopyImpl);

        L.RegisterInstance<LuaBytesBuffer>(methods, "read", static (ref CallContext c) =>
        {
            LuaBytesBuffer buf = Check(ref c, 0);
            int? max = c.IsNoneOrNil(1) ? null : (int)c.CheckInt(1);
            string? chunk = buf.Read(max);
            return chunk == null ? c.Return(Value.Nil) : c.Return(chunk);
        });
        L.RegisterInstance<LuaBytesBuffer>(methods, "write", static (ref CallContext c) =>
        {
            LuaBytesBuffer buf = Check(ref c, 0);
            string data = c.CheckString(1);
            return c.Return(buf.Write(data));
        });
        L.RegisterInstance<LuaBytesBuffer>(methods, "close", static (ref CallContext c) =>
            c.Return(Check(ref c, 0).Close()));
        L.RegisterInstance<LuaBytesBuffer>(methods, "toString", static (ref CallContext c) =>
            c.Return(Check(ref c, 0).ToText()));
        L.RegisterInstance<LuaBytesBuffer>(methods, "len", static (ref CallContext c) =>
            c.Return(Check(ref c, 0).Length));
        L.RegisterInstance<LuaBytesBuffer>(methods, "remaining", static (ref CallContext c) =>
            c.Return(Check(ref c, 0).Remaining));
        L.RegisterInstance<LuaBytesBuffer>(methods, "rewind", static (ref CallContext c) =>
        {
            Check(ref c, 0).Rewind();
            return c.Return();
        });
        L.RegisterInstance<LuaBytesBuffer>(methods, "clear", static (ref CallContext c) =>
        {
            Check(ref c, 0).Clear();
            return c.Return();
        });

        L.Globals.SetStr("BytesBuffer", Value.FromTable(methods));
        L.LoadedModules.SetStr("BytesBuffer", Value.FromTable(methods));
    }

    /// <summary>Go-style <c>io.copy(dst, src [, chunkSize]) -> bytesCopied</c> working over any structural <c>Writer</c> and <c>Reader</c>.</summary>
    internal static int CopyImpl(ref CallContext c)
    {
        Value dst = c[0];
        Value src = c[1];
        long chunkSize = c.IsNoneOrNil(2) ? 4096 : c.CheckInt(2);
        if (chunkSize <= 0) throw c.ArgError(2, "chunkSize must be positive");

        Value writeFn = c.L.Index(dst, Value.FromText("write"));
        Value readFn = c.L.Index(src, Value.FromText("read"));
        if (writeFn.IsNil) throw c.ArgError(0, "destination does not implement Writer (missing 'write' method)");
        if (readFn.IsNil) throw c.ArgError(1, "source does not implement Reader (missing 'read' method)");

        long total = 0;
        while (true)
        {
            if (c.L.PollStep()) c.L.CheckAbortOrStep();
            Value chunk = c.L.Call1(readFn, src, Value.FromInt(chunkSize));
            if (chunk.IsNil) break;
            if (!chunk.IsString) throw new LuaException($"io.copy: Reader.read returned {LuaState.TypeNameOf(chunk)}, expected string or nil");
            string text = chunk.AsString;
            if (text.Length == 0) break;
            c.L.Call1(writeFn, dst, chunk);
            total += text.Length;
        }
        return c.Return(total);
    }

    private static LuaBytesBuffer Check(ref CallContext c, int i) =>
        c[i].O as LuaBytesBuffer ?? throw c.TypeError(i, "BytesBuffer");
}
