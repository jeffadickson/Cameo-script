namespace Cameo.Runtime.Syntax;

public sealed partial class Parser
{
    // Contextual lookahead preserves calls, assignments and fields named let in both languages.
    private bool AtCameoLet() => _allowExpressionFunctions && IsName("let")
        && (TokIsName(PeekTok()) || TokIsOp(PeekTok(), "{") || TokIsOp(PeekTok(), "[")
            || (_allowMacroVars && TokIsOp(PeekTok(), "$")));

    private bool AtCameoVar() => _allowExpressionFunctions && IsName("var")
        && (TokIsName(PeekTok()) || TokIsOp(PeekTok(), "{") || TokIsOp(PeekTok(), "["));

    private Stat ParseCameoLet() => ParseCameoLetSequence(allowTry: false)[0];

    private Expr LowerCameoPipe(Expr lhs, Expr stage, Token pipe)
    {
        // A tagged template already has all its arguments: like a grouped call, its result is the stage.
        if (stage is CallExpr { IsTaggedTemplate: false } call)
        {
            ApplyPipeArg(lhs, call.Args, call.ArgNames, pipe);
            return call;
        }
        if (stage is MethodCallExpr mc)
        {
            ApplyPipeArg(lhs, mc.Args, mc.ArgNames, pipe);
            return mc;
        }
        return At(new CallExpr
        {
            Callee = stage,
            Args = [lhs],
            CameoDotCall = stage is IndexExpr { IsDot: true }
        }, pipe);
    }

    private void ApplyPipeArg(Expr lhs, List<Expr> args, List<string?>? argNames, Token pipe)
    {
        int slot = -1;
        for (int i = 0; i < args.Count; i++)
        {
            if (args[i] is NameExpr { Name: "_" })
            {
                if (slot >= 0)
                    throw Error("pipe placeholder '_' may appear at most once per stage", pipe);
                slot = i;
            }
        }
        if (slot >= 0)
        {
            args[slot] = lhs;
        }
        else
        {
            args.Insert(0, lhs);
            argNames?.Insert(0, null);
        }
    }

    // Hoisted statements for expression-position `try` inside the current block statement.
    private List<Stat>? _hoistedStats;
    private bool _allowTryHoist;

    private bool AtCameoTry() => IsName("try")
        && (TokIsName(PeekTok()) || TokIsOp(PeekTok(), "("))
        && PeekTok().Line == Cur.Line;

    private List<Stat> ParseCameoLetSequence(bool allowTry = true)
    {
        Token start = _toks[_p++];
        if (IsOp("{") || IsOp("[")) return ParseCameoDestructure(start, isConst: true);
        var declaration = At(new LocalStat(), start);
        ParseAttribNames(declaration.Names);
        foreach (AttribName name in declaration.Names)
        {
            if (name.Attrib != null) throw Error("let bindings do not accept local attributes", start);
            name.Attrib = "const";
            name.IsCameoLet = true;
        }
        if (AcceptOp(":")) declaration.Types = ParseTypeList();
        if (!AcceptOp("=")) throw Error("let binding requires an initializer ('= expression')", start);
        if (allowTry && AtCameoTry())
            return LowerCameoTry(declaration, _toks[_p++]);
        declaration.Values = ParseExprList();
        return [declaration];
    }

    private List<Stat> ParseCameoDestructure(Token start, bool isConst)
    {
        bool isArray = IsOp("[");
        Token open = ExpectOp(isArray ? "[" : "{");
        var specs = new List<(string? Field, int Index, Token Binding)>();
        int idx = 0;
        while (!IsOp(isArray ? "]" : "}"))
        {
            Token fieldOrName = ExpectName();
            if (isArray)
            {
                if (fieldOrName.Text != "_") specs.Add((null, idx, fieldOrName));
                idx++;
            }
            else
            {
                Token binding = fieldOrName;
                if (AcceptOp("=") || AcceptOp(":")) binding = ExpectName();
                specs.Add((fieldOrName.Text, 0, binding));
            }
            if (!AcceptOp(",") && !AcceptOp(";")) break;
        }
        ExpectClose(isArray ? "]" : "}", isArray ? "[" : "{", open);
        if (!AcceptOp("=")) throw Error("destructuring binding requires an initializer ('= expression')", start);
        Expr rhs = ParseExpr();
        string tmpName = "\0destr-" + start.Pos;
        var tmp = At(new LocalStat
        {
            Names = [At(new AttribName { Name = tmpName }, start)],
            Values = [At(new ParenExpr { Inner = rhs }, start)],
        }, start);
        var stats = new List<Stat>(specs.Count + 1) { tmp };
        foreach (var (field, index, binding) in specs)
        {
            Expr key = field != null
                ? At(new StringExpr { Value = field }, binding)
                : At(new NumberExpr { IsInteger = true, IntValue = index }, binding);
            var attr = At(new AttribName { Name = binding.Text, Attrib = isConst ? "const" : null, IsCameoLet = isConst }, binding);
            stats.Add(At(new LocalStat
            {
                Names = [attr],
                Values = [At(new IndexExpr { Object = At(new NameExpr { Name = tmpName }, binding), Key = key, IsDot = field != null, IsArrayDestructure = field == null }, binding)],
            }, binding));
        }
        return stats;
    }

    // Parses an expression-position `try expr [catch ...]` by hoisting the lowering statements
    // before the enclosing statement and returning the payload temporary.
    private Expr ParseCameoTryExpr()
    {
        Token start = _toks[_p++];
        string payload = "\0try-expr-" + start.Pos;
        var stats = LowerCameoTryCore(start, payload);
        _hoistedStats!.AddRange(stats);
        return At(new NameExpr { Name = payload }, start);
    }

    // Lower before resolution, so propagation uses the same return and resource
    // cleanup path as source returns. NUL cannot appear in a source identifier.
    private List<Stat> LowerCameoTry(LocalStat declaration, Token start)
    {
        if (declaration.Names.Count != 1 || declaration.Types is { Count: not 1 })
            throw Error("try requires one binding", start);
        string payload = "\0try-value-" + start.Pos;
        List<Stat> stats = LowerCameoTryCore(start, payload);
        declaration.Values = [At(new NameExpr { Name = payload }, start)];
        stats.Add(declaration);
        return stats;
    }

    private Block ParseCameoCatchBody(Token open, Token? binding, Func<string, Expr> inspect, Func<Expr, AssignStat> setPayload)
    {
        var block = At(new Block(), open);
        if (binding != null)
        {
            block.Stats.Add(At(new LocalStat
            {
                Names = [At(new AttribName { Name = binding.Text, Attrib = "const", IsCameoLet = true }, binding)],
                Values = [inspect("issue")],
            }, binding));
        }
        while (!IsOp("}") && Cur.Kind != TokenKind.Eof)
        {
            if (IsKw("return"))
            {
                block.Stats.Add(ParseReturn());
                break;
            }
            if (AtCameoLet())
            {
                EnterLevel();
                try { block.Stats.AddRange(ParseCameoLetSequence()); }
                finally { _levels--; }
                continue;
            }
            if (AtCameoVar())
            {
                EnterLevel();
                try { block.Stats.AddRange(ParseCameoVarSequence()); }
                finally { _levels--; }
                continue;
            }
            if (AtCameoDeclaration("using") && (TokIsOp(PeekTok(2), "=") || TokIsOp(PeekTok(2), ":")))
            {
                block.Stats.Add(ParseCameoUsing());
                continue;
            }
            if (AtCameoDefer())
            {
                block.Stats.Add(ParseCameoDefer());
                continue;
            }
            if (AtCameoMutRecord())
            {
                EnterLevel();
                try { _p++; block.Stats.AddRange(ParseCameoRecordSequence(isGlobal: false, isReadonly: false)); }
                finally { _levels--; }
                continue;
            }
            if (AtCameoReadonlyRecord())
            {
                EnterLevel();
                try { _p++; block.Stats.AddRange(ParseCameoRecordSequence(isGlobal: false, isReadonly: true)); }
                finally { _levels--; }
                continue;
            }
            if (AtCameoDeclaration("record"))
            {
                EnterLevel();
                try { block.Stats.AddRange(ParseCameoRecordSequence(isGlobal: false, isReadonly: true)); }
                finally { _levels--; }
                continue;
            }
            if (AtCameoDeclaration("interface"))
            {
                EnterLevel();
                try { block.Stats.Add(ParseCameoInterface(isGlobal: false)); }
                finally { _levels--; }
                continue;
            }
            if (IsKw("if") || IsKw("while") || IsKw("for") || IsKw("do") || IsKw("repeat") || IsKw("local")
                || AtCameoDeclaration("fn")
                || AtCameoEnum()
                || IsOp(";"))
            {
                Stat? st = ParseStatement();
                if (st != null) block.Stats.Add(st);
                continue;
            }
            // Could be a trailing recovery expression, an assignment statement, or a call statement.
            int saved = _p;
            Expr expr = ParseExpr();
            AcceptOp(";");
            if (IsOp("}"))
            {
                block.Stats.Add(setPayload(expr));
                break;
            }
            // Assignment or compound assignment statement inside catch block
            if (IsOp("=") || IsOp(",") || (Cur.Kind == TokenKind.Op && CompoundOp(Cur.Text, out _)))
            {
                _p = saved;
                Stat? st = ParseStatement();
                if (st != null) block.Stats.Add(st);
                continue;
            }
            if (expr is CallExpr or MethodCallExpr)
            {
                block.Stats.Add(At(new CallStat { Call = expr }, open));
                continue;
            }
            throw Error("expected '}' after catch recovery expression");
        }
        ExpectClose("}", "{", open);
        return block;
    }

    private List<Stat> LowerCameoTryCore(Token start, string payload)
    {
        if (_allowMacroVars) throw Error("try is unavailable inside macro quotes", start);
        string capture = "\0try-result-" + start.Pos;
        NameExpr Name(string name) => At(new NameExpr { Name = name }, start);
        Expr Inspect(string method) => At(new MethodCallExpr { Object = Name(capture), Name = method }, start);
        Block Body(Stat statement) => At(new Block { Stats = [statement] }, start);
        LocalStat Temp(string name) => At(new LocalStat { Names = [At(new AttribName { Name = name }, start)] }, start);
        AssignStat SetPayload(Expr value) => At(new AssignStat { Targets = [Name(payload)], Values = [value] }, start);

        LocalStat operand = Temp(capture);
        operand.Values.Add(At(new ParenExpr { Inner = ParseExpr() }, start));
        operand.CameoTryOperand = true;
        LocalStat valueSlot = Temp(payload);
        valueSlot.CameoTryPayloadOf = capture;
        var branch = At(new IfStat(), start);
        branch.Clauses.Add((Inspect("isOk"), Body(SetPayload(Inspect("value")))));
        HashSet<string> seen = new(StringComparer.Ordinal);
        bool hasCatchAll = false;
        while (IsName("catch"))
        {
            if (TokIsOp(PeekTok(), "(") && TokIsName(PeekTok(2)) && TokIsOp(PeekTok(3), ")") && TokIsOp(PeekTok(4), "{"))
            {
                if (hasCatchAll) throw Error("duplicate catch-all clause", Cur);
                _p++; // catch
                _p++; // (
                Token errName = ExpectName();
                ExpectOp(")");
                Token open = ExpectOp("{");
                branch.Else = ParseCameoCatchBody(open, errName, Inspect, SetPayload);
                hasCatchAll = true;
                continue;
            }
            if (TokIsName(PeekTok()) && PeekTok().Text == "_" && TokIsOp(PeekTok(2), "{"))
            {
                if (hasCatchAll) throw Error("duplicate catch-all clause", Cur);
                _p++; // catch
                _p++; // _
                Token open = ExpectOp("{");
                branch.Else = ParseCameoCatchBody(open, null, Inspect, SetPayload);
                hasCatchAll = true;
                continue;
            }
            bool namedPlain = TokIsName(PeekTok()) && TokIsOp(PeekTok(2), "{");
            bool namedBound = TokIsName(PeekTok()) && TokIsOp(PeekTok(2), "(") && TokIsName(PeekTok(3)) && TokIsOp(PeekTok(4), ")") && TokIsOp(PeekTok(5), "{");
            if (!namedPlain && !namedBound) break;
            if (hasCatchAll) throw Error("catch-all clause must be last", Cur);
            _p++; // catch
            Token name = ExpectName();
            if (!seen.Add(name.Text)) throw Error($"duplicate catch case '{name.Text}'", name);
            Token? errBinding = null;
            if (namedBound)
            {
                ExpectOp("(");
                errBinding = ExpectName();
                ExpectOp(")");
            }
            Token openBrace = ExpectOp("{");
            Block recoveryBlock = ParseCameoCatchBody(openBrace, errBinding, Inspect, SetPayload);
            var kind = At(new IndexExpr { Object = Inspect("issue"), Key = At(new StringExpr { Value = "kind" }, name), IsDot = true }, name);
            var label = At(new StringExpr { Value = name.Text }, name);
            (operand.CameoCatchCases ??= []).Add(label);
            branch.Clauses.Add((At(new BinaryExpr { Left = kind, Op = BinaryOp.Eq, Right = label }, name), recoveryBlock));
        }
        if (!hasCatchAll)
            branch.Else = Body(At(new ReturnStat { CameoErrorPropagation = true, CameoTrySource = operand, Values = [Name(capture)] }, start));
        return [operand, valueSlot, branch];
    }

