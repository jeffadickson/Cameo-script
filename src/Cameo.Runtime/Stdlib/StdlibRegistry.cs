using Cameo.Runtime.Vm;

namespace Cameo.Runtime.Stdlib;

/// <summary>How much library a VM is given. A host embedding the VM as a small scripting
/// engine can stop at <see cref="Standard"/> or <see cref="Sandboxed"/>; the command-line tool uses <see cref="All"/>.</summary>
public enum CameoLibraries
{
    /// <summary>Strictly deterministic Starlark-style hermetic profile: pure compute, strings,
    /// tables, List, Dict, freeze/isFrozen, Query, FloatArray, JSON, CSV, regex, deterministic
    /// hashes (base64/hex/sha256/hmac), and chunked deterministic <c>parallel.map</c>.
    /// Excludes wall-clock (<c>os</c>, <c>time</c>), RNG (<c>math.random</c>, <c>crypto.random*</c>/<c>uuid</c>),
    /// <c>io</c>, <c>fs</c>, <c>aio</c>, <c>db</c>, <c>cli</c>, <c>debug</c>, and <c>dofile</c>;
    /// module exports loaded via <c>require</c> are deeply frozen.</summary>
    Hermetic = -2,
    /// <summary>Pure-compute sandboxed profile: Lua core, extended data/text/regex/JSON/CSV/Query/FloatArray/List/Dict,
    /// cooperative futures/timers, and safe read-only <c>os.time</c>/<c>date</c>/<c>clock</c>.
    /// Excludes <c>io</c>, <c>fs</c>, <c>aio</c>, <c>db</c>, <c>cli</c>, <c>debug</c>, <c>dofile</c>,
    /// and filesystem/env <c>os</c> functions.</summary>
    Sandboxed = -1,
    /// <summary>The Lua 5.4 standard library (plus utf16), and nothing else.</summary>
    Standard = 0,
    /// <summary>Standard, plus the additions that only compute: string/table/utf8 helpers,
    /// json, csv, regex, base64/hex/crypto, Query, FloatArray, List, Dict, time, the math built-ins.</summary>
    Extended = 1,
    /// <summary>Extended, plus what reaches outside the VM: futures and workers, aio, fs, db,
    /// cli, sandbox. (Network, process and database access still need their permissions.)</summary>
    All = 2,
}

/// <summary>Opens the libraries into a state.</summary>
public static class StdlibRegistry
{
    /// <summary>Install the standard profile and index its values for worker transfer.</summary>
    public static void OpenAll(LuaState L, CameoLibraries libraries = CameoLibraries.All, bool? allowDebug = null) =>
        OpenForLanguage(L, libraries, allowDebug, taggedResults: false);

    internal static void OpenForLanguage(LuaState L, CameoLibraries libraries, bool? allowDebug, bool taggedResults)
    {
        bool hermetic = libraries == CameoLibraries.Hermetic;
        bool sandboxed = libraries == CameoLibraries.Sandboxed || hermetic;
        bool openDebug = allowDebug ?? !sandboxed;
        L.AllowDebug = openDebug;
        L.IsHermetic = hermetic;
        L.IsSandboxed = sandboxed;
        // Full engines install 105–125 globals and then extend several
        // modules. Reserve for the final profile without changing bare states.
        L.Globals.ReserveEmptyHash(libraries == CameoLibraries.Standard ? 64 : 128);
        L.LoadedModules.ReserveEmptyHash(libraries switch
        {
            CameoLibraries.Standard => 20,
            CameoLibraries.All => 42,
            _ => 32
        });
        L.Utf16Meta.ReserveEmptyHash(8);
        L.Utf8Meta.ReserveEmptyHash(4);
        L.BytesMeta.ReserveEmptyHash(4);
        L.RuneMeta.ReserveEmptyHash(4);
        BaseLib.Open(L, sandboxed, hermetic);
        CoroutineLib.Open(L);
        StringLib.Open(L);
        TableLib.Open(L);
        MathLib.Open(L, hermetic);
        BitLib.Open(L);
        BytesBufferLib.Open(L);
        TestLib.Open(L, hermetic);
        if (!hermetic) OsLib.Open(L, sandboxed);
        if (!sandboxed) IoLib.Open(L);
        Utf8Lib.Open(L);
        Utf16Lib.Open(L);
        if (openDebug) DebugLib.Open(L);
        bool allowFileIo = !sandboxed && libraries >= CameoLibraries.All;
        if (sandboxed || libraries >= CameoLibraries.Extended)
        {
            StringExtLib.Open(L);
            TableExtLib.Open(L);
            JsonLib.Open(L, allowFileIo);
            if (!hermetic) TimeLib.Open(L);
            RegexLib.Open(L);
            CodecLib.Open(L, hermetic, allowFileIo);
            L.FloatArrayMeta.ReserveEmptyHash(11);
            L.ListMeta.ReserveEmptyHash(8);
            L.DictMeta.ReserveEmptyHash(8);
            L.SetMeta.ReserveEmptyHash(9);
            FloatArrayLib.Open(L);
            QueryLib.Open(L, allowFileIo);
            CollectionsLib.Open(L);
        }
        if (hermetic)
        {
            TextToolsLib.Open(L); // pure csv / table.render / string.tr (fs is absent)
        }
        else if (sandboxed)
        {
            FutureLib.Open(L);
            ContextLib.Open(L);
            TextToolsLib.Open(L); // pure csv / table.render / string.tr (fs is absent)
        }
        else
        {
            if (libraries >= CameoLibraries.All)
            {
                FutureLib.Open(L);
                ContextLib.Open(L);
                AsyncIoLib.Open(L);
                FsLib.Open(L);
                DbLib.Open(L);
                CliLib.Open(L);
            }
            if (libraries >= CameoLibraries.Extended) TextToolsLib.Open(L); // adds to fs when fs is there
        }
        // Complete the language prelude before indexing. Workers need the same
        // names, including Future.result, but only one traversal of the tables.
        if (taggedResults)
        {
            ResultLib.Open(L);
            if (L.Globals.GetStr("Future").O is Table futures) FutureLib.EnableResults(futures);
        }
        // Include aliases in the compact snapshot. These are capacity hints,
        // never limits on additional registrations from a host.
        L.SnapshotStdlib(libraries switch
        {
            CameoLibraries.Standard => 280,
            CameoLibraries.All => 760,
            CameoLibraries.Sandboxed => 664,
            _ => 568
        });
    }
}
