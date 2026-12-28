//! Differential conformance tests comparing the Rust `cameo-parser` JSON AST
//! (`cameo.ast.v1`) against the .NET 11 reference CLI (`cameo ast --no-check`).

use std::env;
use std::fs;
use std::path::{Path, PathBuf};
use std::process::Command;

use cameo_parser::json::{parse_json, JsonValue};

fn repo_root() -> PathBuf {
    let manifest_dir = PathBuf::from(env!("CARGO_MANIFEST_DIR"));
    manifest_dir.parent().unwrap().parent().unwrap().to_path_buf()
}

fn find_cameo_cli() -> Option<PathBuf> {
    if let Ok(p) = env::var("CAMEO_BIN") {
        let pb = PathBuf::from(p);
        if pb.exists() {
            return Some(pb);
        }
    }
    let root = repo_root();
    for rel in [
        "src/Cameo.Cli/bin/Release/net11.0/cameo",
        "src/Cameo.Cli/bin/Debug/net11.0/cameo",
    ] {
        let p = root.join(format!("{rel}{}", env::consts::EXE_SUFFIX));
        if p.exists() {
            return Some(p);
        }
    }
    None
}

fn run_csharp_ast(cli: &Path, file: &Path) -> JsonValue {
    let output = Command::new(cli)
        .arg("ast")
        .arg("--no-check")
        .arg(file)
        .output()
        .expect("failed to execute cameo CLI");
    let stdout = String::from_utf8(output.stdout).expect("non-utf8 stdout from cameo ast");
    assert!(
        output.status.success(),
        "cameo ast --no-check failed for {:?}: stderr={}",
        file,
        String::from_utf8_lossy(&output.stderr)
    );
    parse_json(&stdout).expect("invalid JSON from cameo ast")
}

/// Compares two `cameo.ast.v1` JSON trees structurally (ignoring `line`/`col` column
/// micro-differences on synthetic desugarings while verifying exact `kind`, `op`, `name`,
/// `value`, `attributes`, `params`, `types`, `exports`, and structure).
fn assert_ast_equiv(path: &str, cs: &JsonValue, rs: &JsonValue) {
    match (cs, rs) {
        (JsonValue::Null, JsonValue::Null) => {}
        (JsonValue::Bool(a), JsonValue::Bool(b)) => {
            assert_eq!(a, b, "bool mismatch at {path}");
        }
        (JsonValue::Int(a), JsonValue::Int(b)) => {
            assert_eq!(a, b, "int mismatch at {path}");
        }
        (JsonValue::Float(a), JsonValue::Float(b)) => {
            assert!((a - b).abs() < 1e-12, "float mismatch at {path}: cs={a} rs={b}");
        }
        (JsonValue::Str(a), JsonValue::Str(b)) => {
            assert_eq!(a, b, "string mismatch at {path}");
        }
        (JsonValue::Array(a), JsonValue::Array(b)) => {
            assert_eq!(
                a.len(),
                b.len(),
                "array length mismatch at {path}: cs={} rs={}",
                a.len(),
                b.len()
            );
            for (i, (av, bv)) in a.iter().zip(b.iter()).enumerate() {
                assert_ast_equiv(&format!("{path}[{i}]"), av, bv);
            }
        }
        (JsonValue::Object(a), JsonValue::Object(b)) => {
            // Check every key in C# reference except `col` (line numbers must match)
            for (k, av) in a {
                if k == "col" {
                    continue;
                }
                let bv = rs
                    .get(k)
                    .unwrap_or_else(|| panic!("missing key '{k}' in Rust AST at {path}"));
                assert_ast_equiv(&format!("{path}.{k}"), av, bv);
            }
            for (k, _) in b {
                if k == "col" {
                    continue;
                }
                assert!(
                    cs.get(k).is_some(),
                    "unexpected extra key '{k}' in Rust AST at {path}"
                );
            }
        }
        _ => panic!("type mismatch at {path}: cs={cs:?} rs={rs:?}"),
    }
}

