//! Cameo 1.0 recursive-descent + Pratt parser synchronized with
//! `src/Cameo.Runtime/Syntax/Parser.cs` and `Parser.Cameo.cs`.

use crate::ast::*;
use crate::lexer::{InterpPart, Lexer, Token, TokenKind};

pub struct Parser {
    tokens: Vec<Token>,
    pos: usize,
    exports: Vec<ExportItem>,
}

impl Parser {
    pub fn parse_source(source: &str, file: &str) -> AstDocument {
        let tokens = match Lexer::new(source).tokenize_all() {
            Ok(t) => t,
            Err((sp, msg)) => {
                return AstDocument {
                    schema: SCHEMA.into(),
                    version: VERSION.into(),
                    file: file.into(),
                    ok: false,
                    diagnostics: vec![Diagnostic {
                        code: "CAMEOSYNTAX".into(),
                        message: msg,
                        warning: false,
                        file: Some(file.into()),
                        line: Some(sp.line),
                        col: Some(sp.col),
                    }],
                    body: None,
                    exports: Vec::new(),
                    symbols: None,
                };
            }
        };

        let mut p = Parser {
            tokens,
            pos: 0,
            exports: Vec::new(),
        };

        match p.parse_block_until_eof() {
            Ok(body) => AstDocument {
                schema: SCHEMA.into(),
                version: VERSION.into(),
                file: file.into(),
                ok: true,
                diagnostics: Vec::new(),
                body: Some(body),
                exports: p.exports,
                symbols: None,
            },
            Err((sp, msg)) => AstDocument {
                schema: SCHEMA.into(),
                version: VERSION.into(),
                file: file.into(),
                ok: false,
                diagnostics: vec![Diagnostic {
                    code: "CAMEOSYNTAX".into(),
                    message: msg,
                    warning: false,
                    file: Some(file.into()),
                    line: Some(sp.line),
                    col: Some(sp.col),
                }],
                body: None,
                exports: Vec::new(),
                symbols: None,
            },
        }
    }

    fn peek(&self) -> &Token {
        self.tokens.get(self.pos).unwrap_or_else(|| self.tokens.last().unwrap())
    }

    fn peek_at(&self, offset: usize) -> &Token {
        self.tokens
            .get(self.pos + offset)
            .unwrap_or_else(|| self.tokens.last().unwrap())
    }

    fn bump(&mut self) -> Token {
        let tok = self.peek().clone();
        if self.pos + 1 < self.tokens.len() {
            self.pos += 1;
        }
        tok
    }

    fn check(&self, kind: &TokenKind) -> bool {
        &self.peek().kind == kind
    }

    fn eat(&mut self, kind: &TokenKind) -> bool {
        if self.check(kind) {
            self.bump();
            true
        } else {
            false
        }
    }

    fn expect(&mut self, kind: &TokenKind, what: &str) -> Result<Token, (Span, String)> {
        if self.check(kind) {
            Ok(self.bump())
        } else {
            let t = self.peek();
            Err((t.span, format!("expected {what}, got {:?}", t.kind)))
        }
    }

    fn expect_ident(&mut self) -> Result<(String, Span), (Span, String)> {
        let t = self.bump();
        match t.kind {
            TokenKind::Ident(s) => Ok((s, t.span)),
            // Contextual keywords allowed as field/param names in Cameo
            TokenKind::Type => Ok(("type".into(), t.span)),
            TokenKind::From => Ok(("from".into(), t.span)),
            TokenKind::Match => Ok(("match".into(), t.span)),
            TokenKind::Record => Ok(("record".into(), t.span)),
            TokenKind::Interface => Ok(("interface".into(), t.span)),
            TokenKind::Enum => Ok(("enum".into(), t.span)),
            TokenKind::Union => Ok(("union".into(), t.span)),
            TokenKind::Readonly => Ok(("readonly".into(), t.span)),
            TokenKind::Mut => Ok(("mut".into(), t.span)),
            TokenKind::Static => Ok(("static".into(), t.span)),
            TokenKind::Global => Ok(("global".into(), t.span)),
            _ => Err((t.span, format!("expected identifier, got {:?}", t.kind))),
        }
    }

    /// Consumes a single `>` closing a generic type argument list, splitting `>>` into `>` + `>`
    /// and `>>>` into `>` + `>>` (CAMEO-HL-001/002).
    fn expect_generic_gt(&mut self) -> Result<(), (Span, String)> {
        let t = self.peek().clone();
        match t.kind {
            TokenKind::Gt => {
                self.bump();
                Ok(())
            }
            TokenKind::Shr => {
                self.tokens[self.pos] = Token {
                    kind: TokenKind::Gt,
                    span: Span { line: t.span.line, col: t.span.col + 1 },
                };
                Ok(())
            }
            TokenKind::AShr => {
                self.tokens[self.pos] = Token {
                    kind: TokenKind::Shr,
                    span: Span { line: t.span.line, col: t.span.col + 1 },
                };
                Ok(())
            }
            _ => Err((t.span, format!("expected '>' to close type arguments, got {:?}", t.kind))),
        }
    }

    fn parse_block_until_eof(&mut self) -> Result<Vec<Stat>, (Span, String)> {
        let first_span = self.peek().span;
        let mut stats = Vec::new();
        while !self.check(&TokenKind::Eof) {
            while self.eat(&TokenKind::Semi) {}
            if self.check(&TokenKind::Eof) {
                break;
            }
            stats.push(self.parse_stat()?);
        }
        if !self.exports.is_empty() {
            if matches!(stats.last().map(|s| &s.kind), Some(StatKind::Return { .. })) {
                return Err((first_span, "cannot combine 'export' declarations with an explicit top-level 'return'".into()));
            }
            stats.push(Stat {
                kind: StatKind::Return {
                    values: vec![Expr {
                        kind: ExprKind::Other("TableExpr".into()),
                        span: first_span,
                        inferred_type: None,
                    }],
                },
                span: first_span,
                attributes: Vec::new(),
            });
        }
        Ok(stats)
    }

    fn parse_brace_block(&mut self) -> Result<Vec<Stat>, (Span, String)> {
        self.expect(&TokenKind::LBrace, "'{'")?;
        let mut stats = Vec::new();
        while !self.check(&TokenKind::RBrace) && !self.check(&TokenKind::Eof) {
            while self.eat(&TokenKind::Semi) {}
            if self.check(&TokenKind::RBrace) || self.check(&TokenKind::Eof) {
                break;
            }
            stats.push(self.parse_stat()?);
        }
        self.expect(&TokenKind::RBrace, "'}'")?;
        Ok(stats)
    }

