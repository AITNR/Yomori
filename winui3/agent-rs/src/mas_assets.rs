//! 跨机 MAS 组件按需同步（目标代理侧）。
//!
//! 信任依据只有编译期嵌入的构建清单（build.rs 读取本次构建写入的
//! mas-components.json）。控制器下发的 begin/data 只能选择清单里固定的组件名、
//! SHA-256 与字节数，不能提供 URL、路径或覆盖目标。传输完成后在临时目录校验
//! 摘要、大小、归档条目与许可文件，再原子切换到版本目录；任何失败都保留旧版。

use crate::log::AgentLog;
use crate::proto::Frame;
use crate::session::SessionOutput;
use crate::zip_safe;
use serde::de::{self, Deserialize, Deserializer, MapAccess, Visitor};
use serde_json::{json, Map, Value};
use std::collections::{HashMap, HashSet};
use std::ffi::OsStr;
use std::fmt;
use std::fs::{self, File, OpenOptions};
use std::io::{Read, Write};
use std::marker::PhantomData;
use std::os::raw::c_void;
use std::os::windows::ffi::OsStrExt;
use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
use std::path::{Component, Path, PathBuf};
use std::ptr;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::{self, SyncSender, TrySendError};
use std::sync::{Arc, Mutex};
use std::thread;

pub const ASSET_CHUNK_BYTES: usize = 64 * 1024;
const ASSET_QUEUE: usize = 8;
const MAX_ASSET_BYTES: u64 = 8 * 1024 * 1024 * 1024;
const MAX_SERVICE_PLUGINS: usize = 64;
const MAX_SERVICE_CONFIG_BYTES: usize = 512 * 1024;
const MAX_TOTAL_SERVICE_CONFIG_BYTES: usize = 4 * 1024 * 1024;
const MANIFEST: &[u8] = include_bytes!(concat!(env!("OUT_DIR"), "/mas_components.json"));
const ADMIN_POLICY: &[u8] = include_bytes!(concat!(env!("CARGO_MANIFEST_DIR"), "/../mas-host/admin_policy.json"));
const ADMIN_POLICY_VERSION: u64 = 1;
const EXECUTION_ORDINARY: &str = "ordinary";
const EXECUTION_INHERIT_ADMIN: &str = "inherit-admin";
const TREE_SEAL_FILE: &str = ".files";
const TREE_READY_FILE: &str = ".ready";
const TREE_COMPONENT_FILE: &str = ".component.json";
const MAX_TREE_SEAL_BYTES: u64 = 16 * 1024 * 1024;
const MAX_TREE_FILES: usize = 20_000;
const FILE_ATTRIBUTE_REPARSE_POINT: u32 = 0x400;

fn invalid(message: &str) -> String {
    message.to_string()
}

fn valid_hash(value: &str) -> bool {
    value.len() == 64 && value.bytes().all(|byte| byte.is_ascii_digit() || (b'a'..=b'f').contains(&byte))
}

fn valid_execution_id(value: &str) -> bool {
    value.len() == 32 && value.bytes().all(|byte| byte.is_ascii_digit() || (b'a'..=b'f').contains(&byte))
}

fn valid_command_id(value: &str) -> bool {
    !value.is_empty()
        && value.len() <= 128
        && value.bytes().all(|byte| byte.is_ascii_alphanumeric() || matches!(byte, b'-' | b'_' | b'.'))
}

fn valid_sid(value: &str) -> bool {
    if value.len() > 184 {
        return false;
    }
    let Some(rest) = value.strip_prefix("S-1-") else { return false };
    if rest.is_empty() {
        return false;
    }
    rest.split('-').all(|part| {
        !part.is_empty() && part.len() <= 10 && part.bytes().all(|byte| byte.is_ascii_digit())
    })
}

fn valid_package(value: &str) -> bool {
    let Some(rest) = value.strip_prefix("auto-mas-") else { return false };
    !rest.is_empty()
        && value.len() <= 91
        && rest.as_bytes()[0].is_ascii_lowercase()
        && rest.bytes().all(|b| b.is_ascii_lowercase() || b.is_ascii_digit() || b == b'-')
}

fn valid_module(value: &str) -> bool {
    let bytes = value.as_bytes();
    !bytes.is_empty()
        && bytes.len() <= 64
        && (bytes[0].is_ascii_lowercase() || bytes[0] == b'_')
        && bytes.iter().all(|b| b.is_ascii_lowercase() || b.is_ascii_digit() || *b == b'_')
}

fn valid_entry(value: &str) -> bool {
    !value.is_empty()
        && value.len() <= 160
        && !value.starts_with('/')
        && !value.contains('\\')
        && value.split('/').all(|part| !part.is_empty() && part != "." && part != "..")
        && !value.bytes().any(|b| b < 0x20 || b == b':')
}

struct UniqueMap<T>(HashMap<String, T>);

impl<'de, T: Deserialize<'de>> Deserialize<'de> for UniqueMap<T> {
    fn deserialize<D>(deserializer: D) -> Result<Self, D::Error>
    where
        D: Deserializer<'de>,
    {
        struct UniqueMapVisitor<T>(PhantomData<T>);

        impl<'de, T: Deserialize<'de>> Visitor<'de> for UniqueMapVisitor<T> {
            type Value = UniqueMap<T>;

            fn expecting(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
                formatter.write_str("a JSON object without duplicate keys")
            }

            fn visit_map<A>(self, mut map: A) -> Result<Self::Value, A::Error>
            where
                A: MapAccess<'de>,
            {
                let mut values = HashMap::new();
                while let Some((key, value)) = map.next_entry::<String, T>()? {
                    if values.insert(key, value).is_some() {
                        return Err(de::Error::custom("duplicate administrator policy field"));
                    }
                }
                Ok(UniqueMap(values))
            }
        }

        deserializer.deserialize_map(UniqueMapVisitor(PhantomData))
    }
}

#[derive(serde::Deserialize)]
#[serde(deny_unknown_fields)]
struct RawAdminPlugin {
    module: String,
    script_type: String,
    repository: String,
    #[serde(rename = "ref")]
    git_ref: String,
}

struct RawAdminPolicy {
    version: u64,
    plugins: UniqueMap<RawAdminPlugin>,
}

impl<'de> Deserialize<'de> for RawAdminPolicy {
    fn deserialize<D>(deserializer: D) -> Result<Self, D::Error>
    where
        D: Deserializer<'de>,
    {
        struct PolicyVisitor;

        impl<'de> Visitor<'de> for PolicyVisitor {
            type Value = RawAdminPolicy;

            fn expecting(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
                formatter.write_str("an administrator policy object")
            }

            fn visit_map<A>(self, mut map: A) -> Result<Self::Value, A::Error>
            where
                A: MapAccess<'de>,
            {
                let mut version = None;
                let mut plugins = None;
                while let Some(key) = map.next_key::<String>()? {
                    match key.as_str() {
                        "version" => {
                            if version.is_some() {
                                return Err(de::Error::custom("duplicate administrator policy field"));
                            }
                            version = Some(map.next_value::<u64>()?);
                        }
                        "plugins" => {
                            if plugins.is_some() {
                                return Err(de::Error::custom("duplicate administrator policy field"));
                            }
                            plugins = Some(map.next_value::<UniqueMap<RawAdminPlugin>>()?);
                        }
                        _ => {
                            let _: de::IgnoredAny = map.next_value()?;
                            return Err(de::Error::unknown_field(&key, &["version", "plugins"]));
                        }
                    }
                }
                Ok(RawAdminPolicy {
                    version: version.ok_or_else(|| de::Error::missing_field("version"))?,
                    plugins: plugins.ok_or_else(|| de::Error::missing_field("plugins"))?,
                })
            }
        }

        deserializer.deserialize_map(PolicyVisitor)
    }
}

#[derive(Clone, Debug, PartialEq, Eq)]
struct AdminPlugin {
    module: String,
    script_type: String,
    repository: String,
    git_ref: String,
}

#[derive(Clone, Debug)]
struct AdminPolicy {
    version: u64,
    plugins: HashMap<String, AdminPlugin>,
}

fn valid_policy_repository(value: &str) -> bool {
    let Some(rest) = value.strip_prefix("https://github.com/AUTO-MAS-Project/") else {
        return false;
    };
    !rest.is_empty()
        && rest.len() <= 100
        && !rest.ends_with(".git")
        && rest.bytes().all(|byte| byte.is_ascii_alphanumeric() || matches!(byte, b'.' | b'_' | b'-'))
}

fn valid_script_type(value: &str) -> bool {
    !value.is_empty()
        && value.chars().count() <= 128
        && value.chars().all(|ch| ch >= '\u{20}' && ch != '\u{7f}')
}

fn valid_policy_ref(value: &str) -> bool {
    value.len() == 40 && value.bytes().all(|byte| byte.is_ascii_digit() || (b'a'..=b'f').contains(&byte))
}

fn parse_admin_policy(bytes: &[u8]) -> Result<AdminPolicy, String> {
    if bytes.is_empty() || bytes.len() > 64 * 1024 {
        return Err("固定管理员策略大小无效".to_string());
    }
    let raw: RawAdminPolicy = serde_json::from_slice(bytes).map_err(|_| "固定管理员策略不是合法 JSON".to_string())?;
    if raw.version != ADMIN_POLICY_VERSION {
        return Err("固定管理员策略版本不受支持".to_string());
    }
    if raw.plugins.0.is_empty() || raw.plugins.0.len() > 64 {
        return Err("固定管理员策略插件表无效".to_string());
    }
    let mut plugins = HashMap::with_capacity(raw.plugins.0.len());
    for (package, entry) in raw.plugins.0 {
        if !valid_package(&package) {
            return Err("固定管理员策略包含无效包名".to_string());
        }
        if !valid_module(&entry.module) {
            return Err(format!("固定管理员策略中 {package} 的模块名无效"));
        }
        if !valid_script_type(&entry.script_type) {
            return Err(format!("固定管理员策略中 {package} 的脚本类型无效"));
        }
        if !valid_policy_repository(&entry.repository) {
            return Err(format!("固定管理员策略中 {package} 的仓库无效"));
        }
        if !valid_policy_ref(&entry.git_ref) {
            return Err(format!("固定管理员策略中 {package} 的提交摘要无效"));
        }
        plugins.insert(package, AdminPlugin {
            module: entry.module,
            script_type: entry.script_type,
            repository: entry.repository,
            git_ref: entry.git_ref,
        });
    }
    Ok(AdminPolicy { version: raw.version, plugins })
}

fn embedded_admin_policy() -> Result<&'static AdminPolicy, String> {
    static POLICY_CACHE: std::sync::OnceLock<Result<AdminPolicy, String>> = std::sync::OnceLock::new();
    POLICY_CACHE.get_or_init(|| parse_admin_policy(ADMIN_POLICY)).as_ref().map_err(Clone::clone)
}

pub fn enabled() -> bool {
    std::env::var("YOMORI_ENABLE_REMOTE_MAS").map(|v| v == "1").unwrap_or(false)
}

#[derive(Clone)]
pub struct TrustedAsset {
    pub name: String,
    pub hash: String,
    pub bytes: u64,
    pub entry: String,
    pub module: String,
    pub runtime: bool,
    pub tree_sha256: Option<String>,
    pub metadata: Option<String>,
}

#[derive(Clone)]
pub struct Manifest {
    runtime: Option<TrustedAsset>,
    plugins: HashMap<String, TrustedAsset>,
    services: Option<Value>,
}

impl Manifest {
    pub fn resolve(&self, name: &str, hash: &str, bytes: u64) -> Result<TrustedAsset, String> {
        if !valid_hash(hash) || bytes == 0 || bytes > MAX_ASSET_BYTES {
            return Err("组件摘要或大小无效".to_string());
        }
        let asset = if name == "mas-runtime" {
            self.runtime.as_ref().ok_or_else(|| "构建清单缺少 MAS 运行环境".to_string())?
        } else {
            if !valid_package(name) {
                return Err("组件名称无效".to_string());
            }
            self.plugins.get(name).ok_or_else(|| "组件不在当前构建清单中".to_string())?
        };
        if asset.hash != hash || asset.bytes != bytes {
            return Err("组件摘要或大小与构建清单不一致".to_string());
        }
        Ok(asset.clone())
    }

    pub fn resolve_identity(&self, name: &str, hash: &str) -> Result<TrustedAsset, String> {
        if !valid_hash(hash) || !valid_package(name) {
            return Err("受信组件身份无效".to_string());
        }
        let asset = self.plugins.get(name).ok_or_else(|| "组件不在当前构建清单中".to_string())?;
        if asset.hash != hash {
            return Err("组件摘要与当前构建清单不一致".to_string());
        }
        Ok(asset.clone())
    }

    pub fn empty() -> Self {
        Self { runtime: None, plugins: HashMap::new(), services: None }
    }
}

fn parse_hash_bytes(node: &Value) -> Result<(String, u64), String> {
    let hash = node.get("sha256").and_then(Value::as_str).unwrap_or("").trim().to_string();
    let bytes = node.get("bytes").and_then(Value::as_u64).unwrap_or(0);
    if !valid_hash(&hash) || bytes == 0 || bytes > MAX_ASSET_BYTES {
        return Err("组件清单摘要或大小无效".to_string());
    }
    Ok((hash, bytes))
}

fn parse_tree_sha256(node: &Value, label: &str) -> Result<Option<String>, String> {
    match node.get("tree_sha256") {
        None | Some(Value::Null) => Ok(None),
        Some(Value::String(value)) if valid_hash(value) => Ok(Some(value.clone())),
        Some(_) => Err(format!("{label} 的版本封条摘要无效")),
    }
}

fn validate_execution_fields(node: &Value, label: &str, plugin: bool) -> Result<(), String> {
    let tree = parse_tree_sha256(node, label)?;
    let privilege = match node.get("execution_privilege") {
        None | Some(Value::Null) => None,
        Some(Value::String(value))
            if value == EXECUTION_ORDINARY || value == EXECUTION_INHERIT_ADMIN =>
            Some(value),
        Some(_) => return Err(format!("{label} 的执行权限档无效")),
    };
    let policy_version = match node.get("policy_version") {
        None | Some(Value::Null) => None,
        Some(Value::Number(value)) if value.as_u64() == Some(ADMIN_POLICY_VERSION) => Some(ADMIN_POLICY_VERSION),
        Some(_) => return Err(format!("{label} 的执行策略版本无效")),
    };
    if plugin {
        if tree.is_some() != privilege.is_some() || tree.is_some() != policy_version.is_some() {
            return Err(format!("{label} 的版本封条与执行策略字段不完整"));
        }
    } else {
        if privilege.is_some() || policy_version.is_some() {
            return Err(format!("{label} 不应声明执行权限档"));
        }
    }
    if let Some(value) = node.get("requires_elevation") {
        if !value.is_null() && !value.is_boolean() {
            return Err(format!("{label} 的 requires_elevation 字段无效"));
        }
    }
    Ok(())
}

pub fn parse_manifest(bytes: &[u8]) -> Result<Manifest, String> {
    let root: Value = serde_json::from_slice(bytes).map_err(|_| "嵌入的组件清单不是合法 JSON".to_string())?;
    let object = root.as_object().ok_or_else(|| "嵌入的组件清单格式无效".to_string())?;
    if object.is_empty() {
        return Ok(Manifest::empty());
    }
    if object.get("schema").and_then(Value::as_u64) != Some(2) {
        return Err("嵌入的组件清单版本不受支持".to_string());
    }
    let runtime_node = object.get("runtime").ok_or_else(|| "嵌入的组件清单缺少运行环境".to_string())?;
    let (runtime_hash, runtime_bytes) = parse_hash_bytes(runtime_node)?;
    let entry = runtime_node.get("entry").and_then(Value::as_str).unwrap_or("").trim().to_string();
    if !valid_entry(&entry) {
        return Err("MAS 运行环境入口无效".to_string());
    }
    validate_execution_fields(runtime_node, "MAS 运行环境", false)?;
    let runtime = TrustedAsset {
        name: "mas-runtime".to_string(),
        hash: runtime_hash.clone(),
        bytes: runtime_bytes,
        entry,
        module: String::new(),
        runtime: true,
        tree_sha256: parse_tree_sha256(runtime_node, "MAS 运行环境")?,
        metadata: None,
    };
    let plugins_node = object.get("plugins").and_then(Value::as_object)
        .ok_or_else(|| "嵌入的组件清单缺少插件表".to_string())?;
    let tag = object.get("tag").and_then(Value::as_str).unwrap_or("").trim().to_string();
    if tag.is_empty() || tag.len() > 120 || tag.chars().any(|c| c.is_control() || c.is_whitespace() || c == '/' || c == '\\') {
        return Err("组件清单 tag 无效".to_string());
    }
    let services = object.get("services").filter(|value| !value.is_null()).cloned();
    let mut plugins = HashMap::new();
    for (name, node) in plugins_node {
        if !valid_package(name) {
            return Err(format!("组件清单包含无效插件名：{name}"));
        }
        let (hash, bytes) = parse_hash_bytes(node)?;
        let module = node.get("module").and_then(Value::as_str).unwrap_or("").trim().to_string();
        if !valid_module(&module) {
            return Err(format!("组件 {name} 的模块名无效"));
        }
        let mut entry = node.get("entry").and_then(Value::as_str).unwrap_or("").trim().to_string();
        if entry.is_empty() {
            entry = format!("src/{module}/__init__.py");
        }
        if !valid_entry(&entry) || entry != format!("src/{module}/__init__.py") {
            return Err(format!("组件 {name} 的入口无效"));
        }
        let license = node.get("license").and_then(Value::as_str).unwrap_or("").trim().to_string();
        let source = node.get("source").and_then(Value::as_str).unwrap_or("").trim().to_string();
        if license.is_empty() || license.len() > 120 || source.is_empty() || source.len() > 400 {
            return Err(format!("组件 {name} 缺少许可或来源"));
        }
        validate_execution_fields(node, &format!("组件 {name}"), true)?;
        let mut metadata = node.as_object().cloned().unwrap_or_else(Map::new);
        metadata.insert("tag".into(), Value::String(tag.clone()));
        metadata.insert("runtime_sha256".into(), Value::String(runtime_hash.clone()));
        metadata.insert("runtime_bytes".into(), Value::from(runtime_bytes));
        metadata.insert("bytes".into(), Value::from(bytes));
        metadata.insert("entry".into(), Value::String(entry.clone()));
        let metadata_text = serde_json::to_string(&Value::Object(metadata)).map_err(|e| e.to_string())?;
        plugins.insert(name.clone(), TrustedAsset {
            name: name.clone(),
            hash,
            bytes,
            entry,
            module,
            runtime: false,
            tree_sha256: parse_tree_sha256(node, &format!("组件 {name}"))?,
            metadata: Some(metadata_text),
        });
    }
    if plugins.values().any(|plugin| plugin.tree_sha256.is_some()) && runtime.tree_sha256.is_none() {
        return Err("MAS 运行环境缺少版本封条摘要".to_string());
    }
    Ok(Manifest { runtime: Some(runtime), plugins, services })
}

