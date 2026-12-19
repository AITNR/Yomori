use std::env;
use std::fs;
use std::path::Path;

fn main() {
    let manifest = Path::new("..").join("src").join("Yomori.App").join("mas-components.json");
    println!("cargo:rerun-if-changed={}", manifest.display());
    println!("cargo:rerun-if-env-changed=YOMORI_MAS_COMPONENTS_MANIFEST");
    let out = Path::new(&env::var("OUT_DIR").expect("OUT_DIR")).join("mas_components.json");
    let source = env::var_os("YOMORI_MAS_COMPONENTS_MANIFEST")
        .map(std::path::PathBuf::from)
        .unwrap_or(manifest);
    match fs::read(&source) {
        Ok(bytes) if bytes.len() <= 16 * 1024 * 1024 => {
            fs::write(&out, bytes).expect("write embedded manifest");
        }
        _ => {
            // No trusted build manifest means component sync fails closed. The rest of the
            // agent still builds and runs local workflows.
            fs::write(&out, b"{}").expect("write empty manifest");
        }
    }
}
