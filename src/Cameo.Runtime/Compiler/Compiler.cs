using Cameo.Runtime.Vm;
using Cameo.Runtime.Syntax;

namespace Cameo.Runtime.Compiler;

/// <summary>
/// Compiles a (type-checked) Teal syntax tree straight to VM bytecode.
/// There is no intermediate Lua source: Teal-only constructs (records, enums, `is`, `as`,
/// type declarations) are lowered here.
/// </summary>
public sealed class BytecodeCompiler
{
    private sealed class BlockScope
    {
        public BlockScope? Parent;
        public int SavedFreeReg;
        public bool IsLoop;
        public List<int> Breaks = new();
        /// <summary>This block is the body of a loop: `continue` leaves it and starts the next iteration.</summary>
        public bool IsLoopBody;
        /// <summary>For a loop written right after <c>::name::</c>: that name, for <c>break name</c> / <c>continue name</c>.</summary>
        public string? LoopLabel;
        public List<int> Continues = new();
        /// <summary>Number of locals declared when the first `continue` of this body was compiled (-1: none).</summary>
        public int LocVarsAtContinue = -1;
        public Dictionary<string, int> Labels = new();
        /// <summary>Forward gotos waiting for their label. ClosePc is a placeholder Close instruction
        /// emitted before the jump (or -1), patched if the goto turns out to leave a &lt;close&gt; scope.</summary>
        public List<(GotoStat Stat, int Pc, int ClosePc)> PendingGotos = new();
        public int FirstLocVar;
        /// <summary>Lowest register of a to-be-closed variable declared in this block, or -1.</summary>
        public int TbcReg = -1;
        /// <summary>Lexical <c>defer</c> statements registered in this block (emitted LIFO on every exit).</summary>
        public List<DeferStat> Defers = new();
    }

    private sealed class FuncState
    {
        public FuncState? Parent;
        public FuncInfo Info = null!;
        public Proto Proto = new();
        public List<Instruction> Code = new();
        public List<int> Lines = new();
        public List<Value> K = new();
        public Dictionary<string, int> KStr = new();
        public Dictionary<long, int> KInt = new();
        public Dictionary<long, int> KFloat = new();
        public int KNil = -1, KTrue = -1, KFalse = -1;
        public List<Proto> Protos = new();
        public int FreeReg;
        public int MaxReg;
        /// <summary>Registers below this hold active local variables.</summary>
        public int ActiveTop;
        public BlockScope? Block;
        public int Line;
        public List<(string Name, int Reg, int Start, int End)> LocVars = new();
    }

    private readonly string _file;
    private readonly string _chunkName;
    private FuncState _fs = null!;
    private bool _intrinsics;

    // f(x) where f is a global math built-in called with exactly one single-valued argument.
    private bool IsIntrinsicCall(Expr e, out MathFn fn)
    {
        fn = default;
        return _intrinsics && e is CallExpr { Macro: null, Callee: NameExpr { Symbol: null } callee, Args.Count: 1 } call
            && MathBuiltins.TryGet(callee.Name, out fn) && !IsMulti(call.Args[0]);
    }

    private BytecodeCompiler(string file, string chunkName) { _file = file; _chunkName = chunkName; }

    /// <summary>Compiles a chunk to the prototype of its main function.</summary>
    /// <param name="intrinsics">Compile calls to the global math built-ins (sin, log2, ...) to the
    /// MathFn instruction. Only sound when the program was type-checked: the checker guarantees
    /// those globals are constants that still name the built-ins.</param>
    public static Proto Compile(Chunk chunk, string? chunkName = null, bool intrinsics = false)
    {
        try
        {
            Resolver.Resolve(chunk);
            var c = new BytecodeCompiler(chunk.FileName, chunkName ?? chunk.FileName) { _intrinsics = intrinsics, _classTags = chunk.ClassTags };
            return c.Function(chunk.Main, "main chunk");
        }
        catch (InsufficientExecutionStackException)
        {
            // e.g. an operator chain with tens of thousands of terms: the tree is too deep to walk
            throw new CameoSyntaxException(new Diagnostic(chunk.FileName, 1, 1, "program is too deeply nested for the available stack"));
        }
    }

    private CameoSyntaxException Error(Node n, string msg) => new(new Diagnostic(_file, n.Line, n.Col, msg));

    // ================================================================== emit helpers

    private int Emit(OpCode op, int a = 0, int b = 0, int c = 0)
    {
        _fs.Code.Add(new Instruction(op, a, b, c));
        _fs.Lines.Add(_fs.Line);
        return _fs.Code.Count - 1;
    }

    private int Pc => _fs.Code.Count;

    private void SetLine(Node n)
    {
        if (n.Line > 0) _fs.Line = n.Line;
    }

    private int EmitJump(OpCode op = OpCode.Jmp, int a = 0) => Emit(op, a, 0, 0);

    private void PatchJump(int at, int target)
    {
        Instruction i = _fs.Code[at];
        _fs.Code[at] = new Instruction(i.Op, i.A, target - (at + 1), i.C);
    }

    private void PatchHere(List<int> jumps)
    {
        foreach (int j in jumps) PatchJump(j, Pc);
    }

    private int Alloc(int n = 1)
    {
        int r = _fs.FreeReg;
        _fs.FreeReg += n;
        Touch(_fs.FreeReg);
        return r;
    }

    private void Touch(int top)
    {
        if (top > _fs.MaxReg) _fs.MaxReg = top;
        if (top > 60000) throw new CameoSyntaxException(new Diagnostic(_file, _fs.Line, 1, "function or expression too complex (too many registers)"));
    }

    private bool IsTopTemp(int reg) => reg == _fs.FreeReg - 1 && reg >= _fs.ActiveTop;

    private int KString(string s)
    {
        if (!_fs.KStr.TryGetValue(s, out int idx))
        {
            idx = _fs.K.Count;
            // Interned, so that equal names in different functions (and the runtime's own
            // metamethod names) are the same object and table lookups hit on reference equality.
            _fs.K.Add(Value.FromString(string.Intern(s)));
            _fs.KStr[s] = idx;
        }
        return idx;
    }

    private int KInt(long v)
    {
        if (!_fs.KInt.TryGetValue(v, out int idx))
        {
            idx = _fs.K.Count;
            _fs.K.Add(Value.FromInt(v));
            _fs.KInt[v] = idx;
        }
        return idx;
    }

    private int KFloat(double v)
    {
        long bits = BitConverter.DoubleToInt64Bits(v);
        if (!_fs.KFloat.TryGetValue(bits, out int idx))
        {
            idx = _fs.K.Count;
            _fs.K.Add(Value.FromFloat(v));
            _fs.KFloat[bits] = idx;
        }
        return idx;
    }

    private int KNil()
    {
        if (_fs.KNil < 0) { _fs.KNil = _fs.K.Count; _fs.K.Add(Value.Nil); }
        return _fs.KNil;
    }

    private int KBool(bool b)
    {
        if (b)
        {
            if (_fs.KTrue < 0) { _fs.KTrue = _fs.K.Count; _fs.K.Add(Value.True); }
            return _fs.KTrue;
        }
        if (_fs.KFalse < 0) { _fs.KFalse = _fs.K.Count; _fs.K.Add(Value.False); }
        return _fs.KFalse;
    }

    // ================================================================== functions

    private List<((int StartLine, int StartCol, int EndLine, int EndCol) Range, ClassTag Tag)>? _classTags;

    // The class declaration (the innermost) that contains this place in the source.
    private ClassTag? ClassTagAt(int line, int col)
    {
        if (_classTags == null) return null;
        ClassTag? best = null;
        (int, int) bestStart = (-1, -1);
        foreach (var (r, tag) in _classTags)
        {
            bool inside = (line > r.StartLine || (line == r.StartLine && col >= r.StartCol)) && (line < r.EndLine || (line == r.EndLine && col <= r.EndCol));
            if (inside && (r.StartLine, r.StartCol).CompareTo(bestStart) > 0) { best = tag; bestStart = (r.StartLine, r.StartCol); }
        }
        return best;
    }

    private Proto Function(FunctionBody body, string name)
    {
        var info = (FuncInfo)body.ScopeInfo!;
        var fs = new FuncState { Parent = _fs, Info = info, Line = body.Line };
        FuncState? saved = _fs;
        _fs = fs;
        Proto p = fs.Proto;
        p.Name = name;
        p.ChunkName = _chunkName;
        p.LineDefined = body.Line;
        p.NumParams = body.Params.Count;
        p.NumericParameters = _intrinsics ? body.Params.Select(parameter => parameter.NumericHint).ToArray() : [];
        p.IsVarArg = body.IsVarArg;
        p.ClassTag = ClassTagAt(body.Line, body.Col);
        p.IsCameoMethod = body.IsCameoMethod;
        if (Stdlib.SqlTranslator.Single(body) != null) p.Source = body;

        EnterBlock(false);
        foreach (Param prm in body.Params)
        {
            var sym = (LocalSym)prm.Symbol!;
            sym.Reg = Alloc();
        }
        fs.ActiveTop = fs.FreeReg;
        foreach (Param prm in body.Params)
        {
            var sym = (LocalSym)prm.Symbol!;
            if (prm.Default != null)
            {
                SetLine(prm.Default);
                Emit(OpCode.Eq, 0, sym.Reg, ~KNil()); // if param ~= nil, skip default
                int skipDef = EmitJump();
                ExprTo(prm.Default, sym.Reg);
                PatchJump(skipDef, Pc);
            }
            if (sym.Captured) Emit(OpCode.NewBox, sym.Reg);
            fs.LocVars.Add((sym.Name, sym.Reg, 0, -1));
        }
        foreach (LocalSym forward in info.Forwards ?? [])
        {
            int reg = Alloc();
            Emit(OpCode.LoadNil, reg, 0);
            DeclareLocal(forward, reg);
        }
        BlockStats(body.Body);
        fs.Line = body.EndLine > 0 ? body.EndLine : fs.Line;
        if (fs.Block!.TbcReg >= 0) Emit(OpCode.Close, 0);
        Emit(OpCode.Return, 0, 1);
        BlockScope top = fs.Block!;
        if (top.PendingGotos.Count > 0)
        {
            GotoStat g = top.PendingGotos[0].Stat;
            throw Error(g, $"no visible label '{g.Label}' for goto");
        }
        CloseLocVars(top);
        fs.Block = null;

        p.LocVars = fs.LocVars.Select(lv => new LocVar(lv.Name, lv.Reg, lv.Start, lv.End)).ToArray();
        p.Code = fs.Code.ToArray();
        p.Lines = fs.Lines.ToArray();
        p.K = fs.K.ToArray();
        p.Protos = fs.Protos.ToArray();
        p.MaxStack = fs.MaxReg + 2;
        p.FinishConstants();
        var ups = new UpvalDesc[info.Upvalues.Count];
        for (int i = 0; i < ups.Length; i++)
        {
            LocalSym sym = info.Upvalues[i];
            if (sym.Owner == info.Parent) ups[i] = new UpvalDesc(true, sym.Reg, sym.Name);
            else ups[i] = new UpvalDesc(false, info.Parent!.UpvalueIndex[sym], sym.Name);
        }
        p.Upvals = ups;
        _fs = saved!;
        return p;
    }

    /// <summary>Compiles a nested function and emits the instruction that creates its closure in <paramref name="dst"/>.</summary>
    private void ClosureTo(FunctionBody body, string name, int dst, Node at)
    {
        Proto p = Function(body, name);
        _fs.Protos.Add(p);
        SetLine(at);
        Emit(OpCode.Closure, dst, _fs.Protos.Count - 1);
    }

    private static string FuncName(string name, FunctionBody body) =>
        name == "anonymous" ? $"function <line {body.Line}>" : $"function '{name}'";

    // ================================================================== blocks

    private void EnterBlock(bool isLoop)
    {
        _fs.Block = new BlockScope { Parent = _fs.Block, SavedFreeReg = _fs.FreeReg, IsLoop = isLoop, FirstLocVar = _fs.LocVars.Count };
    }

    // Name of the label statement directly before the statement being compiled, if any.
    private string? _loopLabel;

    private bool HasPendingDefers(BlockScope? upTo)
    {
        for (BlockScope? b = _fs.Block; b != null; b = b.Parent)
        {
            if (b.Defers.Count > 0) return true;
            if (b == upTo) break;
        }
        return false;
    }

