using Cameo.Runtime.Vm;
using Cameo.Runtime.Syntax;

namespace Cameo.Runtime.Types;

public sealed partial class TypeChecker
{
    // ------------------------------------------------------------------ expression lists

    private static bool IsMultiExpr(Expr e) => e is CallExpr || e is MethodCallExpr || e is VarargExpr || e is CastExpr { IsTuple: true };

    private Multi CheckExprList(List<Expr> values, Func<int, TType?> expectedAt)
    {
        var m = new Multi();
        for (int i = 0; i < values.Count; i++)
        {
            if (i == values.Count - 1 && IsMultiExpr(values[i]))
            {
                Multi r = CheckMulti(values[i], expectedAt(i));
                m.Types.AddRange(r.Types);
                m.VarTail = r.VarTail;
            }
            else m.Types.Add(CheckExpr(values[i], expectedAt(i)));
        }
        return m;
    }

    private Multi CheckMulti(Expr e, TType? expected)
    {
        switch (e)
        {
            case CallExpr c:
                {
                    Multi m = CheckCall(c, c.Callee, c.Args, expected);
                    e.TypeInfo = m.First;
                    return m;
                }
            case MethodCallExpr mc:
                {
                    Multi m = CheckMethodCall(mc, expected);
                    e.TypeInfo = m.First;
                    return m;
                }
            case VarargExpr:
                {
                    FuncCtx ctx = _funcs.Peek();
                    if (!ctx.HasVarArg)
                    {
                        Err(e, "cannot use '...' outside a vararg function");
                        return new Multi(PrimType.Unknown) { VarTail = true };
                    }
                    e.TypeInfo = ctx.VarArg;
                    return new Multi(ctx.VarArg ?? PrimType.Any) { VarTail = true };
                }
            case CastExpr { IsTuple: true } ce:
                {
                    CheckMulti(ce.Inner, null);
                    var m = new Multi();
                    foreach (TypeNode t in ce.Types) m.Types.Add(ResolveType(t, _scope));
                    e.TypeInfo = m.First;
                    return m;
                }
            default:
                return new Multi(CheckExpr(e, expected));
        }
    }

    // ------------------------------------------------------------------ expressions

    private TType CheckExpr(Expr e, TType? expected = null)
    {
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack(); // deep nesting becomes an error, not a crash
        TType t = CheckExprInner(e, expected);
        e.TypeInfo = t;
        return t;
    }

    private TType CheckExprInner(Expr e, TType? expected)
    {
        switch (e)
        {
            case NilExpr: return PrimType.Nil;
            case BoolExpr: return PrimType.Boolean;
            case NumberExpr n: return n.IsInteger ? PrimType.Integer : PrimType.Number;
            case StringExpr s: return new StringLitType(s.Value);
            case VarargExpr: return CheckMulti(e, expected).First;
            case NameExpr n:
                {
                    VarInfo? v = Look(_scope, n.Name);
                    MarkUsed(_scope, n.Name);
                    if (v == null)
                    {
                        Err(n, $"unknown variable: {n.Name}");
                        return PrimType.Unknown;
                    }
                    if (v.Type == null)
                    {
                        if (v.IsForward) return PrimType.Unknown;
                        Err(n, v.TypeDef is RecordType { IsInterface: true } or InstType { Def.IsInterface: true }
                            ? "interfaces are abstract; consider using a concrete record"
                            : $"cannot use a type definition as a concrete value: {n.Name}");
                        return PrimType.Unknown;
                    }
                    return v.Type;
                }
            case IndexExpr ix:
                {
                    if (ix.IsDot && ix.Object is NameExpr enumObj && ix.Key is StringExpr memberKey
                        && Look(_scope, enumObj.Name) is { TypeDef: EnumType { IsIntEnum: true } intEnum })
                    {
                        MarkUsed(_scope, enumObj.Name);
                        if (intEnum.IntValues != null && intEnum.IntValues.TryGetValue(memberKey.Value, out long eval))
                        {
                            ix.ConstIntEnumValue = eval;
                            return intEnum;
                        }
                        Err(ix, $"unknown member '{memberKey.Value}' on integer enum '{intEnum.Name}'");
                        return intEnum;
                    }
                    TType ot = CheckExpr(ix.Object);
                    if (ix.IsOptional)
                    {
                        if (IsNil(ot)) return PrimType.Nil;
                        TType nonNil = StripNil(ot);
                        return IndexType(ix, nonNil, ix.Key, ix.Object, false);
                    }
                    return IndexType(ix, ot, ix.Key, ix.Object, false);
                }
            case CallExpr or MethodCallExpr:
                {
                    Multi m = CheckMulti(e, expected);
                    return m.Types.Count > 0 ? m.Types[0] : PrimType.Nil;
                }
            case FunctionExpr f:
                return CheckFunction(f.Body, ExpectedFunc(expected), null, null);
            case TableExpr t:
                return CheckTable(t, expected);
            case CameoListExpr list:
                return CheckCameoList(list, expected);
            case CameoListCompExpr comp:
                return CheckCameoListComp(comp, expected);
            case CameoSetExpr set:
                return CheckCameoSet(set, expected);
            case CameoSetCompExpr scomp:
                return CheckCameoSetComp(scomp, expected);
            case CameoDictExpr dict:
                return CheckCameoDict(dict, expected);
            case CameoDictCompExpr dcomp:
                return CheckCameoDictComp(dcomp, expected);
            case CameoSliceExpr slice:
                return CheckCameoSlice(slice, expected);
            case CameoIfExpr ifExpr:
                return CheckCameoIf(ifExpr, expected);
            case CameoWithExpr withExpr:
                return CheckCameoWith(withExpr, expected);
            case CameoMatchExpr match:
                return CheckCameoMatch(match, expected);
            case ParenExpr p:
                return CheckExpr(p.Inner, expected);
            case CastExpr c:
                {
                    if (c.IsTuple) return CheckMulti(e, expected).First;
                    TType target = ResolveType(c.Types[0], _scope);
                    if (IsMultiExpr(c.Inner))
                        CheckMulti(c.Inner, c.Inner is CallExpr { Callee: NameExpr { Name: "ok" or "err" } } ? target : null);
                    else
                        CheckExpr(c.Inner, _cameoMode && c.Inner is TableExpr && AsRecord(target, out var cr, out _) && cr.CameoRecordId != null ? target : null);
                    return target;
                }
            case IsExpr ie:
                {
                    CheckExpr(ie.Inner);
                    TType target = ResolveType(ie.Type, _scope);
                    _isTypes[ie] = target;
                    ie.Test = BuildTest(target, ie, 0);
                    return PrimType.Boolean;
                }
            case UnaryExpr u: return CheckUnary(u);
            case CameoRangeCheckExpr rc:
                {
                    TType vt = Widen(CheckExpr(rc.Value));
                    TType lt = Widen(CheckExpr(rc.Low));
                    TType ht = Widen(CheckExpr(rc.High));
                    if (!IsNumeric(vt) && !Loose(vt) && vt is not NewType && vt is not EnumType { IsIntEnum: true })
                        Err(rc.Value, $"range check value must be numeric, got {Disp(vt)}");
                    if (!IsNumeric(lt) && !Loose(lt) && lt is not NewType && lt is not EnumType { IsIntEnum: true })
                        Err(rc.Low, $"range start must be numeric, got {Disp(lt)}");
                    if (!IsNumeric(ht) && !Loose(ht) && ht is not NewType && ht is not EnumType { IsIntEnum: true })
                        Err(rc.High, $"range end must be numeric, got {Disp(ht)}");
                    return PrimType.Boolean;
                }
            case BinaryExpr b: return CheckBinary(b, expected);
        }
        return PrimType.Unknown;
    }

    private TType? ExpectedCollectionElement(TType? expected, RecordType? def)
    {
        if (expected == null || def == null) return null;
        if (expected is InstType ei && ReferenceEquals(ei.Def, def) && ei.Args.Count == 1)
            return ei.Args[0];
        if (expected is UnionType u)
        {
            TType? found = null;
            foreach (TType m in u.Members)
            {
                if (m is InstType mi && ReferenceEquals(mi.Def, def) && mi.Args.Count == 1)
                {
                    if (found != null) return null;
                    found = mi.Args[0];
                }
            }
            return found;
        }
        return null;
    }

    private (TType? Key, TType? Val) ExpectedDictTypes(TType? expected)
    {
        if (expected == null || _dictDefinition == null) return (null, null);
        if (expected is InstType ei && ReferenceEquals(ei.Def, _dictDefinition) && ei.Args.Count == 2)
            return (ei.Args[0], ei.Args[1]);
        if (expected is UnionType u)
        {
            InstType? found = null;
            foreach (TType m in u.Members)
            {
                if (m is InstType mi && ReferenceEquals(mi.Def, _dictDefinition) && mi.Args.Count == 2)
                {
                    if (found != null) return (null, null);
                    found = mi;
                }
            }
            if (found != null) return (found.Args[0], found.Args[1]);
        }
        return (null, null);
    }

    private TType? ExpectedListElement(TType? expected) => ExpectedCollectionElement(expected, _listDefinition);

    private TType MergeInferredElement(TType? inferred, TType t)
    {
        if (inferred == null || IsNil(inferred) || IsUnknown(inferred)) return t;
        if (IsNil(t) || IsUnknown(t)) return inferred;
        if (Same(inferred, t)) return inferred;
        if (IsNumeric(inferred) && IsNumeric(t)) return PrimType.Number;
        if (Assignable(t, inferred)) return inferred;
        if (Assignable(inferred, t)) return t;
        return PrimType.Any;
    }

    /// <summary>Checks a value that becomes an element or a branch result. Against a known type a string
    /// literal keeps its value, so that it can be a member of an enum; only inference widens it.</summary>
    private TType CheckElement(Expr e, TType? expected)
    {
        TType t = CheckExpr(e, expected);
        return expected != null ? t : Widen(t);
    }

    private TType CheckCameoList(CameoListExpr list, TType? expected)
    {
        TType? elemExpected = ExpectedListElement(expected);
        if (list.Items.Count == 0)
            return _listDefinition != null
                ? new InstType(_listDefinition, [elemExpected ?? PrimType.Unknown])
                : PrimType.Unknown;
        TType? inferred = null;
        for (int i = 0; i < list.Items.Count; i++)
        {
            Expr item = list.Items[i];
            bool spread = list.Spreads?.Contains(i) == true;
            TType t = CheckElement(item, spread ? expected : elemExpected);
            if (spread)
            {
                var element = ExpectedListElement(t);
                if (element == null) Err(item, $"list spread requires a List, got {Disp(t)}");
                t = element ?? PrimType.Unknown;
            }
            if (elemExpected != null)
            {
                AssignCheck(item, t, elemExpected, "in list literal");
                continue;
            }
            inferred = MergeInferredElement(inferred, t);
        }
        TType elem = elemExpected ?? inferred ?? PrimType.Unknown;
        return _listDefinition != null ? new InstType(_listDefinition, [elem]) : PrimType.Unknown;
    }

    private Scope CheckCompClauses(List<CompClause> clauses, string kind)
    {
        Scope cur = _scope;
        Scope saved = _scope;
        try
        {
            foreach (CompClause cl in clauses)
            {
                _scope = cur;
                if (cl.Limit != null)
                {
                    TType vt = CheckRangeEnds(cl.Iterable, cl.Limit);
                    cur = new Scope(cur);
                    var rv = new VarInfo { Name = cl.Vars[0].Name, Type = vt };
                    Track(cur, rv, cl.Vars[0], "variable");
                    cur.Declare(rv);
                    _scope = cur;
                    if (cl.Filter != null) CheckExpr(cl.Filter);
                    continue;
                }
                TType iterType = CheckExpr(cl.Iterable);
                List<TType> varTypes;
                if (TryGetCameoIterableTypes(iterType, cl.Vars.Count, out var elemTypes))
                {
                    cl.IterCount = cl.Vars.Count == 1 ? 1 : 2;
                    varTypes = elemTypes;
                }
                else if (iterType is FuncType fn)
                {
                    cl.IterCount = cl.Vars.Count == 1 ? 1 : 2;
                    varTypes = fn.IsBare ? [] : fn.Returns;
                }
                else if (iterType is PolyType poly)
                {
                    cl.IterCount = cl.Vars.Count == 1 ? 1 : 2;
                    varTypes = poly.Overloads[0].Returns;
                }
                else if (IsUnknown(iterType) || IsAny(iterType) || iterType is TypeVar or UnionType)
                {
                    cl.IterCount = cl.Vars.Count == 1 ? 1 : 2;
                    varTypes = [];
                }
                else
                {
                    cl.IterCount = cl.Vars.Count == 1 ? 1 : 2;
                    Err(cl.Iterable, $"cannot iterate in {kind} comprehension: expected a collection or iterator function, got {Disp(iterType)}");
                    varTypes = [];
                }

                var nextScope = new Scope(cur);
                for (int i = 0; i < cl.Vars.Count; i++)
                {
                    TType vt = i < varTypes.Count ? varTypes[i] : PrimType.Unknown;
                    var iv = new VarInfo { Name = cl.Vars[i].Name, Type = InferVarType(vt) };
                    Track(nextScope, iv, cl.Vars[i], "variable");
                    nextScope.Declare(iv);
                }
                cur = nextScope;
                _scope = cur;
                if (cl.Filter != null) CheckExpr(cl.Filter);
            }
            return cur;
        }
        finally
        {
            _scope = saved;
        }
    }

    private TType CheckCameoListComp(CameoListCompExpr comp, TType? expected)
    {
        Scope bodyScope = CheckCompClauses(comp.Clauses, "list");
        Scope saved = _scope;
        _scope = bodyScope;
        TType bodyType;
        TType? elemExpected = ExpectedListElement(expected);
        try
        {
            bodyType = CheckElement(comp.Body, elemExpected);
            if (elemExpected != null)
                AssignCheck(comp.Body, bodyType, elemExpected, "in list comprehension");
        }
        finally
        {
            _scope = saved;
        }
        TType elem = elemExpected ?? bodyType;
        return _listDefinition != null ? new InstType(_listDefinition, [elem]) : PrimType.Unknown;
    }

    private TType CheckCameoSet(CameoSetExpr set, TType? expected)
    {
        TType? elemExpected = ExpectedCollectionElement(expected, _setDefinition);
        if (set.Items.Count == 0)
            return _setDefinition != null
                ? new InstType(_setDefinition, [elemExpected ?? PrimType.Unknown])
                : PrimType.Unknown;
        TType? inferred = null;
        foreach (Expr item in set.Items)
        {
            TType t = CheckElement(item, elemExpected);
            if (elemExpected != null)
            {
                AssignCheck(item, t, elemExpected, "in set literal");
                continue;
            }
            inferred = MergeInferredElement(inferred, t);
        }
        TType elem = elemExpected ?? inferred ?? PrimType.Unknown;
        return _setDefinition != null ? new InstType(_setDefinition, [elem]) : PrimType.Unknown;
    }

    private TType CheckCameoSetComp(CameoSetCompExpr comp, TType? expected)
    {
        Scope bodyScope = CheckCompClauses(comp.Clauses, "set");
        Scope saved = _scope;
        _scope = bodyScope;
        TType bodyType;
        TType? elemExpected = ExpectedCollectionElement(expected, _setDefinition);
        try
        {
            bodyType = CheckElement(comp.Body, elemExpected);
            if (elemExpected != null)
                AssignCheck(comp.Body, bodyType, elemExpected, "in set comprehension");
        }
        finally
        {
            _scope = saved;
        }
        TType elem = elemExpected ?? bodyType;
        return _setDefinition != null ? new InstType(_setDefinition, [elem]) : PrimType.Unknown;
    }

    private TType CheckCameoDict(CameoDictExpr dict, TType? expected)
    {
        var (keyExp, valExp) = ExpectedDictTypes(expected);
        if (dict.Entries.Count == 0)
            return _dictDefinition != null
                ? new InstType(_dictDefinition, [keyExp ?? PrimType.Unknown, valExp ?? PrimType.Unknown])
                : PrimType.Unknown;
        TType? keyInf = null, valInf = null;
        foreach (var (k, v) in dict.Entries)
        {
            TType kt = CheckElement(k, keyExp);
            TType vt = CheckElement(v, valExp);
            if (keyExp != null) AssignCheck(k, kt, keyExp, "in dict literal key");
            else keyInf = MergeInferredElement(keyInf, kt);
            if (valExp != null) AssignCheck(v, vt, valExp, "in dict literal value");
            else valInf = MergeInferredElement(valInf, vt);
        }
        TType finalK = keyExp ?? keyInf ?? PrimType.Unknown;
        TType finalV = valExp ?? valInf ?? PrimType.Unknown;
        return _dictDefinition != null ? new InstType(_dictDefinition, [finalK, finalV]) : PrimType.Unknown;
    }

    private TType CheckCameoDictComp(CameoDictCompExpr comp, TType? expected)
    {
        Scope bodyScope = CheckCompClauses(comp.Clauses, "dict");
        Scope saved = _scope;
        _scope = bodyScope;
        var (keyExp, valExp) = ExpectedDictTypes(expected);
        TType kt, vt;
        try
        {
            kt = CheckElement(comp.Key, keyExp);
            vt = CheckElement(comp.Value, valExp);
            if (keyExp != null) AssignCheck(comp.Key, kt, keyExp, "in dict comprehension key");
            if (valExp != null) AssignCheck(comp.Value, vt, valExp, "in dict comprehension value");
        }
        finally
        {
            _scope = saved;
        }
        TType finalK = keyExp ?? kt;
        TType finalV = valExp ?? vt;
        return _dictDefinition != null ? new InstType(_dictDefinition, [finalK, finalV]) : PrimType.Unknown;
    }

    private TType CheckCameoSlice(CameoSliceExpr slice, TType? expected)
    {
        TType objT = Widen(CheckExpr(slice.Object));
        if (slice.Start != null)
        {
            TType st = CheckExpr(slice.Start, PrimType.Integer);
            AssignCheck(slice.Start, st, PrimType.Integer, "in slice start index");
        }
        if (slice.End != null)
        {
            TType et = CheckExpr(slice.End, PrimType.Integer);
            AssignCheck(slice.End, et, PrimType.Integer, "in slice end index");
        }
        if (IsPrim(objT, Prim.String)) return PrimType.String;
        if (objT is InstType li && ReferenceEquals(li.Def, _listDefinition) && li.Args.Count == 1) return objT;
        if (objT is RecordType rt && rt.Name == "FloatArray") return objT;
        if (objT is ArrayType) return objT;
        if (IsUnknown(objT) || IsAny(objT) || objT is TypeVar or UnionType) return objT;
        Err(slice, $"cannot slice value of type {Disp(objT)}");
        return PrimType.Unknown;
    }