fn embedded_manifest() -> Result<Manifest, String> {
    static MANIFEST_CACHE: std::sync::OnceLock<Result<Manifest, String>> = std::sync::OnceLock::new();
    MANIFEST_CACHE.get_or_init(|| parse_manifest(MANIFEST)).clone()
}

pub(crate) fn component_root() -> PathBuf {
    std::env::var_os("ProgramFiles")
        .map(PathBuf::from)
        .unwrap_or_else(|| PathBuf::from(r"C:\Program Files"))
        .join("Yomori.Components")
        .join("MAS")
}

pub fn asset_directory(asset: &TrustedAsset) -> PathBuf {
    component_root().join(&asset.name).join(&asset.hash)
}

fn has_license(directory: &Path) -> bool {
    let Ok(entries) = fs::read_dir(directory) else { return false };
    entries.flatten().any(|entry| {
        entry.file_name().to_string_lossy().to_ascii_uppercase().starts_with("LICENSE")
            && fs::symlink_metadata(entry.path())
                .map(|meta| meta.is_file() && meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT == 0)
                .unwrap_or(false)
    })
}

fn is_root_management(relative: &str) -> bool {
    matches!(relative, TREE_READY_FILE | TREE_COMPONENT_FILE | TREE_SEAL_FILE)
}

fn plain_symlink_metadata(path: &Path) -> Result<fs::Metadata, String> {
    let metadata = fs::symlink_metadata(path)
        .map_err(|error| format!("检查 MAS 组件路径失败（{}）：{error}", path.display()))?;
    if metadata.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0 {
        return Err(format!("MAS 组件路径包含符号链接、联接点或重解析点：{}", path.display()));
    }
    Ok(metadata)
}

fn validate_plain_absolute_path(path: &Path, final_directory: bool) -> Result<(), String> {
    let mut has_prefix = false;
    let mut has_root = false;
    for component in path.components() {
        match component {
            Component::Prefix(_) if !has_prefix && !has_root => has_prefix = true,
            Component::RootDir if has_prefix && !has_root => has_root = true,
            Component::Normal(_) if has_root => {}
            _ => return Err("MAS 组件路径必须是无相对段的绝对路径".to_string()),
        }
    }
    if !has_root {
        return Err("MAS 组件路径缺少根目录".to_string());
    }
    let components: Vec<Component<'_>> = path.components().collect();
    let mut current = PathBuf::new();
    for (index, component) in components.iter().enumerate() {
        match component {
            Component::Prefix(_) => {
                current.push(component.as_os_str());
                continue;
            }
            Component::RootDir | Component::Normal(_) => current.push(component.as_os_str()),
            _ => return Err("MAS 组件路径包含无效段".to_string()),
        }
        let metadata = plain_symlink_metadata(&current)?;
        let is_last = index + 1 == components.len();
        if !metadata.is_dir() && (!is_last || final_directory) {
            return Err(format!("MAS 组件路径段不是目录：{}", current.display()));
        }
    }
    Ok(())
}

fn checked_asset_directory(root: &Path, asset: &TrustedAsset) -> Result<PathBuf, String> {
    validate_plain_absolute_path(root, true)?;
    verify_shared_acl_path(root)?;
    let root_canonical = fs::canonicalize(root)
        .map_err(|error| format!("解析 MAS 组件根目录失败（{}）：{error}", root.display()))?;
    let parent = root.join(&asset.name);
    let parent_metadata = plain_symlink_metadata(&parent)?;
    if !parent_metadata.is_dir() {
        return Err(format!("MAS 组件包目录不是目录：{}", parent.display()));
    }
    let directory = parent.join(&asset.hash);
    let directory_metadata = plain_symlink_metadata(&directory)?;
    if !directory_metadata.is_dir() {
        return Err(format!("MAS 组件版本目录不是目录：{}", directory.display()));
    }
    let canonical = fs::canonicalize(&directory)
        .map_err(|error| format!("解析 MAS 组件目录失败（{}）：{error}", directory.display()))?;
    if !canonical.starts_with(&root_canonical) {
        return Err("MAS 组件目录越出组件根目录".to_string());
    }
    Ok(canonical)
}

fn valid_tree_relative_path(relative: &str) -> bool {
    !relative.is_empty()
        && !relative.contains('\\')
        && !relative.contains(':')
        && zip_safe::validate_entry_name(relative.as_bytes()).is_ok()
}

struct PlainTree {
    files: Vec<(String, PathBuf)>,
    dirs: Vec<(String, PathBuf)>,
}

fn walk_tree_plain(directory: &Path) -> Result<PlainTree, String> {
    fn visit(
        current: &Path,
        prefix: &str,
        files: &mut Vec<(String, PathBuf)>,
        dirs: &mut Vec<(String, PathBuf)>,
    ) -> Result<(), String> {
        let entries = fs::read_dir(current)
            .map_err(|error| format!("读取 MAS 组件目录失败（{}）：{error}", current.display()))?;
        let mut entries: Vec<fs::DirEntry> = entries
            .collect::<Result<Vec<_>, _>>()
            .map_err(|error| format!("枚举 MAS 组件目录失败（{}）：{error}", current.display()))?;
        entries.sort_by(|left, right| left.file_name().cmp(&right.file_name()));
        for entry in entries {
            let name = entry.file_name().into_string()
                .map_err(|_| format!("MAS 组件目录包含非 UTF-8 文件名：{}", current.display()))?;
            let relative = if prefix.is_empty() { name } else { format!("{prefix}/{name}") };
            if !valid_tree_relative_path(&relative) {
                return Err(format!("MAS 组件目录包含无效相对路径：{relative}"));
            }
            let path = entry.path();
            let metadata = plain_symlink_metadata(&path)?;
            if metadata.is_dir() {
                if dirs.len() + files.len() >= MAX_TREE_FILES * 2 {
                    return Err("MAS 组件目录条目数量超过上限".to_string());
                }
                dirs.push((relative.clone(), path.clone()));
                visit(&path, &relative, files, dirs)?;
            } else if metadata.is_file() {
                if files.len() >= MAX_TREE_FILES {
                    return Err("MAS 组件文件数量超过上限".to_string());
                }
                files.push((relative, path));
            } else {
                return Err(format!("MAS 组件目录包含不支持的文件类型：{relative}"));
            }
        }
        Ok(())
    }

    let mut tree = PlainTree { files: Vec::new(), dirs: Vec::new() };
    visit(directory, "", &mut tree.files, &mut tree.dirs)?;
    Ok(tree)
}

fn read_bounded_plain_file(path: &Path, limit: u64) -> Result<Vec<u8>, String> {
    let metadata = plain_symlink_metadata(path)?;
    if !metadata.is_file() {
        return Err(format!("MAS 组件路径不是普通文件：{}", path.display()));
    }
    if metadata.len() > limit {
        return Err(format!("MAS 组件文件超过大小上限：{}", path.display()));
    }
    let mut file = File::open(path)
        .map_err(|error| format!("打开 MAS 组件文件失败（{}）：{error}", path.display()))?;
    let mut bytes = Vec::with_capacity(metadata.len() as usize);
    file.read_to_end(&mut bytes)
        .map_err(|error| format!("读取 MAS 组件文件失败（{}）：{error}", path.display()))?;
    if bytes.len() as u64 > limit {
        return Err(format!("MAS 组件文件超过大小上限：{}", path.display()));
    }
    Ok(bytes)
}

fn sha256_file(path: &Path) -> Result<String, String> {
    let mut file = File::open(path)
        .map_err(|error| format!("打开 MAS 组件文件失败（{}）：{error}", path.display()))?;
    let mut hasher = crate::secret::Sha256::new();
    let mut buffer = [0u8; 64 * 1024];
    loop {
        let read = file.read(&mut buffer)
            .map_err(|error| format!("读取 MAS 组件文件失败（{}）：{error}", path.display()))?;
        if read == 0 {
            break;
        }
        hasher.update(&buffer[..read]);
    }
    Ok(hasher.finalize_hex())
}

fn tree_manifest_bytes(files: &[(String, PathBuf)]) -> Result<Vec<u8>, String> {
    let mut entries = Vec::with_capacity(files.len());
    for (relative, path) in files {
        entries.push((relative.clone(), sha256_file(path)?));
    }
    entries.sort_by(|left, right| left.0.as_bytes().cmp(right.0.as_bytes()));
    let mut output = Vec::new();
    for (relative, digest) in entries {
        output.extend_from_slice(digest.as_bytes());
        output.extend_from_slice(b"  ");
        output.extend_from_slice(relative.as_bytes());
        output.push(b'\n');
    }
    Ok(output)
}

fn prepare_tree_seal(directory: &Path, expected_tree: &str) -> Result<(), String> {
    let walk = walk_tree_plain(directory)?;
    for (relative, _) in &walk.files {
        if is_root_management(relative) {
            return Err("组件归档包含保留的版本管理文件".to_string());
        }
    }
    if walk.files.is_empty() {
        return Err("组件归档没有可封存文件".to_string());
    }
    let bytes = tree_manifest_bytes(&walk.files)?;
    if crate::secret::sha256_hex(&bytes) != expected_tree {
        return Err("组件文件树摘要与构建清单不一致".to_string());
    }
    fs::write(directory.join(TREE_SEAL_FILE), bytes)
        .map_err(|error| format!("写入组件版本封条失败：{error}"))
}

fn parse_tree_seal(bytes: &[u8], expected_tree: &str) -> Result<HashMap<String, String>, String> {
    if bytes.is_empty() || bytes.len() as u64 > MAX_TREE_SEAL_BYTES {
        return Err("MAS 组件版本封条大小无效".to_string());
    }
    if crate::secret::sha256_hex(bytes) != expected_tree {
        return Err("MAS 组件版本封条摘要不匹配".to_string());
    }
    if bytes.last() != Some(&b'\n') {
        return Err("MAS 组件版本封条格式无效".to_string());
    }
    let mut entries = HashMap::new();
    let mut previous: Option<&[u8]> = None;
    for line in bytes[..bytes.len() - 1].split(|byte| *byte == b'\n') {
        if line.len() < 67 || line[64..66] != *b"  " {
            return Err("MAS 组件版本封条行格式无效".to_string());
        }
        let digest = std::str::from_utf8(&line[..64])
            .ok()
            .filter(|value| valid_hash(value))
            .ok_or_else(|| "MAS 组件版本封条文件摘要无效".to_string())?;
        let path_bytes = &line[66..];
        if let Some(previous) = previous {
            if previous >= path_bytes {
                return Err("MAS 组件版本封条路径未排序或重复".to_string());
            }
        }
        previous = Some(path_bytes);
        let relative = std::str::from_utf8(path_bytes)
            .map_err(|_| "MAS 组件版本封条路径不是 UTF-8".to_string())?;
        if !valid_tree_relative_path(relative) || is_root_management(relative) {
            return Err(format!("MAS 组件版本封条包含无效路径：{relative}"));
        }
        if entries.insert(relative.to_string(), digest.to_string()).is_some() {
            return Err("MAS 组件版本封条路径重复".to_string());
        }
        if entries.len() > MAX_TREE_FILES {
            return Err("MAS 组件版本封条条目数量超过上限".to_string());
        }
    }
    if entries.is_empty() {
        return Err("MAS 组件版本封条为空".to_string());
    }
    Ok(entries)
}

fn expected_tree_dirs(entries: &HashMap<String, String>) -> HashSet<String> {
    let mut dirs = HashSet::new();
    for relative in entries.keys() {
        let parts: Vec<&str> = relative.split('/').collect();
        for index in 1..parts.len() {
            dirs.insert(parts[..index].join("/"));
        }
    }
    dirs
}

fn check_plain_descendant(directory: &Path, relative: &str, final_directory: bool) -> Result<PathBuf, String> {
    let mut current = directory.to_path_buf();
    let parts: Vec<&str> = relative.split('/').collect();
    if parts.is_empty() || parts.iter().any(|part| part.is_empty() || *part == "." || *part == "..") {
        return Err("MAS 组件相对路径无效".to_string());
    }
    for (index, part) in parts.iter().enumerate() {
        current.push(part);
        let metadata = plain_symlink_metadata(&current)?;
        let last = index + 1 == parts.len();
        if metadata.is_dir() && (last && !final_directory) {
            return Err(format!("MAS 组件路径不是普通文件：{}", current.display()));
        }
        if !metadata.is_dir() && (!last || final_directory) {
            return Err(format!("MAS 组件路径不是目录：{}", current.display()));
        }
    }
    Ok(current)
}

fn verify_legacy_asset_at(directory: &Path, asset: &TrustedAsset) -> Result<(), String> {
    let ready = read_bounded_plain_file(&directory.join(TREE_READY_FILE), 256)?;
    if ready != asset.hash.as_bytes() {
        return Err("MAS 组件安装标记不匹配".to_string());
    }
    check_plain_descendant(directory, &asset.entry, false)?;
    if !has_license(directory) {
        return Err("MAS 组件缺少许可文件".to_string());
    }
    if asset.runtime {
        check_plain_descendant(directory, "python312._pth", false)?;
    } else {
        check_plain_descendant(directory, &format!("src/{}/__init__.py", asset.module), false)?;
    }
    Ok(())
}

fn verify_sealed_asset_at(directory: &Path, asset: &TrustedAsset) -> Result<(), String> {
    let expected_tree = asset.tree_sha256.as_deref()
        .ok_or_else(|| "MAS 组件缺少版本封条摘要".to_string())?;
    verify_shared_acl_path(directory)?;
    if let Some(parent) = directory.parent() {
        verify_shared_acl_path(parent)?;
    }
    let ready = read_bounded_plain_file(&directory.join(TREE_READY_FILE), 256)?;
    if ready != asset.hash.as_bytes() {
        return Err("MAS 组件安装标记不匹配".to_string());
    }
    let seal = read_bounded_plain_file(&directory.join(TREE_SEAL_FILE), MAX_TREE_SEAL_BYTES)?;
    let expected = parse_tree_seal(&seal, expected_tree)?;
    let walk = walk_tree_plain(directory)?;
    let expected_dirs = expected_tree_dirs(&expected);
    for (relative, path) in &walk.dirs {
        if !expected_dirs.contains(relative) {
            return Err(format!("MAS 组件目录包含未封存目录：{relative}"));
        }
        verify_shared_acl_path(path)?;
    }
    let mut seen = HashSet::new();
    for (relative, path) in &walk.files {
        if is_root_management(relative) {
            verify_shared_acl_path(path)?;
            continue;
        }
        let expected_digest = expected.get(relative)
            .ok_or_else(|| format!("MAS 组件目录包含未封存文件：{relative}"))?;
        if !seen.insert(relative.as_str()) {
            return Err(format!("MAS 组件目录包含重复文件：{relative}"));
        }
        if &sha256_file(path)? != expected_digest {
            return Err(format!("MAS 组件文件摘要与版本封条不一致：{relative}"));
        }
        verify_shared_acl_path(path)?;
    }
    if seen.len() != expected.len() {
        return Err("MAS 组件文件缺失或版本封条不一致".to_string());
    }
    if !expected.contains_key(&asset.entry) {
        return Err("MAS 组件入口缺少版本封条记录".to_string());
    }
    if !expected.keys().any(|relative| {
        !relative.contains('/') && relative.to_ascii_uppercase().starts_with("LICENSE")
    }) {
        return Err("MAS 组件版本封条缺少许可文件".to_string());
    }
    if asset.runtime {
        if !expected.contains_key("python312._pth") {
            return Err("MAS 运行环境缺少 python312._pth".to_string());
        }
    } else if !expected.contains_key(&format!("src/{}/__init__.py", asset.module)) {
        return Err("MAS 插件缺少模块入口".to_string());
    }
    Ok(())
}

fn verify_asset_at(directory: &Path, asset: &TrustedAsset) -> Result<(), String> {
    if asset.tree_sha256.is_some() {
        verify_sealed_asset_at(directory, asset)
    } else {
        verify_legacy_asset_at(directory, asset)
    }
}

#[repr(C)]
struct Acl {
    _revision: u8,
    _sbz1: u8,
    _acl_size: u16,
    _ace_count: u16,
    _sbz2: u16,
}

#[repr(C)]
struct AclSizeInformation {
    ace_count: u32,
    _acl_bytes_in_use: u32,
    _acl_bytes_free: u32,
}

#[link(name = "advapi32")]
unsafe extern "system" {
    fn GetNamedSecurityInfoW(
        object_name: *const u16,
        object_type: u32,
        security_info: u32,
        owner: *mut *mut c_void,
        group: *mut *mut c_void,
        dacl: *mut *mut Acl,
        sacl: *mut *mut Acl,
        security_descriptor: *mut *mut c_void,
    ) -> u32;
    fn GetAclInformation(
        acl: *const Acl,
        information: *mut c_void,
        information_length: u32,
        information_class: u32,
    ) -> i32;
    fn GetAce(acl: *const Acl, index: u32, ace: *mut *mut c_void) -> i32;
}