    private void EmitDefers(BlockScope? upTo)
    {
        // Snapshot blocks from innermost up to `upTo`, then emit each block's defers in LIFO order.
        // While emitting a block's defers, temporarily clear its Defers list to prevent accidental recursion.
        for (BlockScope? b = _fs.Block; b != null; b = b.Parent)
        {
            if (b.Defers.Count > 0)
            {
                List<DeferStat> snapshot = b.Defers;
                b.Defers = new List<DeferStat>();
                try
                {
                    for (int i = snapshot.Count - 1; i >= 0; i--)
                    {
                        DeferStat df = snapshot[i];
                        SetLine(df);
                        Block(df.Body);
                        _fs.FreeReg = _fs.ActiveTop;
                    }
                }
                finally
                {
                    b.Defers = snapshot;
                }
            }
            if (b == upTo) break;
        }
    }

    private void LeaveBlock()
    {
        BlockScope b = _fs.Block!;
        if (b.Defers.Count > 0)
            EmitDefers(b);
        if (b.TbcReg >= 0)
        {
            // gotos that jump out of this block must close its <close> variables first
            foreach (var g in b.PendingGotos)
            {
                if (g.ClosePc < 0) continue;
                Instruction c = _fs.Code[g.ClosePc];
                if (b.TbcReg < c.A) _fs.Code[g.ClosePc] = new Instruction(OpCode.Close, b.TbcReg);
            }
            Emit(OpCode.Close, b.TbcReg);
        }
        CloseLocVars(b);
        _fs.Block = b.Parent;
        _fs.FreeReg = b.SavedFreeReg;
        _fs.ActiveTop = b.SavedFreeReg;
        // Unresolved gotos may still find their label in an enclosing block.
        if (b.PendingGotos.Count > 0)
        {
            if (b.Parent == null) return;
            b.Parent.PendingGotos.AddRange(b.PendingGotos);
        }
    }

    private void CloseLocVars(BlockScope b)
    {
        for (int i = b.FirstLocVar; i < _fs.LocVars.Count; i++)
        {
            var lv = _fs.LocVars[i];
            if (lv.End < 0) _fs.LocVars[i] = (lv.Name, lv.Reg, lv.Start, Pc);
        }
    }

    private void Block(Block b, bool isLoop = false)
    {
        EnterBlock(isLoop);
        BlockStats(b);
        LeaveBlock();
    }

    private void BlockStats(Block b)
    {
        _pendingLabel = null; // a label names a loop only within its own block
        foreach (Stat s in b.Stats)
        {
            SetLine(s);
            Statement(s);
            // temporaries die at the end of each statement
            _fs.FreeReg = _fs.ActiveTop;
        }
        _pendingLabel = null;
    }

    private void DeclareLocal(LocalSym sym, int reg)
    {
        sym.Reg = reg;
        if (sym.Captured) Emit(OpCode.NewBox, reg);
        _fs.LocVars.Add((sym.Name, reg, Pc, -1));
        if (reg + 1 > _fs.ActiveTop) _fs.ActiveTop = reg + 1;
    }

    // ================================================================== statements

    private void Statement(Stat s)
    {
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack(); // deep nesting becomes an error, not a crash
        // `::name::` directly before a loop names that loop
        string? label = _pendingLabel;
        _pendingLabel = (s as LabelStat)?.Name;
        _loopLabel = s is WhileStat or RepeatStat or ForNumStat or ForInStat ? label : null;
        switch (s)
        {
            case LocalStat l: LocalStatement(l); break;
            case GlobalStat g: GlobalStatement(g); break;
            case AssignStat a: Assign(a); break;
            case CallStat c:
                if (c.Call is CallExpr { IsNewTypeCast: true } ntc) ExprTo(ntc.Args[0], Alloc());
                else if (c.Call.Macro != null || IsIntrinsicCall(c.Call, out _)) ExprTo(c.Call, Alloc());
                else Call(c.Call, -1, 0);
                break;
            case DoStat d: Block(d.Body); break;
            case DeferStat df: _fs.Block!.Defers.Add(df); break;
            case WhileStat w: While(w); break;
            case RepeatStat r: Repeat(r); break;
            case IfStat i: If(i); break;
            case ForNumStat f: ForNum(f); break;
            case ForInStat f: ForIn(f); break;
            case FunctionStat f: FunctionStatement(f); break;
            case LocalFunctionStat lf:
                {
                    var sym = (LocalSym)lf.Name.Symbol!;
                    if (sym.Forward)
                    {
                        int fn = Alloc();
                        ClosureTo(lf.Body, FuncName(lf.Name.Name, lf.Body), fn, lf);
                        Emit(OpCode.SetBox, sym.Reg, fn);
                        break;
                    }
                    int reg = Alloc();
                    if (sym.Captured)
                    {
                        // the function may refer to itself: create the box first
                        Emit(OpCode.LoadNil, reg, 0);
                        DeclareLocal(sym, reg);
                        int tmp = Alloc();
                        ClosureTo(lf.Body, FuncName(lf.Name.Name, lf.Body), tmp, lf);
                        Emit(OpCode.SetBox, reg, tmp);
                    }
                    else
                    {
                        sym.Reg = reg;
                        ClosureTo(lf.Body, FuncName(lf.Name.Name, lf.Body), reg, lf);
                        _fs.LocVars.Add((sym.Name, reg, Pc, -1));
                        _fs.ActiveTop = reg + 1;
                    }
                    break;
                }
            case GlobalFunctionStat gf:
                {
                    int tmp = Alloc();
                    ClosureTo(gf.Body, FuncName(gf.Name, gf.Body), tmp, gf);
                    Emit(OpCode.SetGlobal, tmp, KString(gf.Name));
                    break;
                }
            case ReturnStat r: Return(r); break;
            case MatchStat ms: CompileCameoMatch(ms.Match, -1); break;
            case CameoImportStat imp: CompileCameoImport(imp); break;
            case BreakStat br:
                {
                    BlockScope? b = _fs.Block;
                    while (b != null && !(b.IsLoop && (br.Label == null || b.LoopLabel == br.Label))) b = b.Parent;
                    if (b == null) throw Error(s, br.Label == null ? "break outside a loop" : $"no enclosing loop is labelled '{br.Label}'");
                    if (HasPendingDefers(b)) EmitDefers(b);
                    int tbc = PendingTbcReg(b);
                    if (tbc >= 0) Emit(OpCode.Close, tbc);
                    b.Breaks.Add(EmitJump());
                    break;
                }
            case ContinueStat ct:
                {
                    BlockScope? b = _fs.Block;
                    while (b != null && !(b.IsLoopBody && (ct.Label == null || b.LoopLabel == ct.Label))) b = b.Parent;
                    if (b == null) throw Error(s, ct.Label == null ? "continue outside a loop" : $"no enclosing loop is labelled '{ct.Label}'");
                    if (HasPendingDefers(b)) EmitDefers(b);
                    // leaving the body early closes its <close> variables, as reaching its end does
                    int tbc = PendingTbcReg(b);
                    if (tbc >= 0) Emit(OpCode.Close, tbc);
                    if (b.LocVarsAtContinue < 0) b.LocVarsAtContinue = _fs.LocVars.Count;
                    b.Continues.Add(EmitJump());
                    break;
                }
            case GotoStat g: Goto(g); break;
            case LabelStat l: Label(l); break;
            case TypeDeclStat t: TypeDecl(t); break;
            case MacroExpStat: break;
            default: throw Error(s, "internal error: unknown statement " + s.GetType().Name);
        }
    }

    private void LocalStatement(LocalStat l)
    {
        int n = l.Names.Count;
        int @base = _fs.FreeReg;
        ExprListTo(l.Values, n);
        for (int i = 0; i < n; i++) DeclareLocal((LocalSym)l.Names[i].Symbol!, @base + i);
        for (int i = 0; i < n; i++)
        {
            if (l.Names[i].Attrib != "close") continue;
            if (n > 1) throw Error(l.Names[i], "a <close> variable must be declared on its own");
            SetLine(l);
            Emit(OpCode.Tbc, @base + i);
            if (_fs.Block!.TbcReg < 0) _fs.Block.TbcReg = @base + i;
        }
    }

    // Lowest to-be-closed register among the blocks from the current one up to (and including) `upTo`
    // (the whole function when null), or -1.
    private int PendingTbcReg(BlockScope? upTo)
    {
        int reg = -1;
        for (BlockScope? b = _fs.Block; b != null; b = b.Parent)
        {
            if (b.TbcReg >= 0) reg = b.TbcReg;
            if (b == upTo) break;
        }
        return reg;
    }

    private void GlobalStatement(GlobalStat g)
    {
        if (g.Values.Count == 0) return; // declaration only
        int n = g.Names.Count;
        int @base = _fs.FreeReg;
        ExprListTo(g.Values, n);
        for (int i = 0; i < n; i++) Emit(OpCode.SetGlobal, @base + i, KString(g.Names[i].Name));
    }

    /// <summary>
    /// Evaluates an expression list into <paramref name="want"/> consecutive registers starting at FreeReg
    /// (adjusting with nils / dropping extras like Lua). On return FreeReg is past them.
    /// </summary>
    private void ExprListTo(List<Expr> values, int want)
    {
        int @base = _fs.FreeReg;
        int count = values.Count;
        for (int i = 0; i < count; i++)
        {
            Expr e = values[i];
            bool last = i == count - 1;
            if (i < want)
            {
                if (last && IsMulti(e) && want - i > 1)
                {
                    Multi(e, want - i);
                }
                else
                {
                    int r = Alloc();
                    ExprTo(e, r);
                }
            }
            else
            {
                // extra value: evaluate for side effects only
                int mark = _fs.FreeReg;
                if ((e is CallExpr || e is MethodCallExpr) && e.Macro == null && !IsIntrinsicCall(e, out _)) Call(e, -1, 0);
                else if (!IsPure(e)) ExprTo(e, Alloc());
                _fs.FreeReg = mark;
            }
        }
        int have = _fs.FreeReg - @base;
        if (have < want)
        {
            int r = Alloc(want - have);
            Emit(OpCode.LoadNil, r, want - have - 1);
        }
        _fs.FreeReg = @base + want;
    }

    private static bool IsPure(Expr e) => e is NilExpr or BoolExpr or NumberExpr or StringExpr or NameExpr or FunctionExpr or VarargExpr;

    private static Expr StripCasts(Expr e)
    {
        while (e is CastExpr c) e = c.Inner;
        return e;
    }

    /// <summary>Expressions that can yield several values (calls and `...`, possibly behind `as`).</summary>
    private bool IsMulti(Expr e)
    {
        e = StripCasts(e);
        return e.Macro == null
            && (e is CallExpr { IsNewTypeCast: false } or MethodCallExpr or VarargExpr)
            && !IsIntrinsicCall(e, out _);
    }

    /// <summary>Evaluates a multi-value expression leaving <paramref name="want"/> values (or all, if -1)
    /// in registers starting at the current FreeReg. Returns the first register.</summary>
    private int Multi(Expr e, int want)
    {
        e = StripCasts(e);
        if (e is VarargExpr)
        {
            SetLine(e);
            int r = _fs.FreeReg;
            if (want >= 0) Alloc(want); else Touch(r + 1);
            Emit(OpCode.VarArg, r, 0, want + 1);
            return r;
        }
        return Call(e, -1, want);
    }

