//! 跨机 MAS 下载结果接收（目标代理侧）。
//!
//! 控制器只提供经过本机下载服务校验的普通文件、安全文件名、大小与 SHA-256。
//! 目标代理不执行文件、不接受路径：目录固定落在当前目标账户的 LocalAppData 下，
//! 先写同目录临时文件，校验长度与摘要并刷新后原子改名。分片按顺序写入后才确认，
//! 取消、断连或协议错误会中断写入并删除临时文件。

use crate::log::AgentLog;
use crate::proto::Frame;
use crate::session::SessionOutput;
use std::collections::{HashMap, HashSet};
use std::fs::{self, File, OpenOptions};
use std::io::{ErrorKind, Write};
use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
use std::path::{Component, Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::{self, SyncSender, TrySendError};
use std::sync::{Arc, Mutex};
use std::thread;

pub const DOWNLOAD_CHUNK_BYTES: usize = 64 * 1024;
const DOWNLOAD_QUEUE: usize = 8;
const MAX_DOWNLOAD_BYTES: u64 = 4 * 1024 * 1024 * 1024;
const MAX_TOTAL_BYTES: u64 = 8 * 1024 * 1024 * 1024;
const MAX_ACTIVE_DOWNLOADS: usize = 4;
const FILE_ATTRIBUTE_REPARSE_POINT: u32 = 0x400;

fn valid_command_id(value: &str) -> bool {
    !value.is_empty()
        && value.len() <= 128
        && value.bytes().all(|byte| byte.is_ascii_alphanumeric() || matches!(byte, b'-' | b'_' | b'.'))
}

fn valid_execution_id(value: &str) -> bool {
    value.len() == 32 && value.bytes().all(|byte| byte.is_ascii_digit() || (b'a'..=b'f').contains(&byte))
}

fn valid_transfer_id(value: &str) -> bool {
    value.len() == 32 && value.bytes().all(|byte| byte.is_ascii_digit() || (b'a'..=b'f').contains(&byte))
}

fn valid_hash(value: &str) -> bool {
    value.len() == 64 && value.bytes().all(|byte| byte.is_ascii_digit() || (b'a'..=b'f').contains(&byte))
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

pub(crate) fn valid_download_name(value: &str) -> bool {
    let bytes = value.as_bytes();
    if bytes.is_empty() || bytes.len() > 96 || !bytes[0].is_ascii_alphanumeric() {
        return false;
    }
    if !bytes.iter().all(|byte| byte.is_ascii_alphanumeric() || matches!(*byte, b'.' | b'_' | b'-')) {
        return false;
    }
    if value.ends_with('.') || value.ends_with(' ') {
        return false;
    }
    !reserved_device_name(value)
}

fn reserved_device_name(value: &str) -> bool {
    let stem = value.split('.').next().unwrap_or("").to_ascii_uppercase();
    matches!(stem.as_str(), "CON" | "PRN" | "AUX" | "NUL")
        || (stem.len() == 4
            && (stem.starts_with("COM") || stem.starts_with("LPT"))
            && matches!(stem.as_bytes()[3], b'1'..=b'9'))
}

fn enabled() -> bool {
    std::env::var("YOMORI_ENABLE_REMOTE_MAS").map(|value| value == "1").unwrap_or(false)
}

fn download_base() -> Result<PathBuf, String> {
    let profile = std::env::var_os("USERPROFILE")
        .filter(|value| !value.is_empty())
        .map(PathBuf::from)
        .ok_or_else(|| "无法确定目标账户用户目录".to_string())?;
    if !profile.is_absolute() {
        return Err("目标账户用户目录不是绝对路径".to_string());
    }
    validate_absolute_components(&profile)?;
    let base = match std::env::var_os("LOCALAPPDATA")
        .filter(|value| !value.is_empty())
        .map(PathBuf::from)
    {
        Some(local) => {
            if !local.is_absolute() || !is_within_profile(&local, &profile) {
                return Err("目标账户下载目录不在当前用户目录内".to_string());
            }
            local
        }
        None => profile.join("AppData").join("Local"),
    };
    if !base.is_absolute() {
        return Err("目标账户下载根目录不是绝对路径".to_string());
    }
    validate_absolute_components(&base)?;
    if !walk_plain_path(&base, true).map_err(|error| format!("目标账户下载根目录不安全：{error}"))? {
        return Err("目标账户下载根目录不存在".to_string());
    }
    Ok(base)
}

fn is_within_profile(base: &Path, profile: &Path) -> bool {
    if validate_absolute_components(base).is_err() || validate_absolute_components(profile).is_err() {
        return false;
    }
    let normalize = |path: &Path| normal_path(path).replace('/', "\\").to_ascii_lowercase();
    let base_text = normalize(base);
    let profile_text = normalize(profile);
    let profile_text = profile_text.trim_end_matches('\\');
    if profile_text.is_empty() {
        return false;
    }
    match base_text.strip_prefix(profile_text) {
        Some(rest) => rest.is_empty() || rest.starts_with('\\'),
        None => false,
    }
}

#[allow(dead_code)]
pub(crate) fn download_root() -> Result<PathBuf, String> {
    let base = download_base()?;
    Ok(base.join("Yomori").join("MAS").join("downloads").join("remote"))
}

fn short_digest(value: &str) -> String {
    let mut hasher = crate::secret::Sha256::new();
    hasher.update(value.as_bytes());
    hasher.finalize_hex()[..16].to_string()
}

fn command_dir(root: &Path, command_id: &str) -> PathBuf {
    root.join(format!("cmd-{}", short_digest(command_id)))
}

fn execution_dir(root: &Path, command_id: &str, execution_id: &str) -> PathBuf {
    command_dir(root, command_id).join(format!("exec-{}", short_digest(execution_id)))
}

fn transfer_dir(root: &Path, command_id: &str, execution_id: &str, transfer_id: &str) -> PathBuf {
    execution_dir(root, command_id, execution_id).join(transfer_id)
}

fn validate_absolute_components(path: &Path) -> Result<(), String> {
    let mut prefix = false;
    let mut root = false;
    for component in path.components() {
        match component {
            Component::Prefix(_) if !prefix && !root => prefix = true,
            Component::RootDir if prefix && !root => root = true,
            Component::Normal(_) if root => {}
            _ => return Err("下载路径必须是无相对段的绝对路径".to_string()),
        }
    }
    if !root {
        return Err("下载路径缺少根目录".to_string());
    }
    Ok(())
}

fn plain_metadata(path: &Path) -> Result<Option<fs::Metadata>, String> {
    match fs::symlink_metadata(path) {
        Ok(metadata) => {
            if metadata.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0 {
                return Err(format!("路径不能包含链接或重解析点：{}", path.display()));
            }
            Ok(Some(metadata))
        }
        Err(error) if error.kind() == ErrorKind::NotFound => Ok(None),
        Err(error) => Err(format!("检查下载路径失败（{}）：{error}", path.display())),
    }
}

/// Walks the original path without resolving links. Every existing component must be a
/// directory, except the final component when `final_directory` is false. `Ok(false)` means
/// a component was not found; any other metadata error is returned instead of swallowed.
fn walk_plain_path(path: &Path, final_directory: bool) -> Result<bool, String> {
    validate_absolute_components(path)?;
    let components: Vec<Component<'_>> = path.components().collect();
    let mut current = PathBuf::new();
    for (index, component) in components.iter().enumerate() {
        match component {
            Component::Prefix(_) => {
                current.push(component.as_os_str());
                continue;
            }
            Component::RootDir | Component::Normal(_) => current.push(component.as_os_str()),
            _ => return Err("下载路径包含无效段".to_string()),
        }
        let Some(metadata) = plain_metadata(&current)? else {
            return Ok(false);
        };
        let is_last = index + 1 == components.len();
        if !metadata.is_dir() && (!is_last || final_directory) {
            return Err(format!("下载路径段不是目录：{}", current.display()));
        }
    }
    Ok(true)
}

/// Creates only fixed child directories below an already validated base. Each missing level is
/// created alone and re-walked from the drive/share root before continuing, so a junction or
/// symlink inserted at any level is never traversed or written through.
fn ensure_directory_chain(base: &Path, target: &Path) -> Result<PathBuf, String> {
    validate_absolute_components(base)?;
    validate_absolute_components(target)?;
    if !target.starts_with(base) || target == base {
        return Err("下载目录越出固定根目录".to_string());
    }
    if !walk_plain_path(base, true).map_err(|error| format!("下载根目录不安全：{error}"))? {
        return Err("目标账户下载根目录不存在".to_string());
    }
    let relative = target.strip_prefix(base)
        .map_err(|_| "下载目录越出固定根目录".to_string())?;
    let mut current = base.to_path_buf();
    for component in relative.components() {
        let Component::Normal(part) = component else {
            return Err("下载目录包含无效段".to_string());
        };
        current.push(part);
        if walk_plain_path(&current, true)? {
            continue;
        }
        match fs::create_dir(&current) {
            Ok(()) => {}
            Err(error) if error.kind() == ErrorKind::AlreadyExists => {}
            Err(error) => return Err(format!("创建下载目录失败（{}）：{error}", current.display())),
        }
        if !walk_plain_path(&current, true)? {
            return Err(format!("创建下载目录后仍不存在：{}", current.display()));
        }
    }
    if !walk_plain_path(target, true)? {
        return Err("下载目录不存在".to_string());
    }
    Ok(target.to_path_buf())
}

fn remove_owned_file(path: &Path) -> Result<(), String> {
    if !walk_plain_path(path, false)? {
        return Ok(());
    }
    match fs::remove_file(path) {
        Ok(()) => Ok(()),
        Err(error) if error.kind() == ErrorKind::NotFound => Ok(()),
        Err(error) => Err(format!("删除下载文件失败（{}）：{error}", path.display())),
    }
}

fn remove_empty_owned_directory(path: &Path) -> Result<(), String> {
    if !walk_plain_path(path, true)? {
        return Ok(());
    }
    let mut entries = fs::read_dir(path)
        .map_err(|error| format!("读取下载目录失败（{}）：{error}", path.display()))?;
    if entries.next().is_some() {
        return Ok(());
    }
    if !walk_plain_path(path, true)? {
        return Ok(());
    }
    match fs::remove_dir(path) {
        Ok(()) => Ok(()),
        Err(error) if error.kind() == ErrorKind::NotFound => Ok(()),
        Err(error) => Err(format!("删除空下载目录失败（{}）：{error}", path.display())),
    }
}

fn remove_plain_tree(path: &Path) -> Result<(), String> {
    if !walk_plain_path(path, false)? {
        return Ok(());
    }
    let metadata = plain_metadata(path)?.ok_or_else(|| "待清理下载目录不存在".to_string())?;
    if !metadata.is_dir() {
        if !walk_plain_path(path, false)? {
            return Ok(());
        }
        return match fs::remove_file(path) {
            Ok(()) => Ok(()),
            Err(error) if error.kind() == ErrorKind::NotFound => Ok(()),
            Err(error) => Err(format!("删除下载文件失败（{}）：{error}", path.display())),
        };
    }
    let entries = fs::read_dir(path)
        .map_err(|error| format!("读取下载目录失败（{}）：{error}", path.display()))?;
    let mut children = Vec::new();
    for entry in entries {
        let entry = entry.map_err(|error| format!("读取下载目录项失败（{}）：{error}", path.display()))?;
        let child = entry.path();
        if walk_plain_path(&child, false)? {
            children.push(child);
        }
    }
    for child in children {
        remove_plain_tree(&child)?;
    }
    if !walk_plain_path(path, true)? {
        return Ok(());
    }
    match fs::remove_dir(path) {
        Ok(()) => Ok(()),
        Err(error) if error.kind() == ErrorKind::NotFound => Ok(()),
        Err(error) => Err(format!("删除下载目录失败（{}）：{error}", path.display())),
    }
}

fn validate_plain_tree(path: &Path) -> Result<(), String> {
    if !walk_plain_path(path, false)? {
        return Ok(());
    }
    let metadata = plain_metadata(path)?.ok_or_else(|| "待清理下载目录不存在".to_string())?;
    if !metadata.is_dir() {
        return Ok(());
    }
    let entries = fs::read_dir(path)
        .map_err(|error| format!("读取下载目录失败（{}）：{error}", path.display()))?;
    for entry in entries {
        let entry = entry.map_err(|error| format!("读取下载目录项失败（{}）：{error}", path.display()))?;
        let child = entry.path();
        if walk_plain_path(&child, false)? {
            validate_plain_tree(&child)?;
        }
    }
    Ok(())
}

fn cleanup_failed_transfer(
    root: &Path,
    command_id: &str,
    execution_id: &str,
    transfer_id: &str,
    temp_path: Option<&Path>,
) {
    if let Some(path) = temp_path {
        let _ = remove_owned_file(path);
    }
    let _ = remove_empty_owned_directory(&transfer_dir(root, command_id, execution_id, transfer_id));
    let _ = remove_empty_owned_directory(&execution_dir(root, command_id, execution_id));
    let _ = remove_empty_owned_directory(&command_dir(root, command_id));
}

fn unique_suffix() -> String {
    crate::secret::random_bytes(8)
        .iter()
        .fold(String::with_capacity(16), |mut text, byte| {
            text.push_str(&format!("{byte:02x}"));
            text
        })
}

fn normal_path(path: &Path) -> String {
    let text = path.to_string_lossy();
    match text.strip_prefix(r"\\?\") {
        Some(rest) if rest.starts_with("UNC\\") => format!(r"\\{}", &rest[4..]),
        Some(rest) => rest.to_string(),
        None => text.to_string(),
    }
}

struct RxState {
    next_seq: i64,
    sender: Option<SyncSender<(i64, Vec<u8>)>>,
}

struct Receiver {
    command_id: String,
    execution_id: String,
    transfer_id: String,
    name: String,
    hash: String,
    bytes: u64,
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
            self.log.trace("agent_mas_download_cancelled", &self.command_id, 0, 0, 0);
            self.log.diagnostic(&format!("取消下载结果接收：{}（{reason}）", self.name));
        }
        let mut state = self.state.lock().unwrap_or_else(|error| error.into_inner());
        state.sender.take();
    }

    fn is_cancelled(&self) -> bool {
        self.cancelled.load(Ordering::SeqCst)
    }
}