    private bool TryParseGenericCall(Expr callee, out Expr callExpr)
    {
        callExpr = null!;
        if (callee is not (NameExpr or IndexExpr)) return false;
        int save = _p;
        var savedToks = new List<Token>(_toks);
        bool savedBorrowed = _borrowedTokens;
        try
        {
            Token open = _toks[_p++]; // '<'
            var targs = new List<TypeNode> { ParseTypeArg() };
            while (AcceptOp(",")) targs.Add(ParseTypeArg());
            ExpectTypeClose();
            if (!IsOp("("))
            {
                _p = save;
                _toks = savedToks;
                _borrowedTokens = savedBorrowed;
                return false;
            }
            var call = At(new CallExpr
            {
                Callee = callee,
                CameoDotCall = callee is IndexExpr { IsDot: true },
                TypeArgs = targs,
            }, open);
            call.Args = ParseArgs(out call.ArgNames);
            callExpr = call;
            return true;
        }
        catch (CameoSyntaxException)
        {
            _p = save;
            _toks = savedToks;
            _borrowedTokens = savedBorrowed;
            return false;
        }
    }

    private bool AtCameoEnum() => AtCameoDeclaration("enum")
        && (TokIsOp(PeekTok(2), "{")
            || (TokIsOp(PeekTok(2), ":") && TokIsName(PeekTok(3)) && PeekTok(3).Text == "integer" && TokIsOp(PeekTok(4), "{")));

    private Stat ParseCameoEnum(bool isGlobal = false)
    {
        Token start = _toks[_p++]; // enum
        Token name = ExpectName();
        bool isIntEnum = false;
        if (AcceptOp(":"))
        {
            Token baseTok = ExpectName();
            if (baseTok.Text != "integer")
                throw Error($"unsupported enum underlying type '{baseTok.Text}' (expected 'integer')", baseTok);
            isIntEnum = true;
        }
        Token open = ExpectOp("{");
        var def = At(new EnumTypeNode { IsIntEnum = isIntEnum }, name);
        if (isIntEnum)
        {
            def.IntMembers = new List<(string, long)>();
            var env = new Dictionary<string, long>(StringComparer.Ordinal);
            long nextVal = 0;
            int iota = 0;
            while (!IsOp("}") && Cur.Kind != TokenKind.Eof)
            {
                Token mTok = ExpectName();
                long val;
                if (AcceptOp("="))
                {
                    Expr expr = ParseExpr();
                    val = EvalConstIntEnumExpr(expr, env, iota, mTok);
                }
                else
                {
                    val = nextVal;
                }
                if (env.ContainsKey(mTok.Text))
                    throw Error($"duplicate enum member '{mTok.Text}'", mTok);
                env[mTok.Text] = val;
                def.IntMembers.Add((mTok.Text, val));
                def.Values.Add(mTok.Text);
                nextVal = unchecked(val + 1);
                iota++;
                AcceptOp(",");
            }
        }
        else
        {
            while (Cur.Kind == TokenKind.String)
            {
                def.Values.Add(Cur.Text);
                _p++;
                AcceptOp(",");
            }
        }
        ExpectClose("}", "{", open);
        return At(new TypeDeclStat
        {
            IsGlobal = isGlobal,
            Name = At(new AttribName { Name = name.Text }, name),
            Kind = TypeDeclKind.Enum,
            Def = def,
        }, start);
    }

    private long EvalConstIntEnumExpr(Expr e, Dictionary<string, long> env, int iota, Token at)
    {
        switch (e)
        {
            case NumberExpr { IsInteger: true } n: return n.IntValue;
            case ParenExpr p: return EvalConstIntEnumExpr(p.Inner, env, iota, at);
            case NameExpr nm:
                if (nm.Name == "iota") return iota;
                if (env.TryGetValue(nm.Name, out long mv)) return mv;
                throw Error($"unknown constant '{nm.Name}' in integer enum initializer", at);
            case UnaryExpr u:
                {
                    long v = EvalConstIntEnumExpr(u.Operand, env, iota, at);
                    return u.Op switch
                    {
                        UnaryOp.Neg => unchecked(-v),
                        UnaryOp.BNot => ~v,
                        _ => throw Error($"unsupported unary operator in integer enum initializer", at),
                    };
                }
            case BinaryExpr b:
                {
                    long l = EvalConstIntEnumExpr(b.Left, env, iota, at);
                    long r = EvalConstIntEnumExpr(b.Right, env, iota, at);
                    return b.Op switch
                    {
                        BinaryOp.Add => unchecked(l + r),
                        BinaryOp.Sub => unchecked(l - r),
                        BinaryOp.Mul => unchecked(l * r),
                        BinaryOp.IDiv when r != 0 => l / r,
                        BinaryOp.Mod when r != 0 => l % r,
                        BinaryOp.BAnd => l & r,
                        BinaryOp.BOr => l | r,
                        BinaryOp.BXor => l ^ r,
                        BinaryOp.Shl => r is >= 0 and < 64 ? l << (int)r : 0L,
                        BinaryOp.Shr => r is >= 0 and < 64 ? (long)((ulong)l >> (int)r) : 0L,
                        BinaryOp.AShr => r is >= 0 and < 64 ? l >> (int)r : (l < 0 ? -1L : 0L),
                        _ => throw Error($"unsupported binary operator in integer enum initializer", at),
                    };
                }
            default:
                throw Error("integer enum initializer must be a compile-time integer constant expression", at);
        }
    }

    private List<Diagnostic>? CollectStrictDiagnostics()
    {
        List<Diagnostic>? diags = null;
        void Add(Token tok, string msg) => (diags ??= []).Add(new Diagnostic(_file, tok.Line, tok.Col, "CAMEO-STRICT: " + msg));
        for (int i = 0; i < _toks.Count; i++)
        {
            Token tok = _toks[i];
            if (tok.Kind == TokenKind.Keyword)
            {
                switch (tok.Text)
                {
                    case "and": Add(tok, "use '&&' instead of legacy 'and' in strict Cameo mode"); break;
                    case "or": Add(tok, "use '||' instead of legacy 'or' in strict Cameo mode"); break;
                    case "not": Add(tok, "use '!' instead of legacy 'not' in strict Cameo mode"); break;
                    case "goto": Add(tok, "avoid legacy 'goto' in strict Cameo mode; use labeled 'break'/'continue' instead"); break;
                }
            }
            else if (tok.Kind == TokenKind.Op)
            {
                if (tok.Text == "~=") Add(tok, "use '!=' instead of legacy '~=' in strict Cameo mode");
                else if (tok.Text == "::") Add(tok, "use 'label: for/while' instead of legacy '::label::' in strict Cameo mode");
            }
            else if (tok.Kind == TokenKind.Name && tok.Text == "readonly"
                && i + 1 < _toks.Count && _toks[i + 1].Kind == TokenKind.Name && _toks[i + 1].Text == "record")
            {
                Add(tok, "'record' is already immutable by default in Cameo; omit redundant 'readonly'");
            }
        }
        return diags;
    }

    private bool AtCameoGuard()
    {
        if (!_allowExpressionFunctions || !IsName("guard")) return false;
        Token next = PeekTok();
        if (next.Line != Cur.Line) return false;
        if (TokIsName(next) && next.Text is "let" or "var") return true;
        if (next.Kind == TokenKind.Op && next.Text is "=" or "," or "." or ":" or "[" or "+=" or "-=" or "*=" or "/=" or "~/=" or "%=" or "^=" or "**=" or "..=" or "&=" or "|=" or "<<=" or ">>=" or ">>>=")
            return false;
        // Scan forward on the same/following lines to see if `else {` follows before a statement terminator
        int depth = 0;
        for (int i = _p + 1; i < _toks.Count; i++)
        {
            Token tk = _toks[i];
            if (tk.Kind == TokenKind.Eof) return false;
            if (tk.Kind == TokenKind.Op)
            {
                if (tk.Text is "(" or "[" or "{") depth++;
                else if (tk.Text is ")" or "]" or "}") { if (depth == 0) return false; depth--; }
            }
            else if (depth == 0 && tk.Kind == TokenKind.Keyword && tk.Text == "else" && i + 1 < _toks.Count && TokIsOp(_toks[i + 1], "{"))
            {
                return true;
            }
            if (depth == 0 && tk.Line > Cur.Line && tk.Kind != TokenKind.Keyword)
                return false;
        }
        return false;
    }

    private List<Stat> ParseCameoGuardSequence()
    {
        Token start = _toks[_p++]; // guard
        if (AtCameoLet() || AtCameoVar())
        {
            List<Stat> initStats = AtCameoLet() ? ParseCameoLetSequence(allowTry: true) : ParseCameoVarSequence(allowTry: true);
            Expr failCond;
            if (AcceptOp(";"))
            {
                Expr cond = ParseExpr();
                failCond = At(new UnaryExpr { Op = UnaryOp.Not, Operand = At(new ParenExpr { Inner = cond }, start) }, start);
            }
            else
            {
                if (initStats[^1] is not LocalStat { Names.Count: 1 } ls)
                    throw Error("guard optional binding without '; condition' requires a single binding name", start);
                string boundName = ls.Names[0].Name;
                failCond = At(new BinaryExpr
                {
                    Left = At(new NameExpr { Name = boundName }, start),
                    Op = BinaryOp.Eq,
                    Right = At(new NilExpr(), start),
                }, start);
            }
            ExpectKw("else");
            Block elseBody = ParseBraceBlock();
            var guardIf = At(new IfStat { IsGuardElse = true }, start);
            guardIf.Clauses.Add((failCond, elseBody));
            initStats.Add(guardIf);
            return initStats;
        }
        else
        {
            Expr cond = ParseExpr();
            ExpectKw("else");
            Block elseBody = ParseBraceBlock();
            var guardIf = At(new IfStat { IsGuardElse = true }, start);
            guardIf.Clauses.Add((At(new UnaryExpr { Op = UnaryOp.Not, Operand = At(new ParenExpr { Inner = cond }, start) }, start), elseBody));
            return [guardIf];
        }
    }

    private bool AtCameoDefer() => _allowExpressionFunctions && IsName("defer")
        && (TokIsOp(PeekTok(), "{")
            || (PeekTok().Line == Cur.Line && TokIsName(PeekTok())));

