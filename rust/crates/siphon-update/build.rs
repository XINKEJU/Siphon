//! 把发布公钥烘进二进制。
//!
//! 公钥不是秘密，但**必须随二进制一起发布**：验签时用它判断「这个更新包是不是
//! 我们签的」。运行时可以用 `SIPHON_UPDATE_PUBLIC_KEY` 覆盖（开发演练用），
//! 编译期优先取同名环境变量，其次取仓库里的 `keys/update-public-key.txt`。
//!
//! 两者都不存在时构建仍应成功 —— 只是自动安装对自定义源不可用，这与
//! 「构建没有走发布签名流程」是同一件事，不该让 `cargo build` 失败。

use std::path::Path;

fn main() {
    let key_path = Path::new("../../keys/update-public-key.txt");
    println!("cargo:rerun-if-changed={}", key_path.display());
    println!("cargo:rerun-if-env-changed=SIPHON_UPDATE_PUBLIC_KEY");

    let from_env = std::env::var("SIPHON_UPDATE_PUBLIC_KEY")
        .ok()
        .map(|value| value.trim().to_string())
        .filter(|value| !value.is_empty());
    let from_file = std::fs::read_to_string(key_path)
        .ok()
        .map(|value| value.trim().to_string())
        .filter(|value| !value.is_empty());

    match from_env.or(from_file) {
        Some(key) => {
            println!("cargo:rustc-env=SIPHON_UPDATE_PUBLIC_KEY_BAKED={key}");
            println!(
                "cargo:warning=已内置更新公钥（{}…）",
                &key[..key.len().min(8)]
            );
        }
        None => {
            println!(
                "cargo:warning=未找到更新公钥：自定义更新源只能检查、不能自动安装。\
                 运行 rust/scripts/update-keygen.sh 生成一对发布密钥。"
            );
        }
    }
}