    private void Assign(AssignStat a)
    {
        if (a.Targets.Count == 1 && a.Values.Count == 1)
        {
            Expr target = a.Targets[0];
            Expr value = a.Values[0];
            if (target is NameExpr n)
            {
                if (n.Symbol is LocalSym sym && sym.Owner == _fs.Info && !sym.Captured)
                {
                    if (WritesDestinationEarly(value))
                    {
                        int tmp = Alloc();
                        ExprTo(value, tmp);
                        Emit(OpCode.Move, sym.Reg, tmp);
                    }
                    else ExprTo(value, sym.Reg);
                }
                else StoreName(n, ExprToRK(value));
                return;
            }
            var ix = (IndexExpr)target;
            int obj = ExprToAnyReg(ix.Object);
            if (ix.Key is StringExpr sk)
            {
                int v = ExprToRK(value);
                SetLine(ix);
                Emit(OpCode.SetField, obj, KString(sk.Value), v);
            }
            else
            {
                int k = IndexKeyToRK(ix);
                int v = ExprToRK(value);
                SetLine(ix);
                Emit(OpCode.SetTable, obj, k, v);
            }
            return;
        }

        // General case: evaluate all target operands and all values first, then assign.
        int nt = a.Targets.Count;
        var objs = new int[nt];
        var keys = new int[nt];
        for (int i = 0; i < nt; i++)
        {
            if (a.Targets[i] is IndexExpr ix)
            {
                objs[i] = Alloc();
                ExprTo(ix.Object, objs[i]);
                if (ix.Key is StringExpr or NumberExpr) keys[i] = IndexKeyToRK(ix);
                else if (ix.CameoTupleOffset != 0)
                {
                    keys[i] = IndexKeyToRK(ix);
                }
                else
                {
                    keys[i] = Alloc();
                    ExprTo(ix.Key, keys[i]);
                }
            }
        }
        int vbase = _fs.FreeReg;
        ExprListTo(a.Values, nt);
        for (int i = nt - 1; i >= 0; i--)
        {
            Expr target = a.Targets[i];
            SetLine(target);
            if (target is NameExpr n)
            {
                if (n.Symbol is LocalSym sym && sym.Owner == _fs.Info && !sym.Captured) Emit(OpCode.Move, sym.Reg, vbase + i);
                else StoreName(n, vbase + i);
            }
            else Emit(OpCode.SetTable, objs[i], keys[i], vbase + i);
        }
    }

    // True if compiling `e` directly into a variable's register could overwrite the variable
    // before `e` has finished reading it (x = x or y, x = {x}).
    private static bool WritesDestinationEarly(Expr e)
    {
        while (true)
        {
            if (e is ParenExpr p) e = p.Inner;
            else if (e is CastExpr c) e = c.Inner;
            else break;
        }
        return e.Macro != null || e is TableExpr or IsExpr || e is BinaryExpr { Op: BinaryOp.And or BinaryOp.Or };
    }

    /// <summary>Stores RK operand <paramref name="rk"/> into a variable (captured local, upvalue or global).</summary>
    private void StoreName(NameExpr n, int rk)
    {
        SetLine(n);
        if (n.Symbol is LocalSym sym)
        {
            if (sym.Owner == _fs.Info)
            {
                if (sym.Captured) Emit(OpCode.SetBox, sym.Reg, rk);
                else if (rk >= 0) Emit(OpCode.Move, sym.Reg, rk);
                else Emit(OpCode.LoadK, sym.Reg, ~rk);
            }
            else Emit(OpCode.SetUpval, rk, _fs.Info.UpvalueIndex[sym]);
        }
        else Emit(OpCode.SetGlobal, rk, KString(n.Name));
    }

    private void While(WhileStat w)
    {
        string? label = _loopLabel; // read now: compiling the loop's own expressions may reset it
        int top = Pc;
        var exits = new List<int>();
        CondJump(w.Cond, false, exits);
        _fs.FreeReg = _fs.ActiveTop;
        EnterBlock(true);
        BlockScope scope = _fs.Block!;
        scope.LoopLabel = label;
        scope.IsLoopBody = true;
        BlockStats(w.Body);
        LeaveBlock();
        foreach (int j in scope.Continues) PatchJump(j, top);
        PatchJump(EmitJump(), top);
        PatchHere(exits);
        PatchHere(scope.Breaks);
    }

    private void Repeat(RepeatStat r)
    {
        _repeatStack.Push(r);
        try { RepeatCore(r); }
        finally { _repeatStack.Pop(); }
    }

    private void RepeatCore(RepeatStat r)
    {
        string? label = _loopLabel; // read now: compiling the loop's own expressions may reset it
        int top = Pc;
        EnterBlock(true);
        BlockScope scope = _fs.Block!;
        scope.LoopLabel = label;
        scope.IsLoopBody = true;
        BlockStats(r.Body);
        if (scope.Continues.Count > 0)
        {
            // `continue` jumps to the condition, which can see the body's locals: one declared
            // after the continue would be read without ever having been set.
            if (SkippedLocalUsed(r.Cond, scope) is { } skipped)
                throw Error(r.Cond, $"'continue' skips the declaration of local '{skipped}', which the 'until' condition uses");
            PatchHere(scope.Continues);
        }
        SetLine(r.Cond);
        var again = new List<int>();
        CondJump(r.Cond, false, again);
        if (scope.TbcReg >= 0)
        {
            // The body's <close> variables must also be closed when looping back.
            int reg = scope.TbcReg;
            LeaveBlock();               // exit path: closes, then skips the loop-back code
            int skip = EmitJump();
            PatchHere(again);
            Emit(OpCode.Close, reg);
            PatchJump(EmitJump(), top);
            PatchJump(skip, Pc);
        }
        else
        {
            LeaveBlock();
            foreach (int j in again) PatchJump(j, top);
        }
        PatchHere(scope.Breaks);
    }

    // The name of a local of the repeat body that was declared after the body's first
    // `continue` and is used by the loop condition, or null.
    private string? SkippedLocalUsed(Expr cond, BlockScope body)
    {
        var skipped = new HashSet<LocalSym>();
        foreach (Stat s in ((RepeatStat)_repeatStack.Peek()).Body.Stats)
        {
            foreach (AttribName n in s switch
            {
                LocalStat l => l.Names,
                LocalFunctionStat lf => new List<AttribName> { lf.Name },
                _ => new List<AttribName>(),
            })
            {
                if (n.Symbol is LocalSym sym && _fs.LocVars.FindLastIndex(v => v.Name == sym.Name && v.Reg == sym.Reg) >= body.LocVarsAtContinue)
                    skipped.Add(sym);
            }
        }
        return skipped.Count == 0 ? null : FindUse(cond, skipped);
    }

    private static string? FindUse(Expr? e, HashSet<LocalSym> syms)
    {
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        switch (e)
        {
            case null: return null;
            case NameExpr n: return n.Symbol is LocalSym s && syms.Contains(s) ? s.Name : null;
            case IndexExpr i: return FindUse(i.Object, syms) ?? FindUse(i.Key, syms);
            case CallExpr c: return FindUse(c.Callee, syms) ?? c.Args.Select(a => FindUse(a, syms)).FirstOrDefault(x => x != null);
            case MethodCallExpr m: return FindUse(m.Object, syms) ?? m.Args.Select(a => FindUse(a, syms)).FirstOrDefault(x => x != null);
            case TableExpr t: return t.Items.Select(it => FindUse(it.Key, syms) ?? FindUse(it.Value, syms)).FirstOrDefault(x => x != null);
            case CameoListExpr l: return l.Items.Select(it => FindUse(it, syms)).FirstOrDefault(x => x != null);
            case CameoListCompExpr c:
                return c.Clauses.Select(cl => FindUse(cl.Iterable, syms) ?? FindUse(cl.Limit, syms) ?? FindUse(cl.Filter, syms)).FirstOrDefault(x => x != null) ?? FindUse(c.Body, syms);
            case CameoSetExpr se: return se.Items.Select(it => FindUse(it, syms)).FirstOrDefault(x => x != null);
            case CameoSetCompExpr sc:
                return sc.Clauses.Select(cl => FindUse(cl.Iterable, syms) ?? FindUse(cl.Limit, syms) ?? FindUse(cl.Filter, syms)).FirstOrDefault(x => x != null) ?? FindUse(sc.Body, syms);
            case CameoDictExpr d: return d.Entries.Select(kv => FindUse(kv.Key, syms) ?? FindUse(kv.Value, syms)).FirstOrDefault(x => x != null);
            case CameoDictCompExpr dc:
                return dc.Clauses.Select(cl => FindUse(cl.Iterable, syms) ?? FindUse(cl.Limit, syms) ?? FindUse(cl.Filter, syms)).FirstOrDefault(x => x != null) ?? FindUse(dc.Key, syms) ?? FindUse(dc.Value, syms);
            case CameoSliceExpr sl: return FindUse(sl.Object, syms) ?? FindUse(sl.Start, syms) ?? FindUse(sl.End, syms);
            case CameoIfExpr ie:
                return ie.Branches.Select(br => FindUse(br.Cond, syms) ?? FindUse(br.ExprBody, syms)).FirstOrDefault(x => x != null);
            case CameoWithExpr we:
                return FindUse(we.Source, syms) ?? we.Updates.Select(u => FindUse(u.Value, syms)).FirstOrDefault(x => x != null);
            case CameoMatchExpr m:
                return FindUse(m.Scrutinee, syms) ?? m.Arms.Select(a => FindUse(a.Guard, syms) ?? FindUse(a.ExprBody, syms)).FirstOrDefault(x => x != null);
            case CameoRangeCheckExpr rc: return FindUse(rc.Value, syms) ?? FindUse(rc.Low, syms) ?? FindUse(rc.High, syms);
            case BinaryExpr b: return FindUse(b.Left, syms) ?? FindUse(b.Right, syms);
            case UnaryExpr u: return FindUse(u.Operand, syms);
            case ParenExpr p: return FindUse(p.Inner, syms);
            case CastExpr c: return FindUse(c.Inner, syms);
            case IsExpr i: return FindUse(i.Inner, syms);
            default: return null; // literals; a function literal captures the variable, it does not read it now
        }
    }

    private readonly Stack<Stat> _repeatStack = new();
    private string? _pendingLabel;

    private void If(IfStat s)
    {
        var toEnd = new List<int>();
        for (int i = 0; i < s.Clauses.Count; i++)
        {
            var (cond, body) = s.Clauses[i];
            SetLine(cond);
            var skip = new List<int>();
            CondJump(cond, false, skip);
            _fs.FreeReg = _fs.ActiveTop;
            Block(body);
            bool more = i < s.Clauses.Count - 1 || s.Else != null;
            if (more) toEnd.Add(EmitJump());
            PatchHere(skip);
        }
        if (s.Else != null) Block(s.Else);
        PatchHere(toEnd);
    }

    private void ForNum(ForNumStat f)
    {
        string? label = _loopLabel; // read now: compiling the loop's own expressions may reset it
        EnterBlock(true);
        BlockScope scope = _fs.Block!;
        scope.LoopLabel = label;
        int @base = Alloc(4);
        ExprTo(f.Start, @base);
        ExprTo(f.Limit, @base + 1);
        if (f.Step != null) ExprTo(f.Step, @base + 2);
        else Emit(OpCode.LoadInt, @base + 2, 1);
        _fs.FreeReg = @base + 4;
        _fs.ActiveTop = @base + 4;
        SetLine(f);
        int prep = Emit(OpCode.ForPrep, @base);
        int bodyStart = Pc;
        EnterBlock(false);
        BlockScope body = _fs.Block!;
        body.IsLoopBody = true;
        body.LoopLabel = scope.LoopLabel;
        DeclareLocal((LocalSym)f.Var.Symbol!, @base + 3);
        BlockStats(f.Body);
        LeaveBlock();
        PatchHere(body.Continues);
        _fs.ActiveTop = @base + 4;
        SetLine(f);
        int loop = Emit(OpCode.ForLoop, @base);
        PatchJump(loop, bodyStart);
        PatchJump(prep, Pc);
        PatchHere(scope.Breaks);
        LeaveBlock();
    }