    private Stat ParseCameoDefer()
    {
        Token start = _toks[_p++]; // defer
        if (IsOp("{"))
        {
            Block body = ParseBraceBlock();
            return At(new DeferStat { Body = body, IsBlock = true }, start);
        }
        Stat? inner = ParseStatement();
        if (inner == null) throw Error("defer requires a statement or block", start);
        var b = At(new Block { Stats = [inner] }, start);
        return At(new DeferStat { Body = b, IsBlock = false }, start);
    }

    private bool AtCameoLoopLabel() => _allowExpressionFunctions
        && Cur.Kind == TokenKind.Name
        && TokIsOp(PeekTok(), ":")
        && PeekTok(2).Kind == TokenKind.Keyword
        && PeekTok(2).Text is "for" or "while";

    private bool AtCameoTypeAlias()
    {
        if (!_allowExpressionFunctions || !IsName("type") || !TokIsName(PeekTok())) return false;
        Token after = PeekTok(2);
        if (TokIsOp(after, "=") || TokIsOp(after, "<")) return true;
        // Go-style distinct nominal newtype: `type TaskId integer` (without `=`)
        return after.Line == PeekTok().Line && (TokIsName(after) || TokIsOp(after, "{") || TokIsOp(after, "("));
    }

    private Stat ParseCameoTypeAlias(bool isGlobal)
    {
        Token start = _toks[_p++]; // type
        Token name = ExpectName();
        var s = At(new TypeDeclStat
        {
            IsGlobal = isGlobal,
            Kind = TypeDeclKind.Alias,
            Name = At(new AttribName { Name = name.Text }, name),
        }, start);
        if (IsOp("<")) s.TypeParams = ParseTypeParams();
        if (AcceptOp("="))
        {
            s.Def = ParseNewType(name);
            if (s.Def is RecordTypeNode r)
            {
                s.Kind = r.IsInterface ? TypeDeclKind.Interface : TypeDeclKind.Record;
                r.TypeParams ??= s.TypeParams;
            }
            else if (s.Def is EnumTypeNode) s.Kind = TypeDeclKind.Enum;
        }
        else
        {
            if (s.TypeParams != null)
                throw Error("generic type aliases require '=' before the target type", start);
            s.IsDistinct = true;
            s.Def = ParseType();
        }
        return s;
    }

    private Expr BuildCameoRegexLiteral(Token regexTok)
    {
        string patternStr = regexTok.Text;
        string flagsStr = regexTok.Flags ?? "";
        var regexNew = At(new CallExpr
        {
            Callee = At(new IndexExpr
            {
                Object = At(new NameExpr { Name = "regex" }, regexTok),
                Key = At(new StringExpr { Value = "new" }, regexTok),
                IsDot = true,
            }, regexTok),
            Args = flagsStr.Length > 0
                ? [At(new StringExpr { Value = patternStr }, regexTok), At(new StringExpr { Value = flagsStr }, regexTok)]
                : [At(new StringExpr { Value = patternStr }, regexTok)],
        }, regexTok);
        return At(new CallExpr
        {
            Callee = At(new NameExpr { Name = "unwrap" }, regexTok),
            Args = [regexNew],
        }, regexTok);
    }

    private Expr LowerCameoRegexMatch(Expr lhs, Expr rhs, Token opTok, bool negate)
    {
        var testCallee = At(new IndexExpr
        {
            Object = At(new NameExpr { Name = "regex" }, opTok),
            Key = At(new StringExpr { Value = "test" }, opTok),
            IsDot = true,
        }, opTok);
        // Fast path: `s =~ /pat/flags` avoids allocating a Regex userdata object per evaluation.
        List<Expr> args;
        if (rhs is CallExpr { Callee: NameExpr { Name: "unwrap" }, Args: [CallExpr { Callee: IndexExpr { Object: NameExpr { Name: "regex" }, Key: StringExpr { Value: "new" } } } inner] }
            && inner.Args.Count is 1 or 2)
        {
            args = inner.Args.Count == 2 ? [lhs, inner.Args[0], inner.Args[1]] : [lhs, inner.Args[0]];
        }
        else
        {
            args = [lhs, rhs];
        }
        Expr call = At(new CallExpr { Callee = testCallee, Args = args }, opTok);
        return negate ? At(new UnaryExpr { Op = UnaryOp.Not, Operand = call }, opTok) : call;
    }

    // A closer belongs to its immediate block. Legacy nested blocks never inherit it.
    private bool _inBraceBlock;
    private int _expressionDepth;
    private int _headerExpressionDepth;
    private bool _borrowedTokens;

    // Probes borrow tokens only while the caller is suspended. The three token-list
    // mutation sites isolate their stream. Header memo keys use token identity, not
    // indices: splitting generic closers and deterministic class lowering preserve
    // source grammar. Replacement tokens have new identities; unchanged headers
    // retain reusable decisions even when a speculative stream is normalized.
    private void PrepareTokenMutation()
    {
        if (_borrowedTokens) { _toks = new List<Token>(_toks); _borrowedTokens = false; }
    }

    private bool AtCameoDeclaration(string name) => _allowExpressionFunctions && IsName(name)
        && TokIsName(PeekTok());

    // A using declaration has exactly one binding. Reuse the lexical close
    // attribute so all existing normal and exceptional exit paths own cleanup.
    private Stat ParseCameoUsing()
    {
        Token start = _toks[_p++];
        Token name = ExpectName();
        var binding = At(new AttribName { Name = name.Text, Attrib = "close", IsCameoLet = true }, name);
        var resource = At(new LocalStat { Names = [binding] }, start);
        if (AcceptOp(":"))
        {
            resource.Types = ParseTypeList();
            if (resource.Types.Count != 1) throw Error("using requires one resource type", start);
        }
        ExpectOp("=");
        resource.Values.Add(At(new ParenExpr { Inner = ParseExpr() }, start));
        return resource;
    }

    private Stat ParseCameoVar() => ParseCameoVarSequence(allowTry: false)[0];

    private List<Stat> ParseCameoVarSequence(bool allowTry = true)
    {
        Token start = _toks[_p++];
        if (IsOp("{") || IsOp("[")) return ParseCameoDestructure(start, isConst: false);
        var declaration = At(new LocalStat(), start);
        ParseAttribNames(declaration.Names);
        if (declaration.Names.Any(name => name.Attrib != null))
            throw Error("var bindings do not accept local attributes", start);
        if (AcceptOp(":")) declaration.Types = ParseTypeList();
        if (!AcceptOp("=")) throw Error("var binding requires an initializer ('= expression')", start);
        if (allowTry && AtCameoTry())
            return LowerCameoTry(declaration, _toks[_p++]);
        declaration.Values = ParseExprList();
        return [declaration];
    }

    private bool TryParseExtensionReceiver(out TypeNode recvType, out Token methodName)
    {
        recvType = null!;
        methodName = default!;
        // Quick reject: ordinary `fn name(` or `fn name<T>(`
        if (Cur.Kind != TokenKind.Name) return false;
        if (TokIsOp(PeekTok(), "(")) return false;
        int save = _p;
        var savedToks = new List<Token>(_toks);
        bool savedBorrowed = _borrowedTokens;
        try
        {
            TypeNode rt = ParseType();
            if (AcceptOp(".") && Cur.Kind == TokenKind.Name && (TokIsOp(PeekTok(), "(") || TokIsOp(PeekTok(), "<")))
            {
                recvType = rt;
                methodName = _toks[_p++];
                return true;
            }
            // ParseType() greedily consumes dotted names like `string.shout` or `MemView.readBe32`
            if (rt is NameTypeNode nt && nt.Names.Count >= 2 && nt.TypeArgs == null && (IsOp("(") || IsOp("<")))
            {
                Token lastTok = _toks[_p - 1];
                var recvNames = nt.Names.GetRange(0, nt.Names.Count - 1);
                recvType = new NameTypeNode { Names = recvNames, Line = nt.Line, Col = nt.Col };
                methodName = lastTok;
                return true;
            }
        }
        catch (CameoSyntaxException) { }
        _p = save;
        _toks = savedToks;
        _borrowedTokens = savedBorrowed;
        return false;
    }

    private Stat ParseCameoFunction()
    {
        Token start = _toks[_p++];
        if (TryParseExtensionReceiver(out TypeNode recvType, out Token methodName))
        {
            string synthName = $"\0ext-{start.Pos}-{methodName.Text}";
            FunctionBody body = ParseFunctionBody(start, methodName.Text, false, cameo: true);
            if (body.Params.Count == 0 || body.Params[0].Name != "self")
            {
                body.Params.Insert(0, At(new Param
                {
                    Name = "self",
                    Type = recvType,
                    IsImplicitSelf = true,
                }, start));
            }
            return At(new LocalFunctionStat
            {
                Name = At(new AttribName { Name = synthName }, methodName),
                Body = body,
                ExtensionReceiverType = recvType,
                ExtensionMethodName = methodName.Text,
            }, start);
        }
        Token name = ExpectName();
        var declaration = At(new LocalFunctionStat { Name = At(new AttribName { Name = name.Text }, name) }, start);
        declaration.Body = ParseFunctionBody(start, name.Text, false, cameo: true);
        return declaration;
    }

    private bool AcceptCameoReturnArrow()
    {
        if (!IsOp("-") || !TokIsOp(PeekTok(), ">") || Cur.End != PeekTok().Pos) return false;
        _p += 2;
        return true;
    }

    private Stat ParseCameoRecord() => ParseCameoRecordSequence(isGlobal: false)[0];

    private bool HasBracedTypeDecl(int nameOffset)
    {
        int i = _p + nameOffset + 1; // token after the type name
        int angle = 0;
        while (i < _toks.Count)
        {
            Token t = _toks[i];
            if (t.Kind == TokenKind.Eof) return false;
            if (t.Kind == TokenKind.Keyword && t.Text == "end") return false;
            if (t.Kind == TokenKind.Op && t.Text == "<") { angle++; i++; continue; }
            if (t.Kind == TokenKind.Op && t.Text == ">") { if (angle > 0) angle--; i++; continue; }
            if (angle == 0 && t.Kind == TokenKind.Op && t.Text == "{")
            {
                // `is {T}` is an array-part clause rather than a braced body
                if (i > 0 && _toks[i - 1].Kind == TokenKind.Name && _toks[i - 1].Text == "is")
                {
                    int depth = 1; i++;
                    while (i < _toks.Count && depth > 0)
                    {
                        if (_toks[i].Kind == TokenKind.Op && _toks[i].Text == "{") depth++;
                        else if (_toks[i].Kind == TokenKind.Op && _toks[i].Text == "}") depth--;
                        i++;
                    }
                    continue;
                }
                return true;
            }
            // Stop once we see something that starts a legacy body (e.g. `field: T` on a new line)
            if (angle == 0 && t.Kind == TokenKind.Op && t.Text == ":") return false;
            i++;
        }
        return false;
    }

    private Stat ParseCameoInterface(bool isGlobal)
    {
        Token start = _toks[_p++]; // interface
        Token name = ExpectName();
        return At(new TypeDeclStat
        {
            IsGlobal = isGlobal,
            Name = At(new AttribName { Name = name.Text }, name),
            Kind = TypeDeclKind.Interface,
            Def = ParseRecordBody(name, isInterface: true, braced: true),
        }, start);
    }

