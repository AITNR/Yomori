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

    pub fn empty() -> Self {
        Self { runtime: None, plugins: HashMap::new() }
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
    Ok(Manifest { runtime: Some(runtime), plugins })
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
    let runtime = manifest.runtime.as_ref().ok_or_else(|| "嵌入的组件清单缺少运行环境".to_string())?;
    if runtime.hash != runtime_hash {
        return Err("MAS 远端运行环境摘要与构建清单不符".to_string());
    }
    let plugin = manifest.plugins.get(package)
        .ok_or_else(|| "MAS 远端插件不在当前构建清单中".to_string())?;
    if plugin.hash != plugin_hash || plugin.module != module {
        return Err("MAS 远端插件摘要或模块与构建清单不符".to_string());
    }
    Ok(())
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
}
