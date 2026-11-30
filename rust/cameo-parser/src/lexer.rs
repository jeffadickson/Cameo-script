//! Cameo 1.0 lexer synchronized with `src/Cameo.Runtime/Syntax/Lexer.cs`.

use crate::ast::Span;

#[derive(Debug, Clone, PartialEq)]
pub enum TokenKind {
    Eof,
    Ident(String),
    Int(i64),
    Float(f64),
    UnitLit(String),
    Str(String),
    InterpStr(String),
    // Keywords
    And, As, Break, Catch, Continue, Do, Else, Enum, Export, False, Fn, For, From,
    Function, Global, If, Implements, Import, In, Interface, Is, Let, Local, Match,
    Mut, Nil, Not, Or, Readonly, Record, Repeat, Return, Static, Then, True, Try,
    Type, Union, Until, Using, Var, While, With,
    // Operators & punctuation
    At,           // @
    Plus,         // +
    Minus,        // -
    Star,         // *
    Slash,        // /
    TildeSlash,   // ~/
    Percent,      // %
    StarStar,     // **
    Caret,        // ^
    Amp,          // &
    Pipe,         // |
    Tilde,        // ~
    Hash,         // #
    Bang,         // !
    Question,     // ?
    Eq,           // =
    EqEq,         // ==
    BangEq,       // != or ~=
    Lt,           // <
    Le,           // <=
    Gt,           // >
    Ge,           // >=
    Shl,          // <<
    Shr,          // >>
    AShr,         // >>>
    PlusEq,       // +=
    MinusEq,      // -=
    StarEq,       // *=
    SlashEq,      // /=
    PercentEq,    // %=
    AmpEq,        // &=
    PipeEq,       // |=
    CaretEq,      // ^=
    ShlEq,        // <<=
    ShrEq,        // >>=
    AShrEq,       // >>>=
    ConcatEq,     // ..=
    AndAnd,       // &&
    OrOr,         // ||
    PipeGt,       // |>
    QMarkQMark,   // ??
    QMarkDot,     // ?.
    FatArrow,     // =>
    Arrow,        // ->
    Dot,          // .
    DotDot,       // ..
    DotDotDot,    // ...
    Colon,        // :
    ColonColon,   // ::
    Comma,        // ,
    Semi,         // ;
    LParen,       // (
    RParen,       // )
    LBrace,       // {
    RBrace,       // }
    LBracket,     // [
    RBracket,     // ]
    HashLBracket, // #[
    HashLBrace,   // #{
    EqTilde,      // =~
    BangTilde,    // !~
    PlusMinus,    // +/- or ±
}

#[derive(Debug, Clone, PartialEq)]
pub struct Token {
    pub kind: TokenKind,
    pub span: Span,
}

pub struct Lexer<'a> {
    src: &'a str,
    bytes: &'a [u8],
    pos: usize,
    line: usize,
    col: usize,
}

impl<'a> Lexer<'a> {
    pub fn new(src: &'a str) -> Self {
        let mut pos = 0;
        if src.starts_with('\u{feff}') {
            pos = 3;
        }
        Self {
            src,
            bytes: src.as_bytes(),
            pos,
            line: 1,
            col: 1,
        }
    }

    pub fn tokenize_all(mut self) -> Result<Vec<Token>, (Span, String)> {
        let mut tokens = Vec::new();
        loop {
            let tok = self.next_token()?;
            let is_eof = tok.kind == TokenKind::Eof;
            tokens.push(tok);
            if is_eof {
                break;
            }
        }
        Ok(tokens)
    }

    fn peek(&self) -> Option<u8> {
        self.bytes.get(self.pos).copied()
    }

    fn peek_at(&self, offset: usize) -> Option<u8> {
        self.bytes.get(self.pos + offset).copied()
    }

    fn bump(&mut self) -> Option<u8> {
        let b = self.bytes.get(self.pos).copied()?;
        self.pos += 1;
        if b == b'\n' {
            self.line += 1;
            self.col = 1;
        } else {
            self.col += 1;
        }
        Some(b)
    }

    fn span(&self) -> Span {
        Span {
            line: self.line,
            col: self.col,
        }
    }