    // Inside a braced `interface`: `fn name[<T>](param: Type, ...) [-> RetType...]`
    // Implicitly prepends `self: self` unless the user explicitly wrote `self` as param 0.
    private void ParseCameoInterfaceMethod(RecordTypeNode r)
    {
        Token fnTok = _toks[_p++]; // fn
        Token methodName = ExpectName();
        var f = At(new FunctionTypeNode(), fnTok);
        if (IsOp("<")) f.TypeParams = ParseTypeParams();
        Token open = ExpectOp("(");
        bool explicitSelf = false;
        if (!IsOp(")"))
        {
            bool first = true;
            do
            {
                if (IsOp("..."))
                {
                    _p++;
                    if (Cur.Kind == TokenKind.Name) _p++;
                    ExpectOp(":");
                    f.VarArg = ParseType();
                    break;
                }
                if (first && Cur.Kind == TokenKind.Name && Cur.Text == "self"
                    && (TokIsOp(PeekTok(), ",") || TokIsOp(PeekTok(), ")") || TokIsOp(PeekTok(), ":")))
                {
                    Token st = _toks[_p++];
                    explicitSelf = true;
                    TypeNode selfType = AcceptOp(":") ? ParseType() : At(new NameTypeNode { Names = ["self"] }, st);
                    f.Params.Add(new ParamTypeNode { Name = "self", Type = selfType });
                    first = false;
                    continue;
                }
                first = false;
                var prm = new ParamTypeNode();
                if (Cur.Kind == TokenKind.Name && TokIsOp(PeekTok(), ":"))
                {
                    prm.Name = Cur.Text;
                    _p += 2;
                }
                else if (Cur.Kind == TokenKind.Name && TokIsOp(PeekTok(), "?") && TokIsOp(PeekTok(2), ":"))
                {
                    prm.Name = Cur.Text;
                    prm.Optional = true;
                    _p += 3;
                }
                else if (AcceptOp("?")) prm.Optional = true;
                prm.Type = ParseType();
                if (IsOp("..."))
                {
                    _p++;
                    f.VarArg = prm.Type;
                    break;
                }
                f.Params.Add(prm);
            } while (AcceptOp(","));
        }
        ExpectClose(")", "(", open);
        if (!explicitSelf)
            f.Params.Insert(0, new ParamTypeNode { Name = "self", Type = At(new NameTypeNode { Names = ["self"] }, fnTok) });
        if (AcceptCameoReturnArrow()) ParseReturnTypes(f.Returns, out f.ReturnsVarArg);
        r.Fields.Add(At(new RecordField { Name = methodName.Text, Type = f }, methodName));
    }

    // Inside a braced `record`: `[static] fn name[<T>](params...) [-> RetType...] { body }`
    private void ParseCameoRecordMethod(RecordTypeNode r, string recordName, bool isStatic)
    {
        Token fnTok = _toks[_p++]; // fn
        Token methodName = ExpectName();
        bool explicitSelf = false;
        if (!isStatic)
        {
            // Peek past optional `<T, ...>` to see if param 0 is explicitly named `self`.
            int idx = _p;
            if (idx < _toks.Count && TokIsOp(_toks[idx], "<"))
            {
                int depth = 1; idx++;
                while (idx < _toks.Count && depth > 0)
                {
                    if (TokIsOp(_toks[idx], "<")) depth++;
                    else if (TokIsOp(_toks[idx], ">")) depth--;
                    idx++;
                }
            }
            if (idx + 2 < _toks.Count && TokIsOp(_toks[idx], "(")
                && _toks[idx + 1].Kind == TokenKind.Name && _toks[idx + 1].Text == "self"
                && (TokIsOp(_toks[idx + 2], ",") || TokIsOp(_toks[idx + 2], ")") || TokIsOp(_toks[idx + 2], ":")))
            {
                explicitSelf = true;
            }
        }
        string fullName = $"{recordName}{(isStatic ? "." : ":")}{methodName.Text}";
        FunctionBody body = ParseFunctionBody(fnTok, fullName, isMethod: !isStatic && !explicitSelf, cameo: true);
        if (!isStatic && explicitSelf && body.Params.Count > 0 && body.Params[0].Type == null)
            body.Params[0].IsImplicitSelf = true;
        body.IsCameoMethod = !isStatic;

        // Synthesize the field signature on the record type so interfaces and callers see the method.
        var sig = At(new FunctionTypeNode(), fnTok);
        if (body.TypeParams != null) sig.TypeParams = new List<TypeParam>(body.TypeParams);
        for (int i = 0; i < body.Params.Count; i++)
        {
            Param p = body.Params[i];
            TypeNode pt = p.Type ?? (!isStatic && i == 0
                ? At(new NameTypeNode { Names = ["self"] }, fnTok)
                : AnyTypeNode(fnTok));
            sig.Params.Add(new ParamTypeNode { Name = p.Name, Optional = p.Optional, IsGroup = p.IsGroup, Type = pt });
        }
        if (body.IsVarArg) sig.VarArg = body.VarArgType ?? AnyTypeNode(fnTok);
        sig.Returns.AddRange(body.Returns);
        sig.ReturnsVarArg = body.ReturnsVarArg;
        r.Fields.Add(At(new RecordField { Name = methodName.Text, Type = sig }, methodName));

        var fnStat = At(new FunctionStat
        {
            Root = At(new NameExpr { Name = recordName }, methodName),
            Path = [methodName.Text],
            IsMethod = !isStatic,
            Body = body,
        }, fnTok);
        (r.CameoMethodStats ??= []).Add(fnStat);
    }

    // The operators a record can define, by the metamethod that implements each. `!=`, `>` and `>=`
    // follow from their counterparts; `==` stays structural (readonly) or by identity (mut).
    private static string? OperatorMetamethod(string op, bool unary) => unary
        ? op switch { "-" => "__unm", "~" => "__bnot", "#" => "__len", _ => null }
        : op switch
        {
            "+" => "__add", "-" => "__sub", "*" => "__mul", "/" => "__div", "~/" => "__idiv", "%" => "__mod", "**" => "__pow",
            ".." => "__concat", "<" => "__lt", "<=" => "__le",
            "&" => "__band", "|" => "__bor", "^" => "__bxor", "<<" => "__shl", ">>" => "__shr",
            _ => null,
        };

    // Inside a braced `record`: `operator +(other: T) -> R { body }` and `operator -() -> R { body }`
    private void ParseCameoRecordOperator(RecordTypeNode r, string recordName)
    {
        Token start = _toks[_p++]; // operator
        Token op = _toks[_p++];
        if (op.Text is "==" or "!=" or ">" or ">=")
            throw Error(op.Text[0] == '>' ? $"define operator '{op.Text.Replace('>', '<')}' instead: '{op.Text}' follows from it" : $"operator '{op.Text}' cannot be defined: readonly records compare by their fields, mutable ones by identity", op);
        FunctionBody body = ParseFunctionBody(start, $"{recordName} operator {op.Text}", isMethod: true, cameo: true);
        int operands = body.Params.Count - 1;
        string? meta = OperatorMetamethod(op.Text, unary: operands == 0);
        if (meta == null || operands > 1 || body.IsVarArg || body.TypeParams != null)
            throw Error($"operator '{op.Text}' cannot be defined with {operands} operand{(operands == 1 ? "" : "s")} besides 'self'", op);
        if (operands == 1 && body.Params[1].Type == null) throw Error($"operator '{op.Text}' needs a type for its operand", op);
        if (body.Returns.Count != 1 || body.ReturnsVarArg) throw Error($"operator '{op.Text}' needs one declared result: operator {op.Text}(...) -> Type", op);

        var sig = At(new FunctionTypeNode(), start);
        sig.Params.Add(new ParamTypeNode { Name = "self", Type = At(new NameTypeNode { Names = ["self"] }, start) });
        if (operands == 1) sig.Params.Add(new ParamTypeNode { Name = body.Params[1].Name, Type = body.Params[1].Type! });
        sig.Returns.AddRange(body.Returns);
        if (r.Fields.Any(f => f.IsMetamethod && f.Name == meta)) throw Error($"operator '{op.Text}' is already defined in record '{recordName}'", op);
        r.Fields.Add(At(new RecordField { Name = meta, IsMetamethod = true, Type = sig }, op));
        (r.CameoMetaMembers ??= []).Add(At(new CameoMetaMember { Name = meta, Body = TakeSelfType(body, r, recordName) }, start));
    }

    // Inside a braced `record`: `get name -> T { body }`, a field computed from the others each time it is read
    private void ParseCameoRecordGetter(RecordTypeNode r, string recordName)
    {
        Token start = _toks[_p++]; // get
        Token name = ExpectName();
        if (!AcceptCameoReturnArrow()) throw Error($"computed property '{name.Text}' needs a type: get {name.Text} -> Type {{ ... }}", name);
        var body = At(new FunctionBody { Name = $"{recordName}.{name.Text}", HasReturnAnnotation = true }, start);
        body.Params.Add(At(new Param { Name = "self" }, start));
        body.Returns.Add(ParseType());
        Token brace = ExpectOp("{");
        body.Body = ParseBlock(true);
        body.EndLine = Cur.Line;
        ExpectClose("}", "{", brace);
        r.Fields.Add(At(new RecordField { Name = name.Text, Type = body.Returns[0], IsComputed = true }, name));
        (r.CameoMetaMembers ??= []).Add(At(new CameoMetaMember { Name = name.Text, IsGetter = true, Body = TakeSelfType(body, r, recordName) }, start));
    }

    // These functions live in the metatable, not in the record's own table: 'self' (and the record's
    // type parameters) are written out, since nothing about their place says whose they are.
    private static FunctionBody TakeSelfType(FunctionBody body, RecordTypeNode r, string recordName)
    {
        Param self = body.Params[0];
        self.IsImplicitSelf = false;
        var type = new NameTypeNode { Names = [recordName], Line = self.Line, Col = self.Col };
        if (r.TypeParams is { Count: > 0 } tps)
        {
            body.TypeParams = new List<TypeParam>(tps);
            type.TypeArgs = tps.Select(tp => (TypeNode)new NameTypeNode { Names = [tp.Name], Line = self.Line, Col = self.Col }).ToList();
        }
        self.Type = type;
        return body;
    }

    private bool AtCameoMutRecord() => _allowExpressionFunctions
        && IsName("mut") && TokIsName(PeekTok()) && PeekTok().Text == "record" && TokIsName(PeekTok(2));

    private bool AtCameoReadonlyRecord() => _allowExpressionFunctions
        && IsName("readonly") && TokIsName(PeekTok()) && PeekTok().Text == "record" && TokIsName(PeekTok(2));

    private bool AtCameoUnion() => _allowExpressionFunctions
        && IsName("union") && TokIsName(PeekTok()) && HasBracedTypeDecl(1);

