using System.Buffers.Binary;
using System.Text;
using Cameo.Runtime;
using Cameo.Runtime.Vm;
using Cameo.Runtime.Compiler;
using Cameo.Runtime.Stdlib;
using Cameo.Runtime.Syntax;

namespace Cameo.Embed;

/// <summary>
/// Compiles and lowers a Cameo source program (or compiled <see cref="Proto"/>) into a
/// flat, CRC-32C-verified, ROM/hot-loadable <c>CEMB</c> v1 image for the static C++20
/// <c>Cameo.Embed</c> VM (no heap, no units, no dynamic dictionaries, integer-only by default).
/// </summary>
public static class EmbedCompiler
{
    private static readonly HashSet<string> FloatOnlyMathFields = new(StringComparer.Ordinal)
    {
        "pi", "huge",
        "sin", "cos", "tan", "asin", "acos", "atan",
        "sinh", "cosh", "tanh", "asinh", "acosh", "atanh",
        "exp", "log", "log2", "log10", "sqrt", "cbrt", "deg", "rad",
        "isnan", "isinf", "isfinite", "isclose",
    };

    private static readonly HashSet<string> AxiWriteFields = new(StringComparer.Ordinal)
    {
        "write8", "write16", "write32", "write64", "rmw32", "burst_write32",
    };

    private static readonly HashSet<string> PtrWriteMethods = new(StringComparer.Ordinal)
    {
        "write8", "write16", "write32", "write64",
        "write8_at", "write16_at", "write32_at", "write64_at", "rmw_bits32_at",
        "fill8", "copy_from",
    };

    private static readonly HashSet<string> PtrAllMethods = new(StringComparer.Ordinal)
    {
        "addr", "is_null", "is_aligned", "align_up", "add", "sub", "diff", "slice",
        "base", "len", "is_empty", "fill8", "crc32", "copy_from", "equals", "hexdump",
        "read8", "read16", "read32", "read64",
        "try_read8", "try_read16", "try_read32", "try_read64",
        "read8s", "read16s", "read32s",
        "try_read8s", "try_read16s", "try_read32s",
        "write8", "write16", "write32", "write64",
        "read8_at", "read16_at", "read32_at", "read64_at",
        "try_read8_at", "try_read16_at", "try_read32_at", "try_read64_at",
        "read8s_at", "read16s_at", "read32s_at",
        "try_read8s_at", "try_read16s_at", "try_read32s_at",
        "write8_at", "write16_at", "write32_at", "write64_at",
        "bits32_at", "rmw_bits32_at",
    };

    private static readonly Dictionary<string, (EmbedBuiltinId Id, bool IsWrite)> PeekPokeBuiltins = new(StringComparer.Ordinal)
    {
        ["peek8"] = (EmbedBuiltinId.Peek8, false),
        ["peek16"] = (EmbedBuiltinId.Peek16, false),
        ["peek32"] = (EmbedBuiltinId.Peek32, false),
        ["peek64"] = (EmbedBuiltinId.Peek64, false),
        ["peek8s"] = (EmbedBuiltinId.Peek8S, false),
        ["peek16s"] = (EmbedBuiltinId.Peek16S, false),
        ["peek32s"] = (EmbedBuiltinId.Peek32S, false),
        ["poke8"] = (EmbedBuiltinId.Poke8, true),
        ["poke16"] = (EmbedBuiltinId.Poke16, true),
        ["poke32"] = (EmbedBuiltinId.Poke32, true),
        ["poke64"] = (EmbedBuiltinId.Poke64, true),
    };

    private static readonly HashSet<string> DynamicListOnlyMethods = new(StringComparer.Ordinal)
    {
        "push", "pop", "insert", "remove", "clear", "extend", "reverse", "sort",
        "reversed", "sorted", "slice", "map", "filter", "flatMap", "reduce", "fold",
        "scan", "zip", "enumerate", "take", "skip", "chunk", "windowed", "distinct",
        "distinctBy", "groupBy", "sortBy", "minBy", "maxBy", "sumBy",
        "toDict", "toSet", "toTable", "clone", "parallelMap", "freeze", "isFrozen",
    };

    private static readonly HashSet<string> DisallowedEmbedGlobals = new(StringComparer.Ordinal)
    {
        "Dict", "List", "Set", "units", "SharpUnits", "safenum", "FloatArray",
        "io", "os", "fs", "aio", "db", "print", "require", "Future",
        "sandbox", "jit", "parallel", "json", "csv", "xml", "regex",
        "crypto", "utf16", "utf8", "bytes", "rune", "cli", "debug", "dofile", "loadfile", "load",
    };

    private sealed class CameoSourceLanguage : ISourceLanguage
    {
        public static CameoSourceLanguage Instance { get; } = new();
        public string Name => "Cameo";
        public string SourceExtension => ".cameo";
        public bool UsesTaggedResults => true;
        public Chunk Parse(string source, string fileName) => Parser.ParseCameo(source, fileName);
    }

    private sealed class CapturingCameoSourceLanguage(Chunk? linked) : ISourceLanguage
    {
        public Chunk? LastChunk { get; private set; }
        public string Name => "Cameo";
        public string SourceExtension => ".cameo";
        public bool UsesTaggedResults => true;
        public Chunk Parse(string source, string fileName) => LastChunk =
            linked != null && fileName == linked.FileName ? linked : Parser.ParseCameo(source, fileName);
    }

    private sealed class EmbedLoweredCameoSourceLanguage : ISourceLanguage
    {
        public static EmbedLoweredCameoSourceLanguage Instance { get; } = new();
        public string Name => "Cameo";
        public string SourceExtension => ".cameo";
        public bool UsesTaggedResults => true;
        public Chunk Parse(string source, string fileName)
        {
            Chunk chunk = Parser.ParseCameo(source, fileName);
            LowerReadonlyRecordsAndUnionsForEmbed(chunk);
            return chunk;
        }
    }

    private static void ConfigureEnginePreludes(
        ScriptEngine engine,
        EmbedCompileOptions options,
        string fileName,
        List<EmbedDiagnostic> diagnostics)
    {
        if (options.IncludePtrPrelude)
            engine.DeclareGlobal(EmbedPrelude.PtrDeclarationSource, "<embed-ptr-prelude>");
        if (options.IncludeAxiPrelude)
            engine.DeclareGlobal(EmbedPrelude.AxiDeclarationSource, "<embed-axi-prelude>");
        if (options.IncludeDbgPrelude)
            engine.DeclareGlobal(EmbedPrelude.DbgDeclarationSource, "<embed-dbg-prelude>");
        if (options.IncludeRtosPrelude)
            engine.DeclareGlobal(EmbedPrelude.RtosDeclarationSource, "<embed-rtos-prelude>");

        foreach (EmbedHostFunctionSpec host in options.HostFunctions)
        {
            if (string.IsNullOrWhiteSpace(host.Name))
            {
                diagnostics.Add(new("CAMEOEMB012", "Host function name must be non-empty", fileName));
                continue;
            }
            string sig = string.IsNullOrWhiteSpace(host.Signature)
                ? $"global {host.Name}: function(...: any): any"
                : host.Signature.TrimStart().StartsWith("global ", StringComparison.Ordinal)
                    ? host.Signature
                    : $"global {host.Name}: {host.Signature}";
            engine.DeclareGlobal(sig, $"<host:{host.Name}>");
        }
    }

    /// <summary>Parses, validates the embed profile, type-checks, compiles, and lowers Cameo source to a CEMB v1 image.</summary>
    public static EmbedCompileResult Compile(string source, string fileName = "program.cameo", EmbedCompileOptions? options = null)
        => CompileCore(source, fileName, options, null);

    // Only CompileFile authorizes build-time lookup beside an entry file.
    private static EmbedCompileResult CompileCore(string source, string fileName, EmbedCompileOptions? options, string? project)
    {
        ArgumentNullException.ThrowIfNull(source);
        options ??= new EmbedCompileOptions();
        Chunk? linked = null;

        var diagnostics = new List<EmbedDiagnostic>();
        bool hasReadonlyRecords = false;
        bool hasUnions = false;

        // 1. Parse AST first to reject dynamic dictionaries/maps, List literals, and disallowed types early.
        try
        {
            Chunk parsed = Parser.ParseCameo(source, fileName);
            if (project != null && parsed.Body.Stats.Any(s => s is CameoImportStat))
            {
                if (!options.TypeCheck)
                    return new(null, [new("CAMEOEMB013", "Static imports require type checking", fileName)]);
                StaticLibraries.Link(parsed, project, CameoSourceLanguage.Instance);
                linked = parsed;
            }
            (hasReadonlyRecords, hasUnions) = ValidateAstProfile(parsed, fileName, diagnostics);
        }
        catch (CameoSyntaxException ex)
        {
            Diagnostic d = ex.Diagnostic;
            return new(null, [new("CAMEOSYNTAX", d.Message, d.File, d.Line, d.Col)]);
        }
        catch (CameoCompileException ex)
        {
            foreach (Diagnostic d in ex.Diagnostics)
                diagnostics.Add(new("CAMEOSYNTAX", LuaText.Decode(d.Message), d.File, d.Line, d.Col));
            if (diagnostics.Count == 0)
                diagnostics.Add(new("CAMEOSYNTAX", ex.Message, fileName));
            return new(null, diagnostics);
        }

        if (hasUnions && !options.TypeCheck)
        {
            diagnostics.Add(new("CAMEOEMB001",
                "Scalar-payload 'union' lowering in Cameo.Embed requires static type-checking (TypeCheck = true)",
                fileName));
        }

        if (diagnostics.Count > 0)
            return new(null, diagnostics);

        var engineOptions = new CameoRuntimeOptions
        {
            TypeCheck = options.TypeCheck,
            Libraries = CameoLibraries.Hermetic,
            AllowDebug = false,
            FilePolicy = FilePolicy.DenyAll,
        };

        var captureLang = new CapturingCameoSourceLanguage(linked);
        using var engine = new ScriptEngine(engineOptions, captureLang);
        ConfigureEnginePreludes(engine, options, fileName, diagnostics);

        if (diagnostics.Count > 0)
            return new(null, diagnostics);

        if (options.TypeCheck)
        {
            IReadOnlyList<Diagnostic> checkDiags = engine.Check(source, fileName);
            foreach (Diagnostic d in checkDiags)
            {
                if (!d.IsWarning)
                    diagnostics.Add(new("CAMEOTYPE", LuaText.Decode(d.Message), d.File, d.Line, d.Col));
            }
            if (diagnostics.Count > 0)
                return new(null, diagnostics);
        }

        Proto proto;
        try
        {
            if (options.TypeCheck && captureLang.LastChunk is { } checkedChunk)
            {
                foreach (Stat s in checkedChunk.Body.Stats)
                    if (s is TypeDeclStat { Def: RecordTypeNode { CameoMetaMembers: { Count: > 0 } members } })
                        diagnostics.Add(new("CAMEOEMB001",
                            "Operators and computed properties of a record need a metatable and are excluded from Cameo.Embed; use a method",
                            fileName, members[0].Line, members[0].Col));
                if (diagnostics.Count > 0) return new(null, diagnostics);
                LowerReadonlyRecordsAndUnionsForEmbed(checkedChunk);
                proto = BytecodeCompiler.Compile(checkedChunk, intrinsics: true);
            }
            else if (hasReadonlyRecords)
            {
                using var compileEngine = new ScriptEngine(engineOptions, EmbedLoweredCameoSourceLanguage.Instance);
                ConfigureEnginePreludes(compileEngine, options, fileName, diagnostics);
                proto = compileEngine.Compile(source, fileName);
            }
            else
            {
                proto = engine.Compile(source, fileName);
            }
        }
        catch (CameoSyntaxException ex)
        {
            Diagnostic d = ex.Diagnostic;
            return new(null, [new("CAMEOSYNTAX", d.Message, d.File, d.Line, d.Col)]);
        }
        catch (CameoCompileException ex)
        {
            foreach (Diagnostic d in ex.Diagnostics)
                diagnostics.Add(new("CAMEOSYNTAX", LuaText.Decode(d.Message), d.File, d.Line, d.Col));
            if (diagnostics.Count == 0)
                diagnostics.Add(new("CAMEOSYNTAX", ex.Message, fileName));
            return new(null, diagnostics);
        }
        catch (Exception ex)
        {
            diagnostics.Add(new("CAMEOEMB099", ex.Message, fileName));
            return new(null, diagnostics);
        }

        return LowerProto(proto, fileName, options);
    }