    private void ForIn(ForInStat f)
    {
        string? label = _loopLabel; // read now: compiling the loop's own expressions may reset it
        EnterBlock(true);
        BlockScope scope = _fs.Block!;
        scope.LoopLabel = label;
        int @base = _fs.FreeReg;
        bool useCameoIter = f.CameoIterCount > 0 || (f.CameoIterCount == 0 && f.CameoForIn && f.Exprs.Count == 1);
        if (useCameoIter)
        {
            int arity = f.CameoIterCount > 0 ? f.CameoIterCount : (f.Names.Count == 1 ? 1 : 2);
            int fnReg = Alloc(); // == @base
            Emit(OpCode.GetGlobal, fnReg, KString(arity == 1 ? "__cameo_iter1" : "__cameo_iter2"));
            if (f.CameoIterCount == 0 && IsMulti(f.Exprs[0]))
            {
                Multi(f.Exprs[0], -1);
                Emit(OpCode.Call, @base, 0, 4); // variable args -> 3 iterator results
            }
            else
            {
                int argReg = Alloc(); // == @base + 1
                ExprTo(f.Exprs[0], argReg);
                Emit(OpCode.Call, @base, 2, 4); // 1 arg -> 3 iterator results
            }
            _fs.FreeReg = @base + 3;
            Touch(@base + 3);
            if (f.ClosesIterator) // the second iterator result releases what the loop reads from, however the loop ends
            {
                Emit(OpCode.Tbc, @base + 1);
                scope.TbcReg = @base + 1;
            }
        }
        else
        {
            ExprListTo(f.Exprs, 3);
        }
        int nvars = f.Names.Count;
        Alloc(nvars);
        Touch(@base + 3 + Math.Max(nvars, 3) + 2);
        _fs.ActiveTop = _fs.FreeReg;
        SetLine(f);
        int toCall = EmitJump();
        int bodyStart = Pc;
        EnterBlock(false);
        BlockScope body = _fs.Block!;
        body.IsLoopBody = true;
        body.LoopLabel = scope.LoopLabel;
        for (int i = 0; i < nvars; i++) DeclareLocal((LocalSym)f.Names[i].Symbol!, @base + 3 + i);
        BlockStats(f.Body);
        LeaveBlock();
        PatchHere(body.Continues);
        _fs.ActiveTop = @base + 3 + nvars;
        PatchJump(toCall, Pc);
        SetLine(f);
        bool one = useCameoIter && nvars == 1; // the iterator says whether a nil is an element or the end
        Emit(OpCode.TForCall, @base, 0, one ? 2 : nvars);
        int loop = Emit(OpCode.TForLoop, @base, 0, one ? 1 : 0);
        PatchJump(loop, bodyStart);
        PatchHere(scope.Breaks);
        LeaveBlock();
    }

    private void FunctionStatement(FunctionStat f)
    {
        string name = f.Root.Name + (f.Path.Count > 0 ? (f.IsMethod
            ? (f.Path.Count > 1 ? "." + string.Join(".", f.Path.Take(f.Path.Count - 1)) : "") + ":" + f.Path[^1]
            : "." + string.Join(".", f.Path)) : "");
        if (f.Path.Count == 0)
        {
            if (f.Root.Symbol is LocalSym sym && sym.Owner == _fs.Info && !sym.Captured)
            {
                ClosureTo(f.Body, FuncName(name, f.Body), sym.Reg, f);
            }
            else
            {
                int tmp = Alloc();
                ClosureTo(f.Body, FuncName(name, f.Body), tmp, f);
                StoreName(f.Root, tmp);
            }
            return;
        }
        int obj = ExprToAnyReg(f.Root);
        for (int i = 0; i < f.Path.Count - 1; i++)
        {
            int next = Alloc();
            Emit(OpCode.GetField, next, obj, KString(f.Path[i]));
            obj = next;
        }
        int fn = Alloc();
        ClosureTo(f.Body, FuncName(name, f.Body), fn, f);
        Emit(OpCode.SetField, obj, KString(f.Path[^1]), fn);
    }

    private void Return(ReturnStat r)
    {
        int n = r.Values.Count;
        // Inside the scope of <close> variables or active `defer` statements they run after the
        // return values have been computed, and the call in `return f()` cannot be a tail call.
        bool hasDefers = HasPendingDefers(null);
        bool hasTbc = PendingTbcReg(null) >= 0;
        bool closing = hasTbc || hasDefers;
        void RunDefersPreserving(int protectedTop)
        {
            if (!hasDefers) return;
            int savedActive = _fs.ActiveTop;
            int savedFree = _fs.FreeReg;
            if (protectedTop > _fs.ActiveTop) _fs.ActiveTop = protectedTop;
            _fs.FreeReg = _fs.ActiveTop;
            EmitDefers(null);
            _fs.ActiveTop = savedActive;
            _fs.FreeReg = savedFree;
        }
        if (n == 0)
        {
            RunDefersPreserving(_fs.ActiveTop);
            if (hasTbc) Emit(OpCode.Close, 0);
            Emit(OpCode.Return, 0, 1);
            return;
        }
        if (r.FixedCount > 0)
        {
            // the last call gives more values than are declared: keep the declared ones
            int first = _fs.FreeReg;
            for (int i = 0; i < n - 1; i++) ExprTo(r.Values[i], Alloc());
            Multi(r.Values[n - 1], r.FixedCount - (n - 1));
            SetLine(r);
            RunDefersPreserving(first + r.FixedCount);
            if (hasTbc) Emit(OpCode.Close, 0);
            Emit(OpCode.Return, first, r.FixedCount + 1);
            return;
        }
        if (n == 1)
        {
            Expr v = r.Values[0];
            Expr sv = StripCasts(v);
            if (sv is CallExpr { IsNewTypeCast: true } ntc)
            {
                int reg0 = Alloc();
                ExprTo(ntc.Args[0], reg0);
                SetLine(r);
                RunDefersPreserving(reg0 + 1);
                if (hasTbc) Emit(OpCode.Close, 0);
                Emit(OpCode.Return, reg0, 2);
                return;
            }
            if (sv is CallExpr or MethodCallExpr && sv.Macro == null && !IsIntrinsicCall(sv, out _))
            {
                if (hasDefers)
                {
                    int want = Math.Max(1, r.ExpectedReturnCount);
                    int retBase = _fs.FreeReg;
                    Call(sv, retBase, want, tail: false);
                    SetLine(r);
                    RunDefersPreserving(retBase + want);
                    if (hasTbc) Emit(OpCode.Close, 0);
                    Emit(OpCode.Return, retBase, want + 1);
                    return;
                }
                int cb = Call(sv, -1, -1, tail: !closing);
                if (hasTbc) Emit(OpCode.Close, 0, 1);
                Emit(OpCode.Return, cb, 0);
                return;
            }
            if (!hasDefers && sv is NameExpr { Symbol: LocalSym sym } && sym.Owner == _fs.Info && !sym.Captured)
            {
                SetLine(r);
                if (hasTbc) Emit(OpCode.Close, 0);
                Emit(OpCode.Return, sym.Reg, 2);
                return;
            }
            if (sv is VarargExpr)
            {
                int vb = Multi(sv, -1);
                if (hasTbc) Emit(OpCode.Close, 0, 1);
                Emit(OpCode.Return, vb, 0);
                return;
            }
            int reg = Alloc();
            ExprTo(v, reg);
            SetLine(r);
            RunDefersPreserving(reg + 1);
            if (hasTbc) Emit(OpCode.Close, 0);
            Emit(OpCode.Return, reg, 2);
            return;
        }
        int @base = _fs.FreeReg;
        bool open = false;
        for (int i = 0; i < n; i++)
        {
            Expr v = r.Values[i];
            if (i == n - 1 && IsMulti(v) && !hasDefers)
            {
                Multi(v, -1);
                open = true;
            }
            else ExprTo(v, Alloc());
        }
        SetLine(r);
        RunDefersPreserving(@base + n);
        if (hasTbc) Emit(OpCode.Close, 0, open ? 1 : 0);
        Emit(OpCode.Return, @base, open ? 0 : n + 1);
    }

    private void Goto(GotoStat g)
    {
        int closeReg = -1; // lowest <close> register among the blocks this goto leaves
        for (BlockScope? b = _fs.Block; b != null; b = b.Parent)
        {
            if (b.Labels.TryGetValue(g.Label, out int target))
            {
                if (closeReg >= 0) Emit(OpCode.Close, closeReg);
                PatchJump(EmitJump(), target);
                return;
            }
            if (b.TbcReg >= 0) closeReg = b.TbcReg;
        }
        // Forward goto: the label is not known yet. If a <close> variable is in scope, reserve a
        // Close instruction that closes nothing until the goto is found to leave that scope.
        int closePc = PendingTbcReg(null) >= 0 ? Emit(OpCode.Close, NoRegister) : -1;
        _fs.Block!.PendingGotos.Add((g, EmitJump(), closePc));
    }

    private const int NoRegister = 1 << 24;

    private void Label(LabelStat l)
    {
        BlockScope b = _fs.Block!;
        for (BlockScope? s = b; s != null; s = s.Parent)
            if (s.Labels.ContainsKey(l.Name)) throw Error(l, $"label '{l.Name}' already defined");
        b.Labels[l.Name] = Pc;
        for (int i = b.PendingGotos.Count - 1; i >= 0; i--)
        {
            if (b.PendingGotos[i].Stat.Label == l.Name)
            {
                PatchJump(b.PendingGotos[i].Pc, Pc);
                b.PendingGotos.RemoveAt(i);
            }
        }
    }

    private void TypeDecl(TypeDeclStat t)
    {
        if (!t.DeclaresValue) return;
        int reg = Alloc();
        if (t.AliasValueExpr != null) ExprTo(t.AliasValueExpr, reg);
        else RecordTable((RecordTypeNode)t.Def!, reg);
        if (t.IsGlobal) Emit(OpCode.SetGlobal, reg, KString(t.Name.Name));
        else if (t.Name.Symbol is LocalSym { Forward: true } forward) { Emit(OpCode.SetBox, forward.Reg, reg); _fs.FreeReg = reg; }
        else DeclareLocal((LocalSym)t.Name.Symbol!, reg);
    }

    // The run-time value of a record declaration: a table whose fields are its nested records.
    private void RecordTable(RecordTypeNode r, int dst)
    {
        Emit(OpCode.NewTable, dst, 0, 0);
        foreach (NestedTypeDecl nt in r.NestedTypes)
        {
            if (nt.Def is RecordTypeNode { IsInterface: false } nested)
            {
                int tmp = Alloc();
                RecordTable(nested, tmp);
                Emit(OpCode.SetField, dst, KString(nt.Name), tmp);
                _fs.FreeReg = tmp;
            }
        }
    }

    // ================================================================== expressions

    /// <summary>Returns a register holding the value of <paramref name="e"/> (a variable's own register when possible).</summary>
    private int ExprToAnyReg(Expr e)
    {
        Expr s = e;
        while (true)
        {
            if (s is CastExpr c) s = c.Inner;
            else if (s is ParenExpr p && !IsMulti(p.Inner)) s = p.Inner;
            else break;
        }
        if (s is NameExpr { Symbol: LocalSym sym } && sym.Owner == _fs.Info && !sym.Captured) return sym.Reg;
        int r = Alloc();
        ExprTo(e, r);
        return r;
    }

    /// <summary>Returns an RK operand: a constant (negative) or a register.</summary>
    private int IndexKeyToRK(IndexExpr ix)
    {
        if (ix.CameoTupleOffset == 0) return ExprToRK(ix.Key);
        if (ix.Key is NumberExpr { IsInteger: true } ne)
            return ~KInt(ne.IntValue + ix.CameoTupleOffset);
        int k = ExprToRK(ix.Key);
        int tmp = Alloc();
        Emit(OpCode.Add, tmp, k, ~KInt(ix.CameoTupleOffset));
        return tmp;
    }

    private int ExprToRK(Expr e)
    {
        Expr s = e;
        while (true)
        {
            if (s is CastExpr c) s = c.Inner;
            else if (s is ParenExpr p && !IsMulti(p.Inner)) s = p.Inner;
            else break;
        }
        switch (s)
        {
            case NumberExpr n: return ~(n.IsInteger ? KInt(n.IntValue) : KFloat(n.FloatValue));
            case StringExpr str: return ~KString(str.Value);
            case NilExpr: return ~KNil();
            case BoolExpr b: return ~KBool(b.Value);
        }
        return ExprToAnyReg(e);
    }