#[link(name = "kernel32")]
unsafe extern "system" {
    fn LocalFree(memory: *mut c_void) -> *mut c_void;
}

struct SecurityDescriptorGuard(*mut c_void);

impl Drop for SecurityDescriptorGuard {
    fn drop(&mut self) {
        if !self.0.is_null() {
            unsafe {
                let _ = LocalFree(self.0);
            }
        }
    }
}

fn read_u32_le(pointer: *const u8, offset: usize) -> u32 {
    let mut bytes = [0u8; 4];
    unsafe {
        ptr::copy_nonoverlapping(pointer.add(offset), bytes.as_mut_ptr(), 4);
    }
    u32::from_le_bytes(bytes)
}

fn sid_string(pointer: *const u8, available: usize) -> Option<String> {
    if available < 8 {
        return None;
    }
    let revision = unsafe { *pointer };
    let count = unsafe { *pointer.add(1) } as usize;
    if revision != 1 || count > 15 || 8usize.checked_add(count.checked_mul(4)?)? > available {
        return None;
    }
    let mut authority = 0u64;
    for index in 2..8 {
        authority = (authority << 8) | u64::from(unsafe { *pointer.add(index) });
    }
    let mut text = format!("S-{revision}-{authority}");
    for index in 0..count {
        text.push('-');
        text.push_str(&read_u32_le(pointer, 8 + index * 4).to_string());
    }
    Some(text)
}

fn untrusted_write_sid(sid: &str) -> bool {
    matches!(
        sid,
        "S-1-1-0"
            | "S-1-3-1"
            | "S-1-5-32-545"
            | "S-1-5-32-546"
            | "S-1-5-32-547"
            | "S-1-5-32-554"
            | "S-1-5-32-555"
            | "S-1-5-11"
            | "S-1-5-4"
            | "S-1-5-7"
            | "S-1-5-2"
            | "S-1-5-14"
            | "S-1-5-6"
            | "S-1-5-12"
            | "S-1-5-13"
            | "S-1-5-19"
            | "S-1-5-20"
            | "S-1-2-0"
            | "S-1-2-1"
            | "S-1-3-0"
            | "S-1-15-2-1"
            | "S-1-15-2-2"
    )
}

fn verify_shared_acl_path(path: &Path) -> Result<(), String> {
    const SE_FILE_OBJECT: u32 = 1;
    const DACL_SECURITY_INFORMATION: u32 = 0x0000_0004;
    const ACL_SIZE_INFORMATION: u32 = 2;
    const ACE_FLAGS_INHERIT_ONLY: u8 = 0x08;
    const WRITE_MASK: u32 = 0x0000_0002
        | 0x0000_0004
        | 0x0000_0010
        | 0x0000_0040
        | 0x0000_0100
        | 0x0001_0000
        | 0x0004_0000
        | 0x0008_0000
        | 0x0200_0000
        | 0x4000_0000
        | 0x1000_0000;

    let object_name: Vec<u16> = OsStr::new(path).encode_wide().chain(std::iter::once(0)).collect();
    let mut dacl: *mut Acl = ptr::null_mut();
    let mut security_descriptor: *mut c_void = ptr::null_mut();
    let result = unsafe {
        GetNamedSecurityInfoW(
            object_name.as_ptr(),
            SE_FILE_OBJECT,
            DACL_SECURITY_INFORMATION,
            ptr::null_mut(),
            ptr::null_mut(),
            &mut dacl,
            ptr::null_mut(),
            &mut security_descriptor,
        )
    };
    let _guard = SecurityDescriptorGuard(security_descriptor);
    if result != 0 {
        return Err(format!("读取 MAS 组件 ACL 失败（{}，错误码 {result}）", path.display()));
    }
    if dacl.is_null() {
        return Err(format!("MAS 组件路径缺少访问控制列表：{}", path.display()));
    }
    let mut information = AclSizeInformation {
        ace_count: 0,
        _acl_bytes_in_use: 0,
        _acl_bytes_free: 0,
    };
    let ok = unsafe {
        GetAclInformation(
            dacl,
            (&mut information as *mut AclSizeInformation).cast(),
            std::mem::size_of::<AclSizeInformation>() as u32,
            ACL_SIZE_INFORMATION,
        )
    };
    if ok == 0 {
        return Err(format!("读取 MAS 组件 ACL 条目失败：{}", path.display()));
    }
    for index in 0..information.ace_count {
        let mut ace: *mut c_void = ptr::null_mut();
        if unsafe { GetAce(dacl, index, &mut ace) } == 0 || ace.is_null() {
            return Err(format!("读取 MAS 组件 ACL 条目失败：{}", path.display()));
        }
        let pointer = ace.cast::<u8>();
        let header = unsafe { std::slice::from_raw_parts(pointer, 4) };
        let ace_type = header[0];
        let flags = header[1];
        let ace_size = usize::from(u16::from_le_bytes([header[2], header[3]]));
        if ace_size < 8 || (flags & ACE_FLAGS_INHERIT_ONLY) != 0 {
            continue;
        }
        let (mask, sid_offset) = match ace_type {
            0 | 9 => (read_u32_le(pointer, 4), 8usize),
            4 => {
                if ace_size < 12 {
                    continue;
                }
                (read_u32_le(pointer, 4), 12usize)
            }
            5 | 13 => {
                if ace_size < 12 {
                    continue;
                }
                let mask = read_u32_le(pointer, 4);
                let object_flags = read_u32_le(pointer, 8);
                let mut offset = 12usize;
                if object_flags & 1 != 0 {
                    offset += 16;
                }
                if object_flags & 2 != 0 {
                    offset += 16;
                }
                (mask, offset)
            }
            _ => continue,
        };
        if mask & WRITE_MASK == 0 {
            continue;
        }
        if sid_offset >= ace_size {
            return Err(format!("MAS 组件 ACL 条目缺少 SID：{}", path.display()));
        }
        let sid = unsafe { sid_string(pointer.add(sid_offset), ace_size - sid_offset) }
            .ok_or_else(|| format!("MAS 组件 ACL 包含无效 SID：{}", path.display()))?;
        if untrusted_write_sid(&sid) {
            return Err(format!(
                "MAS 组件路径允许不可信账户写入（{}，{sid}）",
                path.display()
            ));
        }
    }
    Ok(())
}

fn verify_worker_files_at(
    root: &Path,
    manifest: &Manifest,
    policy: &AdminPolicy,
    package: &str,
    module: &str,
    runtime_hash: &str,
    plugin_hash: &str,
) -> Result<bool, String> {
    if !valid_package(package) || !valid_module(module) || !valid_hash(runtime_hash) || !valid_hash(plugin_hash) {
        return Err("MAS 组件执行身份无效".to_string());
    }
    let runtime = manifest.runtime.as_ref().ok_or_else(|| "嵌入的组件清单缺少运行环境".to_string())?;
    if runtime.hash != runtime_hash {
        return Err("MAS 运行环境摘要与构建清单不符".to_string());
    }
    let plugin = manifest.plugins.get(package)
        .ok_or_else(|| "MAS 插件不在当前构建清单中".to_string())?;
    if plugin.hash != plugin_hash || plugin.module != module {
        return Err("MAS 插件摘要或模块与构建清单不符".to_string());
    }
    let execution = asset_execution_policy(manifest, policy, plugin)?;
    let runtime_directory = checked_asset_directory(root, runtime)?;
    let plugin_directory = checked_asset_directory(root, plugin)?;
    if execution.sealed() {
        if runtime.tree_sha256.is_none() {
            return Err("MAS 运行环境缺少版本封条摘要".to_string());
        }
        verify_sealed_asset_at(&runtime_directory, runtime)?;
    } else {
        verify_asset_at(&runtime_directory, runtime)?;
    }
    verify_asset_at(&plugin_directory, plugin)?;

    let declarations = read_service_declarations(manifest, plugin)?;
    if execution.inherit_admin() && !declarations.is_empty() {
        return Err("管理员档插件不能依赖额外服务插件".to_string());
    }
    for declaration in declarations {
        let dependency = manifest.plugins.get(&declaration.package)
            .ok_or_else(|| "MAS 服务依赖不在当前构建清单中".to_string())?;
        if dependency.hash != declaration.hash {
            return Err("MAS 服务依赖摘要与构建清单不一致".to_string());
        }
        if !execution.sealed() && dependency.tree_sha256.is_none() {
            let dependency_directory = checked_asset_directory(root, dependency)?;
            verify_legacy_asset_at(&dependency_directory, dependency)?;
            continue;
        }
        if dependency.tree_sha256.is_none() {
            return Err("MAS 服务依赖缺少版本封条摘要".to_string());
        }
        let metadata = asset_metadata(dependency)?;
        if let Some(privilege) = metadata.get("execution_privilege") {
            if privilege.as_str() != Some(EXECUTION_ORDINARY) || policy.plugins.contains_key(&dependency.name) {
                return Err("MAS 服务依赖不能使用管理员权限档".to_string());
            }
        }
        if required_metadata_string(&metadata, "runtime_sha256")? != runtime_hash
            || metadata.get("runtime_bytes").and_then(Value::as_u64) != Some(runtime.bytes)
        {
            return Err("MAS 服务依赖与主插件使用的运行环境版本不一致".to_string());
        }
        let dependency_directory = checked_asset_directory(root, dependency)?;
        verify_sealed_asset_at(&dependency_directory, dependency)?;
    }
    Ok(execution.inherit_admin())
}

pub fn verify_worker_files(
    package: &str,
    module: &str,
    runtime_hash: &str,
    plugin_hash: &str,
) -> Result<bool, String> {
    let manifest = embedded_manifest()?;
    let policy = embedded_admin_policy()?;
    verify_worker_files_at(
        &component_root(),
        &manifest,
        policy,
        package,
        module,
        runtime_hash,
        plugin_hash,
    )
}

pub(crate) fn verify_trusted_runtime_for_community(runtime_hash: &str) -> Result<PathBuf, String> {
    if !valid_hash(runtime_hash) {
        return Err("MAS 运行环境摘要无效".to_string());
    }
    let manifest = embedded_manifest()?;
    let runtime = manifest.runtime.as_ref()
        .ok_or_else(|| "嵌入的组件清单缺少运行环境".to_string())?;
    if runtime.hash != runtime_hash {
        return Err("MAS 运行环境摘要与构建清单不符".to_string());
    }
    if runtime.tree_sha256.is_none() {
        return Err("MAS 运行环境缺少版本封条摘要".to_string());
    }
    let directory = checked_asset_directory(&component_root(), runtime)?;
    verify_sealed_asset_at(&directory, runtime)?;
    Ok(directory)
}

fn asset_ready_at(root: &Path, asset: &TrustedAsset) -> bool {
    let Ok(directory) = checked_asset_directory(root, asset) else { return false };
    verify_asset_at(&directory, asset).is_ok()
}

pub fn verify_remote_launch(
    package: &str,
    module: &str,
    runtime_hash: &str,
    plugin_hash: &str,
) -> Result<(), String> {
    verify_worker_files(package, module, runtime_hash, plugin_hash).map(|_| ())
}

fn verify_remote_launch_with_manifest(
    manifest: &Manifest,
    package: &str,
    module: &str,
    runtime_hash: &str,
    plugin_hash: &str,
) -> Result<(), String> {
    let runtime = manifest.runtime.as_ref().ok_or_else(|| "嵌入的组件清单缺少运行环境".to_string())?;
    if runtime.hash != runtime_hash {
        return Err("MAS 远端运行环境摘要与构建清单不符".to_string());
    }
    let plugin = manifest.plugins.get(package)
        .ok_or_else(|| "MAS 远端插件不在当前构建清单中".to_string())?;
    if plugin.hash != plugin_hash || plugin.module != module {
        return Err("MAS 远端插件摘要或模块与构建清单不符".to_string());
    }
    verify_remote_plugin_capability(plugin)
}

fn asset_metadata(asset: &TrustedAsset) -> Result<Value, String> {
    let text = asset.metadata.as_deref().ok_or_else(|| "组件缺少可信清单元数据".to_string())?;
    serde_json::from_str(text).map_err(|_| "组件可信清单元数据无效".to_string())
}

fn asset_bool(metadata: &Value, key: &str) -> Result<Option<bool>, String> {
    match metadata.get(key) {
        None | Some(Value::Null) => Ok(None),
        Some(Value::Bool(value)) => Ok(Some(*value)),
        Some(_) => Err(format!("组件可信清单字段 {key} 无效")),
    }
}

fn asset_requires_elevation(asset: &TrustedAsset) -> Result<bool, String> {
    let metadata = asset_metadata(asset)?;
    Ok(asset_bool(&metadata, "requires_elevation")?.unwrap_or(false))
}

fn required_metadata_string(metadata: &Value, key: &str) -> Result<String, String> {
    match metadata.get(key) {
        Some(Value::String(value)) if !value.trim().is_empty() => Ok(value.trim().to_string()),
        _ => Err(format!("组件可信清单缺少有效字段 {key}")),
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum AssetExecution {
    LegacyOrdinary,
    OrdinarySealed,
    InheritAdminSealed,
}

impl AssetExecution {
    fn inherit_admin(self) -> bool {
        self == Self::InheritAdminSealed
    }

    fn sealed(self) -> bool {
        self != Self::LegacyOrdinary
    }
}

fn asset_execution_policy(
    manifest: &Manifest,
    policy: &AdminPolicy,
    asset: &TrustedAsset,
) -> Result<AssetExecution, String> {
    let metadata = asset_metadata(asset)?;
    let privilege = match metadata.get("execution_privilege") {
        None | Some(Value::Null) => None,
        Some(Value::String(value)) => Some(value.as_str()),
        Some(_) => return Err("组件执行权限档无效".to_string()),
    };
    match privilege {
        None => {
            if policy.plugins.contains_key(&asset.name) {
                return Err("固定管理员插件缺少执行权限档".to_string());
            }
            if asset.tree_sha256.is_some() {
                return Err("组件缺少执行权限档".to_string());
            }
            verify_remote_plugin_capability(asset)?;
            Ok(AssetExecution::LegacyOrdinary)
        }
        Some(EXECUTION_INHERIT_ADMIN) => {
            let entry = policy.plugins.get(&asset.name)
                .ok_or_else(|| "插件不在固定管理员策略中，不能继承管理员权限".to_string())?;
            if policy.version != ADMIN_POLICY_VERSION {
                return Err("固定管理员策略版本不受支持".to_string());
            }
            let manifest_module = required_metadata_string(&metadata, "module")?;
            if asset.module != entry.module || manifest_module != entry.module {
                return Err("管理员插件模块与固定管理员策略不符".to_string());
            }
            if required_metadata_string(&metadata, "script_type")? != entry.script_type {
                return Err("管理员插件脚本类型与固定管理员策略不符".to_string());
            }
            if required_metadata_string(&metadata, "repository")? != entry.repository {
                return Err("管理员插件仓库与固定管理员策略不符".to_string());
            }
            let expected_source = format!("{}/tree/{}", entry.repository, entry.git_ref);
            if required_metadata_string(&metadata, "source")? != expected_source {
                return Err("管理员插件来源提交与固定管理员策略不符".to_string());
            }
            if let Some(value) = metadata.get("ref") {
                if !value.is_null() && value.as_str() != Some(entry.git_ref.as_str()) {
                    return Err("管理员插件提交摘要与固定管理员策略不符".to_string());
                }
            }
            if metadata.get("policy_version").and_then(Value::as_u64) != Some(ADMIN_POLICY_VERSION) {
                return Err("管理员插件策略版本不受支持".to_string());
            }
            if asset.tree_sha256.is_none() {
                return Err("管理员插件缺少版本封条摘要".to_string());
            }
            if !read_service_declarations(manifest, asset)?.is_empty() {
                return Err("管理员档插件不能依赖额外服务插件".to_string());
            }
            verify_remote_plugin_capability(asset)?;
            Ok(AssetExecution::InheritAdminSealed)
        }
        Some(EXECUTION_ORDINARY) => {
            if policy.plugins.contains_key(&asset.name) {
                return Err("固定管理员插件不能降级为普通权限启动".to_string());
            }
            if metadata.get("policy_version").and_then(Value::as_u64) != Some(ADMIN_POLICY_VERSION) {
                return Err("插件策略版本不受支持".to_string());
            }
            if asset.tree_sha256.is_none() {
                return Err("插件缺少版本封条摘要".to_string());
            }
            verify_remote_plugin_capability(asset)?;
            Ok(AssetExecution::OrdinarySealed)
        }
        Some(_) => Err("插件执行权限档无效".to_string()),
    }
}

fn verify_remote_plugin_capability(asset: &TrustedAsset) -> Result<(), String> {
    let metadata = asset_metadata(asset)?;
    let _ = asset_bool(&metadata, "requires_elevation")?;
    if asset_bool(&metadata, "supports_execution")? != Some(true) {
        return Err("MAS 远端插件未声明 supports_execution".to_string());
    }
    let modes = match metadata.get("supported_modes") {
        None | Some(Value::Null) => Vec::new(),
        Some(Value::Array(items)) => {
            let mut modes: Vec<&str> = Vec::with_capacity(items.len());
            for item in items {
                let mode = item.as_str().ok_or_else(|| "MAS 远端插件支持模式无效".to_string())?;
                if !matches!(mode, "AutoProxy" | "ScriptConfig" | "ScriptView") || modes.contains(&mode) {
                    return Err("MAS 远端插件支持模式无效".to_string());
                }
                modes.push(mode);
            }
            modes
        }
        Some(_) => return Err("MAS 远端插件支持模式无效".to_string()),
    };
    if !modes.contains(&"AutoProxy") {
        return Err("MAS 远端插件未声明 AutoProxy 模式".to_string());
    }
    Ok(())
}

fn valid_identifier(value: &str) -> bool {
    let bytes = value.as_bytes();
    !bytes.is_empty()
        && bytes.len() <= 64
        && (bytes[0].is_ascii_alphabetic() || bytes[0] == b'_')
        && bytes.iter().all(|b| b.is_ascii_alphanumeric() || *b == b'_')
}

fn service_module_root(spec: &str) -> Result<&str, String> {
    if spec.len() > 180 {
        return Err("服务插件模块入口过长".to_string());
    }
    let (module, class) = spec.split_once(':').ok_or_else(|| "服务插件模块入口无效".to_string())?;
    if class.contains(':') || !valid_identifier(class) {
        return Err("服务插件类名无效".to_string());
    }
    let parts: Vec<&str> = module.split('.').collect();
    if parts.is_empty() || parts.len() > 8 || parts.iter().any(|part| !valid_identifier(part)) {
        return Err("服务插件模块路径无效".to_string());
    }
    Ok(module)
}

fn valid_service_name(value: &str) -> bool {
    !value.trim().is_empty()
        && value.chars().count() <= 128
        && value.chars().all(|ch| !ch.is_control())
}

fn manifest_optional_string(object: &Map<String, Value>, key: &str) -> Result<Option<String>, String> {
    match object.get(key) {
        None | Some(Value::Null) => Ok(None),
        Some(Value::String(text)) => {
            let trimmed = text.trim();
            if trimmed.is_empty() {
                Ok(None)
            } else {
                Ok(Some(trimmed.to_string()))
            }
        }
        Some(_) => Err(format!("组件清单字段 {key} 无效")),
    }
}

fn manifest_required_string(object: &Map<String, Value>, key: &str) -> Result<String, String> {
    manifest_optional_string(object, key)?.ok_or_else(|| format!("组件清单缺少字段 {key}"))
}

fn first_manifest_string(object: &Map<String, Value>, keys: &[&str]) -> Result<Option<String>, String> {
    for key in keys {
        if let Some(value) = manifest_optional_string(object, key)? {
            return Ok(Some(value));
        }
    }
    Ok(None)
}

fn request_optional_string(object: &Map<String, Value>, key: &str) -> Result<Option<String>, String> {
    match object.get(key) {
        None => Ok(None),
        Some(Value::String(text)) => Ok(Some(text.clone())),
        Some(_) => Err(format!("MAS 服务插件字段 {key} 无效")),
    }
}

fn request_required_string(object: &Map<String, Value>, key: &str) -> Result<String, String> {
    request_optional_string(object, key)?.ok_or_else(|| format!("MAS 服务插件缺少字段 {key}"))
}

fn request_phase(object: &Map<String, Value>) -> Result<String, String> {
    match object.get("phase") {
        None => Ok("before".to_string()),
        Some(Value::String(text)) if text == "before" || text == "after" => Ok(text.clone()),
        _ => Err("MAS 服务插件阶段无效".to_string()),
    }
}

fn read_service_config(
    object: &Map<String, Value>,
    total_config: &mut usize,
) -> Result<Option<Value>, String> {
    let Some(config) = object.get("config") else { return Ok(None) };
    if config.is_null() {
        return Ok(None);
    }
    if !config.is_object() {
        return Err("MAS 服务插件配置无效".to_string());
    }
    let bytes = serde_json::to_vec(config).map_err(|_| "MAS 服务插件配置无法序列化".to_string())?;
    if bytes.len() > MAX_SERVICE_CONFIG_BYTES
        || (*total_config).saturating_add(bytes.len()) > MAX_TOTAL_SERVICE_CONFIG_BYTES
    {
        return Err("MAS 服务插件配置过大".to_string());
    }
    *total_config += bytes.len();
    Ok(Some(config.clone()))
}

fn resolved_plugin_id(asset: &TrustedAsset) -> String {
    asset_metadata(asset)
        .ok()
        .and_then(|metadata| metadata.get("plugin_id").and_then(Value::as_str).map(str::to_string))
        .map(|value| value.trim().to_string())
        .filter(|value| !value.is_empty())
        .unwrap_or_else(|| asset.module.clone())
}

fn resolve_package<'a>(manifest: &'a Manifest, value: &str) -> Option<&'a TrustedAsset> {
    if let Some(package) = manifest.plugins.get(value) {
        return Some(package);
    }
    let mut module_match: Option<&TrustedAsset> = None;
    let mut module_count = 0usize;
    for package in manifest.plugins.values() {
        if package.module == value {
            module_count += 1;
            module_match = Some(package);
        }
    }
    if module_count == 1 {
        return module_match;
    }
    let mut id_match: Option<&TrustedAsset> = None;
    let mut id_count = 0usize;
    for package in manifest.plugins.values() {
        if resolved_plugin_id(package) == value {
            id_count += 1;
            id_match = Some(package);
        }
    }
    if id_count == 1 {
        id_match
    } else {
        None
    }
}