fn send_result(
    output: &SessionOutput,
    command_id: &str,
    execution_id: &str,
    transfer_id: &str,
    ok: bool,
    error: &str,
    path: &str,
) {
    let _ = output.send(Frame::MasDownloadResult {
        id: command_id.to_string(),
        execution_id: execution_id.to_string(),
        transfer_id: transfer_id.to_string(),
        ok,
        error: error.to_string(),
        path: path.to_string(),
    });
}

fn download_worker(
    downloads: Arc<MasDownloads>,
    receiver: Arc<Receiver>,
    mut file: File,
    owned_tx: Option<SyncSender<(i64, Vec<u8>)>>,
    rx: mpsc::Receiver<(i64, Vec<u8>)>,
    temp_path: PathBuf,
    final_path: PathBuf,
    transfer_dir: PathBuf,
) {
    drop(owned_tx);
    let mut hasher = crate::secret::Sha256::new();
    let mut total = 0u64;
    let mut failure: Option<String> = None;
    loop {
        let chunk = match rx.recv() {
            Ok(value) => value,
            Err(_) => {
                if !receiver.is_cancelled() && total < receiver.bytes {
                    failure = Some("下载结果数据提前结束".to_string());
                }
                break;
            }
        };
        if receiver.is_cancelled() {
            break;
        }
        let (seq, data) = chunk;
        if let Err(error) = file.write_all(&data) {
            failure = Some(format!("写入下载临时文件失败：{error}"));
            break;
        }
        hasher.update(&data);
        total = total.saturating_add(data.len() as u64);
        if total > receiver.bytes {
            failure = Some("下载结果超过声明大小".to_string());
            break;
        }
        if receiver.is_cancelled() {
            break;
        }
        if receiver.output.send(Frame::MasDownloadAck {
            id: receiver.command_id.clone(),
            execution_id: receiver.execution_id.clone(),
            transfer_id: receiver.transfer_id.clone(),
            seq,
        }).is_err() {
            failure = Some("回应下载确认失败：会话已断开".to_string());
            break;
        }
        if total == receiver.bytes {
            break;
        }
    }
    if failure.is_none() && !receiver.is_cancelled() && total == receiver.bytes {
        if let Err(error) = file.sync_all() {
            failure = Some(format!("刷新下载临时文件失败：{error}"));
        }
    }
    let _ = file.flush();
    drop(file);
    if failure.is_none() && !receiver.is_cancelled() && total != receiver.bytes {
        failure = Some("下载结果长度不足".to_string());
    }
    if failure.is_none() && !receiver.is_cancelled() {
        let actual = hasher.finalize_hex();
        if actual != receiver.hash {
            failure = Some("下载结果 SHA-256 与控制器声明不一致".to_string());
        }
    }
    let mut result_path = String::new();
    if failure.is_none() && !receiver.is_cancelled() {
        match walk_plain_path(&final_path, false) {
            Ok(true) => failure = Some("目标下载文件已存在".to_string()),
            Ok(false) => {}
            Err(error) => failure = Some(format!("目标下载路径不安全：{error}")),
        }
    }
    if failure.is_none() && !receiver.is_cancelled() {
        match walk_plain_path(&transfer_dir, true) {
            Ok(true) => {}
            Ok(false) => failure = Some("下载临时目录不存在".to_string()),
            Err(error) => failure = Some(format!("下载临时目录不安全：{error}")),
        }
    }
    if failure.is_none() && !receiver.is_cancelled() {
        if let Err(error) = fs::rename(&temp_path, &final_path) {
            failure = Some(format!("下载文件原子落盘失败：{error}"));
        } else if receiver.is_cancelled() {
            let _ = remove_owned_file(&final_path);
            failure = Some("下载传输已取消".to_string());
        } else {
            match walk_plain_path(&final_path, false) {
                Ok(true) => match File::open(&final_path).and_then(|opened| opened.metadata()) {
                    Ok(metadata) if metadata.len() == receiver.bytes => result_path = normal_path(&final_path),
                    Ok(_) => {
                        let _ = remove_owned_file(&final_path);
                        failure = Some("目标下载文件长度校验失败".to_string());
                    }
                    Err(error) => {
                        let _ = remove_owned_file(&final_path);
                        failure = Some(format!("目标下载文件不可读取：{error}"));
                    }
                },
                Ok(false) => failure = Some("目标下载文件不存在".to_string()),
                Err(error) => {
                    let _ = remove_owned_file(&final_path);
                    failure = Some(format!("目标下载路径不安全：{error}"));
                }
            }
        }
    } else if receiver.is_cancelled() && failure.is_none() {
        failure = Some("下载传输已取消".to_string());
    }
    let error_text = failure.unwrap_or_default();
    if error_text.is_empty() {
        receiver.log.trace("agent_mas_download_installed", &receiver.command_id, 0, total as i64, 0);
        send_result(
            &receiver.output,
            &receiver.command_id,
            &receiver.execution_id,
            &receiver.transfer_id,
            true,
            "",
            &result_path,
        );
    } else {
        receiver.log.trace("agent_mas_download_failed", &receiver.command_id, 0, 0, 0);
        receiver.log.diagnostic(&format!("下载结果接收失败：{}（{error_text}）", receiver.name));
        send_result(
            &receiver.output,
            &receiver.command_id,
            &receiver.execution_id,
            &receiver.transfer_id,
            false,
            &error_text,
            "",
        );
    }
    if let Err(error) = remove_owned_file(&temp_path) {
        receiver.log.diagnostic(&format!("清理下载临时文件失败：{error}"));
    }
    if let Err(error) = remove_empty_owned_directory(&transfer_dir) {
        receiver.log.diagnostic(&format!("清理下载传输目录失败：{error}"));
    }
    let execution_path = execution_dir(&receiver.root, &receiver.command_id, &receiver.execution_id);
    let command_path = command_dir(&receiver.root, &receiver.command_id);
    if let Err(error) = remove_empty_owned_directory(&execution_path) {
        receiver.log.diagnostic(&format!("清理下载执行目录失败：{error}"));
    }
    if let Err(error) = remove_empty_owned_directory(&command_path) {
        receiver.log.diagnostic(&format!("清理下载任务目录失败：{error}"));
    }
    receiver.active.store(false, Ordering::SeqCst);
    downloads.remove(&receiver.command_id, &receiver.execution_id, &receiver.transfer_id);
}