    /// <summary>Compiles <paramref name="e"/> so that its (single) value ends up in register <paramref name="dst"/>.</summary>
    private void ExprTo(Expr e, int dst)
    {
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack(); // deep nesting becomes an error, not a crash
        int mark = _fs.FreeReg;
        SetLine(e);
        if (e.Macro != null)
        {
            MacroTo(e.Macro, dst);
            _fs.FreeReg = mark;
            return;
        }
        switch (e)
        {
            case NilExpr:
                Emit(OpCode.LoadNil, dst, 0);
                break;
            case BoolExpr b:
                Emit(OpCode.LoadBool, dst, b.Value ? 1 : 0);
                break;
            case NumberExpr n:
                if (n.IsInteger && n.IntValue >= int.MinValue && n.IntValue <= int.MaxValue) Emit(OpCode.LoadInt, dst, (int)n.IntValue);
                else Emit(OpCode.LoadK, dst, n.IsInteger ? KInt(n.IntValue) : KFloat(n.FloatValue));
                break;
            case StringExpr s:
                Emit(OpCode.LoadK, dst, KString(s.Value));
                break;
            case VarargExpr:
                Emit(OpCode.VarArg, dst, 0, 2);
                break;
            case FunctionExpr f:
                ClosureTo(f.Body, FuncName(f.Body.Name, f.Body), dst, f);
                break;
            case NameExpr n:
                LoadName(n, dst);
                break;
            case IndexExpr ix when ix.ConstIntEnumValue is { } enumVal:
                SetLine(ix);
                if (enumVal >= int.MinValue && enumVal <= int.MaxValue) Emit(OpCode.LoadInt, dst, (int)enumVal);
                else Emit(OpCode.LoadK, dst, KInt(enumVal));
                break;
            case IndexExpr ix:
                {
                    int obj = ExprToAnyReg(ix.Object);
                    if (ix.IsOptional)
                    {
                        SetLine(ix);
                        Emit(OpCode.LoadNil, dst, 0);
                        Emit(OpCode.Eq, 1, obj, ~KNil());
                        int skip = EmitJump();
                        if (ix.Key is StringExpr osk)
                            Emit(OpCode.GetField, dst, obj, KString(osk.Value));
                        else
                        {
                            int ok = IndexKeyToRK(ix);
                            Emit(OpCode.GetTable, dst, obj, ok);
                        }
                        PatchJump(skip, Pc);
                    }
                    else if (ix.Key is StringExpr sk)
                    {
                        SetLine(ix);
                        Emit(OpCode.GetField, dst, obj, KString(sk.Value));
                    }
                    else
                    {
                        int k = IndexKeyToRK(ix);
                        SetLine(ix);
                        Emit(OpCode.GetTable, dst, obj, k);
                    }
                    break;
                }
            case CallExpr { IsNewTypeCast: true } ntCall:
                ExprTo(ntCall.Args[0], dst);
                break;
            case CallExpr when IsIntrinsicCall(e, out MathFn mathFn):
                {
                    int arg = ExprToAnyReg(((CallExpr)e).Args[0]);
                    SetLine(e);
                    Emit(OpCode.MathFn, dst, arg, (int)mathFn);
                    break;
                }
            case CallExpr:
            case MethodCallExpr:
                Call(e, dst, 1);
                break;
            case TableExpr t:
                Table(t, dst);
                break;
            case CameoListExpr l:
                CompileCameoList(l, dst);
                break;
            case CameoListCompExpr c:
                CompileCameoListComp(c, dst);
                break;
            case CameoSetExpr s:
                CompileCameoSet(s, dst);
                break;
            case CameoSetCompExpr sc:
                CompileCameoSetComp(sc, dst);
                break;
            case CameoDictExpr d:
                CompileCameoDict(d, dst);
                break;
            case CameoDictCompExpr dc:
                CompileCameoDictComp(dc, dst);
                break;
            case CameoSliceExpr sl:
                CompileCameoSlice(sl, dst);
                break;
            case CameoIfExpr ie:
                CompileCameoIf(ie, dst);
                break;
            case CameoWithExpr we:
                CompileCameoWith(we, dst);
                break;
            case CameoMatchExpr m:
                CompileCameoMatch(m, dst);
                break;
            case CameoRangeCheckExpr rc:
                CompileRangeCheck(rc.Value, rc.Low, rc.High, rc.Inclusive, rc.Negated, dst, rc);
                break;
            case BinaryExpr b:
                Binary(b, dst);
                break;
            case UnaryExpr u:
                {
                    int r = ExprToAnyReg(u.Operand);
                    SetLine(u);
                    Emit(u.Op switch
                    {
                        UnaryOp.Neg => OpCode.Unm,
                        UnaryOp.Not => OpCode.Not,
                        UnaryOp.Len => OpCode.Len,
                        _ => OpCode.BNot,
                    }, dst, r);
                    break;
                }
            case ParenExpr p:
                ExprTo(p.Inner, dst);
                break;
            case CastExpr c:
                ExprTo(c.Inner, dst);
                break;
            case IsExpr i:
                {
                    int r = ExprToAnyReg(i.Inner);
                    TypeTest test = i.Test ?? SyntacticTest(i.Type);
                    SetLine(i);
                    if (r == dst)
                    {
                        // the tests below write dst before they are done reading the value
                        int copy = Alloc();
                        Emit(OpCode.Move, copy, r);
                        r = copy;
                    }
                    EmitTypeTest(test, r, dst);
                    break;
                }
            default:
                throw Error(e, "internal error: unknown expression " + e.GetType().Name);
        }
        _fs.FreeReg = mark;
    }

    // Inline expansion of a macroexp: bind each parameter to its argument (evaluated once,
    // left to right) and compile the macro's return expression in place.
    private void MacroTo(MacroExpansion m, int dst)
    {
        int savedActive = _fs.ActiveTop;
        int n = m.ParamNames.Count;
        int @base = _fs.FreeReg;
        for (int i = 0; i < n; i++)
        {
            int r = Alloc();
            if (i < m.Args.Count) ExprTo(m.Args[i], r);
            else Emit(OpCode.LoadNil, r, 0);
        }
        for (int i = n; i < m.Args.Count; i++)
        {
            // surplus arguments are still evaluated
            int mark = _fs.FreeReg;
            ExprTo(m.Args[i], Alloc());
            _fs.FreeReg = mark;
        }
        int firstLocVar = _fs.LocVars.Count;
        for (int i = 0; i < n; i++) DeclareLocal((LocalSym)m.ParamSymbols[i], @base + i);
        int tmp = Alloc();
        ExprTo(m.Body, tmp);
        if (m.Negate) Emit(OpCode.Not, dst, tmp);
        else Emit(OpCode.Move, dst, tmp);
        for (int i = firstLocVar; i < _fs.LocVars.Count; i++)
        {
            var lv = _fs.LocVars[i];
            if (lv.End < 0) _fs.LocVars[i] = (lv.Name, lv.Reg, lv.Start, Pc);
        }
        _fs.ActiveTop = savedActive;
    }

    private void LoadName(NameExpr n, int dst)
    {
        if (n.Symbol is LocalSym sym)
        {
            if (sym.Owner == _fs.Info)
            {
                if (sym.Captured) Emit(OpCode.GetBox, dst, sym.Reg);
                else if (sym.Reg != dst) Emit(OpCode.Move, dst, sym.Reg);
            }
            else Emit(OpCode.GetUpval, dst, _fs.Info.UpvalueIndex[sym]);
        }
        else Emit(OpCode.GetGlobal, dst, KString(n.Name));
    }

    private void CompileCameoList(CameoListExpr l, int dst)
    {
        if (l.Items.Count == 0)
        {
            int fnReg = Alloc();
            Emit(OpCode.GetGlobal, fnReg, KString("List"));
            Emit(OpCode.GetField, fnReg, fnReg, KString("new"));
            Emit(OpCode.Call, fnReg, 1, 2);
            if (fnReg != dst) Emit(OpCode.Move, dst, fnReg);
            return;
        }
        if (l.Spreads == null && l.Items.Count <= 50)
        {
            int fnReg = Alloc();
            Emit(OpCode.GetGlobal, fnReg, KString("List"));
            Emit(OpCode.GetField, fnReg, fnReg, KString("of"));
            bool open = false;
            int nargs = 0;
            for (int i = 0; i < l.Items.Count; i++)
            {
                Expr item = l.Items[i];
                if (i == l.Items.Count - 1 && IsMulti(item))
                {
                    Multi(item, -1);
                    open = true;
                }
                else
                {
                    ExprTo(item, Alloc());
                    nargs++;
                }
            }
            SetLine(l);
            Emit(OpCode.Call, fnReg, open ? 0 : nargs + 1, 2);
            if (fnReg != dst) Emit(OpCode.Move, dst, fnReg);
            return;
        }
        // Reserve the known scalar length. Copy each range before evaluating the next
        // expression, even when that expression changes a previously spread list.
        int resReg = Alloc();
        Emit(OpCode.GetGlobal, resReg, KString("List"));
        Emit(OpCode.GetField, resReg, resReg, KString("new"));
        Emit(OpCode.LoadInt, Alloc(), l.Items.Count - (l.Spreads?.Count ?? 0));
        Emit(OpCode.Call, resReg, 2, 2);
        _fs.FreeReg = resReg + 1;
        for (int i = 0; i < l.Items.Count; i++)
        {
            int callBase = _fs.FreeReg;
            Alloc(3);
            Emit(OpCode.Self, callBase, resReg, KString(l.Spreads?.Contains(i) == true ? "extend" : "push"));
            ExprTo(l.Items[i], callBase + 2);
            Emit(OpCode.Call, callBase, 3, 1);
            _fs.FreeReg = callBase;
        }
        if (resReg != dst) Emit(OpCode.Move, dst, resReg);
    }

    private void CompileCompLoop(List<CompClause> clauses, int clauseIndex, Action emitBody)
    {
        if (clauseIndex >= clauses.Count)
        {
            emitBody();
            return;
        }
        CompClause cl = clauses[clauseIndex];
        if (cl.Limit != null)
        {
            CompileCompRange(clauses, clauseIndex, emitBody);
            return;
        }
        int savedActive = _fs.ActiveTop;
        int @base = _fs.FreeReg;
        int arity = cl.IterCount > 0 ? cl.IterCount : (cl.Vars.Count == 1 ? 1 : 2);
        int fnReg = Alloc(); // == @base
        Emit(OpCode.GetGlobal, fnReg, KString(arity == 1 ? "__cameo_iter1" : "__cameo_iter2"));
        if (IsMulti(cl.Iterable))
        {
            Multi(cl.Iterable, -1);
            Emit(OpCode.Call, @base, 0, 4);
        }
        else
        {
            int argReg = Alloc(); // == @base + 1
            ExprTo(cl.Iterable, argReg);
            Emit(OpCode.Call, @base, 2, 4);
        }
        _fs.FreeReg = @base + 3;
        int nvars = cl.Vars.Count;
        Alloc(nvars);
        Touch(@base + 3 + Math.Max(nvars, 3) + 2);
        _fs.ActiveTop = _fs.FreeReg;

        SetLine(cl);
        int toCall = EmitJump();
        int bodyStart = Pc;
        EnterBlock(false);
        for (int i = 0; i < nvars; i++)
            DeclareLocal((LocalSym)cl.Vars[i].Symbol!, @base + 3 + i);

        var skip = new List<int>();
        if (cl.Filter != null)
        {
            SetLine(cl.Filter);
            CondJump(cl.Filter, false, skip);
        }

        CompileCompLoop(clauses, clauseIndex + 1, emitBody);

        PatchHere(skip);
        LeaveBlock();
        _fs.ActiveTop = @base + 3 + nvars;
        PatchJump(toCall, Pc);
        SetLine(cl);
        bool one = nvars == 1; // the iterator says whether a nil is an element or the end
        Emit(OpCode.TForCall, @base, 0, one ? 2 : nvars);
        int loop = Emit(OpCode.TForLoop, @base, 0, one ? 1 : 0);
        PatchJump(loop, bodyStart);

        _fs.ActiveTop = savedActive;
        _fs.FreeReg = @base;
    }

    /// <summary>The clause <c>for i in lo..hi</c>: the same numeric loop as the statement, with no iterator.</summary>
    private void CompileCompRange(List<CompClause> clauses, int clauseIndex, Action emitBody)
    {
        CompClause cl = clauses[clauseIndex];
        int savedActive = _fs.ActiveTop;
        int @base = Alloc(4);
        ExprTo(cl.Iterable, @base);
        ExprTo(cl.Limit!, @base + 1);
        Emit(OpCode.LoadInt, @base + 2, 1);
        _fs.FreeReg = @base + 4;
        _fs.ActiveTop = @base + 4;
        SetLine(cl);
        int prep = Emit(OpCode.ForPrep, @base);
        int bodyStart = Pc;
        EnterBlock(false);
        DeclareLocal((LocalSym)cl.Vars[0].Symbol!, @base + 3);
        var skip = new List<int>();
        if (cl.Filter != null)
        {
            SetLine(cl.Filter);
            CondJump(cl.Filter, false, skip);
        }
        CompileCompLoop(clauses, clauseIndex + 1, emitBody);
        PatchHere(skip);
        LeaveBlock();
        _fs.ActiveTop = @base + 4;
        SetLine(cl);
        int loop = Emit(OpCode.ForLoop, @base);
        PatchJump(loop, bodyStart);
        PatchJump(prep, Pc);
        _fs.ActiveTop = savedActive;
        _fs.FreeReg = @base;
    }

