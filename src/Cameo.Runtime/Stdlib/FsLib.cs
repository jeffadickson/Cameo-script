using Cameo.Runtime.Vm;

namespace Cameo.Runtime.Stdlib;

/// <summary>
/// <c>fs</c>: files, directories and paths. Operations that can fail return the result, or nil
/// and a typed <c>IoError</c> (the same record the <c>aio</c> library uses) — they do not raise.
/// These are the blocking counterparts of <c>aio</c>; file access is not a restricted
/// permission (as with <c>io.open</c>).
/// </summary>
public static class FsLib
{
    private delegate Value FsOp(LuaState L);

    public static void Open(LuaState L)
    {
        var fs = Table.Library(25);
        L.Register(fs, "exists", static (ref CallContext c) =>
        {
            string p = c.CheckText(0);
            return c.Return(c.L.AuthorizeFile(p, write: false, out string cp) && (File.Exists(cp) || Directory.Exists(cp)));
        });
        L.Register(fs, "isfile", static (ref CallContext c) =>
        {
            string p = c.CheckText(0);
            return c.Return(c.L.AuthorizeFile(p, write: false, out string cp) && File.Exists(cp));
        });
        L.Register(fs, "isdir", static (ref CallContext c) =>
        {
            string p = c.CheckText(0);
            return c.Return(c.L.AuthorizeFile(p, write: false, out string cp) && Directory.Exists(cp));
        });
        L.Register(fs, "stat", static (ref CallContext c) =>
        {
            string p = c.CheckText(0);
            if (!c.L.AuthorizeFile(p, write: false, out string cp)) return Denied(ref c, p);
            return Try(ref c, p, _ =>
            {
                FileSystemInfo info = Directory.Exists(cp) ? new DirectoryInfo(cp) : new FileInfo(cp);
                if (!info.Exists) throw new FileNotFoundException("no such file or directory");
                var t = new Table(0, 3);
                t.SetStr("size", info is FileInfo f ? f.Length : 0);
                t.SetStr("modified", (info.LastWriteTimeUtc - DateTime.UnixEpoch).TotalSeconds);
                t.SetStr("isdir", info is DirectoryInfo);
                return Value.FromTable(t);
            });
        });
        L.Register(fs, "mkdir", static (ref CallContext c) =>
        {
            string p = c.CheckText(0);
            if (!c.L.AuthorizeFile(p, write: true, out string cp)) return Denied(ref c, p);
            return Try(ref c, p, _ => { Directory.CreateDirectory(cp); return Value.True; });
        });
        L.Register(fs, "remove", static (ref CallContext c) =>
        {
            string p = c.CheckText(0);
            bool recursive = c[1].IsTruthy;
            if (!c.L.AuthorizeFile(p, write: true, out string cp)) return Denied(ref c, p);
            return Try(ref c, p, _ =>
            {
                if (Directory.Exists(cp)) Directory.Delete(cp, recursive);
                else if (File.Exists(cp)) File.Delete(cp);
                else throw new FileNotFoundException("no such file or directory");
                return Value.True;
            });
        });
        L.Register(fs, "list", static (ref CallContext c) =>
        {
            string p = c.CheckText(0);
            if (!c.L.AuthorizeFile(p, write: false, out string cp)) return Denied(ref c, p);
            return Try(ref c, p, _ =>
            {
                string[] names = Directory.GetFileSystemEntries(cp).Select(e => Path.GetFileName(e)!).ToArray();
                Array.Sort(names, StringComparer.Ordinal);
                var t = new Table(names.Length, 0);
                foreach (string n in names) t.Append(Value.FromText(n));
                return Value.FromTable(t);
            });
        });
        L.Register(fs, "copy", static (ref CallContext c) =>
        {
            string from = c.CheckText(0), to = c.CheckText(1);
            bool overwrite = c[2].IsTruthy;
            if (!c.L.AuthorizeFile(from, write: false, out string cf)) return Denied(ref c, from);
            if (!c.L.AuthorizeFile(to, write: true, out string ct)) return Denied(ref c, to);
            return Try(ref c, from, _ => { File.Copy(cf, ct, overwrite); return Value.True; });
        });
        L.Register(fs, "move", static (ref CallContext c) =>
        {
            string from = c.CheckText(0), to = c.CheckText(1);
            if (!c.L.AuthorizeFile(from, write: true, out string cf)) return Denied(ref c, from);
            if (!c.L.AuthorizeFile(to, write: true, out string ct)) return Denied(ref c, to);
            return Try(ref c, from, _ =>
            {
                if (Directory.Exists(cf)) Directory.Move(cf, ct); else File.Move(cf, ct);
                return Value.True;
            });
        });
        L.Register(fs, "read", static (ref CallContext c) =>
        {
            string p = c.CheckText(0);
            if (!c.L.AuthorizeFile(p, write: false, out string cp)) return Denied(ref c, p);
            return Try(ref c, p, _ => Value.FromString(LuaText.FromBytes(File.ReadAllBytes(cp))));
        });
        L.Register(fs, "write", static (ref CallContext c) =>
        {
            string p = c.CheckText(0);
            byte[] data = LuaText.ToBytes(c.CheckString(1));
            if (!c.L.AuthorizeFile(p, write: true, out string cp)) return Denied(ref c, p);
            return Try(ref c, p, _ => { File.WriteAllBytes(cp, data); return Value.True; });
        });
        L.Register(fs, "append", static (ref CallContext c) =>
        {
            string p = c.CheckText(0);
            byte[] data = LuaText.ToBytes(c.CheckString(1));
            if (!c.L.AuthorizeFile(p, write: true, out string cp)) return Denied(ref c, p);
            return Try(ref c, p, _ =>
            {
                using var stream = new FileStream(cp, FileMode.Append, FileAccess.Write, FileShare.Read);
                stream.Write(data, 0, data.Length);
                return Value.True;
            });
        });
        L.Register(fs, "readLines", static (ref CallContext c) =>
        {
            string p = c.CheckText(0);
            if (!TryReadAllText(c.L, p, out string text, out Value err))
                return c.Return(Value.Nil, err);
            var list = new LuaList(c.L);
            int pos = 0;
            while (pos < text.Length)
            {
                int nl = text.IndexOf('\n', pos);
                int end = nl < 0 ? text.Length : nl;
                int stop = end > pos && text[end - 1] == '\r' ? end - 1 : end;
                list.Items.Add(Value.FromString(text.Substring(pos, stop - pos)));
                pos = end + 1;
            }
            return c.Return(Value.FromUserdata(list), Value.Nil);
        });
        L.Register(fs, "writeLines", static (ref CallContext c) =>
        {
            string p = c.CheckText(0);
            var sb = new System.Text.StringBuilder();
            if (c[1].O is LuaList list)
            {
                foreach (Value v in list.Items)
                {
                    sb.Append(v.IsString ? v.AsString : c.L.ToStringMeta(v)).Append('\n');
                    c.L.CheckStringLength(sb.Length);
                }
            }
            else if (c[1].O is Table tbl)
            {
                int n = tbl.Length;
                for (int i = 1; i <= n; i++)
                {
                    Value v = tbl.GetInt(i);
                    sb.Append(v.IsString ? v.AsString : c.L.ToStringMeta(v)).Append('\n');
                    c.L.CheckStringLength(sb.Length);
                }
            }
            else
            {
                throw c.ArgError(1, "List or table of lines expected");
            }
            if (!TryWriteAllBytes(c.L, p, LuaText.ToBytes(sb.ToString()), out Value err))
                return c.Return(Value.Nil, err);
            return c.Return(Value.True, Value.Nil);
        });

        // paths: pure text operations, no file access
        L.Register(fs, "join", static (ref CallContext c) =>
        {
            var parts = new string[c.Count];
            for (int i = 0; i < parts.Length; i++) parts[i] = c.CheckText(i);
            return c.Return(Value.FromText(parts.Length == 0 ? "" : Path.Combine(parts)));
        });
        L.Register(fs, "basename", static (ref CallContext c) => c.Return(Value.FromText(Path.GetFileName(Path.TrimEndingDirectorySeparator(c.CheckText(0))))));
        L.Register(fs, "dirname", static (ref CallContext c) => c.Return(Value.FromText(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(c.CheckText(0))) ?? "")));
        L.Register(fs, "extension", static (ref CallContext c) => c.Return(Value.FromText(Path.GetExtension(c.CheckText(0)))));
        L.Register(fs, "stem", static (ref CallContext c) => c.Return(Value.FromText(Path.GetFileNameWithoutExtension(c.CheckText(0)))));
        L.Register(fs, "absolute", static (ref CallContext c) => c.Return(Value.FromText(Path.GetFullPath(c.CheckText(0)))));
        L.Register(fs, "cwd", static (ref CallContext c) => c.Return(Value.FromText(Directory.GetCurrentDirectory())));
        L.Register(fs, "tempdir", static (ref CallContext c) => c.Return(Value.FromText(Path.TrimEndingDirectorySeparator(Path.GetTempPath()))));
        fs.SetStr("separator", Path.DirectorySeparatorChar.ToString());

