//! Canonical `cameo.ast.v1` AST definitions and deterministic JSON serialization
//! synchronized with `src/Cameo/CameoAstSerializer.cs`.

use crate::json::JsonValue;

pub const SCHEMA: &str = "cameo.ast.v1";
pub const VERSION: &str = "Cameo 1.0";

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Span {
    pub line: usize,
    pub col: usize,
}

#[derive(Debug, Clone, PartialEq)]
pub struct AstDocument {
    pub schema: String,
    pub version: String,
    pub file: String,
    pub ok: bool,
    pub diagnostics: Vec<Diagnostic>,
    pub body: Option<Vec<Stat>>,
    pub exports: Vec<ExportItem>,
    pub symbols: Option<Vec<SymbolDecl>>,
}

#[derive(Debug, Clone, PartialEq)]
pub struct Diagnostic {
    pub code: String,
    pub message: String,
    pub warning: bool,
    pub file: Option<String>,
    pub line: Option<usize>,
    pub col: Option<usize>,
}

#[derive(Debug, Clone, PartialEq)]
pub struct ExportItem {
    pub name: String,
    pub has_runtime_value: bool,
    pub span: Span,
}

#[derive(Debug, Clone, PartialEq)]
pub struct SymbolDecl {
    pub name: String,
    pub kind: String,
    pub span: Span,
    pub ty: Option<String>,
    pub type_def: Option<String>,
}

#[derive(Debug, Clone, PartialEq)]
pub struct AttributeNode {
    pub name: String,
    pub args: Vec<AttributeArg>,
    pub span: Span,
}

#[derive(Debug, Clone, PartialEq)]
pub struct AttributeArg {
    pub name: Option<String>,
    pub value: Expr,
    pub span: Span,
}

#[derive(Debug, Clone, PartialEq)]
pub struct LocalName {
    pub name: String,
    pub is_let: bool,
    pub attrib: Option<String>,
}

#[derive(Debug, Clone, PartialEq)]
pub struct Param {
    pub name: String,
    pub optional: bool,
    pub ty: Option<TypeNode>,
    pub default: Option<Expr>,
}

#[derive(Debug, Clone, PartialEq)]
pub struct FunctionBody {
    pub params: Vec<Param>,
    pub returns: Vec<TypeNode>,
    pub body: Vec<Stat>,
    pub span: Span,
}

#[derive(Debug, Clone, PartialEq)]
pub struct IfBranch {
    pub cond: Expr,
    pub body: Vec<Stat>,
}

#[derive(Debug, Clone, PartialEq)]
pub struct Stat {
    pub kind: StatKind,
    pub span: Span,
    pub attributes: Vec<AttributeNode>,
}