    fn parse_attributes(&mut self) -> Result<Vec<AttributeNode>, (Span, String)> {
        let mut attrs = Vec::new();
        while self.check(&TokenKind::At) {
            let at_span = self.bump().span;
            let (name, _) = self.expect_ident()?;
            let mut args = Vec::new();
            if self.eat(&TokenKind::LParen) {
                if !self.check(&TokenKind::RParen) {
                    loop {
                        let arg_span = self.peek().span;
                        let (arg_name, val) = if matches!(self.peek().kind, TokenKind::Ident(_))
                            && self.peek_at(1).kind == TokenKind::Eq
                        {
                            let (n, _) = self.expect_ident()?;
                            self.bump(); // '='
                            let v = self.parse_expr(0)?;
                            (Some(n), v)
                        } else {
                            (None, self.parse_expr(0)?)
                        };
                        args.push(AttributeArg { name: arg_name, value: val, span: arg_span });
                        if !self.eat(&TokenKind::Comma) {
                            break;
                        }
                        if self.check(&TokenKind::RParen) {
                            break;
                        }
                    }
                }
                self.expect(&TokenKind::RParen, "')'")?;
            }
            attrs.push(AttributeNode { name, args, span: at_span });
        }
        Ok(attrs)
    }

    fn parse_stat(&mut self) -> Result<Stat, (Span, String)> {
        let attrs = self.parse_attributes()?;
        let mut stat = self.parse_stat_inner(!attrs.is_empty())?;
        if !attrs.is_empty() {
            stat.attributes = attrs;
        }
        Ok(stat)
    }

    fn parse_stat_inner(&mut self, has_attrs: bool) -> Result<Stat, (Span, String)> {
        let sp = self.peek().span;
        match &self.peek().kind {
            TokenKind::Export => {
                self.bump();
                let mut inner = self.parse_stat_inner(false)?;
                match &inner.kind {
                    StatKind::LocalFunction { name, .. } | StatKind::GlobalFunction { name, .. } => {
                        self.exports.push(ExportItem {
                            name: name.clone(),
                            has_runtime_value: true,
                            span: inner.span,
                        });
                    }
                    StatKind::Local { names, .. } => {
                        for n in names {
                            self.exports.push(ExportItem {
                                name: n.name.clone(),
                                has_runtime_value: true,
                                span: inner.span,
                            });
                        }
                    }
                    StatKind::TypeDecl { name, .. } => {
                        self.exports.push(ExportItem {
                            name: name.clone(),
                            has_runtime_value: false,
                            span: inner.span,
                        });
                    }
                    _ => {}
                }
                inner.span = sp;
                Ok(inner)
            }
            TokenKind::Fn => self.parse_fn_decl(false),
            TokenKind::Global => {
                if self.peek_at(1).kind == TokenKind::Fn {
                    self.bump();
                    self.parse_fn_decl(true)
                } else if matches!(
                    self.peek_at(1).kind,
                    TokenKind::Type | TokenKind::Record | TokenKind::Mut | TokenKind::Readonly | TokenKind::Union | TokenKind::Interface | TokenKind::Enum
                ) {
                    self.bump();
                    self.parse_type_or_record_decl(true)
                } else {
                    self.parse_global_var()
                }
            }
            TokenKind::Let | TokenKind::Var | TokenKind::Local => self.parse_local_stat(),
            TokenKind::Type
            | TokenKind::Record
            | TokenKind::Mut
            | TokenKind::Readonly
            | TokenKind::Union
            | TokenKind::Interface
            | TokenKind::Enum => self.parse_type_or_record_decl(false),
            TokenKind::Ident(s) if s == "use" && matches!(self.peek_at(1).kind, TokenKind::Ident(_)) => self.parse_import_stat(),
            TokenKind::Import => self.parse_import_stat(),
            TokenKind::If => {
                if has_attrs {
                    return Err((sp, "attributes ('@...') may only precede declarations".into()));
                }
                self.parse_if_stat()
            }
            TokenKind::While => {
                if has_attrs {
                    return Err((sp, "attributes ('@...') may only precede declarations".into()));
                }
                self.parse_while_stat()
            }
            TokenKind::For => {
                if has_attrs {
                    return Err((sp, "attributes ('@...') may only precede declarations".into()));
                }
                self.parse_for_stat()
            }
            TokenKind::Do => {
                if has_attrs {
                    return Err((sp, "attributes ('@...') may only precede declarations".into()));
                }
                self.bump();
                let body = self.parse_brace_block()?;
                Ok(Stat { kind: StatKind::Do { body }, span: sp, attributes: Vec::new() })
            }
            TokenKind::Return => {
                if has_attrs {
                    return Err((sp, "attributes ('@...') may only precede declarations".into()));
                }
                self.bump();
                let mut values = Vec::new();
                if !matches!(
                    self.peek().kind,
                    TokenKind::RBrace | TokenKind::Semi | TokenKind::Eof
                ) {
                    values.push(self.parse_expr(0)?);
                    while self.eat(&TokenKind::Comma) {
                        values.push(self.parse_expr(0)?);
                    }
                }
                Ok(Stat { kind: StatKind::Return { values }, span: sp, attributes: Vec::new() })
            }
            TokenKind::Break => {
                if has_attrs {
                    return Err((sp, "attributes ('@...') may only precede declarations".into()));
                }
                self.bump();
                let label = if let TokenKind::Ident(lbl) = self.peek().kind.clone() {
                    if self.peek().span.line == sp.line
                        && !matches!(self.peek_at(1).kind, TokenKind::LParen | TokenKind::Dot | TokenKind::Colon | TokenKind::LBracket | TokenKind::Eq)
                    {
                        self.bump();
                        Some(lbl)
                    } else {
                        None
                    }
                } else {
                    None
                };
                Ok(Stat { kind: StatKind::Break { label }, span: sp, attributes: Vec::new() })
            }
            TokenKind::Continue => {
                if has_attrs {
                    return Err((sp, "attributes ('@...') may only precede declarations".into()));
                }
                self.bump();
                let label = if let TokenKind::Ident(lbl) = self.peek().kind.clone() {
                    if self.peek().span.line == sp.line
                        && !matches!(self.peek_at(1).kind, TokenKind::LParen | TokenKind::Dot | TokenKind::Colon | TokenKind::LBracket | TokenKind::Eq)
                    {
                        self.bump();
                        Some(lbl)
                    } else {
                        None
                    }
                } else {
                    None
                };
                Ok(Stat { kind: StatKind::Continue { label }, span: sp, attributes: Vec::new() })
            }
            TokenKind::Ident(id) if id == "defer"
                && (self.peek_at(1).kind == TokenKind::LBrace
                    || (self.peek_at(1).span.line == sp.line && matches!(self.peek_at(1).kind, TokenKind::Ident(_)))) =>
            {
                if has_attrs {
                    return Err((sp, "attributes ('@...') may only precede declarations".into()));
                }
                self.bump(); // 'defer'
                if self.check(&TokenKind::LBrace) {
                    let body = self.parse_brace_block()?;
                    Ok(Stat { kind: StatKind::Defer { is_block: true, body }, span: sp, attributes: Vec::new() })
                } else {
                    let inner = self.parse_stat()?;
                    Ok(Stat { kind: StatKind::Defer { is_block: false, body: vec![inner] }, span: sp, attributes: Vec::new() })
                }
            }
            TokenKind::Ident(_)
                if self.peek_at(1).kind == TokenKind::Colon
                    && matches!(self.peek_at(2).kind, TokenKind::For | TokenKind::While) =>
            {
                if has_attrs {
                    return Err((sp, "attributes ('@...') may only precede declarations".into()));
                }
                self.bump(); // label name
                self.bump(); // ':'
                Ok(Stat { kind: StatKind::Other("LabelStat".into()), span: sp, attributes: Vec::new() })
            }
            _ => {
                if has_attrs {
                    return Err((sp, "attributes ('@...') may only precede declarations".into()));
                }
                self.parse_expr_or_assign_stat()
            }
        }
    }