    fn skip_ws_and_comments(&mut self) -> Result<(), (Span, String)> {
        loop {
            while let Some(b) = self.peek() {
                if matches!(b, b' ' | b'\t' | b'\r' | b'\n') {
                    self.bump();
                } else {
                    break;
                }
            }
            if self.pos == 0 && self.bytes.starts_with(b"#!") {
                while let Some(b) = self.bump() {
                    if b == b'\n' {
                        break;
                    }
                }
                continue;
            }
            if self.peek() == Some(b'/') && self.peek_at(1) == Some(b'/') {
                while let Some(b) = self.bump() {
                    if b == b'\n' {
                        break;
                    }
                }
                continue;
            }
            if self.peek() == Some(b'/') && self.peek_at(1) == Some(b'*') {
                let start = self.span();
                self.bump();
                self.bump();
                let mut depth = 1usize;
                while depth > 0 {
                    match (self.peek(), self.peek_at(1)) {
                        (Some(b'/'), Some(b'*')) => {
                            self.bump();
                            self.bump();
                            depth += 1;
                        }
                        (Some(b'*'), Some(b'/')) => {
                            self.bump();
                            self.bump();
                            depth -= 1;
                        }
                        (Some(_), _) => {
                            self.bump();
                        }
                        (None, _) => {
                            return Err((start, "unterminated block comment".into()));
                        }
                    }
                }
                continue;
            }
            if self.peek() == Some(b'-') && self.peek_at(1) == Some(b'-') {
                while let Some(b) = self.bump() {
                    if b == b'\n' {
                        break;
                    }
                }
                continue;
            }
            break;
        }
        Ok(())
    }