#[derive(Debug, Clone, PartialEq)]
pub enum StatKind {
    Local {
        names: Vec<LocalName>,
        types: Vec<TypeNode>,
        values: Vec<Expr>,
    },
    Global {
        names: Vec<String>,
        types: Vec<TypeNode>,
        values: Vec<Expr>,
    },
    Assign {
        targets: Vec<Expr>,
        values: Vec<Expr>,
    },
    Call {
        call: Expr,
    },
    Return {
        values: Vec<Expr>,
    },
    Function {
        name: String,
        is_method: bool,
        body: FunctionBody,
    },
    LocalFunction {
        name: String,
        body: FunctionBody,
    },
    GlobalFunction {
        name: String,
        body: FunctionBody,
    },
    TypeDecl {
        name: String,
        is_global: bool,
        is_distinct: bool,
        ty: Option<TypeNode>,
    },
    If {
        branches: Vec<IfBranch>,
        else_body: Option<Vec<Stat>>,
    },
    While {
        cond: Expr,
        body: Vec<Stat>,
    },
    ForNum {
        var: String,
        start: Expr,
        limit: Expr,
        step: Option<Expr>,
        body: Vec<Stat>,
    },
    ForIn {
        vars: Vec<String>,
        iterators: Vec<Expr>,
        body: Vec<Stat>,
    },
    Do {
        body: Vec<Stat>,
    },
    Defer {
        is_block: bool,
        body: Vec<Stat>,
    },
    Break {
        label: Option<String>,
    },
    Continue {
        label: Option<String>,
    },
    Other(String),
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum BinaryOp {
    Add, Sub, Mul, Div, IDiv, Mod, Pow, Concat,
    Eq, Ne, Lt, Le, Gt, Ge, In, NotIn,
    And, Or, Coalesce,
    BAnd, BOr, BXor, Shl, Shr, AShr,
}

impl BinaryOp {
    pub fn as_str(self) -> &'static str {
        match self {
            BinaryOp::Add => "Add",
            BinaryOp::Sub => "Sub",
            BinaryOp::Mul => "Mul",
            BinaryOp::Div => "Div",
            BinaryOp::IDiv => "IDiv",
            BinaryOp::Mod => "Mod",
            BinaryOp::Pow => "Pow",
            BinaryOp::Concat => "Concat",
            BinaryOp::Eq => "Eq",
            BinaryOp::Ne => "Ne",
            BinaryOp::Lt => "Lt",
            BinaryOp::Le => "Le",
            BinaryOp::Gt => "Gt",
            BinaryOp::Ge => "Ge",
            BinaryOp::In => "In",
            BinaryOp::NotIn => "NotIn",
            BinaryOp::And => "And",
            BinaryOp::Or => "Or",
            BinaryOp::Coalesce => "Coalesce",
            BinaryOp::BAnd => "BAnd",
            BinaryOp::BOr => "BOr",
            BinaryOp::BXor => "BXor",
            BinaryOp::Shl => "Shl",
            BinaryOp::Shr => "Shr",
            BinaryOp::AShr => "AShr",
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum UnaryOp {
    Neg,
    Not,
    Len,
    BNot,
}

impl UnaryOp {
    pub fn as_str(self) -> &'static str {
        match self {
            UnaryOp::Neg => "Neg",
            UnaryOp::Not => "Not",
            UnaryOp::Len => "Len",
            UnaryOp::BNot => "BNot",
        }
    }
}

#[derive(Debug, Clone, PartialEq)]
pub struct CallArg {
    pub name: Option<String>,
    pub expr: Expr,
}

#[derive(Debug, Clone, PartialEq)]
pub struct Expr {
    pub kind: ExprKind,
    pub span: Span,
    pub inferred_type: Option<String>,
}

#[derive(Debug, Clone, PartialEq)]
pub enum ExprKind {
    Nil,
    Bool(bool),
    Int(i64),
    Float(f64),
    String(String),
    Name(String),
    Binary {
        op: BinaryOp,
        left: Box<Expr>,
        right: Box<Expr>,
    },
    Unary {
        op: UnaryOp,
        operand: Box<Expr>,
    },
    Call {
        callee: Box<Expr>,
        args: Vec<CallArg>,
    },
    /// `tag$"..."`: a call of `tag` with the list of N+1 static parts and the list of N values.
    TaggedTemplate {
        tag: Box<Expr>,
        parts: Vec<Expr>,
        values: Vec<Expr>,
    },
    MethodCall {
        object: Box<Expr>,
        method: String,
        args: Vec<Expr>,
    },
    Index {
        object: Box<Expr>,
        key: Box<Expr>,
        is_dot: bool,
    },
    Function(Box<FunctionBody>),
    Cast {
        expr: Box<Expr>,
        target: Option<TypeNode>,
    },
    Other(String),
}

#[derive(Debug, Clone, PartialEq)]
pub struct TypeNode {
    pub kind: TypeKind,
    pub span: Span,
}

#[derive(Debug, Clone, PartialEq)]
pub enum TypeKind {
    Name {
        name: String,
        type_args: Vec<TypeNode>,
    },
    IntLit(i64),
    StringLit(String),
    Array(Box<TypeNode>),
    Map {
        key: Box<TypeNode>,
        value: Box<TypeNode>,
    },
    Union(Vec<TypeNode>),
    Other(String),
}

impl AstDocument {
    pub fn to_json(&self) -> JsonValue {
        let mut root = JsonValue::object();
        root.insert("schema", JsonValue::Str(self.schema.clone()));
        root.insert("version", JsonValue::Str(self.version.clone()));
        root.insert("file", JsonValue::Str(self.file.clone()));
        root.insert("ok", JsonValue::Bool(self.ok));

        let diags = self.diagnostics.iter().map(|d| {
            let mut o = JsonValue::object();
            o.insert("code", JsonValue::Str(d.code.clone()));
            o.insert("message", JsonValue::Str(d.message.clone()));
            o.insert("warning", JsonValue::Bool(d.warning));
            if let Some(f) = &d.file {
                o.insert("file", JsonValue::Str(f.clone()));
            }
            if let Some(l) = d.line {
                o.insert("line", JsonValue::Int(l as i64));
            }
            if let Some(c) = d.col {
                o.insert("col", JsonValue::Int(c as i64));
            }
            o
        }).collect();
        root.insert("diagnostics", JsonValue::Array(diags));

        if let Some(body) = &self.body {
            root.insert("body", serialize_block(body));
            if !self.exports.is_empty() {
                let exps = self.exports.iter().map(|e| {
                    let mut o = JsonValue::object();
                    o.insert("name", JsonValue::Str(e.name.clone()));
                    o.insert("hasRuntimeValue", JsonValue::Bool(e.has_runtime_value));
                    o.insert("line", JsonValue::Int(e.span.line as i64));
                    o.insert("col", JsonValue::Int(e.span.col as i64));
                    o
                }).collect();
                root.insert("exports", JsonValue::Array(exps));
            }
        }

        if let Some(syms) = &self.symbols {
            let arr = syms.iter().map(|s| {
                let mut o = JsonValue::object();
                o.insert("name", JsonValue::Str(s.name.clone()));
                o.insert("kind", JsonValue::Str(s.kind.clone()));
                o.insert("line", JsonValue::Int(s.span.line as i64));
                o.insert("col", JsonValue::Int(s.span.col as i64));
                if let Some(t) = &s.ty {
                    o.insert("type", JsonValue::Str(t.clone()));
                }
                if let Some(td) = &s.type_def {
                    o.insert("typeDef", JsonValue::Str(td.clone()));
                }
                o
            }).collect();
            root.insert("symbols", JsonValue::Array(arr));
        }

        root
    }

