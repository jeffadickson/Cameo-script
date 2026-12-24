using System.Text.Json;
using System.Text.Json.Nodes;
using Cameo.Runtime;
using Cameo.Runtime.Syntax;
using Cameo.Runtime.Types;

namespace Cameo;

/// <summary>
/// Canonical JSON AST serializer (<c>schema: "cameo.ast.v1"</c>) for cross-language consumers
/// (Rust <c>VeloFormal</c>, C++ <c>Cameo.Embed</c>, TypeScript <c>FieldworkPCB</c>) (CAMEO-HL-005).
/// Preserves 1-based <c>line</c>/<c>col</c> source spans, declaration <c>@attributes</c>,
/// and static type checker symbols/diagnostics.
/// </summary>
public static class CameoAstSerializer
{
    /// <summary>Canonical JSON AST schema identifier.</summary>
    public const string Schema = "cameo.ast.v1";

    private static readonly JsonSerializerOptions PrettyOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>Serializes a parsed Cameo chunk, diagnostics, and optional static symbols into canonical JSON.</summary>
    public static string SerializeToJson(
        string file,
        Chunk? chunk,
        IReadOnlyList<CameoDiagnostic> diagnostics,
        IReadOnlyList<SymbolDecl>? symbols = null)
    {
        var root = new JsonObject
        {
            ["schema"] = Schema,
            ["version"] = "Cameo 1.0",
            ["file"] = file,
            ["ok"] = !diagnostics.Any(d => !d.Warning),
        };

        var diagArr = new JsonArray();
        foreach (CameoDiagnostic d in diagnostics)
        {
            var dobj = new JsonObject
            {
                ["code"] = d.Code,
                ["message"] = d.Message,
                ["warning"] = d.Warning,
            };
            if (d.File != null) dobj["file"] = d.File;
            if (d.Line is { } l) dobj["line"] = l;
            if (d.Column is { } c) dobj["col"] = c;
            diagArr.Add(dobj);
        }
        root["diagnostics"] = diagArr;

        if (chunk != null)
        {
            root["body"] = SerializeBlock(chunk.Body);
            if (chunk.CameoExports is { Count: > 0 } exports)
            {
                var expArr = new JsonArray();
                foreach (CameoExportItem e in exports)
                {
                    expArr.Add(new JsonObject
                    {
                        ["name"] = e.Name,
                        ["hasRuntimeValue"] = e.HasRuntimeValue,
                        ["line"] = e.Line,
                        ["col"] = e.Col,
                    });
                }
                root["exports"] = expArr;
            }
        }

        if (symbols != null)
        {
            var symArr = new JsonArray();
            foreach (SymbolDecl s in symbols)
            {
                var sobj = new JsonObject
                {
                    ["name"] = s.Name,
                    ["kind"] = s.Kind,
                    ["line"] = s.Line,
                    ["col"] = s.Col,
                };
                if (s.Type != null) sobj["type"] = s.Type.Show();
                if (s.TypeDef != null) sobj["typeDef"] = s.TypeDef.Show();
                symArr.Add(sobj);
            }
            root["symbols"] = symArr;
        }

        return root.ToJsonString(PrettyOptions) + "\n";
    }

    private static JsonArray SerializeBlock(Block block)
    {
        var arr = new JsonArray();
        foreach (Stat s in block.Stats)
            arr.Add(SerializeStat(s));
        return arr;
    }

    private static JsonObject BaseNode(string kind, Node n) => new()
    {
        ["kind"] = kind,
        ["line"] = n.Line,
        ["col"] = n.Col,
    };

    private static void AttachAttributes(JsonObject obj, Stat s)
    {
        if (s.Attributes is not { Count: > 0 } attrs) return;
        var arr = new JsonArray();
        foreach (AttributeNode a in attrs)
        {
            var aobj = new JsonObject
            {
                ["name"] = a.Name,
                ["line"] = a.Line,
                ["col"] = a.Col,
            };
            if (a.Args.Count > 0)
            {
                var argArr = new JsonArray();
                foreach (AttributeArg arg in a.Args)
                {
                    var argObj = new JsonObject
                    {
                        ["value"] = SerializeExpr(arg.Value),
                        ["line"] = arg.Line,
                        ["col"] = arg.Col,
                    };
                    if (arg.Name != null) argObj["name"] = arg.Name;
                    argArr.Add(argObj);
                }
                aobj["args"] = argArr;
            }
            arr.Add(aobj);
        }
        obj["attributes"] = arr;
    }