pub struct MasDownloads {
    receivers: Mutex<HashMap<(String, String, String), Arc<Receiver>>>,
    finished_commands: Mutex<HashSet<String>>,
    log: Arc<AgentLog>,
}

impl MasDownloads {
    pub fn new(log: Arc<AgentLog>) -> Arc<Self> {
        Arc::new(Self {
            receivers: Mutex::new(HashMap::new()),
            finished_commands: Mutex::new(HashSet::new()),
            log,
        })
    }

    fn remove(&self, command_id: &str, execution_id: &str, transfer_id: &str) {
        let mut map = self.receivers.lock().unwrap_or_else(|error| error.into_inner());
        map.remove(&(command_id.to_string(), execution_id.to_string(), transfer_id.to_string()));
        drop(map);
        self.cleanup_finished_command(command_id);
    }

    fn cleanup_finished_command(&self, command_id: &str) {
        let should_cleanup = {
            let finished = self.finished_commands.lock().unwrap_or_else(|error| error.into_inner());
            if !finished.contains(command_id) {
                return;
            }
            let map = self.receivers.lock().unwrap_or_else(|error| error.into_inner());
            !map.values().any(|receiver| {
                receiver.command_id == command_id && receiver.active.load(Ordering::SeqCst)
            })
        };
        if !should_cleanup {
            return;
        }
        match cleanup_command_root(command_id) {
            Ok(()) => {
                let mut finished = self.finished_commands.lock().unwrap_or_else(|error| error.into_inner());
                finished.remove(command_id);
            }
            Err(error) => {
                self.log.trace("agent_mas_download_cleanup_failed", command_id, 0, 0, 0);
                self.log.diagnostic(&format!("清理下载任务目录失败：{error}"));
            }
        }
    }