    private void CompileCameoListComp(CameoListCompExpr c, int dst)
    {
        int savedActive = _fs.ActiveTop;
        int resReg = Alloc();
        Emit(OpCode.GetGlobal, resReg, KString("List"));
        Emit(OpCode.GetField, resReg, resReg, KString("new"));
        Emit(OpCode.Call, resReg, 1, 2);
        _fs.ActiveTop = Math.Max(_fs.ActiveTop, resReg + 1);

        CompileCompLoop(c.Clauses, 0, () =>
        {
            int callBase = _fs.FreeReg;
            Alloc(3);
            Emit(OpCode.Self, callBase, resReg, KString("push"));
            ExprTo(c.Body, callBase + 2);
            SetLine(c.Body);
            Emit(OpCode.Call, callBase, 3, 1);
            _fs.FreeReg = callBase;
        });

        _fs.ActiveTop = savedActive;
        if (resReg != dst) Emit(OpCode.Move, dst, resReg);
    }

    private void CompileCameoSet(CameoSetExpr s, int dst)
    {
        if (s.Items.Count == 0)
        {
            int fnReg = Alloc();
            Emit(OpCode.GetGlobal, fnReg, KString("Set"));
            Emit(OpCode.GetField, fnReg, fnReg, KString("new"));
            Emit(OpCode.Call, fnReg, 1, 2);
            if (fnReg != dst) Emit(OpCode.Move, dst, fnReg);
            return;
        }
        if (s.Items.Count <= 50)
        {
            int fnReg = Alloc();
            Emit(OpCode.GetGlobal, fnReg, KString("Set"));
            Emit(OpCode.GetField, fnReg, fnReg, KString("of"));
            for (int i = 0; i < s.Items.Count; i++)
                ExprTo(s.Items[i], Alloc());
            SetLine(s);
            Emit(OpCode.Call, fnReg, s.Items.Count + 1, 2);
            if (fnReg != dst) Emit(OpCode.Move, dst, fnReg);
            return;
        }
        int savedActive = _fs.ActiveTop;
        int resReg = Alloc();
        Emit(OpCode.GetGlobal, resReg, KString("Set"));
        Emit(OpCode.GetField, resReg, resReg, KString("new"));
        Emit(OpCode.Call, resReg, 1, 2);
        _fs.ActiveTop = Math.Max(_fs.ActiveTop, resReg + 1);
        foreach (Expr item in s.Items)
        {
            int callBase = _fs.FreeReg;
            Alloc(3);
            Emit(OpCode.Self, callBase, resReg, KString("add"));
            ExprTo(item, callBase + 2);
            Emit(OpCode.Call, callBase, 3, 1);
            _fs.FreeReg = callBase;
        }
        _fs.ActiveTop = savedActive;
        if (resReg != dst) Emit(OpCode.Move, dst, resReg);
    }

    private void CompileCameoSetComp(CameoSetCompExpr sc, int dst)
    {
        int savedActive = _fs.ActiveTop;
        int resReg = Alloc();
        Emit(OpCode.GetGlobal, resReg, KString("Set"));
        Emit(OpCode.GetField, resReg, resReg, KString("new"));
        Emit(OpCode.Call, resReg, 1, 2);
        _fs.ActiveTop = Math.Max(_fs.ActiveTop, resReg + 1);

        CompileCompLoop(sc.Clauses, 0, () =>
        {
            int callBase = _fs.FreeReg;
            Alloc(3);
            Emit(OpCode.Self, callBase, resReg, KString("add"));
            ExprTo(sc.Body, callBase + 2);
            SetLine(sc.Body);
            Emit(OpCode.Call, callBase, 3, 1);
            _fs.FreeReg = callBase;
        });

        _fs.ActiveTop = savedActive;
        if (resReg != dst) Emit(OpCode.Move, dst, resReg);
    }

    private void CompileCameoDict(CameoDictExpr d, int dst)
    {
        int savedActive = _fs.ActiveTop;
        int resReg = Alloc();
        Emit(OpCode.GetGlobal, resReg, KString("Dict"));
        Emit(OpCode.GetField, resReg, resReg, KString("new"));
        Emit(OpCode.Call, resReg, 1, 2);
        _fs.ActiveTop = Math.Max(_fs.ActiveTop, resReg + 1);
        foreach (var (k, v) in d.Entries)
        {
            int callBase = _fs.FreeReg;
            Alloc(4);
            Emit(OpCode.Self, callBase, resReg, KString("set"));
            ExprTo(k, callBase + 2);
            ExprTo(v, callBase + 3);
            SetLine(k);
            Emit(OpCode.Call, callBase, 4, 1);
            _fs.FreeReg = callBase;
        }
        _fs.ActiveTop = savedActive;
        if (resReg != dst) Emit(OpCode.Move, dst, resReg);
    }

    private void CompileCameoDictComp(CameoDictCompExpr dc, int dst)
    {
        int savedActive = _fs.ActiveTop;
        int resReg = Alloc();
        Emit(OpCode.GetGlobal, resReg, KString("Dict"));
        Emit(OpCode.GetField, resReg, resReg, KString("new"));
        Emit(OpCode.Call, resReg, 1, 2);
        _fs.ActiveTop = Math.Max(_fs.ActiveTop, resReg + 1);

        CompileCompLoop(dc.Clauses, 0, () =>
        {
            int callBase = _fs.FreeReg;
            Alloc(4);
            Emit(OpCode.Self, callBase, resReg, KString("set"));
            ExprTo(dc.Key, callBase + 2);
            ExprTo(dc.Value, callBase + 3);
            SetLine(dc.Key);
            Emit(OpCode.Call, callBase, 4, 1);
            _fs.FreeReg = callBase;
        });

        _fs.ActiveTop = savedActive;
        if (resReg != dst) Emit(OpCode.Move, dst, resReg);
    }

    private void CompileCameoSlice(CameoSliceExpr sl, int dst)
    {
        int callBase = Alloc();
        Alloc(3);
        Emit(OpCode.GetGlobal, callBase, KString("__cameo_slice"));
        ExprTo(sl.Object, callBase + 1);
        if (sl.Start != null) ExprTo(sl.Start, callBase + 2);
        else Emit(OpCode.LoadNil, callBase + 2, 0);
        if (sl.End != null) ExprTo(sl.End, callBase + 3);
        else Emit(OpCode.LoadNil, callBase + 3, 0);
        SetLine(sl);
        Emit(OpCode.Call, callBase, 4, 2);
        if (callBase != dst) Emit(OpCode.Move, dst, callBase);
        _fs.FreeReg = callBase;
    }

    private void CompileCameoIf(CameoIfExpr ie, int dst)
    {
        int savedActive = _fs.ActiveTop;
        int resReg = Alloc();
        Emit(OpCode.LoadNil, resReg, 0);
        _fs.ActiveTop = Math.Max(_fs.ActiveTop, resReg + 1);
        var toEnd = new List<int>();
        foreach (CameoIfBranch br in ie.Branches)
        {
            var skip = new List<int>();
            if (br.Cond != null)
            {
                SetLine(br.Cond);
                CondJump(br.Cond, false, skip);
            }
            EnterBlock(false);
            if (br.BlockBody != null) BlockStats(br.BlockBody);
            ExprTo(br.ExprBody, resReg);
            LeaveBlock();
            if (br.Cond != null) toEnd.Add(EmitJump());
            PatchHere(skip);
        }
        PatchHere(toEnd);
        _fs.ActiveTop = savedActive;
        if (resReg != dst) Emit(OpCode.Move, dst, resReg);
    }

    private void CompileCameoWith(CameoWithExpr we, int dst)
    {
        int savedActive = _fs.ActiveTop;
        int callBase = Alloc();
        Alloc(2);
        Emit(OpCode.GetGlobal, callBase, KString("__cameo_with"));
        ExprTo(we.Source, callBase + 1);
        int tblReg = callBase + 2;
        Emit(OpCode.NewTable, tblReg, 0, we.Updates.Count);
        _fs.ActiveTop = Math.Max(_fs.ActiveTop, callBase + 3);
        foreach (var (field, val) in we.Updates)
        {
            int mark = _fs.FreeReg;
            int valRk = ExprToRK(val);
            SetLine(val);
            Emit(OpCode.SetField, tblReg, KString(field), valRk);
            _fs.FreeReg = mark;
        }
        SetLine(we);
        Emit(OpCode.Call, callBase, 3, 2);
        _fs.ActiveTop = savedActive;
        if (callBase != dst) Emit(OpCode.Move, dst, callBase);
        _fs.FreeReg = callBase;
    }