    private static JsonObject SerializeStat(Stat s)
    {
        JsonObject obj = s switch
        {
            LocalStat ls => SerializeLocal(ls),
            GlobalStat gs => SerializeGlobal(gs),
            AssignStat asg => SerializeAssign(asg),
            CallStat cs => SerializeCallStat(cs),
            ReturnStat rs => SerializeReturn(rs),
            FunctionStat fd => SerializeFuncDecl(fd),
            LocalFunctionStat lfd => SerializeLocalFuncDecl(lfd),
            GlobalFunctionStat gfd => SerializeGlobalFuncDecl(gfd),
            TypeDeclStat td => SerializeTypeDecl(td),
            IfStat ifs => SerializeIf(ifs),
            WhileStat ws => SerializeWhile(ws),
            ForNumStat nf => SerializeNumericFor(nf),
            ForInStat gf => SerializeGenericFor(gf),
            DoStat ds => SerializeDo(ds),
            DeferStat df => SerializeDefer(df),
            BreakStat bs => SerializeJumpStat("BreakStat", bs, bs.Label),
            ContinueStat cnt => SerializeJumpStat("ContinueStat", cnt, cnt.Label),
            _ => BaseNode(s.GetType().Name, s),
        };
        AttachAttributes(obj, s);
        return obj;
    }

    private static JsonObject SerializeLocal(LocalStat ls)
    {
        var obj = BaseNode("LocalStat", ls);
        var names = new JsonArray();
        foreach (AttribName n in ls.Names)
        {
            var no = new JsonObject { ["name"] = n.Name, ["isLet"] = n.IsCameoLet };
            if (n.Attrib != null) no["attrib"] = n.Attrib;
            names.Add(no);
        }
        obj["names"] = names;
        if (ls.Types is { Count: > 0 })
        {
            var tys = new JsonArray();
            foreach (TypeNode t in ls.Types) tys.Add(SerializeType(t));
            obj["types"] = tys;
        }
        if (ls.Values.Count > 0)
        {
            var vals = new JsonArray();
            foreach (Expr v in ls.Values) vals.Add(SerializeExpr(v));
            obj["values"] = vals;
        }
        return obj;
    }

    private static JsonObject SerializeGlobal(GlobalStat gs)
    {
        var obj = BaseNode("GlobalStat", gs);
        var names = new JsonArray();
        foreach (AttribName n in gs.Names) names.Add(n.Name);
        obj["names"] = names;
        if (gs.Types is { Count: > 0 })
        {
            var tys = new JsonArray();
            foreach (TypeNode t in gs.Types) tys.Add(SerializeType(t));
            obj["types"] = tys;
        }
        if (gs.Values.Count > 0)
        {
            var vals = new JsonArray();
            foreach (Expr v in gs.Values) vals.Add(SerializeExpr(v));
            obj["values"] = vals;
        }
        return obj;
    }

    private static JsonObject SerializeAssign(AssignStat a)
    {
        var obj = BaseNode("AssignStat", a);
        var targets = new JsonArray();
        foreach (Expr t in a.Targets) targets.Add(SerializeExpr(t));
        obj["targets"] = targets;
        var vals = new JsonArray();
        foreach (Expr v in a.Values) vals.Add(SerializeExpr(v));
        obj["values"] = vals;
        return obj;
    }

    private static JsonObject SerializeCallStat(CallStat cs)
    {
        var obj = BaseNode("CallStat", cs);
        obj["call"] = SerializeExpr(cs.Call);
        return obj;
    }

    private static JsonObject SerializeReturn(ReturnStat rs)
    {
        var obj = BaseNode("ReturnStat", rs);
        var vals = new JsonArray();
        foreach (Expr v in rs.Values) vals.Add(SerializeExpr(v));
        obj["values"] = vals;
        return obj;
    }

    private static JsonObject SerializeFuncDecl(FunctionStat fd)
    {
        var obj = BaseNode("FunctionStat", fd);
        obj["name"] = fd.Path.Count > 0 ? fd.Root.Name + "." + string.Join(".", fd.Path) : fd.Root.Name;
        obj["isMethod"] = fd.IsMethod;
        obj["body"] = SerializeFuncBody(fd.Body);
        return obj;
    }

    private static JsonObject SerializeLocalFuncDecl(LocalFunctionStat fd)
    {
        var obj = BaseNode("LocalFunctionStat", fd);
        obj["name"] = fd.Name.Name;
        obj["body"] = SerializeFuncBody(fd.Body);
        return obj;
    }

    private static JsonObject SerializeGlobalFuncDecl(GlobalFunctionStat fd)
    {
        var obj = BaseNode("GlobalFunctionStat", fd);
        obj["name"] = fd.Name;
        obj["body"] = SerializeFuncBody(fd.Body);
        return obj;
    }