    private List<Stat> ParseCameoRecordSequence(bool isGlobal, bool isReadonly = true)
    {
        Token start = _toks[_p++]; // record
        Token name = ExpectName();
        RecordTypeNode def = ParseRecordBody(name, isInterface: false, braced: true);
        def.IsReadonly = isReadonly;
        var decl = At(new TypeDeclStat
        {
            IsGlobal = isGlobal,
            Name = At(new AttribName { Name = name.Text }, name),
            Kind = TypeDeclKind.Record,
            Def = def,
        }, start);

        var methods = def.CameoMethodStats;
        if (!isReadonly && methods is not { Count: > 0 } && def.CameoMetaMembers == null)
            return [decl];

        string mtVar = "_\0mt-" + name.Text + "-" + start.Pos;
        string recId = $"{_file}:{start.Pos}:{name.Text}";
        def.CameoMetatableVar = mtVar;
        def.CameoRecordId = recId;
        if (def.Where == null)
        {
            string escaped = recId.Replace("\\", "\\\\").Replace("\"", "\\\"");
            def.WhereSource = $"__isa(self, \"{escaped}\")";
            def.Where = ParseExpression(def.WhereSource, _file);
        }

        // Add `metamethod __call` so `Rec { field = val }` and `Rec()` type-check and return `Rec`.
        if (!def.Fields.Any(f => f.IsMetamethod && f.Name == "__call"))
        {
            var callSig = At(new FunctionTypeNode(), name);
            if (def.TypeParams is { Count: > 0 } tps)
            {
                callSig.TypeParams = new List<TypeParam>(tps);
                var recInst = At(new NameTypeNode
                {
                    Names = [name.Text],
                    TypeArgs = tps.Select(tp => (TypeNode)At(new NameTypeNode { Names = [tp.Name] }, name)).ToList(),
                }, name);
                callSig.Params.Add(new ParamTypeNode { Name = "_cls", Type = AnyTypeNode(name) });
                callSig.Params.Add(new ParamTypeNode { Name = "init", Optional = true, Type = recInst });
                callSig.Returns.Add(recInst);
            }
            else
            {
                var selfType = At(new NameTypeNode { Names = ["self"] }, name);
                callSig.Params.Add(new ParamTypeNode { Name = "self", Type = selfType });
                callSig.Params.Add(new ParamTypeNode { Name = "init", Optional = true, Type = selfType });
                callSig.Returns.Add(selfType);
            }
            def.Fields.Add(At(new RecordField { Name = "__call", IsMetamethod = true, Type = callSig }, name));
        }

        if (isReadonly && !def.Fields.Any(f => f.IsMetamethod && f.Name == "__eq"))
        {
            var eqSig = At(new FunctionTypeNode(), name);
            TypeNode eqSelf;
            if (def.TypeParams is { Count: > 0 } tps)
            {
                eqSig.TypeParams = new List<TypeParam>(tps);
                eqSelf = At(new NameTypeNode
                {
                    Names = [name.Text],
                    TypeArgs = tps.Select(tp => (TypeNode)At(new NameTypeNode { Names = [tp.Name] }, name)).ToList(),
                }, name);
            }
            else
            {
                eqSelf = At(new NameTypeNode { Names = ["self"] }, name);
            }
            eqSig.Params.Add(new ParamTypeNode { Type = eqSelf });
            eqSig.Params.Add(new ParamTypeNode { Type = eqSelf });
            eqSig.Returns.Add(At(new NameTypeNode { Names = ["boolean"] }, name));
            def.Fields.Add(At(new RecordField { Name = "__eq", IsMetamethod = true, Type = eqSig }, name));
        }

        var mtLocal = At(new LocalStat
        {
            Names = [At(new AttribName { Name = mtVar }, start)],
            Types = [AnyTypeNode(start)],
            Values = [At(new TableExpr(), start)],
        }, start);

        var registerCall = At(new CallStat
        {
            Call = At(new CallExpr
            {
                Callee = At(new NameExpr { Name = "__cameo_record" }, start),
                Args =
                [
                    At(new NameExpr { Name = name.Text }, name),
                    At(new NameExpr { Name = mtVar }, start),
                    At(new StringExpr { Value = recId }, start),
                    At(new StringExpr { Value = name.Text }, name),
                    At(new BoolExpr { Value = isReadonly }, start),
                ],
            }, start),
        }, start);

        var stats = new List<Stat>((methods?.Count ?? 0) + 3) { decl, mtLocal, registerCall };
        if (methods != null) stats.AddRange(methods);
        foreach (CameoMetaMember m in def.CameoMetaMembers ?? [])
        {
            Token at = start;
            // __cameo_member(metatable, name, function, isGetter)
            var call = new CallExpr
            {
                Line = m.Line, Col = m.Col,
                Callee = At(new NameExpr { Name = "__cameo_member" }, at),
                Args =
                [
                    At(new NameExpr { Name = mtVar }, at),
                    At(new StringExpr { Value = m.Name }, at),
                    new FunctionExpr { Body = m.Body, Line = m.Line, Col = m.Col },
                    At(new BoolExpr { Value = m.IsGetter }, at),
                ],
            };
            stats.Add(new CallStat { Call = call, Line = m.Line, Col = m.Col });
        }
        return stats;
    }

    private List<Stat> ParseCameoUnionSequence(bool isGlobal)
    {
        Token start = _toks[_p++]; // union
        Token name = ExpectName();
        var unionCases = new List<UnionCaseDecl>();
        var def = At(new RecordTypeNode
        {
            IsAlgebraicUnion = true,
            IsUserdata = true,
            IsReadonly = true,
            UnionCases = unionCases,
        }, name);
        if (IsOp("<")) def.TypeParams = ParseTypeParams();

        string unionId = $"{_file}:{start.Pos}:{name.Text}";
        def.UnionId = unionId;
        string escaped = unionId.Replace("\\", "\\\\").Replace("\"", "\\\"");
        def.WhereSource = $"__isa_union(self, \"{escaped}\")";
        def.Where = ParseExpression(def.WhereSource, _file);

        Token open = ExpectOp("{");
        var seenCases = new HashSet<string>(StringComparer.Ordinal);
        while (!IsOp("}") && Cur.Kind != TokenKind.Eof)
        {
            if (AcceptOp(",") || AcceptOp(";")) continue;
            Token caseTok = ExpectName();
            if (!seenCases.Add(caseTok.Text))
                throw Error($"duplicate union case '{caseTok.Text}' in union '{name.Text}'", caseTok);
            var ucase = At(new UnionCaseDecl { Name = caseTok.Text }, caseTok);
            if (AcceptOp("("))
            {
                if (!IsOp(")"))
                {
                    do
                    {
                        string? fname = null;
                        if (Cur.Kind == TokenKind.Name && TokIsOp(PeekTok(), ":"))
                        {
                            fname = Cur.Text;
                            _p += 2;
                        }
                        TypeNode ftype = ParseType();
                        ucase.Fields.Add((fname, ftype));
                    } while (AcceptOp(","));
                }
                ExpectClose(")", "(", caseTok);
            }
            unionCases.Add(ucase);
            AcceptOp(",");
            AcceptOp(";");
        }
        ExpectClose("}", "{", open);
        if (unionCases.Count == 0)
            throw Error($"union '{name.Text}' must declare at least one case", start);

        // Synthesize typed fields on the union RecordTypeNode for each case constructor / unit singleton.
        TypeNode MakeUnionReturnType(Token at)
        {
            if (def.TypeParams is { Count: > 0 } tps)
            {
                return At(new NameTypeNode
                {
                    Names = [name.Text],
                    TypeArgs = tps.Select(tp => (TypeNode)At(new NameTypeNode { Names = [tp.Name] }, at)).ToList(),
                }, at);
            }
            return At(new NameTypeNode { Names = [name.Text] }, at);
        }

        var specsTable = At(new TableExpr(), start);
        foreach (UnionCaseDecl uc in unionCases)
        {
            var specEntry = At(new TableExpr(), start);
            specEntry.Items.Add(At(new TableItem { Kind = TableItemKind.Positional, Value = At(new StringExpr { Value = uc.Name }, start) }, start));
            specEntry.Items.Add(At(new TableItem { Kind = TableItemKind.Positional, Value = At(new NumberExpr { IsInteger = true, IntValue = uc.Fields.Count }, start) }, start));
            specsTable.Items.Add(At(new TableItem { Kind = TableItemKind.Positional, Value = specEntry }, start));

            if (uc.Fields.Count == 0)
            {
                def.Fields.Add(At(new RecordField { Name = uc.Name, Type = MakeUnionReturnType(start) }, start));
            }
            else
            {
                var ctorSig = At(new FunctionTypeNode(), start);
                if (def.TypeParams is { Count: > 0 } tps)
                    ctorSig.TypeParams = new List<TypeParam>(tps);
                foreach (var (fname, ftype) in uc.Fields)
                    ctorSig.Params.Add(new ParamTypeNode { Name = fname, Type = ftype });
                ctorSig.Returns.Add(MakeUnionReturnType(start));
                def.Fields.Add(At(new RecordField { Name = uc.Name, Type = ctorSig }, start));
            }
        }

        // Structural equality metamethod on the union type.
        var eqSig = At(new FunctionTypeNode(), name);
        eqSig.Params.Add(new ParamTypeNode { Type = MakeUnionReturnType(start) });
        eqSig.Params.Add(new ParamTypeNode { Type = MakeUnionReturnType(start) });
        eqSig.Returns.Add(At(new NameTypeNode { Names = ["boolean"] }, name));
        def.Fields.Add(At(new RecordField { Name = "__eq", IsMetamethod = true, Type = eqSig }, name));

        var decl = At(new TypeDeclStat
        {
            IsGlobal = isGlobal,
            Name = At(new AttribName { Name = name.Text }, name),
            Kind = TypeDeclKind.Record,
            Def = def,
        }, start);

        var registerCall = At(new CallStat
        {
            Call = At(new CallExpr
            {
                Callee = At(new NameExpr { Name = "__cameo_union" }, start),
                Args =
                [
                    At(new NameExpr { Name = name.Text }, name),
                    At(new StringExpr { Value = unionId }, start),
                    At(new StringExpr { Value = name.Text }, name),
                    specsTable,
                ],
            }, start),
        }, start);

        return [decl, registerCall];
    }

    private Expr ParseCameoIfExpr()
    {
        Token start = ExpectKw("if");
        var ifExpr = At(new CameoIfExpr(), start);
        Expr cond = ParseBraceHeaderExpr();
        Token open = ExpectOp("{");
        ParseCameoValueBlock(open, out Block? b1, out Expr e1);
        ifExpr.Branches.Add(At(new CameoIfBranch { Cond = cond, BlockBody = b1, ExprBody = e1 }, start));

        bool hasElse = false;
        while (IsKw("else"))
        {
            Token elseTok = _toks[_p++];
            if (IsKw("if"))
            {
                Token elifTok = _toks[_p++];
                Expr nextCond = ParseBraceHeaderExpr();
                Token nextOpen = ExpectOp("{");
                ParseCameoValueBlock(nextOpen, out Block? bn, out Expr en);
                ifExpr.Branches.Add(At(new CameoIfBranch { Cond = nextCond, BlockBody = bn, ExprBody = en }, elifTok));
            }
            else
            {
                Token elseOpen = ExpectOp("{");
                ParseCameoValueBlock(elseOpen, out Block? be, out Expr ee);
                ifExpr.Branches.Add(At(new CameoIfBranch { Cond = null, BlockBody = be, ExprBody = ee }, elseTok));
                hasElse = true;
                break;
            }
        }
        if (!hasElse)
            throw Error("expression 'if' requires an 'else' branch", start);
        return ifExpr;
    }

    private void ParseCameoValueBlock(Token open, out Block? blockBody, out Expr exprBody)
    {
        var block = At(new Block(), open);
        Expr? result = null;
        while (!IsOp("}") && Cur.Kind != TokenKind.Eof)
        {
            if (AtCameoLet())
            {
                EnterLevel();
                try { block.Stats.AddRange(ParseCameoLetSequence()); }
                finally { _levels--; }
                continue;
            }
            if (AtCameoVar())
            {
                EnterLevel();
                try { block.Stats.AddRange(ParseCameoVarSequence()); }
                finally { _levels--; }
                continue;
            }
            if (AtCameoDeclaration("using") && (TokIsOp(PeekTok(2), "=") || TokIsOp(PeekTok(2), ":")))
            {
                block.Stats.Add(ParseCameoUsing());
                continue;
            }
            if (AtCameoDefer())
            {
                block.Stats.Add(ParseCameoDefer());
                continue;
            }
            if (IsKw("while") || IsKw("for") || IsKw("do") || IsKw("repeat") || IsKw("local")
                || AtCameoDeclaration("fn") || IsOp(";"))
            {
                Stat? st = ParseStatement();
                if (st != null) block.Stats.Add(st);
                continue;
            }
            int saved = _p;
            Expr expr = ParseExpr();
            AcceptOp(";");
            if (IsOp("}"))
            {
                result = expr;
                break;
            }
            if (IsOp("=") || IsOp(",") || (Cur.Kind == TokenKind.Op && CompoundOp(Cur.Text, out _)))
            {
                _p = saved;
                Stat? st = ParseStatement();
                if (st != null) block.Stats.Add(st);
                continue;
            }
            if (expr is CallExpr or MethodCallExpr)
            {
                block.Stats.Add(At(new CallStat { Call = expr }, open));
                continue;
            }
            throw Error("expected '}' after branch expression");
        }
        ExpectClose("}", "{", open);
        if (result == null)
            throw Error("expression block must end with a value expression", open);
        blockBody = block.Stats.Count > 0 ? block : null;
        exprBody = result;
    }

    private Block ParseBraceBlock()
    {
        Token open = ExpectOp("{");
        Block body = ParseBlock(braced: true);
        ExpectClose("}", "{", open);
        return body;
    }