    fn parse_fn_decl(&mut self, is_global: bool) -> Result<Stat, (Span, String)> {
        let sp = self.expect(&TokenKind::Fn, "'fn'")?.span;
        let (name, _) = self.expect_ident()?;
        // Optional generic type parameters `<T, U>`
        if self.eat(&TokenKind::Lt) {
            while !self.check(&TokenKind::Gt) && !self.check(&TokenKind::Eof) {
                self.expect_ident()?;
                if !self.eat(&TokenKind::Comma) {
                    break;
                }
            }
            self.expect_generic_gt()?;
        }
        let body = self.parse_fn_body(sp)?;
        let kind = if is_global {
            StatKind::GlobalFunction { name, body }
        } else {
            StatKind::LocalFunction { name, body }
        };
        Ok(Stat { kind, span: sp, attributes: Vec::new() })
    }

    fn parse_fn_body(&mut self, sp: Span) -> Result<FunctionBody, (Span, String)> {
        self.expect(&TokenKind::LParen, "'('")?;
        let mut params = Vec::new();
        if !self.check(&TokenKind::RParen) {
            loop {
                if self.eat(&TokenKind::DotDotDot) {
                    if self.eat(&TokenKind::Colon) {
                        let _ = self.parse_type()?;
                    }
                    break;
                }
                let (pname, _) = self.expect_ident()?;
                let optional = self.eat(&TokenKind::Question);
                let ty = if self.eat(&TokenKind::Colon) {
                    Some(self.parse_type()?)
                } else {
                    None
                };
                let default = if self.eat(&TokenKind::Eq) {
                    Some(self.parse_expr(0)?)
                } else {
                    None
                };
                params.push(Param {
                    name: pname,
                    optional: optional || default.is_some(),
                    ty,
                    default,
                });
                if !self.eat(&TokenKind::Comma) {
                    break;
                }
                if self.check(&TokenKind::RParen) {
                    break;
                }
            }
        }
        self.expect(&TokenKind::RParen, "')'")?;
        let mut returns = Vec::new();
        if self.eat(&TokenKind::Arrow) || self.eat(&TokenKind::Colon) {
            returns.push(self.parse_type()?);
            while self.eat(&TokenKind::Comma) {
                returns.push(self.parse_type()?);
            }
        }
        let body = self.parse_brace_block()?;
        Ok(FunctionBody { params, returns, body, span: sp })
    }

    fn parse_local_stat(&mut self) -> Result<Stat, (Span, String)> {
        let tok = self.bump();
        let sp = tok.span;
        let is_let = tok.kind == TokenKind::Let;
        let mut names = Vec::new();
        let mut types = Vec::new();

        loop {
            let (name, _) = self.expect_ident()?;
            names.push(LocalName {
                name,
                is_let,
                attrib: if is_let { Some("const".into()) } else { None },
            });
            if self.eat(&TokenKind::Colon) {
                types.push(self.parse_type()?);
            }
            if !self.eat(&TokenKind::Comma) {
                break;
            }
        }
        if types.is_empty() && self.eat(&TokenKind::Colon) {
            types.push(self.parse_type()?);
            while self.eat(&TokenKind::Comma) {
                types.push(self.parse_type()?);
            }
        }

        let mut values = Vec::new();
        if self.eat(&TokenKind::Eq) {
            values.push(self.parse_expr(0)?);
            while self.eat(&TokenKind::Comma) {
                values.push(self.parse_expr(0)?);
            }
        }

        Ok(Stat {
            kind: StatKind::Local { names, types, values },
            span: sp,
            attributes: Vec::new(),
        })
    }

    fn parse_global_var(&mut self) -> Result<Stat, (Span, String)> {
        let sp = self.bump().span; // 'global'
        let mut names = Vec::new();
        let mut types = Vec::new();
        loop {
            let (name, _) = self.expect_ident()?;
            names.push(name);
            if self.eat(&TokenKind::Colon) {
                types.push(self.parse_type()?);
            }
            if !self.eat(&TokenKind::Comma) {
                break;
            }
        }
        let mut values = Vec::new();
        if self.eat(&TokenKind::Eq) {
            values.push(self.parse_expr(0)?);
            while self.eat(&TokenKind::Comma) {
                values.push(self.parse_expr(0)?);
            }
        }
        Ok(Stat {
            kind: StatKind::Global { names, types, values },
            span: sp,
            attributes: Vec::new(),
        })
    }

    fn parse_type_or_record_decl(&mut self, is_global: bool) -> Result<Stat, (Span, String)> {
        let sp = self.peek().span;
        if self.eat(&TokenKind::Type) {
            let (name, _) = self.expect_ident()?;
            if self.eat(&TokenKind::Lt) {
                while !self.check(&TokenKind::Gt) && !self.check(&TokenKind::Eof) {
                    self.expect_ident()?;
                    if !self.eat(&TokenKind::Comma) {
                        break;
                    }
                }
                self.expect_generic_gt()?;
            }
            let is_distinct = !self.eat(&TokenKind::Eq);
            let ty = self.parse_type()?;
            return Ok(Stat {
                kind: StatKind::TypeDecl { name, is_global, is_distinct, ty: Some(ty) },
                span: sp,
                attributes: Vec::new(),
            });
        }

        // record / mut record / readonly record / union / interface / enum
        let _ = self.eat(&TokenKind::Mut) || self.eat(&TokenKind::Readonly);
        let kw = self.bump();
        let (name, _) = self.expect_ident()?;
        // Skip optional generic params and implements/extends clauses up to '{'
        while !self.check(&TokenKind::LBrace) && !self.check(&TokenKind::Eof) {
            self.bump();
        }
        self.skip_balanced_braces()?;
        let kind_name = match kw.kind {
            TokenKind::Record => "RecordTypeNode",
            TokenKind::Interface => "RecordTypeNode",
            TokenKind::Enum => "EnumTypeNode",
            TokenKind::Union => "UnionDeclTypeNode",
            _ => "TypeNode",
        };
        Ok(Stat {
            kind: StatKind::TypeDecl {
                name,
                is_global,
                is_distinct: false,
                ty: Some(TypeNode { kind: TypeKind::Other(kind_name.into()), span: sp }),
            },
            span: sp,
            attributes: Vec::new(),
        })
    }