    #[allow(clippy::too_many_arguments)]
    pub fn begin(
        self: &Arc<Self>,
        command_id: &str,
        execution_id: &str,
        transfer_id: &str,
        account_sid: &str,
        name: &str,
        hash: &str,
        bytes: u64,
        output: &Arc<SessionOutput>,
    ) -> Result<(), String> {
        if !enabled() {
            return Err("目标代理未开启跨机 MAS 执行".to_string());
        }
        let current_sid = crate::mas_transport::current_account_sid();
        if !valid_sid(&current_sid) || !valid_sid(account_sid) || !current_sid.eq_ignore_ascii_case(account_sid) {
            return Err("目标代理账户与下载请求账户不一致".to_string());
        }
        if !valid_command_id(command_id)
            || !valid_execution_id(execution_id)
            || !valid_transfer_id(transfer_id)
        {
            return Err("下载传输的命令、执行或传输标识无效".to_string());
        }
        if !valid_download_name(name) {
            return Err("下载文件名不安全".to_string());
        }
        if !valid_hash(hash) || bytes == 0 || bytes > MAX_DOWNLOAD_BYTES {
            return Err("下载摘要或大小无效".to_string());
        }
        {
            let finished = self.finished_commands.lock().unwrap_or_else(|error| error.into_inner());
            if finished.contains(command_id) {
                return Err("下载所属任务已结束".to_string());
            }
        }

        let base = download_base()?;
        let raw_root = base.join("Yomori").join("MAS").join("downloads").join("remote");
        let root = ensure_directory_chain(&base, &raw_root)?;
        ensure_directory_chain(&base, &command_dir(&root, command_id))?;
        ensure_directory_chain(&base, &execution_dir(&root, command_id, execution_id))?;
        let transfer_path = ensure_directory_chain(
            &base,
            &transfer_dir(&root, command_id, execution_id, transfer_id),
        )?;
        let key = (command_id.to_string(), execution_id.to_string(), transfer_id.to_string());
        let final_path = transfer_path.join(name);
        match walk_plain_path(&final_path, false) {
            Ok(true) => {
                cleanup_failed_transfer(&root, command_id, execution_id, transfer_id, None);
                return Err("目标下载文件已存在".to_string());
            }
            Ok(false) => {}
            Err(error) => {
                cleanup_failed_transfer(&root, command_id, execution_id, transfer_id, None);
                return Err(format!("目标下载路径不安全：{error}"));
            }
        }
        let temp_path = transfer_path.join(format!(".{}.{}.tmp", transfer_id, unique_suffix()));
        let file = match OpenOptions::new()
            .write(true)
            .create_new(true)
            .share_mode(0)
            .open(&temp_path)
        {
            Ok(file) => file,
            Err(error) => {
                cleanup_failed_transfer(&root, command_id, execution_id, transfer_id, None);
                return Err(format!("创建下载临时文件失败：{error}"));
            }
        };
        match walk_plain_path(&transfer_path, true) {
            Ok(true) => {}
            Ok(false) => {
                drop(file);
                cleanup_failed_transfer(&root, command_id, execution_id, transfer_id, Some(&temp_path));
                return Err("下载临时目录在创建文件期间消失".to_string());
            }
            Err(error) => {
                drop(file);
                cleanup_failed_transfer(&root, command_id, execution_id, transfer_id, Some(&temp_path));
                return Err(format!("下载临时目录在创建文件期间不安全：{error}"));
            }
        }
        let (tx, rx) = mpsc::sync_channel::<(i64, Vec<u8>)>(DOWNLOAD_QUEUE);
        let receiver = Arc::new(Receiver {
            command_id: command_id.to_string(),
            execution_id: execution_id.to_string(),
            transfer_id: transfer_id.to_string(),
            name: name.to_string(),
            hash: hash.to_string(),
            bytes,
            root: root.clone(),
            log: Arc::clone(&self.log),
            output: Arc::clone(output),
            cancelled: AtomicBool::new(false),
            state: Mutex::new(RxState { next_seq: 0, sender: Some(tx.clone()) }),
            active: AtomicBool::new(true),
        });
        {
            let mut map = self.receivers.lock().unwrap_or_else(|error| error.into_inner());
            if map.contains_key(&key) {
                drop(file);
                cleanup_failed_transfer(&root, command_id, execution_id, transfer_id, Some(&temp_path));
                return Err("同一执行已存在进行中的下载传输".to_string());
            }
            if map.values().filter(|entry| entry.active.load(Ordering::SeqCst)).count() >= MAX_ACTIVE_DOWNLOADS {
                drop(file);
                cleanup_failed_transfer(&root, command_id, execution_id, transfer_id, Some(&temp_path));
                return Err("并发下载传输数量超过上限".to_string());
            }
            let active_bytes: u64 = map.values().map(|entry| entry.bytes).sum();
            if active_bytes.saturating_add(bytes) > MAX_TOTAL_BYTES {
                drop(file);
                cleanup_failed_transfer(&root, command_id, execution_id, transfer_id, Some(&temp_path));
                return Err("下载传输总大小超过上限".to_string());
            }
            map.insert(key.clone(), Arc::clone(&receiver));
        }
        let worker_downloads = Arc::clone(self);
        let worker_receiver = Arc::clone(&receiver);
        let worker_temp_path = temp_path.clone();
        let spawned = thread::Builder::new()
            .name("mas-download".into())
            .spawn(move || {
                download_worker(
                    worker_downloads,
                    worker_receiver,
                    file,
                    Some(tx),
                    rx,
                    worker_temp_path,
                    final_path,
                    transfer_path,
                );
            });
        if let Err(error) = spawned {
            self.remove(command_id, execution_id, transfer_id);
            cleanup_failed_transfer(&root, command_id, execution_id, transfer_id, Some(&temp_path));
            return Err(format!("启动下载接收线程失败：{error}"));
        }
        Ok(())
    }