    private Block ParseControlBody(string keyword, string construct, Token start)
    {
        if (_allowExpressionFunctions)
        {
            if (IsKw(keyword))
                throw Error($"use '{{ ... }}' instead of '{keyword} ... end' in Cameo", Cur);
            return ParseBraceBlock();
        }
        ExpectKw(keyword);
        Block body = ParseBlock();
        ExpectClose("end", construct, start);
        return body;
    }

    private Stat ParseCameoIfRest(Token start, IfStat statement, Expr condition)
    {
        statement.Clauses.Add((condition, ParseBraceBlock()));
        while (IsKw("elseif") || IsKw("else"))
        {
            if (IsKw("elseif"))
                throw Error("use 'else if' instead of 'elseif' in Cameo", Cur);
            _p++; // else
            if (IsKw("if"))
            {
                Token ifTok = Cur;
                _p++; // if
                if (AtCameoLet() || AtCameoVar())
                {
                    Stat nested = ParseCameoScopedIf(ifTok);
                    statement.Else = At(new Block { Stats = [nested] }, ifTok);
                    break;
                }
                Expr next = ParseControlExpr("then");
                if (IsKw("then")) throw Error("use '{ ... }' instead of 'then ... end' in Cameo", Cur);
                statement.Clauses.Add((next, ParseBraceBlock()));
            }
            else
            {
                statement.Else = ParseBraceBlock();
                break;
            }
        }
        return statement;
    }

    // Parses Go-style `if let/var ...; cond { ... }` and Swift-style optional-binding `if let x = expr { ... }`,
    // wrapping the initializer and `if` in a lexical block so bound variables cover condition, then, and else branches.
    private Stat ParseCameoScopedIf(Token ifTok)
    {
        int prevHeader = _headerExpressionDepth;
        _headerExpressionDepth = _expressionDepth + 1;
        List<Stat> initStats;
        try { initStats = AtCameoLet() ? ParseCameoLetSequence(allowTry: true) : ParseCameoVarSequence(allowTry: true); }
        finally { _headerExpressionDepth = prevHeader; }
        Expr cond;
        if (AcceptOp(";"))
        {
            cond = ParseControlExpr("then");
        }
        else if (IsOp("{"))
        {
            // Swift-style optional-binding shorthand: `if let x = maybeExpr { ... }`
            if (initStats[^1] is not LocalStat { Names.Count: 1 } ls)
                throw Error("optional-binding 'if let/var' without '; condition' requires a single binding name", ifTok);
            cond = At(new BinaryExpr
            {
                Left = At(new NameExpr { Name = ls.Names[0].Name }, ifTok),
                Op = BinaryOp.Ne,
                Right = At(new NilExpr(), ifTok),
            }, ifTok);
        }
        else
        {
            throw Error("expected ';' or '{' after 'if let/var' binding", Cur);
        }
        var ifStat = At(new IfStat(), ifTok);
        if (IsKw("then")) throw Error("use '{ ... }' instead of 'then ... end' in Cameo", Cur);
        Stat completed = ParseCameoIfRest(ifTok, ifStat, cond);
        var scopeBlock = At(new Block(), ifTok);
        scopeBlock.Stats.AddRange(initStats);
        scopeBlock.Stats.Add(completed);
        return At(new DoStat { Body = scopeBlock, IsIfInitScope = true }, ifTok);
    }

    private bool AtControlHeaderTop() => _headerExpressionDepth != 0
        && _expressionDepth == _headerExpressionDepth;

    // Mutable parse flags and quote output stay private; signatures and tokens
    // are borrowed read-only until the first declaration or token normalization.
    private Parser CreateSyntaxProbe()
    {
        return new Parser(_toks, this)
        {
            _p = _p,
            _borrowedTokens = true,
            _levels = _levels,
            _classOwner = null,
            _expressionState = new ExpressionState(),
            _quoteVars = _quoteVars == null ? null : new HashSet<string>(_quoteVars),
            _macros = new MacroState
            {
                Sigs = _macros.Sigs,
                BorrowedSignatures = true,
                SignatureVersion = _macros.SignatureVersion,
                SignatureContexts = _macros.SignatureContexts
            }
        };
    }

    private bool HasLegacyRecordDeclaration()
    {
        if (_allowExpressionFunctions) return false;
        var probe = CreateSyntaxProbe();
        try { return probe.TryParseTypeDecl(probe.Cur, false) != null; }
        catch (CameoSyntaxException) { return false; }
    }

    private Expr ParseBraceHeaderExpr()
    {
        int previous = _headerExpressionDepth;
        _headerExpressionDepth = _expressionDepth + 1;
        try { return ParseExpr(); }
        finally { _headerExpressionDepth = previous; }
    }

    private Expr ParseControlExpr(string keyword)
    {
        if (!_allowExpressionFunctions) return ParseExpr();
        return ParseBraceHeaderExpr();
    }

    private List<Expr> ParseControlExprList(string keyword)
    {
        if (!_allowExpressionFunctions) return ParseExprList();
        int previous = _headerExpressionDepth;
        _headerExpressionDepth = _expressionDepth + 1;
        try { return ParseExprList(); }
        finally { _headerExpressionDepth = previous; }
    }

    private List<CompClause> ParseCompClauses()
    {
        var clauses = new List<CompClause>();
        while (IsKw("for"))
        {
            Token forTok = _toks[_p++]; // consume 'for'
            var vars = new List<AttribName>();
            Token n1 = ExpectName();
            vars.Add(At(new AttribName { Name = n1.Text }, n1));
            while (AcceptOp(","))
            {
                Token nk = ExpectName();
                vars.Add(At(new AttribName { Name = nk.Text }, nk));
            }
            ExpectKw("in");
            Expr iterable = ParseExpr();
            Expr? limit = null;
            if (vars.Count == 1)
            {
                if (AcceptOp("..=")) limit = ParseExpr();
                else if (SplitRange(iterable, out Expr low, out Expr high))
                {
                    iterable = low;
                    limit = LastBefore(high, forTok);
                }
            }
            Expr? filter = null;
            if (IsKw("if"))
            {
                _p++;
                filter = ParseExpr();
            }
            clauses.Add(At(new CompClause
            {
                Vars = vars,
                Iterable = iterable,
                Limit = limit,
                Filter = filter,
            }, forTok));
        }
        return clauses;
    }

    private Expr ParseCameoListExpr()
    {
        Token open = ExpectOp("[");
        if (AcceptOp("]"))
            return At(new CameoListExpr(), open);
        // Bare ... still denotes varargs. Spread operands are names, lists or grouped expressions.
        bool Spread() => IsOp("...") && (TokIsName(PeekTok()) || TokIsOp(PeekTok(), "[") ||
            TokIsOp(PeekTok(), "(")) && AcceptOp("...");
        bool spread = Spread();
        Expr first = ParseExpr();
        if (!spread && IsKw("for"))
        {
            List<CompClause> clauses = ParseCompClauses();
            ExpectClose("]", "[", open);
            return At(new CameoListCompExpr
            {
                Body = first,
                Clauses = clauses,
            }, open);
        }
        var list = At(new CameoListExpr(), open);
        if (spread) list.Spreads = [0];
        list.Items.Add(first);
        while (AcceptOp(","))
        {
            if (IsOp("]")) break;
            if (Spread()) (list.Spreads ??= new()).Add(list.Items.Count);
            list.Items.Add(ParseExpr());
        }
        ExpectClose("]", "[", open);
        return list;
    }

    private Expr ParseCameoSetExpr()
    {
        Token hash = ExpectOp("#");
        Token open = ExpectOp("[");
        if (AcceptOp("]"))
            return At(new CameoSetExpr(), hash);
        Expr first = ParseExpr();
        if (IsKw("for"))
        {
            List<CompClause> clauses = ParseCompClauses();
            ExpectClose("]", "[", open);
            return At(new CameoSetCompExpr
            {
                Body = first,
                Clauses = clauses,
            }, hash);
        }
        var set = At(new CameoSetExpr(), hash);
        set.Items.Add(first);
        while (AcceptOp(","))
        {
            if (IsOp("]")) break;
            set.Items.Add(ParseExpr());
        }
        ExpectClose("]", "[", open);
        return set;
    }

    private bool _stopColon;

    private Expr ParseCameoNoColonExpr()
    {
        bool prev = _stopColon;
        _stopColon = true;
        try { return ParseExpr(); }
        finally { _stopColon = prev; }
    }

    private Expr ParseCameoDictExpr()
    {
        Token hash = ExpectOp("#");
        Token open = ExpectOp("{");
        if (AcceptOp("}"))
            return At(new CameoDictExpr(), hash);
        Expr firstKey = ParseCameoNoColonExpr();
        ExpectOp(":");
        Expr firstVal = ParseExpr();
        if (IsKw("for"))
        {
            List<CompClause> clauses = ParseCompClauses();
            ExpectClose("}", "{", open);
            return At(new CameoDictCompExpr
            {
                Key = firstKey,
                Value = firstVal,
                Clauses = clauses,
            }, hash);
        }
        var dict = At(new CameoDictExpr(), hash);
        dict.Entries.Add((firstKey, firstVal));
        while (AcceptOp(","))
        {
            if (IsOp("}")) break;
            Expr k = ParseCameoNoColonExpr();
            ExpectOp(":");
            Expr v = ParseExpr();
            dict.Entries.Add((k, v));
        }
        ExpectClose("}", "{", open);
        return dict;
    }

    private bool _inChunkTopLevel;
    private List<CameoExportItem>? _chunkExports;

    private static void MakeOptionalField(RecordField rf, Token at)
    {
        rf.IsOptional = true;
        var nilNode = At(new NameTypeNode { Names = ["nil"] }, at);
        if (rf.Type is UnionTypeNode u)
        {
            u.Members.Add(nilNode);
        }
        else
        {
            rf.Type = At(new UnionTypeNode { Members = [rf.Type, nilNode] }, at);
        }
    }

    private bool AtCameoExport()
    {
        if (!_allowExpressionFunctions || !IsName("export")) return false;
        Token nx = PeekTok();
        if (nx.Kind != TokenKind.Name) return false;
        return nx.Text is "fn" or "let" or "var" or "record" or "mut" or "readonly" or "union" or "interface" or "enum" or "type";
    }

    private List<Stat> ParseCameoExportSequence()
    {
        Token exportTok = _toks[_p++]; // export
        List<CameoExportItem> exports = _chunkExports ??= new List<CameoExportItem>();
        void RecordExport(string name, bool hasRuntimeValue, Token at)
        {
            if (exports.Any(e => e.Name == name))
                throw Error($"duplicate export '{name}'", at);
            exports.Add(At(new CameoExportItem { Name = name, HasRuntimeValue = hasRuntimeValue }, at));
        }

        if (AtCameoDeclaration("fn"))
        {
            Stat fnStat = ParseCameoFunction();
            if (fnStat is LocalFunctionStat lfs)
                RecordExport(lfs.Name.Name, true, exportTok);
            return [fnStat];
        }
        if (AtCameoLet())
        {
            List<Stat> seq = ParseCameoLetSequence();
            foreach (Stat s in seq)
                if (s is LocalStat ls)
                    foreach (AttribName n in ls.Names)
                        if (!n.Name.StartsWith('\0')) RecordExport(n.Name, true, exportTok);
            return seq;
        }
        if (AtCameoVar())
        {
            List<Stat> seq = ParseCameoVarSequence();
            foreach (Stat s in seq)
                if (s is LocalStat ls)
                    foreach (AttribName n in ls.Names)
                        if (!n.Name.StartsWith('\0')) RecordExport(n.Name, true, exportTok);
            return seq;
        }
        if (AtCameoMutRecord())
        {
            _p++; // mut
            List<Stat> seq = ParseCameoRecordSequence(isGlobal: false, isReadonly: false);
            if (seq[0] is TypeDeclStat tds)
                RecordExport(tds.Name.Name, true, exportTok);
            return seq;
        }
        if (AtCameoReadonlyRecord())
        {
            _p++; // readonly
            List<Stat> seq = ParseCameoRecordSequence(isGlobal: false, isReadonly: true);
            if (seq[0] is TypeDeclStat tds)
                RecordExport(tds.Name.Name, true, exportTok);
            return seq;
        }
        if (AtCameoDeclaration("record"))
        {
            List<Stat> seq = ParseCameoRecordSequence(isGlobal: false, isReadonly: true);
            if (seq[0] is TypeDeclStat tds)
                RecordExport(tds.Name.Name, true, exportTok);
            return seq;
        }
        if (AtCameoUnion())
        {
            List<Stat> seq = ParseCameoUnionSequence(isGlobal: false);
            if (seq[0] is TypeDeclStat tds)
                RecordExport(tds.Name.Name, true, exportTok);
            return seq;
        }
        if (AtCameoDeclaration("interface"))
        {
            Stat iface = ParseCameoInterface(isGlobal: false);
            if (iface is TypeDeclStat tds)
                RecordExport(tds.Name.Name, false, exportTok);
            return [iface];
        }
        if (AtCameoEnum())
        {
            Stat en = ParseCameoEnum();
            if (en is TypeDeclStat tds)
                RecordExport(tds.Name.Name, false, exportTok);
            return [en];
        }
        if (AtCameoTypeAlias())
        {
            Stat alias = ParseCameoTypeAlias(isGlobal: false);
            if (alias is TypeDeclStat tds)
                RecordExport(tds.Name.Name, tds.Kind == TypeDeclKind.Record, exportTok);
            return [alias];
        }
        throw Error("export must be followed by fn, let, var, record, mut record, readonly record, union, interface, enum, or type", exportTok);
    }

