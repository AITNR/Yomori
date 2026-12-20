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
use serde_json::{json, Map, Value};
use std::collections::HashMap;
use std::fs::{self, File, OpenOptions};
use std::io::Write;
use std::os::windows::fs::OpenOptionsExt;
use std::path::{Path, PathBuf};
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
    let runtime = TrustedAsset {
        name: "mas-runtime".to_string(),
        hash: runtime_hash.clone(),
        bytes: runtime_bytes,
        entry,
        module: String::new(),
        runtime: true,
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
            metadata: Some(metadata_text),
        });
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
            && entry.path().is_file()
    })
}

fn asset_ready_at(root: &Path, asset: &TrustedAsset) -> bool {
    let directory = root.join(&asset.name).join(&asset.hash);
    let marker_ok = fs::read_to_string(directory.join(".ready")).map(|text| text == asset.hash).unwrap_or(false);
    if !marker_ok {
        return false;
    }
    if !directory.join(&asset.entry).is_file() || !has_license(&directory) {
        return false;
    }
    if asset.runtime {
        directory.join("python312._pth").is_file()
    } else {
        directory.join("src").join(&asset.module).join("__init__.py").is_file()
    }
}

pub fn verify_remote_launch(
    package: &str,
    module: &str,
    runtime_hash: &str,
    plugin_hash: &str,
) -> Result<(), String> {
    let manifest = embedded_manifest()?;
    verify_remote_launch_with_manifest(&manifest, package, module, runtime_hash, plugin_hash)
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

fn verify_remote_plugin_capability(asset: &TrustedAsset) -> Result<(), String> {
    let metadata = asset_metadata(asset)?;
    if asset_bool(&metadata, "requires_elevation")?.unwrap_or(false) {
        return Err("MAS 远端插件需要提权，拒绝执行".to_string());
    }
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
    assets.remove(&receiver.execution_id, &receiver.asset.name);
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

    fn remove(&self, execution_id: &str, name: &str) {
        let mut map = self.receivers.lock().unwrap_or_else(|e| e.into_inner());
        map.remove(&(execution_id.to_string(), name.to_string()));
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
            self.remove(execution_id, &receiver.asset.name);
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
            let map = self.receivers.lock().unwrap_or_else(|e| e.into_inner());
            map.get(&(execution_id.to_string(), name.to_string())).cloned()
                .filter(|r| r.command_id == command_id)
        };
        if let Some(receiver) = receiver {
            self.remove(execution_id, name);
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
            module: "probe".into(), runtime: false, metadata: None,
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
    fn remote_launch_requires_executable_non_elevated_autoproxy_plugin() {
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

        let mut elevated = value;
        elevated["plugins"]["auto-mas-main"]["requires_elevation"] = json!(true);
        let error = verify_remote_launch_with_manifest(
            &remote_manifest(&elevated), "auto-mas-main", "main_mod", &runtime_hash, &plugin_hash
        ).unwrap_err();
        assert!(error.contains("提权"), "unexpected error: {error}");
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
}