    pub fn accept_data(
        &self,
        command_id: &str,
        execution_id: &str,
        transfer_id: &str,
        seq: i64,
        data: &str,
    ) -> Result<(), String> {
        let receiver = {
            let map = self.receivers.lock().unwrap_or_else(|error| error.into_inner());
            map.get(&(command_id.to_string(), execution_id.to_string(), transfer_id.to_string()))
                .cloned()
                .ok_or_else(|| "下载传输不存在或已结束".to_string())?
        };
        if receiver.command_id != command_id
            || receiver.execution_id != execution_id
            || receiver.transfer_id != transfer_id
        {
            return Err("下载传输标识不匹配".to_string());
        }
        if receiver.is_cancelled() {
            return Err("下载传输已取消".to_string());
        }
        let max_encoded = (DOWNLOAD_CHUNK_BYTES + 2) / 3 * 4 + 4;
        if data.is_empty() || data.len() > max_encoded {
            return Err("下载数据分片长度无效".to_string());
        }
        let decoded = crate::secret::base64_decode(data)
            .ok_or_else(|| "下载数据分片不是合法 base64".to_string())?;
        if decoded.is_empty() || decoded.len() > DOWNLOAD_CHUNK_BYTES {
            return Err("下载数据分片超过上限".to_string());
        }
        let mut state = receiver.state.lock().unwrap_or_else(|error| error.into_inner());
        if seq <= 0 || seq != state.next_seq.saturating_add(1) {
            return Err(format!("下载数据序号不连续：期望 {}，收到 {seq}", state.next_seq.saturating_add(1)));
        }
        let sender = state.sender.as_ref().ok_or_else(|| "下载入站队列已关闭".to_string())?;
        match sender.try_send((seq, decoded)) {
            Ok(()) => {
                state.next_seq = seq;
                Ok(())
            }
            Err(TrySendError::Full(_)) => Err("下载入站队列已满".to_string()),
            Err(TrySendError::Disconnected(_)) => Err("下载入站队列已关闭".to_string()),
        }
    }