    fn next_token(&mut self) -> Result<Token, (Span, String)> {
        self.skip_ws_and_comments()?;
        let sp = self.span();
        let Some(b) = self.peek() else {
            return Ok(Token { kind: TokenKind::Eof, span: sp });
        };

        // Interpolated strings $"...", $'...', $"""..."""
        if b == b'$' && matches!(self.peek_at(1), Some(b'"') | Some(b'\'')) {
            self.bump();
            let s = self.read_string(sp)?;
            return Ok(Token { kind: TokenKind::InterpStr(s), span: sp });
        }

        // Strings
        if b == b'"' || b == b'\'' {
            let s = self.read_string(sp)?;
            return Ok(Token { kind: TokenKind::Str(s), span: sp });
        }

        // Numbers (including optional unit suffix)
        if b.is_ascii_digit() || (b == b'.' && self.peek_at(1).is_some_and(|c| c.is_ascii_digit())) {
            return self.read_number(sp);
        }

        // Identifiers / keywords
        if b.is_ascii_alphabetic() || b == b'_' {
            let start = self.pos;
            while let Some(c) = self.peek() {
                if c.is_ascii_alphanumeric() || c == b'_' {
                    self.bump();
                } else {
                    break;
                }
            }
            let ident = &self.src[start..self.pos];
            let kind = match ident {
                "and" => TokenKind::And,
                "as" => TokenKind::As,
                "break" => TokenKind::Break,
                "catch" => TokenKind::Catch,
                "continue" => TokenKind::Continue,
                "do" => TokenKind::Do,
                "else" => TokenKind::Else,
                "enum" => TokenKind::Enum,
                "export" => TokenKind::Export,
                "false" => TokenKind::False,
                "fn" => TokenKind::Fn,
                "for" => TokenKind::For,
                "from" => TokenKind::From,
                "function" => TokenKind::Function,
                "global" => TokenKind::Global,
                "if" => TokenKind::If,
                "implements" => TokenKind::Implements,
                "import" => TokenKind::Import,
                "in" => TokenKind::In,
                "interface" => TokenKind::Interface,
                "is" => TokenKind::Is,
                "let" => TokenKind::Let,
                "local" => TokenKind::Local,
                "match" => TokenKind::Match,
                "mut" => TokenKind::Mut,
                "nil" => TokenKind::Nil,
                "not" => TokenKind::Not,
                "or" => TokenKind::Or,
                "readonly" => TokenKind::Readonly,
                "record" => TokenKind::Record,
                "repeat" => TokenKind::Repeat,
                "return" => TokenKind::Return,
                "static" => TokenKind::Static,
                "then" => TokenKind::Then,
                "true" => TokenKind::True,
                "try" => TokenKind::Try,
                "type" => TokenKind::Type,
                "union" => TokenKind::Union,
                "until" => TokenKind::Until,
                "using" => TokenKind::Using,
                "var" => TokenKind::Var,
                "while" => TokenKind::While,
                "with" => TokenKind::With,
                _ => TokenKind::Ident(ident.to_string()),
            };
            return Ok(Token { kind, span: sp });
        }

        // Multi-character operators (longest match)
        let kind = match (b, self.peek_at(1), self.peek_at(2), self.peek_at(3)) {
            (b'>', Some(b'>'), Some(b'>'), Some(b'=')) => {
                self.bump(); self.bump(); self.bump(); self.bump();
                TokenKind::AShrEq
            }
            (b'>', Some(b'>'), Some(b'>'), _) => {
                self.bump(); self.bump(); self.bump();
                TokenKind::AShr
            }
            (b'>', Some(b'>'), Some(b'='), _) => {
                self.bump(); self.bump(); self.bump();
                TokenKind::ShrEq
            }
            (b'<', Some(b'<'), Some(b'='), _) => {
                self.bump(); self.bump(); self.bump();
                TokenKind::ShlEq
            }
            (b'.', Some(b'.'), Some(b'='), _) => {
                self.bump(); self.bump(); self.bump();
                TokenKind::ConcatEq
            }
            (b'.', Some(b'.'), Some(b'.'), _) => {
                self.bump(); self.bump(); self.bump();
                TokenKind::DotDotDot
            }
            (b'+', Some(b'/'), Some(b'-'), _) => {
                self.bump(); self.bump(); self.bump();
                TokenKind::PlusMinus
            }
            (0xC2, Some(0xB1), _, _) => {
                self.bump(); self.bump();
                TokenKind::PlusMinus
            }
            (b'>', Some(b'>'), _, _) => { self.bump(); self.bump(); TokenKind::Shr }
            (b'<', Some(b'<'), _, _) => { self.bump(); self.bump(); TokenKind::Shl }
            (b'>', Some(b'='), _, _) => { self.bump(); self.bump(); TokenKind::Ge }
            (b'<', Some(b'='), _, _) => { self.bump(); self.bump(); TokenKind::Le }
            (b'=', Some(b'='), _, _) => { self.bump(); self.bump(); TokenKind::EqEq }
            (b'=', Some(b'>'), _, _) => { self.bump(); self.bump(); TokenKind::FatArrow }
            (b'=', Some(b'~'), _, _) => { self.bump(); self.bump(); TokenKind::EqTilde }
            (b'!', Some(b'='), _, _) => { self.bump(); self.bump(); TokenKind::BangEq }
            (b'!', Some(b'~'), _, _) => { self.bump(); self.bump(); TokenKind::BangTilde }
            (b'~', Some(b'='), _, _) => { self.bump(); self.bump(); TokenKind::BangEq }
            (b'~', Some(b'/'), _, _) => { self.bump(); self.bump(); TokenKind::TildeSlash }
            (b'+', Some(b'='), _, _) => { self.bump(); self.bump(); TokenKind::PlusEq }
            (b'-', Some(b'='), _, _) => { self.bump(); self.bump(); TokenKind::MinusEq }
            (b'-', Some(b'>'), _, _) => { self.bump(); self.bump(); TokenKind::Arrow }
            (b'*', Some(b'*'), _, _) => { self.bump(); self.bump(); TokenKind::StarStar }
            (b'*', Some(b'='), _, _) => { self.bump(); self.bump(); TokenKind::StarEq }
            (b'/', Some(b'='), _, _) => { self.bump(); self.bump(); TokenKind::SlashEq }
            (b'%', Some(b'='), _, _) => { self.bump(); self.bump(); TokenKind::PercentEq }
            (b'&', Some(b'&'), _, _) => { self.bump(); self.bump(); TokenKind::AndAnd }
            (b'&', Some(b'='), _, _) => { self.bump(); self.bump(); TokenKind::AmpEq }
            (b'|', Some(b'|'), _, _) => { self.bump(); self.bump(); TokenKind::OrOr }
            (b'|', Some(b'>'), _, _) => { self.bump(); self.bump(); TokenKind::PipeGt }
            (b'|', Some(b'='), _, _) => { self.bump(); self.bump(); TokenKind::PipeEq }
            (b'^', Some(b'='), _, _) => { self.bump(); self.bump(); TokenKind::CaretEq }
            (b'?', Some(b'?'), _, _) => { self.bump(); self.bump(); TokenKind::QMarkQMark }
            (b'?', Some(b'.'), _, _) => { self.bump(); self.bump(); TokenKind::QMarkDot }
            (b'.', Some(b'.'), _, _) => { self.bump(); self.bump(); TokenKind::DotDot }
            (b':', Some(b':'), _, _) => { self.bump(); self.bump(); TokenKind::ColonColon }
            (b'#', Some(b'['), _, _) => { self.bump(); self.bump(); TokenKind::HashLBracket }
            (b'#', Some(b'{'), _, _) => { self.bump(); self.bump(); TokenKind::HashLBrace }
            (b'@', _, _, _) => { self.bump(); TokenKind::At }
            (b'+', _, _, _) => { self.bump(); TokenKind::Plus }
            (b'-', _, _, _) => { self.bump(); TokenKind::Minus }
            (b'*', _, _, _) => { self.bump(); TokenKind::Star }
            (b'/', _, _, _) => { self.bump(); TokenKind::Slash }
            (b'%', _, _, _) => { self.bump(); TokenKind::Percent }
            (b'^', _, _, _) => { self.bump(); TokenKind::Caret }
            (b'&', _, _, _) => { self.bump(); TokenKind::Amp }
            (b'|', _, _, _) => { self.bump(); TokenKind::Pipe }
            (b'~', _, _, _) => { self.bump(); TokenKind::Tilde }
            (b'#', _, _, _) => { self.bump(); TokenKind::Hash }
            (b'!', _, _, _) => { self.bump(); TokenKind::Bang }
            (b'?', _, _, _) => { self.bump(); TokenKind::Question }
            (b'=', _, _, _) => { self.bump(); TokenKind::Eq }
            (b'<', _, _, _) => { self.bump(); TokenKind::Lt }
            (b'>', _, _, _) => { self.bump(); TokenKind::Gt }
            (b'.', _, _, _) => { self.bump(); TokenKind::Dot }
            (b':', _, _, _) => { self.bump(); TokenKind::Colon }
            (b',', _, _, _) => { self.bump(); TokenKind::Comma }
            (b';', _, _, _) => { self.bump(); TokenKind::Semi }
            (b'(', _, _, _) => { self.bump(); TokenKind::LParen }
            (b')', _, _, _) => { self.bump(); TokenKind::RParen }
            (b'{', _, _, _) => { self.bump(); TokenKind::LBrace }
            (b'}', _, _, _) => { self.bump(); TokenKind::RBrace }
            (b'[', _, _, _) => { self.bump(); TokenKind::LBracket }
            (b']', _, _, _) => { self.bump(); TokenKind::RBracket }
            (other, _, _, _) => {
                return Err((sp, format!("unexpected character '{}'", other as char)));
            }
        };

        Ok(Token { kind, span: sp })
    }