    private static JsonObject SerializeTypeDecl(TypeDeclStat td)
    {
        var obj = BaseNode("TypeDeclStat", td);
        obj["name"] = td.Name.Name;
        obj["isGlobal"] = td.IsGlobal;
        if (td.IsDistinct) obj["isDistinct"] = true;
        if (td.Def != null) obj["type"] = SerializeType(td.Def);
        return obj;
    }

    private static JsonObject SerializeIf(IfStat ifs)
    {
        var obj = BaseNode("IfStat", ifs);
        var branches = new JsonArray();
        foreach (var (cond, body) in ifs.Clauses)
        {
            branches.Add(new JsonObject
            {
                ["cond"] = SerializeExpr(cond),
                ["body"] = SerializeBlock(body),
            });
        }
        obj["branches"] = branches;
        if (ifs.Else != null) obj["else"] = SerializeBlock(ifs.Else);
        return obj;
    }

    private static JsonObject SerializeWhile(WhileStat ws)
    {
        var obj = BaseNode("WhileStat", ws);
        obj["cond"] = SerializeExpr(ws.Cond);
        obj["body"] = SerializeBlock(ws.Body);
        return obj;
    }

    private static JsonObject SerializeNumericFor(ForNumStat nf)
    {
        var obj = BaseNode("ForNumStat", nf);
        obj["var"] = nf.Var.Name;
        obj["start"] = SerializeExpr(nf.Start);
        obj["limit"] = SerializeExpr(nf.Limit);
        if (nf.Step != null) obj["step"] = SerializeExpr(nf.Step);
        obj["body"] = SerializeBlock(nf.Body);
        return obj;
    }

    private static JsonObject SerializeGenericFor(ForInStat gf)
    {
        var obj = BaseNode("ForInStat", gf);
        var vars = new JsonArray();
        foreach (AttribName v in gf.Names) vars.Add(v.Name);
        obj["vars"] = vars;
        var iters = new JsonArray();
        foreach (Expr e in gf.Exprs) iters.Add(SerializeExpr(e));
        obj["iterators"] = iters;
        obj["body"] = SerializeBlock(gf.Body);
        return obj;
    }

    private static JsonObject SerializeDo(DoStat ds)
    {
        var obj = BaseNode("DoStat", ds);
        obj["body"] = SerializeBlock(ds.Body);
        return obj;
    }

    private static JsonObject SerializeDefer(DeferStat df)
    {
        var obj = BaseNode("DeferStat", df);
        obj["isBlock"] = df.IsBlock;
        obj["body"] = SerializeBlock(df.Body);
        return obj;
    }

    private static JsonObject SerializeJumpStat(string kind, Node n, string? label)
    {
        var obj = BaseNode(kind, n);
        if (label != null) obj["label"] = label;
        return obj;
    }

    private static JsonObject SerializeFuncBody(FunctionBody fb)
    {
        var obj = BaseNode("FunctionBody", fb);
        var prms = new JsonArray();
        foreach (Param p in fb.Params)
        {
            var po = new JsonObject { ["name"] = p.Name, ["optional"] = p.Optional };
            if (p.Type != null) po["type"] = SerializeType(p.Type);
            if (p.Default != null) po["default"] = SerializeExpr(p.Default);
            prms.Add(po);
        }
        obj["params"] = prms;
        if (fb.Returns is { Count: > 0 })
        {
            var rets = new JsonArray();
            foreach (TypeNode r in fb.Returns) rets.Add(SerializeType(r));
            obj["returns"] = rets;
        }
        obj["body"] = SerializeBlock(fb.Body);
        return obj;
    }