    private TType UnifyBranchType(TType? current, TType next)
    {
        if (current == null || IsNil(current) || IsUnknown(current)) return next;
        if (IsNil(next) || IsUnknown(next)) return current;
        if (Same(current, next)) return current;
        if (IsNumeric(current) && IsNumeric(next)) return PrimType.Number;
        if (Assignable(next, current)) return current;
        if (Assignable(current, next)) return next;
        return new UnionType([current, next]);
    }

    private TType CheckCameoIf(CameoIfExpr ifExpr, TType? expected)
    {
        TType? concreteExpected = expected != null && !IsUnknown(expected) && !IsAny(expected) && expected is not TypeVar ? expected : null;
        TType? resultType = null;
        Scope curScope = _scope;
        Scope saved = _scope;
        try
        {
            foreach (CameoIfBranch br in ifExpr.Branches)
            {
                _scope = curScope;
                Scope branchScope = curScope;
                if (br.Cond != null)
                {
                    CheckExpr(br.Cond);
                    Facts? facts = FactsOf(br.Cond);
                    branchScope = ApplyFacts(facts?.True);
                    curScope = ApplyFacts(facts?.False);
                }
                _scope = new Scope(branchScope);
                if (br.BlockBody != null) CheckBlockIn(br.BlockBody, _scope);
                TType brT = CheckElement(br.ExprBody, concreteExpected);
                if (concreteExpected != null)
                    AssignCheck(br.ExprBody, brT, concreteExpected, "in if expression");
                else
                    resultType = UnifyBranchType(resultType, brT);
            }
        }
        finally
        {
            _scope = saved;
        }
        return concreteExpected ?? resultType ?? PrimType.Nil;
    }

    private TType CheckCameoWith(CameoWithExpr we, TType? expected)
    {
        TType srcT = Widen(CheckExpr(we.Source, expected));
        if (!AsRecord(srcT, out var rec, out var subst) || rec.IsAlgebraicUnion)
        {
            foreach (var (_, val) in we.Updates) CheckExpr(val);
            if (!IsUnknown(srcT) && !IsAny(srcT) && srcT is not TypeVar)
                Err(we, $"'with' copy-update requires a record value, got {Disp(srcT)}");
            return srcT;
        }
        foreach (var (field, val) in we.Updates)
        {
            TType? ftype = LookupField(srcT, field, false);
            if (ftype == null)
            {
                CheckExpr(val);
                Err(val, $"record '{rec.Name}' has no field '{field}'{Spelling.Hint(field, LiteralFieldNames(srcT))}");
                continue;
            }
            if (rec.Computed?.Contains(field) == true)
            {
                CheckExpr(val);
                Err(val, $"'{field}' is a computed property of record '{rec.Name}' and cannot be given a value");
                continue;
            }
            if (rec.CameoMethodNames != null && rec.CameoMethodNames.Contains(field))
            {
                CheckExpr(val);
                Err(val, $"cannot override method '{field}' in 'with' copy-update");
                continue;
            }
            TType vt = CheckExpr(val, ftype);
            AssignCheck(val, vt, ftype, $"in 'with' update for field '{field}'");
        }
        return srcT;
    }

    private TType CheckCameoMatch(CameoMatchExpr match, TType? expected)
    {
        TType scrutType = CheckExpr(match.Scrutinee);
        TType wideScrut = Widen(scrutType);
        EnumType? enumScrut = wideScrut as EnumType;
        bool isBoolScrut = IsPrim(wideScrut, Prim.Boolean);
        bool isResultScrut = _resultDefinition != null && wideScrut is InstType rInst && ReferenceEquals(rInst.Def, _resultDefinition) && rInst.Args.Count == 2;
        InstType? resultScrutInst = isResultScrut ? (InstType)wideScrut : null;

        RecordType? unionScrut = null;
        Dictionary<TypeVar, TType>? unionSubst = null;
        if (AsRecord(wideScrut, out var uRec, out var uMap) && uRec.IsAlgebraicUnion)
        {
            unionScrut = uRec;
            unionSubst = uMap;
        }

        bool hasWildcard = false;
        var coveredStrings = new HashSet<string>(StringComparer.Ordinal);
        var coveredUnionTags = new HashSet<int>();
        bool coveredOk = false, coveredErr = false;
        bool coveredTrue = false, coveredFalse = false;
        TType? resultType = null;

        foreach (MatchArm arm in match.Arms)
        {
            bool unconditional = arm.Guard == null;
            var armScope = new Scope(_scope);
            TType? singleNarrow = null;
            foreach (MatchPattern p in arm.Patterns)
            {
                if (p.IsWildcard)
                {
                    if (unconditional) hasWildcard = true;
                    if (p.Binding != null)
                    {
                        var bv = new VarInfo { Name = p.Binding.Name, Type = wideScrut, Attrib = "const" };
                        Track(armScope, bv, p.Binding, "variable");
                        armScope.Declare(bv);
                    }
                }
                else if (p.TypeTest != null)
                {
                    TType target = ResolveType(p.TypeTest, _scope);
                    p.CompiledTest = BuildTest(target, p, 0);
                    if (arm.Patterns.Count == 1) singleNarrow = target;
                    if (p.Binding != null)
                    {
                        var bv = new VarInfo { Name = p.Binding.Name, Type = target, Attrib = "const" };
                        Track(armScope, bv, p.Binding, "variable");
                        armScope.Declare(bv);
                    }
                }
                else if (p.RangeStart != null && p.RangeEnd != null)
                {
                    CheckExpr(p.RangeStart);
                    CheckExpr(p.RangeEnd);
                }
                else if (p.CaseName != null)
                {
                    bool hasLiteralSub = p.CaseLiterals != null && p.CaseLiterals.Any(l => l != null);
                    // Result<T, E> Ok(v) / Err(e) pattern
                    if (p.CaseUnionName == null && p.CaseName is "Ok" or "Err" && isResultScrut)
                    {
                        bool isOk = p.CaseName == "Ok";
                        p.IsResultOk = isOk;
                        p.IsResultErr = !isOk;
                        if (unconditional && !hasLiteralSub)
                        {
                            if (isOk) coveredOk = true; else coveredErr = true;
                        }
                        TType payloadT = resultScrutInst!.Args[isOk ? 0 : 1];
                        int bcount = p.CaseBindings?.Count ?? 0;
                        if (bcount > 1)
                            Err(p, $"'{p.CaseName}' pattern accepts at most 1 binding, got {bcount}");
                        if (bcount == 1 && p.CaseBindings![0] is { } rb)
                        {
                            var bv = new VarInfo { Name = rb.Name, Type = payloadT, Attrib = "const" };
                            Track(armScope, bv, rb, "variable");
                            armScope.Declare(bv);
                        }
                        if (p.CaseLiterals is { Count: >= 1 } && p.CaseLiterals[0] is { } rlit)
                            AssignCheck(rlit, CheckExpr(rlit, payloadT), payloadT, $"in '{p.CaseName}' pattern");
                    }
                    else if (enumScrut is { IsIntEnum: true } || (p.CaseUnionName != null && Look(_scope, p.CaseUnionName)?.TypeDef is EnumType { IsIntEnum: true }))
                    {
                        EnumType? targetIntEnum = enumScrut is { IsIntEnum: true } ? enumScrut : null;
                        if (p.CaseUnionName != null)
                        {
                            if (Look(_scope, p.CaseUnionName)?.TypeDef is EnumType { IsIntEnum: true } qEnum)
                            {
                                MarkUsed(_scope, p.CaseUnionName);
                                targetIntEnum = qEnum;
                                if (enumScrut != null && !ReferenceEquals(qEnum, enumScrut))
                                    Err(p, $"pattern enum '{qEnum.Name}' does not match scrutinee type '{enumScrut.Name}'");
                            }
                            else
                            {
                                Err(p, $"'{p.CaseUnionName}' is not an integer enum type");
                                continue;
                            }
                        }
                        if (targetIntEnum?.IntValues != null && targetIntEnum.IntValues.TryGetValue(p.CaseName, out long eval))
                        {
                            if (unconditional) coveredStrings.Add(p.CaseName);
                            p.Literal = new NumberExpr { IsInteger = true, IntValue = eval, Line = p.Line, Col = p.Col };
                            p.CaseName = null;
                            p.CaseUnionName = null;
                        }
                        else
                        {
                            Err(p, $"unknown member '{p.CaseName}' on integer enum '{targetIntEnum?.Name}'");
                        }
                    }
                    else
                    {
                        // Algebraic discriminated union case pattern
                        RecordType? targetUnion = unionScrut;
                        Dictionary<TypeVar, TType>? targetSubst = unionSubst;
                        if (p.CaseUnionName != null)
                        {
                            VarInfo? uv = Look(_scope, p.CaseUnionName);
                            if (uv?.TypeDef is RecordType ur && ur.IsAlgebraicUnion)
                            {
                                EnsureFilled(ur);
                                targetUnion = ur;
                                targetSubst = ReferenceEquals(ur, unionScrut) ? unionSubst : null;
                            }
                            else
                            {
                                Err(p, $"'{p.CaseUnionName}' is not a union type");
                                continue;
                            }
                        }
                        if (targetUnion == null || targetUnion.UnionCases == null)
                        {
                            Err(p, $"cannot match union case '{p.CaseName}' against scrutinee of type {Disp(wideScrut)}");
                            continue;
                        }
                        UnionCaseInfo? ucase = targetUnion.UnionCases.FirstOrDefault(c => c.Name == p.CaseName);
                        if (ucase == null)
                        {
                            Err(p, $"union '{targetUnion.Name}' has no case '{p.CaseName}'{Spelling.Hint(p.CaseName, targetUnion.UnionCases.Select(c => c.Name))}");
                            continue;
                        }
                        p.ResolvedUnionId = targetUnion.UnionId;
                        p.ResolvedCaseTag = ucase.Tag;
                        if (unconditional && !hasLiteralSub && ReferenceEquals(targetUnion, unionScrut))
                            coveredUnionTags.Add(ucase.Tag);

                        int expectedArity = ucase.FieldTypes.Count;
                        int givenArity = p.CaseBindings?.Count ?? 0;
                        if (givenArity != expectedArity)
                            Err(p, $"case '{targetUnion.Name}.{ucase.Name}' expects {expectedArity} field binding(s), got {givenArity}");
                        if (p.CaseBindings != null)
                        {
                            for (int bi = 0; bi < Math.Min(givenArity, expectedArity); bi++)
                            {
                                TType ft = targetSubst != null ? Subst(ucase.FieldTypes[bi], targetSubst) : ucase.FieldTypes[bi];
                                if (p.CaseLiterals != null && bi < p.CaseLiterals.Count && p.CaseLiterals[bi] is { } clit)
                                    AssignCheck(clit, CheckExpr(clit, ft), ft, $"in '{targetUnion.Name}.{ucase.Name}' pattern");
                                AttribName? bn = p.CaseBindings[bi];
                                if (bn == null) continue;
                                var bv = new VarInfo { Name = bn.Name, Type = ft, Attrib = "const" };
                                Track(armScope, bv, bn, "variable");
                                armScope.Declare(bv);
                            }
                        }
                    }
                }
                else if (p.RecordFields != null)
                {
                    TType recTarget = wideScrut;
                    if (p.RecordTypeName != null)
                    {
                        VarInfo? rv = Look(_scope, p.RecordTypeName);
                        if (rv?.TypeDef is RecordType rt)
                        {
                            EnsureFilled(rt);
                            recTarget = ReferenceEquals(rt, (wideScrut is InstType wi ? wi.Def : wideScrut as RecordType)) ? wideScrut : rt;
                            p.ResolvedRecordTest = BuildTest(recTarget, p, 0);
                            if (arm.Patterns.Count == 1) singleNarrow = recTarget;
                        }
                        else
                        {
                            Err(p, $"unknown record type '{p.RecordTypeName}' in match pattern");
                            continue;
                        }
                    }
                    foreach (var (fname, expLit, binding) in p.RecordFields)
                    {
                        TType? ft = LookupField(recTarget, fname, false);
                        if (ft == null && AsRecord(recTarget, out var rr, out _))
                            Err(p, $"record '{rr.Name}' has no field '{fname}'{Spelling.Hint(fname, AllFieldNames(recTarget))}");
                        if (expLit != null) CheckExpr(expLit);
                        if (binding != null)
                        {
                            var bv = new VarInfo { Name = binding.Name, Type = ft ?? PrimType.Unknown, Attrib = "const" };
                            Track(armScope, bv, binding, "variable");
                            armScope.Declare(bv);
                        }
                    }
                }
                else if (p.Literal != null)
                {
                    CheckExpr(p.Literal);
                    if (p.Literal is StringExpr se)
                    {
                        if (unconditional) coveredStrings.Add(se.Value);
                        if (enumScrut != null && !enumScrut.Values.Contains(se.Value))
                            Err(p, $"'{se.Value}' is not a member of enum '{enumScrut.Name}'");
                    }
                    else if (p.Literal is BoolExpr be && unconditional)
                    {
                        if (be.Value) coveredTrue = true; else coveredFalse = true;
                    }
                }
            }
            if (singleNarrow != null && match.Scrutinee is NameExpr sn)
            {
                VarInfo? orig = Look(_scope, sn.Name);
                if (orig != null)
                    armScope.Declare(new VarInfo { Name = sn.Name, Type = singleNarrow, Attrib = orig.Attrib, Declared = orig.Declared ?? orig.Type });
            }

            Scope saved = _scope;
            _scope = armScope;
            try
            {
                if (arm.Guard != null) CheckExpr(arm.Guard);
                if (arm.BlockBody != null) CheckBlockIn(arm.BlockBody, armScope);
                if (arm.ExprBody != null)
                {
                    TType? targetExp = !match.IsStatement && expected != null && !IsUnknown(expected) && !IsAny(expected) && expected is not TypeVar ? expected : null;
                    TType armT = CheckElement(arm.ExprBody, targetExp);
                    if (!match.IsStatement)
                    {
                        if (targetExp != null)
                            AssignCheck(arm.ExprBody, armT, targetExp, "in match arm");
                        else
                            resultType = UnifyBranchType(resultType, armT);
                    }
                }
            }
            finally
            {
                _scope = saved;
            }
        }

        if (!hasWildcard)
        {
            if (enumScrut != null)
            {
                var missing = enumScrut.Values.Where(v => !coveredStrings.Contains(v)).ToList();
                if (missing.Count > 0)
                    Err(match, $"non-exhaustive match on enum '{enumScrut.Name}': missing {string.Join(", ", missing.Select(v => $"'{v}'"))}");
            }
            else if (unionScrut?.UnionCases != null)
            {
                var missing = unionScrut.UnionCases.Where(c => !coveredUnionTags.Contains(c.Tag)).Select(c => c.Name).ToList();
                if (missing.Count > 0)
                    Err(match, $"non-exhaustive match on union '{unionScrut.Name}': missing {string.Join(", ", missing)}");
            }
            else if (isResultScrut && (!coveredOk || !coveredErr))
            {
                var missing = new List<string>();
                if (!coveredOk) missing.Add("Ok");
                if (!coveredErr) missing.Add("Err");
                Err(match, $"non-exhaustive match on Result: missing {string.Join(", ", missing)}");
            }
            else if (isBoolScrut && (!coveredTrue || !coveredFalse))
            {
                var missing = new List<string>();
                if (!coveredTrue) missing.Add("true");
                if (!coveredFalse) missing.Add("false");
                Err(match, $"non-exhaustive match on boolean: missing {string.Join(", ", missing)}");
            }
        }
        if (match.IsStatement) return PrimType.Nil;
        TType? concreteExpected = expected != null && !IsUnknown(expected) && !IsAny(expected) && expected is not TypeVar ? expected : null;
        return concreteExpected ?? resultType ?? PrimType.Nil;
    }

    private static FuncType? ExpectedFunc(TType? expected)
    {
        if (expected is FuncType f) return f;
        if (expected is UnionType u)
        {
            var fs = u.Members.OfType<FuncType>().ToList();
            if (fs.Count == 1) return fs[0];
        }
        return null;
    }

    // ------------------------------------------------------------------ `is` tests

    private TypeTest? BuildTest(TType t, Node at, int depth)
    {
        if (depth > 10) return null;
        switch (t)
        {
            case PrimType p:
                return p.Kind switch
                {
                    Prim.Nil => new KindTest(TypeKindTest.Nil),
                    Prim.Boolean => new KindTest(TypeKindTest.Boolean),
                    Prim.Integer => new KindTest(TypeKindTest.Integer),
                    Prim.Number => new KindTest(TypeKindTest.Number),
                    Prim.String => new KindTest(TypeKindTest.String),
                    Prim.Thread => new KindTest(TypeKindTest.Thread),
                    _ => null,
                };
            case StringLitType or EnumType or UnionType { IsStringLiterals: true }:
                return new KindTest(TypeKindTest.String);
            case FuncType or PolyType:
                return new KindTest(TypeKindTest.Function);
            case ArrayType or TupleType or MapType or EmptyTableType:
                return new KindTest(TypeKindTest.Table);
            case UnionType u:
                {
                    var any = new AnyOfTest();
                    foreach (TType m in u.Members)
                    {
                        TypeTest? mt = BuildTest(m, at, depth + 1);
                        if (mt == null) return null;
                        any.Options.Add(mt);
                    }
                    return any;
                }
            case RecordType or InstType or QuantityType:
                {
                    if (LookupField(t, "__is", true) is FuncType { Macro: not null } isMacro)
                    {
                        // explicit `metamethod __is ... = macroexp(self: T): boolean return ... end`
                        try
                        {
                            FunctionBody fb = Parser.ParseMacroBody(isMacro.Macro!.Source, isMacro.MacroFile ?? _file);
                            if (fb.Params.Count >= 1 && fb.Body.Stats.Count == 1 && fb.Body.Stats[0] is ReturnStat { Values.Count: 1 } ret)
                            {
                                var scope = new Scope(_scope);
                                scope.Declare(new VarInfo { Name = fb.Params[0].Name, Type = t });
                                Scope saved = _scope;
                                _scope = scope;
                                try { Silently(() => CheckExpr(ret.Values[0])); }
                                finally { _scope = saved; }
                                return new WhereTest { Condition = ret.Values[0], SelfName = fb.Params[0].Name };
                            }
                        }
                        catch (CameoSyntaxException)
                        {
                        }
                        return null;
                    }
                    string? where = WhereSourceOf(t, out RecordType? owner);
                    if (where != null && owner != null)
                    {
                        try
                        {
                            bool whereCameo = _isCameo
                                && !owner.File.EndsWith(".d.tl", StringComparison.Ordinal)
                                && !owner.File.EndsWith(".tl", StringComparison.Ordinal);
                            Expr cond = Parser.ParseExpression(where, owner.File, cameo: whereCameo);
                            // type-check the fresh copy with `self` bound to the tested type (annotates nested `is`)
                            var scope = new Scope((Scope?)owner.BodyScope ?? _scope);
                            scope.Declare(new VarInfo { Name = "self", Type = t });
                            Scope saved = _scope;
                            string sFile = _file;
                            _scope = scope;
                            _file = owner.File;
                            try { Silently(() => CheckExpr(cond)); }
                            finally { _scope = saved; _file = sFile; }
                            return new WhereTest { Condition = cond };
                        }
                        catch (CameoSyntaxException)
                        {
                            return null;
                        }
                    }
                    return new KindTest(IsUserdataType(t) ? TypeKindTest.Userdata : TypeKindTest.Table);
                }
        }
        return null;
    }