    fn read_string(&mut self, sp: Span) -> Result<String, (Span, String)> {
        let quote = self.bump().unwrap();
        // Triple-quoted raw string
        if quote == b'"' && self.peek() == Some(b'"') && self.peek_at(1) == Some(b'"') {
            self.bump();
            self.bump();
            if self.peek() == Some(b'\r') && self.peek_at(1) == Some(b'\n') {
                self.bump();
                self.bump();
            } else if self.peek() == Some(b'\n') {
                self.bump();
            }
            let start = self.pos;
            while self.pos < self.bytes.len() {
                if self.peek() == Some(b'"')
                    && self.peek_at(1) == Some(b'"')
                    && self.peek_at(2) == Some(b'"')
                {
                    let end = self.pos;
                    self.bump();
                    self.bump();
                    self.bump();
                    return Ok(self.src[start..end].to_string());
                }
                self.bump();
            }
            return Err((sp, "unterminated triple-quoted string".into()));
        }

        let mut out = String::new();
        while let Some(b) = self.bump() {
            if b == quote {
                return Ok(out);
            }
            if b == b'\n' {
                return Err((sp, "unterminated string literal".into()));
            }
            if b == b'\\' {
                let Some(esc) = self.bump() else {
                    return Err((sp, "unterminated escape sequence".into()));
                };
                match esc {
                    b'n' => out.push('\n'),
                    b'r' => out.push('\r'),
                    b't' => out.push('\t'),
                    b'\\' => out.push('\\'),
                    b'"' => out.push('"'),
                    b'\'' => out.push('\''),
                    b'0' => out.push('\0'),
                    b'x' => {
                        let h1 = self.bump().ok_or((sp, "truncated \\x escape".into()))?;
                        let h2 = self.bump().ok_or((sp, "truncated \\x escape".into()))?;
                        let hex = [h1, h2];
                        let s = std::str::from_utf8(&hex).map_err(|_| (sp, "invalid \\x escape".into()))?;
                        let v = u8::from_str_radix(s, 16).map_err(|_| (sp, "invalid \\x escape".into()))?;
                        out.push(v as char);
                    }
                    other => out.push(other as char),
                }
            } else if b < 0x80 {
                out.push(b as char);
            } else {
                // Multi-byte UTF-8
                self.pos -= 1;
                self.col -= 1;
                let ch = self.src[self.pos..].chars().next().unwrap();
                out.push(ch);
                self.pos += ch.len_utf8();
                self.col += 1;
            }
        }
        Err((sp, "unterminated string literal".into()))
    }