#[derive(Clone, Debug, PartialEq, Eq)]
struct ServiceRef {
    package: String,
    hash: String,
}

#[derive(Clone, Debug, PartialEq)]
struct ServiceDeclaration {
    name: String,
    module: String,
    phase: String,
    config: Option<Value>,
    package: String,
    hash: String,
}

struct ServiceRefResolver<'a> {
    manifest: &'a Manifest,
    refs: HashMap<String, ServiceRef>,
}

impl<'a> ServiceRefResolver<'a> {
    fn new(manifest: &'a Manifest) -> Self {
        Self { manifest, refs: HashMap::new() }
    }

    fn register(
        &mut self,
        alias: &str,
        package_name: &str,
        package_hash: &str,
        hash_hint: Option<&str>,
    ) -> Result<(), String> {
        let alias = alias.trim();
        if alias.is_empty() {
            return Ok(());
        }
        if let Some(hash) = hash_hint {
            if !valid_hash(hash) || hash != package_hash {
                return Err("组件清单 services 表摘要不一致".to_string());
            }
        }
        let reference = ServiceRef { package: package_name.to_string(), hash: package_hash.to_string() };
        if let Some(previous) = self.refs.get(alias) {
            if previous != &reference {
                return Err("组件清单 services 表别名冲突".to_string());
            }
        }
        self.refs.insert(alias.to_string(), reference);
        Ok(())
    }

    fn register_package(
        &mut self,
        alias: &str,
        package: &TrustedAsset,
        hash_hint: Option<&str>,
        extra_alias: Option<&str>,
    ) -> Result<(), String> {
        let package_name = package.name.clone();
        let package_hash = package.hash.clone();
        let module = package.module.clone();
        let plugin_id = resolved_plugin_id(package);
        self.register(alias, &package_name, &package_hash, hash_hint)?;
        self.register(&package_name, &package_name, &package_hash, None)?;
        self.register(&module, &package_name, &package_hash, None)?;
        self.register(&plugin_id, &package_name, &package_hash, None)?;
        if let Some(extra) = extra_alias {
            self.register(extra, &package_name, &package_hash, None)?;
        }
        Ok(())
    }

    fn add_string(&mut self, alias: &str, value: &str) -> Result<(), String> {
        let value = value.trim();
        let manifest = self.manifest;
        if let Some(package) = resolve_package(manifest, value) {
            return self.register_package(alias, package, None, None);
        }
        if let Some(package) = manifest.plugins.get(alias) {
            if valid_hash(value) {
                return self.register_package(alias, package, Some(value), None);
            }
        }
        if let Some(package) = resolve_package(manifest, alias) {
            if valid_hash(value) {
                return self.register_package(alias, package, Some(value), None);
            }
        }
        Err("组件清单 services 表条目无效".to_string())
    }

    fn add_object(&mut self, alias: &str, object: &Map<String, Value>, depth: usize) -> Result<(), String> {
        if depth > 2 {
            return Err("组件清单 services 表嵌套过深".to_string());
        }
        let manifest = self.manifest;
        let package_text = first_manifest_string(object, &["plugin_package", "package", "package_name", "packageName"])?;
        let hash_text = first_manifest_string(object, &["plugin_hash", "hash", "sha256", "pluginHash"])?;
        let extra_alias = first_manifest_string(object, &["plugin_name", "service", "service_name", "name"])?;
        let mut package = package_text.as_deref().and_then(|value| resolve_package(manifest, value));
        if package.is_none() {
            package = manifest.plugins.get(alias);
        }
        if package.is_none() {
            if let Some(module) = first_manifest_string(object, &["module"])? {
                package = resolve_package(manifest, &module);
            }
        }
        if let Some(package) = package {
            return self.register_package(alias, package, hash_text.as_deref(), extra_alias.as_deref());
        }
        let mut found = false;
        for (key, value) in object {
            match value {
                Value::String(text) => {
                    self.add_string(key, text)?;
                    found = true;
                }
                Value::Object(nested) => {
                    self.add_object(key, nested, depth + 1)?;
                    found = true;
                }
                _ => {}
            }
        }
        if found {
            Ok(())
        } else {
            Err("组件清单 services 表条目无效".to_string())
        }
    }

    fn add_entry(&mut self, alias: &str, value: &Value) -> Result<(), String> {
        match value {
            Value::String(text) => self.add_string(alias, text),
            Value::Object(object) => self.add_object(alias, object, 0),
            _ => Err("组件清单 services 表条目无效".to_string()),
        }
    }
}

fn read_service_refs(manifest: &Manifest) -> Result<HashMap<String, ServiceRef>, String> {
    let Some(raw) = manifest.services.as_ref() else { return Ok(HashMap::new()) };
    if raw.is_null() {
        return Ok(HashMap::new());
    }
    let mut resolver = ServiceRefResolver::new(manifest);
    match raw {
        Value::Object(entries) => {
            for (alias, value) in entries {
                resolver.add_entry(alias, value)?;
            }
        }
        Value::Array(items) => {
            for item in items {
                let object = item.as_object().ok_or_else(|| "组件清单 services 表条目无效".to_string())?;
                let alias = first_manifest_string(
                    object,
                    &["service", "service_name", "plugin_name", "name", "plugin_package", "package"],
                )?
                .ok_or_else(|| "组件清单 services 表条目无效".to_string())?;
                resolver.add_entry(&alias, item)?;
            }
        }
        _ => return Err("组件清单 services 表不是有效的对象或数组".to_string()),
    }
    Ok(resolver.refs)
}

fn read_service_declarations(manifest: &Manifest, main: &TrustedAsset) -> Result<Vec<ServiceDeclaration>, String> {
    let refs = read_service_refs(manifest)?;
    let metadata = asset_metadata(main)?;
    let raw = match metadata.get("service_plugins") {
        None | Some(Value::Null) => return Ok(Vec::new()),
        Some(value) => value,
    };
    let items = raw.as_array().ok_or_else(|| "组件 service_plugins 元数据无效".to_string())?;
    if items.len() > MAX_SERVICE_PLUGINS {
        return Err("组件 service_plugins 数量过多".to_string());
    }
    let mut names = std::collections::HashSet::new();
    let mut total_config = 0usize;
    let mut result = Vec::with_capacity(items.len());
    for item in items {
        let entry = item.as_object().ok_or_else(|| "组件 service_plugins 条目无效".to_string())?;
        let name = manifest_required_string(entry, "name")?;
        if !valid_service_name(&name) || !names.insert(name.clone()) {
            return Err("组件 service_plugins 名称无效或重复".to_string());
        }
        let module = manifest_required_string(entry, "module")?;
        let module_root = service_module_root(&module)?;
        let phase = manifest_optional_string(entry, "phase")?.unwrap_or_else(|| "before".to_string());
        if !matches!(phase.as_str(), "before" | "after") {
            return Err("组件 service_plugins 阶段无效".to_string());
        }
        let config = read_service_config(entry, &mut total_config)?;
        let package_hint = first_manifest_string(entry, &["plugin_package", "package", "package_name"])?;
        let hash_hint = first_manifest_string(entry, &["plugin_hash", "hash", "sha256"])?;
        let service_hint = first_manifest_string(entry, &["service", "service_name", "provider"])?;
        let mut reference = service_hint.as_deref().and_then(|hint| refs.get(hint).cloned());
        if reference.is_none() {
            reference = package_hint.as_deref().and_then(|hint| refs.get(hint).cloned());
        }
        if reference.is_none() {
            reference = refs.get(&name).cloned();
        }
        if reference.is_none() {
            if let Some(hint) = package_hint.as_deref() {
                if let Some(package) = resolve_package(manifest, hint) {
                    let candidate = ServiceRef { package: package.name.clone(), hash: package.hash.clone() };
                    if refs.values().any(|value| value == &candidate) {
                        reference = Some(candidate);
                    }
                }
            }
        }
        if reference.is_none() {
            let mut matches: Vec<ServiceRef> = Vec::new();
            for value in refs.values() {
                if matches.contains(value) {
                    continue;
                }
                if let Some(package) = manifest.plugins.get(&value.package) {
                    if module_root == package.module
                        || module_root.starts_with(&format!("{}.", package.module))
                    {
                        matches.push(value.clone());
                    }
                }
            }
            if matches.len() == 1 {
                reference = matches.pop();
            }
        }
        let reference = reference.ok_or_else(|| "组件 service_plugins 未在根 services 表中登记".to_string())?;
        let dependency = manifest.plugins.get(&reference.package)
            .ok_or_else(|| "组件 service_plugins 依赖不在当前受信清单中".to_string())?;
        if reference.hash != dependency.hash {
            return Err("组件 service_plugins 依赖与受信包哈希不一致".to_string());
        }
        if let Some(hint) = package_hint.as_deref() {
            if hint != dependency.name {
                return Err("组件 service_plugins 依赖包名不一致".to_string());
            }
        }
        if let Some(hint) = hash_hint.as_deref() {
            if !valid_hash(hint) || hint != dependency.hash {
                return Err("组件 service_plugins 依赖哈希不一致".to_string());
            }
        }
        if dependency.name == main.name {
            return Err("组件 service_plugins 不能引用自身".to_string());
        }
        if asset_requires_elevation(dependency)? {
            return Err("组件 service_plugins 依赖需要提权".to_string());
        }
        if module_root != dependency.module && !module_root.starts_with(&format!("{}.", dependency.module)) {
            return Err("组件 service_plugins 模块不属于受信依赖".to_string());
        }
        result.push(ServiceDeclaration {
            name,
            module,
            phase,
            config,
            package: dependency.name.clone(),
            hash: dependency.hash.clone(),
        });
    }
    Ok(result)
}

fn read_request_service_plugins(object: &Map<String, Value>) -> Result<Vec<ServiceDeclaration>, String> {
    let Some(raw) = object.get("service_plugins") else { return Ok(Vec::new()) };
    if raw.is_null() {
        return Ok(Vec::new());
    }
    let items = raw.as_array().ok_or_else(|| "MAS 服务插件列表无效".to_string())?;
    if items.len() > MAX_SERVICE_PLUGINS {
        return Err("MAS 服务插件数量过多".to_string());
    }
    let mut names = std::collections::HashSet::new();
    let mut total_config = 0usize;
    let mut result = Vec::with_capacity(items.len());
    for item in items {
        let entry = item.as_object().ok_or_else(|| "MAS 服务插件条目无效".to_string())?;
        for key in entry.keys() {
            if !matches!(key.as_str(), "name" | "module" | "phase" | "config" | "plugin_package" | "plugin_hash") {
                return Err("MAS 服务插件字段无效".to_string());
            }
        }
        let name = request_required_string(entry, "name")?;
        if name.trim() != name || !valid_service_name(&name) || !names.insert(name.clone()) {
            return Err("MAS 服务插件名称无效或重复".to_string());
        }
        let module = request_required_string(entry, "module")?;
        service_module_root(&module)?;
        let phase = request_phase(entry)?;
        let config = read_service_config(entry, &mut total_config)?;
        let package = request_required_string(entry, "plugin_package")?;
        if !valid_package(&package) {
            return Err("MAS 服务插件包名无效".to_string());
        }
        let hash = request_required_string(entry, "plugin_hash")?;
        if !valid_hash(&hash) {
            return Err("MAS 服务插件摘要无效".to_string());
        }
        result.push(ServiceDeclaration { name, module, phase, config, package, hash });
    }
    Ok(result)
}

fn verify_local_user_session(object: &Map<String, Value>) -> Result<(), String> {
    let tree = object.get("tree").and_then(Value::as_object)
        .ok_or_else(|| "MAS run 请求缺少任务树".to_string())?;
    let info = tree.get("info").and_then(Value::as_object)
        .ok_or_else(|| "MAS run 请求缺少任务信息".to_string())?;
    let session = info.get("execution_session").and_then(Value::as_object)
        .ok_or_else(|| "MAS run 请求缺少执行会话".to_string())?;
    if session.is_empty() {
        return Err("MAS run 请求缺少执行会话".to_string());
    }
    let kind = session.get("kind").and_then(Value::as_str)
        .ok_or_else(|| "MAS run 执行会话类型无效".to_string())?;
    if kind != "local_user" {
        return Err("MAS 远端执行仅允许 local_user 会话".to_string());
    }
    let channel = session.get("channel_id").and_then(Value::as_str)
        .ok_or_else(|| "MAS local_user 会话缺少通道标识".to_string())?;
    if channel.is_empty() || channel.contains(':') || channel.chars().any(char::is_whitespace) {
        return Err("MAS local_user 会话通道标识无效".to_string());
    }
    match object.get("session_kind") {
        None => {}
        Some(Value::String(declared)) if declared == "local_user" => {}
        Some(Value::String(declared)) if declared == "main" =>
            return Err("MAS 远端执行禁止 main 会话".to_string()),
        Some(_) => return Err("MAS run 请求的会话类型无效".to_string()),
    }
    Ok(())
}