    // ------------------------------------------------------------------ indexing

    // tl's wording for an index that cannot work on the object's type
    private string IndexKeyMsg(string lit, Expr? objExpr, TType ot) =>
        objExpr is NameExpr v
            ? $"cannot index key '{lit}' in variable '{v.Name}' of type {Disp(ot)}"
            : $"cannot index key '{lit}' in type {Disp(ot)}";

    private bool IsLooseUnionVar(Expr? e) => e is NameExpr n && Look(_scope, n.Name) is { LooseUnion: true };

    /// <summary>The name an unknown key most likely stands for (Teal's own messages stay as tl words them).</summary>
    private string KeyHint(string key, IEnumerable<string> known) => _isCameo ? Spelling.Hint(key, known) : "";

    private string InvalidKeyMsg(string lit, Expr? objExpr, TType ot)
    {
        bool iface = AsRecord(ot, out var r, out _) && r.IsInterface;
        string at = objExpr is NameExpr on
            ? iface ? $"in '{on.Name}' of interface type {Disp(ot)}" : $"in record '{on.Name}' of type {Disp(ot)}"
            : iface ? $"in interface type {Disp(ot)}" : $"in record of type {Disp(ot)}";
        return $"invalid key '{lit}' {at}{KeyHint(lit, AllFieldNames(ot).Concat(r?.Nested.Keys ?? Enumerable.Empty<string>()))}";
    }

    private TType IndexType(Node at, TType ot, Expr key, Expr? objExpr, bool write)
    {
        string? lit = key is StringExpr se ? se.Value : null;
        if (lit != null) key.TypeInfo = new StringLitType(lit);
        switch (ot)
        {
            case PrimType p:
                switch (p.Kind)
                {
                    case Prim.Unknown:
                        if (lit == null) CheckExpr(key);
                        return PrimType.Unknown;
                    case Prim.Any:
                        if (lit == null) CheckExpr(key);
                        return PrimType.Any;
                    case Prim.String:
                        return IndexString(at, key, lit);
                    default:
                        if (lit == null) CheckExpr(key);
                        Err(at, lit != null ? IndexKeyMsg(lit, objExpr, ot) : $"cannot index a value of type {Disp(ot)}");
                        return PrimType.Unknown;
                }
            case StringLitType or EnumType or UnionType { IsStringLiterals: true }:
                return IndexString(at, key, lit);
            case RecordType or InstType or QuantityType or BitVecType:
                {
                    AsRecord(ot, out var rec, out _);
                    if (lit != null)
                    {
                        TType? f = LookupField(ot, lit);
                        if (f != null)
                        {
                            if (rec.Visibility != null || rec.Interfaces.Count > 0) CheckVisible(at, ot, lit);
                            if (lit == "new" && rec.Unimplemented is { Count: > 0 } missing && objExpr is NameExpr or IndexExpr)
                                Err(at, $"class {rec.Name} is abstract and cannot be created: it does not define {string.Join(", ", missing.Order().Select(m => "'" + m + "'"))}");
                            if (write && DeclaringRecord(ot, lit) is { ReadOnly: { } ro } && ro.Contains(lit))
                                Err(at, $"property '{lit}' is read-only (it has a getter and no setter)");
                            if (ot is QuantityType qRange && ReferenceEquals(qRange.Def, _quantityRangeDefinition)
                                && _quantityDefinition != null && lit is "nominal" or "min" or "max" or "span")
                            {
                                return new QuantityType(_quantityDefinition, qRange.Dimension);
                            }
                            return Generalize(ot, f);
                        }
                        TType? nt = NestedType(ot, lit);
                        if (nt != null)
                        {
                            if (nt is RecordType { IsInterface: false } || nt is InstType) return nt;
                            Err(at, $"cannot use a type definition as a concrete value: {lit}");
                            return PrimType.Unknown;
                        }
                        if (rec.IsForward() || rec.Filling) return PrimType.Unknown;
                        if (MetaIndex(ot) is { } mi) return mi;
                        Err(key, InvalidKeyMsg(lit, objExpr, ot));
                        return PrimType.Unknown;
                    }
                    if (key is NumberExpr { IsInteger: true } tki && TupleElemsOf(ot) is { } tes)
                    {
                        if (tki.IntValue >= 1 && tki.IntValue <= tes.Count) return tes[(int)tki.IntValue - 1];
                        Err(key, $"index {tki.IntValue} out of range for tuple record {Disp(ot)}");
                        return PrimType.Unknown;
                    }
                    TType kt = CheckExpr(key);
                    TType? el = ArrayElemOf(ot);
                    if (el != null && (IsNumeric(Widen(kt)) || IsUnknown(kt))) return el;
                    if (IsStringLike(kt))
                    {
                        if (kt is StringLitType ksl && LookupField(ot, ksl.Value) is { } litField) return Generalize(ot, litField);
                        if (MetaIndex(ot) is { } mis) return mis;
                        if (kt is EnumType en)
                        {
                            // every enum value has to name a field, and all those fields need the same type
                            var sel = en.Order.Select(v => LookupField(ot, v)).ToList();
                            int missing = sel.FindIndex(x => x == null);
                            if (missing >= 0)
                            {
                                Err(key, $"enum value '{en.Order[missing]}' is not a field in {Disp(ot)}");
                                return PrimType.Unknown;
                            }
                            if (sel.Count > 0 && sel.All(x => Same(x!, sel[0]!))) return sel[0]!;
                            if (sel.Count > 0)
                            {
                                int diff = sel.FindIndex(x => !Same(x!, sel[0]!));
                                Err(key, $"cannot index, not all enum values map to record fields of the same type (types of fields '{en.Order[0]}' and '{en.Order[diff]}' do not match)");
                            }
                            return PrimType.Unknown;
                        }
                        if (rec.IsForward() || rec.Filling || rec.IsAnonymous) return PrimType.Unknown;
                        Err(key, $"cannot index object of type {Disp(ot)} with a string, consider using an enum");
                        return PrimType.Unknown;
                    }
                    if (IsUnknown(kt) || IsAny(kt) || kt is TypeVar) return PrimType.Unknown;
                    if (MetaIndex(ot) is { } mi2) return mi2;
                    Err(key, $"cannot index object of type {Disp(ot)} with {Disp(kt)}");
                    return PrimType.Unknown;
                }
            case ArrayType a:
                {
                    if (lit != null)
                    {
                        Err(key, IndexKeyMsg(lit, objExpr, ot));
                        return PrimType.Unknown;
                    }
                    TType kt = CheckExpr(key, PrimType.Integer);
                    if (!IsNumeric(Widen(kt)) && !IsUnknown(kt) && !(kt is TypeVar))
                        Err(key, $"wrong index type: got {Disp(kt)}, expected integer");
                    if (_silent == 0 && at is IndexExpr { IsArrayDestructure: true } aix)
                        aix.CameoTupleOffset = 1;
                    return a.Elem;
                }
            case TupleType t:
                {
                    if (_cameoMode)
                    {
                        if (key is NumberExpr { IsInteger: true } ne)
                        {
                            if (ne.IntValue >= 0 && ne.IntValue < t.Elems.Count)
                            {
                                if (_silent == 0 && at is IndexExpr tix) tix.CameoTupleOffset = 1;
                                return t.Elems[(int)ne.IntValue];
                            }
                            if (!write) Err(key, $"unexpected index {ne.IntValue} in tuple {Disp(ot)}");
                            return PrimType.Unknown;
                        }
                        TType kt = CheckExpr(key);
                        if (!IsNumeric(Widen(kt)) && !IsUnknown(kt))
                            Err(key, $"wrong index type: got {Disp(kt)}, expected integer");
                        if (_silent == 0 && at is IndexExpr tix2) tix2.CameoTupleOffset = 1;
                        return MakeUnion(t.Elems);
                    }
                    if (key is NumberExpr { IsInteger: true } ne1)
                    {
                        if (ne1.IntValue >= 1 && ne1.IntValue <= t.Elems.Count) return t.Elems[(int)ne1.IntValue - 1];
                        if (!write) Err(key, $"unexpected index {ne1.IntValue} in tuple {Disp(ot)}");
                        return PrimType.Unknown;
                    }
                    TType kt1 = CheckExpr(key);
                    if (!IsNumeric(Widen(kt1)) && !IsUnknown(kt1))
                        Err(key, $"wrong index type: got {Disp(kt1)}, expected integer");
                    return MakeUnion(t.Elems);
                }
            case MapType m:
                {
                    TType kt = lit != null ? new StringLitType(lit) : CheckExpr(key, m.Key);
                    if (!Assignable(kt, m.Key))
                        Err(key, $"wrong index type: got {Disp(kt)}, expected {Disp(m.Key)}");
                    return m.Value;
                }
            case EmptyTableType:
                if (lit == null) CheckExpr(key);
                return PrimType.Unknown;
            case UnionType u:
                {
                    if (lit == null) CheckExpr(key);
                    TType? common = null;
                    bool ok = true;
                    foreach (TType mbr in u.Members)
                    {
                        TType? r = null;
                        int errs = Silently(() => r = IndexType(at, mbr, key, objExpr, write));
                        if (errs > 0 || r == null) { ok = false; break; }
                        if (common == null) common = r;
                        else if (!Same(common, r)) { ok = false; break; }
                    }
                    if (ok && common != null) return common;
                    // a union cannot be indexed until it has been narrowed with `is`
                    if (lit != null && !IsLooseUnionVar(objExpr)) Err(at, IndexKeyMsg(lit, objExpr, ot));
                    return PrimType.Unknown;
                }
            case TypeVar tv:
                if (tv.Constraint != null) return IndexType(at, tv.Constraint, key, objExpr, write);
                if (lit == null) CheckExpr(key);
                return PrimType.Unknown;
            default:
                if (lit == null) CheckExpr(key);
                Err(at, lit != null ? IndexKeyMsg(lit, objExpr, ot) : $"cannot index a value of type {Disp(ot)}");
                return PrimType.Unknown;
        }
    }

    /// <summary>Result type of a record's <c>__index</c> metamethod, if it declares one.</summary>
    private TType? MetaIndex(TType ot)
    {
        TType? mm = LookupField(ot, "__index", true);
        if (mm == null) return null;
        if (mm is FuncType f && f.TypeParams == null && f.Returns.Count > 0) return f.Returns[0];
        return PrimType.Unknown;
    }

    private TType IndexString(Node at, Expr key, string? lit)
    {
        if (lit != null && _stringLib != null)
        {
            TType? f = LookupField(_stringLib, lit);
            if (f != null) return f;
            Err(key, $"invalid key '{lit}' in type string{KeyHint(lit, AllFieldNames(_stringLib))}");
            return PrimType.Unknown;
        }
        if (lit == null) CheckExpr(key);
        return PrimType.Unknown;
    }

    // ------------------------------------------------------------------ table constructors

    // Table literals checked against a declared type report their errors in the context of
    // the declaration/assignment they belong to ("in local declaration: x: ...").
    private readonly Dictionary<TableExpr, string> _litCtx = new(ReferenceEqualityComparer.Instance);

    private void CheckCameoRequiredFields(TableExpr e, RecordType rec, TType exp, HashSet<string>? provided)
    {
        EnsureFilled(rec);
        if (rec.IsInterface)
        {
            foreach (string reqMember in AllFieldNames(exp).Distinct())
                if ((provided == null || !provided.Contains(reqMember)) && !(rec.Decl is { IsInline: true } && rec.OptionalFields?.Contains(reqMember) == true))
                    Err(e, $"table literal is missing '{reqMember}', which {(rec.Decl is { IsInline: true } ? "" : "interface ")}{Disp(exp)} requires");
            return;
        }
        if (!rec.IsCameoRecord) return;
        if (rec.Decl is { } declaration)
        {
            foreach (var field in declaration.Fields)
            {
                if (field.DefaultLiteral is not { } value || provided?.Contains(field.Name) == true) continue;
                if (e.Items.Any(item => item.Key is StringExpr k && k.Value == field.Name)) continue;
                e.Items.Add(new TableItem
                {
                    Kind = TableItemKind.Named,
                    Key = new StringExpr { Value = field.Name },
                    Value = value
                });
                (provided ??= new()).Add(field.Name);
            }
        }
        foreach (string fieldName in rec.FieldOrder)
        {
            if (provided != null && provided.Contains(fieldName)) continue;
            if (rec.OptionalFields != null && rec.OptionalFields.Contains(fieldName)) continue;
            if (rec.CameoMethodNames != null && rec.CameoMethodNames.Contains(fieldName)) continue;
            if (rec.Computed?.Contains(fieldName) == true) continue;
            TType? ft = LookupField(exp, fieldName);
            if (ft == null || IsNil(ft) || IsAny(ft) || IsUnknown(ft)) continue;
            if (ft is UnionType u && u.Members.Any(IsNil)) continue;
            Err(e, $"missing required field '{fieldName}' in record '{rec.Name}'");
        }
    }