    pub fn abort(&self, command_id: &str, execution_id: &str, transfer_id: &str, reason: &str) -> bool {
        let key = (command_id.to_string(), execution_id.to_string(), transfer_id.to_string());
        let receiver = {
            let mut map = self.receivers.lock().unwrap_or_else(|error| error.into_inner());
            map.remove(&key)
        };
        if let Some(receiver) = receiver {
            receiver.cancel(reason);
            true
        } else {
            false
        }
    }

    pub fn abort_execution(&self, command_id: &str, execution_id: &str, reason: &str) -> bool {
        let active: Vec<Arc<Receiver>> = {
            let mut map = self.receivers.lock().unwrap_or_else(|error| error.into_inner());
            let keys: Vec<(String, String, String)> = map.iter()
                .filter(|(_, receiver)| receiver.command_id == command_id && receiver.execution_id == execution_id)
                .map(|(key, _)| key.clone())
                .collect();
            keys.into_iter().filter_map(|key| map.remove(&key)).collect()
        };
        for receiver in &active {
            receiver.cancel(reason);
        }
        !active.is_empty()
    }

    pub fn abort_command(&self, command_id: &str, reason: &str) -> bool {
        let active: Vec<Arc<Receiver>> = {
            let mut map = self.receivers.lock().unwrap_or_else(|error| error.into_inner());
            let keys: Vec<(String, String, String)> = map.iter()
                .filter(|(_, receiver)| receiver.command_id == command_id)
                .map(|(key, _)| key.clone())
                .collect();
            keys.into_iter().filter_map(|key| map.remove(&key)).collect()
        };
        for receiver in &active {
            receiver.cancel(reason);
        }
        !active.is_empty()
    }