    private bool AtCameoImport()
    {
        if (!_allowExpressionFunctions) return false;
        // Contextual so existing variables and calls named use remain legal.
        if (IsName("use")) return TokIsName(PeekTok());
        if (!IsName("import")) return false;
        Token nx = PeekTok();
        if (TokIsOp(nx, "{")) return true;
        return TokIsName(nx) && TokIsName(PeekTok(2)) && PeekTok(2).Text == "from";
    }

    private Stat ParseCameoImport()
    {
        Token start = _toks[_p++]; // import
        var stat = At(new CameoImportStat(), start);
        if (start.Text == "use")
        {
            // Reuse the import AST so checking, caching and execution stay identical.
            Token local = ExpectName();
            stat.Module = local.Text;
            while (AcceptOp("."))
            {
                local = ExpectName();
                stat.Module += "." + local.Text;
            }
            if (!IsOp("{"))
            {
                if (IsName("as")) { _p++; local = ExpectName(); }
                stat.DefaultName = At(new AttribName { Name = local.Text, Attrib = "const", IsCameoLet = true }, local);
                AcceptOp(";");
                return stat;
            }
        }
        if (IsOp("{"))
        {
            Token open = _toks[_p++];
            var items = new List<CameoImportItem>();
            while (!IsOp("}") && Cur.Kind != TokenKind.Eof)
            {
                Token expTok = ExpectName();
                Token localTok = expTok;
                if (IsName("as"))
                {
                    _p++;
                    localTok = ExpectName();
                }
                items.Add(At(new CameoImportItem
                {
                    ExportName = expTok.Text,
                    LocalName = At(new AttribName { Name = localTok.Text, Attrib = "const", IsCameoLet = true }, localTok),
                }, expTok));
                if (!AcceptOp(",") && !AcceptOp(";")) break;
            }
            ExpectClose("}", "{", open);
            if (items.Count == 0) throw Error("import { ... } requires at least one binding", open);
            stat.Named = items;
        }
        else
        {
            Token nameTok = ExpectName();
            stat.DefaultName = At(new AttribName { Name = nameTok.Text, Attrib = "const", IsCameoLet = true }, nameTok);
        }
        if (start.Text == "use") { AcceptOp(";"); return stat; }
        if (!IsName("from")) throw Error("expected 'from' in import statement");
        _p++;
        if (Cur.Kind != TokenKind.String) throw Error("expected module name string after 'from'");
        stat.Module = _toks[_p++].Text;
        AcceptOp(";");
        return stat;
    }

    private bool AtCameoMatch()
    {
        if (!_allowExpressionFunctions || !IsName("match")) return false;
        Token nx = PeekTok();
        if (nx.Kind == TokenKind.Eof) return false;
        if (nx.Kind == TokenKind.Op && nx.Text is "=" or "." or ":" or "[" or "," or ";" or ")" or "}" or "=>" or "|>" or "==" or "!=" or "~=")
            return false;
        var probe = CreateSyntaxProbe();
        probe._p++; // skip 'match'
        try
        {
            probe.ParseBraceHeaderExpr();
            return probe.IsOp("{");
        }
        catch (CameoSyntaxException)
        {
            return false;
        }
    }

    private CameoMatchExpr ParseCameoMatch(bool isStatement)
    {
        Token start = _toks[_p++]; // match
        Expr scrutinee = ParseBraceHeaderExpr();
        Token open = ExpectOp("{");
        var match = At(new CameoMatchExpr { Scrutinee = scrutinee, IsStatement = isStatement }, start);
        while (!IsOp("}") && Cur.Kind != TokenKind.Eof)
        {
            if (AcceptOp(",") || AcceptOp(";")) continue;
            Token armTok = Cur;
            var arm = At(new MatchArm(), armTok);
            arm.Patterns.Add(ParseMatchPattern());
            while (AcceptOp("|"))
                arm.Patterns.Add(ParseMatchPattern());
            if (IsKw("if"))
            {
                _p++;
                arm.Guard = ParseBraceHeaderExpr();
            }
            ExpectOp("=");
            ExpectOp(">");
            if (IsOp("{"))
            {
                if (isStatement)
                {
                    arm.BlockBody = ParseBraceBlock();
                }
                else if (AtTableArm())
                {
                    arm.ExprBody = ParseExpr();
                }
                else
                {
                    ParseCameoMatchArmBlock(Cur, arm);
                }
            }
            else
            {
                Expr expr = ParseExpr();
                if (isStatement)
                {
                    if (expr is CallExpr or MethodCallExpr)
                        arm.BlockBody = At(new Block { Stats = [At(new CallStat { Call = expr }, armTok)] }, armTok);
                    else
                        arm.ExprBody = expr;
                }
                else
                {
                    arm.ExprBody = expr;
                }
            }
            match.Arms.Add(arm);
            AcceptOp(",");
            AcceptOp(";");
        }
        ExpectClose("}", "{", open);
        if (match.Arms.Count == 0) throw Error("match requires at least one arm", start);
        return match;
    }

    private Expr ParseMatchNumericLiteral()
    {
        Token t = Cur;
        if (t.Kind == TokenKind.Number)
        {
            _p++;
            return MakeNumber(t);
        }
        if (IsOp("-") && PeekTok().Kind == TokenKind.Number)
        {
            _p++;
            Token num = _toks[_p++];
            return At(new UnaryExpr { Op = UnaryOp.Neg, Operand = MakeNumber(num) }, t);
        }
        throw Error($"expected numeric literal in range pattern, got '{t}'", t);
    }

    private List<(string Field, Expr? ExpectedLit, AttribName? Binding)> ParseMatchRecordFields(Token open)
    {
        var fields = new List<(string Field, Expr? ExpectedLit, AttribName? Binding)>();
        while (!IsOp("}") && Cur.Kind != TokenKind.Eof)
        {
            Token fieldTok = ExpectName();
            if (AcceptOp("=") || AcceptOp(":"))
            {
                Token vt = Cur;
                if (vt.Kind == TokenKind.String)
                {
                    _p++;
                    fields.Add((fieldTok.Text, At(new StringExpr { Value = vt.Text }, vt), null));
                }
                else if (vt.Kind == TokenKind.Number || (IsOp("-") && PeekTok().Kind == TokenKind.Number))
                {
                    fields.Add((fieldTok.Text, ParseMatchNumericLiteral(), null));
                }
                else if (vt.Kind == TokenKind.Keyword && vt.Text is "true" or "false" or "nil")
                {
                    _p++;
                    Expr lit = vt.Text == "nil" ? At(new NilExpr(), vt) : At(new BoolExpr { Value = vt.Text == "true" }, vt);
                    fields.Add((fieldTok.Text, lit, null));
                }
                else if (vt.Kind == TokenKind.Name)
                {
                    _p++;
                    AttribName? binding = vt.Text == "_" ? null : At(new AttribName { Name = vt.Text, Attrib = "const", IsCameoLet = true }, vt);
                    fields.Add((fieldTok.Text, null, binding));
                }
                else
                {
                    throw Error($"expected literal or binding name for field '{fieldTok.Text}' in record pattern", vt);
                }
            }
            else
            {
                var binding = At(new AttribName { Name = fieldTok.Text, Attrib = "const", IsCameoLet = true }, fieldTok);
                fields.Add((fieldTok.Text, null, binding));
            }
            if (!AcceptOp(",") && !AcceptOp(";")) break;
        }
        ExpectClose("}", "{", open);
        return fields;
    }

    private void ParseMatchCaseArgs(Token open, out List<AttribName?> bindings, out List<Expr?> literals)
    {
        bindings = new List<AttribName?>();
        literals = new List<Expr?>();
        if (!IsOp(")"))
        {
            do
            {
                Token vt = Cur;
                if (vt.Kind == TokenKind.String)
                {
                    _p++;
                    bindings.Add(null);
                    literals.Add(At(new StringExpr { Value = vt.Text }, vt));
                }
                else if (vt.Kind == TokenKind.Number || (IsOp("-") && PeekTok().Kind == TokenKind.Number))
                {
                    bindings.Add(null);
                    literals.Add(ParseMatchNumericLiteral());
                }
                else if (vt.Kind == TokenKind.Keyword && vt.Text is "true" or "false" or "nil")
                {
                    _p++;
                    Expr lit = vt.Text == "nil" ? At(new NilExpr(), vt) : At(new BoolExpr { Value = vt.Text == "true" }, vt);
                    bindings.Add(null);
                    literals.Add(lit);
                }
                else
                {
                    Token b = ExpectName();
                    bindings.Add(b.Text == "_"
                        ? null
                        : At(new AttribName { Name = b.Text, Attrib = "const", IsCameoLet = true }, b));
                    literals.Add(null);
                }
            } while (AcceptOp(","));
        }
        ExpectClose(")", "(", open);
    }