    pub fn to_json_string(&self) -> String {
        self.to_json().to_pretty_string()
    }
}

fn base_node(kind: &str, span: Span) -> JsonValue {
    let mut o = JsonValue::object();
    o.insert("kind", JsonValue::Str(kind.to_string()));
    o.insert("line", JsonValue::Int(span.line as i64));
    o.insert("col", JsonValue::Int(span.col as i64));
    o
}

fn serialize_block(stats: &[Stat]) -> JsonValue {
    JsonValue::Array(stats.iter().map(serialize_stat).collect())
}

fn serialize_stat(s: &Stat) -> JsonValue {
    let mut obj = match &s.kind {
        StatKind::Local { names, types, values } => {
            let mut o = base_node("LocalStat", s.span);
            let ns = names.iter().map(|n| {
                let mut no = JsonValue::object();
                no.insert("name", JsonValue::Str(n.name.clone()));
                no.insert("isLet", JsonValue::Bool(n.is_let));
                if let Some(a) = &n.attrib {
                    no.insert("attrib", JsonValue::Str(a.clone()));
                }
                no
            }).collect();
            o.insert("names", JsonValue::Array(ns));
            if !types.is_empty() {
                o.insert("types", JsonValue::Array(types.iter().map(serialize_type).collect()));
            }
            if !values.is_empty() {
                o.insert("values", JsonValue::Array(values.iter().map(serialize_expr).collect()));
            }
            o
        }
        StatKind::Global { names, types, values } => {
            let mut o = base_node("GlobalStat", s.span);
            o.insert("names", JsonValue::Array(names.iter().cloned().map(JsonValue::Str).collect()));
            if !types.is_empty() {
                o.insert("types", JsonValue::Array(types.iter().map(serialize_type).collect()));
            }
            if !values.is_empty() {
                o.insert("values", JsonValue::Array(values.iter().map(serialize_expr).collect()));
            }
            o
        }
        StatKind::Assign { targets, values } => {
            let mut o = base_node("AssignStat", s.span);
            o.insert("targets", JsonValue::Array(targets.iter().map(serialize_expr).collect()));
            o.insert("values", JsonValue::Array(values.iter().map(serialize_expr).collect()));
            o
        }
        StatKind::Call { call } => {
            let mut o = base_node("CallStat", s.span);
            o.insert("call", serialize_expr(call));
            o
        }
        StatKind::Return { values } => {
            let mut o = base_node("ReturnStat", s.span);
            o.insert("values", JsonValue::Array(values.iter().map(serialize_expr).collect()));
            o
        }
        StatKind::Function { name, is_method, body } => {
            let mut o = base_node("FunctionStat", s.span);
            o.insert("name", JsonValue::Str(name.clone()));
            o.insert("isMethod", JsonValue::Bool(*is_method));
            o.insert("body", serialize_func_body(body));
            o
        }
        StatKind::LocalFunction { name, body } => {
            let mut o = base_node("LocalFunctionStat", s.span);
            o.insert("name", JsonValue::Str(name.clone()));
            o.insert("body", serialize_func_body(body));
            o
        }
        StatKind::GlobalFunction { name, body } => {
            let mut o = base_node("GlobalFunctionStat", s.span);
            o.insert("name", JsonValue::Str(name.clone()));
            o.insert("body", serialize_func_body(body));
            o
        }
        StatKind::TypeDecl { name, is_global, is_distinct, ty } => {
            let mut o = base_node("TypeDeclStat", s.span);
            o.insert("name", JsonValue::Str(name.clone()));
            o.insert("isGlobal", JsonValue::Bool(*is_global));
            if *is_distinct {
                o.insert("isDistinct", JsonValue::Bool(true));
            }
            if let Some(t) = ty {
                o.insert("type", serialize_type(t));
            }
            o
        }
        StatKind::If { branches, else_body } => {
            let mut o = base_node("IfStat", s.span);
            let bs = branches.iter().map(|b| {
                let mut bo = JsonValue::object();
                bo.insert("cond", serialize_expr(&b.cond));
                bo.insert("body", serialize_block(&b.body));
                bo
            }).collect();
            o.insert("branches", JsonValue::Array(bs));
            if let Some(eb) = else_body {
                o.insert("else", serialize_block(eb));
            }
            o
        }
        StatKind::While { cond, body } => {
            let mut o = base_node("WhileStat", s.span);
            o.insert("cond", serialize_expr(cond));
            o.insert("body", serialize_block(body));
            o
        }
        StatKind::ForNum { var, start, limit, step, body } => {
            let mut o = base_node("ForNumStat", s.span);
            o.insert("var", JsonValue::Str(var.clone()));
            o.insert("start", serialize_expr(start));
            o.insert("limit", serialize_expr(limit));
            if let Some(st) = step {
                o.insert("step", serialize_expr(st));
            }
            o.insert("body", serialize_block(body));
            o
        }
        StatKind::ForIn { vars, iterators, body } => {
            let mut o = base_node("ForInStat", s.span);
            o.insert("vars", JsonValue::Array(vars.iter().cloned().map(JsonValue::Str).collect()));
            o.insert("iterators", JsonValue::Array(iterators.iter().map(serialize_expr).collect()));
            o.insert("body", serialize_block(body));
            o
        }
        StatKind::Do { body } => {
            let mut o = base_node("DoStat", s.span);
            o.insert("body", serialize_block(body));
            o
        }
        StatKind::Defer { is_block, body } => {
            let mut o = base_node("DeferStat", s.span);
            o.insert("isBlock", JsonValue::Bool(*is_block));
            o.insert("body", serialize_block(body));
            o
        }
        StatKind::Break { label } => {
            let mut o = base_node("BreakStat", s.span);
            if let Some(l) = label {
                o.insert("label", JsonValue::Str(l.clone()));
            }
            o
        }
        StatKind::Continue { label } => {
            let mut o = base_node("ContinueStat", s.span);
            if let Some(l) = label {
                o.insert("label", JsonValue::Str(l.clone()));
            }
            o
        }
        StatKind::Other(k) => base_node(k, s.span),
    };

    if !s.attributes.is_empty() {
        let attrs = s.attributes.iter().map(|a| {
            let mut ao = JsonValue::object();
            ao.insert("name", JsonValue::Str(a.name.clone()));
            ao.insert("line", JsonValue::Int(a.span.line as i64));
            ao.insert("col", JsonValue::Int(a.span.col as i64));
            if !a.args.is_empty() {
                let args = a.args.iter().map(|arg| {
                    let mut ago = JsonValue::object();
                    ago.insert("value", serialize_expr(&arg.value));
                    ago.insert("line", JsonValue::Int(arg.span.line as i64));
                    ago.insert("col", JsonValue::Int(arg.span.col as i64));
                    if let Some(n) = &arg.name {
                        ago.insert("name", JsonValue::Str(n.clone()));
                    }
                    ago
                }).collect();
                ao.insert("args", JsonValue::Array(args));
            }
            ao
        }).collect();
        obj.insert("attributes", JsonValue::Array(attrs));
    }
    obj
}

fn serialize_func_body(fb: &FunctionBody) -> JsonValue {
    let mut o = base_node("FunctionBody", fb.span);
    let prms = fb.params.iter().map(|p| {
        let mut po = JsonValue::object();
        po.insert("name", JsonValue::Str(p.name.clone()));
        po.insert("optional", JsonValue::Bool(p.optional));
        if let Some(t) = &p.ty {
            po.insert("type", serialize_type(t));
        }
        if let Some(d) = &p.default {
            po.insert("default", serialize_expr(d));
        }
        po
    }).collect();
    o.insert("params", JsonValue::Array(prms));
    if !fb.returns.is_empty() {
        o.insert("returns", JsonValue::Array(fb.returns.iter().map(serialize_type).collect()));
    }
    o.insert("body", serialize_block(&fb.body));
    o
}

fn serialize_expr(e: &Expr) -> JsonValue {
    let mut o = match &e.kind {
        ExprKind::Nil => base_node("NilExpr", e.span),
        ExprKind::Bool(b) => {
            let mut o = JsonValue::object();
            o.insert("kind", JsonValue::Str("BoolExpr".into()));
            o.insert("value", JsonValue::Bool(*b));
            o.insert("line", JsonValue::Int(e.span.line as i64));
            o.insert("col", JsonValue::Int(e.span.col as i64));
            o
        }
        ExprKind::Int(i) => {
            let mut o = JsonValue::object();
            o.insert("kind", JsonValue::Str("NumberExpr".into()));
            o.insert("isFloat", JsonValue::Bool(false));
            o.insert("value", JsonValue::Int(*i));
            o.insert("line", JsonValue::Int(e.span.line as i64));
            o.insert("col", JsonValue::Int(e.span.col as i64));
            o
        }
        ExprKind::Float(f) => {
            let mut o = JsonValue::object();
            o.insert("kind", JsonValue::Str("NumberExpr".into()));
            o.insert("isFloat", JsonValue::Bool(true));
            o.insert("value", JsonValue::Float(*f));
            o.insert("line", JsonValue::Int(e.span.line as i64));
            o.insert("col", JsonValue::Int(e.span.col as i64));
            o
        }
        ExprKind::String(s) => {
            let mut o = JsonValue::object();
            o.insert("kind", JsonValue::Str("StringExpr".into()));
            o.insert("value", JsonValue::Str(s.clone()));
            o.insert("line", JsonValue::Int(e.span.line as i64));
            o.insert("col", JsonValue::Int(e.span.col as i64));
            o
        }
        ExprKind::Name(n) => {
            let mut o = JsonValue::object();
            o.insert("kind", JsonValue::Str("NameExpr".into()));
            o.insert("name", JsonValue::Str(n.clone()));
            o.insert("line", JsonValue::Int(e.span.line as i64));
            o.insert("col", JsonValue::Int(e.span.col as i64));
            o
        }
        ExprKind::Binary { op, left, right } => {
            let mut o = JsonValue::object();
            o.insert("kind", JsonValue::Str("BinaryExpr".into()));
            o.insert("op", JsonValue::Str(op.as_str().into()));
            o.insert("left", serialize_expr(left));
            o.insert("right", serialize_expr(right));
            o.insert("line", JsonValue::Int(e.span.line as i64));
            o.insert("col", JsonValue::Int(e.span.col as i64));
            o
        }
        ExprKind::Unary { op, operand } => {
            let mut o = JsonValue::object();
            o.insert("kind", JsonValue::Str("UnaryExpr".into()));
            o.insert("op", JsonValue::Str(op.as_str().into()));
            o.insert("operand", serialize_expr(operand));
            o.insert("line", JsonValue::Int(e.span.line as i64));
            o.insert("col", JsonValue::Int(e.span.col as i64));
            o
        }
        ExprKind::Call { callee, args } => {
            let mut o = base_node("CallExpr", e.span);
            o.insert("callee", serialize_expr(callee));
            let serialized_args = args.iter().map(|a| {
                let mut ao = serialize_expr(&a.expr);
                if let Some(an) = &a.name {
                    ao.insert("argName", JsonValue::Str(an.clone()));
                }
                ao
            }).collect();
            o.insert("args", JsonValue::Array(serialized_args));
            o
        }
        ExprKind::TaggedTemplate { tag, parts, values } => {
            let mut o = base_node("CallExpr", e.span);
            o.insert("callee", serialize_expr(tag));
            let list = || base_node("CameoListExpr", e.span);
            o.insert("args", JsonValue::Array(vec![list(), list()]));
            let mut template = JsonValue::object();
            template.insert("parts", JsonValue::Array(parts.iter().map(serialize_expr).collect()));
            template.insert("values", JsonValue::Array(values.iter().map(serialize_expr).collect()));
            o.insert("template", template);
            o
        }
        ExprKind::MethodCall { object, method, args } => {
            let mut o = base_node("MethodCallExpr", e.span);
            o.insert("object", serialize_expr(object));
            o.insert("method", JsonValue::Str(method.clone()));
            o.insert("args", JsonValue::Array(args.iter().map(serialize_expr).collect()));
            o
        }
        ExprKind::Index { object, key, is_dot } => {
            let mut o = JsonValue::object();
            o.insert("kind", JsonValue::Str("IndexExpr".into()));
            o.insert("object", serialize_expr(object));
            o.insert("key", serialize_expr(key));
            o.insert("isDot", JsonValue::Bool(*is_dot));
            o.insert("line", JsonValue::Int(e.span.line as i64));
            o.insert("col", JsonValue::Int(e.span.col as i64));
            o
        }
        ExprKind::Function(fb) => {
            let mut o = JsonValue::object();
            o.insert("kind", JsonValue::Str("FunctionExpr".into()));
            o.insert("body", serialize_func_body(fb));
            o.insert("line", JsonValue::Int(e.span.line as i64));
            o.insert("col", JsonValue::Int(e.span.col as i64));
            o
        }
        ExprKind::Cast { expr, target } => {
            let mut o = JsonValue::object();
            o.insert("kind", JsonValue::Str("CastExpr".into()));
            o.insert("expr", serialize_expr(expr));
            o.insert("target", target.as_ref().map(serialize_type).unwrap_or(JsonValue::Null));
            o.insert("line", JsonValue::Int(e.span.line as i64));
            o.insert("col", JsonValue::Int(e.span.col as i64));
            o
        }
        ExprKind::Other(k) => base_node(k, e.span),
    };
    if let Some(tt) = &e.inferred_type {
        o.insert("inferredType", JsonValue::Str(tt.clone()));
    }
    o
}

fn serialize_type(t: &TypeNode) -> JsonValue {
    match &t.kind {
        TypeKind::Name { name, type_args } => {
            let mut o = base_node("NameType", t.span);
            o.insert("name", JsonValue::Str(name.clone()));
            if !type_args.is_empty() {
                o.insert("typeArgs", JsonValue::Array(type_args.iter().map(serialize_type).collect()));
            }
            o
        }
        TypeKind::IntLit(v) => {
            let mut o = JsonValue::object();
            o.insert("kind", JsonValue::Str("IntLitType".into()));
            o.insert("value", JsonValue::Int(*v));
            o.insert("line", JsonValue::Int(t.span.line as i64));
            o.insert("col", JsonValue::Int(t.span.col as i64));
            o
        }
        TypeKind::StringLit(s) => {
            let mut o = JsonValue::object();
            o.insert("kind", JsonValue::Str("StringLitType".into()));
            o.insert("value", JsonValue::Str(s.clone()));
            o.insert("line", JsonValue::Int(t.span.line as i64));
            o.insert("col", JsonValue::Int(t.span.col as i64));
            o
        }
        TypeKind::Array(elem) => {
            let mut o = JsonValue::object();
            o.insert("kind", JsonValue::Str("ArrayType".into()));
            o.insert("element", serialize_type(elem));
            o.insert("line", JsonValue::Int(t.span.line as i64));
            o.insert("col", JsonValue::Int(t.span.col as i64));
            o
        }
        TypeKind::Map { key, value } => {
            let mut o = JsonValue::object();
            o.insert("kind", JsonValue::Str("MapType".into()));
            o.insert("key", serialize_type(key));
            o.insert("value", serialize_type(value));
            o.insert("line", JsonValue::Int(t.span.line as i64));
            o.insert("col", JsonValue::Int(t.span.col as i64));
            o
        }
        TypeKind::Union(members) => {
            let mut o = base_node("UnionType", t.span);
            o.insert("members", JsonValue::Array(members.iter().map(serialize_type).collect()));
            o
        }
        TypeKind::Other(k) => base_node(k, t.span),
    }
}