    pub fn abort_except_command(&self, command_id: &str, reason: &str) -> bool {
        let active: Vec<Arc<Receiver>> = {
            let mut map = self.receivers.lock().unwrap_or_else(|error| error.into_inner());
            let keys: Vec<(String, String, String)> = map.iter()
                .filter(|(_, receiver)| receiver.command_id != command_id)
                .map(|(key, _)| key.clone())
                .collect();
            keys.into_iter().filter_map(|key| map.remove(&key)).collect()
        };
        for receiver in &active {
            receiver.cancel(reason);
        }
        !active.is_empty()
    }

    pub fn abort_all(&self, reason: &str) -> bool {
        let active: Vec<Arc<Receiver>> = {
            let mut map = self.receivers.lock().unwrap_or_else(|error| error.into_inner());
            map.drain().map(|(_, receiver)| receiver).collect()
        };
        for receiver in &active {
            receiver.cancel(reason);
        }
        !active.is_empty()
    }

    pub fn finish_command(&self, command_id: &str) {
        self.abort_command(command_id, "task-finished");
        if valid_command_id(command_id) {
            let mut finished = self.finished_commands.lock().unwrap_or_else(|error| error.into_inner());
            finished.insert(command_id.to_string());
        }
        self.cleanup_finished_command(command_id);
    }
}

fn cleanup_command_under_root(root: &Path, command_id: &str) -> Result<(), String> {
    if !valid_command_id(command_id) {
        return Err("下载清理命令标识无效".to_string());
    }
    if !walk_plain_path(root, true).map_err(|error| format!("下载根目录不安全：{error}"))? {
        return Ok(());
    }
    let expected_name = format!("cmd-{}", short_digest(command_id));
    let directory = root.join(&expected_name);
    if directory.parent() != Some(root) ||
        directory.file_name().and_then(|value| value.to_str()) != Some(expected_name.as_str())
    {
        return Err("下载清理目录不属于当前任务".to_string());
    }
    if !walk_plain_path(&directory, true)? {
        return Ok(());
    }
    validate_plain_tree(&directory)?;
    remove_plain_tree(&directory)
}