pub(crate) fn verify_remote_run_request_with_manifest(
    manifest: &Manifest,
    request: &Value,
    package: &str,
    module: &str,
    plugin_hash: &str,
) -> Result<(), String> {
    let object = request.as_object().ok_or_else(|| "MAS run 请求不是对象".to_string())?;
    if object.get("type").and_then(Value::as_str) != Some("run")
        || object.get("module").and_then(Value::as_str) != Some(module)
        || object.get("plugin_package").and_then(Value::as_str) != Some(package)
        || object.get("plugin_hash").and_then(Value::as_str) != Some(plugin_hash)
    {
        return Err("MAS run 请求的主插件身份与目标清单不一致".to_string());
    }
    let main = manifest.resolve_identity(package, plugin_hash)?;
    if main.module != module {
        return Err("MAS run 请求模块与目标清单不一致".to_string());
    }
    verify_local_user_session(object)?;
    let declared = read_service_declarations(manifest, &main)?;
    let requested = read_request_service_plugins(object)?;
    if declared.len() != requested.len() {
        return Err("MAS 服务插件数量与主插件声明不一致".to_string());
    }
    for (expected, actual) in declared.iter().zip(requested.iter()) {
        if expected.name != actual.name
            || expected.module != actual.module
            || expected.phase != actual.phase
            || expected.package != actual.package
            || expected.hash != actual.hash
            || expected.config != actual.config
        {
            return Err(format!("MAS 服务插件 {} 与主插件声明不一致", expected.name));
        }
    }
    Ok(())
}

pub(crate) fn verify_remote_run_request(
    request: &Value,
    package: &str,
    module: &str,
    plugin_hash: &str,
) -> Result<(), String> {
    let manifest = embedded_manifest()?;
    verify_remote_run_request_with_manifest(&manifest, request, package, module, plugin_hash)
}

pub fn asset_ready(asset: &TrustedAsset) -> bool {
    asset_ready_at(&component_root(), asset)
}

struct RxState {
    next_seq: i64,
    sender: Option<SyncSender<(i64, Vec<u8>)>>,
}

struct Receiver {
    command_id: String,
    execution_id: String,
    asset: TrustedAsset,
    root: PathBuf,
    log: Arc<AgentLog>,
    output: Arc<SessionOutput>,
    cancelled: AtomicBool,
    state: Mutex<RxState>,
    active: AtomicBool,
}

impl Receiver {
    fn cancel(&self, reason: &str) {
        if !self.cancelled.swap(true, Ordering::SeqCst) {
            self.log.trace("agent_mas_asset_cancelled", &self.command_id, 0, 0, 0);
            self.log.diagnostic(&format!("取消组件同步：{}（{reason}）", self.asset.name));
        }
        let mut state = self.state.lock().unwrap_or_else(|e| e.into_inner());
        state.sender.take();
    }

    fn is_cancelled(&self) -> bool {
        self.cancelled.load(Ordering::SeqCst)
    }
}

struct InstallLock {
    _file: File,
}

fn is_lock_busy(error: &std::io::Error) -> bool {
    matches!(error.raw_os_error(), Some(32) | Some(33))
}

fn acquire_lock(parent: &Path, hash: &str) -> std::io::Result<InstallLock> {
    let path = parent.join(format!("{hash}.lock"));
    let file = OpenOptions::new()
        .read(true)
        .write(true)
        .create(true)
        .share_mode(0)
        .open(&path)?;
    Ok(InstallLock { _file: file })
}

fn unique_suffix() -> String {
    let bytes = crate::secret::random_bytes(8);
    bytes.iter().fold(String::with_capacity(16), |mut text, b| {
        text.push_str(&format!("{b:02x}"));
        text
    })
}

fn install_asset(
    receiver: &Receiver,
    zip_path: &Path,
    temp_dir: &Path,
) -> Result<(), String> {
    let destination = receiver.root.join(&receiver.asset.name).join(&receiver.asset.hash);
    let parent = receiver.root.join(&receiver.asset.name);
    fs::create_dir_all(&parent).map_err(|e| format!("创建组件目录失败：{e}"))?;
    if asset_ready_at(&receiver.root, &receiver.asset) {
        return Ok(());
    }
    let deadline = std::time::Instant::now() + std::time::Duration::from_secs(120);
    let lock = loop {
        if asset_ready_at(&receiver.root, &receiver.asset) {
            return Ok(());
        }
        if receiver.is_cancelled() {
            return Err("组件安装已取消".to_string());
        }
        match acquire_lock(&parent, &receiver.asset.hash) {
            Ok(lock) => break lock,
            Err(error) if is_lock_busy(&error) && std::time::Instant::now() < deadline =>
            {
                std::thread::sleep(std::time::Duration::from_millis(100));
            }
            Err(error) if is_lock_busy(&error) =>
                return Err("组件安装锁已被占用，可能有另一台任务正在安装".to_string()),
            Err(error) => return Err(format!("创建组件安装锁失败：{error}")),
        }
    };
    let outcome = install_asset_locked(receiver, zip_path, temp_dir, &destination);
    drop(lock);
    outcome
}

fn install_asset_locked(
    receiver: &Receiver,
    zip_path: &Path,
    temp_dir: &Path,
    destination: &Path,
) -> Result<(), String> {
    if asset_ready_at(&receiver.root, &receiver.asset) {
        return Ok(());
    }
    zip_safe::extract_zip(zip_path, temp_dir, &|| receiver.is_cancelled())?;
    if receiver.is_cancelled() {
        return Err("组件安装已取消".to_string());
    }
    if !temp_dir.join(&receiver.asset.entry).is_file() {
        return Err("组件缺少清单入口文件".to_string());
    }
    if !has_license(temp_dir) {
        return Err("组件缺少许可文件".to_string());
    }
    if receiver.asset.runtime {
        if !temp_dir.join("python312._pth").is_file() {
            return Err("MAS 运行环境缺少 python312._pth".to_string());
        }
    } else if !temp_dir.join("src").join(&receiver.asset.module).join("__init__.py").is_file() {
        return Err("MAS 插件缺少模块入口".to_string());
    }
    if let Some(tree_sha256) = receiver.asset.tree_sha256.as_deref() {
        prepare_tree_seal(temp_dir, tree_sha256)?;
    }
    if let Some(metadata) = &receiver.asset.metadata {
        fs::write(temp_dir.join(".component.json"), metadata).map_err(|e| format!("写入组件清单失败：{e}"))?;
    }
    fs::write(temp_dir.join(".ready"), &receiver.asset.hash).map_err(|e| format!("写入组件标记失败：{e}"))?;

    let previous = receiver.root.join(&receiver.asset.name)
        .join(format!(".{}.previous-{}", receiver.asset.hash, unique_suffix()));
    let mut moved_previous = false;
    if destination.exists() {
        fs::rename(destination, &previous).map_err(|e| format!("保留旧组件目录失败：{e}"))?;
        moved_previous = true;
    }
    let activate = (|| -> Result<(), String> {
        fs::rename(temp_dir, destination).map_err(|e| format!("切换组件目录失败：{e}"))?;
        if !asset_ready_at(&receiver.root, &receiver.asset) {
            return Err("组件安装后校验失败".to_string());
        }
        Ok(())
    })();
    if let Err(error) = activate {
        if destination.exists() {
            let _ = fs::remove_dir_all(destination);
        }
        if moved_previous && previous.exists() && !destination.exists() {
            let _ = fs::rename(&previous, destination);
        }
        return Err(error);
    }
    if moved_previous && previous.exists() {
        let _ = fs::remove_dir_all(&previous);
    }
    Ok(())
}

fn send_result(output: &SessionOutput, command_id: &str, execution_id: &str, name: &str, ok: bool, error: &str) {
    let _ = output.send(Frame::MasComponentResult {
        id: command_id.to_string(),
        execution_id: execution_id.to_string(),
        name: name.to_string(),
        ok,
        error: error.to_string(),
    });
}

fn asset_worker(assets: Arc<MasAssets>, receiver: Arc<Receiver>, mut file: File,
    owned_tx: Option<SyncSender<(i64, Vec<u8>)>>, rx: mpsc::Receiver<(i64, Vec<u8>)>,
    zip_path: PathBuf, temp_dir: PathBuf) {
    drop(owned_tx);
    let mut hasher = crate::secret::Sha256::new();
    let mut total = 0u64;
    let mut failure: Option<String> = None;
    loop {
        let chunk = match rx.recv() {
            Ok(value) => value,
            Err(_) => {
                if !receiver.is_cancelled() && total < receiver.asset.bytes {
                    failure = Some("组件数据流提前结束".to_string());
                }
                break;
            }
        };
        if receiver.is_cancelled() {
            break;
        }
        let (seq, data) = chunk;
        if let Err(error) = file.write_all(&data) {
            failure = Some(format!("写入组件临时文件失败：{error}"));
            break;
        }
        hasher.update(&data);
        total = total.saturating_add(data.len() as u64);
        if total > receiver.asset.bytes {
            failure = Some("组件数据超过清单大小".to_string());
            break;
        }
        // 确认只在实际写入磁盘后发出，保证发送窗口约束磁盘占用。
        let ack = Frame::MasComponentAck {
            id: receiver.command_id.clone(),
            execution_id: receiver.execution_id.clone(),
            name: receiver.asset.name.clone(),
            seq,
        };
        if receiver.output.send(ack).is_err() {
            failure = Some("回应组件确认失败：会话已断开".to_string());
            break;
        }
        if total == receiver.asset.bytes {
            break;
        }
    }
    let _ = file.flush();
    drop(file);
    {
        let mut state = receiver.state.lock().unwrap_or_else(|e| e.into_inner());
        state.sender.take();
    }
    if failure.is_none() && !receiver.is_cancelled() && total != receiver.asset.bytes {
        failure = Some("组件数据长度不足".to_string());
    }
    if failure.is_none() && !receiver.is_cancelled() {
        let actual = hasher.finalize_hex();
        if actual != receiver.asset.hash {
            failure = Some("组件 SHA-256 与构建清单不一致".to_string());
        }
    }
    if failure.is_none() && !receiver.is_cancelled() {
        if let Err(error) = install_asset(&receiver, &zip_path, &temp_dir) {
            failure = Some(error);
        }
    } else if receiver.is_cancelled() {
        failure = Some("组件安装已取消".to_string());
    }
    let error_text = failure.unwrap_or_default();
    if error_text.is_empty() {
        receiver.log.trace("agent_mas_asset_installed", &receiver.command_id, 0, total as i64, 0);
        send_result(&receiver.output, &receiver.command_id, &receiver.execution_id, &receiver.asset.name, true, "");
    } else {
        receiver.log.trace("agent_mas_asset_failed", &receiver.command_id, 0, 0, 0);
        receiver.log.diagnostic(&format!("组件同步失败：{}（{error_text}）", receiver.asset.name));
        send_result(&receiver.output, &receiver.command_id, &receiver.execution_id, &receiver.asset.name, false, &error_text);
    }
    let _ = fs::remove_file(&zip_path);
    if temp_dir.exists() {
        let _ = fs::remove_dir_all(&temp_dir);
    }
    assets.remove_receiver(&receiver);
    receiver.active.store(false, Ordering::SeqCst);
}

pub struct MasAssets {
    receivers: Mutex<HashMap<(String, String), Arc<Receiver>>>,
    log: Arc<AgentLog>,
}

pub enum BeginOutcome {
    Started,
    Already,
}

impl MasAssets {
    pub fn new(log: Arc<AgentLog>) -> Arc<Self> {
        Arc::new(Self { receivers: Mutex::new(HashMap::new()), log })
    }

    fn remove_receiver(&self, receiver: &Arc<Receiver>) {
        let mut map = self.receivers.lock().unwrap_or_else(|e| e.into_inner());
        let key = (receiver.execution_id.clone(), receiver.asset.name.clone());
        if matches!(map.get(&key), Some(current) if Arc::ptr_eq(current, receiver)) {
            map.remove(&key);
        }
    }

    pub fn begin(
        self: &Arc<Self>,
        command_id: &str,
        execution_id: &str,
        name: &str,
        hash: &str,
        bytes: u64,
        output: &Arc<SessionOutput>,
    ) -> Result<BeginOutcome, String> {
        if !enabled() {
            return Err("目标代理未开启跨机 MAS 组件同步".to_string());
        }
        let sid = crate::mas_transport::current_account_sid();
        if !valid_sid(&sid) {
            return Err("目标代理账户 SID 无效，拒绝组件同步".to_string());
        }
        if !valid_command_id(command_id) || !valid_execution_id(execution_id) {
            return Err("组件同步命令或执行标识无效".to_string());
        }
        let manifest = embedded_manifest()?;
        let asset = manifest.resolve(name, hash, bytes)?;
        let key = (execution_id.to_string(), name.to_string());
        {
            let map = self.receivers.lock().unwrap_or_else(|e| e.into_inner());
            if map.contains_key(&key) {
                return Err("同一执行已存在进行中的组件同步".to_string());
            }
        }
        if asset_ready(&asset) {
            send_result(output, command_id, execution_id, &asset.name, true, "");
            return Ok(BeginOutcome::Already);
        }
        let root = component_root();
        let parent = root.join(&asset.name);
        fs::create_dir_all(&parent).map_err(|e| format!("创建组件目录失败：{e}"))?;
        let suffix = unique_suffix();
        let zip_path = parent.join(format!(".{}.{}.zip.tmp", asset.hash, suffix));
        let temp_dir = parent.join(format!(".{}.{}.tmp", asset.hash, suffix));
        let file = OpenOptions::new().write(true).create_new(true).open(&zip_path)
            .map_err(|e| format!("创建组件临时文件失败：{e}"))?;
        let (tx, rx) = mpsc::sync_channel::<(i64, Vec<u8>)>(ASSET_QUEUE);
        let receiver = Arc::new(Receiver {
            command_id: command_id.to_string(),
            execution_id: execution_id.to_string(),
            asset,
            root,
            log: Arc::clone(&self.log),
            output: Arc::clone(output),
            cancelled: AtomicBool::new(false),
            state: Mutex::new(RxState { next_seq: 0, sender: Some(tx.clone()) }),
            active: AtomicBool::new(true),
        });
        {
            let mut map = self.receivers.lock().unwrap_or_else(|e| e.into_inner());
            map.insert(key, Arc::clone(&receiver));
        }
        let worker_receiver = Arc::clone(&receiver);
        let worker_assets = Arc::clone(self);
        let worker_zip_path = zip_path.clone();
        let worker_temp_dir = temp_dir.clone();
        let spawn = thread::Builder::new().name("mas-asset".into()).spawn(move || {
            asset_worker(worker_assets, worker_receiver, file, Some(tx), rx, worker_zip_path, worker_temp_dir);
        });
        if let Err(error) = spawn {
            self.remove_receiver(&receiver);
            let _ = fs::remove_file(&zip_path);
            return Err(format!("启动组件同步线程失败：{error}"));
        }
        Ok(BeginOutcome::Started)
    }

    pub fn accept_data(&self, command_id: &str, execution_id: &str, name: &str, seq: i64, data: &str) -> Result<(), String> {
        if data.is_empty() || data.len() > (ASSET_CHUNK_BYTES + 2) / 3 * 4 + 4 {
            return Err("组件数据分片长度无效".to_string());
        }
        let decoded = crate::secret::base64_decode(data).ok_or_else(|| "组件数据分片不是合法 base64".to_string())?;
        if decoded.is_empty() || decoded.len() > ASSET_CHUNK_BYTES {
            return Err("组件数据分片超过上限".to_string());
        }
        let receiver = {
            let map = self.receivers.lock().unwrap_or_else(|e| e.into_inner());
            map.get(&(execution_id.to_string(), name.to_string())).cloned()
                .ok_or_else(|| "组件同步不存在或已结束".to_string())?
        };
        if receiver.command_id != command_id {
            return Err("组件同步命令标识不匹配".to_string());
        }
        if receiver.is_cancelled() {
            return Err("组件同步已取消".to_string());
        }
        let mut state = receiver.state.lock().unwrap_or_else(|e| e.into_inner());
        if seq <= 0 || seq != state.next_seq.saturating_add(1) {
            return Err(format!("组件数据序号不连续：期望 {}，收到 {seq}", state.next_seq.saturating_add(1)));
        }
        let sender = state.sender.as_ref().ok_or_else(|| "组件同步入站队列已关闭".to_string())?;
        match sender.try_send((seq, decoded)) {
            Ok(()) => {
                state.next_seq = seq;
                Ok(())
            }
            Err(TrySendError::Full(_)) => Err("组件同步入站队列已满".to_string()),
            Err(TrySendError::Disconnected(_)) => Err("组件同步入站队列已关闭".to_string()),
        }
    }

    pub fn abort(&self, command_id: &str, execution_id: &str, name: &str, reason: &str) -> bool {
        let receiver = {
            let mut map = self.receivers.lock().unwrap_or_else(|e| e.into_inner());
            let key = (execution_id.to_string(), name.to_string());
            if map.get(&key).is_some_and(|r| r.command_id == command_id) {
                map.remove(&key)
            } else {
                None
            }
        };
        if let Some(receiver) = receiver {
            receiver.cancel(reason);
            true
        } else {
            false
        }
    }

    pub fn abort_command(&self, command_id: &str, reason: &str) -> bool {
        let active: Vec<Arc<Receiver>> = {
            let mut map = self.receivers.lock().unwrap_or_else(|e| e.into_inner());
            let keys: Vec<(String, String)> = map.iter()
                .filter(|(_, r)| r.command_id == command_id)
                .map(|(key, _)| key.clone()).collect();
            keys.into_iter().filter_map(|key| map.remove(&key)).collect()
        };
        for receiver in &active {
            receiver.cancel(reason);
        }
        !active.is_empty()
    }

    pub fn abort_except_command(&self, command_id: &str, reason: &str) -> bool {
        let active: Vec<Arc<Receiver>> = {
            let mut map = self.receivers.lock().unwrap_or_else(|e| e.into_inner());
            let keys: Vec<(String, String)> = map.iter()
                .filter(|(_, r)| r.command_id != command_id)
                .map(|(key, _)| key.clone()).collect();
            keys.into_iter().filter_map(|key| map.remove(&key)).collect()
        };
        for receiver in &active {
            receiver.cancel(reason);
        }
        !active.is_empty()
    }

    pub fn abort_all(&self, reason: &str) -> bool {
        let active: Vec<Arc<Receiver>> = {
            let mut map = self.receivers.lock().unwrap_or_else(|e| e.into_inner());
            map.drain().map(|(_, r)| r).collect()
        };
        for receiver in &active {
            receiver.cancel(reason);
        }
        !active.is_empty()
    }

