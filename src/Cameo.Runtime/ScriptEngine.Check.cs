using Cameo.Runtime.Syntax;
using Cameo.Runtime.Types;

namespace Cameo.Runtime;

// Type-checker wiring. Kept separate so the checker can be swapped or disabled.
public sealed partial class ScriptEngine
{
    private TypeChecker? _checker;
    private IUnitDimensionResolver? _unitDimensionResolver;
    private readonly List<(string Source, string Name, string? ReplaceGlobal)> _hostDeclarations = new();

    /// <summary>
    /// Installs a compile-time physical unit dimension resolver (used by <c>Cameo.Units</c> / <c>SharpUnits</c>)
    /// on this engine's type checker and any child worker engines.
    /// </summary>
    public void SetUnitDimensionResolver(IUnitDimensionResolver? resolver)
    {
        _unitDimensionResolver = resolver;
        _checker?.SetUnitDimensionResolver(resolver);
    }

    internal IUnitDimensionResolver? UnitDimensionResolver => _unitDimensionResolver;

    private void InitChecker()
    {
        // Created lazily: loading the standard-library declarations costs a little start-up
        // time that unchecked runs do not need to pay.
    }

    private TypeChecker Checker => _checker ??= CreateChecker();

    /// <summary>When true, rejects legacy Lua/Teal surface synonyms and promotes unused diagnostics to errors.</summary>
    public bool StrictCheck
    {
        get => _strictCheck;
        set { _strictCheck = value; if (_checker != null) _checker.Strict = value; }
    }
    private bool _strictCheck;

    private TypeChecker CreateChecker()
    {
        var checker = new TypeChecker(FindModuleSource, _language.UsesTaggedResults, _unitDimensionResolver)
        {
            Strict = _strictCheck,
            HostModules = _hostModules,
        };
        foreach (var (src, name, replace) in _hostDeclarations)
            checker.AddDeclaration(src, name, replace);
        return checker;
    }

    internal void AddHostDeclaration(string declarationSource, string name = "<host>", string? replaceGlobal = null)
    {
        _hostDeclarations.Add((declarationSource, name, replaceGlobal));
        _checker?.AddDeclaration(declarationSource, name, replaceGlobal);
    }

    private readonly HashSet<string> _hostModules = new(StringComparer.Ordinal);

    /// <summary>
    /// Supplies a module that programs can import by name. <paramref name="declaration"/> must declare
    /// a <c>global record</c> of that name, which types the module for the static checker.
    /// </summary>
    public void RegisterModule(string name, Vm.Table module, string declaration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(module);
        _hostModules.Add(name);
        DeclareGlobal(declaration, name);
        State.Globals.SetStr(name, module);
        State.LoadedModules.SetStr(name, module);
    }

    // Called by the checker when it meets require("name"). The same parsed chunk is later
    // compiled when the module is loaded at run time, so checker annotations carry over.
    private ModuleSource? FindModuleSource(string name)
    {
        Module? found = FindModule(name);
        if (!found.HasValue) return null;
        Module module = found.Value;
        return module switch
        {
            TealSource t => Checked(t),
            DeclaredModule d => new ModuleSource { Name = d.Name, Path = d.Path, Ast = d.Declarations, IsDeclarationFile = true },
            LuaSource l => new ModuleSource { Name = l.Name, Path = l.Path, IsUntyped = true },
        };

        static ModuleSource Checked(TealSource t)
        {
            t.Checked = true; // the checker checks every module it is handed
            return new ModuleSource { Name = t.Name, Path = t.Path, Ast = t.Ast };
        }
    }

    private IReadOnlyList<Diagnostic> CheckChunk(Chunk chunk)
    {
        CheckResult r = Checker.Check(chunk);
        Warnings.Clear();
        Warnings.AddRange(r.Warnings);
        return r.Errors;
    }

    private IReadOnlyList<Diagnostic> CheckModule(TealSource m)
    {
        m.Checked = true;
        CheckResult r = Checker.CheckModule(m.Name);
        Warnings.AddRange(r.Warnings);
        return r.Errors;
    }

    /// <summary>A program bound to the engine that checked its source. Neither
    /// caller-supplied syntax trees nor arbitrary prototypes are accepted.</summary>
    public sealed class CheckedChunk
    {
        private readonly ScriptEngine _owner;
        private readonly Vm.Proto _code;

        private CheckedChunk(ScriptEngine owner, Vm.Proto code) => (_owner, _code) = (owner, code);

        internal static (Chunk? Ast, CheckResult Result, CheckedChunk? Program) Prepare(
            ScriptEngine owner, string source, string fileName)
        {
            var (ast, result) = owner.Analyze(source, fileName);
            if (ast is null || result.Errors.Count != 0) return (ast, result, null);

            // Emit before returning the mutable analysis to the host. Always
            // check, even if ordinary RunString uses unchecked compilation.
            var code = EmitChunk(ast, intrinsics: owner.Options.TypeCheck);
            return (ast, result, new CheckedChunk(owner, code));
        }

        /// <summary>Run on the original engine's owning thread with its usual
        /// watchdog, globals and task scheduler. Runtime errors propagate as
        /// for <see cref="ScriptEngine.RunString"/>.</summary>
        public Vm.Value[] Run(params ReadOnlySpan<Vm.Value> args) => _owner.RunWatched(_code, args);
    }

    /// <summary>Analyze once and compile the same checked tree. Syntax or type
    /// errors leave Program null. Bytecode emission errors retain the ordinary
    /// <see cref="CameoCompileException"/> diagnostics.</summary>
    public (Chunk? Ast, CheckResult Result, CheckedChunk? Program) PrepareChecked(string source, string fileName) =>
        CheckedChunk.Prepare(this, source, fileName);

    /// <summary>Parses and type-checks source text with full symbol and type-info capture for IDE/LSP tooling.</summary>
    public (Chunk? Ast, CheckResult Result) Analyze(string source, string fileName)
    {
        string bytes = Vm.LuaText.Encode(source);
        Warnings.Clear();
        try
        {
            PreloadModuleGraph(bytes);
            Chunk chunk = _language.Parse(bytes, fileName);
            TypeChecker checker = Checker;
            bool prev = checker.CollectSymbols;
            checker.CollectSymbols = true;
            try
            {
                CheckResult res = checker.Check(chunk);
                Warnings.AddRange(res.Warnings);
                return (chunk, res);
            }
            finally
            {
                checker.CollectSymbols = prev;
            }
        }
        catch (CameoSyntaxException e)
        {
            var res = new CheckResult();
            res.Errors.Add(e.Diagnostic);
            return (null, res);
        }
    }
}