        L.Globals.SetStr("fs", fs);
        L.LoadedModules.SetStr("fs", fs);
    }

    private static int Denied(ref CallContext c, string target) =>
        c.Return(Value.Nil, new IoError(IoErrorKind.PermissionDenied, "file access is not permitted by host file policy", target).ToValue(c.L));

    // Runs the operation; an I/O failure becomes `nil, IoError` instead of a raised error.
    private static int Try(ref CallContext c, string target, FsOp op)
    {
        try
        {
            return c.Return(op(c.L), Value.Nil);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException)
        {
            IoError err = IoError.From(e, target, timedOut: false);
            // "already exists", "directory not empty" and the like have no kind of their own
            if (e is IOException and not (FileNotFoundException or DirectoryNotFoundException)) err = err with { Kind = IoErrorKind.Failed };
            return c.Return(Value.Nil, err.ToValue(c.L));
        }
    }

    internal static bool TryReadAllText(LuaState L, string path, out string text, out Value error)
    {
        if (!L.AuthorizeFile(path, write: false, out string cp))
        {
            text = "";
            error = new IoError(IoErrorKind.PermissionDenied, "file access is not permitted by host file policy", path).ToValue(L);
            return false;
        }
        try
        {
            text = LuaText.FromBytes(File.ReadAllBytes(cp));
            error = Value.Nil;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException)
        {
            IoError err = IoError.From(e, path, timedOut: false);
            if (e is IOException and not (FileNotFoundException or DirectoryNotFoundException)) err = err with { Kind = IoErrorKind.Failed };
            text = "";
            error = err.ToValue(L);
            return false;
        }
    }

    internal static bool TryWriteAllBytes(LuaState L, string path, byte[] data, out Value error)
    {
        if (!L.AuthorizeFile(path, write: true, out string cp))
        {
            error = new IoError(IoErrorKind.PermissionDenied, "file access is not permitted by host file policy", path).ToValue(L);
            return false;
        }
        try
        {
            File.WriteAllBytes(cp, data);
            error = Value.Nil;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException)
        {
            IoError err = IoError.From(e, path, timedOut: false);
            if (e is IOException and not (FileNotFoundException or DirectoryNotFoundException)) err = err with { Kind = IoErrorKind.Failed };
            error = err.ToValue(L);
            return false;
        }
    }
}