#[test]
fn unit_high_leverage_features_parse_to_cameo_ast_v1() {
    let src = r#"
@formal
@contract(module = "alu", width = 32)
export fn sra32(a: SInt<32>, sh: Bv<5>) -> SInt<32> {
    var acc = a >>> 2
    acc >>>= 1
    let nested: List<List<List<integer>>> = [[[1]]]
    let inv = !false
    return acc
}
"#;
    let doc = cameo_parser::parse(src, "alu.cameo");
    assert!(doc.ok, "parse failed: {:?}", doc.diagnostics);
    let json = doc.to_json();
    assert_eq!(json.get("schema").and_then(|v| v.as_str()), Some("cameo.ast.v1"));
    assert_eq!(json.get("ok").and_then(|v| v.as_bool()), Some(true));
    assert_eq!(json.get("exports").and_then(|v| v.as_array()).map(|a| a.len()), Some(1));
}

#[test]
fn differential_conformance_against_csharp_cameo_ast() {
    let cli = find_cameo_cli()
        .expect("cameo CLI binary not found (run `dotnet build Cameo.slnx -c Release` first)");

    let corpus: &[(&str, &str)] = &[
        (
            "number_formats.cameo",
            r#"
let n = 255
let s = $"{n:04X} {n:02x} {n:08b} {7:02d} {0.125:.1%} {n:,} {1234.5:,.2f} {0.5:,%} {1.5:06.2f} {n:x}"
let t = $"{n:3d}: {n}"
return s, t
"#,
        ),
        (
            "number_separators.cameo",
            r#"
let a = 1_000_000
let b = 0xFF_FF
let c = 1_000.2_5
let d = 1_5e-1_0
return a, b, c, d
"#,
        ),
        (
            "hl001_ashr_and_generics.cameo",
            r#"
let a = -16 >>> 2
let b = 16 >>> 2
var v = -32
v >>>= 3
let nested: List<List<List<integer>>> = [[[1, 2]]]
return a, b, v
"#,
        ),
        (
            "hl002_hl003_bitvec_and_bit_intrinsics.cameo",
            r#"
fn add8(a: Bv<8>, b: Bv<8>) -> Bv<8> {
    return a + b
}
let x: Bv<8> = bit.bv(8, 0xFF)
let s: SInt<8> = bit.sint(8, -16)
let shifted: SInt<8> = s >>> 2
let hi: Bv<8> = bit.bits(x, 7, 0)
return add8(x, hi), shifted
"#,
        ),
        (
            "hl004_hl005_attributes_and_exports.cameo",
            r#"
@formal
@contract(module = "br_counter", width = 8)
export fn next_val(cur: Bv<8>, inc: Bv<8> = bit.bv(8, 1)) -> Bv<8> {
    return cur + inc
}

@invariant("non_zero")
let mask: Bv<8> = bit.bv(8, 0x0F)

@lemma("alias")
export type WordMap = {string: Bv<8> | SInt<8>}
"#,
        ),
        (
            "control_flow_and_expressions.cameo",
            r#"
fn demo(flag: boolean, n: integer) -> integer {
    var acc = 0
    let inv = !flag
    let f = 3.5
    let nothing = nil
    let casted = (acc as any)
    if inv {
        for i = 0, n, 1 {
            if i == 2 {
                continue
            }
            if i == 5 {
                break
            }
            acc += i
        }
    } else {
        while acc < n {
            acc = acc + 1
        }
    }
    for _, v in ipairs({1, 2}) {
        do {
            let _ = v
        }
    }
    let lam = (x: integer) -> integer => x + 1
    return lam(acc)
}
"#,
        ),
        (
            "formal_contract_prelude.cameo",
            r#"
@formal
@contract(module = "alu_sra", width = 32)
export fn sra_contract(rst: boolean, a: SInt<32>, shamt: Bv<5>, out: SInt<32>) -> boolean {
    @require("reset_init")
    let reset_req = implies(initstate(), rst)
    assume(reset_req)
    let expected: SInt<32> = a >>> shamt.toInt()
    @invariant("reset_hold")
    let holding = implies(rose(rst), stable(out))
    cover(out == expected, "sra_hit")
    assert_prop(holding, "reset_hold")
    return out == expected && prev(rst) == formal.past(rst, 1)
}
"#,
        ),
        (
            "stdlib_ergonomics_and_file_io.cameo",
            r#"
fn sync_check(path: string) -> boolean {
    let d = #{ "a": 1, "b": 2 }
    let _ = d.pop("a")
    let _ = d.setDefault("c", 3)
    d.update(#{ "d": 4 })
    let clamped = math.clamp(15, 0, 10)
    let g = math.gcd(48, 18)
    let padded = "42".padStart(4, "0")
    let idx = padded.indexOf("42")
    let v8: Bv<8> = bit.bv(8, 0x18)
    let z = bit.clz(v8) + bit.ctz(v8)
    let digest = crypto.sha256(padded)
    let words, err = hex.readmem(path)
    let _, jerr = json.load(path)
    let _, cerr = csv.load(path)
    let _, ferr = fs.readLines(path)
    return clamped == 10 && g == 6 && idx == 2 && z == 6 && digest != "" && err == nil && jerr == nil && cerr == nil && ferr == nil && words != nil
}
"#,
        ),
        (
            "engineering_interpolation.cameo",
            r#"
let n = 1000
let lines = $"""
    {{data}} {n:.3f} {n:.4e} {n:,} {n:.2%} {n:.1eng} {n:.2si}
    """
let xs = [n]
let ys = [...xs, 0]
"#,
        ),
        (
            "tagged_templates.cameo",
            r#####"
let doc = { markup = (parts: List<string>, values: List<any>) -> string => parts.join("|") }
fn tag(parts: List<string>, values: List<any>) -> string {
    return parts.join("|")
}
let name = "x"
let plain = tag$"no holes"
let a = tag$"{name}{name}"
let u = tag$"\u{41}{name}"
let b = tag$'it\'s {{raw}} 100% {name.upper()} \t{1.5:.2f}!'
let c = doc.markup$"""
    = Results for {name}
    "quoted" \n {tag$"nested {tag$"deep {name}"} }}"}
    """
let d = tag$"""outer {tag$"""
    it's {name}
    """} {{end}}"""
let e = $"plain {tag$"in {name}"} and {name.format("}")}"
tag$"statement {name}".upper()
"#####,
        ),
        (
            "tolerance_and_string_methods.cameo",
            r#"
fn parse_spec(raw: string) -> boolean {
    let r = 10kOhm +/- 5%
    let v = 5V ± 0.1V
    let name = raw.trim("/").removeprefix("reg_").removesuffix(".hex")
    let a, sep, b = name.partition(":")
    let cap = a.capitalize()
    let ok = cap.isalpha() && "123".isdigit() && name.count(":") >= 0
    return ok && r != nil && v != nil && sep != "" && b != ""
}
"#,
        ),
    ];

    let tmp_dir = env::temp_dir().join(format!("cameo-diff-rs-{}", std::process::id()));
    fs::create_dir_all(&tmp_dir).unwrap();

    for (name, src) in corpus {
        let file = tmp_dir.join(name);
        fs::write(&file, src).unwrap();
        let file_str = file.to_string_lossy().to_string();

        let cs_json = run_csharp_ast(&cli, &file);
        let rs_doc = cameo_parser::parse(src, &file_str);
        assert!(
            rs_doc.ok,
            "Rust parser failed on {name}: {:?}",
            rs_doc.diagnostics
        );
        let rs_json = rs_doc.to_json();

        assert_ast_equiv(name, &cs_json, &rs_json);
    }

    let _ = fs::remove_dir_all(&tmp_dir);
}