    private TType CheckTable(TableExpr e, TType? expected)
    {
        string ctx = _litCtx.TryGetValue(e, out string? lc) ? lc + ": " : "";
        TType? exp = expected;
        if (exp is UnionType u)
        {
            var tl = u.Members.Where(m => m is ArrayType || m is MapType || m is TupleType || m is RecordType || m is InstType).ToList();
            exp = tl.Count == 1 ? tl[0] : null;
        }
        if (exp is RecordType { } fr && fr.IsForward()) exp = null;
        if (exp is not (ArrayType or MapType or TupleType or RecordType or InstType)) exp = null;
        if (e.Items.Count == 0)
        {
            if (exp == null) return new EmptyTableType();
            if (_cameoMode && AsRecord(exp, out var emptyRec, out _))
            {
                if (_silent == 0 && emptyRec.CameoRecordId != null)
                {
                    e.CameoMetatableVar = emptyRec.CameoMetatableVar;
                    e.CameoRecordId = emptyRec.CameoRecordId;
                }
                CheckCameoRequiredFields(e, emptyRec, exp, null);
            }
            return expected!;
        }
        {
            // duplicate literal keys
            var seen = new Dictionary<string, TableItem>();
            int pos = 0;
            foreach (TableItem it in e.Items)
            {
                string? k = it.Kind == TableItemKind.Positional ? "n:" + (++pos)
                    : it.Key switch
                    {
                        StringExpr s => "s:" + s.Value,
                        NumberExpr { IsInteger: true } n => "n:" + n.IntValue,
                        NumberExpr { IsInteger: false } n => "n:" + (n.FloatValue == Math.Floor(n.FloatValue) && Math.Abs(n.FloatValue) < 1e15
                            ? ((long)n.FloatValue).ToString() : Cameo.Runtime.Vm.LuaNumber.FormatG(n.FloatValue, 14, false)),
                        BoolExpr b => "b:" + (b.Value ? "true" : "false"),
                        _ => null,
                    };
                if (k == null) continue;
                if (seen.TryGetValue(k, out TableItem? prev))
                    Err(it, $"redeclared key {k.Substring(2)} (previously declared at {_file}:{prev.Line}:{prev.Col})");
                else seen[k] = it;
            }
        }

        int lastIdx = e.Items.Count - 1;
        TType ValueOf(TableItem it, TType? want, bool isLast)
        {
            if (isLast && it.Kind == TableItemKind.Positional && IsMultiExpr(it.Value)) return CheckMulti(it.Value, want).First;
            return CheckExpr(it.Value, want);
        }

        switch (exp)
        {
            case RecordType or InstType:
                {
                    AsRecord(exp, out var rec, out _);
                    if (IsUserdataType(exp)) Err(e, $"{ctx}record is not a userdata");
                    if (_cameoMode && _silent == 0 && rec.CameoRecordId != null)
                    {
                        e.CameoMetatableVar = rec.CameoMetatableVar;
                        e.CameoRecordId = rec.CameoRecordId;
                    }
                    HashSet<string>? provided = _cameoMode && (rec.IsInterface || rec.IsCameoRecord) ? new HashSet<string>() : null;
                    TType? el = ArrayElemOf(exp);
                    List<TType>? tupleElems = TupleElemsOf(exp);
                    int apos = 0;
                    for (int i = 0; i < e.Items.Count; i++)
                    {
                        TableItem it = e.Items[i];
                        if (it.Key is StringExpr ks)
                        {
                            provided?.Add(ks.Value);
                            TType? ft = LookupField(exp, ks.Value);
                            if (it.DeclaredType != null) ft = ResolveType(it.DeclaredType, _scope);
                            if (ft == null)
                            {
                                CheckExpr(it.Value);
                                Err(it, $"{(ctx.Length > 0 ? ctx : "in record field: ")}unknown field {ks.Value}{KeyHint(ks.Value, LiteralFieldNames(exp))}");
                                continue;
                            }
                            if (rec.Computed?.Contains(ks.Value) == true)
                            {
                                CheckExpr(it.Value);
                                Err(it, $"'{ks.Value}' is a computed property of record '{rec.Name}' and cannot be given a value");
                                continue;
                            }
                            if (_cameoMode && rec.IsInterface && ft is FuncType { SelfNamed: true } mft)
                            {
                                FuncType withoutSelf = DropSelfParam(mft);
                                if (it.Value is FunctionExpr fe)
                                {
                                    bool takesSelf = fe.Body.Params.Count > 0 && fe.Body.Params[0].Name == "self";
                                    if (takesSelf)
                                    {
                                        TType vt = CheckExpr(it.Value, ft);
                                        AssignCheck(it.Value, vt, ft, $"in record field: {ks.Value}");
                                    }
                                    else
                                    {
                                        TType vt = CheckExpr(it.Value, withoutSelf);
                                        AssignCheck(it.Value, vt, withoutSelf, $"in record field: {ks.Value}");
                                        if (_silent == 0) fe.Body.PrependIgnoredSelf = true;
                                    }
                                }
                                else
                                {
                                    TType vt = CheckExpr(it.Value, withoutSelf);
                                    if (vt is FuncType { SelfNamed: false } && Assignable(vt, withoutSelf))
                                    {
                                        if (_silent == 0) it.WrapDropSelf = true;
                                    }
                                    else
                                    {
                                        AssignCheck(it.Value, vt, ft, $"in record field: {ks.Value}");
                                    }
                                }
                                continue;
                            }
                            TType vt2 = CheckExpr(it.Value, ft);
                            AssignCheck(it.Value, vt2, ft, $"in record field: {ks.Value}");
                        }
                        else if (it.Kind == TableItemKind.Positional)
                        {
                            apos++;
                            TType? want = tupleElems != null ? (apos <= tupleElems.Count ? tupleElems[apos - 1] : null) : el;
                            TType vt = ValueOf(it, want, i == lastIdx);
                            if (el == null) Err(it, $"unexpected array item in record of type {Disp(exp)}");
                            else if (tupleElems != null && want == null) Err(it, $"{ctx}unexpected index {apos} in tuple record {Disp(exp)}");
                            else AssignCheck(it.Value, vt, want!, tupleElems != null ? $"{ctx}in tuple: at index {apos}" : $"expected an array: at index {apos}");
                        }
                        else
                        {
                            TType kt = CheckExpr(it.Key!);
                            TType vt = CheckExpr(it.Value, IsNumeric(Widen(kt)) ? el : null);
                            if (el != null && IsNumeric(Widen(kt))) AssignCheck(it.Value, vt, el, "in array item");
                        }
                    }
                    if (provided != null)
                        CheckCameoRequiredFields(e, rec, exp, provided);
                    return expected!;
                }
            case ArrayType a:
                {
                    int arrPos = 0;
                    for (int i = 0; i < e.Items.Count; i++)
                    {
                        TableItem it = e.Items[i];
                        if (it.Kind == TableItemKind.Keyed) CheckExpr(it.Key!);
                        if (it.Kind == TableItemKind.Named)
                        {
                            CheckExpr(it.Value);
                            Err(it, $"unexpected field '{((StringExpr)it.Key!).Value}' in array of type {Disp(exp)}");
                            continue;
                        }
                        TType vt = ValueOf(it, a.Elem, i == lastIdx);
                        AssignCheck(it.Value, vt, a.Elem, $"expected an array: at index {(it.Kind == TableItemKind.Positional ? ++arrPos : i + 1)}");
                    }
                    return expected!;
                }
            case TupleType t:
                {
                    int pos = 0;
                    for (int i = 0; i < e.Items.Count; i++)
                    {
                        TableItem it = e.Items[i];
                        if (it.Kind != TableItemKind.Positional)
                        {
                            if (it.Kind == TableItemKind.Keyed)
                            {
                                CheckExpr(it.Key!);
                                if (it.Key is NumberExpr { IsInteger: true } tk)
                                {
                                    // explicit position
                                    TType? kw = tk.IntValue >= 1 && tk.IntValue <= t.Elems.Count ? t.Elems[(int)tk.IntValue - 1] : null;
                                    TType kv = CheckExpr(it.Value, kw);
                                    if (kw == null) Err(it, $"{ctx}unexpected index {tk.IntValue} in tuple {Disp(exp)}");
                                    else AssignCheck(it.Value, kv, kw, $"{ctx}in tuple: at index {tk.IntValue}");
                                    continue;
                                }
                                Err(it, $"{ctx}unknown index in tuple {Disp(exp)}");
                            }
                            CheckExpr(it.Value);
                            continue;
                        }
                        TType? want = pos < t.Elems.Count ? t.Elems[pos] : null;
                        TType vt = ValueOf(it, want, i == lastIdx);
                        if (want == null) Err(it, $"{ctx}unexpected index {pos + 1} in tuple {Disp(exp)}");
                        else AssignCheck(it.Value, vt, want, $"{ctx}in tuple: at index {pos + 1}");
                        pos++;
                    }
                    return expected!;
                }
            case MapType m:
                {
                    for (int i = 0; i < e.Items.Count; i++)
                    {
                        TableItem it = e.Items[i];
                        TType kt = it.Kind switch
                        {
                            TableItemKind.Named => new StringLitType(((StringExpr)it.Key!).Value),
                            TableItemKind.Keyed => CheckExpr(it.Key!, m.Key),
                            _ => PrimType.Integer,
                        };
                        if (!Assignable(kt, m.Key))
                            Err(it, $"in map key: got {Disp(kt)}, expected {Disp(m.Key)}");
                        TType vt = ValueOf(it, m.Value, i == lastIdx);
                        AssignCheck(it.Value, vt, m.Value, "in map value");
                    }
                    return expected!;
                }
        }

        // no usable expected type: infer
        var positional = new List<TType>();
        var named = new List<(string, TType)>();
        var keyTypes = new List<TType>();
        var keyedValues = new List<TType>();
        bool lastIsMulti = false;
        for (int i = 0; i < e.Items.Count; i++)
        {
            TableItem it = e.Items[i];
            if (it.Kind == TableItemKind.Positional)
            {
                if (i == lastIdx && IsMultiExpr(it.Value)) lastIsMulti = true;
                positional.Add(Widen(ValueOf(it, null, i == lastIdx)));
            }
            else if (it.Key is StringExpr ks)
            {
                TType? dt = it.DeclaredType != null ? ResolveType(it.DeclaredType, _scope) : null;
                TType vt = CheckExpr(it.Value, dt);
                if (dt != null) AssignCheck(it.Value, vt, dt, $"in record field: {ks.Value}");
                named.Add((ks.Value, dt ?? InferFieldType(vt)));
            }
            else
            {
                keyTypes.Add(Widen(CheckExpr(it.Key!)));
                keyedValues.Add(Widen(CheckExpr(it.Value)));
            }
        }
        if (keyTypes.Count > 0)
        {
            var ks = new List<TType>(keyTypes);
            var vs = new List<TType>(keyedValues);
            if (named.Count > 0) { ks.Add(PrimType.String); vs.AddRange(named.Select(n => n.Item2)); }
            if (positional.Count > 0) { ks.Add(PrimType.Integer); vs.AddRange(positional); }
            return new MapType(Common(ks) ?? MakeUnion(ks), Common(vs) ?? MakeUnion(vs));
        }
        if (named.Count > 0)
        {
            var rec = new RecordType { IsAnonymous = true, Name = "table" };
            foreach (var (n, t) in named)
            {
                if (!rec.Fields.ContainsKey(n)) rec.FieldOrder.Add(n);
                rec.Fields[n] = t;
            }
            if (positional.Count > 0) rec.ArrayElem = Common(positional) ?? MakeUnion(positional);
            return rec;
        }
        TType? c = Common(positional);
        if (c != null) return new ArrayType(c);
        if (lastIsMulti) return new ArrayType(MakeUnion(positional));
        return new TupleType(positional);
    }

    private static TType InferFieldType(TType vt)
    {
        TType w = Widen(vt);
        return IsNil(w) ? PrimType.Unknown : w;
    }

    /// <summary>A type from the list that all the others are assignable to, if any.</summary>
    private TType? Common(List<TType> types)
    {
        if (types.Count == 0) return null;
        foreach (TType cand in types)
        {
            if (IsNil(cand)) continue;
            if (types.All(t => Assignable(t, cand))) return cand is EmptyTableType ? PrimType.Unknown : cand;
        }
        if (types.All(IsNil)) return PrimType.Unknown;
        RecordType? sharedQtyDef = null;
        bool allSameQtyDef = true;
        foreach (TType t in types)
        {
            if (IsNil(t)) continue;
            RecordType? def = t is QuantityType qt ? qt.Def : t as RecordType;
            if (def == null || !IsDimensionableUnitsRecord(def)) { allSameQtyDef = false; break; }
            if (sharedQtyDef == null) sharedQtyDef = def;
            else if (!ReferenceEquals(sharedQtyDef, def)) { allSameQtyDef = false; break; }
        }
        if (allSameQtyDef && sharedQtyDef != null) return sharedQtyDef;
        return null;
    }

    // ------------------------------------------------------------------ operators

    private string OpName(BinaryOp op) => op switch
    {
        BinaryOp.Add => "+", BinaryOp.Sub => "-", BinaryOp.Mul => "*", BinaryOp.Div => "/",
        BinaryOp.IDiv => _isCameo ? "~/" : "//",
        BinaryOp.Mod => "%",
        BinaryOp.Pow => _isCameo ? "**" : "^",
        BinaryOp.Concat => "..", BinaryOp.Eq => "==",
        BinaryOp.Ne => _isCameo ? "!=" : "~=",
        BinaryOp.Lt => "<", BinaryOp.Le => "<=", BinaryOp.Gt => ">", BinaryOp.Ge => ">=",
        BinaryOp.And => _isCameo ? "&&" : "and",
        BinaryOp.Or => _isCameo ? "||" : "or",
        BinaryOp.BAnd => "&", BinaryOp.BOr => "|",
        BinaryOp.BXor => _isCameo ? "^" : "~",
        BinaryOp.Shl => "<<",
        BinaryOp.AShr => ">>>",
        BinaryOp.Coalesce => "??",
        _ => ">>",
    };

    private static string? MetaName(BinaryOp op) => op switch
    {
        BinaryOp.Add => "__add", BinaryOp.Sub => "__sub", BinaryOp.Mul => "__mul", BinaryOp.Div => "__div",
        BinaryOp.IDiv => "__idiv", BinaryOp.Mod => "__mod", BinaryOp.Pow => "__pow", BinaryOp.Concat => "__concat",
        BinaryOp.Eq or BinaryOp.Ne => "__eq", BinaryOp.Lt or BinaryOp.Gt => "__lt", BinaryOp.Le or BinaryOp.Ge => "__le",
        BinaryOp.BAnd => "__band", BinaryOp.BOr => "__bor", BinaryOp.BXor => "__bxor", BinaryOp.Shl => "__shl",
        BinaryOp.Shr => "__shr", BinaryOp.AShr => "__ashr", _ => null,
    };

    private TType? MetaResult(TType l, TType r, string name, Node? at = null)
    {
        TType? mm = LookupField(l, name, true) ?? LookupField(r, name, true);
        if (mm == null) return null;
        if (at != null && mm is FuncType cf && cf.TypeParams == null && cf.Params.Count >= 2)
        {
            if (!Assignable(l, cf.Params[0])) Err(at, $"argument 1: {Mismatch(l, cf.Params[0])}");
            else if (!Assignable(r, cf.Params[1])) Err(at, $"argument 2: {Mismatch(r, cf.Params[1])}");
        }
        if (mm is PolyType p)
        {
            foreach (FuncType o in p.Overloads)
                if (o.Params.Count >= 2 && Assignable(l, o.Params[0]) && Assignable(r, o.Params[1]))
                    return o.Returns.Count > 0 ? o.Returns[0] : PrimType.Unknown;
            return PrimType.Unknown;
        }
        if (mm is FuncType f)
        {
            if (f.IsMacroExp && at is BinaryExpr be)
            {
                // operator implemented by a macroexp metamethod: expand it in place
                bool swap = be.Op is BinaryOp.Gt or BinaryOp.Ge;
                ExpandMacro(be, f, swap ? new List<Expr> { be.Right, be.Left } : new List<Expr> { be.Left, be.Right }, be.Op == BinaryOp.Ne);
            }
            else if (f.IsMacroExp && at is UnaryExpr ue) ExpandMacro(ue, f, new List<Expr> { ue.Operand }, false);
            if (f.TypeParams != null || f.Returns.Count == 0) return PrimType.Unknown;
            return f.Returns[0];
        }
        return PrimType.Unknown;
    }

    private static bool Loose(TType t) => IsUnknown(t) || t is TypeVar;

    private bool TryCheckQuantityBinary(BinaryExpr b, BinaryOp op, TType l, TType r, out TType result)
    {
        result = PrimType.Unknown;
        if (_quantityDefinition == null && _symbolicUnitDefinition == null) return false;

        QuantityType? lq = l as QuantityType;
        QuantityType? rq = r as QuantityType;
        if (lq == null && rq == null) return false;

        bool lIsQty = lq != null && ReferenceEquals(lq.Def, _quantityDefinition);
        bool rIsQty = rq != null && ReferenceEquals(rq.Def, _quantityDefinition);
        bool lIsUntaggedQty = ReferenceEquals(l, _quantityDefinition);
        bool rIsUntaggedQty = ReferenceEquals(r, _quantityDefinition);
        bool lIsUnit = lq != null && ReferenceEquals(lq.Def, _symbolicUnitDefinition);
        bool rIsUnit = rq != null && ReferenceEquals(rq.Def, _symbolicUnitDefinition);
        bool lIsUntaggedUnit = ReferenceEquals(l, _symbolicUnitDefinition);
        bool rIsUntaggedUnit = ReferenceEquals(r, _symbolicUnitDefinition);

        switch (op)
        {
            case BinaryOp.Add:
            case BinaryOp.Sub:
                if (lIsQty && rIsQty)
                {
                    if (lq!.Dimension != rq!.Dimension)
                    {
                        Err(b, $"cannot use operator '{OpName(op)}' on incompatible physical dimensions: {Disp(l)} and {Disp(r)}");
                        result = PrimType.Unknown;
                        return true;
                    }
                    result = lq;
                    return true;
                }
                if (lIsQty && rIsUntaggedQty) { result = lq!; return true; }
                if (rIsQty && lIsUntaggedQty) { result = rq!; return true; }
                return false;

            case BinaryOp.Mul:
                if (lIsQty && rIsQty) { result = new QuantityType(_quantityDefinition!, lq!.Dimension * rq!.Dimension); return true; }
                if (lIsQty && IsNumeric(r)) { result = lq!; return true; }
                if (IsNumeric(l) && rIsQty) { result = rq!; return true; }
                if ((lIsQty && rIsUntaggedQty) || (lIsUntaggedQty && rIsQty)) { result = _quantityDefinition!; return true; }
                if (lIsUnit && rIsUnit) { result = new QuantityType(_symbolicUnitDefinition!, lq!.Dimension * rq!.Dimension); return true; }
                if ((lIsUnit && rIsUntaggedUnit) || (lIsUntaggedUnit && rIsUnit)) { result = _symbolicUnitDefinition!; return true; }
                return false;

            case BinaryOp.Div:
                if (lIsQty && rIsQty) { result = new QuantityType(_quantityDefinition!, lq!.Dimension / rq!.Dimension); return true; }
                if (lIsQty && IsNumeric(r)) { result = lq!; return true; }
                if (IsNumeric(l) && rIsQty) { result = new QuantityType(_quantityDefinition!, rq!.Dimension.Pow(-1)); return true; }
                if ((lIsQty && rIsUntaggedQty) || (lIsUntaggedQty && rIsQty)) { result = _quantityDefinition!; return true; }
                if (lIsUnit && rIsUnit) { result = new QuantityType(_symbolicUnitDefinition!, lq!.Dimension / rq!.Dimension); return true; }
                if ((lIsUnit && rIsUntaggedUnit) || (lIsUntaggedUnit && rIsUnit)) { result = _symbolicUnitDefinition!; return true; }
                return false;

            default:
                return false;
        }
    }

    private TType CheckBinary(BinaryExpr b, TType? expected)
    {
        BinaryOp op = b.Op;
        if (op == BinaryOp.And)
        {
            TType lt0 = CheckExpr(b.Left);
            Facts? f = FactsOf(b.Left);
            Scope saved = _scope;
            _scope = ApplyFacts(f?.True);
            TType rt0;
            try { rt0 = CheckExpr(b.Right, expected); }
            finally { _scope = saved; }
            _ = lt0;
            return expected != null ? rt0 : Widen(rt0);
        }
        if (op is BinaryOp.In or BinaryOp.NotIn)
        {
            if (b.Right is BinaryExpr { Op: BinaryOp.Concat } rcat)
            {
                TType loT = Widen(CheckExpr(rcat.Left));
                TType hiT = Widen(CheckExpr(rcat.Right));
                bool loNum = IsNumeric(loT) || loT is NewType { Underlying: PrimType { Kind: Prim.Integer or Prim.Number } } || loT is EnumType { IsIntEnum: true };
                bool hiNum = IsNumeric(hiT) || hiT is NewType { Underlying: PrimType { Kind: Prim.Integer or Prim.Number } } || hiT is EnumType { IsIntEnum: true };
                if (loNum && hiNum)
                {
                    TType inVal = Widen(CheckExpr(b.Left));
                    if (!IsNumeric(inVal) && !Loose(inVal) && inVal is not NewType && inVal is not EnumType { IsIntEnum: true })
                        Err(b.Left, $"range check value must be numeric, got {Disp(inVal)}");
                    b.NumericHalfOpenRange = true;
                    return PrimType.Boolean;
                }
            }
            TType inL = Widen(CheckExpr(b.Left));
            TType inR = Widen(CheckExpr(b.Right));
            if (IsPrim(inR, Prim.String))
            {
                AssignCheck(b.Left, inL, PrimType.String, "in string membership check");
            }
            else if (inR is InstType li && ReferenceEquals(li.Def, _listDefinition) && li.Args.Count == 1)
            {
                AssignCheck(b.Left, inL, li.Args[0], "in List membership check");
            }
            else if (inR is InstType si && ReferenceEquals(si.Def, _setDefinition) && si.Args.Count == 1)
            {
                AssignCheck(b.Left, inL, si.Args[0], "in Set membership check");
            }
            else if (inR is InstType di && ReferenceEquals(di.Def, _dictDefinition) && di.Args.Count == 2)
            {
                AssignCheck(b.Left, inL, di.Args[0], "in Dict membership check");
            }
            else if (inR is ArrayType arr)
            {
                AssignCheck(b.Left, inL, arr.Elem, "in array membership check");
            }
            else if (inR is MapType mp)
            {
                AssignCheck(b.Left, inL, mp.Key, "in map membership check");
            }
            else if (!IsUnknown(inR) && !IsAny(inR) && inR is not (TypeVar or UnionType or RecordType or EmptyTableType))
            {
                Err(b.Right, $"cannot use 'in' operator on type {Disp(inR)}");
            }
            return PrimType.Boolean;
        }
        if (op == BinaryOp.Coalesce)
        {
            TType lt0 = CheckExpr(b.Left, expected);
            TType nonNilLeft = StripNil(lt0);
            TType rt0 = CheckExpr(b.Right, expected ?? (IsNil(lt0) ? null : Widen(nonNilLeft)));
            if (IsNil(lt0)) return Widen(rt0);
            if (IsNil(rt0)) return Widen(lt0);
            TType cl = Widen(nonNilLeft), cr = Widen(rt0);
            if (Assignable(rt0, cl)) return cl;
            if (Assignable(cl, cr)) return cr;
            return MakeUnion(new[] { cl, cr });
        }
        if (op == BinaryOp.Or)
        {
            TType lt0 = CheckExpr(b.Left, expected);
            Facts? f = FactsOf(b.Left);
            Scope saved = _scope;
            _scope = ApplyFacts(f?.False);
            TType rt0;
            try { rt0 = CheckExpr(b.Right, expected ?? (IsNil(lt0) || lt0 is EmptyTableType ? null : Widen(lt0))); }
            finally { _scope = saved; }
            if (IsNil(lt0) || lt0 is EmptyTableType) return Widen(rt0);
            if (IsNil(rt0)) return Widen(lt0);
            if (rt0 is EmptyTableType && b.Right is TableExpr)
            {
                TType wl0 = Widen(lt0);
                if (IsPrim(wl0, Prim.String) || IsNumeric(wl0) || IsPrim(wl0, Prim.Boolean) || wl0 is EnumType)
                {
                    Err(b, $"cannot use operator 'or' for types {Disp(lt0)} and {{}}");
                    return wl0;
                }
            }
            if (expected != null && !IsAny(expected) && Assignable(lt0, expected) && Assignable(rt0, expected)) return expected;
            if (Assignable(rt0, Widen(lt0))) return Widen(lt0);
            if (Assignable(lt0, Widen(rt0))) return Widen(rt0);
            return MakeUnion(new[] { lt0, rt0 });
        }

        if (b.ArithmeticChain() is { } chain)
        {
            TType value = CheckExpr(chain.Peek().Left);
            foreach (var node in chain)
            {
                value = CheckEagerBinary(node, value);
                node.TypeInfo = value;
            }
            return value;
        }
        return CheckEagerBinary(b, CheckExpr(b.Left));
    }