    fn parse_import_stat(&mut self) -> Result<Stat, (Span, String)> {
        let keyword = self.bump();
        let sp = keyword.span;
        let mut path = None;
        let mut binding = None;
        if matches!(keyword.kind, TokenKind::Ident(_)) {
            let (mut leaf, _) = self.expect_ident()?;
            let mut module = leaf.clone();
            while self.eat(&TokenKind::Dot) {
                leaf = self.expect_ident()?.0;
                module.push('.');
                module.push_str(&leaf);
            }
            path = Some(module);
            if !self.check(&TokenKind::LBrace) {
                binding = Some(if self.eat(&TokenKind::As) { self.expect_ident()?.0 } else { leaf });
            }
        }
        let mut names = Vec::new();
        if self.eat(&TokenKind::LBrace) {
            while !self.check(&TokenKind::RBrace) && !self.check(&TokenKind::Eof) {
                let (orig, _) = self.expect_ident()?;
                let local = if self.eat(&TokenKind::As) {
                    self.expect_ident()?.0
                } else {
                    orig
                };
                names.push(LocalName { name: local, is_let: true, attrib: None });
                if !self.eat(&TokenKind::Comma) {
                    break;
                }
            }
            self.expect(&TokenKind::RBrace, "'}'")?;
        } else {
            let local = match binding { Some(name) => name, None => self.expect_ident()?.0 };
            names.push(LocalName { name: local, is_let: true, attrib: None });
        }
        if names.is_empty() { return Err((sp, "expected import binding".into())); }
        let (mod_name, mod_span) = if let Some(name) = path {
            (name, sp)
        } else {
            self.expect(&TokenKind::From, "'from'")?;
            let token = self.bump();
            match token.kind {
                TokenKind::Str(s) => (s, token.span),
                _ => return Err((token.span, "expected module path string".into())),
            }
        };
        let req_call = Expr {
            kind: ExprKind::Call {
                callee: Box::new(Expr { kind: ExprKind::Name("require".into()), span: sp, inferred_type: None }),
                args: vec![CallArg {
                    name: None,
                    expr: Expr { kind: ExprKind::String(mod_name), span: mod_span, inferred_type: None },
                }],
            },
            span: sp,
            inferred_type: None,
        };
        Ok(Stat {
            kind: StatKind::Local { names, types: Vec::new(), values: vec![req_call] },
            span: sp,
            attributes: Vec::new(),
        })
    }

    fn parse_if_stat(&mut self) -> Result<Stat, (Span, String)> {
        let sp = self.expect(&TokenKind::If, "'if'")?.span;
        if matches!(self.peek().kind, TokenKind::Let | TokenKind::Var) {
            return self.parse_scoped_if_stat(sp);
        }
        let mut branches = Vec::new();
        let cond = self.parse_expr(0)?;
        let body = self.parse_brace_block()?;
        branches.push(IfBranch { cond, body });

        let mut else_body = None;
        while self.eat(&TokenKind::Else) {
            if self.eat(&TokenKind::If) {
                let if_sp = self.peek().span;
                if matches!(self.peek().kind, TokenKind::Let | TokenKind::Var) {
                    let nested = self.parse_scoped_if_stat(if_sp)?;
                    else_body = Some(vec![nested]);
                    break;
                }
                let c = self.parse_expr(0)?;
                let b = self.parse_brace_block()?;
                branches.push(IfBranch { cond: c, body: b });
            } else {
                else_body = Some(self.parse_brace_block()?);
                break;
            }
        }
        Ok(Stat { kind: StatKind::If { branches, else_body }, span: sp, attributes: Vec::new() })
    }

    fn parse_scoped_if_stat(&mut self, sp: Span) -> Result<Stat, (Span, String)> {
        let init_stat = self.parse_local_stat()?;
        self.expect(&TokenKind::Semi, "';'")?;
        let mut branches = Vec::new();
        let cond = self.parse_expr(0)?;
        let body = self.parse_brace_block()?;
        branches.push(IfBranch { cond, body });
        let mut else_body = None;
        while self.eat(&TokenKind::Else) {
            if self.eat(&TokenKind::If) {
                let if_sp = self.peek().span;
                if matches!(self.peek().kind, TokenKind::Let | TokenKind::Var) {
                    let nested = self.parse_scoped_if_stat(if_sp)?;
                    else_body = Some(vec![nested]);
                    break;
                }
                let c = self.parse_expr(0)?;
                let b = self.parse_brace_block()?;
                branches.push(IfBranch { cond: c, body: b });
            } else {
                else_body = Some(self.parse_brace_block()?);
                break;
            }
        }
        let if_stat = Stat { kind: StatKind::If { branches, else_body }, span: sp, attributes: Vec::new() };
        Ok(Stat { kind: StatKind::Do { body: vec![init_stat, if_stat] }, span: sp, attributes: Vec::new() })
    }

    fn parse_while_stat(&mut self) -> Result<Stat, (Span, String)> {
        let sp = self.expect(&TokenKind::While, "'while'")?.span;
        let cond = self.parse_expr(0)?;
        let body = self.parse_brace_block()?;
        Ok(Stat { kind: StatKind::While { cond, body }, span: sp, attributes: Vec::new() })
    }

    fn parse_for_stat(&mut self) -> Result<Stat, (Span, String)> {
        let sp = self.expect(&TokenKind::For, "'for'")?.span;
        let (first_var, _) = self.expect_ident()?;
        if self.eat(&TokenKind::Eq) {
            let start = self.parse_expr(0)?;
            self.expect(&TokenKind::Comma, "','")?;
            let limit = self.parse_expr(0)?;
            let step = if self.eat(&TokenKind::Comma) {
                Some(self.parse_expr(0)?)
            } else {
                None
            };
            let body = self.parse_brace_block()?;
            Ok(Stat {
                kind: StatKind::ForNum { var: first_var, start, limit, step, body },
                span: sp,
                attributes: Vec::new(),
            })
        } else {
            let mut vars = vec![first_var];
            while self.eat(&TokenKind::Comma) {
                vars.push(self.expect_ident()?.0);
            }
            self.expect(&TokenKind::In, "'in'")?;
            let mut iterators = vec![self.parse_expr(0)?];
            while self.eat(&TokenKind::Comma) {
                iterators.push(self.parse_expr(0)?);
            }
            let body = self.parse_brace_block()?;
            Ok(Stat {
                kind: StatKind::ForIn { vars, iterators, body },
                span: sp,
                attributes: Vec::new(),
            })
        }
    }