fn cleanup_command_root(command_id: &str) -> Result<(), String> {
    if !valid_command_id(command_id) {
        return Err("下载清理命令标识无效".to_string());
    }
    let base = download_base()?;
    let root = base.join("Yomori").join("MAS").join("downloads").join("remote");
    cleanup_command_under_root(&root, command_id)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn identifiers_and_names_strict() {
        assert!(valid_command_id("cmd-mas-1"));
        assert!(!valid_command_id("cmd/1"));
        assert!(!valid_command_id(&"a".repeat(129)));
        assert!(valid_execution_id("0123456789abcdef0123456789abcdef"));
        assert!(!valid_execution_id("0123456789ABCDEF0123456789abcdef"));
        assert!(valid_transfer_id("abcdef0123456789abcdef0123456789"));
        assert!(!valid_transfer_id("abcdef"));
        assert!(valid_hash(&"a".repeat(64)));
        assert!(!valid_hash(&"A".repeat(64)));
        assert!(valid_sid("S-1-5-21-1"));
        assert!(!valid_sid("S-2-5-21-1"));
        assert!(valid_download_name("package"));
        assert!(valid_download_name("mod-1.2.3.zip"));
        for bad in ["", "../evil", "a/b", "a\\b", ".hidden", "CON", "nul.txt", "COM1", "lpt9.log", "bad name", "a.", "a\x01b"] {
            assert!(!valid_download_name(bad), "accepted unsafe name: {bad:?}");
        }
    }

    #[test]
    fn fixed_directories_stay_under_root() {
        let root = Path::new(r"C:\Users\tester\AppData\Local\Yomori\MAS\downloads\remote");
        let command = "cmd-mas-1";
        let execution = "0123456789abcdef0123456789abcdef";
        let transfer = "abcdef0123456789abcdef0123456789";
        let directory = transfer_dir(root, command, execution, transfer);
        assert!(directory.starts_with(root));
        assert_eq!(directory.file_name().and_then(|value| value.to_str()), Some(transfer));
        assert!(directory.parent().is_some_and(|parent| parent.starts_with(root)));
        assert_eq!(normal_path(Path::new(r"\\?\C:\a\b")), r"C:\a\b");
    }

    #[test]
    fn download_root_stays_within_real_user_profile() {
        assert!(is_within_profile(
            Path::new(r"C:\Users\tester\AppData\Local"),
            Path::new(r"C:\Users\tester")
        ));
        assert!(is_within_profile(
            Path::new(r"C:\Users\tester"),
            Path::new(r"C:\Users\tester\")
        ));
        assert!(is_within_profile(
            Path::new(r"\\?\c:\users\tester\appdata\local"),
            Path::new(r"C:\Users\tester")
        ));
        assert!(!is_within_profile(
            Path::new(r"C:\Users\tester2\AppData\Local"),
            Path::new(r"C:\Users\tester")
        ));
        assert!(!is_within_profile(
            Path::new(r"C:\Users\other\AppData\Local"),
            Path::new(r"C:\Users\tester")
        ));
        assert!(!is_within_profile(
            Path::new(r"C:\Users\tester\..\other"),
            Path::new(r"C:\Users\tester")
        ));
        assert!(!is_within_profile(Path::new(r"relative\dir"), Path::new(r"C:\Users\tester")));
    }

    #[test]
    fn directory_checks_never_follow_reparse_points_and_cleanup_is_scoped() {
        let base = std::env::temp_dir().join(format!(
            "yomori-mas-download-{}-{}",
            std::process::id(),
            unique_suffix()
        ));
        fs::create_dir_all(&base).unwrap();
        let root = base.join("remote");
        ensure_directory_chain(&base, &root).unwrap();
        ensure_directory_chain(&base, &root.join("nested").join("dir")).unwrap();
        assert!(ensure_directory_chain(&base, &base.join("..").join("escape")).is_err());
        let plain_file = base.join("not-a-directory");
        fs::write(&plain_file, b"file").unwrap();
        assert!(ensure_directory_chain(&base, &plain_file.join("child")).is_err());

        let command = "cmd-mas-1";
        let own = command_dir(&root, command);
        ensure_directory_chain(&base, &own).unwrap();
        fs::write(own.join("owned.bin"), b"owned").unwrap();
        fs::create_dir(own.join("nested")).unwrap();
        fs::write(own.join("nested").join("part.bin"), b"part").unwrap();
        let sibling = root.join("cmd-sibling");
        fs::create_dir(&sibling).unwrap();
        fs::write(sibling.join("keep.bin"), b"keep").unwrap();

        cleanup_command_under_root(&root, command).unwrap();
        assert!(!own.exists(), "own command directory must be removed");
        assert!(sibling.join("keep.bin").is_file(), "unrelated task directory must remain");
        assert!(cleanup_command_under_root(&root, "../escape").is_err());

        let link_real = base.join("link-real");
        fs::create_dir(&link_real).unwrap();
        fs::write(link_real.join("outside.bin"), b"outside").unwrap();
        let link_root = base.join("link-root");
        match std::os::windows::fs::symlink_dir(&link_real, &link_root) {
            Ok(()) => {
                ensure_directory_chain(&base, &link_root.join("remote")).unwrap_err();
                cleanup_command_under_root(&link_root, command).unwrap_err();
                assert!(link_real.join("outside.bin").is_file());
                fs::remove_dir(&link_root).unwrap();
            }
            Err(error)
                if error.kind() == ErrorKind::PermissionDenied
                    || error.raw_os_error() == Some(1314) => {}
            Err(error) => panic!("cannot create reparse test link: {error}"),
        }

        let command_link = root.join(format!("cmd-{}", short_digest("cmd-link")));
        match std::os::windows::fs::symlink_dir(&link_real, &command_link) {
            Ok(()) => {
                assert!(cleanup_command_under_root(&root, "cmd-link").is_err());
                assert!(link_real.join("outside.bin").is_file());
                fs::remove_dir(&command_link).unwrap();
            }
            Err(error)
                if error.kind() == ErrorKind::PermissionDenied
                    || error.raw_os_error() == Some(1314) => {}
            Err(error) => panic!("cannot create command reparse test link: {error}"),
        }

        fs::remove_dir_all(&base).unwrap();
    }
}