    fn read_number(&mut self, sp: Span) -> Result<Token, (Span, String)> {
        let start = self.pos;
        let mut is_hex = false;
        let mut is_float = false;

        if self.peek() == Some(b'0') && matches!(self.peek_at(1), Some(b'x') | Some(b'X')) {
            is_hex = true;
            self.bump();
            self.bump();
            while let Some(c) = self.peek() {
                if c.is_ascii_hexdigit() || c == b'_' {
                    self.bump();
                } else {
                    break;
                }
            }
        } else {
            while let Some(c) = self.peek() {
                if c.is_ascii_digit() || c == b'_' {
                    self.bump();
                } else {
                    break;
                }
            }
            if self.peek() == Some(b'.') && self.peek_at(1) != Some(b'.') {
                is_float = true;
                self.bump();
                while let Some(c) = self.peek() {
                    if c.is_ascii_digit() || c == b'_' {
                        self.bump();
                    } else {
                        break;
                    }
                }
            }
            if matches!(self.peek(), Some(b'e') | Some(b'E')) {
                // Check if exponent vs unit suffix (e.g., 10e-3 vs 5m)
                if matches!(self.peek_at(1), Some(b'+') | Some(b'-'))
                    || self.peek_at(1).is_some_and(|c| c.is_ascii_digit())
                {
                    is_float = true;
                    self.bump();
                    if matches!(self.peek(), Some(b'+') | Some(b'-')) {
                        self.bump();
                    }
                    while let Some(c) = self.peek() {
                        if c.is_ascii_digit() || c == b'_' {
                            self.bump();
                        } else {
                            break;
                        }
                    }
                }
            }
        }

        // Physical unit suffix (e.g., 2.5V, 100nF, 50Ω)
        if !is_hex
            && self.peek().is_some_and(|c| c.is_ascii_alphabetic() || c >= 0x80)
        {
            while let Some(c) = self.peek() {
                if c.is_ascii_alphanumeric() || c == b'_' || c >= 0x80 {
                    self.bump();
                } else {
                    break;
                }
            }
            return Ok(Token {
                kind: TokenKind::UnitLit(self.src[start..self.pos].to_string()),
                span: sp,
            });
        }

        let raw = self.src[start..self.pos].replace('_', "");
        if is_hex {
            let digits = &raw[2..];
            let v = u64::from_str_radix(digits, 16)
                .map_err(|e| (sp, format!("invalid hex integer '{raw}': {e}")))?;
            Ok(Token { kind: TokenKind::Int(v as i64), span: sp })
        } else if is_float {
            let v = raw.parse::<f64>()
                .map_err(|e| (sp, format!("invalid float '{raw}': {e}")))?;
            Ok(Token { kind: TokenKind::Float(v), span: sp })
        } else {
            let v = raw.parse::<i64>()
                .map_err(|e| (sp, format!("invalid integer '{raw}': {e}")))?;
            Ok(Token { kind: TokenKind::Int(v), span: sp })
        }
    }
}