    pub fn has_pending(&self, command_id: &str, execution_id: &str) -> bool {
        let map = self.receivers.lock().unwrap_or_else(|e| e.into_inner());
        map.values().any(|r| r.command_id == command_id && r.execution_id == execution_id
            && r.active.load(Ordering::SeqCst))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn fixture_manifest() -> Manifest {
        let hash = "a".repeat(64);
        let plugin_hash = "b".repeat(64);
        let text = json!({
            "schema": 2,
            "tag": "build-1",
            "runtime": {"sha256": hash, "bytes": 10, "entry": "python.exe", "license": "PSF", "source": "https://example.invalid/r"},
            "plugins": {
                "auto-mas-probe": {
                    "sha256": plugin_hash, "bytes": 20, "module": "probe",
                    "entry": "src/probe/__init__.py", "version": "1.0", "script_type": "Probe",
                    "license": "MIT", "source": "https://example.invalid/p"
                }
            }
        });
        parse_manifest(text.to_string().as_bytes()).unwrap()
    }

    #[test]
    fn trusted_manifest_is_the_only_asset_source() {
        let manifest = fixture_manifest();
        let runtime = manifest.resolve("mas-runtime", &"a".repeat(64), 10).unwrap();
        assert!(runtime.runtime && runtime.entry == "python.exe");
        let plugin = manifest.resolve("auto-mas-probe", &"b".repeat(64), 20).unwrap();
        assert!(!plugin.runtime && plugin.module == "probe");
        assert!(plugin.metadata.as_deref().unwrap().contains("\"runtime_sha256\""));
        assert!(manifest.resolve("mas-runtime", &"b".repeat(64), 10).is_err());
        assert!(manifest.resolve("auto-mas-probe", &"b".repeat(64), 21).is_err());
        assert!(manifest.resolve("https://evil.invalid/plugin.zip", &"b".repeat(64), 20).is_err());
        assert!(manifest.resolve("auto-mas-other", &"b".repeat(64), 20).is_err());
        assert!(parse_manifest(b"{}").unwrap().resolve("mas-runtime", &"a".repeat(64), 1).is_err());
        assert!(parse_manifest(b"{\"schema\":1}").is_err());
    }

    #[test]
    fn identifiers_are_strict() {
        assert!(valid_command_id("cmd-1"));
        assert!(!valid_command_id(""));
        assert!(!valid_command_id("cmd/1"));
        assert!(!valid_command_id(&"a".repeat(129)));
        assert!(valid_execution_id(&"a".repeat(32)));
        assert!(!valid_execution_id("A".repeat(32).as_str()));
        assert!(valid_sid("S-1-5-21-1"));
        assert!(!valid_sid("S-2-1"));
    }

    #[test]
    fn stale_ready_marker_and_missing_license_are_not_ready() {
        let nanos = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).unwrap().as_nanos();
        let root = std::env::temp_dir().join(format!("yomori-assets-test-{}-{nanos}", std::process::id()));
        let asset = TrustedAsset {
            name: "auto-mas-probe".into(), hash: "b".repeat(64), bytes: 1, entry: "src/probe/__init__.py".into(),
            module: "probe".into(), runtime: false, tree_sha256: None, metadata: None,
        };
        let directory = root.join(&asset.name).join(&asset.hash);
        fs::create_dir_all(directory.join("src").join("probe")).unwrap();
        fs::write(directory.join("src").join("probe").join("__init__.py"), b"").unwrap();
        fs::write(directory.join(".ready"), &asset.hash).unwrap();
        assert!(!asset_ready_at(&root, &asset));
        fs::write(directory.join("LICENSE"), b"MIT").unwrap();
        assert!(asset_ready_at(&root, &asset));
        fs::write(directory.join(".ready"), "wrong").unwrap();
        assert!(!asset_ready_at(&root, &asset));
        let _ = fs::remove_dir_all(root);
    }