    fn parse_expr_or_assign_stat(&mut self) -> Result<Stat, (Span, String)> {
        let sp = self.peek().span;
        let first = self.parse_expr(0)?;

        // Compound assignment: `x op= rhs` -> `AssignStat { targets: [x], values: [BinaryExpr(op, x, rhs)] }`
        if let Some(op) = compound_assign_op(&self.peek().kind) {
            let op_span = self.bump().span;
            let rhs = self.parse_expr(0)?;
            let bin = Expr {
                kind: ExprKind::Binary {
                    op,
                    left: Box::new(first.clone()),
                    right: Box::new(rhs),
                },
                span: op_span,
                inferred_type: None,
            };
            return Ok(Stat {
                kind: StatKind::Assign { targets: vec![first], values: vec![bin] },
                span: sp,
                attributes: Vec::new(),
            });
        }

        if self.check(&TokenKind::Comma) || self.check(&TokenKind::Eq) {
            let mut targets = vec![first];
            while self.eat(&TokenKind::Comma) {
                targets.push(self.parse_expr(0)?);
            }
            self.expect(&TokenKind::Eq, "'='")?;
            let mut values = vec![self.parse_expr(0)?];
            while self.eat(&TokenKind::Comma) {
                values.push(self.parse_expr(0)?);
            }
            return Ok(Stat {
                kind: StatKind::Assign { targets, values },
                span: sp,
                attributes: Vec::new(),
            });
        }

        Ok(Stat {
            kind: StatKind::Call { call: first },
            span: sp,
            attributes: Vec::new(),
        })
    }

    fn parse_expr(&mut self, min_prec: u8) -> Result<Expr, (Span, String)> {
        let mut left = self.parse_unary()?;

        loop {
            // `+/-` or `±` tolerance expression -> SharpUnits.tolerance(left, tol, isPercent)
            if self.check(&TokenKind::PlusMinus) && 12 >= min_prec {
                let sp = self.bump().span;
                let (tol_arg, is_percent) = if matches!(self.peek().kind, TokenKind::Int(_) | TokenKind::Float(_))
                    && self.peek_at(1).kind == TokenKind::Percent
                {
                    let num = self.parse_primary()?;
                    self.bump(); // '%'
                    (num, true)
                } else {
                    let arg = self.parse_expr(13)?;
                    let pct = self.eat(&TokenKind::Percent);
                    (arg, pct)
                };
                let callee = Expr {
                    kind: ExprKind::Index {
                        object: Box::new(Expr { kind: ExprKind::Name("SharpUnits".into()), span: sp, inferred_type: None }),
                        key: Box::new(Expr { kind: ExprKind::String("tolerance".into()), span: sp, inferred_type: None }),
                        is_dot: true,
                    },
                    span: sp,
                    inferred_type: None,
                };
                left = Expr {
                    kind: ExprKind::Call {
                        callee: Box::new(callee),
                        args: vec![
                            CallArg { name: None, expr: left },
                            CallArg { name: None, expr: tol_arg },
                            CallArg { name: None, expr: Expr { kind: ExprKind::Bool(is_percent), span: sp, inferred_type: None } },
                        ],
                    },
                    span: sp,
                    inferred_type: None,
                };
                continue;
            }
            // `as Type` cast
            if self.check(&TokenKind::As) && 13 >= min_prec {
                let sp = self.bump().span;
                let ty = self.parse_type()?;
                left = Expr {
                    kind: ExprKind::Cast { expr: Box::new(left), target: Some(ty) },
                    span: sp,
                    inferred_type: None,
                };
                continue;
            }
            // `is Type` runtime type test
            if self.check(&TokenKind::Is) && 13 >= min_prec {
                let sp = self.bump().span;
                let _ = self.parse_type()?;
                left = Expr { kind: ExprKind::Other("IsExpr".into()), span: sp, inferred_type: None };
                continue;
            }
            // `!in` membership
            if self.check(&TokenKind::Bang) && self.peek_at(1).kind == TokenKind::In && 5 >= min_prec {
                let sp = self.bump().span;
                self.bump();
                let right = self.parse_expr(6)?;
                left = Expr {
                    kind: ExprKind::Binary { op: BinaryOp::NotIn, left: Box::new(left), right: Box::new(right) },
                    span: sp,
                    inferred_type: None,
                };
                continue;
            }

            let Some((op, prec, right_assoc)) = binary_op_info(&self.peek().kind) else {
                break;
            };
            if prec < min_prec {
                break;
            }
            let op_span = self.bump().span;
            let next_min = if right_assoc { prec } else { prec + 1 };
            let right = self.parse_expr(next_min)?;
            left = Expr {
                kind: ExprKind::Binary {
                    op,
                    left: Box::new(left),
                    right: Box::new(right),
                },
                span: op_span,
                inferred_type: None,
            };
        }
        Ok(left)
    }

    fn parse_unary(&mut self) -> Result<Expr, (Span, String)> {
        let sp = self.peek().span;
        let uop = match self.peek().kind {
            TokenKind::Minus => Some(UnaryOp::Neg),
            TokenKind::Bang | TokenKind::Not => Some(UnaryOp::Not),
            TokenKind::Hash => Some(UnaryOp::Len),
            TokenKind::Tilde => Some(UnaryOp::BNot),
            _ => None,
        };
        if let Some(op) = uop {
            self.bump();
            let operand = self.parse_unary()?;
            // Match C# parser's negative literal folding (`-1` -> NumberExpr(-1))
            if op == UnaryOp::Neg {
                match operand.kind {
                    ExprKind::Int(v) => {
                        return Ok(Expr { kind: ExprKind::Int(v.wrapping_neg()), span: sp, inferred_type: None });
                    }
                    ExprKind::Float(v) => {
                        return Ok(Expr { kind: ExprKind::Float(-v), span: sp, inferred_type: None });
                    }
                    _ => {}
                }
            }
            return Ok(Expr {
                kind: ExprKind::Unary { op, operand: Box::new(operand) },
                span: sp,
                inferred_type: None,
            });
        }
        self.parse_postfix()
    }