    private void CompileCameoMatch(CameoMatchExpr m, int dst)
    {
        int savedActive = _fs.ActiveTop;
        int resReg = dst >= 0 ? Alloc() : -1;
        if (resReg >= 0) Emit(OpCode.LoadNil, resReg, 0);

        int scrutReg = Alloc();
        ExprTo(m.Scrutinee, scrutReg);
        if (m.ScrutineeSymbol is LocalSym ssym)
            DeclareLocal(ssym, scrutReg);
        else
            _fs.ActiveTop = Math.Max(_fs.ActiveTop, scrutReg + 1);

        var toEnd = new List<int>();
        foreach (MatchArm arm in m.Arms)
        {
            bool isWildcard = arm.Patterns.Any(p => p.IsWildcard);
            int? skipArm = null;
            if (!isWildcard)
            {
                var matched = new List<int>();
                foreach (MatchPattern p in arm.Patterns)
                {
                    if (p.Literal != null)
                    {
                        int markP = _fs.FreeReg;
                        int rk = ExprToRK(p.Literal);
                        SetLine(p);
                        Emit(OpCode.Eq, 1, scrutReg, rk);
                        matched.Add(EmitJump());
                        _fs.FreeReg = markP;
                    }
                    else if (p.RangeStart != null && p.RangeEnd != null)
                    {
                        int markP = _fs.FreeReg;
                        var fail = new List<int>();
                        int startRk = ExprToRK(p.RangeStart);
                        int endRk = ExprToRK(p.RangeEnd);
                        SetLine(p);
                        // fail if !(start <= scrut)
                        Emit(OpCode.Le, 0, startRk, scrutReg);
                        fail.Add(EmitJump());
                        // fail if !(scrut <= end) or !(scrut < end)
                        Emit(p.RangeInclusive ? OpCode.Le : OpCode.Lt, 0, scrutReg, endRk);
                        fail.Add(EmitJump());
                        matched.Add(EmitJump());
                        PatchHere(fail);
                        _fs.FreeReg = markP;
                    }
                    else if (p.IsResultOk || p.IsResultErr)
                    {
                        int markP = _fs.FreeReg;
                        var fail = new List<int>();
                        int cb = Alloc();
                        Alloc(1);
                        SetLine(p);
                        Emit(OpCode.Self, cb, scrutReg, KString(p.IsResultOk ? "isOk" : "isErr"));
                        Emit(OpCode.Call, cb, 2, 2);
                        fail.Add(EmitJump(OpCode.JmpIfNot, cb));
                        _fs.FreeReg = markP;
                        if (p.CaseLiterals is { Count: >= 1 } && p.CaseLiterals[0] is { } rlit)
                        {
                            int vc = Alloc();
                            Alloc(1);
                            Emit(OpCode.Self, vc, scrutReg, KString(p.IsResultOk ? "value" : "issue"));
                            Emit(OpCode.Call, vc, 2, 2);
                            _fs.FreeReg = vc + 1;
                            int rk = ExprToRK(rlit);
                            Emit(OpCode.Eq, 0, vc, rk);
                            fail.Add(EmitJump());
                            _fs.FreeReg = markP;
                        }
                        matched.Add(EmitJump());
                        PatchHere(fail);
                        _fs.FreeReg = markP;
                    }
                    else if (p.ResolvedUnionId != null && p.ResolvedCaseTag >= 0)
                    {
                        int markP = _fs.FreeReg;
                        var fail = new List<int>();
                        int cb = Alloc();
                        Alloc(2);
                        SetLine(p);
                        Emit(OpCode.GetGlobal, cb, KString("__cameo_union_tag"));
                        Emit(OpCode.Move, cb + 1, scrutReg);
                        Emit(OpCode.LoadK, cb + 2, KString(p.ResolvedUnionId));
                        Emit(OpCode.Call, cb, 3, 2);
                        Emit(OpCode.Eq, 0, cb, ~KInt(p.ResolvedCaseTag));
                        fail.Add(EmitJump());
                        _fs.FreeReg = markP;
                        if (p.CaseLiterals != null)
                        {
                            for (int bi = 0; bi < p.CaseLiterals.Count; bi++)
                            {
                                if (p.CaseLiterals[bi] is not { } clit) continue;
                                int fc = Alloc();
                                Alloc(2);
                                Emit(OpCode.GetGlobal, fc, KString("__cameo_union_field"));
                                Emit(OpCode.Move, fc + 1, scrutReg);
                                Emit(OpCode.LoadInt, fc + 2, bi);
                                Emit(OpCode.Call, fc, 3, 2);
                                _fs.FreeReg = fc + 1;
                                int rk = ExprToRK(clit);
                                Emit(OpCode.Eq, 0, fc, rk);
                                fail.Add(EmitJump());
                                _fs.FreeReg = markP;
                            }
                        }
                        matched.Add(EmitJump());
                        PatchHere(fail);
                        _fs.FreeReg = markP;
                    }
                    else if (p.RecordFields != null)
                    {
                        int markP = _fs.FreeReg;
                        var fail = new List<int>();
                        SetLine(p);
                        if (p.ResolvedRecordTest != null)
                        {
                            int tmp = Alloc();
                            EmitTypeTest(p.ResolvedRecordTest, scrutReg, tmp);
                            fail.Add(EmitJump(OpCode.JmpIfNot, tmp));
                            _fs.FreeReg = markP;
                        }
                        else
                        {
                            int tmp = Alloc();
                            Emit(OpCode.IsKind, tmp, scrutReg, (int)TypeKindTest.Table);
                            fail.Add(EmitJump(OpCode.JmpIfNot, tmp));
                            _fs.FreeReg = markP;
                        }
                        foreach (var (fname, expLit, _) in p.RecordFields)
                        {
                            if (expLit == null) continue;
                            int fmark = _fs.FreeReg;
                            int fReg = Alloc();
                            Emit(OpCode.GetField, fReg, scrutReg, KString(fname));
                            int rk = ExprToRK(expLit);
                            Emit(OpCode.Eq, 0, fReg, rk); // fail if field != expLit
                            fail.Add(EmitJump());
                            _fs.FreeReg = fmark;
                        }
                        matched.Add(EmitJump());
                        PatchHere(fail);
                        _fs.FreeReg = markP;
                    }
                    else if (p.TypeTest != null)
                    {
                        int tmp = Alloc();
                        SetLine(p);
                        EmitTypeTest(p.CompiledTest ?? SyntacticTest(p.TypeTest), scrutReg, tmp);
                        matched.Add(EmitJump(OpCode.JmpIf, tmp));
                        _fs.FreeReg = tmp;
                    }
                }
                skipArm = EmitJump();
                PatchHere(matched);
            }

            EnterBlock(false);
            foreach (MatchPattern p in arm.Patterns)
            {
                if (p.Binding?.Symbol is LocalSym bsym)
                {
                    int bReg = Alloc();
                    Emit(OpCode.Move, bReg, scrutReg);
                    DeclareLocal(bsym, bReg);
                }
                else if ((p.IsResultOk || p.IsResultErr) && p.CaseBindings is { Count: 1 } && p.CaseBindings[0]?.Symbol is LocalSym rbsym)
                {
                    int bReg = Alloc();
                    int cb = Alloc();
                    Alloc(1);
                    Emit(OpCode.Self, cb, scrutReg, KString(p.IsResultOk ? "value" : "issue"));
                    Emit(OpCode.Call, cb, 2, 2);
                    Emit(OpCode.Move, bReg, cb);
                    _fs.FreeReg = bReg + 1;
                    DeclareLocal(rbsym, bReg);
                }
                else if (p.ResolvedUnionId != null && p.CaseBindings != null)
                {
                    for (int bi = 0; bi < p.CaseBindings.Count; bi++)
                    {
                        if (p.CaseBindings[bi]?.Symbol is not LocalSym ubsym) continue;
                        int bReg = Alloc();
                        int cb = Alloc();
                        Alloc(2);
                        Emit(OpCode.GetGlobal, cb, KString("__cameo_union_field"));
                        Emit(OpCode.Move, cb + 1, scrutReg);
                        Emit(OpCode.LoadInt, cb + 2, bi);
                        Emit(OpCode.Call, cb, 3, 2);
                        Emit(OpCode.Move, bReg, cb);
                        _fs.FreeReg = bReg + 1;
                        DeclareLocal(ubsym, bReg);
                    }
                }
                else if (p.RecordFields != null)
                {
                    foreach (var (fname, _, rb) in p.RecordFields)
                    {
                        if (rb?.Symbol is not LocalSym rfsym) continue;
                        int bReg = Alloc();
                        Emit(OpCode.GetField, bReg, scrutReg, KString(fname));
                        DeclareLocal(rfsym, bReg);
                    }
                }
            }

            var guardFail = new List<int>();
            if (arm.Guard != null)
            {
                SetLine(arm.Guard);
                CondJump(arm.Guard, false, guardFail);
            }

            if (arm.BlockBody != null) BlockStats(arm.BlockBody);
            if (arm.ExprBody != null && resReg >= 0) ExprTo(arm.ExprBody, resReg);
            LeaveBlock();
            toEnd.Add(EmitJump());

            if (skipArm != null) PatchJump(skipArm.Value, Pc);
            PatchHere(guardFail);
        }

        PatchHere(toEnd);
        _fs.ActiveTop = savedActive;
        if (resReg >= 0 && resReg != dst) Emit(OpCode.Move, dst, resReg);
    }

    private void CompileCameoImport(CameoImportStat imp)
    {
        SetLine(imp);
        int callBase = Alloc();
        Emit(OpCode.GetGlobal, callBase, KString("require"));
        int argReg = Alloc();
        Emit(OpCode.LoadK, argReg, KString(imp.Module));
        Emit(OpCode.Call, callBase, 2, 2); // 1 arg, 1 result in callBase
        _fs.FreeReg = callBase + 1;

        if (imp.DefaultName != null)
        {
            DeclareLocal((LocalSym)imp.DefaultName.Symbol!, callBase);
            return;
        }
        if (imp.Named != null)
        {
            foreach (CameoImportItem item in imp.Named)
            {
                if (!item.HasRuntimeValue || item.LocalName.Symbol is not LocalSym sym) continue;
                int reg = Alloc();
                Emit(OpCode.GetField, reg, callBase, KString(item.ExportName));
                DeclareLocal(sym, reg);
            }
        }
    }

    private void CompileRangeCheck(Expr valExpr, Expr loExpr, Expr hiExpr, bool inclusive, bool negated, int dst, Node at)
    {
        int mark = _fs.FreeReg;
        int valReg = Alloc();
        ExprTo(valExpr, valReg);
        int loRk = ExprToRK(loExpr);
        int hiRk = ExprToRK(hiExpr);
        SetLine(at);
        Emit(OpCode.LoadBool, dst, negated ? 1 : 0, 0);
        // OpCode.Le/Lt with A=0 executes the following Jmp when the comparison is FALSE.
        Emit(OpCode.Le, 0, loRk, valReg);
        int j1 = EmitJump();
        Emit(inclusive ? OpCode.Le : OpCode.Lt, 0, valReg, hiRk);
        int j2 = EmitJump();
        Emit(OpCode.LoadBool, dst, negated ? 0 : 1, 0);
        PatchJump(j1, Pc);
        PatchJump(j2, Pc);
        _fs.FreeReg = mark;
    }

    private void Binary(BinaryExpr b, int dst)
    {
        switch (b.Op)
        {
            case BinaryOp.In:
            case BinaryOp.NotIn:
                {
                    if (b.NumericHalfOpenRange && b.Right is BinaryExpr { Op: BinaryOp.Concat } rcat)
                    {
                        CompileRangeCheck(b.Left, rcat.Left, rcat.Right, inclusive: false, negated: b.Op == BinaryOp.NotIn, dst, b);
                        return;
                    }
                    int callBase = Alloc();
                    Alloc(2);
                    Emit(OpCode.GetGlobal, callBase, KString("__cameo_in"));
                    ExprTo(b.Left, callBase + 1);
                    ExprTo(b.Right, callBase + 2);
                    SetLine(b);
                    Emit(OpCode.Call, callBase, 3, 2);
                    if (b.Op == BinaryOp.NotIn) Emit(OpCode.Not, dst, callBase);
                    else if (callBase != dst) Emit(OpCode.Move, dst, callBase);
                    _fs.FreeReg = callBase;
                    return;
                }
            case BinaryOp.Coalesce:
                {
                    ExprTo(b.Left, dst);
                    Emit(OpCode.Eq, 0, dst, ~KNil()); // if dst ~= nil, skip right
                    int done = EmitJump();
                    ExprTo(b.Right, dst);
                    PatchJump(done, Pc);
                    return;
                }
            case BinaryOp.And:
            case BinaryOp.Or:
                {
                    ExprTo(b.Left, dst);
                    int j = EmitJump(b.Op == BinaryOp.And ? OpCode.JmpIfNot : OpCode.JmpIf, dst);
                    ExprTo(b.Right, dst);
                    PatchJump(j, Pc);
                    return;
                }
            case BinaryOp.Eq:
            case BinaryOp.Ne:
            case BinaryOp.Lt:
            case BinaryOp.Le:
            case BinaryOp.Gt:
            case BinaryOp.Ge:
                {
                    var whenFalse = new List<int>();
                    CondJump(b, false, whenFalse);
                    Emit(OpCode.LoadBool, dst, 1, 1);
                    PatchHere(whenFalse);
                    Emit(OpCode.LoadBool, dst, 0, 0);
                    return;
                }
            case BinaryOp.Concat:
                {
                    // flatten a .. b .. c into one instruction over consecutive registers
                    var parts = new List<Expr>();
                    Expr cur = b;
                    while (cur is BinaryExpr { Op: BinaryOp.Concat } cb)
                    {
                        parts.Add(cb.Left);
                        cur = cb.Right;
                    }
                    parts.Add(cur);
                    int first = _fs.FreeReg;
                    foreach (Expr part in parts) ExprTo(part, Alloc());
                    SetLine(b);
                    Emit(OpCode.Concat, dst, first, first + parts.Count - 1);
                    return;
                }
        }
        if (b.ArithmeticChain() is { } chain)
        {
            // A destination may alias a local used by a later operand. Hold
            // intermediate values separately and recycle right-side temporaries.
            int acc = Alloc();
            int mark = _fs.FreeReg;
            int left = ExprToRK(chain.Peek().Left);
            foreach (var node in chain)
            {
                EmitArithmetic(node, ReferenceEquals(node, b) ? dst : acc, left);
                _fs.FreeReg = mark;
                left = acc;
            }
            return;
        }
        EmitArithmetic(b, dst, ExprToRK(b.Left));
    }

    private void EmitArithmetic(BinaryExpr b, int dst, int l)
    {
        int r = ExprToRK(b.Right);
        SetLine(b);
        Emit(b.Op switch
        {
            BinaryOp.Add => OpCode.Add,
            BinaryOp.Sub => OpCode.Sub,
            BinaryOp.Mul => OpCode.Mul,
            BinaryOp.Div => OpCode.Div,
            BinaryOp.IDiv => OpCode.IDiv,
            BinaryOp.Mod => OpCode.Mod,
            BinaryOp.Pow => OpCode.Pow,
            BinaryOp.BAnd => OpCode.BAnd,
            BinaryOp.BOr => OpCode.BOr,
            BinaryOp.BXor => OpCode.BXor,
            BinaryOp.Shl => OpCode.Shl,
            BinaryOp.Shr => OpCode.Shr,
            BinaryOp.AShr => OpCode.AShr,
            _ => throw Error(b, "internal error: unknown operator"),
        }, dst, l, r);
    }