    private MatchPattern ParseMatchPattern()
    {
        Token t = Cur;
        if (t.Kind == TokenKind.Name && t.Text == "_")
        {
            _p++;
            return At(new MatchPattern { IsWildcard = true }, t);
        }
        if (t.Kind == TokenKind.Name && t.Text == "is")
        {
            _p++;
            TypeNode typeNode = ParseType();
            AttribName? binding = null;
            if (AcceptOp("("))
            {
                Token b = ExpectName();
                binding = At(new AttribName { Name = b.Text, Attrib = "const", IsCameoLet = true }, b);
                ExpectOp(")");
            }
            return At(new MatchPattern { TypeTest = typeNode, Binding = binding }, t);
        }
        if (t.Kind == TokenKind.String)
        {
            _p++;
            return At(new MatchPattern { Literal = At(new StringExpr { Value = t.Text }, t) }, t);
        }
        if (t.Kind == TokenKind.Number || (IsOp("-") && PeekTok().Kind == TokenKind.Number))
        {
            Expr lit = ParseMatchNumericLiteral();
            if (IsOp("..=") || IsOp(".."))
            {
                bool inclusive = Cur.Text == "..=";
                _p++;
                Expr endLit = ParseMatchNumericLiteral();
                return At(new MatchPattern { RangeStart = lit, RangeEnd = endLit, RangeInclusive = inclusive }, t);
            }
            return At(new MatchPattern { Literal = lit }, t);
        }
        if (t.Kind == TokenKind.Keyword && t.Text is "true" or "false" or "nil")
        {
            _p++;
            Expr lit = t.Text == "nil"
                ? At(new NilExpr(), t)
                : At(new BoolExpr { Value = t.Text == "true" }, t);
            return At(new MatchPattern { Literal = lit }, t);
        }
        if (IsOp("{"))
        {
            Token open = _toks[_p++];
            return At(new MatchPattern { RecordFields = ParseMatchRecordFields(open) }, t);
        }
        if (t.Kind == TokenKind.Name)
        {
            _p++;
            // Qualified union case: `Union.Case` or `Union.Case(a, 0)`
            if (AcceptOp("."))
            {
                Token caseTok = ExpectName();
                List<AttribName?>? bindings = null;
                List<Expr?>? literals = null;
                if (IsOp("("))
                {
                    Token open = _toks[_p++];
                    ParseMatchCaseArgs(open, out bindings, out literals);
                }
                return At(new MatchPattern { CaseUnionName = t.Text, CaseName = caseTok.Text, CaseBindings = bindings, CaseLiterals = literals }, t);
            }
            // Record destructuring pattern: `RecordName { field = lit, field2 }`
            if (IsOp("{"))
            {
                Token open = _toks[_p++];
                return At(new MatchPattern { RecordTypeName = t.Text, RecordFields = ParseMatchRecordFields(open) }, t);
            }
            // Unqualified case with bindings/literals: `Ok(v)`, `Err("eof")`, `Lit(0)`
            if (IsOp("("))
            {
                Token open = _toks[_p++];
                ParseMatchCaseArgs(open, out var bindings, out var literals);
                return At(new MatchPattern { CaseName = t.Text, CaseBindings = bindings, CaseLiterals = literals }, t);
            }
            // Bare lowercase identifier is a catch-all variable binding (`other => ...`);
            // Uppercase identifier is an unqualified unit union case (`Point`, `None`).
            if (t.Text.Length > 0 && char.IsLower(t.Text[0]))
            {
                var binding = At(new AttribName { Name = t.Text, Attrib = "const", IsCameoLet = true }, t);
                return At(new MatchPattern { IsWildcard = true, Binding = binding }, t);
            }
            return At(new MatchPattern { CaseName = t.Text }, t);
        }
        throw Error($"expected match pattern (literal, range, '_', 'is Type', union/Result case, or record pattern), got '{t}'", t);
    }

    // `=> { a = 1 }` in a match that gives a value is a table: as a block it would give none.
    private bool AtTableArm()
    {
        Token first = PeekTok();
        bool field = first.Kind is TokenKind.Name or TokenKind.Keyword && TokIsOp(PeekTok(2), "=");
        if (!field && !TokIsOp(first, "[")) return false;
        var probe = CreateSyntaxProbe();
        try { probe.ParseTable(); return true; }
        catch (CameoSyntaxException) { return false; }
    }

    private void ParseCameoMatchArmBlock(Token open, MatchArm arm)
    {
        ExpectOp("{");
        var block = At(new Block(), open);
        while (!IsOp("}") && Cur.Kind != TokenKind.Eof)
        {
            if (IsKw("return"))
            {
                block.Stats.Add(ParseReturn());
                break;
            }
            if (AtCameoLet())
            {
                EnterLevel();
                try { block.Stats.AddRange(ParseCameoLetSequence()); }
                finally { _levels--; }
                continue;
            }
            if (AtCameoVar())
            {
                EnterLevel();
                try { block.Stats.AddRange(ParseCameoVarSequence()); }
                finally { _levels--; }
                continue;
            }
            if (AtCameoDeclaration("using") && (TokIsOp(PeekTok(2), "=") || TokIsOp(PeekTok(2), ":")))
            {
                block.Stats.Add(ParseCameoUsing());
                continue;
            }
            if (AtCameoDefer())
            {
                block.Stats.Add(ParseCameoDefer());
                continue;
            }
            if (AtCameoMutRecord())
            {
                EnterLevel();
                try { _p++; block.Stats.AddRange(ParseCameoRecordSequence(isGlobal: false, isReadonly: false)); }
                finally { _levels--; }
                continue;
            }
            if (AtCameoReadonlyRecord())
            {
                EnterLevel();
                try { _p++; block.Stats.AddRange(ParseCameoRecordSequence(isGlobal: false, isReadonly: true)); }
                finally { _levels--; }
                continue;
            }
            if (AtCameoDeclaration("record"))
            {
                EnterLevel();
                try { block.Stats.AddRange(ParseCameoRecordSequence(isGlobal: false, isReadonly: true)); }
                finally { _levels--; }
                continue;
            }
            if (AtCameoDeclaration("interface"))
            {
                EnterLevel();
                try { block.Stats.Add(ParseCameoInterface(isGlobal: false)); }
                finally { _levels--; }
                continue;
            }
            if (IsKw("if"))
            {
                int savedIf = _p;
                try
                {
                    Expr ifExpr = ParseCameoIfExpr();
                    AcceptOp(";");
                    if (IsOp("}"))
                    {
                        arm.ExprBody = ifExpr;
                        break;
                    }
                }
                catch (CameoSyntaxException) { }
                _p = savedIf;
                Stat? st = ParseStatement();
                if (st != null) block.Stats.Add(st);
                continue;
            }
            if (IsKw("while") || IsKw("for") || IsKw("do") || IsKw("repeat") || IsKw("local")
                || AtCameoDeclaration("fn")
                || AtCameoEnum()
                || IsOp(";"))
            {
                Stat? st = ParseStatement();
                if (st != null) block.Stats.Add(st);
                continue;
            }
            int saved = _p;
            Expr expr = ParseExpr();
            AcceptOp(";");
            if (IsOp("}"))
            {
                arm.ExprBody = expr;
                break;
            }
            if (IsOp("=") || IsOp(",") || (Cur.Kind == TokenKind.Op && CompoundOp(Cur.Text, out _)))
            {
                _p = saved;
                Stat? st = ParseStatement();
                if (st != null) block.Stats.Add(st);
                continue;
            }
            if (expr is CallExpr or MethodCallExpr)
            {
                block.Stats.Add(At(new CallStat { Call = expr }, open));
                continue;
            }
            throw Error("expected '}' after match arm expression");
        }
        ExpectClose("}", "{", open);
        if (block.Stats.Count > 0) arm.BlockBody = block;
    }

    // ------------------------------------------------------------------ Structured AST Annotations

    private static readonly System.Text.RegularExpressions.Regex CommentAnnotationRegex =
        new(@"@(?<name>[A-Za-z_][A-Za-z0-9_]*)\[(?<body>[^\]]*)\]", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex CommentAttrRegex =
        new(@"\b(?<key>[A-Za-z_][A-Za-z0-9_]*)\s*=\s*(?:""(?<qval>[^""]*)""|'(?<sval>[^']*)'|(?<uval>[^\s\],]+))",
            System.Text.RegularExpressions.RegexOptions.Compiled);

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private Expr ParseToleranceExpr(Expr left, Token ot)
    {
        _p++;
        Expr tolArg;
        bool isPercent = false;
        if (Cur.Kind == TokenKind.Number && TokIsOp(PeekTok(), "%"))
        {
            tolArg = MakeNumber(_toks[_p++]);
            _p++;
            isPercent = true;
        }
        else
        {
            tolArg = ParseSubExpr(13);
            if (IsOp("%"))
            {
                _p++;
                isPercent = true;
            }
        }
        var callee = At(new IndexExpr
        {
            Object = At(new NameExpr { Name = "SharpUnits" }, ot),
            Key = At(new StringExpr { Value = "tolerance" }, ot),
            IsDot = true,
        }, ot);
        var call = At(new CallExpr { Callee = callee }, ot);
        call.Args.Add(left);
        call.Args.Add(tolArg);
        call.Args.Add(At(new BoolExpr { Value = isPercent }, ot));
        return call;
    }

    private void FinalizeAnnotations(Chunk chunk)
    {
        CollectStatementAttributes(chunk.Body);

        foreach (SourceComment c in _comments)
        {
            string decodedText = Vm.LuaText.Decode(c.Text);
            foreach (System.Text.RegularExpressions.Match m in CommentAnnotationRegex.Matches(decodedText))
            {
                string name = m.Groups["name"].Value;
                string body = m.Groups["body"].Value.Trim();
                var args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                ParseAttributesFromBody(body, args);
                _chunkAnnotations.Add(new SourceAnnotation(name, body, args, c.Line, c.Col, FromComment: true));
            }
        }
        if (_chunkAnnotations.Count > 0)
        {
            _chunkAnnotations.Sort((a, b) => a.Line != b.Line ? a.Line.CompareTo(b.Line) : a.Col.CompareTo(b.Col));
            chunk.Annotations = new List<SourceAnnotation>(_chunkAnnotations);
        }
    }

    private void CollectStatementAttributes(Block? block)
    {
        if (block == null) return;
        foreach (Stat st in block.Stats)
        {
            if (st.Attributes is { Count: > 0 } attrs)
            {
                st.Annotations ??= new List<SourceAnnotation>(attrs.Count);
                foreach (AttributeNode attr in attrs)
                {
                    var args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    var rawSb = new System.Text.StringBuilder();
                    int posIdx = 0;
                    for (int i = 0; i < attr.Args.Count; i++)
                    {
                        AttributeArg arg = attr.Args[i];
                        if (i > 0) rawSb.Append(", ");
                        if (arg.Name != null) rawSb.Append(arg.Name).Append(" = ");
                        string valText = ExtractAttributeExprText(arg.Value);
                        rawSb.Append(valText);
                        if (arg.Name != null) args[arg.Name] = valText;
                        else args[posIdx++.ToString(System.Globalization.CultureInfo.InvariantCulture)] = valText;
                    }
                    var ann = new SourceAnnotation(attr.Name, rawSb.ToString().Trim(), args, attr.Line, attr.Col, FromComment: false);
                    st.Annotations.Add(ann);
                    _chunkAnnotations.Add(ann);
                }
            }

            switch (st)
            {
                case DoStat d: CollectStatementAttributes(d.Body); break;
                case WhileStat w: CollectStatementAttributes(w.Body); break;
                case RepeatStat r: CollectStatementAttributes(r.Body); break;
                case ForNumStat fn: CollectStatementAttributes(fn.Body); break;
                case ForInStat fi: CollectStatementAttributes(fi.Body); break;
                case IfStat ifs:
                    foreach (var (_, body) in ifs.Clauses) CollectStatementAttributes(body);
                    CollectStatementAttributes(ifs.Else);
                    break;
                case FunctionStat fs: CollectStatementAttributes(fs.Body.Body); break;
                case LocalFunctionStat lfs: CollectStatementAttributes(lfs.Body.Body); break;
                case GlobalFunctionStat gfs: CollectStatementAttributes(gfs.Body.Body); break;
            }
        }
    }

    private static string ExtractAttributeExprText(Expr expr) => expr switch
    {
        StringExpr s => Vm.LuaText.Decode(s.Value),
        NumberExpr n => n.IsInteger ? n.IntValue.ToString(System.Globalization.CultureInfo.InvariantCulture) : n.FloatValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
        BoolExpr b => b.Value ? "true" : "false",
        NameExpr name => Vm.LuaText.Decode(name.Name),
        UnaryExpr { Op: UnaryOp.Neg, Operand: NumberExpr neg } =>
            neg.IsInteger ? (-neg.IntValue).ToString(System.Globalization.CultureInfo.InvariantCulture) : (-neg.FloatValue).ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => "",
    };

    private static void ParseAttributesFromBody(string body, Dictionary<string, string> args)
    {
        foreach (System.Text.RegularExpressions.Match m in CommentAttrRegex.Matches(body))
        {
            string key = m.Groups["key"].Value;
            string val = m.Groups["qval"].Success ? m.Groups["qval"].Value
                : m.Groups["sval"].Success ? m.Groups["sval"].Value
                : m.Groups["uval"].Value;
            args[key] = val;
        }
    }
}