    fn parse_postfix(&mut self) -> Result<Expr, (Span, String)> {
        let mut expr = self.parse_primary()?;
        loop {
            match self.peek().kind {
                TokenKind::InterpStr { tagged: true, .. } if Self::is_tag_path(&expr) => {
                    let tok = self.bump();
                    if let TokenKind::InterpStr { parts, .. } = &tok.kind {
                        expr = Self::tagged_template(expr, parts, tok.span);
                    }
                }
                TokenKind::Dot => {
                    let sp = self.bump().span;
                    let (field, fsp) = self.expect_ident()?;
                    expr = Expr {
                        kind: ExprKind::Index {
                            object: Box::new(expr),
                            key: Box::new(Expr { kind: ExprKind::String(field), span: fsp, inferred_type: None }),
                            is_dot: true,
                        },
                        span: sp,
                        inferred_type: None,
                    };
                }
                TokenKind::Colon => {
                    let sp = self.bump().span;
                    let (method, _) = self.expect_ident()?;
                    let args = self.parse_call_args_exprs()?;
                    expr = Expr {
                        kind: ExprKind::MethodCall {
                            object: Box::new(expr),
                            method,
                            args,
                        },
                        span: sp,
                        inferred_type: None,
                    };
                }
                TokenKind::Lt if matches!(expr.kind, ExprKind::Name(_) | ExprKind::Index { .. }) => {
                    let save_pos = self.pos;
                    let save_toks = self.tokens.clone();
                    let sp = self.bump().span; // '<'
                    let mut ok = true;
                    if self.parse_type().is_ok() {
                        while self.eat(&TokenKind::Comma) {
                            if self.parse_type().is_err() { ok = false; break; }
                        }
                        if ok && self.expect_generic_gt().is_ok() && self.check(&TokenKind::LParen) {
                            let args = self.parse_call_args()?;
                            expr = Expr {
                                kind: ExprKind::Call { callee: Box::new(expr), args },
                                span: sp,
                                inferred_type: None,
                            };
                            continue;
                        }
                    }
                    self.pos = save_pos;
                    self.tokens = save_toks;
                    break;
                }
                TokenKind::LParen => {
                    let sp = self.peek().span;
                    let args = self.parse_call_args()?;
                    expr = Expr {
                        kind: ExprKind::Call { callee: Box::new(expr), args },
                        span: sp,
                        inferred_type: None,
                    };
                }
                TokenKind::LBracket => {
                    let sp = self.bump().span;
                    let key = self.parse_expr(0)?;
                    if self.eat(&TokenKind::Colon) {
                        // Slice expression `x[a:b]`
                        if !self.check(&TokenKind::RBracket) {
                            let _ = self.parse_expr(0)?;
                        }
                        self.expect(&TokenKind::RBracket, "']'")?;
                        expr = Expr { kind: ExprKind::Other("SliceExpr".into()), span: sp, inferred_type: None };
                    } else {
                        self.expect(&TokenKind::RBracket, "']'")?;
                        expr = Expr {
                            kind: ExprKind::Index {
                                object: Box::new(expr),
                                key: Box::new(key),
                                is_dot: false,
                            },
                            span: sp,
                            inferred_type: None,
                        };
                    }
                }
                _ => break,
            }
        }
        Ok(expr)
    }

    fn parse_call_args(&mut self) -> Result<Vec<CallArg>, (Span, String)> {
        self.expect(&TokenKind::LParen, "'('")?;
        let mut args = Vec::new();
        if !self.check(&TokenKind::RParen) {
            loop {
                let (name, expr) = if matches!(self.peek().kind, TokenKind::Ident(_))
                    && self.peek_at(1).kind == TokenKind::Eq
                {
                    let (n, _) = self.expect_ident()?;
                    self.bump();
                    (Some(n), self.parse_expr(0)?)
                } else {
                    (None, self.parse_expr(0)?)
                };
                args.push(CallArg { name, expr });
                if !self.eat(&TokenKind::Comma) {
                    break;
                }
                if self.check(&TokenKind::RParen) {
                    break;
                }
            }
        }
        self.expect(&TokenKind::RParen, "')'")?;
        Ok(args)
    }

    fn parse_call_args_exprs(&mut self) -> Result<Vec<Expr>, (Span, String)> {
        Ok(self.parse_call_args()?.into_iter().map(|a| a.expr).collect())
    }

    /// `,.2f` and `,.1%`: separators between thousands, and decimals.
    fn grouped(s: &str) -> bool {
        let Some(rest) = s.strip_prefix(',').and_then(|r| r.strip_suffix(['f', '%'])) else { return false };
        rest.is_empty() || rest.strip_prefix('.').is_some_and(|p| (1..=2).contains(&p.len()) && p.bytes().all(|b| b.is_ascii_digit()))
    }

    /// Parses one hole and applies its numeric format suffix. `None` when the expression is
    /// outside this parser's subset.
    fn hole(hole: &str, at: Span) -> Option<Expr> {
        let (source, spec) = match hole.rsplit_once(':') {
            Some((expr, s)) if s == "," || Self::grouped(s) || ["d", "x", "X", "b"].iter().any(|suffix| {
                s.strip_suffix(suffix).is_some_and(|width| {
                    let width = width.strip_prefix('0').unwrap_or(width);
                    width.len() <= 2 && width.bytes().all(|b| b.is_ascii_digit())
                })
            }) || ["eng", "si", "f", "e", "%"].iter().any(|suffix| {
                s.strip_suffix(suffix).is_some_and(|body| {
                    let (width, prec) = body.split_once('.').unwrap_or((body, "0"));
                    let width = width.strip_prefix('0').unwrap_or(width);
                    width.len() <= 2 && (1..=2).contains(&prec.len())
                        && width.bytes().chain(prec.bytes()).all(|b| b.is_ascii_digit())
                })
            }) => (expr, Some(s)),
            _ => (hole, None),
        };
        let mut tokens = Lexer::new(source).tokenize_all().ok()?;
        let in_file = |s: Span| Span { line: at.line + s.line - 1, col: if s.line == 1 { at.col + s.col - 1 } else { s.col } };
        for token in &mut tokens {
            token.span = in_file(token.span);
            if let TokenKind::InterpStr { parts, .. } = &mut token.kind {
                for part in parts {
                    if let InterpPart::Hole(_, inner) = part { *inner = in_file(*inner); }
                }
            }
        }
        let span = tokens[0].span;
        let mut sub = Parser { tokens, pos: 0, exports: Vec::new() };
        let value = sub.parse_expr(0).ok()?;
        if sub.peek().kind != TokenKind::Eof { return None; }
        Some(match spec {
            Some(s) => Self::string_method(s.into(), "formatNumber", vec![value], span),
            None => value,
        })
    }

    fn string_method(receiver: String, name: &str, args: Vec<Expr>, span: Span) -> Expr {
        let node = |kind| Expr { kind, span, inferred_type: None };
        node(ExprKind::MethodCall { object: Box::new(node(ExprKind::String(receiver))), method: name.into(), args })
    }

    // Match the reference AST. Keep an opaque representation for constructs outside this
    // parser's subset.
    fn interpolated(parts: &[InterpPart], span: Span) -> Expr {
        let node = |kind| Expr { kind, span, inferred_type: None };
        let mut literal = String::new();
        let mut fmt = String::new();
        let mut args = Vec::new();
        for part in parts {
            match part {
                InterpPart::Literal(text) => {
                    literal.push_str(text);
                    fmt.push_str(&text.replace('%', "%%"));
                }
                InterpPart::Hole(source, at) => {
                    let Some(value) = Self::hole(source, *at) else {
                        return node(ExprKind::Other("InterpStringExpr".into()));
                    };
                    args.push(value);
                    fmt.push_str("%s");
                }
            }
        }
        if args.is_empty() { return node(ExprKind::String(literal)); }
        Self::string_method(fmt, "format", args, span)
    }

    fn is_tag_path(e: &Expr) -> bool {
        match &e.kind {
            ExprKind::Name(_) => true,
            ExprKind::Index { object, is_dot: true, .. } => Self::is_tag_path(object),
            _ => false,
        }
    }