    private TType CheckEagerBinary(BinaryExpr b, TType lt)
    {
        BinaryOp op = b.Op;
        TType rt = CheckExpr(b.Right, op is BinaryOp.Eq or BinaryOp.Ne ? Widen(lt) is var wl && wl is EnumType ? wl : null : null);
        TType l = Widen(lt), r = Widen(rt);
        string? mn = MetaName(op);

        TType Bad()
        {
            Err(b, $"cannot use operator '{OpName(op)}' for types {Disp(lt)} and {Disp(rt)}");
            return PrimType.Unknown;
        }

        switch (op)
        {
            case BinaryOp.Eq:
            case BinaryOp.Ne:
                if (l is BitVecType lbve && r is BitVecType rbve)
                {
                    if (lbve.Width != rbve.Width || lbve.Signed != rbve.Signed)
                        Err(b, $"cannot compare incompatible bitvector types: {Disp(l)} and {Disp(r)}");
                    return PrimType.Boolean;
                }
                if (l is QuantityType lqe && r is QuantityType rqe && ReferenceEquals(lqe.Def, rqe.Def))
                {
                    if (lqe.Dimension != rqe.Dimension)
                        Err(b, $"cannot compare incompatible physical dimensions: {Disp(l)} and {Disp(r)}");
                    return PrimType.Boolean;
                }
                if (l is EnumType le && rt is StringLitType rs && !le.Values.Contains(rs.Value)) Err(b.Right, Mismatch(rt, l));
                else if (r is EnumType re && lt is StringLitType ls && !re.Values.Contains(ls.Value)) Err(b.Left, Mismatch(lt, r));
                else if (MetaResult(l, r, "__eq", b) != null) { }
                else if (!Assignable(lt, r) && !Assignable(rt, l) && !(l is TypeVar) && !(r is TypeVar))
                    Err(b, $"types are not comparable for equality: {Disp(lt)} and {Disp(rt)}");
                return PrimType.Boolean;
            case BinaryOp.Lt:
            case BinaryOp.Le:
            case BinaryOp.Gt:
            case BinaryOp.Ge:
                if (l is BitVecType lbvc && r is BitVecType rbvc)
                {
                    if (lbvc.Width != rbvc.Width || lbvc.Signed != rbvc.Signed)
                        Err(b, $"cannot compare incompatible bitvector types: {Disp(l)} and {Disp(r)}");
                    return PrimType.Boolean;
                }
                if (l is QuantityType lqc && r is QuantityType rqc && ReferenceEquals(lqc.Def, rqc.Def))
                {
                    if (lqc.Dimension != rqc.Dimension)
                        Err(b, $"cannot compare incompatible physical dimensions: {Disp(l)} and {Disp(r)}");
                    return PrimType.Boolean;
                }
                if (l is EnumType { IsIntEnum: true } lie && r is EnumType { IsIntEnum: true } rie && ReferenceEquals(lie, rie))
                    return PrimType.Boolean;
                if (l is NewType lntc && r is NewType rntc && ReferenceEquals(lntc, rntc)
                    && (IsNumeric(lntc.Underlying) || IsStringLike(lntc.Underlying)))
                    return PrimType.Boolean;
                if (Loose(l) || Loose(r)) return PrimType.Boolean;
                if (IsNumeric(l) && IsNumeric(r)) return PrimType.Boolean;
                if (IsStringLike(l) && IsStringLike(r)) return PrimType.Boolean;
                if ((op is BinaryOp.Gt or BinaryOp.Ge ? MetaResult(r, l, mn!, b) : MetaResult(l, r, mn!, b)) != null) return PrimType.Boolean;
                Bad();
                return PrimType.Boolean;
            case BinaryOp.Concat:
                {
                    if (_quantityDefinition != null)
                    {
                        bool lQty = l is QuantityType lqt && ReferenceEquals(lqt.Def, _quantityDefinition);
                        bool rQty = r is QuantityType rqt && ReferenceEquals(rqt.Def, _quantityDefinition);
                        bool lUntagged = ReferenceEquals(l, _quantityDefinition);
                        bool rUntagged = ReferenceEquals(r, _quantityDefinition);
                        if ((lQty || lUntagged) && (rQty || rUntagged))
                        {
                            if (l is QuantityType lq2 && r is QuantityType rq2)
                            {
                                if (lq2.Dimension != rq2.Dimension)
                                    Err(b, $"cannot create quantity range from incompatible physical dimensions: {Disp(l)} and {Disp(r)}");
                                return _quantityRangeDefinition != null ? new QuantityType(_quantityRangeDefinition, lq2.Dimension) : PrimType.Unknown;
                            }
                            return (TType?)_quantityRangeDefinition ?? PrimType.Unknown;
                        }
                        if (l is QuantityType || r is QuantityType || IsDimensionableUnitsRecord(l) || IsDimensionableUnitsRecord(r))
                        {
                            if (IsStringLike(l) || IsNumeric(l) || Loose(l) || IsStringLike(r) || IsNumeric(r) || Loose(r))
                                return PrimType.String;
                        }
                    }
                    bool lo = IsStringLike(l) || IsNumeric(l) || Loose(l);
                    bool ro = IsStringLike(r) || IsNumeric(r) || Loose(r);
                    if (lo && ro) return PrimType.String;
                    TType? m = MetaResult(l, r, "__concat", b);
                    if (m != null) return m;
                    Bad();
                    return PrimType.String;
                }
            case BinaryOp.BAnd:
            case BinaryOp.BOr:
            case BinaryOp.BXor:
            case BinaryOp.Shl:
            case BinaryOp.Shr:
            case BinaryOp.AShr:
                {
                    if (l is BitVecType lbvb)
                    {
                        if (op is BinaryOp.Shl or BinaryOp.Shr or BinaryOp.AShr)
                        {
                            if (IsNumeric(r) || Loose(r) || r is BitVecType) return lbvb;
                            Bad();
                            return lbvb;
                        }
                        if (r is BitVecType rbvb)
                        {
                            if (lbvb.Width != rbvb.Width || lbvb.Signed != rbvb.Signed)
                                Err(b, $"cannot use operator '{OpName(op)}' on incompatible bitvector types: {Disp(l)} and {Disp(r)}");
                            return lbvb;
                        }
                        if (ReferenceEquals(r, _bitVecDefinition) || Loose(r)) return lbvb;
                        Bad();
                        return lbvb;
                    }
                    if (op == BinaryOp.Shr && l is FuncType lf && r is FuncType rf)
                    {
                        int reqG = rf.MinArgs;
                        if (!lf.IsBare && !rf.IsBare)
                        {
                            if (lf.Returns.Count < reqG && !lf.RetVarArg)
                            {
                                Err(b, $"cannot compose functions: left returns {lf.Returns.Count} value(s) but right expects at least {reqG}");
                            }
                            else
                            {
                                int n = Math.Min(lf.Returns.Count, rf.Params.Count);
                                for (int i = 0; i < n; i++)
                                {
                                    if (!Assignable(lf.Returns[i], rf.Params[i]))
                                        Err(b, $"cannot compose functions: left return {i + 1} has type {lf.Returns[i]}, right parameter {i + 1} expects {rf.Params[i]}");
                                }
                            }
                        }
                        return new FuncType
                        {
                            Params = new List<TType>(lf.Params),
                            ParamNames = lf.ParamNames != null ? new List<string?>(lf.ParamNames) : null,
                            Optional = new List<bool>(lf.Optional),
                            VarArg = lf.VarArg,
                            Returns = new List<TType>(rf.Returns),
                            RetVarArg = rf.RetVarArg,
                            IsBare = lf.IsBare && rf.IsBare,
                            LaxArity = lf.LaxArity,
                        };
                    }
                    if (l is EnumType { IsIntEnum: true } lieb && r is EnumType { IsIntEnum: true } rieb && ReferenceEquals(lieb, rieb)
                        && op is BinaryOp.BAnd or BinaryOp.BOr or BinaryOp.BXor)
                        return lieb;
                    if (l is NewType lntb && IsNumeric(lntb.Underlying))
                    {
                        if (op is BinaryOp.Shl or BinaryOp.Shr or BinaryOp.AShr && (IsNumeric(r) || (r is NewType rntsh && ReferenceEquals(lntb, rntsh))))
                            return lntb;
                        if (r is NewType rntb && ReferenceEquals(lntb, rntb))
                            return lntb;
                        Bad();
                        return lntb;
                    }
                    if ((IsNumeric(l) || Loose(l)) && (IsNumeric(r) || Loose(r))) return PrimType.Integer;
                    TType? m = MetaResult(l, r, mn!, b);
                    if (m != null) return m;
                    Bad();
                    return PrimType.Integer;
                }
            default:
                {
                    if (op is BinaryOp.Add or BinaryOp.Sub or BinaryOp.Mul && (l is BitVecType || r is BitVecType))
                    {
                        if (l is BitVecType lbva && r is BitVecType rbva)
                        {
                            if (lbva.Width != rbva.Width || lbva.Signed != rbva.Signed)
                                Err(b, $"cannot use operator '{OpName(op)}' on incompatible bitvector types: {Disp(l)} and {Disp(r)}");
                            return lbva;
                        }
                        if (l is BitVecType lbvOnly && (ReferenceEquals(r, _bitVecDefinition) || Loose(r))) return lbvOnly;
                        if (r is BitVecType rbvOnly && (ReferenceEquals(l, _bitVecDefinition) || Loose(l))) return rbvOnly;
                        return Bad();
                    }
                    // arithmetic
                    if (l is NewType lnta && r is NewType rnta && ReferenceEquals(lnta, rnta) && IsNumeric(lnta.Underlying))
                        return lnta;
                    if (TryCheckQuantityBinary(b, op, l, r, out TType qres))
                        return qres;
                    if (IsNumeric(l) && IsNumeric(r))
                    {
                        if (op == BinaryOp.Div || op == BinaryOp.Pow) return PrimType.Number;
                        return IsPrim(l, Prim.Integer) && IsPrim(r, Prim.Integer) ? PrimType.Integer : PrimType.Number;
                    }
                    if (l is TypeVar ltv && ReferenceEquals(l, r) && ltv.Constraint != null) return l;
                    if ((Loose(l) && (IsNumeric(r) || Loose(r))) || (Loose(r) && IsNumeric(l)))
                    {
                        if (op == BinaryOp.Div || op == BinaryOp.Pow) return PrimType.Number;
                        if (IsPrim(l, Prim.Number) || IsPrim(r, Prim.Number)) return PrimType.Number;
                        return PrimType.Unknown;
                    }
                    TType? m = MetaResult(l, r, mn!, b);
                    if (m != null) return m;
                    if (Loose(l) || Loose(r)) return PrimType.Unknown;
                    return Bad();
                }
        }
    }

    private TType CheckUnary(UnaryExpr u)
    {
        TType ot = CheckExpr(u.Operand);
        TType t = Widen(ot);
        switch (u.Op)
        {
            case UnaryOp.Not:
                return PrimType.Boolean;
            case UnaryOp.Neg:
                if (IsNumeric(t)) return t;
                if (Loose(t)) return t;
                if (t is NewType ntn && IsNumeric(ntn.Underlying)) return ntn;
                if (t is QuantityType qt && ReferenceEquals(qt.Def, _quantityDefinition)) return qt;
                if (t is BitVecType bvn) return bvn;
                {
                    TType? m = LookupField(t, "__unm", true);
                    if (m is FuncType f) return f.Returns.Count > 0 && f.TypeParams == null ? f.Returns[0] : PrimType.Unknown;
                }
                Err(u, $"cannot use operator '-' on type {Disp(ot)}");
                return PrimType.Unknown;
            case UnaryOp.BNot:
                if (IsNumeric(t) || Loose(t)) return PrimType.Integer;
                if (t is EnumType { IsIntEnum: true } ien) return ien;
                if (t is NewType ntb && IsNumeric(ntb.Underlying)) return ntb;
                if (t is BitVecType bvb) return bvb;
                if (LookupField(t, "__bnot", true) is FuncType bf) return bf.Returns.Count > 0 && bf.TypeParams == null ? bf.Returns[0] : PrimType.Unknown;
                Err(u, $"cannot use operator '~' on type {Disp(ot)}");
                return PrimType.Integer;
            default: // Len
                if (t is MapType lm)
                {
                    TType lk = Widen(lm.Key);
                    if (IsNumeric(lk)) Warn(u, "using the '#' operator on a map with numeric key type may produce unexpected results");
                    else if (!IsUnknown(lk) && !IsAny(lk) && lk is not TypeVar && lk is not UnionType)
                        Err(u, "using the '#' operator on this map will always return 0");
                    return PrimType.Integer;
                }
                if (t is InstType pk && pk.Def.Name.EndsWith("PackTable", StringComparison.Ordinal) && LookupField(t, "__len", true) == null)
                    Warn(u, "using the '#' operator on a PackTable may produce unexpected results. Use '.n' instead");
                if (IsStringLike(t) || IsTableLike(t) || Loose(t) || IsAny(t) || (t is NewType ntl && IsStringLike(ntl.Underlying)))
                {
                    if (LookupField(t, "__len", true) is FuncType lf && lf.TypeParams == null && lf.Returns.Count > 0) return lf.Returns[0];
                    return PrimType.Integer;
                }
                Err(u, $"cannot use operator '#' on type {Disp(ot)}");
                return PrimType.Integer;
        }
    }

    // ------------------------------------------------------------------ calls

    private static Multi UnknownMulti() => new Multi(PrimType.Unknown) { VarTail = true };

    private void CheckArgsLoosely(List<Expr> args)
    {
        for (int i = 0; i < args.Count; i++)
        {
            if (i == args.Count - 1 && IsMultiExpr(args[i])) CheckMulti(args[i], null);
            else CheckExpr(args[i]);
        }
    }

    // Schema names are JSON string literals. Encode directly so Native AOT does not
    // need reflection-based serializer metadata when lowering json/csv.decodeAs<T>.
    private static string SchemaString(string value) =>
        "\"" + System.Text.Json.JsonEncodedText.Encode(LuaText.Decode(value)).ToString() + "\"";