    private static JsonObject SerializeExpr(Expr e)
    {
        JsonObject obj = e switch
        {
            NilExpr => BaseNode("NilExpr", e),
            BoolExpr be => new JsonObject { ["kind"] = "BoolExpr", ["value"] = be.Value, ["line"] = e.Line, ["col"] = e.Col },
            NumberExpr ne => new JsonObject
            {
                ["kind"] = "NumberExpr",
                ["isFloat"] = !ne.IsInteger,
                ["value"] = ne.IsInteger ? JsonValue.Create(ne.IntValue) : JsonValue.Create(ne.FloatValue),
                ["line"] = e.Line,
                ["col"] = e.Col,
            },
            StringExpr se => new JsonObject { ["kind"] = "StringExpr", ["value"] = se.Value, ["line"] = e.Line, ["col"] = e.Col },
            NameExpr nm => new JsonObject { ["kind"] = "NameExpr", ["name"] = nm.Name, ["line"] = e.Line, ["col"] = e.Col },
            BinaryExpr bi => new JsonObject
            {
                ["kind"] = "BinaryExpr",
                ["op"] = bi.Op.ToString(),
                ["left"] = SerializeExpr(bi.Left),
                ["right"] = SerializeExpr(bi.Right),
                ["line"] = e.Line,
                ["col"] = e.Col,
            },
            UnaryExpr un => new JsonObject
            {
                ["kind"] = "UnaryExpr",
                ["op"] = un.Op.ToString(),
                ["operand"] = SerializeExpr(un.Operand),
                ["line"] = e.Line,
                ["col"] = e.Col,
            },
            CallExpr ce => SerializeCallExpr(ce),
            MethodCallExpr mc => SerializeMethodCall(mc),
            IndexExpr ix => new JsonObject
            {
                ["kind"] = "IndexExpr",
                ["object"] = SerializeExpr(ix.Object),
                ["key"] = SerializeExpr(ix.Key),
                ["isDot"] = ix.IsDot,
                ["line"] = e.Line,
                ["col"] = e.Col,
            },
            FunctionExpr fe => new JsonObject
            {
                ["kind"] = "FunctionExpr",
                ["body"] = SerializeFuncBody(fe.Body),
                ["line"] = e.Line,
                ["col"] = e.Col,
            },
            CastExpr ca => new JsonObject
            {
                ["kind"] = "CastExpr",
                ["expr"] = SerializeExpr(ca.Inner),
                ["target"] = ca.Types.Count > 0 ? SerializeType(ca.Types[0]) : null,
                ["line"] = e.Line,
                ["col"] = e.Col,
            },
            ParenExpr pe => SerializeExpr(pe.Inner),
            _ => BaseNode(e.GetType().Name, e),
        };
        if (e.TypeInfo is TType tt) obj["inferredType"] = tt.Show();
        return obj;
    }

    private static JsonObject SerializeCallExpr(CallExpr ce)
    {
        var obj = BaseNode("CallExpr", ce);
        obj["callee"] = SerializeExpr(ce.Callee);
        var args = new JsonArray();
        for (int i = 0; i < ce.Args.Count; i++)
        {
            var ao = SerializeExpr(ce.Args[i]);
            if (ce.ArgNames != null && i < ce.ArgNames.Count && ce.ArgNames[i] is { } an)
                ao["argName"] = an;
            args.Add(ao);
        }
        obj["args"] = args;
        if (ce.IsTaggedTemplate)
        {
            // List literals serialize without their items, so spell the template out.
            obj["template"] = new JsonObject
            {
                ["parts"] = new JsonArray([.. ((CameoListExpr)ce.Args[0]).Items.Select(SerializeExpr)]),
                ["values"] = new JsonArray([.. ((CameoListExpr)ce.Args[1]).Items.Select(SerializeExpr)]),
            };
        }
        return obj;
    }

    private static JsonObject SerializeMethodCall(MethodCallExpr mc)
    {
        var obj = BaseNode("MethodCallExpr", mc);
        obj["object"] = SerializeExpr(mc.Object);
        obj["method"] = mc.Name;
        var args = new JsonArray();
        foreach (Expr a in mc.Args) args.Add(SerializeExpr(a));
        obj["args"] = args;
        return obj;
    }

    private static JsonObject SerializeType(TypeNode t) => t switch
    {
        NameTypeNode nt => SerializeNameType(nt),
        IntLitTypeNode il => new JsonObject { ["kind"] = "IntLitType", ["value"] = il.Value, ["line"] = t.Line, ["col"] = t.Col },
        StringLitTypeNode sl => new JsonObject { ["kind"] = "StringLitType", ["value"] = sl.Value, ["line"] = t.Line, ["col"] = t.Col },
        ArrayTypeNode at => new JsonObject { ["kind"] = "ArrayType", ["element"] = SerializeType(at.Element), ["line"] = t.Line, ["col"] = t.Col },
        MapTypeNode mt => new JsonObject { ["kind"] = "MapType", ["key"] = SerializeType(mt.Key), ["value"] = SerializeType(mt.Value), ["line"] = t.Line, ["col"] = t.Col },
        UnionTypeNode ut => SerializeUnionType(ut),
        _ => BaseNode(t.GetType().Name, t),
    };

    private static JsonObject SerializeNameType(NameTypeNode nt)
    {
        var obj = BaseNode("NameType", nt);
        obj["name"] = nt.FullName;
        if (nt.TypeArgs is { Count: > 0 })
        {
            var args = new JsonArray();
            foreach (TypeNode a in nt.TypeArgs) args.Add(SerializeType(a));
            obj["typeArgs"] = args;
        }
        return obj;
    }

    private static JsonObject SerializeUnionType(UnionTypeNode ut)
    {
        var obj = BaseNode("UnionType", ut);
        var members = new JsonArray();
        foreach (TypeNode m in ut.Members) members.Add(SerializeType(m));
        obj["members"] = members;
        return obj;
    }
}