    // `tag$"text {expr} text"`: the N+1 static parts and the N hole values, kept apart.
    fn tagged_template(tag: Expr, pieces: &[InterpPart], span: Span) -> Expr {
        let node = |kind| Expr { kind, span, inferred_type: None };
        let mut root = &tag;
        while let ExprKind::Index { object, .. } = &root.kind { root = object; }
        let start = root.span;
        let mut parts = Vec::new();
        let mut values = Vec::new();
        let mut literal = String::new();
        for piece in pieces {
            match piece {
                InterpPart::Literal(text) => literal.push_str(text),
                InterpPart::Hole(source, at) => {
                    parts.push(node(ExprKind::String(std::mem::take(&mut literal))));
                    values.push(Self::hole(source, *at)
                        .unwrap_or_else(|| node(ExprKind::Other("InterpHoleExpr".into()))));
                }
            }
        }
        parts.push(node(ExprKind::String(literal)));
        Expr { kind: ExprKind::TaggedTemplate { tag: Box::new(tag), parts, values }, span: start, inferred_type: None }
    }

    fn parse_primary(&mut self) -> Result<Expr, (Span, String)> {
        let tok = self.peek().clone();
        match tok.kind {
            TokenKind::Nil => {
                self.bump();
                Ok(Expr { kind: ExprKind::Nil, span: tok.span, inferred_type: None })
            }
            TokenKind::True => {
                self.bump();
                Ok(Expr { kind: ExprKind::Bool(true), span: tok.span, inferred_type: None })
            }
            TokenKind::False => {
                self.bump();
                Ok(Expr { kind: ExprKind::Bool(false), span: tok.span, inferred_type: None })
            }
            TokenKind::Int(v) => {
                self.bump();
                Ok(Expr { kind: ExprKind::Int(v), span: tok.span, inferred_type: None })
            }
            TokenKind::Float(v) => {
                self.bump();
                Ok(Expr { kind: ExprKind::Float(v), span: tok.span, inferred_type: None })
            }
            TokenKind::Str(s) => {
                self.bump();
                Ok(Expr { kind: ExprKind::String(s), span: tok.span, inferred_type: None })
            }
            TokenKind::InterpStr { parts, .. } => {
                self.bump();
                Ok(Self::interpolated(&parts, tok.span))
            }
            TokenKind::UnitLit(text) => {
                self.bump();
                let callee = Expr {
                    kind: ExprKind::Index {
                        object: Box::new(Expr { kind: ExprKind::Name("SharpUnits".into()), span: tok.span, inferred_type: None }),
                        key: Box::new(Expr { kind: ExprKind::String("parse".into()), span: tok.span, inferred_type: None }),
                        is_dot: true,
                    },
                    span: tok.span,
                    inferred_type: None,
                };
                Ok(Expr {
                    kind: ExprKind::Call {
                        callee: Box::new(callee),
                        args: vec![CallArg {
                            name: None,
                            expr: Expr { kind: ExprKind::String(text), span: tok.span, inferred_type: None },
                        }],
                    },
                    span: tok.span,
                    inferred_type: None,
                })
            }
            TokenKind::Ident(name) => {
                self.bump();
                Ok(Expr { kind: ExprKind::Name(name), span: tok.span, inferred_type: None })
            }
            TokenKind::LParen => {
                if self.is_arrow_lambda() {
                    self.parse_arrow_lambda()
                } else {
                    self.bump();
                    let inner = self.parse_expr(0)?;
                    self.expect(&TokenKind::RParen, "')'")?;
                    // ParenExpr is unwrapped by CameoAstSerializer
                    Ok(inner)
                }
            }
            TokenKind::LBracket => {
                self.skip_balanced(&TokenKind::LBracket, &TokenKind::RBracket)?;
                Ok(Expr { kind: ExprKind::Other("CameoListExpr".into()), span: tok.span, inferred_type: None })
            }
            TokenKind::HashLBracket => {
                self.bump();
                self.skip_until_closing(&TokenKind::LBracket, &TokenKind::RBracket)?;
                Ok(Expr { kind: ExprKind::Other("CameoSetExpr".into()), span: tok.span, inferred_type: None })
            }
            TokenKind::HashLBrace => {
                self.bump();
                self.skip_until_closing(&TokenKind::LBrace, &TokenKind::RBrace)?;
                Ok(Expr { kind: ExprKind::Other("CameoDictExpr".into()), span: tok.span, inferred_type: None })
            }
            TokenKind::LBrace => {
                self.skip_balanced_braces()?;
                Ok(Expr { kind: ExprKind::Other("TableExpr".into()), span: tok.span, inferred_type: None })
            }
            TokenKind::Fn => {
                self.bump();
                let fb = self.parse_fn_body(tok.span)?;
                Ok(Expr { kind: ExprKind::Function(Box::new(fb)), span: tok.span, inferred_type: None })
            }
            _ => Err((tok.span, format!("unexpected token in expression: {:?}", tok.kind))),
        }
    }

    fn is_arrow_lambda(&self) -> bool {
        let mut i = self.pos;
        if self.tokens.get(i).map(|t| &t.kind) != Some(&TokenKind::LParen) {
            return false;
        }
        let mut depth = 0usize;
        while i < self.tokens.len() {
            match self.tokens[i].kind {
                TokenKind::LParen => depth += 1,
                TokenKind::RParen => {
                    depth -= 1;
                    if depth == 0 {
                        i += 1;
                        break;
                    }
                }
                TokenKind::Eof => return false,
                _ => {}
            }
            i += 1;
        }
        if self.tokens.get(i).map(|t| &t.kind) == Some(&TokenKind::FatArrow) {
            return true;
        }
        if self.tokens.get(i).map(|t| &t.kind) == Some(&TokenKind::Arrow) {
            while i < self.tokens.len() {
                if self.tokens[i].kind == TokenKind::FatArrow {
                    return true;
                }
                if matches!(self.tokens[i].kind, TokenKind::Semi | TokenKind::Eof | TokenKind::LBrace) {
                    return false;
                }
                i += 1;
            }
        }
        false
    }

    fn parse_arrow_lambda(&mut self) -> Result<Expr, (Span, String)> {
        let sp = self.expect(&TokenKind::LParen, "'('")?.span;
        let mut params = Vec::new();
        if !self.check(&TokenKind::RParen) {
            loop {
                let (name, _) = self.expect_ident()?;
                let optional = self.eat(&TokenKind::Question);
                let ty = if self.eat(&TokenKind::Colon) {
                    Some(self.parse_type()?)
                } else {
                    None
                };
                let default = if self.eat(&TokenKind::Eq) {
                    Some(self.parse_expr(0)?)
                } else {
                    None
                };
                params.push(Param { name, optional: optional || default.is_some(), ty, default });
                if !self.eat(&TokenKind::Comma) {
                    break;
                }
            }
        }
        self.expect(&TokenKind::RParen, "')'")?;
        let mut returns = Vec::new();
        if self.eat(&TokenKind::Arrow) {
            returns.push(self.parse_type()?);
            while self.eat(&TokenKind::Comma) {
                returns.push(self.parse_type()?);
            }
        }
        self.expect(&TokenKind::FatArrow, "'=>'")?;
        let body = if self.check(&TokenKind::LBrace) {
            self.parse_brace_block()?
        } else {
            let expr = self.parse_expr(0)?;
            let esp = expr.span;
            vec![Stat {
                kind: StatKind::Return { values: vec![expr] },
                span: esp,
                attributes: Vec::new(),
            }]
        };
        Ok(Expr {
            kind: ExprKind::Function(Box::new(FunctionBody { params, returns, body, span: sp })),
            span: sp,
            inferred_type: None,
        })
    }