    private string SerializeDecodeSchema(TType t, HashSet<RecordType> visiting)
    {
        t = Widen(t);
        if (t is NewType nt) return SerializeDecodeSchema(nt.Underlying, visiting);
        if (t is UnionType u)
        {
            var nonNil = u.Members.Where(m => !IsNil(m)).ToList();
            if (nonNil.Count == 1 && u.Members.Any(IsNil))
                return $"{{\"k\":\"opt\",\"t\":{SerializeDecodeSchema(nonNil[0], visiting)}}}";
            return "{\"k\":\"any\"}";
        }
        if (t is PrimType p)
        {
            return p.Kind switch
            {
                Prim.Integer => "{\"k\":\"int\"}",
                Prim.Number => "{\"k\":\"num\"}",
                Prim.String => "{\"k\":\"str\"}",
                Prim.Boolean => "{\"k\":\"bool\"}",
                Prim.Nil => "{\"k\":\"nil\"}",
                _ => "{\"k\":\"any\"}",
            };
        }
        if (t is EnumType e)
        {
            var sb = new System.Text.StringBuilder();
            if (e.IsIntEnum && e.IntValues != null)
            {
                sb.Append("{\"k\":\"ienum\",\"vals\":{");
                bool first = true;
                foreach (var kv in e.IntValues)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append(SchemaString(kv.Key)).Append(':').Append(kv.Value);
                }
                sb.Append("}}");
            }
            else
            {
                sb.Append("{\"k\":\"enum\",\"vals\":[");
                for (int i = 0; i < e.Order.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(SchemaString(e.Order[i]));
                }
                sb.Append("]}");
            }
            return sb.ToString();
        }
        if (t is InstType li && ReferenceEquals(li.Def, _listDefinition) && li.Args.Count == 1)
            return $"{{\"k\":\"list\",\"elem\":{SerializeDecodeSchema(li.Args[0], visiting)}}}";
        if (t is ArrayType arr)
            return $"{{\"k\":\"list\",\"elem\":{SerializeDecodeSchema(arr.Elem, visiting)}}}";
        if (t is InstType di && ReferenceEquals(di.Def, _dictDefinition) && di.Args.Count == 2)
            return $"{{\"k\":\"dict\",\"key\":{SerializeDecodeSchema(di.Args[0], visiting)},\"val\":{SerializeDecodeSchema(di.Args[1], visiting)}}}";
        if (t is MapType mp)
            return $"{{\"k\":\"dict\",\"key\":{SerializeDecodeSchema(mp.Key, visiting)},\"val\":{SerializeDecodeSchema(mp.Value, visiting)}}}";
        if (AsRecord(t, out RecordType? rec, out var subst) && rec != null)
        {
            EnsureFilled(rec);
            if (rec.Interfaces.Any(i => AsRecord(i, out RecordType? face, out _) && face?.Name == "ExactNumber")) return $"{{\"k\":\"exact\",\"name\":{SchemaString(rec.Name)}}}";
            if (!visiting.Add(rec)) return "{\"k\":\"any\"}";
            try
            {
                var sb = new System.Text.StringBuilder();
                sb.Append("{\"k\":\"rec\",\"name\":")
                  .Append(SchemaString(rec.Name))
                  .Append(",\"ro\":").Append(rec.IsReadonly ? "true" : "false");
                if (rec.Decl?.CameoRecordId is { } recordId) sb.Append(",\"id\":").Append(SchemaString(recordId));
                sb
                  .Append(",\"fields\":[");
                bool first = true;
                foreach (string fname in rec.FieldOrder)
                {
                    if (!rec.Fields.TryGetValue(fname, out TType? ft)) continue;
                    if (ft is FuncType or PolyType || rec.Computed?.Contains(fname) == true) continue;
                    if (subst != null) ft = Subst(ft, subst);
                    bool opt = rec.OptionalFields?.Contains(fname) == true
                        || (ft is UnionType fu && fu.Members.Any(IsNil));
                    // The checker leaves nil out of unions; only the declaration still says `T | nil`.
                    bool nullable = rec.Decl?.Fields.Find(f => f.Name == fname)?.Type is UnionTypeNode un
                        && un.Members.Any(m => m is NameTypeNode { FullName: "nil" });
                    opt |= nullable;
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append("{\"n\":").Append(SchemaString(fname))
                      .Append(",\"opt\":").Append(opt ? "true" : "false")
                      .Append(",\"t\":").Append(nullable ? "{\"k\":\"opt\",\"t\":" : "").Append(SerializeDecodeSchema(ft, visiting))
                      .Append(nullable ? "}}" : "}");
                }
                sb.Append("]}");
                return sb.ToString();
            }
            finally { visiting.Remove(rec); }
        }
        return "{\"k\":\"any\"}";
    }

    private bool HasVisibleExtension(string methodName)
    {
        for (Scope? sc = _scope; sc != null; sc = sc.Parent)
        {
            if (sc.Extensions == null) continue;
            foreach (var ext in sc.Extensions)
                if (ext.MethodName == methodName) return true;
        }
        return false;
    }

    private bool TryFindExtension(TType receiverType, string methodName, out string localFuncName, out FuncType? sig)
    {
        for (Scope? sc = _scope; sc != null; sc = sc.Parent)
        {
            if (sc.Extensions == null) continue;
            for (int i = sc.Extensions.Count - 1; i >= 0; i--)
            {
                var ext = sc.Extensions[i];
                if (ext.MethodName != methodName) continue;
                if (Assignable(receiverType, ext.Receiver))
                {
                    localFuncName = ext.LocalFuncName;
                    sig = ext.Sig;
                    return true;
                }
            }
        }
        localFuncName = "";
        sig = null;
        return false;
    }

    private Multi CheckCall(Node at, Expr callee, List<Expr> args, TType? expected)
    {
        // Schema-driven typed decoding: `json.decodeAs<T>(text)` / `csv.decodeAs<T>(text)`.
        if (at is CallExpr decodeCall && callee is IndexExpr { IsDot: true, Object: NameExpr { Name: "json" or "csv" } modExpr, Key: StringExpr { Value: "decodeAs" } })
        {
            bool isCsv = modExpr.Name == "csv";
            MarkUsed(_scope, modExpr.Name);
            decodeCall.DotDispatch = CameoDotDispatch.Function;
            TType? targetT = null;
            if (decodeCall.TypeArgs is { Count: 1 })
            {
                targetT = ResolveType(decodeCall.TypeArgs[0], _scope);
            }
            else if (expected is InstType { Args.Count: 2 } expRes && expRes.Def == _resultDefinition)
            {
                if (isCsv && expRes.Args[0] is InstType { Args.Count: 1 } expList && ReferenceEquals(expList.Def, _listDefinition))
                    targetT = expList.Args[0];
                else
                    targetT = expRes.Args[0];
            }
            if (args.Count != 1)
            {
                CheckArgsLoosely(args);
                Err(at, $"{modExpr.Name}.decodeAs expects exactly 1 string argument");
            }
            else
            {
                AssignCheck(args[0], CheckExpr(args[0], PrimType.String), PrimType.String, $"{modExpr.Name}.decodeAs input");
            }
            TType decodeErrType = Look(_scope, "DecodeError")?.TypeDef ?? PrimType.Any;
            if (targetT == null)
            {
                Err(at, $"{modExpr.Name}.decodeAs requires a type argument (e.g. {modExpr.Name}.decodeAs<MyRecord>(text)) or expected Result<T, DecodeError> type");
                return new Multi(PrimType.Unknown);
            }
            decodeCall.DecodedSchemaJson = SerializeDecodeSchema(targetT, new HashSet<RecordType>());
            TType okPayload = isCsv && _listDefinition != null
                ? new InstType(_listDefinition, new List<TType> { targetT })
                : targetT;
            if (_resultDefinition != null)
                return new Multi(new InstType(_resultDefinition, new List<TType> { okPayload, decodeErrType }));
            return new Multi(okPayload);
        }
        // Go-style distinct newtype constructor `TaskId(expr)` and primitive unwrap `integer(taskId)`.
        if (at is CallExpr ntCall && callee is NameExpr ntName)
        {
            VarInfo? ntVar = Look(_scope, ntName.Name);
            if (ntVar is { TypeDef: NewType nt, Type: null })
            {
                MarkUsed(_scope, ntName.Name);
                if (args.Count != 1)
                {
                    CheckArgsLoosely(args);
                    Err(at, $"type conversion '{nt.Name}(...)' expects exactly one argument");
                }
                else
                {
                    TType argT = CheckExpr(args[0], nt.Underlying);
                    // Allow converting from underlying type OR from another distinct newtype with the same underlying
                    TType unwrappedArg = argT is NewType otherNt ? otherNt.Underlying : argT;
                    AssignCheck(args[0], unwrappedArg, nt.Underlying, $"conversion to {nt.Name}");
                    ntCall.IsNewTypeCast = true;
                }
                return new Multi(nt);
            }
            if (ntVar is { TypeDef: EnumType { IsIntEnum: true } ien })
            {
                MarkUsed(_scope, ntName.Name);
                if (args.Count != 1)
                {
                    CheckArgsLoosely(args);
                    Err(at, $"enum conversion '{ien.Name}(...)' expects exactly one integer argument");
                }
                else
                {
                    TType argT = Widen(CheckExpr(args[0], PrimType.Integer));
                    TType unwrapped = argT is EnumType { IsIntEnum: true } ? PrimType.Integer : argT;
                    AssignCheck(args[0], unwrapped, PrimType.Integer, $"conversion to {ien.Name}");
                    ntCall.IsNewTypeCast = true;
                }
                return new Multi(ien);
            }
            if (ntVar == null && args.Count == 1 && ntName.Name is "integer" or "number" or "string" or "boolean")
            {
                PrimType primTarget = ntName.Name switch
                {
                    "integer" => PrimType.Integer,
                    "number" => PrimType.Number,
                    "string" => PrimType.String,
                    _ => PrimType.Boolean,
                };
                TType argT = Widen(CheckExpr(args[0]));
                if (argT is EnumType { IsIntEnum: true } && primTarget == PrimType.Integer)
                {
                    ntCall.IsNewTypeCast = true;
                    return new Multi(PrimType.Integer);
                }
                if (argT is NewType srcNt)
                {
                    AssignCheck(args[0], srcNt.Underlying, primTarget, $"conversion from {srcNt.Name} to {ntName.Name}");
                    ntCall.IsNewTypeCast = true;
                    return new Multi(primTarget);
                }
                if (Assignable(argT, primTarget))
                {
                    ntCall.IsNewTypeCast = true;
                    return new Multi(primTarget);
                }
                Err(at, $"cannot convert {Disp(argT)} to {ntName.Name}");
                return new Multi(primTarget);
            }
        }
        if (_resultDefinition != null && callee is NameExpr constructor
            && Look(_scope, constructor.Name) is { } binding
            && (ReferenceEquals(binding, _okConstructor) || ReferenceEquals(binding, _errConstructor)))
        {
            CheckExpr(callee);
            bool success = ReferenceEquals(binding, _okConstructor);
            if (expected is not InstType { Args.Count: 2 } target || target.Def != _resultDefinition)
            {
                CheckArgsLoosely(args);
                Err(at, "result constructor requires an expected Result<T, E> type");
                return new Multi(PrimType.Unknown);
            }
            if (args.Count != 1)
            {
                CheckArgsLoosely(args);
                Err(at, "result constructor expects exactly one payload");
            }
            else
            {
                TType payload = target.Args[success ? 0 : 1];
                AssignCheck(args[0], CheckExpr(args[0], payload), payload, "result payload");
            }
            return new Multi(target);
        }
        if (callee is NameExpr n && Look(_scope, n.Name) is { IsGlobal: true })
        {
            switch (n.Name)
            {
                case "require" when args.Count == 1 && args[0] is StringExpr s:
                    {
                        CheckExpr(callee);
                        CheckExpr(args[0]);
                        return new Multi(RequireModule(s.Value, at) ?? PrimType.Unknown);
                    }
                case "pcall" when args.Count >= 1:
                case "xpcall" when args.Count >= 2:
                    {
                        CheckExpr(callee);
                        int skip = n.Name == "pcall" ? 1 : 2;
                        TType ft = CheckExpr(args[0]);
                        if (skip == 2) CheckExpr(args[1]);
                        var rest = args.Skip(skip).ToList();
                        var res = new Multi(PrimType.Boolean);
                        if (ft is FuncType f && !f.IsBare)
                        {
                            _argOffset = skip;
                            Multi r;
                            try { r = Apply(at, f, rest, null); }
                            finally { _argOffset = 0; }
                            res.Types.AddRange(r.Types);
                            res.VarTail = r.VarTail;
                            // on failure the second value is the error message
                            if (res.Types.Count == 1) { res.Types.Add(PrimType.Any); res.VarTail = false; }
                        }
                        else
                        {
                            CheckArgsLoosely(rest);
                            res.Types.Add(PrimType.Unknown);
                            res.VarTail = true;
                        }
                        return res;
                    }
            }
        }
        // Kotlin-style compile-time extension function lookup (`recv.extMethod(args)`).
        if (at is CallExpr { CameoDotCall: true } extCall && callee is IndexExpr { IsDot: true, Key: StringExpr extKey } extDot
            && HasVisibleExtension(extKey.Value))
        {
            TType recvT = CheckExpr(extDot.Object);
            TType wideRecv = Widen(recvT);
            bool hasBuiltIn = (IsStringLike(wideRecv) && _stringLib != null && LookupField(_stringLib, extKey.Value) != null)
                || LookupField(wideRecv, extKey.Value) != null;
            if (!hasBuiltIn && TryFindExtension(wideRecv, extKey.Value, out string extLocalName, out FuncType? extSig))
            {
                extCall.ExtensionCalleeName = extLocalName;
                extCall.ExtensionCalleeRef = new NameExpr { Name = extLocalName, Line = extCall.Line, Col = extCall.Col };
                extCall.DotDispatch = CameoDotDispatch.Function;
                return Apply(at, extSig!, ResolveNamedArgs(at, extSig!, args, recvT, commit: true), recvT, expected);
            }
        }
        TType ct = CheckExpr(callee);
        if (at is CallExpr { IsOptional: true } optCall)
        {
            if (IsNil(ct)) { CheckArgsLoosely(args); return new Multi(PrimType.Nil); }
            ct = StripNil(ct);
        }
        if (at is CallExpr { CameoDotCall: true } cameoCall && callee is IndexExpr { IsDot: true } dot)
        {
            if (TryResolveCameoInstanceCall(dot, ct, out TType? selfInstance))
            {
                cameoCall.DotDispatch = CameoDotDispatch.Method;
                if (selfInstance != null && AsRecord(Widen(selfInstance), out RecordType? devirtRec, out _)
                    && devirtRec is { IsInterface: false, IsUserdata: false })
                {
                    cameoCall.DevirtRecordName = devirtRec.Name;
                }
                return ApplyCallee(at, ct, args, selfInstance, callee, expected);
            }
            if (IsKnownStaticCameoDotCall(dot, ct))
                cameoCall.DotDispatch = CameoDotDispatch.Function;
        }
        if (callee is IndexExpr { IsDot: true } mix && ct is FuncType { SelfNamed: true } mf && mf.Params.Count > 0 && !IsUnknown(mf.Params[0])
            && OwnsMethod(mix.Object, mf))
        {
            // a method called with '.': the receiver has to be passed explicitly
            TType? a0 = null;
            bool single = args.Count > 0 && !(args.Count == 1 && IsMultiExpr(args[0]));
            if (single) Silently(() => a0 = CheckExpr(args[0], mf.Params[0]));
            bool selfOk = args.Count > 0 && (!single || a0 == null || Assignable(a0, mf.Params[0], mf.TypeParams?.ToDictionary(t => t, _ => (TType?)null)));
            if (!selfOk)
            {
                Multi res = UnknownMulti();
                Silently(() => res = Apply(at, mf, args, null, expected));
                Err(at, "invoked method as a regular function: use ':' instead of '.'");
                return res;
            }
            // calling through the type itself (`Foo.add(x)`) is the explicit form and is fine
            bool viaType = mix.Object is NameExpr tn && Look(_scope, tn.Name) is { TypeDef: not null } tvi
                && (tvi.IsGlobal || (tvi.DeclNode != null && _tracked.TryGetValue(tvi.DeclNode, out Tracked? tk) && tk.Kind == "type"));
            if (!viaType) Warn(at, "invoked method as a regular function: consider using ':' instead of '.'");
        }
        return ApplyCallee(at, ct, args, null, callee, expected);
    }

    private static TType StripNil(TType t)
    {
        if (t is not UnionType u) return t;
        var rest = u.Members.Where(m => !IsNil(m)).ToList();
        if (rest.Count == 0) return PrimType.Nil;
        if (rest.Count == 1) return rest[0];
        return new UnionType(rest);
    }

    private bool IsViaTypeName(Expr obj) =>
        obj is NameExpr tn && Look(_scope, tn.Name) is { TypeDef: not null } tvi
        && (tvi.Type == null || tvi.IsGlobal || (tvi.DeclNode != null && _tracked.TryGetValue(tvi.DeclNode, out Tracked? tk) && tk.Kind == "type"));

    private bool MatchesBuiltInSelf(FuncType method, TType receiver)
    {
        if (method.Params.Count == 0) return false;
        TType first = Widen(method.Params[0]);
        if (IsUnknown(first) || IsAny(first)) return false;
        if (IsStringLike(receiver))
            return Assignable(PrimType.String, first);
        if (receiver is InstType instance && instance.Def.IsUserdata)
            return first is InstType selfInst && ReferenceEquals(selfInst.Def, instance.Def);
        if (receiver is QuantityType q && q.Def.IsUserdata)
            return ReferenceEquals(first, q.Def);
        if (receiver is BitVecType bv && bv.Def.IsUserdata)
            return ReferenceEquals(first, bv.Def);
        if (receiver is RecordType rec && rec.IsUserdata)
            return ReferenceEquals(first, rec);
        return false;
    }

    private bool MatchesCameoRecordOrInterfaceSelf(FuncType method, TType receiver)
    {
        if (!method.SelfNamed || method.Params.Count == 0) return false;
        TType first = Widen(method.Params[0]);
        if (IsUnknown(first) || IsAny(first)) return false;
        var infer = method.TypeParams?.ToDictionary(t => t, _ => (TType?)null);
        return Assignable(receiver, first, infer) || Assignable(first, receiver, infer);
    }

    private bool TryResolveCameoInstanceCall(IndexExpr dot, TType ct, out TType? selfInstance)
    {
        selfInstance = null;
        if (IsViaTypeName(dot.Object) || dot.Object.TypeInfo is not TType ot) return false;
        TType baseOt = dot.IsOptional ? StripNil(ot) : ot;
        TType w = Widen(baseOt);
        bool isBuiltIn = IsStringLike(w)
            || (w is InstType inst && inst.Def.IsUserdata)
            || (w is QuantityType q && q.Def.IsUserdata)
            || (w is BitVecType bv && bv.Def.IsUserdata)
            || (w is RecordType rec && rec.IsUserdata);
        bool isCameoInterfaceOrMethodRec = _cameoMode && !isBuiltIn && AsRecord(w, out var urec, out _)
            && (urec.IsInterface || urec.CameoRecordId != null);
        if (!isBuiltIn && !isCameoInterfaceOrMethodRec)
            return false;
        bool matches = isBuiltIn
            ? ct switch
            {
                FuncType f => MatchesBuiltInSelf(f, w),
                PolyType ov => ov.Overloads.Count > 0 && ov.Overloads.All(f => MatchesBuiltInSelf(f, w)),
                _ => false,
            }
            : ct switch
            {
                FuncType f => MatchesCameoRecordOrInterfaceSelf(f, w),
                PolyType ov => ov.Overloads.Count > 0 && ov.Overloads.All(f => MatchesCameoRecordOrInterfaceSelf(f, w)),
                _ => false,
            };
        if (!matches) return false;
        selfInstance = baseOt;
        return true;
    }

    private bool IsKnownStaticCameoDotCall(IndexExpr dot, TType ct)
    {
        if (ct is not (FuncType or PolyType)) return false;
        if (IsViaTypeName(dot.Object)) return true;
        if (dot.Object.TypeInfo is not TType ot) return false;
        TType w = Widen(ot);
        if (Loose(w) || IsAny(w) || w is UnionType or TypeVar or EmptyTableType) return false;
        // Any concrete non-string, non-userdata value (modules, tables, records, classes)
        // cannot bind a built-in receiver at runtime.
        return !IsStringLike(w) && !IsUserdataType(w) && !(w is InstType inst && inst.Def.IsUserdata);
    }

    // Is the object a value (or the type) of the record the method belongs to?
    private bool OwnsMethod(Expr obj, FuncType method)
    {
        TType? ot = null;
        Silently(() => ot = CheckExpr(obj));
        if (ot == null) return false;
        TType w = Widen(ot);
        if (!AsRecord(w, out _, out _)) return false;
        var infer = method.TypeParams?.ToDictionary(t => t, _ => (TType?)null);
        return Assignable(w, method.Params[0], infer) || Assignable(method.Params[0], w, infer);
    }

    private Multi CheckMethodCall(MethodCallExpr mc, TType? expected)
    {
        TType ot = CheckExpr(mc.Object);
        TType w = Widen(ot);
        TType? mt;
        if (Loose(w) && (w is not TypeVar tv0 || tv0.Constraint == null) || IsAny(w) || w is UnionType || w is EmptyTableType)
        {
            if (w is UnionType un)
            {
                // all members must agree to give a precise type
                TType? common = null;
                bool ok = true;
                foreach (TType m in un.Members)
                {
                    TType? ft = IsStringLike(m) ? (_stringLib != null ? LookupField(_stringLib, mc.Name) : null) : LookupField(m, mc.Name);
                    if (ft == null || (common != null && !Same(common, ft))) { ok = false; break; }
                    common = ft;
                }
                if (ok && common != null) return ApplyCallee(mc, common, mc.Args, ot, null);
                if (!IsLooseUnionVar(mc.Object)) Err(mc, IndexKeyMsg(mc.Name, mc.Object, ot));
            }
            CheckArgsLoosely(mc.Args);
            return UnknownMulti();
        }
        if (w is TypeVar tv && tv.Constraint != null) w = tv.Constraint;
        if (IsStringLike(w)) mt = _stringLib != null ? LookupField(_stringLib, mc.Name) : PrimType.Unknown;
        else if (AsRecord(w, out var rec, out _))
        {
            mt = LookupField(w, mc.Name);
            if (mt != null) { CheckVisible(mc, w, mc.Name); mt = Generalize(w, mt); }
            else mt = MetaIndex(w);
            if (mt == null && (rec.IsForward() || rec.Filling)) mt = PrimType.Unknown;
        }
        else if (w is MapType mp && Assignable(PrimType.String, mp.Key)) mt = mp.Value;
        else mt = null;
        if (mt == null)
        {
            CheckArgsLoosely(mc.Args);
            if (IsStringLike(w) || AsRecord(w, out _, out _))
                Err(mc, IsStringLike(w) ? $"invalid key '{mc.Name}' in type string{KeyHint(mc.Name, _stringLib != null ? AllFieldNames(_stringLib) : [])}" : InvalidKeyMsg(mc.Name, mc.Object, ot));
            else Err(mc, IndexKeyMsg(mc.Name, mc.Object, ot));
            return UnknownMulti();
        }
        return ApplyCallee(mc, mt, mc.Args, ot, null);
    }

    // Marks `at` as a use of a macroexp: the compiler will expand a fresh copy of the macro's
    // return expression there, with the parameters bound to `args`.
    private void ExpandMacro(Node at, FuncType f, List<Expr> args, bool negate)
    {
        if (at is not Expr target || f.Macro == null)
        {
            Err(at, "macroexp cannot be expanded here");
            return;
        }
        try
        {
            FunctionBody fb = Parser.ParseMacroBody(f.Macro.Source, f.MacroFile ?? _file);
            if (fb.Body.Stats.Count != 1 || fb.Body.Stats[0] is not ReturnStat { Values.Count: 1 } ret)
            {
                Err(at, "macroexp body must be a single return statement with one expression");
                return;
            }
            var mx = new MacroExpansion { Body = ret.Values[0], Negate = negate };
            mx.Args.AddRange(args);
            var scope = new Scope(_scope);
            for (int i = 0; i < fb.Params.Count; i++)
            {
                mx.ParamNames.Add(fb.Params[i].Name);
                scope.Declare(new VarInfo { Name = fb.Params[i].Name, Type = i < f.Params.Count ? f.Params[i] : PrimType.Unknown });
            }
            // type-check the fresh copy so that nested `is` tests and macro uses get annotated
            Scope saved = _scope;
            string sFile = _file;
            _scope = scope;
            _file = f.MacroFile ?? _file;
            try { Silently(() => CheckExpr(mx.Body)); }
            finally { _scope = saved; _file = sFile; }
            target.Macro = mx;
        }
        catch (CameoSyntaxException)
        {
            Err(at, "invalid macroexp");
        }
    }

    private static List<string?>? GetArgNames(Node at) => at switch
    {
        CallExpr ce => ce.ArgNames,
        MethodCallExpr mce => mce.ArgNames,
        _ => null,
    };

    private static void ClearArgNames(Node at)
    {
        if (at is CallExpr ce) ce.ArgNames = null;
        else if (at is MethodCallExpr mce) mce.ArgNames = null;
    }

    /// <summary>The fields a literal of this record type may set.</summary>
    private IEnumerable<string> LiteralFieldNames(TType t)
    {
        AsRecord(t, out var rec, out _);
        return AllFieldNames(t).Where(n => rec?.CameoMethodNames?.Contains(n) != true && rec?.Computed?.Contains(n) != true);
    }

    private List<Expr> ResolveNamedArgs(Node at, FuncType f, List<Expr> args, TType? self, bool commit)
    {
        List<string?>? argNames = GetArgNames(at);
        int paramOffset = (self != null && f.Params.Count > 0) ? 1 : 0;
        int userParamCount = Math.Max(0, f.Params.Count - paramOffset);
        // A parameter group (`..look: Style`) is filled even when the call names none of its fields.
        int group = f.HasGroup && f.VarArg == null ? userParamCount - 1 : -1;
        if (argNames == null && (group < 0 || args.Count > group)) return args;
        if (f.ParamNames == null)
        {
            Err(at, "cannot use named arguments: callee parameter names are not known");
            return args;
        }
        int errorsBefore = _silentErrors;
        var slots = new Expr?[userParamCount];
        var assigned = new bool[userParamCount];
        var extra = new List<Expr>();
        List<(string Name, Expr Value)>? grouped = null;

        for (int i = 0; i < args.Count; i++)
        {
            string? name = argNames != null && i < argNames.Count ? argNames[i] : null;
            if (name == null)
            {
                if (i < userParamCount)
                {
                    slots[i] = args[i];
                    assigned[i] = true;
                }
                else
                {
                    extra.Add(args[i]);
                }
            }
            else
            {
                int found = -1;
                for (int p = paramOffset; p < f.ParamNames.Count; p++)
                {
                    if (f.ParamNames[p] == name) { found = p - paramOffset; break; }
                }
                if (found < 0 && group >= 0 && LookupField(f.Params[^1], name) != null)
                {
                    if (grouped != null && grouped.Exists(g => g.Name == name)) Err(args[i], $"duplicate argument for parameter '{name}'");
                    else (grouped ??= []).Add((name, args[i]));
                    continue;
                }
                if (found < 0 || found >= userParamCount)
                {
                    IEnumerable<string> known = f.ParamNames.Skip(paramOffset).OfType<string>();
                    if (group >= 0) known = known.Concat(LiteralFieldNames(f.Params[^1]));
                    Err(args[i], $"unknown named argument '{name}'{Spelling.Hint(name, known)}");
                    continue;
                }
                if (assigned[found])
                {
                    Err(args[i], $"duplicate argument for parameter '{name}'");
                    continue;
                }
                slots[found] = args[i];
                assigned[found] = true;
            }
        }

        if (group >= 0)
        {
            if (!assigned[group])
            {
                var record = new TableExpr { Line = at.Line, Col = at.Col };
                foreach (var (name, value) in grouped ?? [])
                    record.Items.Add(new TableItem
                    {
                        Kind = TableItemKind.Named, Value = value, Line = value.Line, Col = value.Col,
                        Key = new StringExpr { Value = name, Line = value.Line, Col = value.Col },
                    });
                slots[group] = record;
                assigned[group] = true;
            }
            else if (grouped != null)
            {
                // a whole record and single fields: the fields replace those of the record
                slots[group] = new CameoWithExpr { Source = slots[group]!, Updates = grouped, Line = at.Line, Col = at.Col };
            }
        }

        int lastAssigned = -1;
        for (int k = 0; k < userParamCount; k++)
            if (assigned[k]) lastAssigned = k;

        for (int k = 0; k <= lastAssigned; k++)
        {
            if (!assigned[k] && !f.Optional[paramOffset + k])
            {
                string pn = f.ParamNames[paramOffset + k] ?? $"#{k + 1}";
                Err(at, $"missing required argument for parameter '{pn}'");
            }
        }

        var resolved = new List<Expr>(Math.Max(0, lastAssigned + 1) + extra.Count);
        for (int k = 0; k <= lastAssigned; k++)
            resolved.Add(slots[k] ?? new NilExpr { Line = at.Line, Col = at.Col });
        resolved.AddRange(extra);

        // A trial run (see Silently) that found a mistake leaves the call as it is, so that the real run reports it.
        if (commit && (_silent == 0 || _silentErrors == errorsBefore))
        {
            args.Clear();
            args.AddRange(resolved);
            ClearArgNames(at);
        }
        return resolved;
    }

    private Multi ApplyCallee(Node at, TType ct, List<Expr> args, TType? self, Expr? calleeExpr, TType? expected = null)
    {
        switch (ct)
        {
            case FuncType f:
                if (f.IsBare)
                {
                    if (GetArgNames(at) != null) Err(at, "cannot use named arguments on an untyped function");
                    CheckArgsLoosely(args);
                    return UnknownMulti();
                }
                if (f.IsMacroExp)
                {
                    var margs = new List<Expr>();
                    if (at is MethodCallExpr mcall) margs.Add(mcall.Object);
                    List<Expr> rargs = ResolveNamedArgs(at, f, args, self, commit: true);
                    margs.AddRange(rargs);
                    Multi mres = Apply(at, f, rargs, self, expected);
                    ExpandMacro(at, f, margs, false);
                    return mres;
                }
                {
                    List<Expr> rargs = ResolveNamedArgs(at, f, args, self, commit: true);
                    Multi res = Apply(at, f, rargs, self, expected);
                    res = AdjustStringSpecial(f, rargs, self != null, res);
                    return AdjustBitSpecial(at, f, self, rargs, AdjustUnitsSpecial(at, f, self, rargs, res));
                }
            case PolyType p:
                {
                    // tuple arguments prefer overloads declared for a tuple of that size (table.unpack)
                    var arities = args.Select(a => a is NameExpr an && Look(_scope, an.Name)?.Type is TupleType tt ? tt.Elems.Count : 0).Where(x => x > 0).ToList();
                    IEnumerable<FuncType> order = p.Overloads;
                    if (arities.Count > 0)
                        order = p.Overloads.OrderByDescending(o => o.Params.Any(pp => pp is TupleType pt2 && arities.Contains(pt2.Elems.Count)) ? 1 : 0);
                    foreach (FuncType o in order)
                    {
                        Multi? r = null;
                        if (Silently(() =>
                        {
                            List<Expr> probe = ResolveNamedArgs(at, o, args, self, commit: false);
                            r = Apply(at, o, probe, self, expected);
                        }) == 0)
                        {
                            List<Expr> committed = ResolveNamedArgs(at, o, args, self, commit: true);
                            return AdjustUnitsPolySpecial(at, p, committed, r!);
                        }
                    }
                    // report against the overload with the fewest problems
                    FuncType best = p.Overloads[0];
                    int bestErrs = int.MaxValue;
                    foreach (FuncType o in p.Overloads)
                    {
                        int n = Silently(() =>
                        {
                            List<Expr> probe = ResolveNamedArgs(at, o, args, self, commit: false);
                            Apply(at, o, probe, self, expected);
                        });
                        if (n < bestErrs) { bestErrs = n; best = o; }
                    }
                    List<Expr> bestArgs = ResolveNamedArgs(at, best, args, self, commit: true);
                    return AdjustUnitsPolySpecial(at, p, bestArgs, Apply(at, best, bestArgs, self, expected));
                }
            case PrimType { Kind: Prim.Unknown or Prim.Any }:
            case UnionType:
            case TypeVar:
                if (GetArgNames(at) != null) Err(at, $"cannot use named arguments on callee of type {Disp(ct)}");
                CheckArgsLoosely(args);
                return UnknownMulti();
            default:
                if (AsRecord(ct, out var rec, out _))
                {
                    TType? mm = LookupField(ct, "__call", true);
                    if (mm is FuncType mf)
                    {
                        var gmf = (FuncType)Generalize(ct, mf);
                        List<Expr> rargs = ResolveNamedArgs(at, gmf, args, ct, commit: true);
                        return Apply(at, gmf, rargs, ct, expected);
                    }
                    if (mm != null || rec.IsForward())
                    {
                        CheckArgsLoosely(args);
                        return UnknownMulti();
                    }
                }
                CheckArgsLoosely(args);
                Err(at, $"not a function: {Disp(ct)}{TagNote(at)}");
                return UnknownMulti();
        }
    }

    /// <summary>Fields reached through a generic record's type declaration (not an instance) have
    /// the record's type variables free: make them inferrable at the call.</summary>
    private static TType Generalize(TType container, TType field)
    {
        if (container is not RecordType { TypeParams: not null } rec) return field;
        if (field is FuncType f && !f.IsBare)
        {
            var tps = new List<TypeVar>(f.TypeParams ?? new List<TypeVar>());
            foreach (TypeVar tv in rec.TypeParams) if (!tps.Contains(tv)) tps.Add(tv);
            return new FuncType
            {
                TypeParams = tps, Params = f.Params, Optional = f.Optional, ParamNames = f.ParamNames, VarArg = f.VarArg, Returns = f.Returns,
                RetVarArg = f.RetVarArg, IsMethod = f.IsMethod, SelfNamed = f.SelfNamed, IsMacroExp = f.IsMacroExp, Macro = f.Macro, MacroFile = f.MacroFile, LaxArity = f.LaxArity, HasGroup = f.HasGroup,
            };
        }
        if (field is PolyType p)
        {
            var np = new PolyType();
            foreach (FuncType o in p.Overloads) np.Overloads.Add((FuncType)Generalize(container, o));
            return np;
        }
        return field;
    }

    // string.find/match/gmatch: result types depend on the captures of a literal pattern
    private Multi AdjustStringSpecial(FuncType f, List<Expr> args, bool isMethod, Multi result)
    {
        if (ReferenceEquals(f, _strUnpack)) return UnknownMulti(); // result types depend on the format string
        if (ReferenceEquals(f, _strFormat))
        {
            CheckFormat(args, isMethod);
            return result;
        }
        if (!ReferenceEquals(f, _strMatch) && !ReferenceEquals(f, _strFind) && !ReferenceEquals(f, _strGmatch)) return result;
        int pi = isMethod ? 0 : 1;
        if (pi >= args.Count || args[pi] is not StringExpr pat) return result;
        var caps = new List<TType>();
        string p = pat.Value;
        for (int i = 0; i < p.Length; i++)
        {
            char c = p[i];
            if (c == '%')
            {
                // %bxy names two delimiter characters, which are not captures even when they are ()
                i += i + 1 < p.Length && p[i + 1] == 'b' ? 3 : 1;
                continue;
            }
            if (c == '[')
            {
                i++;
                if (i < p.Length && p[i] == '^') i++;
                if (i < p.Length && p[i] == ']') i++;
                while (i < p.Length && p[i] != ']') { if (p[i] == '%') i++; i++; }
                continue;
            }
            if (c == '(') caps.Add(i + 1 < p.Length && p[i + 1] == ')' ? PrimType.Integer : PrimType.String);
        }
        var m = new Multi();
        if (ReferenceEquals(f, _strFind))
        {
            m.Types.Add(PrimType.Integer);
            m.Types.Add(PrimType.Integer);
            m.Types.AddRange(caps);
        }
        else
        {
            if (caps.Count == 0) caps.Add(PrimType.String);
            if (ReferenceEquals(f, _strGmatch)) m.Types.Add(new FuncType { Returns = caps });
            else m.Types.AddRange(caps);
        }
        return m;
    }

    private bool TryExtractConstInt(Expr e, out int value)
    {
        if (e is NumberExpr { IsInteger: true } n && n.IntValue is >= int.MinValue and <= int.MaxValue)
        {
            value = (int)n.IntValue;
            return true;
        }
        if (e is UnaryExpr { Op: UnaryOp.Neg, Operand: NumberExpr { IsInteger: true } nn } && -nn.IntValue is >= int.MinValue and <= int.MaxValue)
        {
            value = (int)(-nn.IntValue);
            return true;
        }
        value = 0;
        return false;
    }

    private bool TryResolveUnitArg(Expr arg, out PhysicalDimension dim)
    {
        if (arg is StringExpr se)
        {
            if (TryResolveUnitDimension(se.Value, out PhysicalDimension? resolved, out string? uerr))
            {
                if (resolved.HasValue)
                {
                    dim = resolved.Value;
                    return true;
                }
                dim = default;
                return false;
            }
            Err(arg, $"invalid unit expression '{se.Value}': {uerr}");
            dim = default;
            return false;
        }
        if (arg.TypeInfo is QuantityType uq && ReferenceEquals(uq.Def, _symbolicUnitDefinition))
        {
            dim = uq.Dimension;
            return true;
        }
        dim = default;
        return false;
    }

    // Hardware bitvector compile-time width inference & bounds checking (CAMEO-HL-002 / CAMEO-HL-003)
    private Multi AdjustBitSpecial(Node at, FuncType f, TType? self, List<Expr> args, Multi result)
    {
        if (_bitVecDefinition == null) return result;
        static bool TryIntLit(Expr e, out int v)
        {
            if (e is NumberExpr ne && ne.IsInteger && ne.IntValue >= 0 && ne.IntValue <= 65536) { v = (int)ne.IntValue; return true; }
            v = 0; return false;
        }
        if (ReferenceEquals(f, _bitBv) && args.Count >= 1 && TryIntLit(args[0], out int bw) && bw >= 1)
            return new Multi(new BitVecType(_bitVecDefinition, bw, false));
        if (ReferenceEquals(f, _bitSint) && args.Count >= 1 && TryIntLit(args[0], out int sw) && sw >= 1)
            return new Multi(new BitVecType(_bitVecDefinition, sw, true));
        if (ReferenceEquals(f, _bitBits) && args.Count >= 3 && TryIntLit(args[1], out int hi) && TryIntLit(args[2], out int lo))
        {
            if (hi < lo) { Err(at, $"bit.bits: invalid slice [{hi}:{lo}] (require hi >= lo)"); return result; }
            if (args[0].TypeInfo is BitVecType sbv)
            {
                if (hi >= sbv.Width) Err(at, $"bit.bits: slice [{hi}:{lo}] out of bounds for {Disp(sbv)}");
                return new Multi(new BitVecType(_bitVecDefinition, hi - lo + 1, false));
            }
            if (args[0].TypeInfo is TType t0 && IsNumeric(t0)) return new Multi(PrimType.Integer);
        }
        if (ReferenceEquals(f, _bitConcat) && args.Count >= 1)
        {
            int sum = 0;
            bool allKnown = true;
            foreach (Expr a in args)
            {
                if (a.TypeInfo is BitVecType abv) sum += abv.Width;
                else { allKnown = false; break; }
            }
            if (allKnown && sum >= 1) return new Multi(new BitVecType(_bitVecDefinition, sum, false));
        }
        if (ReferenceEquals(f, _bitRep) && args.Count >= 2 && TryIntLit(args[0], out int count) && count >= 1 && args[1].TypeInfo is BitVecType rbv)
            return new Multi(new BitVecType(_bitVecDefinition, count * rbv.Width, false));
        if (ReferenceEquals(f, _bitZext) && args.Count >= 2 && TryIntLit(args[1], out int zw) && zw >= 1)
        {
            if (args[0].TypeInfo is BitVecType zbv && zw < zbv.Width)
                Err(at, $"bit.zext: target width {zw} is smaller than source width {zbv.Width}");
            return new Multi(new BitVecType(_bitVecDefinition, zw, false));
        }
        if (ReferenceEquals(f, _bitSext) && args.Count >= 2 && TryIntLit(args[1], out int sxw) && sxw >= 1)
        {
            if (args[0].TypeInfo is BitVecType sxbv && sxw < sxbv.Width)
                Err(at, $"bit.sext: target width {sxw} is smaller than source width {sxbv.Width}");
            return new Multi(new BitVecType(_bitVecDefinition, sxw, true));
        }
        if (ReferenceEquals(f, _bitAshr) && args.Count >= 1)
        {
            if (args[0].TypeInfo is BitVecType abv) return new Multi(abv);
            if (args[0].TypeInfo is TType ta && IsNumeric(ta)) return new Multi(PrimType.Integer);
        }
        // Instance methods on BitVecType (`x.bits(hi, lo)`, `x.zext(w)`, `x.sext(w)`, `x.asSigned()`, `x.asUnsigned()`)
        TType? recv = self ?? (args.Count > 0 ? args[0].TypeInfo as TType : null);
        int arg0 = self != null ? 0 : 1;
        if (recv is BitVecType mbv)
        {
            if (ReferenceEquals(f, _bvBits) && args.Count >= arg0 + 2 && TryIntLit(args[arg0], out int mhi) && TryIntLit(args[arg0 + 1], out int mlo))
            {
                if (mhi < mlo || mhi >= mbv.Width) Err(at, $"BitVec.bits: slice [{mhi}:{mlo}] out of bounds for {Disp(mbv)}");
                else return new Multi(new BitVecType(_bitVecDefinition, mhi - mlo + 1, false));
            }
            if (ReferenceEquals(f, _bvZext) && args.Count >= arg0 + 1 && TryIntLit(args[arg0], out int mzw) && mzw >= 1)
            {
                if (mzw < mbv.Width) Err(at, $"BitVec.zext: target width {mzw} is smaller than source width {mbv.Width}");
                return new Multi(new BitVecType(_bitVecDefinition, mzw, false));
            }
            if (ReferenceEquals(f, _bvSext) && args.Count >= arg0 + 1 && TryIntLit(args[arg0], out int msw) && msw >= 1)
            {
                if (msw < mbv.Width) Err(at, $"BitVec.sext: target width {msw} is smaller than source width {mbv.Width}");
                return new Multi(new BitVecType(_bitVecDefinition, msw, true));
            }
            if (ReferenceEquals(f, _bvAsSigned)) return new Multi(new BitVecType(_bitVecDefinition, mbv.Width, true));
            if (ReferenceEquals(f, _bvAsUnsigned)) return new Multi(new BitVecType(_bitVecDefinition, mbv.Width, false));
        }
        return result;
    }

    // SharpUnits compile-time dimensional inference & compatibility checking
    private Multi AdjustUnitsSpecial(Node at, FuncType f, TType? self, List<Expr> args, Multi result)
    {
        if (_quantityDefinition == null) return result;
        bool isMethod = self != null;

        if (ReferenceEquals(f, _unitsQty))
        {
            if (args.Count >= 2 && TryResolveUnitArg(args[1], out PhysicalDimension dim))
                return new Multi(new QuantityType(_quantityDefinition, dim));
            return result;
        }
        if (ReferenceEquals(f, _unitsParse))
        {
            if (args.Count >= 1 && args[0] is StringExpr se)
            {
                if (TryResolveQuantityLiteralDimension(se.Value, out PhysicalDimension? dim, out string? uerr))
                    return dim.HasValue ? new Multi(new QuantityType(_quantityDefinition, dim.Value)) : result;
                Err(args[0], $"invalid quantity literal '{se.Value}': {uerr}");
            }
            return result;
        }
        if (ReferenceEquals(f, _unitsRange) || ReferenceEquals(f, _unitsTol))
        {
            if (args.Count >= 1 && args[0] is StringExpr se && _unitResolver != null)
            {
                if (_unitResolver.TryResolveRangeLiteralDimension(se.Value, out PhysicalDimension? rdim, out string? rerr))
                {
                    if (rdim.HasValue && _quantityRangeDefinition != null)
                        return new Multi(new QuantityType(_quantityRangeDefinition, rdim.Value));
                    return result;
                }
                Err(args[0], $"invalid quantity range '{se.Value}': {rerr}");
            }
            return result;
        }
        if (ReferenceEquals(f, _unitsTolerance))
        {
            if (args.Count >= 2 && args[0].TypeInfo is QuantityType q0 && ReferenceEquals(q0.Def, _quantityDefinition))
            {
                bool isPct = args.Count >= 3 && args[2] is BoolExpr be && be.Value;
                if (!isPct && args[1].TypeInfo is QuantityType q1 && ReferenceEquals(q1.Def, _quantityDefinition) && q1.Dimension != q0.Dimension)
                    Err(at, $"tolerance dimension mismatch: {Disp(q0)} and {Disp(q1)}");
                if (_quantityRangeDefinition != null)
                    return new Multi(new QuantityType(_quantityRangeDefinition, q0.Dimension));
            }
            return result;
        }
        if (ReferenceEquals(f, _unitsUnit) && _symbolicUnitDefinition != null)
        {
            if (args.Count >= 1 && args[0] is StringExpr se)
            {
                if (TryResolveUnitDimension(se.Value, out PhysicalDimension? dim, out string? uerr))
                    return dim.HasValue ? new Multi(new QuantityType(_symbolicUnitDefinition, dim.Value)) : result;
                Err(args[0], $"invalid unit expression '{se.Value}': {uerr}");
            }
            return result;
        }

        TType? recv = isMethod ? self : (args.Count >= 1 ? args[0].TypeInfo as TType : null);
        int arg0 = isMethod ? 0 : 1;

        if (ReferenceEquals(f, _qtyInUnit))
        {
            QuantityType? rq = recv as QuantityType;
            PhysicalDimension targetDim = default;
            bool hasTarget = args.Count > arg0 && TryResolveUnitArg(args[arg0], out targetDim);
            if (hasTarget)
            {
                if (rq != null && rq.Dimension != targetDim)
                    Err(at, $"cannot convert {Disp(rq)} to incompatible unit ({targetDim.DisplayName})");
                return new Multi(new QuantityType(_quantityDefinition, targetDim));
            }
            return rq != null ? new Multi(rq) : result;
        }
        if (ReferenceEquals(f, _qtyToSi))
        {
            return recv is QuantityType rq ? new Multi(rq) : result;
        }
        if (ReferenceEquals(f, _qtyIsEquivalent))
        {
            if (recv is QuantityType rq && args.Count > arg0 && args[arg0].TypeInfo is QuantityType oq
                && ReferenceEquals(rq.Def, oq.Def) && rq.Dimension != oq.Dimension)
            {
                Err(at, $"cannot compare incompatible physical dimensions: {Disp(rq)} and {Disp(oq)}");
            }
            return result;
        }

        if (_symbolicUnitDefinition != null && recv is QuantityType uq && ReferenceEquals(uq.Def, _symbolicUnitDefinition))
        {
            if (ReferenceEquals(f, _unitToSi)) return new Multi(uq);
            if (ReferenceEquals(f, _unitPow) && args.Count > arg0 && TryExtractConstInt(args[arg0], out int exp))
                return new Multi(new QuantityType(_symbolicUnitDefinition, uq.Dimension.Pow(exp)));
            if (ReferenceEquals(f, _unitRoot) && args.Count > arg0 && TryExtractConstInt(args[arg0], out int deg))
            {
                if (uq.Dimension.TryRoot(deg, out PhysicalDimension rdim))
                    return new Multi(new QuantityType(_symbolicUnitDefinition, rdim));
                Err(at, $"cannot take root {deg} of unit with dimension {uq.Dimension.DisplayName}");
            }
            return result;
        }

        if (_quantitySeriesDefinition != null && recv is QuantityType sq && ReferenceEquals(sq.Def, _quantitySeriesDefinition))
        {
            if (ReferenceEquals(f, _seriesInUnit))
            {
                if (args.Count > arg0 && TryResolveUnitArg(args[arg0], out PhysicalDimension targetDim))
                {
                    if (sq.Dimension != targetDim)
                        Err(at, $"cannot convert {Disp(sq)} to incompatible unit ({targetDim.DisplayName})");
                    return new Multi(new QuantityType(_quantitySeriesDefinition, targetDim));
                }
                return new Multi(sq);
            }
            if (ReferenceEquals(f, _seriesAutoScale) || ReferenceEquals(f, _seriesRelativeTo))
                return new Multi(sq);
            if (ReferenceEquals(f, _seriesMin) || ReferenceEquals(f, _seriesMax) ||
                ReferenceEquals(f, _seriesMean) || ReferenceEquals(f, _seriesRms) ||
                ReferenceEquals(f, _seriesPeakToPeak) || ReferenceEquals(f, _seriesAt))
                return new Multi(new QuantityType(_quantityDefinition, sq.Dimension));
        }

        if (_quantityRangeDefinition != null && recv is QuantityType rq2 && ReferenceEquals(rq2.Def, _quantityRangeDefinition))
        {
            if (ReferenceEquals(f, _rangeContains) && args.Count > arg0 && args[arg0].TypeInfo is QuantityType qarg
                && ReferenceEquals(qarg.Def, _quantityDefinition) && qarg.Dimension != rq2.Dimension)
            {
                Err(at, $"cannot check containment of incompatible physical dimensions: {Disp(rq2)} and {Disp(qarg)}");
            }
            if (ReferenceEquals(f, _rangeOverlaps) && args.Count > arg0 && args[arg0].TypeInfo is QuantityType rarg
                && ReferenceEquals(rarg.Def, _quantityRangeDefinition) && rarg.Dimension != rq2.Dimension)
            {
                Err(at, $"cannot check overlap of incompatible physical dimensions: {Disp(rq2)} and {Disp(rarg)}");
            }
            return result;
        }

        return result;
    }

    private Multi AdjustUnitsPolySpecial(Node at, PolyType p, List<Expr> args, Multi result)
    {
        if (_quantitySeriesDefinition != null && ReferenceEquals(p, _unitsSeries))
        {
            if (args.Count >= 2 && TryResolveUnitArg(args[1], out PhysicalDimension dim))
                return new Multi(new QuantityType(_quantitySeriesDefinition, dim));
        }
        return result;
    }

    // string.format with a literal format: numeric directives need numeric arguments
    private void CheckFormat(List<Expr> args, bool isMethod)
    {
        int fi = isMethod ? -1 : 0;
        string? fmt = fi < 0 ? null : (fi < args.Count && args[fi] is StringExpr fs ? fs.Value : null);
        if (fmt == null) return;
        int ai = fi + 1;
        for (int i = 0; i < fmt.Length; i++)
        {
            if (fmt[i] != '%') continue;
            i++;
            if (i < fmt.Length && fmt[i] == '%') continue;
            while (i < fmt.Length && "-+ #0123456789.".IndexOf(fmt[i]) >= 0) i++;
            if (i >= fmt.Length) break;
            char c = fmt[i];
            if (ai < args.Count && "diucoxXaAeEfFgG".IndexOf(c) >= 0 && args[ai].TypeInfo is TType at
                && !(ai == args.Count - 1 && IsMultiExpr(args[ai])))
            {
                TType w = Widen(at);
                if (!IsNumeric(w) && !IsUnknown(w) && !IsNil(w) && w is not TypeVar && !(w is UnionType u && u.Members.All(IsNumeric)))
                    Err(args[ai], $"argument {ai + 1}: got {Disp(at)}, expected number");
            }
            ai++;
        }
    }

    private static bool ContainsUnbound(TType t, Dictionary<TypeVar, TType?> infer, int depth = 0)
    {
        if (depth > 20) return false;
        switch (t)
        {
            case TypeVar tv: return infer.TryGetValue(tv, out var b) && b == null;
            case ArrayType a: return ContainsUnbound(a.Elem, infer, depth + 1);
            case MapType m: return ContainsUnbound(m.Key, infer, depth + 1) || ContainsUnbound(m.Value, infer, depth + 1);
            case TupleType tu: return tu.Elems.Any(x => ContainsUnbound(x, infer, depth + 1));
            case UnionType u: return u.Members.Any(x => ContainsUnbound(x, infer, depth + 1));
            case InstType i: return i.Args.Any(x => ContainsUnbound(x, infer, depth + 1));
            case FuncType f:
                return f.Params.Any(x => ContainsUnbound(x, infer, depth + 1)) || f.Returns.Any(x => ContainsUnbound(x, infer, depth + 1))
                    || (f.VarArg != null && ContainsUnbound(f.VarArg, infer, depth + 1));
        }
        return false;
    }

    private static Dictionary<TypeVar, TType> Bound(Dictionary<TypeVar, TType?> infer, bool unboundToUnknown)
    {
        var map = new Dictionary<TypeVar, TType>();
        foreach (var kv in infer)
        {
            if (kv.Value != null) map[kv.Key] = kv.Value;
            else if (unboundToUnknown) map[kv.Key] = PrimType.Unknown;
        }
        return map;
    }

    // pcall(f, ...) / xpcall(f, h, ...): arguments of f are numbered as arguments of pcall
    private int _argOffset;

    /// <summary>Checks a call to a single function signature and returns its result types.</summary>
    private Multi Apply(Node at, FuncType f, List<Expr> args, TType? self, TType? expected = null)
    {
        int argOffset = _argOffset;
        _argOffset = 0;
        var infer = new Dictionary<TypeVar, TType?>();
        if (f.TypeParams != null) foreach (TypeVar tv in f.TypeParams) infer[tv] = null;
        // f<T>(...): the function's own parameters come before those of the record it belongs to
        if (at is CallExpr { TypeArgs: { } given0 } && f.TypeParams != null && given0.Count <= f.TypeParams.Count)
            for (int i = 0; i < given0.Count; i++) infer[f.TypeParams[i]] = ResolveType(given0[i], _scope);
        List<TType> ps = f.Params;
        int pi = 0;
        if (self != null)
        {
            if (ps.Count > 0)
            {
                if (!Assignable(self, ps[0], infer) && !IsUnknown(ps[0]) && !f.IsMethod)
                    Err(at, $"self: {Mismatch(self, Subst(ps[0], Bound(infer, false)))}");
                pi = 1;
            }
            else if (f.VarArg != null) Assignable(self, f.VarArg, infer);
        }
        bool openEnded = false;
        bool tooMany = false;
        bool argError = false; // like tl, report only the first mismatching argument of a call
        var emptyFix = new List<(VarInfo v, TType param)>();
        for (int ai = 0; ai < args.Count; ai++)
        {
            Expr arg = args[ai];
            int pidx = pi + ai;
            TType? pt = pidx < ps.Count ? ps[pidx] : f.VarArg;
            bool last = ai == args.Count - 1;
            if (last && IsMultiExpr(arg))
            {
                TType? want = pt == null || ContainsUnbound(pt, infer) ? null : Subst(pt, Bound(infer, true));
                Multi m = CheckMulti(arg, want);
                openEnded = true;
                if (pt == null && !(arg is VarargExpr) && m.Types.Count > 0 && !f.LaxArity) tooMany = true;
                for (int j = 0; j < m.Types.Count; j++)
                {
                    TType? ptj = pidx + j < ps.Count ? ps[pidx + j] : f.VarArg;
                    if (ptj == null) break;
                    if (!Assignable(m.Types[j], ptj, infer) && !argError)
                    {
                        argError = true;
                        Err(arg, $"argument {ai + j + 1 + argOffset}: {Mismatch(m.Types[j], Subst(ptj, Bound(infer, false)))}{TagNote(at)}");
                    }
                }
                continue;
            }
            if (pt == null)
            {
                CheckExpr(arg);
                tooMany = true;
                continue;
            }
            bool unbound = ContainsUnbound(pt, infer);
            TType? expectedArg = unbound && arg is not FunctionExpr && !(arg is TableExpr && pt is RecordType or InstType)
                ? null : Subst(pt, Bound(infer, true));
            TType atype = CheckExpr(arg, expectedArg);
            if (!Assignable(atype, pt, infer) && !argError)
            {
                argError = true;
                Err(arg, $"argument {ai + 1 + argOffset}: {Mismatch(atype, Subst(pt, Bound(infer, false)))}{TagNote(at)}");
            }
            if (atype is EmptyTableType && arg is NameExpr an && Look(_scope, an.Name) is { } av && av.Type is EmptyTableType)
                emptyFix.Add((av, pt));
        }
        int given = args.Count;
        int max = ps.Count - pi;
        int min = Math.Max(0, f.MinArgs - pi);
        if (!f.LaxArity && !argError)
        {
            if (tooMany && f.VarArg == null)
                Err(at, $"wrong number of arguments (given {given}, expects {ArityText(min, max)}){TagNote(at)}");
            else if (!openEnded && given < min)
                Err(at, $"wrong number of arguments (given {given}, expects {(f.VarArg != null ? $"at least {min}" : ArityText(min, max))}){TagNote(at)}");
        }
        foreach (var (v, param) in emptyFix)
        {
            if (v.Type is not EmptyTableType || ContainsUnbound(param, infer)) continue;
            TType t = Subst(param, Bound(infer, true));
            if ((t is ArrayType || t is MapType) && !ContainsUnknown(t)) v.Type = t;
        }
        if (expected != null && f.Returns.Count > 0 && ContainsUnbound(f.Returns[0], infer))
        {
            var retInfer = new Dictionary<TypeVar, TType?>(infer);
            if (Assignable(expected, f.Returns[0], retInfer))
            {
                foreach (var kv in retInfer)
                    if (infer[kv.Key] == null && kv.Value != null)
                        infer[kv.Key] = kv.Value;
            }
        }
        var map = Bound(infer, true);
        var res = new Multi { VarTail = f.RetVarArg };
        foreach (TType r in f.Returns) res.Types.Add(Subst(r, map));
        return res;
    }

    private static string TagNote(Node at) => at is CallExpr { IsTaggedTemplate: true }
        ? "; a template tag is called with (parts: List<string>, values: List<any>)" : "";

    private static string ArityText(int min, int max) =>
        min == max ? max.ToString() : $"at least {min} and at most {max}";
}
