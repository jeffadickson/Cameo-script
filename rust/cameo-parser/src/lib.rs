//! `cameo-parser`: Rust lexer, parser, and canonical `cameo.ast.v1` JSON AST serializer
//! synchronized with the .NET 11 Cameo 1.0 reference implementation (`Cameo.Runtime` / `Cameo`).

pub mod ast;
pub mod json;
pub mod lexer;
pub mod parser;

use ast::AstDocument;
use parser::Parser;

/// Parses a Cameo 1.0 source string into a canonical `AstDocument` (`cameo.ast.v1`).
pub fn parse(source: &str, file: &str) -> AstDocument {
    Parser::parse_source(source, file)
}

/// Parses a Cameo 1.0 source string and returns the canonical `cameo.ast.v1` pretty JSON string.
pub fn parse_to_json(source: &str, file: &str) -> String {
    parse(source, file).to_json_string()
}