    fn parse_type(&mut self) -> Result<TypeNode, (Span, String)> {
        let first = self.parse_single_type()?;
        if !self.check(&TokenKind::Pipe) {
            return Ok(first);
        }
        let sp = first.span;
        let mut members = vec![first];
        while self.eat(&TokenKind::Pipe) {
            members.push(self.parse_single_type()?);
        }
        Ok(TypeNode { kind: TypeKind::Union(members), span: sp })
    }

    fn parse_single_type(&mut self) -> Result<TypeNode, (Span, String)> {
        let tok = self.peek().clone();
        match tok.kind {
            TokenKind::Int(v) => {
                self.bump();
                Ok(TypeNode { kind: TypeKind::IntLit(v), span: tok.span })
            }
            TokenKind::Str(s) => {
                self.bump();
                Ok(TypeNode { kind: TypeKind::StringLit(s), span: tok.span })
            }
            TokenKind::Nil => {
                self.bump();
                Ok(TypeNode { kind: TypeKind::Name { name: "nil".into(), type_args: Vec::new() }, span: tok.span })
            }
            TokenKind::LBrace => {
                self.bump();
                let first = self.parse_type()?;
                if self.eat(&TokenKind::Colon) {
                    let val = self.parse_type()?;
                    self.expect(&TokenKind::RBrace, "'}'")?;
                    Ok(TypeNode {
                        kind: TypeKind::Map { key: Box::new(first), value: Box::new(val) },
                        span: tok.span,
                    })
                } else {
                    self.expect(&TokenKind::RBrace, "'}'")?;
                    Ok(TypeNode { kind: TypeKind::Array(Box::new(first)), span: tok.span })
                }
            }
            TokenKind::Ident(_) => {
                let (mut name, sp) = self.expect_ident()?;
                while self.eat(&TokenKind::Dot) {
                    let (part, _) = self.expect_ident()?;
                    name.push('.');
                    name.push_str(&part);
                }
                let mut type_args = Vec::new();
                if self.eat(&TokenKind::Lt) {
                    type_args.push(self.parse_type()?);
                    while self.eat(&TokenKind::Comma) {
                        type_args.push(self.parse_type()?);
                    }
                    self.expect_generic_gt()?;
                }
                Ok(TypeNode { kind: TypeKind::Name { name, type_args }, span: sp })
            }
            _ => Err((tok.span, format!("expected type, got {:?}", tok.kind))),
        }
    }

    fn skip_balanced_braces(&mut self) -> Result<(), (Span, String)> {
        self.skip_balanced(&TokenKind::LBrace, &TokenKind::RBrace)
    }

    fn skip_balanced(&mut self, open: &TokenKind, close: &TokenKind) -> Result<(), (Span, String)> {
        self.expect(open, "opening delimiter")?;
        self.skip_until_closing(open, close)
    }

    fn skip_until_closing(&mut self, open: &TokenKind, close: &TokenKind) -> Result<(), (Span, String)> {
        let mut depth = 1usize;
        while depth > 0 {
            let t = self.bump();
            if &t.kind == open {
                depth += 1;
            } else if &t.kind == close {
                depth -= 1;
            } else if t.kind == TokenKind::Eof {
                return Err((t.span, "unterminated delimiter".into()));
            }
        }
        Ok(())
    }
}

fn compound_assign_op(kind: &TokenKind) -> Option<BinaryOp> {
    match kind {
        TokenKind::PlusEq => Some(BinaryOp::Add),
        TokenKind::MinusEq => Some(BinaryOp::Sub),
        TokenKind::StarEq => Some(BinaryOp::Mul),
        TokenKind::SlashEq => Some(BinaryOp::Div),
        TokenKind::PercentEq => Some(BinaryOp::Mod),
        TokenKind::AmpEq => Some(BinaryOp::BAnd),
        TokenKind::PipeEq => Some(BinaryOp::BOr),
        TokenKind::CaretEq => Some(BinaryOp::BXor),
        TokenKind::ShlEq => Some(BinaryOp::Shl),
        TokenKind::ShrEq => Some(BinaryOp::Shr),
        TokenKind::AShrEq => Some(BinaryOp::AShr),
        TokenKind::ConcatEq => Some(BinaryOp::Concat),
        _ => None,
    }
}

fn binary_op_info(kind: &TokenKind) -> Option<(BinaryOp, u8, bool)> {
    match kind {
        TokenKind::QMarkQMark => Some((BinaryOp::Coalesce, 2, true)),
        TokenKind::OrOr | TokenKind::Or => Some((BinaryOp::Or, 3, false)),
        TokenKind::AndAnd | TokenKind::And => Some((BinaryOp::And, 4, false)),
        TokenKind::EqEq => Some((BinaryOp::Eq, 5, false)),
        TokenKind::BangEq => Some((BinaryOp::Ne, 5, false)),
        TokenKind::Lt => Some((BinaryOp::Lt, 5, false)),
        TokenKind::Le => Some((BinaryOp::Le, 5, false)),
        TokenKind::Gt => Some((BinaryOp::Gt, 5, false)),
        TokenKind::Ge => Some((BinaryOp::Ge, 5, false)),
        TokenKind::In => Some((BinaryOp::In, 5, false)),
        TokenKind::Pipe => Some((BinaryOp::BOr, 6, false)),
        TokenKind::Caret => Some((BinaryOp::BXor, 7, false)),
        TokenKind::Amp => Some((BinaryOp::BAnd, 8, false)),
        TokenKind::Shl => Some((BinaryOp::Shl, 9, false)),
        TokenKind::Shr => Some((BinaryOp::Shr, 9, false)),
        TokenKind::AShr => Some((BinaryOp::AShr, 9, false)),
        TokenKind::DotDot => Some((BinaryOp::Concat, 10, true)),
        TokenKind::Plus => Some((BinaryOp::Add, 11, false)),
        TokenKind::Minus => Some((BinaryOp::Sub, 11, false)),
        TokenKind::Star => Some((BinaryOp::Mul, 12, false)),
        TokenKind::Slash => Some((BinaryOp::Div, 12, false)),
        TokenKind::TildeSlash => Some((BinaryOp::IDiv, 12, false)),
        TokenKind::Percent => Some((BinaryOp::Mod, 12, false)),
        TokenKind::StarStar => Some((BinaryOp::Pow, 15, true)),
        _ => None,
    }
}
