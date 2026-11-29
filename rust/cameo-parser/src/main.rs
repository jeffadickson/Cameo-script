use std::env;
use std::fs;
use std::process;

fn main() {
    let args: Vec<String> = env::args().skip(1).collect();
    if args.len() != 1 {
        eprintln!("usage: cameo-parser <file.cameo>");
        process::exit(2);
    }
    let path = &args[0];
    let src = match fs::read_to_string(path) {
        Ok(s) => s,
        Err(e) => {
            eprintln!("error reading '{path}': {e}");
            process::exit(2);
        }
    };
    let doc = cameo_parser::parse(&src, path);
    print!("{}", doc.to_json_string());
    if !doc.ok {
        process::exit(1);
    }
}