    /// <summary>Compiles a Cameo source file on disk to a CEMB v1 binary image.</summary>
    public static EmbedCompileResult CompileFile(string path, EmbedCompileOptions? options = null)
    {
        if (!File.Exists(path))
            return new(null, [new("CAMEOEMB013", $"Source file not found: {path}", path)]);
        string source = File.ReadAllText(path, Encoding.UTF8);
        return CompileCore(source, path, options, Path.GetDirectoryName(Path.GetFullPath(path)));
    }

    /// <summary>Validates and lowers an already-compiled <see cref="Proto"/> tree to a CEMB v1 binary image.</summary>
    public static EmbedCompileResult LowerProto(Proto root, string sourceName = "program.cameo", EmbedCompileOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(root);
        options ??= new EmbedCompileOptions();

        var diagnostics = new List<EmbedDiagnostic>();

        if (BytecodeValidator.Validate(root) is { } validationError)
        {
            diagnostics.Add(new("CAMEOEMB000", $"Bytecode structural validation failed: {validationError}", sourceName));
            return new(null, diagnostics);
        }

        // Build custom host binding table
        var customHosts = new Dictionary<string, (ushort Id, byte Arity)>(StringComparer.Ordinal);
        var usedIds = new HashSet<ushort>();
        foreach (EmbedHostImport std in EmbedPrelude.StandardSyscalls)
            usedIds.Add(std.HostId);

        ushort nextCustomId = (ushort)EmbedStandardHostId.CustomBase;
        foreach (EmbedHostFunctionSpec spec in options.HostFunctions)
        {
            if (string.IsNullOrWhiteSpace(spec.Name))
            {
                diagnostics.Add(new("CAMEOEMB012", "Host function name must be non-empty", sourceName));
                continue;
            }
            if (spec.Name is "math" or "rtos" or "axi" or "dbg" or "ptr" or "Ptr" or "MemView" || PeekPokeBuiltins.ContainsKey(spec.Name))
            {
                diagnostics.Add(new("CAMEOEMB012", $"Host function name '{spec.Name}' collides with a built-in Cameo.Embed namespace or constructor", sourceName));
                continue;
            }
            ushort id;
            if (spec.ExplicitId is { } explicitId)
            {
                if (!usedIds.Add(explicitId))
                {
                    diagnostics.Add(new("CAMEOEMB012", $"Duplicate host syscall ID {explicitId} for '{spec.Name}'", sourceName));
                    continue;
                }
                id = explicitId;
            }
            else
            {
                while (usedIds.Contains(nextCustomId))
                    nextCustomId++;
                id = nextCustomId++;
                usedIds.Add(id);
            }
            if (!customHosts.TryAdd(spec.Name, (id, spec.Arity)))
                diagnostics.Add(new("CAMEOEMB012", $"Duplicate host function declaration '{spec.Name}'", sourceName));
        }
        if (diagnostics.Count > 0)
            return new(null, diagnostics);

        // Flatten prototypes in deterministic pre-order (root is always proto 0)
        var protos = new List<Proto>();
        var protoIndex = new Dictionary<Proto, int>(ReferenceEqualityComparer.Instance);
        void CollectProtos(Proto p)
        {
            protoIndex[p] = protos.Count;
            protos.Add(p);
            foreach (Proto child in p.Protos)
                CollectProtos(child);
        }
        CollectProtos(root);

        if (protos.Count > ushort.MaxValue)
        {
            diagnostics.Add(new("CAMEOEMB011", $"Too many function prototypes ({protos.Count} > {ushort.MaxValue})", sourceName));
            return new(null, diagnostics);
        }

        // Collect all script-defined globals (any global written via SetGlobal)
        var scriptGlobals = new List<string>();
        var scriptGlobalSlot = new Dictionary<string, ushort>(StringComparer.Ordinal);
        foreach (Proto p in protos)
        {
            for (int pc = 0; pc < p.Code.Length; pc++)
            {
                Instruction ins = p.At(pc);
                if (ins.Op == OpCode.SetGlobal)
                {
                    string name = LuaText.Decode(p.K[ins.B].AsString);
                    if (name is "math" or "rtos" or "axi" or "dbg" or "ptr" or "Ptr" or "MemView" || PeekPokeBuiltins.ContainsKey(name) || customHosts.ContainsKey(name))
                    {
                        diagnostics.Add(new("CAMEOEMB008",
                            $"Cannot assign to reserved namespace or host binding '{name}'",
                            sourceName, p.LineOf(pc)));
                        continue;
                    }
                    if (!scriptGlobalSlot.ContainsKey(name))
                    {
                        if (scriptGlobals.Count >= short.MaxValue)
                        {
                            diagnostics.Add(new("CAMEOEMB011", "Too many script globals for static Cameo.Embed profile", sourceName, p.LineOf(pc)));
                            continue;
                        }
                        scriptGlobalSlot[name] = (ushort)scriptGlobals.Count;
                        scriptGlobals.Add(name);
                    }
                }
            }
        }

        // String pool (interned UTF-8 bytes)
        var stringList = new List<byte[]>();
        var stringIds = new Dictionary<string, ushort>(StringComparer.Ordinal);
        ushort InternString(string s)
        {
            if (stringIds.TryGetValue(s, out ushort existing))
                return existing;
            byte[] utf8 = Encoding.UTF8.GetBytes(s);
            ushort id = (ushort)stringList.Count;
            stringList.Add(utf8);
            stringIds[s] = id;
            return id;
        }
        ushort InternVmString(string vmRaw)
        {
            string decoded = LuaText.Decode(vmRaw);
            if (stringIds.TryGetValue(decoded, out ushort existing))
                return existing;
            byte[] raw = new byte[vmRaw.Length];
            for (int i = 0; i < vmRaw.Length; i++)
                raw[i] = (byte)vmRaw[i];
            ushort id = (ushort)stringList.Count;
            stringList.Add(raw);
            stringIds[decoded] = id;
            return id;
        }

        var flags = EmbedImageFlags.None;
        var flatProtos = new List<LoweredProto>(protos.Count);
        var protoDebugMaps = new List<EmbedProtoDebugMap>(protos.Count);
        var flatConsts = new List<LoweredConst>();
        var flatCode = new List<LoweredInstr>();
        var flatUpvals = new List<LoweredUpval>();
        var importedHosts = new SortedDictionary<ushort, EmbedHostImport>();

        int reqBoxes = 0;
        int reqClosures = 1; // root chunk closure
        int reqRecords = 0;
        int reqRecordSlots = 0;
        int maxProtoStack = 0;
        int secondMaxProtoStack = 0;

        for (int pid = 0; pid < protos.Count; pid++)
        {
            Proto p = protos[pid];
            if (p.NumParams > byte.MaxValue || p.MaxStack > byte.MaxValue)
            {
                diagnostics.Add(new("CAMEOEMB011",
                    $"Function '{p.Name}' exceeds static register/parameter limit (params={p.NumParams}, maxStack={p.MaxStack}, limit=255)",
                    sourceName, p.LineDefined));
                continue;
            }
            if (p.IsVarArg && pid != 0)
            {
                diagnostics.Add(new("CAMEOEMB003",
                    $"Variadic function '{p.Name}' is not allowed in Cameo.Embed",
                    sourceName, p.LineDefined));
                continue;
            }

            if (p.MaxStack >= maxProtoStack)
            {
                secondMaxProtoStack = maxProtoStack;
                maxProtoStack = p.MaxStack;
            }
            else if (p.MaxStack > secondMaxProtoStack)
            {
                secondMaxProtoStack = p.MaxStack;
            }

            int constOffset = flatConsts.Count;
            var localConsts = new List<LoweredConst>(p.K.Length);
            for (int ki = 0; ki < p.K.Length; ki++)
            {
                Value kv = p.K[ki];
                switch (kv.Kind)
                {
                    case ValueKind.Nil:
                        localConsts.Add(new(EmbedConstKind.Nil, 0));
                        break;
                    case ValueKind.Boolean:
                        localConsts.Add(new(EmbedConstKind.Bool, kv.I != 0 ? 1UL : 0UL));
                        break;
                    case ValueKind.Integer:
                        localConsts.Add(new(EmbedConstKind.Int, unchecked((ulong)kv.I)));
                        break;
                    case ValueKind.Float:
                        if (!options.AllowFloats)
                        {
                            diagnostics.Add(new("CAMEOEMB014",
                                $"Floating-point constant in '{p.Name}' rejected in integer-only mode (pass --floats / AllowFloats=true to enable)",
                                sourceName, p.LineDefined));
                        }
                        flags |= EmbedImageFlags.HasFloat;
                        localConsts.Add(new(EmbedConstKind.Float, unchecked((ulong)BitConverter.DoubleToInt64Bits(kv.N))));
                        break;
                    case ValueKind.String:
                        ushort sid = InternVmString(kv.AsString);
                        localConsts.Add(new(EmbedConstKind.String, sid));
                        break;
                    default:
                        diagnostics.Add(new("CAMEOEMB015",
                            $"Unsupported constant kind '{kv.Kind}' in '{p.Name}'",
                            sourceName, p.LineDefined));
                        break;
                }
            }

            int AddIntConst(long val)
            {
                int idx = localConsts.Count;
                localConsts.Add(new(EmbedConstKind.Int, unchecked((ulong)val)));
                return idx;
            }

            int upvalOffset = flatUpvals.Count;
            if (p.Upvals.Length > 0)
            {
                if (!options.AllowClosures)
                {
                    diagnostics.Add(new("CAMEOEMB009",
                        $"Closure captures in '{p.Name}' rejected because AllowClosures=false",
                        sourceName, p.LineDefined));
                }
                flags |= EmbedImageFlags.HasClosures;
                foreach (UpvalDesc u in p.Upvals)
                {
                    if (u.Index < 0 || u.Index > byte.MaxValue)
                        diagnostics.Add(new("CAMEOEMB011", $"Upvalue index {u.Index} out of static range", sourceName, p.LineDefined));
                    flatUpvals.Add(new(u.FromParentRegister ? (byte)1 : (byte)0, (byte)u.Index));
                }
            }

            int codeOffset = flatCode.Count;
            for (int pc = 0; pc < p.Code.Length; pc++)
            {
                Instruction ins = p.At(pc);
                int line = p.LineOf(pc);

                if (ins.Op != OpCode.LoadInt &&
                    (!FitsInt16(ins.A) || !FitsInt16(ins.B) || !FitsInt16(ins.C)))
                {
                    diagnostics.Add(new("CAMEOEMB011",
                        $"Instruction {ins} at pc {pc} exceeds 16-bit operand range",
                        sourceName, line));
                    continue;
                }

                switch (ins.Op)
                {
                    case OpCode.Move: flatCode.Add(new(EmbedOpCode.Move, ins.A, ins.B, ins.C)); break;
                    case OpCode.LoadK: flatCode.Add(new(EmbedOpCode.LoadK, ins.A, ins.B, 0)); break;
                    case OpCode.LoadNil: flatCode.Add(new(EmbedOpCode.LoadNil, ins.A, ins.B, 0)); break;
                    case OpCode.LoadBool: flatCode.Add(new(EmbedOpCode.LoadBool, ins.A, ins.B, ins.C)); break;
                    case OpCode.LoadInt:
                        if (FitsInt16(ins.B))
                        {
                            flatCode.Add(new(EmbedOpCode.LoadInt, ins.A, ins.B, 0));
                        }
                        else
                        {
                            int kIdx = AddIntConst(ins.B);
                            if (!FitsInt16(kIdx))
                                diagnostics.Add(new("CAMEOEMB011", "Constant pool overflow promoting LoadInt", sourceName, line));
                            else
                                flatCode.Add(new(EmbedOpCode.LoadK, ins.A, kIdx, 0));
                        }
                        break;

                    case OpCode.GetUpval:
                        if (!options.AllowClosures)
                            diagnostics.Add(new("CAMEOEMB009", "Upvalues are disabled in this Cameo.Embed profile", sourceName, line));
                        flags |= EmbedImageFlags.HasClosures;
                        flatCode.Add(new(EmbedOpCode.GetUpval, ins.A, ins.B, 0));
                        break;
                    case OpCode.SetUpval:
                        if (!options.AllowClosures)
                            diagnostics.Add(new("CAMEOEMB009", "Upvalues are disabled in this Cameo.Embed profile", sourceName, line));
                        flags |= EmbedImageFlags.HasClosures;
                        flatCode.Add(new(EmbedOpCode.SetUpval, ins.A, ins.B, 0));
                        break;
                    case OpCode.NewBox:
                        if (!options.AllowClosures)
                            diagnostics.Add(new("CAMEOEMB009", "Captured locals (NewBox) are disabled in this Cameo.Embed profile", sourceName, line));
                        else if (options.BootOnlyClosures && pid != 0)
                            diagnostics.Add(new("CAMEOEMB010", $"Function '{p.Name}' allocates a capture box outside boot initialization", sourceName, line));
                        flags |= EmbedImageFlags.HasClosures;
                        reqBoxes++;
                        flatCode.Add(new(EmbedOpCode.NewBox, ins.A, 0, 0));
                        break;
                    case OpCode.GetBox:
                        flatCode.Add(new(EmbedOpCode.GetBox, ins.A, ins.B, 0));
                        break;
                    case OpCode.SetBox:
                        flatCode.Add(new(EmbedOpCode.SetBox, ins.A, ins.B, 0));
                        break;

                    case OpCode.GetGlobal:
                    {
                        string gname = LuaText.Decode(p.K[ins.B].AsString);
                        string? nextField = PeekNextGetField(p, pc, ins.A);
                        if (gname == "math")
                        {
                            if (!options.AllowMath)
                                diagnostics.Add(new("CAMEOEMB016", "Global 'math' is disabled because AllowMath=false", sourceName, line));
                            if (nextField is not null && !options.AllowFloats && FloatOnlyMathFields.Contains(nextField))
                            {
                                diagnostics.Add(new("CAMEOEMB014",
                                    $"Floating-point math member 'math.{nextField}' rejected in integer-only mode (pass --floats to enable)",
                                    sourceName, line));
                            }
                            flags |= EmbedImageFlags.HasMath;
                            flatCode.Add(new(EmbedOpCode.LoadNamespace, ins.A, (int)EmbedNamespaceId.Math, 0));
                        }
                        else if (gname == "ptr")
                        {
                            if (!options.IncludePtrPrelude)
                                diagnostics.Add(new("CAMEOEMB001", "Global 'ptr' is not enabled in this Cameo.Embed profile", sourceName, line));
                            flags |= EmbedImageFlags.HasPointers;
                            flatCode.Add(new(EmbedOpCode.LoadBuiltin, ins.A, (int)EmbedBuiltinId.PtrOf, 0));
                        }
                        else if (gname == "Ptr")
                        {
                            if (!options.IncludePtrPrelude)
                                diagnostics.Add(new("CAMEOEMB001", "Global 'Ptr' is not enabled in this Cameo.Embed profile", sourceName, line));
                            flags |= EmbedImageFlags.HasPointers;
                            flatCode.Add(new(EmbedOpCode.LoadNamespace, ins.A, (int)EmbedNamespaceId.Ptr, 0));
                        }
                        else if (gname == "MemView")
                        {
                            if (!options.IncludePtrPrelude)
                                diagnostics.Add(new("CAMEOEMB001", "Global 'MemView' is not enabled in this Cameo.Embed profile", sourceName, line));
                            flags |= EmbedImageFlags.HasPointers;
                            flatCode.Add(new(EmbedOpCode.LoadNamespace, ins.A, (int)EmbedNamespaceId.MemView, 0));
                        }
                        else if (PeekPokeBuiltins.TryGetValue(gname, out var pp))
                        {
                            if (!options.IncludePtrPrelude)
                                diagnostics.Add(new("CAMEOEMB001", $"Global '{gname}' is not enabled in this Cameo.Embed profile", sourceName, line));
                            flags |= EmbedImageFlags.HasPointers;
                            if (pp.IsWrite)
                            {
                                flags |= EmbedImageFlags.HasMemWrite;
                                if (!options.AllowMemWrites)
                                {
                                    diagnostics.Add(new("CAMEOEMB019",
                                        $"Memory write builtin '{gname}' rejected because AllowMemWrites=false (--read-only)",
                                        sourceName, line));
                                }
                            }
                            flatCode.Add(new(EmbedOpCode.LoadBuiltin, ins.A, (int)pp.Id, 0));
                        }
                        else if (gname == "axi")
                        {
                            if (!options.IncludeAxiPrelude)
                                diagnostics.Add(new("CAMEOEMB001", "Global 'axi' is not enabled in this Cameo.Embed profile", sourceName, line));
                            flags |= EmbedImageFlags.HasAxi;
                            if (nextField is not null && AxiWriteFields.Contains(nextField))
                            {
                                flags |= EmbedImageFlags.HasMemWrite;
                                if (!options.AllowMemWrites)
                                {
                                    diagnostics.Add(new("CAMEOEMB019",
                                        $"AXI write operation 'axi.{nextField}' rejected because AllowMemWrites=false (--read-only)",
                                        sourceName, line));
                                }
                            }
                            flatCode.Add(new(EmbedOpCode.LoadNamespace, ins.A, (int)EmbedNamespaceId.Axi, 0));
                        }
                        else if (gname == "dbg")
                        {
                            if (!options.IncludeDbgPrelude)
                                diagnostics.Add(new("CAMEOEMB001", "Global 'dbg' is not enabled in this Cameo.Embed profile", sourceName, line));
                            flags |= EmbedImageFlags.HasDbg;
                            if (nextField is not null)
                                TrackStandardHost(importedHosts, "dbg." + nextField);
                            flatCode.Add(new(EmbedOpCode.LoadNamespace, ins.A, (int)EmbedNamespaceId.Dbg, 0));
                        }
                        else if (gname == "rtos")
                        {
                            if (!options.IncludeRtosPrelude)
                                diagnostics.Add(new("CAMEOEMB001", "Global 'rtos' is not enabled in this Cameo.Embed profile", sourceName, line));
                            flags |= EmbedImageFlags.HasRtosSyscalls;
                            if (nextField is not null)
                                TrackStandardHost(importedHosts, "rtos." + nextField);
                            flatCode.Add(new(EmbedOpCode.LoadNamespace, ins.A, (int)EmbedNamespaceId.Rtos, 0));
                        }
                        else if (gname == "string")
                        {
                            flatCode.Add(new(EmbedOpCode.LoadNamespace, ins.A, (int)EmbedNamespaceId.String, 0));
                        }
                        else if (customHosts.TryGetValue(gname, out var custom))
                        {
                            importedHosts[custom.Id] = new EmbedHostImport(custom.Id, gname, custom.Arity);
                            flatCode.Add(new(EmbedOpCode.LoadHostFn, ins.A, custom.Id, 0));
                        }
                        else if (scriptGlobalSlot.TryGetValue(gname, out ushort slot))
                        {
                            flatCode.Add(new(EmbedOpCode.GetGlobalSlot, ins.A, slot, 0));
                        }
                        else
                        {
                            string hint = gname switch
                            {
                                "units" or "SharpUnits" => $"Global '{gname}' (physical units) is excluded from Cameo.Embed; use integer/scaled values and dbg/axi helpers",
                                "Dict" => "Global 'Dict' (dynamic hash dictionary) is excluded from Cameo.Embed; use fixed braced records or integer-indexed arrays",
                                "List" => "Global 'List' requires dynamic heap allocation and is excluded from Cameo.Embed; use fixed array literals { ... }",
                                "safenum" or "FloatArray" => $"Global '{gname}' is excluded from Cameo.Embed; use native 64-bit integers and static scratch buffers",
                                _ => $"Global '{gname}' is not available in the Cameo.Embed static profile (declare it as a host function or avoid host-OS libraries)",
                            };
                            diagnostics.Add(new("CAMEOEMB001", hint, sourceName, line));
                        }
                        break;
                    }
                    case OpCode.SetGlobal:
                    {
                        string gname = LuaText.Decode(p.K[ins.B].AsString);
                        if (scriptGlobalSlot.TryGetValue(gname, out ushort slot))
                            flatCode.Add(new(EmbedOpCode.SetGlobalSlot, ins.A, slot, 0));
                        break;
                    }

                    case OpCode.NewTable:
                        if (!options.AllowRecordsAndArrays)
                            diagnostics.Add(new("CAMEOEMB017", $"Record/array allocation in '{p.Name}' rejected because AllowRecordsAndArrays=false", sourceName, line));
                        flags |= EmbedImageFlags.HasRecordsOrArrays;
                        reqRecords++;
                        reqRecordSlots += Math.Max(4, ins.B + ins.C);
                        flatCode.Add(new(EmbedOpCode.NewTable, ins.A, ins.B, ins.C));
                        break;
                    case OpCode.GetTable:
                        flatCode.Add(new(EmbedOpCode.GetTable, ins.A, ins.B, ins.C));
                        break;
                    case OpCode.GetField:
                        flatCode.Add(new(EmbedOpCode.GetField, ins.A, ins.B, ins.C));
                        break;
                    case OpCode.SetTable:
                        if (!options.AllowRecordsAndArrays)
                            diagnostics.Add(new("CAMEOEMB017", $"Array mutation in '{p.Name}' rejected because AllowRecordsAndArrays=false", sourceName, line));
                        if (ins.B < 0)
                        {
                            Value keyConst = p.K[~ins.B];
                            if (keyConst.Kind != ValueKind.Integer)
                            {
                                diagnostics.Add(new("CAMEOEMB018",
                                    "Dynamic non-integer dictionary key assignment is disallowed in Cameo.Embed; use fixed braced records or integer-indexed arrays",
                                    sourceName, line));
                            }
                        }
                        flags |= EmbedImageFlags.HasRecordsOrArrays;
                        flatCode.Add(new(EmbedOpCode.SetTable, ins.A, ins.B, ins.C));
                        break;
                    case OpCode.SetField:
                        if (!options.AllowRecordsAndArrays)
                            diagnostics.Add(new("CAMEOEMB017", $"Record field mutation in '{p.Name}' rejected because AllowRecordsAndArrays=false", sourceName, line));
                        flags |= EmbedImageFlags.HasRecordsOrArrays;
                        flatCode.Add(new(EmbedOpCode.SetField, ins.A, ins.B, ins.C));
                        break;
                    case OpCode.Self:
                    {
                        if (ins.C >= 0 && ins.C < p.K.Length && p.K[ins.C].Kind == ValueKind.String)
                        {
                            string mname = LuaText.Decode(p.K[ins.C].AsString);
                            if (DynamicListOnlyMethods.Contains(mname) && !PtrAllMethods.Contains(mname))
                            {
                                diagnostics.Add(new("CAMEOEMB001",
                                    $"Dynamic List method '.{mname}()' requires heap allocation and is excluded from Cameo.Embed; use fixed 0-based arrays '[...]' with indexing and '.len()'",
                                    sourceName, line));
                            }
                            if (PtrAllMethods.Contains(mname))
                                flags |= EmbedImageFlags.HasPointers;
                            if (PtrWriteMethods.Contains(mname))
                            {
                                flags |= EmbedImageFlags.HasMemWrite;
                                if (!options.AllowMemWrites)
                                {
                                    diagnostics.Add(new("CAMEOEMB019",
                                        $"Pointer write method '.{mname}()' rejected because AllowMemWrites=false (--read-only)",
                                        sourceName, line));
                                }
                            }
                        }
                        flatCode.Add(new(EmbedOpCode.Self, ins.A, ins.B, ins.C));
                        break;
                    }
                    case OpCode.SetList:
                        if (!options.AllowRecordsAndArrays)
                            diagnostics.Add(new("CAMEOEMB017", $"Array literal in '{p.Name}' rejected because AllowRecordsAndArrays=false", sourceName, line));
                        flags |= EmbedImageFlags.HasRecordsOrArrays;
                        reqRecordSlots += ins.B > 0 ? ins.B : 4;
                        flatCode.Add(new(EmbedOpCode.SetList, ins.A, ins.B, ins.C));
                        break;

                    case OpCode.Add: flatCode.Add(new(EmbedOpCode.Add, ins.A, ins.B, ins.C)); break;
                    case OpCode.Sub: flatCode.Add(new(EmbedOpCode.Sub, ins.A, ins.B, ins.C)); break;
                    case OpCode.Mul: flatCode.Add(new(EmbedOpCode.Mul, ins.A, ins.B, ins.C)); break;
                    case OpCode.Div:
                        if (!options.AllowFloats)
                            diagnostics.Add(new("CAMEOEMB014", "Floating-point division '/' rejected in integer-only mode (use '//' for integer floor division or pass --floats)", sourceName, line));
                        flags |= EmbedImageFlags.HasFloat;
                        flatCode.Add(new(EmbedOpCode.Div, ins.A, ins.B, ins.C));
                        break;
                    case OpCode.Mod: flatCode.Add(new(EmbedOpCode.Mod, ins.A, ins.B, ins.C)); break;
                    case OpCode.Pow:
                        if (!options.AllowFloats)
                            diagnostics.Add(new("CAMEOEMB014", "Power operator '^' rejected in integer-only mode (pass --floats to enable)", sourceName, line));
                        flags |= EmbedImageFlags.HasFloat | EmbedImageFlags.HasMath;
                        flatCode.Add(new(EmbedOpCode.Pow, ins.A, ins.B, ins.C));
                        break;
                    case OpCode.IDiv: flatCode.Add(new(EmbedOpCode.IDiv, ins.A, ins.B, ins.C)); break;
                    case OpCode.BAnd: flatCode.Add(new(EmbedOpCode.BAnd, ins.A, ins.B, ins.C)); break;
                    case OpCode.BOr: flatCode.Add(new(EmbedOpCode.BOr, ins.A, ins.B, ins.C)); break;
                    case OpCode.BXor: flatCode.Add(new(EmbedOpCode.BXor, ins.A, ins.B, ins.C)); break;
                    case OpCode.Shl: flatCode.Add(new(EmbedOpCode.Shl, ins.A, ins.B, ins.C)); break;
                    case OpCode.Shr: flatCode.Add(new(EmbedOpCode.Shr, ins.A, ins.B, ins.C)); break;
                    case OpCode.AShr: flatCode.Add(new(EmbedOpCode.AShr, ins.A, ins.B, ins.C)); break;
                    case OpCode.Unm: flatCode.Add(new(EmbedOpCode.Unm, ins.A, ins.B, 0)); break;
                    case OpCode.Not: flatCode.Add(new(EmbedOpCode.Not, ins.A, ins.B, 0)); break;
                    case OpCode.Len: flatCode.Add(new(EmbedOpCode.Len, ins.A, ins.B, 0)); break;
                    case OpCode.BNot: flatCode.Add(new(EmbedOpCode.BNot, ins.A, ins.B, 0)); break;

                    case OpCode.Jmp: flatCode.Add(new(EmbedOpCode.Jmp, 0, ins.B, 0)); break;
                    case OpCode.JmpIf: flatCode.Add(new(EmbedOpCode.JmpIf, ins.A, ins.B, 0)); break;
                    case OpCode.JmpIfNot: flatCode.Add(new(EmbedOpCode.JmpIfNot, ins.A, ins.B, 0)); break;
                    case OpCode.Eq: flatCode.Add(new(EmbedOpCode.Eq, ins.A, ins.B, ins.C)); break;
                    case OpCode.Lt: flatCode.Add(new(EmbedOpCode.Lt, ins.A, ins.B, ins.C)); break;
                    case OpCode.Le: flatCode.Add(new(EmbedOpCode.Le, ins.A, ins.B, ins.C)); break;

                    case OpCode.Call: flatCode.Add(new(EmbedOpCode.Call, ins.A, ins.B, ins.C)); break;
                    case OpCode.TailCall: flatCode.Add(new(EmbedOpCode.TailCall, ins.A, ins.B, 0)); break;
                    case OpCode.Return: flatCode.Add(new(EmbedOpCode.Return, ins.A, ins.B, 0)); break;
                    case OpCode.ForPrep: flatCode.Add(new(EmbedOpCode.ForPrep, ins.A, ins.B, 0)); break;
                    case OpCode.ForLoop: flatCode.Add(new(EmbedOpCode.ForLoop, ins.A, ins.B, 0)); break;

                    case OpCode.Closure:
                    {
                        Proto child = p.Protos[ins.B];
                        int childId = protoIndex[child];
                        if (child.Upvals.Length > 0 && !options.AllowClosures)
                            diagnostics.Add(new("CAMEOEMB009", $"Closure '{child.Name}' requires captures, which are disabled", sourceName, line));
                        if (options.BootOnlyClosures && pid != 0)
                            diagnostics.Add(new("CAMEOEMB010", $"Function '{p.Name}' creates a closure outside boot initialization", sourceName, line));
                        if (child.Upvals.Length > 0)
                            flags |= EmbedImageFlags.HasClosures;
                        reqClosures++;
                        flatCode.Add(new(EmbedOpCode.Closure, ins.A, childId, 0));
                        break;
                    }

                    case OpCode.IsKind:
                        flatCode.Add(new(EmbedOpCode.IsKind, ins.A, ins.B, ins.C));
                        break;

                    case OpCode.MathFn:
                        if (!options.AllowFloats || !options.AllowMath)
                            diagnostics.Add(new("CAMEOEMB016", "Transcendental math intrinsic rejected by Cameo.Embed profile (requires --floats and AllowMath=true)", sourceName, line));
                        flags |= EmbedImageFlags.HasFloat | EmbedImageFlags.HasMath;
                        flatCode.Add(new(EmbedOpCode.MathFn, ins.A, ins.B, ins.C));
                        break;

                    case OpCode.Concat:
                        diagnostics.Add(new("CAMEOEMB002",
                            "Dynamic string concatenation ('..' / interpolation) allocates heap memory and is disallowed in Cameo.Embed; use rtos.log / dbg.log_hex",
                            sourceName, line));
                        break;
                    case OpCode.VarArg:
                        diagnostics.Add(new("CAMEOEMB003",
                            "Dynamic varargs ('...') are disallowed in Cameo.Embed",
                            sourceName, line));
                        break;
                    case OpCode.TForCall:
                    case OpCode.TForLoop:
                        diagnostics.Add(new("CAMEOEMB004",
                            "Generic iterators ('for x in ...') are disallowed in Cameo.Embed; use numeric 'for i = 1, n' loops",
                            sourceName, line));
                        break;
                    case OpCode.Tbc:
                    case OpCode.Close:
                        diagnostics.Add(new("CAMEOEMB005",
                            "To-be-closed resources ('using' / '<close>') are disallowed in Cameo.Embed",
                            sourceName, line));
                        break;
                    case OpCode.PrepareDotCall:
                        diagnostics.Add(new("CAMEOEMB006",
                            "Unchecked dynamic dot-call dispatch is disallowed in Cameo.Embed; annotate receiver types",
                            sourceName, line));
                        break;
                    default:
                        diagnostics.Add(new("CAMEOEMB007",
                            $"Opcode '{ins.Op}' is not supported by the Cameo.Embed static VM",
                            sourceName, line));
                        break;
                }
            }

            flatConsts.AddRange(localConsts);
            ushort nameStrId = string.IsNullOrEmpty(p.Name) || p.Name == "?"
                ? (ushort)0xFFFF
                : InternString(p.Name);

            int emittedCount = flatCode.Count - codeOffset;
            var pcToLine = new int[emittedCount];
            for (int k = 0; k < emittedCount; k++)
                pcToLine[k] = k < p.Lines.Length ? p.Lines[k] : p.LineDefined;
            protoDebugMaps.Add(new EmbedProtoDebugMap(
                pid,
                string.IsNullOrEmpty(p.Name) || p.Name == "?" ? (pid == 0 ? "<main>" : $"proto_{pid}") : p.Name,
                pcToLine));

            flatProtos.Add(new LoweredProto(
                CodeOffset: (uint)codeOffset,
                CodeCount: (uint)emittedCount,
                ConstOffset: (uint)constOffset,
                ConstCount: (ushort)localConsts.Count,
                UpvalOffset: (ushort)upvalOffset,
                UpvalCount: (ushort)p.Upvals.Length,
                NameStringId: nameStrId,
                NumParams: (byte)p.NumParams,
                MaxStack: (byte)p.MaxStack,
                Flags: p.IsCameoMethod ? (byte)1 : (byte)0));
        }

        if (diagnostics.Count > 0)
            return new(null, diagnostics);

        // Intern global & host names
        var globalDescs = new List<(ushort NameStrId, ushort Slot)>(scriptGlobals.Count);
        for (int gi = 0; gi < scriptGlobals.Count; gi++)
            globalDescs.Add((InternString(scriptGlobals[gi]), (ushort)gi));

        var hostList = importedHosts.Values.ToList();
        var hostDescs = new List<(ushort HostId, ushort NameStrId, byte Arity)>(hostList.Count);
        foreach (EmbedHostImport hi in hostList)
            hostDescs.Add((hi.HostId, InternString(hi.Name), hi.Arity));

        // Build contiguous NUL-terminated string data blob
        var stringOffsets = new uint[stringList.Count];
        var stringHashes = new uint[stringList.Count];
        using var stringBlob = new MemoryStream();
        for (int si = 0; si < stringList.Count; si++)
        {
            stringOffsets[si] = (uint)stringBlob.Length;
            byte[] bytes = stringList[si];
            stringHashes[si] = EmbedBinaryFormat.Fnv1a32(bytes);
            stringBlob.Write(bytes);
            stringBlob.WriteByte(0); // NUL terminator for zero-copy C/NexRT Logger interop
        }
        byte[] stringData = stringBlob.ToArray();

        static int Align8(int v) => (v + 7) & ~7;

        int protosOffset = EmbedBinaryFormat.HeaderSize;
        int constsOffset = Align8(protosOffset + flatProtos.Count * EmbedBinaryFormat.ProtoDescSize);
        int codeOffsetBytes = Align8(constsOffset + flatConsts.Count * EmbedBinaryFormat.ConstDescSize);
        int upvalsOffset = Align8(codeOffsetBytes + flatCode.Count * EmbedBinaryFormat.InstructionSize);
        int globalsOffset = Align8(upvalsOffset + flatUpvals.Count * EmbedBinaryFormat.UpvalDescSize);
        int hostsOffset = Align8(globalsOffset + globalDescs.Count * EmbedBinaryFormat.GlobalDescSize);
        int stringsOffset = Align8(hostsOffset + hostDescs.Count * EmbedBinaryFormat.HostImportDescSize);
        int stringDataOffset = Align8(stringsOffset + stringList.Count * EmbedBinaryFormat.StringDescSize);
        int totalSize = Align8(stringDataOffset + stringData.Length);

        int reqStackSlots = Math.Max(32, maxProtoStack + secondMaxProtoStack + 16);
        int reqFrames = Math.Clamp(flatProtos.Count + 2, 4, 64);

        byte[] image = new byte[totalSize];
        Span<byte> buf = image;

        // Write 80-byte CEMB header
        BinaryPrimitives.WriteUInt32LittleEndian(buf[0..4], EmbedBinaryFormat.Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(buf[4..6], EmbedBinaryFormat.Version);
        BinaryPrimitives.WriteUInt16LittleEndian(buf[6..8], (ushort)flags);
        BinaryPrimitives.WriteUInt32LittleEndian(buf[8..12], (uint)totalSize);
        // CRC-32C sealed below at offset 12..16
        BinaryPrimitives.WriteUInt16LittleEndian(buf[16..18], (ushort)flatProtos.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(buf[18..20], (ushort)flatConsts.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(buf[20..24], (uint)flatCode.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(buf[24..26], (ushort)flatUpvals.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(buf[26..28], (ushort)globalDescs.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(buf[28..30], (ushort)hostDescs.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(buf[30..32], (ushort)stringList.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(buf[32..34], (ushort)Math.Min(ushort.MaxValue, reqStackSlots));
        BinaryPrimitives.WriteUInt16LittleEndian(buf[34..36], (ushort)reqFrames);
        BinaryPrimitives.WriteUInt16LittleEndian(buf[36..38], (ushort)Math.Min(ushort.MaxValue, reqBoxes));
        BinaryPrimitives.WriteUInt16LittleEndian(buf[38..40], (ushort)Math.Min(ushort.MaxValue, reqClosures));
        BinaryPrimitives.WriteUInt16LittleEndian(buf[40..42], (ushort)Math.Min(ushort.MaxValue, reqRecords));
        BinaryPrimitives.WriteUInt16LittleEndian(buf[42..44], (ushort)Math.Min(ushort.MaxValue, reqRecordSlots));
        BinaryPrimitives.WriteUInt32LittleEndian(buf[44..48], (uint)protosOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(buf[48..52], (uint)constsOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(buf[52..56], (uint)codeOffsetBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(buf[56..60], (uint)upvalsOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(buf[60..64], (uint)globalsOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(buf[64..68], (uint)hostsOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(buf[68..72], (uint)stringsOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(buf[72..76], (uint)stringDataOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(buf[76..80], (uint)stringData.Length);

        // Write ProtoDesc[]
        int pos = protosOffset;
        foreach (LoweredProto lp in flatProtos)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buf[pos..(pos + 4)], lp.CodeOffset);
            BinaryPrimitives.WriteUInt32LittleEndian(buf[(pos + 4)..(pos + 8)], lp.CodeCount);
            BinaryPrimitives.WriteUInt32LittleEndian(buf[(pos + 8)..(pos + 12)], lp.ConstOffset);
            BinaryPrimitives.WriteUInt16LittleEndian(buf[(pos + 12)..(pos + 14)], lp.ConstCount);
            BinaryPrimitives.WriteUInt16LittleEndian(buf[(pos + 14)..(pos + 16)], lp.UpvalOffset);
            BinaryPrimitives.WriteUInt16LittleEndian(buf[(pos + 16)..(pos + 18)], lp.UpvalCount);
            BinaryPrimitives.WriteUInt16LittleEndian(buf[(pos + 18)..(pos + 20)], lp.NameStringId);
            buf[pos + 20] = lp.NumParams;
            buf[pos + 21] = lp.MaxStack;
            buf[pos + 22] = lp.Flags;
            buf[pos + 23] = 0;
            pos += EmbedBinaryFormat.ProtoDescSize;
        }

        // Write ConstDesc[]
        pos = constsOffset;
        foreach (LoweredConst lc in flatConsts)
        {
            buf[pos] = (byte)lc.Kind;
            BinaryPrimitives.WriteUInt64LittleEndian(buf[(pos + 8)..(pos + 16)], lc.Payload);
            pos += EmbedBinaryFormat.ConstDescSize;
        }

        // Write Instr[]
        pos = codeOffsetBytes;
        foreach (LoweredInstr li in flatCode)
        {
            buf[pos] = (byte)li.Op;
            buf[pos + 1] = 0;
            BinaryPrimitives.WriteInt16LittleEndian(buf[(pos + 2)..(pos + 4)], (short)li.A);
            BinaryPrimitives.WriteInt16LittleEndian(buf[(pos + 4)..(pos + 6)], (short)li.B);
            BinaryPrimitives.WriteInt16LittleEndian(buf[(pos + 6)..(pos + 8)], (short)li.C);
            pos += EmbedBinaryFormat.InstructionSize;
        }

        // Write UpvalDesc[]
        pos = upvalsOffset;
        foreach (LoweredUpval lu in flatUpvals)
        {
            buf[pos] = lu.FromParentReg;
            buf[pos + 1] = lu.Index;
            pos += EmbedBinaryFormat.UpvalDescSize;
        }

        // Write GlobalDesc[]
        pos = globalsOffset;
        foreach (var (nameStrId, slot) in globalDescs)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(buf[pos..(pos + 2)], nameStrId);
            BinaryPrimitives.WriteUInt16LittleEndian(buf[(pos + 2)..(pos + 4)], slot);
            pos += EmbedBinaryFormat.GlobalDescSize;
        }

        // Write HostImportDesc[]
        pos = hostsOffset;
        foreach (var (hostId, nameStrId, arity) in hostDescs)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(buf[pos..(pos + 2)], hostId);
            BinaryPrimitives.WriteUInt16LittleEndian(buf[(pos + 2)..(pos + 4)], nameStrId);
            buf[pos + 4] = arity;
            pos += EmbedBinaryFormat.HostImportDescSize;
        }

        // Write StringDesc[]
        pos = stringsOffset;
        for (int si = 0; si < stringList.Count; si++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buf[pos..(pos + 4)], stringOffsets[si]);
            BinaryPrimitives.WriteUInt32LittleEndian(buf[(pos + 4)..(pos + 8)], (uint)stringList[si].Length);
            BinaryPrimitives.WriteUInt32LittleEndian(buf[(pos + 8)..(pos + 12)], stringHashes[si]);
            pos += EmbedBinaryFormat.StringDescSize;
        }

        // Write raw string bytes
        stringData.CopyTo(buf[stringDataOffset..]);

        // Seal header with Castagnoli CRC-32C over bytes [16 .. totalSize)
        uint crc = EmbedBinaryFormat.Crc32C(buf[16..]);
        BinaryPrimitives.WriteUInt32LittleEndian(buf[12..16], crc);

        var report = new EmbedProgramReport(
            ImageBytes: totalSize,
            Crc32C: crc,
            Flags: flags,
            ProtoCount: flatProtos.Count,
            InstructionCount: flatCode.Count,
            ConstantCount: flatConsts.Count,
            StringCount: stringList.Count,
            GlobalCount: scriptGlobals.Count,
            RequiredStackSlots: reqStackSlots,
            RequiredFrames: reqFrames,
            RequiredBoxes: reqBoxes,
            RequiredClosures: reqClosures,
            RequiredRecords: reqRecords,
            RequiredRecordSlots: reqRecordSlots,
            Globals: scriptGlobals,
            HostImports: hostList);

        var debugMap = new EmbedDebugMap(sourceName, crc, protoDebugMaps);
        return new(new EmbedCompiledImage(image, report, sourceName, debugMap), []);
    }

    private static string? PeekNextGetField(Proto p, int pc, int regA)
    {
        if (pc + 1 >= p.Code.Length) return null;
        Instruction next = p.At(pc + 1);
        if (next.Op == OpCode.GetField && next.B == regA && next.C >= 0 && next.C < p.K.Length && p.K[next.C].Kind == ValueKind.String)
            return LuaText.Decode(p.K[next.C].AsString);
        return null;
    }

    private static void TrackStandardHost(SortedDictionary<ushort, EmbedHostImport> importedHosts, string fullName)
    {
        foreach (EmbedHostImport std in EmbedPrelude.StandardSyscalls)
        {
            if (std.Name == fullName)
            {
                importedHosts[std.HostId] = std;
                return;
            }
        }
    }

    /// <summary>
    /// Rejects dynamic dictionaries/maps (<c>{K: V}</c>, <c>{[k] = v}</c>), <c>List</c>/<c>Dict</c>,
    /// and <c>units</c>/<c>SharpUnits</c>/<c>safenum</c> constructs before type-checking so diagnostics
    /// are clear and deterministic.
    /// </summary>
    private static (bool HasReadonlyRecords, bool HasUnions) ValidateAstProfile(Chunk chunk, string fileName, List<EmbedDiagnostic> diags)
    {
        var readonlyRecords = new HashSet<string>(StringComparer.Ordinal);
        var unions = new Dictionary<string, RecordTypeNode>(StringComparer.Ordinal);
        var typeDeps = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        void AddTypeRefs(TypeNode? t, HashSet<string> refs)
        {
            if (t is null) return;
            switch (t)
            {
                case NameTypeNode nt:
                    if (nt.Names.Count == 1) refs.Add(nt.Names[0]);
                    if (nt.TypeArgs is not null)
                        foreach (TypeNode ta in nt.TypeArgs) AddTypeRefs(ta, refs);
                    break;
                case ArrayTypeNode arr: AddTypeRefs(arr.Element, refs); break;
                case TupleTypeNode tup:
                    foreach (TypeNode el in tup.Elements) AddTypeRefs(el, refs);
                    break;
                case UnionTypeNode un:
                    foreach (TypeNode m in un.Members) AddTypeRefs(m, refs);
                    break;
                case MapTypeNode map:
                    AddTypeRefs(map.Key, refs);
                    AddTypeRefs(map.Value, refs);
                    break;
                case FunctionTypeNode fn:
                    foreach (var p in fn.Params) AddTypeRefs(p.Type, refs);
                    foreach (var r in fn.Returns) AddTypeRefs(r, refs);
                    break;
            }
        }

        void CollectTypes(Block? block)
        {
            if (block is null) return;
            foreach (Stat s in block.Stats)
            {
                switch (s)
                {
                    case TypeDeclStat { Def: RecordTypeNode rec } tds:
                        if (rec.IsAlgebraicUnion)
                        {
                            unions[tds.Name.Name] = rec;
                            var deps = new HashSet<string>(StringComparer.Ordinal);
                            if (rec.UnionCases is not null)
                                foreach (UnionCaseDecl uc in rec.UnionCases)
                                    foreach (var (_, ftype) in uc.Fields)
                                        AddTypeRefs(ftype, deps);
                            typeDeps[tds.Name.Name] = deps;
                        }
                        else
                        {
                            if (rec.IsReadonly || rec.CameoMethodStats is { Count: > 0 })
                                readonlyRecords.Add(tds.Name.Name);
                            var deps = new HashSet<string>(StringComparer.Ordinal);
                            foreach (var f in rec.Fields)
                                if (!f.IsMetamethod) AddTypeRefs(f.Type, deps);
                            typeDeps[tds.Name.Name] = deps;
                        }
                        break;
                    case DoStat ds: CollectTypes(ds.Body); break;
                    case DeferStat dfs: CollectTypes(dfs.Body); break;
                    case WhileStat ws: CollectTypes(ws.Body); break;
                    case RepeatStat rs: CollectTypes(rs.Body); break;
                    case IfStat ifs:
                        foreach (var (_, body) in ifs.Clauses) CollectTypes(body);
                        CollectTypes(ifs.Else);
                        break;
                    case ForNumStat fns: CollectTypes(fns.Body); break;
                    case ForInStat fis: CollectTypes(fis.Body); break;
                    case FunctionStat fs: CollectTypes(fs.Body.Body); break;
                    case LocalFunctionStat lfs: CollectTypes(lfs.Body.Body); break;
                    case GlobalFunctionStat gfs: CollectTypes(gfs.Body.Body); break;
                }
            }
        }

        CollectTypes(chunk.Body);

        // Detect recursive union definitions (direct or mutual through records/unions).
        bool Reaches(string start, string target, HashSet<string> visited)
        {
            if (!typeDeps.TryGetValue(start, out HashSet<string>? nexts)) return false;
            foreach (string next in nexts)
            {
                if (next == target) return true;
                if (visited.Add(next) && Reaches(next, target, visited)) return true;
            }
            return false;
        }

        void CheckUnionPayloadType(string unionName, string caseName, TypeNode ftype)
        {
            switch (ftype)
            {
                case MapTypeNode map:
                    diags.Add(new("CAMEOEMB001",
                        $"Union '{unionName}.{caseName}' payload uses dynamic map type '{{K: V}}', which is excluded from Cameo.Embed",
                        fileName, map.Line, map.Col));
                    break;
                case ArrayTypeNode arr:
                    diags.Add(new("CAMEOEMB001",
                        $"Union '{unionName}.{caseName}' payload uses array type '{{T}}'; Cameo.Embed unions only allow scalar and fixed-record payloads",
                        fileName, arr.Line, arr.Col));
                    break;
                case FunctionTypeNode fn:
                    diags.Add(new("CAMEOEMB001",
                        $"Union '{unionName}.{caseName}' payload uses a function type; Cameo.Embed unions only allow scalar and fixed-record payloads",
                        fileName, fn.Line, fn.Col));
                    break;
                case TupleTypeNode tup:
                    diags.Add(new("CAMEOEMB001",
                        $"Union '{unionName}.{caseName}' payload uses a tuple type; Cameo.Embed unions only allow scalar and fixed-record payloads",
                        fileName, tup.Line, tup.Col));
                    break;
                case UnionTypeNode un:
                    foreach (TypeNode m in un.Members) CheckUnionPayloadType(unionName, caseName, m);
                    break;
                case NameTypeNode nt:
                    if (nt.Names.Count > 0 && DisallowedEmbedGlobals.Contains(nt.Names[0]))
                    {
                        diags.Add(new("CAMEOEMB001",
                            $"Union '{unionName}.{caseName}' payload uses heap/disallowed type '{nt.FullName}', which is excluded from Cameo.Embed",
                            fileName, nt.Line, nt.Col));
                    }
                    else if (nt.TypeArgs is { Count: > 0 })
                    {
                        diags.Add(new("CAMEOEMB001",
                            $"Union '{unionName}.{caseName}' payload uses generic type '{nt.FullName}', which is excluded from Cameo.Embed",
                            fileName, nt.Line, nt.Col));
                    }
                    break;
                default:
                    CheckType(ftype);
                    break;
            }
        }

        foreach (var (uName, uRec) in unions)
        {
            if (uRec.TypeParams is { Count: > 0 })
            {
                diags.Add(new("CAMEOEMB001",
                    $"Generic union '{uName}' is excluded from Cameo.Embed; use concrete scalar-payload unions",
                    fileName, uRec.Line, uRec.Col));
            }
            if (Reaches(uName, uName, new HashSet<string>(StringComparer.Ordinal)))
            {
                diags.Add(new("CAMEOEMB001",
                    $"Recursive union '{uName}' requires unbounded heap allocation and is excluded from Cameo.Embed",
                    fileName, uRec.Line, uRec.Col));
            }
            if (uRec.UnionCases is not null)
            {
                foreach (UnionCaseDecl uc in uRec.UnionCases)
                    foreach (var (_, ftype) in uc.Fields)
                        CheckUnionPayloadType(uName, uc.Name, ftype);
            }
        }

        void CheckType(TypeNode? t)
        {
            if (t is null) return;
            switch (t)
            {
                case MapTypeNode map:
                    diags.Add(new("CAMEOEMB018",
                        "Dynamic dictionary/map types ('{K: V}') are excluded from Cameo.Embed; use fixed braced records or fixed integer-indexed arrays",
                        fileName, map.Line, map.Col));
                    CheckType(map.Key);
                    CheckType(map.Value);
                    break;
                case NameTypeNode nt:
                    if (nt.Names.Count > 0 && DisallowedEmbedGlobals.Contains(nt.Names[0]) && nt.Names[0] != "List")
                    {
                        diags.Add(new("CAMEOEMB001",
                            $"Type '{nt.FullName}' is excluded from Cameo.Embed (no units, dynamic dictionaries, or heap containers)",
                            fileName, nt.Line, nt.Col));
                    }
                    if (nt.TypeArgs is not null)
                        foreach (TypeNode ta in nt.TypeArgs) CheckType(ta);
                    break;
                case ArrayTypeNode arr:
                    CheckType(arr.Element);
                    break;
                case TupleTypeNode tup:
                    foreach (TypeNode el in tup.Elements) CheckType(el);
                    break;
                case UnionTypeNode un:
                    foreach (TypeNode m in un.Members) CheckType(m);
                    break;
                case FunctionTypeNode fn:
                    foreach (var p in fn.Params) CheckType(p.Type);
                    foreach (var r in fn.Returns) CheckType(r);
                    break;
                case RecordTypeNode rec:
                    if (!rec.IsAlgebraicUnion)
                    {
                        foreach (var f in rec.Fields) CheckType(f.Type);
                        if (rec.ArrayElement is not null) CheckType(rec.ArrayElement);
                    }
                    break;
            }
        }

        void CheckFuncBody(FunctionBody fb)
        {
            foreach (Param p in fb.Params) CheckType(p.Type);
            foreach (TypeNode r in fb.Returns) CheckType(r);
            CheckBlock(fb.Body);
        }

        void CheckExpr(Expr? e)
        {
            if (e is null) return;
            switch (e)
            {
                case CameoListExpr le:
                    if (le.Spreads != null)
                        diags.Add(new("CAMEOEMB001", "List spread requires a dynamic list", fileName, le.Line, le.Col));
                    // Fixed 0-based array literals `[a, b, c]` lower to static zero-heap 0-based tables in Cameo.Embed.
                    foreach (Expr item in le.Items) CheckExpr(item);
                    break;
                case CameoListCompExpr lce:
                    diags.Add(new("CAMEOEMB001",
                        "List comprehensions allocate dynamic heap lists and are excluded from Cameo.Embed; use numeric 'for' loops",
                        fileName, lce.Line, lce.Col));
                    CheckExpr(lce.Body);
                    foreach (CompClause cl in lce.Clauses) { CheckExpr(cl.Iterable); CheckExpr(cl.Limit); CheckExpr(cl.Filter); }
                    break;
                case CameoSetExpr se:
                    diags.Add(new("CAMEOEMB001",
                        "Dynamic Set literal '#[...]' is excluded from Cameo.Embed",
                        fileName, se.Line, se.Col));
                    foreach (Expr item in se.Items) CheckExpr(item);
                    break;
                case CameoSetCompExpr sce:
                    diags.Add(new("CAMEOEMB001",
                        "Set comprehensions allocate dynamic heap sets and are excluded from Cameo.Embed",
                        fileName, sce.Line, sce.Col));
                    CheckExpr(sce.Body);
                    foreach (CompClause cl in sce.Clauses) { CheckExpr(cl.Iterable); CheckExpr(cl.Limit); CheckExpr(cl.Filter); }
                    break;
                case CameoDictExpr de:
                    diags.Add(new("CAMEOEMB001",
                        "Dynamic Dict literal '#{...}' is excluded from Cameo.Embed; use fixed braced records",
                        fileName, de.Line, de.Col));
                    foreach (var (k, v) in de.Entries) { CheckExpr(k); CheckExpr(v); }
                    break;
                case CameoDictCompExpr dce:
                    diags.Add(new("CAMEOEMB001",
                        "Dict comprehensions allocate dynamic heap dictionaries and are excluded from Cameo.Embed",
                        fileName, dce.Line, dce.Col));
                    CheckExpr(dce.Key);
                    CheckExpr(dce.Value);
                    foreach (CompClause cl in dce.Clauses) { CheckExpr(cl.Iterable); CheckExpr(cl.Limit); CheckExpr(cl.Filter); }
                    break;
                case CameoSliceExpr sle:
                    diags.Add(new("CAMEOEMB001",
                        "Dynamic slice expression 'x[a:b]' allocates on the heap and is excluded from Cameo.Embed",
                        fileName, sle.Line, sle.Col));
                    CheckExpr(sle.Object);
                    CheckExpr(sle.Start);
                    CheckExpr(sle.End);
                    break;
                case CameoIfExpr ie:
                    foreach (CameoIfBranch br in ie.Branches)
                    {
                        CheckExpr(br.Cond);
                        if (br.BlockBody != null) CheckBlock(br.BlockBody);
                        CheckExpr(br.ExprBody);
                    }
                    break;
                case CameoWithExpr we:
                    diags.Add(new("CAMEOEMB001",
                        "Record copy-with-update 'with { ... }' allocates a new table and is excluded from Cameo.Embed",
                        fileName, we.Line, we.Col));
                    CheckExpr(we.Source);
                    foreach (var (_, val) in we.Updates) CheckExpr(val);
                    break;
                case TableExpr te:
                    foreach (TableItem item in te.Items)
                    {
                        if (item.Kind == TableItemKind.Keyed)
                        {
                            diags.Add(new("CAMEOEMB018",
                                "Keyed dictionary literal '{ [key] = value }' is excluded from Cameo.Embed; use fixed named record fields or positional arrays",
                                fileName, item.Line, item.Col));
                        }
                        CheckType(item.DeclaredType);
                        CheckExpr(item.Key);
                        CheckExpr(item.Value);
                    }
                    break;
                case IndexExpr ix:
                    CheckExpr(ix.Object);
                    CheckExpr(ix.Key);
                    break;
                case CallExpr { IsTaggedTemplate: true } tagged:
                    diags.Add(new("CAMEOEMB001",
                        "Tagged template 'tag$\"...\"' builds dynamic lists and is excluded from Cameo.Embed",
                        fileName, tagged.Line, tagged.Col));
                    break;
                case CallExpr ce:
                    CheckExpr(ce.Callee);
                    foreach (Expr a in ce.Args) CheckExpr(a);
                    break;
                case MethodCallExpr mc:
                    CheckExpr(mc.Object);
                    foreach (Expr a in mc.Args) CheckExpr(a);
                    break;
                case FunctionExpr fe:
                    CheckFuncBody(fe.Body);
                    break;
                case CameoRangeCheckExpr rc:
                    CheckExpr(rc.Value);
                    CheckExpr(rc.Low);
                    CheckExpr(rc.High);
                    break;
                case BinaryExpr be:
                    CheckExpr(be.Left);
                    CheckExpr(be.Right);
                    break;
                case UnaryExpr ue:
                    CheckExpr(ue.Operand);
                    break;
                case ParenExpr pe:
                    CheckExpr(pe.Inner);
                    break;
                case CastExpr cast:
                    CheckExpr(cast.Inner);
                    foreach (TypeNode ct in cast.Types) CheckType(ct);
                    break;
                case IsExpr ise:
                    if (ise.Type is NameTypeNode rnt && rnt.Names.Count == 1 &&
                        (readonlyRecords.Contains(rnt.Names[0]) || unions.ContainsKey(rnt.Names[0])))
                    {
                        diags.Add(new("CAMEOEMB001",
                            $"Runtime 'is {rnt.Names[0]}' test on record/union requires metatables and is excluded from Cameo.Embed",
                            fileName, ise.Line, ise.Col));
                    }
                    CheckExpr(ise.Inner);
                    CheckType(ise.Type);
                    break;
                case CameoMatchExpr me:
                    CheckExpr(me.Scrutinee);
                    foreach (var arm in me.Arms)
                    {
                        foreach (MatchPattern pat in arm.Patterns)
                        {
                            if (pat.TypeTest is NameTypeNode pnt && pnt.Names.Count == 1 &&
                                (readonlyRecords.Contains(pnt.Names[0]) || unions.ContainsKey(pnt.Names[0])))
                            {
                                diags.Add(new("CAMEOEMB001",
                                    $"Runtime 'is {pnt.Names[0]}' pattern matching on record/union requires metatables and is excluded from Cameo.Embed",
                                    fileName, pat.Line, pat.Col));
                            }
                        }
                        CheckExpr(arm.Guard);
                        CheckExpr(arm.ExprBody);
                        CheckBlock(arm.BlockBody);
                    }
                    break;
            }
        }

        void CheckBlock(Block? block)
        {
            if (block is null) return;
            foreach (Stat s in block.Stats)
            {
                switch (s)
                {
                    case LocalStat ls:
                        if (ls.Types is not null) foreach (TypeNode? t in ls.Types) CheckType(t);
                        foreach (Expr v in ls.Values) CheckExpr(v);
                        break;
                    case GlobalStat gs:
                        if (gs.Types is not null) foreach (TypeNode? t in gs.Types) CheckType(t);
                        foreach (Expr v in gs.Values) CheckExpr(v);
                        break;
                    case AssignStat ass:
                        foreach (Expr t in ass.Targets) CheckExpr(t);
                        foreach (Expr v in ass.Values) CheckExpr(v);
                        break;
                    case CallStat cs:
                        CheckExpr(cs.Call);
                        break;
                    case DoStat ds:
                        CheckBlock(ds.Body);
                        break;
                    case DeferStat dfs:
                        CheckBlock(dfs.Body);
                        break;
                    case WhileStat ws:
                        CheckExpr(ws.Cond);
                        CheckBlock(ws.Body);
                        break;
                    case RepeatStat rs:
                        CheckBlock(rs.Body);
                        CheckExpr(rs.Cond);
                        break;
                    case IfStat ifs:
                        foreach (var (cond, body) in ifs.Clauses) { CheckExpr(cond); CheckBlock(body); }
                        CheckBlock(ifs.Else);
                        break;
                    case ForNumStat fns:
                        CheckExpr(fns.Start); CheckExpr(fns.Limit); CheckExpr(fns.Step);
                        CheckBlock(fns.Body);
                        break;
                    case ForInStat fis:
                        foreach (Expr ex in fis.Exprs) CheckExpr(ex);
                        CheckBlock(fis.Body);
                        break;
                    case FunctionStat fs:
                        CheckFuncBody(fs.Body);
                        break;
                    case LocalFunctionStat lfs:
                        CheckFuncBody(lfs.Body);
                        break;
                    case GlobalFunctionStat gfs:
                        CheckFuncBody(gfs.Body);
                        break;
                    case ReturnStat ret:
                        foreach (Expr v in ret.Values) CheckExpr(v);
                        break;
                    case TypeDeclStat tds:
                        CheckType(tds.Def);
                        break;
                    case MatchStat ms:
                        CheckExpr(ms.Match);
                        break;
                }
            }
        }

        CheckBlock(chunk.Body);
        return (readonlyRecords.Count > 0, unions.Count > 0);
    }

    /// <summary>
    /// Lowers methodless immutable records and non-recursive scalar-payload <c>union</c> declarations
    /// into zero-heap, zero-metatable static tables after <see cref="ScriptEngine.Check"/> has already
    /// verified immutability, required fields, payload types, and exhaustive <c>match</c> coverage.
    /// </summary>
    private static void LowerReadonlyRecordsAndUnionsForEmbed(Chunk chunk)
    {
        var roNames = new HashSet<string>(StringComparer.Ordinal);
        var roMtVars = new HashSet<string>(StringComparer.Ordinal);
        var unionMap = new Dictionary<string, Dictionary<string, (int Tag, int Arity)>>(StringComparer.Ordinal);

        void StripBlockDecls(Block? block)
        {
            if (block is null) return;
            for (int i = 0; i < block.Stats.Count; i++)
            {
                Stat s = block.Stats[i];
                if (s is TypeDeclStat { Def: RecordTypeNode { IsAlgebraicUnion: false } rec } tds &&
                    (rec.IsReadonly || rec.CameoMethodStats is { Count: > 0 }))
                {
                    roNames.Add(tds.Name.Name);
                    if (rec.CameoMetatableVar is not null) roMtVars.Add(rec.CameoMetatableVar);
                    rec.CameoMetatableVar = null;
                    rec.CameoRecordId = null;
                    rec.Where = null;
                    rec.WhereSource = null;
                    rec.Fields.RemoveAll(f => f.IsMetamethod && (f.Name == "__call" || f.Name == "__eq"));
                }
                else if (s is TypeDeclStat { Def: RecordTypeNode { IsAlgebraicUnion: true } urec } utds &&
                         urec.UnionCases is not null)
                {
                    var cases = new Dictionary<string, (int Tag, int Arity)>(StringComparer.Ordinal);
                    for (int ci = 0; ci < urec.UnionCases.Count; ci++)
                    {
                        UnionCaseDecl uc = urec.UnionCases[ci];
                        cases[uc.Name] = (ci, uc.Fields.Count);
                    }
                    unionMap[utds.Name.Name] = cases;
                    urec.IsAlgebraicUnion = false;
                    urec.IsUserdata = false;
                    urec.Where = null;
                    urec.WhereSource = null;
                    urec.Fields.RemoveAll(f => f.IsMetamethod && f.Name == "__eq");
                }
            }

            var newStats = new List<Stat>(block.Stats.Count);
            foreach (Stat s in block.Stats)
            {
                if (s is LocalStat { Names.Count: 1 } ls && roMtVars.Contains(ls.Names[0].Name))
                    continue;
                if (s is CallStat { Call: CallExpr { Callee: NameExpr { Name: "__cameo_record" }, Args.Count: >= 1 } rc } &&
                    rc.Args[0] is NameExpr rne && roNames.Contains(rne.Name))
                    continue;
                if (s is CallStat { Call: CallExpr { Callee: NameExpr { Name: "__cameo_union" }, Args.Count: >= 1 } ucCall } &&
                    ucCall.Args[0] is NameExpr une && unionMap.TryGetValue(une.Name, out var ucases))
                {
                    // Initialize static unit singletons on the union table (`U.UnitCase = { __tag = tag }`)
                    foreach (var (cname, (tag, arity)) in ucases)
                    {
                        if (arity != 0) continue;
                        var uRef = new NameExpr { Name = une.Name, Symbol = une.Symbol, Line = ucCall.Line, Col = ucCall.Col };
                        var singleton = new TableExpr
                        {
                            Items =
                            [
                                new TableItem
                                {
                                    Kind = TableItemKind.Named,
                                    Key = new StringExpr { Value = "__tag", Line = ucCall.Line, Col = ucCall.Col },
                                    Value = new NumberExpr { IsInteger = true, IntValue = tag, Line = ucCall.Line, Col = ucCall.Col },
                                    Line = ucCall.Line,
                                    Col = ucCall.Col,
                                }
                            ],
                            Line = ucCall.Line,
                            Col = ucCall.Col,
                        };
                        newStats.Add(new AssignStat
                        {
                            Targets =
                            [
                                new IndexExpr
                                {
                                    Object = uRef,
                                    Key = new StringExpr { Value = cname, Line = ucCall.Line, Col = ucCall.Col },
                                    IsDot = true,
                                    Line = ucCall.Line,
                                    Col = ucCall.Col,
                                }
                            ],
                            Values = [singleton],
                            Line = ucCall.Line,
                            Col = ucCall.Col,
                        });
                    }
                    continue;
                }
                newStats.Add(s);
            }
            block.Stats.Clear();
            block.Stats.AddRange(newStats);

            foreach (Stat s in block.Stats)
            {
                switch (s)
                {
                    case DoStat ds: StripBlockDecls(ds.Body); break;
                    case DeferStat dfs: StripBlockDecls(dfs.Body); break;
                    case WhileStat ws: StripBlockDecls(ws.Body); break;
                    case RepeatStat rs: StripBlockDecls(rs.Body); break;
                    case IfStat ifs:
                        foreach (var (_, body) in ifs.Clauses) StripBlockDecls(body);
                        StripBlockDecls(ifs.Else);
                        break;
                    case ForNumStat fns: StripBlockDecls(fns.Body); break;
                    case ForInStat fis: StripBlockDecls(fis.Body); break;
                    case FunctionStat fs: StripBlockDecls(fs.Body.Body); break;
                    case LocalFunctionStat lfs: StripBlockDecls(lfs.Body.Body); break;
                    case GlobalFunctionStat gfs: StripBlockDecls(gfs.Body.Body); break;
                }
            }
        }

        Expr RewriteExpr(Expr e)
        {
            switch (e)
            {
                case CallExpr { Callee: NameExpr ne, Args.Count: 1 } ce
                    when roNames.Contains(ne.Name) && ce.Args[0] is TableExpr te:
                    te.CameoMetatableVar = null;
                    te.CameoMetatableSym = null;
                    te.CameoRecordId = null;
                    foreach (TableItem item in te.Items)
                    {
                        if (item.Key is not null) item.Key = RewriteExpr(item.Key);
                        item.Value = RewriteExpr(item.Value);
                    }
                    return te;
                case CallExpr { Callee: IndexExpr { Object: NameExpr uNe, Key: StringExpr cSe } } uce
                    when unionMap.TryGetValue(uNe.Name, out var ucases)
                         && ucases.TryGetValue(cSe.Value, out var cinfo)
                         && cinfo.Arity > 0:
                {
                    var tbl = new TableExpr { Line = uce.Line, Col = uce.Col };
                    tbl.Items.Add(new TableItem
                    {
                        Kind = TableItemKind.Named,
                        Key = new StringExpr { Value = "__tag", Line = uce.Line, Col = uce.Col },
                        Value = new NumberExpr { IsInteger = true, IntValue = cinfo.Tag, Line = uce.Line, Col = uce.Col },
                        Line = uce.Line,
                        Col = uce.Col,
                    });
                    for (int ai = 0; ai < uce.Args.Count; ai++)
                    {
                        tbl.Items.Add(new TableItem
                        {
                            Kind = TableItemKind.Named,
                            Key = new StringExpr { Value = $"_{ai}", Line = uce.Args[ai].Line, Col = uce.Args[ai].Col },
                            Value = RewriteExpr(uce.Args[ai]),
                            Line = uce.Args[ai].Line,
                            Col = uce.Args[ai].Col,
                        });
                    }
                    return tbl;
                }
                case CameoListExpr le:
                {
                    var tbl = new TableExpr { Line = le.Line, Col = le.Col };
                    for (int i = 0; i < le.Items.Count; i++)
                    {
                        tbl.Items.Add(new TableItem
                        {
                            Kind = TableItemKind.Positional,
                            Value = RewriteExpr(le.Items[i]),
                            Line = le.Items[i].Line,
                            Col = le.Items[i].Col,
                        });
                    }
                    return tbl;
                }
                case TableExpr te:
                    te.CameoMetatableVar = null;
                    te.CameoMetatableSym = null;
                    te.CameoRecordId = null;
                    foreach (TableItem item in te.Items)
                    {
                        if (item.Key is not null) item.Key = RewriteExpr(item.Key);
                        item.Value = RewriteExpr(item.Value);
                    }
                    return te;
                // Static devirtualization: rewrite `obj.method(args)` on Cameo inline-method records
                // directly into `RecordName.method(obj, args)` with zero metatables and zero heap.
                case CallExpr { CameoDotCall: true, DotDispatch: CameoDotDispatch.Method, DevirtRecordName: { } dRec, Callee: IndexExpr { IsDot: true, Key: StringExpr mKey } dIx } dce
                    when roNames.Contains(dRec):
                {
                    Expr recv = RewriteExpr(dIx.Object);
                    var newArgs = new List<Expr>(dce.Args.Count + 1) { recv };
                    foreach (Expr a in dce.Args) newArgs.Add(RewriteExpr(a));
                    return new CallExpr
                    {
                        Callee = new IndexExpr
                        {
                            Object = new NameExpr { Name = dRec, Line = dce.Line, Col = dce.Col },
                            Key = new StringExpr { Value = mKey.Value, Line = mKey.Line, Col = mKey.Col },
                            IsDot = true,
                            Line = dce.Line,
                            Col = dce.Col,
                        },
                        Args = newArgs,
                        CameoDotCall = false,
                        DotDispatch = CameoDotDispatch.Function,
                        Line = dce.Line,
                        Col = dce.Col,
                    };
                }
                case CallExpr ce:
                    ce.Callee = RewriteExpr(ce.Callee);
                    for (int i = 0; i < ce.Args.Count; i++) ce.Args[i] = RewriteExpr(ce.Args[i]);
                    return ce;
                case MethodCallExpr mc:
                    mc.Object = RewriteExpr(mc.Object);
                    for (int i = 0; i < mc.Args.Count; i++) mc.Args[i] = RewriteExpr(mc.Args[i]);
                    return mc;
                case IndexExpr ix:
                    ix.Object = RewriteExpr(ix.Object);
                    ix.Key = RewriteExpr(ix.Key);
                    return ix;
                case CameoRangeCheckExpr rc:
                    rc.Value = RewriteExpr(rc.Value);
                    rc.Low = RewriteExpr(rc.Low);
                    rc.High = RewriteExpr(rc.High);
                    return rc;
                case BinaryExpr be:
                    be.Left = RewriteExpr(be.Left);
                    be.Right = RewriteExpr(be.Right);
                    return be;
                case UnaryExpr ue:
                    ue.Operand = RewriteExpr(ue.Operand);
                    return ue;
                case ParenExpr pe:
                    pe.Inner = RewriteExpr(pe.Inner);
                    return pe;
                case CastExpr cast:
                    cast.Inner = RewriteExpr(cast.Inner);
                    return cast;
                case IsExpr ise:
                    ise.Inner = RewriteExpr(ise.Inner);
                    return ise;
                case FunctionExpr fn:
                    RewriteBlock(fn.Body.Body);
                    return fn;
                case CameoIfExpr ie:
                    foreach (CameoIfBranch br in ie.Branches)
                    {
                        if (br.Cond is not null) br.Cond = RewriteExpr(br.Cond);
                        if (br.BlockBody is not null) RewriteBlock(br.BlockBody);
                        if (br.ExprBody is not null) br.ExprBody = RewriteExpr(br.ExprBody);
                    }
                    return ie;
                case CameoMatchExpr me:
                    me.Scrutinee = RewriteExpr(me.Scrutinee);
                    foreach (MatchArm arm in me.Arms)
                    {
                        foreach (MatchPattern pat in arm.Patterns)
                        {
                            if (pat.ResolvedUnionId is not null && pat.ResolvedCaseTag >= 0)
                            {
                                var rf = new List<(string, Expr?, AttribName?)>
                                {
                                    ("__tag", new NumberExpr { IsInteger = true, IntValue = pat.ResolvedCaseTag, Line = pat.Line, Col = pat.Col }, null)
                                };
                                int count = Math.Max(pat.CaseBindings?.Count ?? 0, pat.CaseLiterals?.Count ?? 0);
                                for (int bi = 0; bi < count; bi++)
                                {
                                    Expr? lit = (pat.CaseLiterals is not null && bi < pat.CaseLiterals.Count) ? pat.CaseLiterals[bi] : null;
                                    AttribName? bind = (pat.CaseBindings is not null && bi < pat.CaseBindings.Count) ? pat.CaseBindings[bi] : null;
                                    if (lit is not null || bind is not null)
                                        rf.Add(($"_{bi}", lit is not null ? RewriteExpr(lit) : null, bind));
                                }
                                pat.RecordFields = rf;
                                pat.ResolvedUnionId = null;
                                pat.ResolvedCaseTag = -1;
                                pat.ResolvedRecordTest = null;
                                pat.CaseBindings = null;
                                pat.CaseLiterals = null;
                            }
                            else if (pat.RecordFields is not null && pat.RecordTypeName is not null && roNames.Contains(pat.RecordTypeName))
                            {
                                pat.ResolvedRecordTest = null;
                            }
                        }
                        if (arm.Guard is not null) arm.Guard = RewriteExpr(arm.Guard);
                        if (arm.ExprBody is not null) arm.ExprBody = RewriteExpr(arm.ExprBody);
                        if (arm.BlockBody is not null) RewriteBlock(arm.BlockBody);
                    }
                    return me;
                default:
                    return e;
            }
        }

        void RewriteBlock(Block? block)
        {
            if (block is null) return;
            foreach (Stat s in block.Stats)
            {
                switch (s)
                {
                    case LocalStat ls:
                        for (int i = 0; i < ls.Values.Count; i++) ls.Values[i] = RewriteExpr(ls.Values[i]);
                        break;
                    case GlobalStat gs:
                        for (int i = 0; i < gs.Values.Count; i++) gs.Values[i] = RewriteExpr(gs.Values[i]);
                        break;
                    case AssignStat ass:
                        for (int i = 0; i < ass.Targets.Count; i++) ass.Targets[i] = RewriteExpr(ass.Targets[i]);
                        for (int i = 0; i < ass.Values.Count; i++) ass.Values[i] = RewriteExpr(ass.Values[i]);
                        break;
                    case CallStat cs:
                        cs.Call = RewriteExpr(cs.Call);
                        break;
                    case DoStat ds:
                        RewriteBlock(ds.Body);
                        break;
                    case DeferStat dfs:
                        RewriteBlock(dfs.Body);
                        break;
                    case WhileStat ws:
                        ws.Cond = RewriteExpr(ws.Cond);
                        RewriteBlock(ws.Body);
                        break;
                    case RepeatStat rs:
                        RewriteBlock(rs.Body);
                        rs.Cond = RewriteExpr(rs.Cond);
                        break;
                    case IfStat ifs:
                        for (int i = 0; i < ifs.Clauses.Count; i++)
                        {
                            var (cond, body) = ifs.Clauses[i];
                            ifs.Clauses[i] = (RewriteExpr(cond), body);
                            RewriteBlock(body);
                        }
                        RewriteBlock(ifs.Else);
                        break;
                    case ForNumStat fns:
                        fns.Start = RewriteExpr(fns.Start);
                        fns.Limit = RewriteExpr(fns.Limit);
                        if (fns.Step is not null) fns.Step = RewriteExpr(fns.Step);
                        RewriteBlock(fns.Body);
                        break;
                    case ForInStat fis:
                        for (int i = 0; i < fis.Exprs.Count; i++) fis.Exprs[i] = RewriteExpr(fis.Exprs[i]);
                        RewriteBlock(fis.Body);
                        break;
                    case FunctionStat fs:
                        RewriteBlock(fs.Body.Body);
                        break;
                    case LocalFunctionStat lfs:
                        RewriteBlock(lfs.Body.Body);
                        break;
                    case GlobalFunctionStat gfs:
                        RewriteBlock(gfs.Body.Body);
                        break;
                    case ReturnStat ret:
                        for (int i = 0; i < ret.Values.Count; i++) ret.Values[i] = RewriteExpr(ret.Values[i]);
                        break;
                    case MatchStat ms:
                        RewriteExpr(ms.Match);
                        break;
                }
            }
        }

        StripBlockDecls(chunk.Body);
        RewriteBlock(chunk.Body);
    }

    private static bool FitsInt16(int v) => v >= short.MinValue && v <= short.MaxValue;

    private readonly record struct LoweredProto(
        uint CodeOffset, uint CodeCount,
        uint ConstOffset, ushort ConstCount,
        ushort UpvalOffset, ushort UpvalCount,
        ushort NameStringId, byte NumParams, byte MaxStack, byte Flags);

    private readonly record struct LoweredConst(EmbedConstKind Kind, ulong Payload);
    private readonly record struct LoweredInstr(EmbedOpCode Op, int A, int B, int C);
    private readonly record struct LoweredUpval(byte FromParentReg, byte Index);
}