    /// <summary>
    /// Emits code that jumps when the truthiness of <paramref name="e"/> equals <paramref name="jumpWhen"/>
    /// and falls through otherwise. The emitted jumps are appended to <paramref name="jumps"/> for patching.
    /// </summary>
    private void CondJump(Expr e, bool jumpWhen, List<int> jumps)
    {
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack(); // deep nesting becomes an error, not a crash
        while (true)
        {
            if (e is ParenExpr p) e = p.Inner;
            else if (e is CastExpr c) e = c.Inner;
            else break;
        }
        int mark = _fs.FreeReg;
        if (e.Macro != null)
        {
            int mreg = ExprToAnyReg(e);
            jumps.Add(EmitJump(jumpWhen ? OpCode.JmpIf : OpCode.JmpIfNot, mreg));
            _fs.FreeReg = mark;
            return;
        }
        switch (e)
        {
            case UnaryExpr { Op: UnaryOp.Not } u:
                CondJump(u.Operand, !jumpWhen, jumps);
                return;
            case BinaryExpr { Op: BinaryOp.And } b:
                if (!jumpWhen)
                {
                    CondJump(b.Left, false, jumps);
                    CondJump(b.Right, false, jumps);
                }
                else
                {
                    var skip = new List<int>();
                    CondJump(b.Left, false, skip);
                    CondJump(b.Right, true, jumps);
                    PatchHere(skip);
                }
                return;
            case BinaryExpr { Op: BinaryOp.Or } b:
                if (jumpWhen)
                {
                    CondJump(b.Left, true, jumps);
                    CondJump(b.Right, true, jumps);
                }
                else
                {
                    var skip = new List<int>();
                    CondJump(b.Left, true, skip);
                    CondJump(b.Right, false, jumps);
                    PatchHere(skip);
                }
                return;
            case BinaryExpr { Op: BinaryOp.Eq or BinaryOp.Ne or BinaryOp.Lt or BinaryOp.Le or BinaryOp.Gt or BinaryOp.Ge } b:
                {
                    int l = ExprToRK(b.Left);
                    int r = ExprToRK(b.Right);
                    SetLine(b);
                    bool expect = jumpWhen;
                    OpCode op;
                    switch (b.Op)
                    {
                        case BinaryOp.Eq: op = OpCode.Eq; break;
                        case BinaryOp.Ne: op = OpCode.Eq; expect = !expect; break;
                        case BinaryOp.Lt: op = OpCode.Lt; break;
                        case BinaryOp.Le: op = OpCode.Le; break;
                        case BinaryOp.Gt: op = OpCode.Lt; (l, r) = (r, l); break;
                        default: op = OpCode.Le; (l, r) = (r, l); break;
                    }
                    Emit(op, expect ? 1 : 0, l, r);
                    jumps.Add(EmitJump());
                    _fs.FreeReg = mark;
                    return;
                }
            case BoolExpr { Value: var v }:
                if (v == jumpWhen) jumps.Add(EmitJump());
                return;
            case NilExpr:
                if (!jumpWhen) jumps.Add(EmitJump());
                return;
        }
        int reg = ExprToAnyReg(e);
        jumps.Add(EmitJump(jumpWhen ? OpCode.JmpIf : OpCode.JmpIfNot, reg));
        _fs.FreeReg = mark;
    }

    /// <summary>
    /// Compiles a call. Results: want == -1 keeps all (open), otherwise exactly `want` values are left
    /// starting at the returned base register. When want == 1 and dst >= 0 the value is moved to dst.
    /// </summary>
    private int Call(Expr e, int dst, int want, bool tail = false)
    {
        int mark = _fs.FreeReg;
        int @base = dst >= 0 && IsTopTemp(dst) ? dst : Alloc();
        int nargs = 0;
        List<Expr> args;
        int? optionalSkip = null;
        CameoDotDispatch dotDispatch = e is CallExpr { CameoDotCall: true, Callee: IndexExpr { IsDot: true } } ce
            ? ce.DotDispatch
            : CameoDotDispatch.Function;
        bool useSelf = e is CallExpr { CameoDotCall: true, Callee: IndexExpr { IsDot: true } } && dotDispatch != CameoDotDispatch.Function;
        bool prepareDot = useSelf && dotDispatch == CameoDotDispatch.Dynamic;
        if (e is MethodCallExpr m)
        {
            int self = Alloc();
            ExprTo(m.Object, self);
            SetLine(m);
            Emit(OpCode.Self, @base, self, KString(m.Name));
            nargs = 1;
            args = m.Args;
        }
        else
        {
            var c = (CallExpr)e;
            if (c.ExtensionCalleeRef != null && c.Callee is IndexExpr extDot)
            {
                ExprTo(c.ExtensionCalleeRef, @base);
                args = [extDot.Object, .. c.Args];
            }
            else
            {
                if (useSelf)
                {
                    var dot = (IndexExpr)c.Callee;
                    int self = Alloc();
                    ExprTo(dot.Object, self);
                    if (c.IsOptional || dot.IsOptional)
                    {
                        tail = false;
                        Emit(OpCode.LoadNil, @base, 0);
                        Emit(OpCode.Eq, 1, self, ~KNil());
                        optionalSkip = EmitJump();
                    }
                    SetLine(c);
                    Emit(OpCode.Self, @base, self, KString(((StringExpr)dot.Key).Value));
                    nargs = 1;
                }
                else if (c.IsOptional)
                {
                    tail = false;
                    ExprTo(c.Callee, @base);
                    Emit(OpCode.Eq, 1, @base, ~KNil());
                    optionalSkip = EmitJump();
                }
                else ExprTo(c.Callee, @base);
                if (c.DecodedSchemaJson != null)
                    args = [.. c.Args, new StringExpr { Value = c.DecodedSchemaJson, Line = c.Line, Col = c.Col }];
                else
                    args = c.Args;
            }
        }
        bool open = false;
        for (int i = 0; i < args.Count; i++)
        {
            Expr a = args[i];
            if (i == args.Count - 1 && IsMulti(a))
            {
                Multi(a, -1);
                open = true;
            }
            else
            {
                ExprTo(a, Alloc());
                nargs++;
            }
        }
        SetLine(e);
        if (prepareDot)
        {
            Emit(OpCode.PrepareDotCall, @base, open ? 0 : nargs + 1);
            open = true;
        }
        if (tail) Emit(OpCode.TailCall, @base, open ? 0 : nargs + 1, 0);
        else Emit(OpCode.Call, @base, open ? 0 : nargs + 1, want + 1);
        if (optionalSkip is { } skipJmp)
        {
            int afterCall = EmitJump();
            PatchJump(skipJmp, Pc);
            if (want > 1) Emit(OpCode.LoadNil, @base, want - 1);
            else Emit(OpCode.LoadNil, @base, 0);
            PatchJump(afterCall, Pc);
        }
        if (want == 1 && dst >= 0)
        {
            _fs.FreeReg = mark;
            if (dst != @base) Emit(OpCode.Move, dst, @base);
            return dst;
        }
        _fs.FreeReg = @base + Math.Max(want, 0);
        Touch(_fs.FreeReg + 1);
        return @base;
    }

    private void Table(TableExpr t, int dst)
    {
        int reg = IsTopTemp(dst) ? dst : Alloc();
        int narr = 0, nhash = 0;
        foreach (TableItem item in t.Items)
        {
            if (item.Kind == TableItemKind.Positional) narr++; else nhash++;
        }
        SetLine(t);
        Emit(OpCode.NewTable, reg, Math.Min(narr, 1 << 20), Math.Min(nhash, 1 << 20));
        int pending = 0;   // positional values waiting in reg+1..reg+pending
        int stored = 0;    // positional values already stored
        for (int i = 0; i < t.Items.Count; i++)
        {
            TableItem item = t.Items[i];
            SetLine(item);
            switch (item.Kind)
            {
                case TableItemKind.Positional:
                    if (i == t.Items.Count - 1 && IsMulti(item.Value))
                    {
                        Multi(item.Value, -1);
                        Emit(OpCode.SetList, reg, 0, stored);
                        pending = 0;
                        _fs.FreeReg = reg + 1;
                        continue;
                    }
                    ExprTo(item.Value, Alloc());
                    pending++;
                    if (pending == 50)
                    {
                        Emit(OpCode.SetList, reg, pending, stored);
                        stored += pending;
                        pending = 0;
                        _fs.FreeReg = reg + 1;
                    }
                    break;
                case TableItemKind.Named:
                    {
                        int mark = _fs.FreeReg;
                        int v = ExprToRK(item.Value);
                        Emit(OpCode.SetField, reg, KString(((StringExpr)item.Key!).Value), v);
                        _fs.FreeReg = mark;
                        break;
                    }
                default:
                    {
                        int mark = _fs.FreeReg;
                        int k = ExprToRK(item.Key!);
                        int v = ExprToRK(item.Value);
                        Emit(OpCode.SetTable, reg, k, v);
                        _fs.FreeReg = mark;
                        break;
                    }
            }
        }
        if (pending > 0) Emit(OpCode.SetList, reg, pending, stored);
        _fs.FreeReg = reg + 1;
        if (t.CameoMetatableSym != null || t.CameoRecordId != null)
        {
            int callBase = Alloc();
            Emit(OpCode.GetGlobal, callBase, KString("__cameo_bless"));
            int a0 = Alloc();
            Emit(OpCode.Move, a0, reg);
            int a1 = Alloc();
            if (t.CameoMetatableSym is LocalSym mtSym)
            {
                if (mtSym.Owner == _fs.Info)
                {
                    if (mtSym.Captured) Emit(OpCode.GetBox, a1, mtSym.Reg);
                    else Emit(OpCode.Move, a1, mtSym.Reg);
                }
                else Emit(OpCode.GetUpval, a1, _fs.Info.UpvalueIndex[mtSym]);
            }
            else Emit(OpCode.LoadK, a1, KString(t.CameoRecordId!));
            Emit(OpCode.Call, callBase, 3, 1);
            _fs.FreeReg = reg + 1;
        }
        if (reg != dst) Emit(OpCode.Move, dst, reg);
    }

    // ================================================================== `is`

    // Fallback used when the type checker did not run: decide from the type's syntax alone.
    private static TypeTest SyntacticTest(TypeNode t)
    {
        switch (t)
        {
            case NameTypeNode { Names.Count: 1, TypeArgs: null } n:
                switch (n.Names[0])
                {
                    case "nil": return new KindTest(TypeKindTest.Nil);
                    case "boolean": return new KindTest(TypeKindTest.Boolean);
                    case "number": return new KindTest(TypeKindTest.Number);
                    case "integer": return new KindTest(TypeKindTest.Integer);
                    case "string": return new KindTest(TypeKindTest.String);
                    case "thread": return new KindTest(TypeKindTest.Thread);
                    case "userdata": return new KindTest(TypeKindTest.Userdata);
                }
                return new KindTest(TypeKindTest.Table);
            case FunctionTypeNode: return new KindTest(TypeKindTest.Function);
            case EnumTypeNode: return new KindTest(TypeKindTest.String);
            case UnionTypeNode u:
                {
                    var any = new AnyOfTest();
                    foreach (TypeNode m in u.Members) any.Options.Add(SyntacticTest(m));
                    return any;
                }
            default: return new KindTest(TypeKindTest.Table);
        }
    }

    // dst = (value in `reg` passes `test`); reg != dst.
    private void EmitTypeTest(TypeTest test, int reg, int dst)
    {
        switch (test)
        {
            case KindTest k:
                Emit(OpCode.IsKind, dst, reg, (int)k.Kind);
                break;
            case AnyOfTest any:
                {
                    if (any.Options.Count == 0)
                    {
                        Emit(OpCode.LoadBool, dst, 0);
                        break;
                    }
                    var done = new List<int>();
                    for (int i = 0; i < any.Options.Count; i++)
                    {
                        EmitTypeTest(any.Options[i], reg, dst);
                        if (i < any.Options.Count - 1) done.Add(EmitJump(OpCode.JmpIf, dst));
                    }
                    PatchHere(done);
                    break;
                }
            case WhereTest w:
                {
                    // Bind `self` to the tested value and evaluate the where clause.
                    int mark = _fs.FreeReg;
                    int savedActive = _fs.ActiveTop;
                    var sym = (LocalSym?)w.SelfSymbol ?? throw new InvalidOperationException("where test was not resolved");
                    int self = Alloc();
                    Emit(OpCode.Move, self, reg);
                    DeclareLocal(sym, self);
                    int tmp = Alloc();
                    ExprTo(w.Condition, tmp);
                    // normalise to a boolean
                    Emit(OpCode.Not, tmp, tmp);
                    Emit(OpCode.Not, dst, tmp);
                    _fs.FreeReg = mark;
                    _fs.ActiveTop = savedActive;
                    break;
                }
            default:
                throw new InvalidOperationException("unknown type test");
        }
    }
}