    #[test]
    fn install_lock_is_exclusive_and_released_by_handle() {
        let nanos = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).unwrap().as_nanos();
        let root = std::env::temp_dir().join(format!("yomori-assets-lock-{}-{nanos}", std::process::id()));
        fs::create_dir_all(&root).unwrap();
        let hash = "d".repeat(64);
        let lock_path = root.join(format!("{hash}.lock"));
        let first = acquire_lock(&root, &hash).expect("first lock");
        assert!(lock_path.is_file());
        let error = match acquire_lock(&root, &hash) {
            Ok(_) => panic!("second lock unexpectedly acquired"),
            Err(error) => error,
        };
        assert!(is_lock_busy(&error), "unexpected lock error: {error}");
        drop(first);
        let second = acquire_lock(&root, &hash).expect("lock released after handle close");
        assert!(lock_path.is_file(), "lock file remains reusable");
        let error = match acquire_lock(&root, &hash) {
            Ok(_) => panic!("concurrent lock unexpectedly acquired"),
            Err(error) => error,
        };
        assert!(is_lock_busy(&error), "unexpected lock error: {error}");
        drop(second);
        let _ = fs::remove_dir_all(root);
    }

    fn remote_manifest_value() -> Value {
        let main_hash = "b".repeat(64);
        let dependency_hash = "c".repeat(64);
        let elevated_hash = "d".repeat(64);
        let unrelated_hash = "e".repeat(64);
        json!({
            "schema": 2,
            "tag": "build-test",
            "runtime": {
                "sha256": "a".repeat(64), "bytes": 10, "entry": "python.exe",
                "license": "PSF", "source": "https://example.invalid/runtime"
            },
            "services": {
                "sample_dependency": {
                    "plugin_package": "auto-mas-dep",
                    "plugin_hash": dependency_hash.clone()
                }
            },
            "plugins": {
                "auto-mas-main": {
                    "sha256": main_hash, "bytes": 20, "module": "main_mod",
                    "entry": "src/main_mod/__init__.py", "version": "1.0", "script_type": "Probe",
                    "plugin_id": "main_plugin",
                    "supported_modes": ["AutoProxy", "ScriptConfig"],
                    "supports_execution": true,
                    "requires_elevation": false,
                    "license": "MIT", "source": "https://example.invalid/main",
                    "service_plugins": [{
                        "name": "sample_dependency",
                        "module": "dep_mod.plugin:Plugin",
                        "phase": "before",
                        "config": {"limit": 3}
                    }]
                },
                "auto-mas-dep": {
                    "sha256": dependency_hash, "bytes": 30, "module": "dep_mod",
                    "entry": "src/dep_mod/__init__.py", "version": "1.0", "script_type": "Dep",
                    "plugin_id": "sample_dependency",
                    "supported_modes": [],
                    "supports_execution": false,
                    "requires_elevation": false,
                    "license": "MIT", "source": "https://example.invalid/dep"
                },
                "auto-mas-elevated": {
                    "sha256": elevated_hash, "bytes": 40, "module": "elevated_mod",
                    "entry": "src/elevated_mod/__init__.py", "version": "1.0", "script_type": "Elevated",
                    "plugin_id": "elevated_plugin",
                    "supported_modes": ["AutoProxy"],
                    "supports_execution": false,
                    "requires_elevation": true,
                    "license": "MIT", "source": "https://example.invalid/elevated"
                },
                "auto-mas-unrelated": {
                    "sha256": unrelated_hash, "bytes": 50, "module": "unrelated_mod",
                    "entry": "src/unrelated_mod/__init__.py", "version": "1.0", "script_type": "Unrelated",
                    "plugin_id": "unrelated_plugin",
                    "supported_modes": ["AutoProxy"],
                    "supports_execution": true,
                    "requires_elevation": false,
                    "license": "MIT", "source": "https://example.invalid/unrelated"
                }
            }
        })
    }

    fn remote_manifest(value: &Value) -> Manifest {
        parse_manifest(value.to_string().as_bytes()).unwrap()
    }

    fn valid_remote_run_request() -> Value {
        json!({
            "type": "run",
            "module": "main_mod",
            "plugin_package": "auto-mas-main",
            "plugin_hash": "b".repeat(64),
            "session_kind": "local_user",
            "service_plugins": [{
                "name": "sample_dependency",
                "module": "dep_mod.plugin:Plugin",
                "phase": "before",
                "config": {"limit": 3},
                "plugin_package": "auto-mas-dep",
                "plugin_hash": "c".repeat(64)
            }],
            "tree": {
                "info": {
                    "execution_session": {
                        "kind": "local_user",
                        "channel_id": "channel-1"
                    }
                }
            }
        })
    }

    fn verify_fixture_run(manifest: &Manifest, request: &Value) -> Result<(), String> {
        verify_remote_run_request_with_manifest(
            manifest,
            request,
            "auto-mas-main",
            "main_mod",
            &"b".repeat(64),
        )
    }

    #[test]
    fn remote_launch_requires_executable_autoproxy_plugin() {
        let value = remote_manifest_value();
        let manifest = remote_manifest(&value);
        let runtime_hash = "a".repeat(64);
        let plugin_hash = "b".repeat(64);
        assert!(verify_remote_launch_with_manifest(
            &manifest, "auto-mas-main", "main_mod", &runtime_hash, &plugin_hash
        ).is_ok());

        let mut missing_execution = value.clone();
        let _ = missing_execution["plugins"]["auto-mas-main"].as_object_mut().unwrap()
            .remove("supports_execution");
        assert!(verify_remote_launch_with_manifest(
            &remote_manifest(&missing_execution), "auto-mas-main", "main_mod", &runtime_hash, &plugin_hash
        ).is_err());

        let mut no_auto_proxy = value.clone();
        no_auto_proxy["plugins"]["auto-mas-main"]["supported_modes"] = json!(["ScriptConfig"]);
        assert!(verify_remote_launch_with_manifest(
            &remote_manifest(&no_auto_proxy), "auto-mas-main", "main_mod", &runtime_hash, &plugin_hash
        ).is_err());

        let mut elevated = value.clone();
        elevated["plugins"]["auto-mas-main"]["requires_elevation"] = json!(true);
        assert!(verify_remote_launch_with_manifest(
            &remote_manifest(&elevated), "auto-mas-main", "main_mod", &runtime_hash, &plugin_hash
        ).is_ok());

        let mut invalid_elevation = value;
        invalid_elevation["plugins"]["auto-mas-main"]["requires_elevation"] = json!("yes");
        assert!(parse_manifest(invalid_elevation.to_string().as_bytes()).is_err());
    }

    #[test]
    fn remote_run_requires_local_user_session() {
        let manifest = remote_manifest(&remote_manifest_value());
        let request = valid_remote_run_request();
        assert!(verify_fixture_run(&manifest, &request).is_ok());

        let mut main_session = request.clone();
        main_session["tree"]["info"]["execution_session"]["kind"] = json!("main");
        assert!(verify_fixture_run(&manifest, &main_session).is_err());

        let mut mismatched_kind = request.clone();
        mismatched_kind["session_kind"] = json!("main");
        assert!(verify_fixture_run(&manifest, &mismatched_kind).is_err());

        let mut invalid_channel = request.clone();
        invalid_channel["tree"]["info"]["execution_session"]["channel_id"] = json!("bad:channel");
        assert!(verify_fixture_run(&manifest, &invalid_channel).is_err());

        let mut missing_session = request.clone();
        let _ = missing_session["tree"]["info"].as_object_mut().unwrap().remove("execution_session");
        assert!(verify_fixture_run(&manifest, &missing_session).is_err());

        let mut legacy_local_user = request;
        let _ = legacy_local_user.as_object_mut().unwrap().remove("session_kind");
        assert!(verify_fixture_run(&manifest, &legacy_local_user).is_ok());
    }

    #[test]
    fn remote_run_services_must_match_main_declarations() {
        let manifest = remote_manifest(&remote_manifest_value());
        let request = valid_remote_run_request();
        assert!(verify_fixture_run(&manifest, &request).is_ok());

        let mut missing = request.clone();
        let _ = missing.as_object_mut().unwrap().remove("service_plugins");
        assert!(verify_fixture_run(&manifest, &missing).is_err());

        let mut empty = request.clone();
        empty["service_plugins"] = json!([]);
        assert!(verify_fixture_run(&manifest, &empty).is_err());

        let mut extra = request.clone();
        extra["service_plugins"].as_array_mut().unwrap().push(json!({
            "name": "unrelated",
            "module": "unrelated_mod:Plugin",
            "phase": "before",
            "config": null,
            "plugin_package": "auto-mas-unrelated",
            "plugin_hash": "e".repeat(64)
        }));
        assert!(verify_fixture_run(&manifest, &extra).is_err());

        for (field, replacement) in [
            ("name", json!("other")),
            ("module", json!("dep_mod.other:Plugin")),
            ("phase", json!("after")),
            ("plugin_package", json!("auto-mas-unrelated")),
            ("plugin_hash", json!("e".repeat(64))),
            ("config", json!({"limit": 4})),
        ] {
            let mut changed = request.clone();
            changed["service_plugins"][0][field] = replacement;
            assert!(verify_fixture_run(&manifest, &changed).is_err(), "field {field} was not verified");
        }

        let mut extra_field = request;
        extra_field["service_plugins"][0]["path"] = json!("unexpected");
        assert!(verify_fixture_run(&manifest, &extra_field).is_err());
    }

    #[test]
    fn remote_run_rejects_untrusted_or_elevated_service_declarations() {
        let mut unknown = remote_manifest_value();
        let _ = unknown["services"].as_object_mut().unwrap().remove("sample_dependency");
        assert!(verify_fixture_run(&remote_manifest(&unknown), &valid_remote_run_request()).is_err());

        let mut self_reference = remote_manifest_value();
        self_reference["plugins"]["auto-mas-main"]["service_plugins"][0]["name"] = json!("main_self");
        self_reference["services"]["main_self"] = json!({
            "plugin_package": "auto-mas-main",
            "plugin_hash": "b".repeat(64)
        });
        assert!(verify_fixture_run(&remote_manifest(&self_reference), &valid_remote_run_request()).is_err());

        let mut elevated_dependency = remote_manifest_value();
        elevated_dependency["plugins"]["auto-mas-dep"]["requires_elevation"] = json!(true);
        assert!(verify_fixture_run(&remote_manifest(&elevated_dependency), &valid_remote_run_request()).is_err());

        let mut wrong_module = remote_manifest_value();
        wrong_module["plugins"]["auto-mas-main"]["service_plugins"][0]["module"] = json!("unrelated_mod:Plugin");
        assert!(verify_fixture_run(&remote_manifest(&wrong_module), &valid_remote_run_request()).is_err());

        let mut wrong_hash = remote_manifest_value();
        wrong_hash["services"]["sample_dependency"]["plugin_hash"] = json!("f".repeat(64));
        assert!(verify_fixture_run(&remote_manifest(&wrong_hash), &valid_remote_run_request()).is_err());
    }

    #[test]
    fn legacy_manifest_without_services_keeps_empty_service_declarations() {
        let mut value = remote_manifest_value();
        let _ = value["plugins"]["auto-mas-main"].as_object_mut().unwrap().remove("service_plugins");
        let _ = value.as_object_mut().unwrap().remove("services");
        let manifest = remote_manifest(&value);
        let runtime_hash = "a".repeat(64);
        let plugin_hash = "b".repeat(64);
        assert!(verify_remote_launch_with_manifest(
            &manifest, "auto-mas-main", "main_mod", &runtime_hash, &plugin_hash
        ).is_ok());

        let mut request = valid_remote_run_request();
        let _ = request.as_object_mut().unwrap().remove("service_plugins");
        assert!(verify_fixture_run(&manifest, &request).is_ok());

        let extra = valid_remote_run_request();
        assert!(verify_fixture_run(&manifest, &extra).is_err());

        let mut forged = valid_remote_run_request();
        forged["services"] = remote_manifest_value()["services"].clone();
        forged["manifest"] = remote_manifest_value();
        assert!(verify_fixture_run(&manifest, &forged).is_err());
    }

    fn repeated_hash(ch: char) -> String {
        ch.to_string().repeat(64)
    }

    fn tree_hash_for(files: &[(&str, &[u8])]) -> String {
        let mut entries: Vec<(&str, String)> = files
            .iter()
            .map(|(path, bytes)| (*path, crate::secret::sha256_hex(bytes)))
            .collect();
        entries.sort_by(|left, right| left.0.as_bytes().cmp(right.0.as_bytes()));
        let mut payload = Vec::new();
        for (path, digest) in entries {
            payload.extend_from_slice(digest.as_bytes());
            payload.extend_from_slice(b"  ");
            payload.extend_from_slice(path.as_bytes());
            payload.push(b'\n');
        }
        crate::secret::sha256_hex(&payload)
    }

    fn install_test_asset(
        root: &Path,
        name: &str,
        hash: &str,
        files: &[(&str, &[u8])],
    ) -> String {
        let directory = root.join(name).join(hash);
        let mut paths = Vec::with_capacity(files.len());
        for (relative, bytes) in files {
            let path = directory.join(relative);
            fs::create_dir_all(path.parent().unwrap()).unwrap();
            fs::write(&path, bytes).unwrap();
            paths.push(((*relative).to_string(), path));
        }
        let seal = tree_manifest_bytes(&paths).unwrap();
        let tree = crate::secret::sha256_hex(&seal);
        assert_eq!(tree, tree_hash_for(files));
        fs::write(directory.join(TREE_SEAL_FILE), &seal).unwrap();
        fs::write(directory.join(TREE_READY_FILE), hash).unwrap();
        fs::write(directory.join(TREE_COMPONENT_FILE), b"{}").unwrap();
        tree
    }

    fn admin_policy_fixture() -> Value {
        json!({
            "version": 1,
            "plugins": {
                "auto-mas-whimbox-adapter": {
                    "module": "whimbox_adapter",
                    "script_type": "Whimbox",
                    "repository": "https://github.com/AUTO-MAS-Project/AUTO-MAS-Whimbox-Adapter",
                    "ref": "515aecf3b5b8ecb228958769bf8af5ab399d5670"
                }
            }
        })
    }

    fn admin_manifest_value() -> Value {
        let runtime_hash = repeated_hash('a');
        let plugin_hash = repeated_hash('b');
        let runtime_tree = repeated_hash('1');
        let plugin_tree = repeated_hash('2');
        json!({
            "schema": 2,
            "tag": "build-admin",
            "runtime": {
                "sha256": runtime_hash, "bytes": 10, "entry": "python.exe",
                "tree_sha256": runtime_tree,
                "license": "PSF", "source": "https://example.invalid/runtime"
            },
            "plugins": {
                "auto-mas-whimbox-adapter": {
                    "sha256": plugin_hash, "bytes": 20, "module": "whimbox_adapter",
                    "entry": "src/whimbox_adapter/__init__.py", "version": "1.0",
                    "script_type": "Whimbox",
                    "repository": "https://github.com/AUTO-MAS-Project/AUTO-MAS-Whimbox-Adapter",
                    "source": "https://github.com/AUTO-MAS-Project/AUTO-MAS-Whimbox-Adapter/tree/515aecf3b5b8ecb228958769bf8af5ab399d5670",
                    "ref": "515aecf3b5b8ecb228958769bf8af5ab399d5670",
                    "execution_privilege": "inherit-admin",
                    "policy_version": 1,
                    "tree_sha256": plugin_tree,
                    "supported_modes": ["AutoProxy"],
                    "supports_execution": true,
                    "requires_elevation": true,
                    "license": "MIT"
                }
            }
        })
    }

    fn sealed_fixture(
        tag: &str,
    ) -> (PathBuf, Manifest, AdminPolicy, String, String) {
        let root = transport_test_root(tag);
        let runtime_hash = repeated_hash('a');
        let plugin_hash = repeated_hash('b');
        let runtime_files: &[(&str, &[u8])] = &[
            ("python.exe", b"MZ-runtime"),
            ("python312._pth", b"python312.zip\n"),
            ("LICENSE.txt", b"PSF"),
        ];
        let plugin_files: &[(&str, &[u8])] = &[
            ("src/whimbox_adapter/__init__.py", b"def main():\n    return True\n"),
            ("src/whimbox_adapter/data/a.json", b"{}"),
            ("LICENSE", b"MIT"),
        ];
        let runtime_tree = install_test_asset(&root, "mas-runtime", &runtime_hash, runtime_files);
        let plugin_tree = install_test_asset(
            &root,
            "auto-mas-whimbox-adapter",
            &plugin_hash,
            plugin_files,
        );
        let mut value = admin_manifest_value();
        value["runtime"]["tree_sha256"] = json!(runtime_tree);
        value["plugins"]["auto-mas-whimbox-adapter"]["tree_sha256"] = json!(plugin_tree);
        let manifest = parse_manifest(value.to_string().as_bytes()).unwrap();
        let policy = parse_admin_policy(admin_policy_fixture().to_string().as_bytes()).unwrap();
        (root, manifest, policy, runtime_hash, plugin_hash)
    }

    #[test]
    fn admin_policy_rejects_invalid_or_duplicate_entries() {
        assert_eq!(parse_admin_policy(ADMIN_POLICY).unwrap().plugins.len(), 2);
        let valid = admin_policy_fixture().to_string();
        assert!(parse_admin_policy(valid.as_bytes()).is_ok());

        let entry = r#""auto-mas-whimbox-adapter":{"module":"whimbox_adapter","script_type":"Whimbox","repository":"https://github.com/AUTO-MAS-Project/AUTO-MAS-Whimbox-Adapter","ref":"515aecf3b5b8ecb228958769bf8af5ab399d5670"}"#;
        let invalid = [
            format!(r#"{{"version":2,"plugins":{{{entry}}}}}"#),
            format!(r#"{{"version":1,"version":1,"plugins":{{{entry}}}}}"#),
            format!(r#"{{"version":1,"plugins":{{{entry},{entry}}}}}"#),
            format!(r#"{{"version":1,"unexpected":true,"plugins":{{{entry}}}}}"#),
            format!(
                r#"{{"version":1,"plugins":{{"auto-mas-whimbox-adapter":{{"module":"whimbox_adapter","script_type":"Whimbox","repository":"https://github.com/AUTO-MAS-Project/AUTO-MAS-Whimbox-Adapter.git","ref":"515aecf3b5b8ecb228958769bf8af5ab399d5670"}}}}}}"#
            ),
            format!(
                r#"{{"version":1,"plugins":{{"auto-mas-whimbox-adapter":{{"module":"whimbox_adapter","script_type":"Whimbox","repository":"https://github.com/AUTO-MAS-Project/AUTO-MAS-Whimbox-Adapter","ref":"515AECF3B5B8ECB228958769BF8AF5AB399D5670"}}}}}}"#
            ),
            format!(
                r#"{{"version":1,"plugins":{{"auto-mas-whimbox-adapter":{{"module":"whimbox_adapter","script_type":"Whimbox","repository":"https://github.com/AUTO-MAS-Project/AUTO-MAS-Whimbox-Adapter","ref":"515aecf3b5b8ecb228958769bf8af5ab399d567"}}}}}}"#
            ),
            format!(
                r#"{{"version":1,"plugins":{{"auto-mas-whimbox-adapter":{{"module":"whimbox_adapter","script_type":"Whimbox","repository":"https://github.com/other/AUTO-MAS-Whimbox-Adapter","ref":"515aecf3b5b8ecb228958769bf8af5ab399d5670"}}}}}}"#
            ),
            r#"{"version":1,"plugins":{}}"#.to_string(),
            "not-json".to_string(),
        ];
        for text in invalid {
            assert!(parse_admin_policy(text.as_bytes()).is_err(), "accepted policy: {text}");
        }
    }

    #[test]
    fn sealed_manifest_requires_complete_execution_fields() {
        let value = admin_manifest_value();
        assert!(parse_manifest(value.to_string().as_bytes()).is_ok());
        for field in ["tree_sha256", "execution_privilege", "policy_version"] {
            let mut broken = value.clone();
            broken["plugins"]["auto-mas-whimbox-adapter"]
                .as_object_mut()
                .unwrap()
                .remove(field);
            assert!(
                parse_manifest(broken.to_string().as_bytes()).is_err(),
                "manifest without {field} was accepted"
            );
        }

        let mut wrong_privilege = value.clone();
        wrong_privilege["plugins"]["auto-mas-whimbox-adapter"]["execution_privilege"] =
            json!("elevated");
        assert!(parse_manifest(wrong_privilege.to_string().as_bytes()).is_err());

        let mut wrong_policy = value.clone();
        wrong_policy["plugins"]["auto-mas-whimbox-adapter"]["policy_version"] = json!(2);
        assert!(parse_manifest(wrong_policy.to_string().as_bytes()).is_err());

        let mut runtime_privilege = value.clone();
        runtime_privilege["runtime"]["execution_privilege"] = json!("inherit-admin");
        assert!(parse_manifest(runtime_privilege.to_string().as_bytes()).is_err());

        let mut runtime_policy = value.clone();
        runtime_policy["runtime"]["policy_version"] = json!(1);
        assert!(parse_manifest(runtime_policy.to_string().as_bytes()).is_err());

        let mut runtime_tree_missing = value;
        runtime_tree_missing["runtime"]
            .as_object_mut()
            .unwrap()
            .remove("tree_sha256");
        assert!(parse_manifest(runtime_tree_missing.to_string().as_bytes()).is_err());
    }

    #[test]
    fn verify_worker_files_authorizes_only_pinned_admin_identity() {
        let (root, manifest, policy, runtime_hash, plugin_hash) = sealed_fixture("admin-ok");
        assert_eq!(
            verify_worker_files_at(
                &root,
                &manifest,
                &policy,
                "auto-mas-whimbox-adapter",
                "whimbox_adapter",
                &runtime_hash,
                &plugin_hash,
            ),
            Ok(true)
        );
        assert!(verify_worker_files_at(
            &root,
            &manifest,
            &policy,
            "auto-mas-whimbox-adapter",
            "wrong_module",
            &runtime_hash,
            &plugin_hash,
        )
        .is_err());
        assert_eq!(
            verify_worker_files_at(
                &root,
                &manifest,
                &policy,
                "auto-mas-whimbox-adapter",
                "whimbox_adapter",
                &repeated_hash('f'),
                &plugin_hash,
            ),
            Err("MAS 运行环境摘要与构建清单不符".to_string())
        );
        let _ = fs::remove_dir_all(root);

        let (root, manifest, policy, runtime_hash, plugin_hash) = sealed_fixture("admin-identity");
        let mut value = admin_manifest_value();
        value["runtime"]["tree_sha256"] =
            json!(manifest.runtime.as_ref().unwrap().tree_sha256.clone().unwrap());
        value["plugins"]["auto-mas-whimbox-adapter"]["tree_sha256"] =
            json!(manifest.plugins["auto-mas-whimbox-adapter"].tree_sha256.clone().unwrap());
        for (key, replacement) in [
            ("script_type", json!("Other")),
            ("module", json!("other_module")),
            ("repository", json!("https://github.com/AUTO-MAS-Project/Other-Adapter")),
            (
                "source",
                json!("https://github.com/AUTO-MAS-Project/AUTO-MAS-Whimbox-Adapter/tree/0000000000000000000000000000000000000000"),
            ),
            ("ref", json!("0000000000000000000000000000000000000000")),
        ] {
            let mut changed = value.clone();
            changed["plugins"]["auto-mas-whimbox-adapter"][key] = replacement;
            if key == "module" {
                changed["plugins"]["auto-mas-whimbox-adapter"]["entry"] =
                    json!("src/other_module/__init__.py");
            }
            let changed_manifest = parse_manifest(changed.to_string().as_bytes()).unwrap();
            assert!(
                verify_worker_files_at(
                    &root,
                    &changed_manifest,
                    &policy,
                    "auto-mas-whimbox-adapter",
                    if key == "module" { "other_module" } else { "whimbox_adapter" },
                    &runtime_hash,
                    &plugin_hash,
                )
                .is_err(),
                "admin identity accepted after changing {key}"
            );
        }
        let _ = fs::remove_dir_all(root);
    }

    #[test]
    fn verify_worker_files_rejects_unpinned_admin_and_policy_downgrade() {
        let (root, manifest, policy, runtime_hash, plugin_hash) = sealed_fixture("unpinned-admin");
        let runtime_tree = manifest.runtime.as_ref().unwrap().tree_sha256.clone().unwrap();
        let mut value = admin_manifest_value();
        value["plugins"]["auto-mas-whimbox-adapter"]["execution_privilege"] = json!("ordinary");
        let downgraded = parse_manifest(value.to_string().as_bytes()).unwrap();
        let error = verify_worker_files_at(
            &root,
            &downgraded,
            &policy,
            "auto-mas-whimbox-adapter",
            "whimbox_adapter",
            &runtime_hash,
            &plugin_hash,
        )
        .unwrap_err();
        assert!(error.contains("不能降级"), "{error}");

        let unpinned_hash = repeated_hash('c');
        let unpinned_tree = install_test_asset(
            &root,
            "auto-mas-unpinned",
            &unpinned_hash,
            &[
                ("src/other_module/__init__.py", b"pass\n"),
                ("LICENSE", b"MIT"),
            ],
        );
        let value = json!({
            "schema": 2,
            "tag": "build-unpinned",
            "runtime": {
                "sha256": runtime_hash, "bytes": 10, "entry": "python.exe",
                "tree_sha256": runtime_tree, "license": "PSF",
                "source": "https://example.invalid/runtime"
            },
            "plugins": {
                "auto-mas-unpinned": {
                    "sha256": unpinned_hash, "bytes": 20, "module": "other_module",
                    "entry": "src/other_module/__init__.py", "version": "1.0",
                    "script_type": "Whimbox", "license": "MIT",
                    "source": "https://example.invalid/untrusted",
                    "execution_privilege": "inherit-admin", "policy_version": 1,
                    "tree_sha256": unpinned_tree, "supports_execution": true,
                    "supported_modes": ["AutoProxy"], "requires_elevation": true
                }
            }
        });
        let unpinned = parse_manifest(value.to_string().as_bytes()).unwrap();
        let error = verify_worker_files_at(
            &root,
            &unpinned,
            &policy,
            "auto-mas-unpinned",
            "other_module",
            &runtime_hash,
            &unpinned_hash,
        )
        .unwrap_err();
        assert!(error.contains("不在固定管理员策略中"), "{error}");
        assert_eq!(
            verify_worker_files_at(
                &root,
                &manifest,
                &policy,
                "auto-mas-whimbox-adapter",
                "whimbox_adapter",
                &runtime_hash,
                &plugin_hash,
            ),
            Ok(true)
        );
        let _ = fs::remove_dir_all(root);
    }

    #[test]
    fn verify_worker_files_rejects_modified_missing_and_added_files() {
        let (root, manifest, policy, runtime_hash, plugin_hash) = sealed_fixture("tree-tamper");
        let plugin_dir = root.join("auto-mas-whimbox-adapter").join(&plugin_hash);
        let entry = plugin_dir.join("src/whimbox_adapter/__init__.py");
        let original = fs::read(&entry).unwrap();
        fs::write(&entry, b"def main():\n    return False\n").unwrap();
        let error = verify_worker_files_at(
            &root, &manifest, &policy, "auto-mas-whimbox-adapter", "whimbox_adapter",
            &runtime_hash, &plugin_hash,
        )
        .unwrap_err();
        assert!(error.contains("摘要与版本封条不一致"), "{error}");
        fs::write(&entry, &original).unwrap();

        fs::write(plugin_dir.join("src/whimbox_adapter/extra.py"), b"pass\n").unwrap();
        let error = verify_worker_files_at(
            &root, &manifest, &policy, "auto-mas-whimbox-adapter", "whimbox_adapter",
            &runtime_hash, &plugin_hash,
        )
        .unwrap_err();
        assert!(error.contains("未封存文件"), "{error}");
        fs::remove_file(plugin_dir.join("src/whimbox_adapter/extra.py")).unwrap();

        fs::remove_file(&entry).unwrap();
        let error = verify_worker_files_at(
            &root, &manifest, &policy, "auto-mas-whimbox-adapter", "whimbox_adapter",
            &runtime_hash, &plugin_hash,
        )
        .unwrap_err();
        assert!(error.contains("文件缺失"), "{error}");
        fs::write(&entry, &original).unwrap();

        fs::create_dir_all(plugin_dir.join("empty")).unwrap();
        let error = verify_worker_files_at(
            &root, &manifest, &policy, "auto-mas-whimbox-adapter", "whimbox_adapter",
            &runtime_hash, &plugin_hash,
        )
        .unwrap_err();
        assert!(error.contains("未封存目录"), "{error}");
        fs::remove_dir(plugin_dir.join("empty")).unwrap();

        let mut seal = fs::read(plugin_dir.join(TREE_SEAL_FILE)).unwrap();
        let last = seal.len() - 2;
        seal[last] = if seal[last] == b'0' { b'1' } else { b'0' };
        fs::write(plugin_dir.join(TREE_SEAL_FILE), &seal).unwrap();
        let error = verify_worker_files_at(
            &root, &manifest, &policy, "auto-mas-whimbox-adapter", "whimbox_adapter",
            &runtime_hash, &plugin_hash,
        )
        .unwrap_err();
        assert!(error.contains("封条摘要不匹配"), "{error}");
        let _ = fs::remove_dir_all(root);
    }

    #[test]
    fn verify_worker_files_rejects_ready_marker_and_seal_digest_mismatch() {
        let (root, manifest, policy, runtime_hash, plugin_hash) = sealed_fixture("ready-tamper");
        let plugin_dir = root.join("auto-mas-whimbox-adapter").join(&plugin_hash);
        fs::write(plugin_dir.join(TREE_READY_FILE), b"wrong").unwrap();
        let error = verify_worker_files_at(
            &root, &manifest, &policy, "auto-mas-whimbox-adapter", "whimbox_adapter",
            &runtime_hash, &plugin_hash,
        )
        .unwrap_err();
        assert!(error.contains("安装标记不匹配"), "{error}");
        fs::write(plugin_dir.join(TREE_READY_FILE), &plugin_hash).unwrap();

        let mut value = admin_manifest_value();
        value["runtime"]["tree_sha256"] =
            json!(manifest.runtime.as_ref().unwrap().tree_sha256.clone().unwrap());
        value["plugins"]["auto-mas-whimbox-adapter"]["tree_sha256"] = json!(repeated_hash('9'));
        let mismatched = parse_manifest(value.to_string().as_bytes()).unwrap();
        let error = verify_worker_files_at(
            &root, &mismatched, &policy, "auto-mas-whimbox-adapter", "whimbox_adapter",
            &runtime_hash, &plugin_hash,
        )
        .unwrap_err();
        assert!(error.contains("封条摘要不匹配"), "{error}");
        let _ = fs::remove_dir_all(root);
    }

    #[test]
    fn verify_worker_files_rejects_reparse_points_and_untrusted_acl() {
        let (root, manifest, policy, runtime_hash, plugin_hash) = sealed_fixture("reparse");
        let plugin_dir = root.join("auto-mas-whimbox-adapter").join(&plugin_hash);
        let link = plugin_dir.join("junction");
        let outside = root.join("outside");
        fs::create_dir_all(&outside).unwrap();
        let status = std::process::Command::new("cmd")
            .args(["/C", "mklink", "/J"])
            .arg(&link)
            .arg(&outside)
            .stdout(std::process::Stdio::null())
            .stderr(std::process::Stdio::null())
            .status()
            .expect("run mklink");
        assert!(status.success(), "could not create a test junction");
        let error = verify_worker_files_at(
            &root, &manifest, &policy, "auto-mas-whimbox-adapter", "whimbox_adapter",
            &runtime_hash, &plugin_hash,
        )
        .unwrap_err();
        assert!(error.contains("重解析点"), "{error}");
        let _ = fs::remove_dir(&link);
        let _ = fs::remove_dir_all(root);

        let (root, manifest, policy, runtime_hash, plugin_hash) = sealed_fixture("acl");
        let plugin_dir = root.join("auto-mas-whimbox-adapter").join(&plugin_hash);
        let status = std::process::Command::new("icacls")
            .arg(&plugin_dir)
            .args(["/grant", "*S-1-5-32-545:M"])
            .stdout(std::process::Stdio::null())
            .stderr(std::process::Stdio::null())
            .status()
            .expect("run icacls");
        assert!(status.success(), "could not grant Users modify for ACL test");
        let error = verify_worker_files_at(
            &root, &manifest, &policy, "auto-mas-whimbox-adapter", "whimbox_adapter",
            &runtime_hash, &plugin_hash,
        )
        .unwrap_err();
        assert!(error.contains("不可信账户写入"), "{error}");
        let _ = fs::remove_dir_all(root);
    }

    #[test]
    fn prepare_tree_seal_matches_manifest_contract_and_hides_management_files() {
        let root = transport_test_root("tree-seal");
        let hash = repeated_hash('b');
        let directory = root.join("auto-mas-probe").join(&hash);
        fs::create_dir_all(directory.join("src/probe")).unwrap();
        fs::write(directory.join("LICENSE"), b"MIT").unwrap();
        fs::write(directory.join("src/probe/__init__.py"), b"pass\n").unwrap();
        fs::write(directory.join("src/probe/z.txt"), b"z").unwrap();
        fs::write(directory.join("src/probe/a.txt"), b"a").unwrap();
        let files = [
            ("LICENSE", b"MIT".as_slice()),
            ("src/probe/__init__.py", b"pass\n".as_slice()),
            ("src/probe/a.txt", b"a".as_slice()),
            ("src/probe/z.txt", b"z".as_slice()),
        ];
        let expected = tree_hash_for(&files);
        prepare_tree_seal(&directory, &expected).unwrap();
        let seal = fs::read_to_string(directory.join(TREE_SEAL_FILE)).unwrap();
        assert!(seal.contains("  src/probe/a.txt\n"));
        assert!(seal.find("src/probe/a.txt").unwrap() < seal.find("src/probe/z.txt").unwrap());
        assert!(!seal.contains(TREE_READY_FILE));
        assert!(!seal.contains(TREE_COMPONENT_FILE));

        fs::write(directory.join(TREE_READY_FILE), &hash).unwrap();
        fs::write(directory.join(TREE_COMPONENT_FILE), b"{}").unwrap();
        let asset = TrustedAsset {
            name: "auto-mas-probe".into(),
            hash: hash.clone(),
            bytes: 1,
            entry: "src/probe/__init__.py".into(),
            module: "probe".into(),
            runtime: false,
            tree_sha256: Some(expected.clone()),
            metadata: None,
        };
        assert!(verify_asset_at(&directory, &asset).is_ok());
        fs::write(directory.join("src/probe/a.txt"), b"changed").unwrap();
        assert!(verify_asset_at(&directory, &asset).is_err());
        fs::write(directory.join("src/probe/a.txt"), b"a").unwrap();

        assert!(prepare_tree_seal(&directory, &expected).is_err());
        let _ = fs::remove_dir_all(root);
    }

    #[test]
    fn verify_worker_files_checks_service_dependencies() {
        let root = transport_test_root("services");
        let runtime_hash = repeated_hash('a');
        let main_hash = repeated_hash('b');
        let dep_hash = repeated_hash('c');
        let runtime_files: &[(&str, &[u8])] = &[
            ("python.exe", b"MZ-runtime"),
            ("python312._pth", b"python312.zip\n"),
            ("LICENSE.txt", b"PSF"),
        ];
        let main_files: &[(&str, &[u8])] = &[
            ("src/ordinary_mod/__init__.py", b"pass\n"),
            ("LICENSE", b"MIT"),
        ];
        let dep_files: &[(&str, &[u8])] = &[
            ("src/dep_mod/__init__.py", b"pass\n"),
            ("LICENSE", b"MIT"),
        ];
        let runtime_tree = install_test_asset(&root, "mas-runtime", &runtime_hash, runtime_files);
        let main_tree =
            install_test_asset(&root, "auto-mas-ordinary", &main_hash, main_files);
        let dep_tree = install_test_asset(&root, "auto-mas-dep", &dep_hash, dep_files);
        let admin_hash = repeated_hash('d');
        let admin_tree = install_test_asset(
            &root,
            "auto-mas-whimbox-adapter",
            &admin_hash,
            &[
                ("src/whimbox_adapter/__init__.py", b"pass\n"),
                ("LICENSE", b"MIT"),
            ],
        );
        let value = json!({
            "schema": 2,
            "tag": "build-services",
            "runtime": {
                "sha256": runtime_hash, "bytes": 10, "entry": "python.exe",
                "tree_sha256": runtime_tree, "license": "PSF",
                "source": "https://example.invalid/runtime"
            },
            "services": {
                "sample_dependency": {
                    "plugin_package": "auto-mas-dep",
                    "plugin_hash": dep_hash
                }
            },
            "plugins": {
                "auto-mas-ordinary": {
                    "sha256": main_hash, "bytes": 20, "module": "ordinary_mod",
                    "entry": "src/ordinary_mod/__init__.py", "version": "1.0",
                    "script_type": "Probe", "license": "MIT",
                    "source": "https://example.invalid/main",
                    "execution_privilege": "ordinary", "policy_version": 1,
                    "tree_sha256": main_tree, "supports_execution": true,
                    "supported_modes": ["AutoProxy"], "requires_elevation": false,
                    "service_plugins": [{
                        "name": "sample_dependency",
                        "module": "dep_mod.plugin:Plugin",
                        "phase": "before",
                        "config": {"limit": 1}
                    }]
                },
                "auto-mas-dep": {
                    "sha256": dep_hash, "bytes": 30, "module": "dep_mod",
                    "entry": "src/dep_mod/__init__.py", "version": "1.0",
                    "script_type": "Dep", "license": "MIT",
                    "source": "https://example.invalid/dep",
                    "execution_privilege": "ordinary", "policy_version": 1,
                    "tree_sha256": dep_tree, "supports_execution": false,
                    "supported_modes": [], "requires_elevation": false
                },
                "auto-mas-whimbox-adapter": {
                    "sha256": admin_hash, "bytes": 25, "module": "whimbox_adapter",
                    "entry": "src/whimbox_adapter/__init__.py", "version": "1.0",
                    "script_type": "Whimbox",
                    "repository": "https://github.com/AUTO-MAS-Project/AUTO-MAS-Whimbox-Adapter",
                    "source": "https://github.com/AUTO-MAS-Project/AUTO-MAS-Whimbox-Adapter/tree/515aecf3b5b8ecb228958769bf8af5ab399d5670",
                    "ref": "515aecf3b5b8ecb228958769bf8af5ab399d5670",
                    "execution_privilege": "inherit-admin", "policy_version": 1,
                    "tree_sha256": admin_tree, "supports_execution": true,
                    "supported_modes": ["AutoProxy"], "requires_elevation": true,
                    "license": "MIT",
                    "service_plugins": [{
                        "name": "sample_dependency",
                        "module": "dep_mod.plugin:Plugin",
                        "phase": "before",
                        "config": {"limit": 1}
                    }]
                }
            }
        });
        let manifest = parse_manifest(value.to_string().as_bytes()).unwrap();
        let policy = parse_admin_policy(admin_policy_fixture().to_string().as_bytes()).unwrap();
        assert_eq!(
            verify_worker_files_at(
                &root,
                &manifest,
                &policy,
                "auto-mas-ordinary",
                "ordinary_mod",
                &runtime_hash,
                &main_hash,
            ),
            Ok(false)
        );

        let error = verify_worker_files_at(
            &root,
            &manifest,
            &policy,
            "auto-mas-whimbox-adapter",
            "whimbox_adapter",
            &runtime_hash,
            &admin_hash,
        )
        .unwrap_err();
        assert!(error.contains("不能依赖额外服务插件"), "{error}");

        fs::write(
            root.join("auto-mas-dep").join(&dep_hash).join("src/dep_mod/__init__.py"),
            b"tampered\n",
        )
        .unwrap();
        let error = verify_worker_files_at(
            &root,
            &manifest,
            &policy,
            "auto-mas-ordinary",
            "ordinary_mod",
            &runtime_hash,
            &main_hash,
        )
        .unwrap_err();
        assert!(error.contains("版本封条不一致"), "{error}");
        let _ = fs::remove_dir_all(root);
    }

    #[test]
    fn verify_worker_files_keeps_legacy_ordinary_manifest_compatible() {
        let root = transport_test_root("legacy");
        let runtime_hash = repeated_hash('a');
        let plugin_hash = repeated_hash('b');
        let runtime_files: &[(&str, &[u8])] = &[
            ("python.exe", b"MZ-runtime"),
            ("python312._pth", b"python312.zip\n"),
            ("LICENSE.txt", b"PSF"),
        ];
        let plugin_files: &[(&str, &[u8])] = &[
            ("src/probe/__init__.py", b"pass\n"),
            ("LICENSE", b"MIT"),
        ];
        for (name, hash, files) in [
            ("mas-runtime", runtime_hash.as_str(), runtime_files),
            ("auto-mas-probe", plugin_hash.as_str(), plugin_files),
        ] {
            let directory = root.join(name).join(hash);
            for (relative, bytes) in files {
                let path = directory.join(relative);
                fs::create_dir_all(path.parent().unwrap()).unwrap();
                fs::write(path, bytes).unwrap();
            }
            fs::write(directory.join(TREE_READY_FILE), hash).unwrap();
        }
        let value = json!({
            "schema": 2,
            "tag": "build-legacy",
            "runtime": {
                "sha256": runtime_hash, "bytes": 10, "entry": "python.exe",
                "license": "PSF", "source": "https://example.invalid/runtime"
            },
            "plugins": {
                "auto-mas-probe": {
                    "sha256": plugin_hash, "bytes": 20, "module": "probe",
                    "entry": "src/probe/__init__.py", "version": "1.0",
                    "script_type": "Probe", "license": "MIT",
                    "source": "https://example.invalid/probe",
                    "supports_execution": true,
                    "supported_modes": ["AutoProxy"],
                    "requires_elevation": false
                }
            }
        });
        let manifest = parse_manifest(value.to_string().as_bytes()).unwrap();
        let policy = parse_admin_policy(admin_policy_fixture().to_string().as_bytes()).unwrap();
        assert_eq!(
            verify_worker_files_at(
                &root,
                &manifest,
                &policy,
                "auto-mas-probe",
                "probe",
                &runtime_hash,
                &plugin_hash,
            ),
            Ok(false)
        );
        let _ = fs::remove_dir_all(root);
    }

    fn transport_test_root(tag: &str) -> PathBuf {
        let nanos = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).unwrap().as_nanos();
        let root = std::env::temp_dir().join(format!(
            "yomori-mas-transport-{tag}-{}-{nanos}", std::process::id()
        ));
        fs::create_dir_all(&root).unwrap();
        root
    }

    fn transport_receiver(root: &Path, command_id: &str, execution_id: &str, name: &str)
        -> (Arc<Receiver>, mpsc::Receiver<(i64, Vec<u8>)>)
    {
        let (sender, receiver_rx) = mpsc::sync_channel(ASSET_QUEUE);
        let asset = TrustedAsset {
            name: name.to_string(),
            hash: "b".repeat(64),
            bytes: 10,
            entry: "src/probe/__init__.py".to_string(),
            module: "probe".to_string(),
            runtime: false,
            tree_sha256: None,
            metadata: None,
        };
        let receiver = Arc::new(Receiver {
            command_id: command_id.to_string(),
            execution_id: execution_id.to_string(),
            asset,
            root: root.to_path_buf(),
            log: Arc::new(AgentLog::for_test(root.join("agent.log"))),
            output: Arc::new(SessionOutput::default()),
            cancelled: AtomicBool::new(false),
            state: Mutex::new(RxState { next_seq: 0, sender: Some(sender) }),
            active: AtomicBool::new(true),
        });
        (receiver, receiver_rx)
    }

    #[test]
    fn accept_data_enforces_chunk_limits_and_contiguous_sequence() {
        let root = transport_test_root("accept-data");
        let assets = MasAssets::new(Arc::new(AgentLog::for_test(root.join("agent.log"))));
        let exec = "a".repeat(32);
        let name = "auto-mas-probe";
        let command = "aaa111aaa111";
        let (receiver, rx) = transport_receiver(&root, command, &exec, name);
        {
            let mut map = assets.receivers.lock().unwrap();
            map.insert((exec.clone(), name.to_string()), Arc::clone(&receiver));
        }

        let chunk = vec![7u8; ASSET_CHUNK_BYTES];
        let max_b64 = crate::secret::base64_encode(&chunk);
        assert_eq!(max_b64.len(), 87384);
        let over_b64 = crate::secret::base64_encode(&vec![1u8; ASSET_CHUNK_BYTES + 1]);
        let too_long = "A".repeat((ASSET_CHUNK_BYTES + 2) / 3 * 4 + 5);
        let payload = crate::secret::base64_encode(b"12345");

        for (seq, data, expected) in [
            (1, "", "长度无效"),
            (1, too_long.as_str(), "长度无效"),
            (1, "!!!!", "不是合法 base64"),
            (1, over_b64.as_str(), "超过上限"),
        ] {
            let error = assets.accept_data(command, &exec, name, seq, data).unwrap_err();
            assert!(error.contains(expected), "unexpected error for {expected}: {error}");
        }
        let error = assets.accept_data("bbb222bbb222", &exec, name, 1, &payload).unwrap_err();
        assert!(error.contains("命令标识不匹配"), "{error}");
        let error = assets.accept_data(command, &"b".repeat(32), name, 1, &payload).unwrap_err();
        assert!(error.contains("不存在或已结束"), "{error}");
        let error = assets.accept_data(command, &exec, name, 0, &payload).unwrap_err();
        assert!(error.contains("序号不连续"), "{error}");
        let error = assets.accept_data(command, &exec, name, 2, &payload).unwrap_err();
        assert!(error.contains("期望 1，收到 2"), "{error}");

        assets.accept_data(command, &exec, name, 1, &payload).unwrap();
        assert_eq!(rx.recv().unwrap(), (1, b"12345".to_vec()));
        let error = assets.accept_data(command, &exec, name, 1, &payload).unwrap_err();
        assert!(error.contains("期望 2，收到 1"), "{error}");
        let error = assets.accept_data(command, &exec, name, 3, &payload).unwrap_err();
        assert!(error.contains("期望 2，收到 3"), "{error}");
        assets.accept_data(command, &exec, name, 2, &payload).unwrap();
        assert_eq!(rx.recv().unwrap(), (2, b"12345".to_vec()));

        assert!(assets.abort(command, &exec, name, "done"));
        assert!(!assets.has_pending(command, &exec));
        let error = assets.accept_data(command, &exec, name, 3, &payload).unwrap_err();
        assert!(error.contains("不存在或已结束"), "{error}");
        let _ = fs::remove_dir_all(root);
    }

    #[test]
    fn stale_worker_removal_keeps_replacement_receiver_for_same_key() {
        let root = transport_test_root("replacement");
        let assets = MasAssets::new(Arc::new(AgentLog::for_test(root.join("agent.log"))));
        let exec = "c".repeat(32);
        let name = "auto-mas-probe";
        let (old, _old_rx) = transport_receiver(&root, "aaa111aaa111", &exec, name);
        let key = (exec.clone(), name.to_string());
        assets.receivers.lock().unwrap().insert(key.clone(), Arc::clone(&old));
        assert!(assets.abort(&old.command_id, &exec, name, "cancelled"));
        assert!(old.cancelled.load(Ordering::SeqCst));

        let (new, _new_rx) = transport_receiver(&root, "bbb222bbb222", &exec, name);
        assets.receivers.lock().unwrap().insert(key.clone(), Arc::clone(&new));
        let stale_abort = assets.abort(&old.command_id, &exec, name, "stale");
        assert!(!stale_abort, "stale abort evicted the replacement receiver");
        assert!(assets.has_pending(&new.command_id, &exec));

        assets.remove_receiver(&old);
        let still_current = {
            let map = assets.receivers.lock().unwrap();
            map.get(&key).is_some_and(|current| Arc::ptr_eq(current, &new))
        };
        assert!(still_current, "stale worker cleanup evicted the replacement receiver");
        assert!(assets.has_pending(&new.command_id, &exec));

        assets.remove_receiver(&new);
        assert!(!assets.has_pending(&new.command_id, &exec));
        let _ = fs::remove_dir_all(root);
    }

    #[test]
    fn disconnect_abort_all_clears_receivers_and_closes_queues() {
        let root = transport_test_root("disconnect");
        let assets = MasAssets::new(Arc::new(AgentLog::for_test(root.join("agent.log"))));
        let (first, first_rx) = transport_receiver(&root, "aaa111aaa111", &"d".repeat(32), "auto-mas-probe");
        let (second, second_rx) = transport_receiver(&root, "bbb222bbb222", &"e".repeat(32), "auto-mas-runtime");
        {
            let mut map = assets.receivers.lock().unwrap();
            map.insert((first.execution_id.clone(), first.asset.name.clone()), Arc::clone(&first));
            map.insert((second.execution_id.clone(), second.asset.name.clone()), Arc::clone(&second));
        }
        assert!(assets.abort_all("connection-closed"));
        assert!(assets.receivers.lock().unwrap().is_empty());
        assert!(!assets.has_pending(&first.command_id, &first.execution_id));
        assert!(!assets.has_pending(&second.command_id, &second.execution_id));
        for receiver in [&first, &second] {
            assert!(receiver.cancelled.load(Ordering::SeqCst));
            assert!(receiver.state.lock().unwrap().sender.is_none());
        }
        assert_eq!(first_rx.recv(), Err(mpsc::RecvError));
        assert_eq!(second_rx.recv(), Err(mpsc::RecvError));
        assert!(!assets.abort_all("connection-closed"));
        let _ = fs::remove_dir_all(root);
    }
}
