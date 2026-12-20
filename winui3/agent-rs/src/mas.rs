//! AUTO-MAS execution_session v1. The caller owns session identity and timeouts.
//!
//! The agent never imports the third-party adapter in-process. For a MAS task it validates
//! the host-selected runtime and plugin manifest, then launches the isolated Python Worker
//! with private stdio and a separate stderr log.
use crate::log::AgentLog;
use crate::mas_transport::MasTransport;
use crate::proc::{ProcessOwner, StartError};
use crate::session::SessionOutput;
use crate::task::TaskSpec;
use serde_json::{json, Value};
use std::fs::{self, OpenOptions};
use std::io::{self, Read, Write};
use std::path::{Path, PathBuf};
use std::process::{Child, ChildStdin, ChildStdout, Command, Stdio};
use std::sync::Arc;

const LIMIT: usize = 32 * 1024 * 1024;
pub const MAS_EXECUTOR_CAPABILITY: i32 = 4;

fn invalid(message: &str) -> io::Error {
    io::Error::new(io::ErrorKind::InvalidData, message)
}

pub fn read_frame(mut input: impl Read) -> io::Result<Value> {
    let mut header = [0; 4];
    input.read_exact(&mut header)?;
    let len = u32::from_be_bytes(header) as usize;
    if !(1..=LIMIT).contains(&len) {
        return Err(invalid("MAS 帧长度无效"));
    }
    let mut body = vec![0; len];
    input.read_exact(&mut body)?;
    let frame: Value = serde_json::from_slice(&body)?;
    if !frame["type"].is_string() {
        return Err(invalid("MAS 消息缺少类型"));
    }
    Ok(frame)
}

pub fn write_frame(mut out: impl Write, frame: &Value) -> io::Result<()> {
    let body = serde_json::to_vec(frame)?;
    if body.len() > LIMIT || !frame["type"].is_string() {
        return Err(invalid("MAS 消息无效"));
    }
    out.write_all(&(body.len() as u32).to_be_bytes())?;
    out.write_all(&body)?;
    out.flush()
}

/// What `MasRunHost.Bind` embeds in the bound task arguments. The worker launch is accepted
/// only when every field matches an installed, marked component tree.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Launch {
    pub pipe: String,
    pub package: String,
    pub module: String,
    pub runtime_hash: String,
    pub plugin_hash: String,
}

/// 控制器跨机执行描述符：目标代理自行解析组件根、创建私有管道并拉起 Worker。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct RemoteLaunch {
    pub package: String,
    pub module: String,
    pub runtime_hash: String,
    pub plugin_hash: String,
    pub execution_id: String,
}

pub struct ResolvedRemote {
    pub file: String,
    pub working_directory: String,
}

fn split_arguments(arguments: &str) -> Vec<String> {
    let mut result = Vec::new();
    let mut current = String::new();
    let mut quoted = false;
    for ch in arguments.chars() {
        match ch {
            '"' => quoted = !quoted,
            c if c.is_whitespace() && !quoted => {
                if !current.is_empty() {
                    result.push(std::mem::take(&mut current));
                }
            }
            c => current.push(c),
        }
    }
    if !current.is_empty() {
        result.push(current);
    }
    result
}

fn valid_pipe(value: &str) -> bool {
    value.len() == "YomoriMas_".len() + 32
        && value.starts_with("YomoriMas_")
        && value.as_bytes()["YomoriMas_".len()..]
            .iter()
            .all(|byte| byte.is_ascii_digit() || (b'a'..=b'f').contains(byte))
}

fn valid_package(value: &str) -> bool {
    let Some(rest) = value.strip_prefix("auto-mas-") else {
        return false;
    };
    !rest.is_empty()
        && value.len() <= 91
        && rest.as_bytes()[0].is_ascii_lowercase()
        && rest
            .bytes()
            .all(|byte| byte.is_ascii_lowercase() || byte.is_ascii_digit() || byte == b'-')
}

fn valid_module(value: &str) -> bool {
    let bytes = value.as_bytes();
    !bytes.is_empty()
        && bytes.len() <= 64
        && (bytes[0].is_ascii_lowercase() || bytes[0] == b'_')
        && bytes
            .iter()
            .all(|byte| byte.is_ascii_lowercase() || byte.is_ascii_digit() || *byte == b'_')
}

fn valid_digest(value: &str) -> bool {
    value.len() == 64
        && value
            .bytes()
            .all(|byte| byte.is_ascii_digit() || (b'a'..=b'f').contains(&byte))
}

fn valid_execution_id(value: &str) -> bool {
    value.len() == 32
        && value
            .bytes()
            .all(|byte| byte.is_ascii_digit() || (b'a'..=b'f').contains(&byte))
}

pub fn is_remote_arguments(arguments: &str) -> bool {
    split_arguments(arguments).first().is_some_and(|token| token == "--mas-remote")
}

pub fn parse_remote_arguments(arguments: &str) -> Result<RemoteLaunch, String> {
    let tokens = split_arguments(arguments);
    if tokens.len() != 11
        || tokens[0] != "--mas-remote"
        || tokens[1] != "--mas-package"
        || tokens[3] != "--mas-module"
        || tokens[5] != "--mas-runtime"
        || tokens[7] != "--mas-hash"
        || tokens[9] != "--mas-execution"
    {
        return Err("MAS 远端启动参数不受支持".to_string());
    }
    let launch = RemoteLaunch {
        package: tokens[2].clone(),
        module: tokens[4].clone(),
        runtime_hash: tokens[6].clone(),
        plugin_hash: tokens[8].clone(),
        execution_id: tokens[10].clone(),
    };
    if !valid_package(&launch.package)
        || !valid_module(&launch.module)
        || !valid_digest(&launch.runtime_hash)
        || !valid_digest(&launch.plugin_hash)
        || !valid_execution_id(&launch.execution_id)
    {
        return Err("MAS 远端组件信息无效".to_string());
    }
    Ok(launch)
}

pub fn parse_launch(arguments: &str) -> Result<Launch, String> {
    let tokens = split_arguments(arguments);
    if tokens.len() != 15
        || tokens[0] != "-I"
        || tokens[1] != "-B"
        || tokens[2] != "-X"
        || tokens[3] != "utf8"
        || tokens[4] != "-m"
        || tokens[5] != "yomori_worker"
    {
        return Err("MAS 启动参数不受支持".to_string());
    }
    if !valid_pipe(&tokens[6]) {
        return Err("MAS 管道标识无效".to_string());
    }
    let (mut package, mut module, mut runtime_hash, mut plugin_hash) = (None, None, None, None);
    let mut index = 7;
    while index < tokens.len() {
        let Some(value) = tokens.get(index + 1) else {
            return Err("MAS 组件信息不完整".to_string());
        };
        match tokens[index].as_str() {
            "--mas-package" if package.is_none() => package = Some(value.clone()),
            "--mas-module" if module.is_none() => module = Some(value.clone()),
            "--mas-runtime" if runtime_hash.is_none() => runtime_hash = Some(value.clone()),
            "--mas-hash" if plugin_hash.is_none() => plugin_hash = Some(value.clone()),
            _ => return Err("MAS 组件信息存在重复或未知项".to_string()),
        }
        index += 2;
    }
    let launch = Launch {
        pipe: tokens[6].clone(),
        package: package.ok_or_else(|| "缺少 MAS 插件包名".to_string())?,
        module: module.ok_or_else(|| "缺少 MAS 插件模块".to_string())?,
        runtime_hash: runtime_hash.ok_or_else(|| "缺少 MAS 运行时校验值".to_string())?,
        plugin_hash: plugin_hash.ok_or_else(|| "缺少 MAS 插件校验值".to_string())?,
    };
    if !valid_package(&launch.package) || !valid_module(&launch.module)
        || !valid_digest(&launch.runtime_hash) || !valid_digest(&launch.plugin_hash)
    {
        return Err("MAS 组件信息无效".to_string());
    }
    Ok(launch)
}

fn canonical(path: &Path) -> Result<PathBuf, String> {
    path.canonicalize().map_err(|_| "MAS 组件文件缺失".to_string())
}

fn check_marker(directory: &Path, digest: &str) -> Result<(), String> {
    let marker = fs::read_to_string(directory.join(".ready")).map_err(|_| "MAS 组件安装标记缺失".to_string())?;
    if marker.trim() != digest {
        return Err("MAS 组件安装标记不匹配".to_string());
    }
    Ok(())
}

fn resolve_component_at(
    root: &Path,
    task: &TaskSpec,
    package_name: &str,
    module: &str,
    runtime_hash: &str,
    plugin_hash: &str,
) -> Result<(PathBuf, PathBuf), String> {
    if task.mas_plugin.as_deref().map(str::trim) != Some(package_name) {
        return Err("MAS 插件包名与任务不符".to_string());
    }
    let root = canonical(root)?;
    let runtime = canonical(&root.join("mas-runtime").join(runtime_hash))?;
    if !runtime.starts_with(&root) {
        return Err("MAS 运行时路径无效".to_string());
    }
    check_marker(&runtime, runtime_hash)?;
    let python = canonical(&runtime.join("python.exe"))?;
    if !runtime.join("python312._pth").is_file() {
        return Err("MAS 运行时隔离配置缺失".to_string());
    }
    let package = canonical(&root.join(package_name).join(plugin_hash))?;
    if !package.starts_with(&root) {
        return Err("MAS 插件路径无效".to_string());
    }
    check_marker(&package, plugin_hash)?;
    let plugin = canonical(&package.join("src"))?;
    if !plugin.starts_with(&package) {
        return Err("MAS 插件源码路径无效".to_string());
    }
    if !plugin.join(module).join("__init__.py").is_file() {
        return Err("MAS 插件入口文件缺失".to_string());
    }
    Ok((runtime, python))
}

fn validate_launch_at(root: &Path, task: &TaskSpec, file: &str, launch: &Launch, working_directory: &str) -> Result<PathBuf, String> {
    let (runtime, expected_python) = resolve_component_at(
        root,
        task,
        &launch.package,
        &launch.module,
        &launch.runtime_hash,
        &launch.plugin_hash,
    )?;
    let actual_python = canonical(Path::new(file))?;
    if expected_python != actual_python {
        return Err("MAS 解释器与运行时清单不符".to_string());
    }
    let working = canonical(Path::new(working_directory))?;
    if working != runtime {
        return Err("MAS 工作目录与运行时清单不符".to_string());
    }
    Ok(runtime)
}

fn normal_path(path: &Path) -> String {
    let text = path.to_string_lossy();
    if let Some(rest) = text.strip_prefix(r"\\?\") {
        if let Some(unc) = rest.strip_prefix("UNC\\") {
            format!(r"\\{unc}")
        } else {
            rest.to_string()
        }
    } else {
        text.to_string()
    }
}

pub fn resolve_remote_launch(task: &TaskSpec, remote: &RemoteLaunch) -> Result<ResolvedRemote, String> {
    crate::mas_assets::verify_remote_launch(
        &remote.package,
        &remote.module,
        &remote.runtime_hash,
        &remote.plugin_hash,
    )?;
    let (runtime, python) = resolve_component_at(
        &component_root(),
        task,
        &remote.package,
        &remote.module,
        &remote.runtime_hash,
        &remote.plugin_hash,
    )?;
    Ok(ResolvedRemote { file: normal_path(&python), working_directory: normal_path(&runtime) })
}

fn component_root() -> PathBuf {
    std::env::var_os("ProgramFiles")
        .map(PathBuf::from)
        .unwrap_or_else(|| PathBuf::from(r"C:\Program Files"))
        .join("Yomori.Components")
        .join("MAS")
}

/// Start the task's private Worker under the target account's existing token. Any failure is
/// reported before a process is created; there is no generic elevation or interpreter fallback.
#[allow(clippy::too_many_arguments)]
pub fn start_worker(
    task: &TaskSpec,
    file: &str,
    arguments: &str,
    working_directory: &str,
    log: &AgentLog,
    command_id: &str,
    task_index: i32,
    report: &mut impl FnMut(&'static str, i32),
    output: &Arc<SessionOutput>,
    transport: &Arc<MasTransport>,
    assets: &Arc<crate::mas_assets::MasAssets>,
) -> Result<ProcessOwner, StartError> {
    let remote = if task.mas_plugin.is_some() && is_remote_arguments(arguments) {
        Some(parse_remote_arguments(arguments).map_err(StartError::Failed)?)
    } else {
        None
    };
    let local = if remote.is_none() {
        let launch = parse_launch(arguments).map_err(StartError::Failed)?;
        validate_launch_at(&component_root(), task, file, &launch, working_directory).map_err(|message| {
            report("mas_worker_manifest_rejected", 0);
            StartError::Failed(format!("MAS 执行前校验失败：{message}"))
        })?;
        Some(launch)
    } else {
        None
    };
    let resolved_remote = if let Some(remote) = &remote {
        if !crate::mas_assets::enabled() {
            report("mas_worker_manifest_rejected", 0);
            return Err(StartError::Failed("目标代理未开启跨机 MAS 执行".to_string()));
        }
        let resolved = {
            let deadline = std::time::Instant::now() + std::time::Duration::from_secs(180);
            loop {
                match resolve_remote_launch(task, remote) {
                    Ok(value) => break Ok(value),
                    Err(error) => {
                        if !assets.has_pending(command_id, &remote.execution_id)
                            || std::time::Instant::now() >= deadline
                        {
                            break Err(error);
                        }
                        std::thread::sleep(std::time::Duration::from_millis(50));
                    }
                }
            }
        };
        let resolved = resolved.map_err(|message| {
            report("mas_worker_manifest_rejected", 0);
            StartError::Failed(format!("MAS 执行前校验失败：{message}"))
        })?;
        let expected_python = canonical(Path::new(&resolved.file)).ok();
        let expected_work = canonical(Path::new(&resolved.working_directory)).ok();
        let passed_python = canonical(Path::new(file)).ok();
        let passed_work = canonical(Path::new(working_directory)).ok();
        if expected_python.is_none()
            || expected_python != passed_python
            || expected_work.is_none()
            || expected_work != passed_work
        {
            report("mas_worker_manifest_rejected", 0);
            return Err(StartError::Failed("MAS 执行前校验失败：MAS 解释器或工作目录与清单不符".to_string()));
        }
        Some(resolved)
    } else {
        None
    };
    let (package, module, runtime_hash, plugin_hash) = match (&remote, &local) {
        (Some(remote), _) => (
            remote.package.as_str(),
            remote.module.as_str(),
            remote.runtime_hash.as_str(),
            remote.plugin_hash.as_str(),
        ),
        (_, Some(local)) => (
            local.package.as_str(),
            local.module.as_str(),
            local.runtime_hash.as_str(),
            local.plugin_hash.as_str(),
        ),
        _ => return Err(StartError::Failed("MAS 启动参数无效".to_string())),
    };
    let inherit_admin = crate::mas_assets::verify_worker_files(package, module, runtime_hash, plugin_hash)
        .map_err(|message| {
            report("mas_worker_manifest_rejected", 0);
            StartError::Failed(format!("MAS 执行前校验失败：{message}"))
        })?;
    let privilege = if inherit_admin {
        crate::mas_worker::ExecutionPrivilege::InheritAdmin
    } else {
        crate::mas_worker::ExecutionPrivilege::Ordinary
    };
    let safe_id: String = command_id
        .chars()
        .filter(|ch| ch.is_ascii_alphanumeric() || *ch == '-')
        .take(24)
        .collect();
    let label = if safe_id.is_empty() { "task" } else { safe_id.as_str() };
    let log_path = log.dir().join(format!("mas-worker-{label}-{task_index}.stderr.log"));
    if let Err(error) = fs::create_dir_all(log.dir()) {
        report("mas_worker_log_dir_failed", error.raw_os_error().unwrap_or(-1));
        return Err(StartError::Failed("无法创建 MAS Worker 日志目录".to_string()));
    }
    let stderr = OpenOptions::new().create(true).append(true).open(&log_path).map_err(|error| {
        report("mas_worker_log_open_failed", error.raw_os_error().unwrap_or(-1));
        StartError::Failed("无法创建 MAS Worker 错误日志".to_string())
    })?;

    if let (Some(remote), Some(resolved)) = (&remote, &resolved_remote) {
        let pipe = crate::mas_transport::create_named_pipe(&remote.execution_id).map_err(|message| {
            report("mas_remote_pipe_failed", 0);
            StartError::Failed(message)
        })?;
        let mut worker_args = vec![
            "-I".to_string(),
            "-B".to_string(),
            "-X".to_string(),
            "utf8".to_string(),
            "-m".to_string(),
            "yomori_worker".to_string(),
            pipe.name.clone(),
            "--mas-package".to_string(),
            remote.package.clone(),
            "--mas-module".to_string(),
            remote.module.clone(),
            "--mas-runtime".to_string(),
            remote.runtime_hash.clone(),
            "--mas-hash".to_string(),
            remote.plugin_hash.clone(),
        ];
        if privilege == crate::mas_worker::ExecutionPrivilege::InheritAdmin {
            worker_args.push("--inherit-admin".to_string());
        }
        let started = match crate::mas_worker::start_worker_process(
            &resolved.file,
            &worker_args,
            &resolved.working_directory,
            &stderr,
            privilege,
            report,
        ) {
            Ok(started) => started,
            Err(error) => {
                crate::mas_transport::close_pipe(pipe.handle);
                return Err(error);
            }
        };
        let pid = started.owner.pid();
        if let Err(error) = transport.start_execution(
            command_id,
            &remote.execution_id,
            pipe,
            pid,
            &resolved.file,
            &remote.package,
            &remote.module,
            &remote.plugin_hash,
            privilege,
            Arc::clone(output),
        ) {
            let _ = started.owner.terminate_tree();
            report("mas_remote_pipe_failed", 0);
            return Err(StartError::Failed(error));
        }
        log_worker_started(log, package, privilege, &started.identity);
        report("mas_worker_spawn", 0);
        return Ok(started.owner);
    }

    let mut worker_args = split_arguments(arguments);
    if privilege == crate::mas_worker::ExecutionPrivilege::InheritAdmin {
        worker_args.push("--inherit-admin".to_string());
    }
    let started = crate::mas_worker::start_worker_process(
        file,
        &worker_args,
        working_directory,
        &stderr,
        privilege,
        report,
    )?;
    log_worker_started(log, package, privilege, &started.identity);
    report("mas_worker_spawn", 0);
    Ok(started.owner)
}

fn log_worker_started(
    log: &AgentLog,
    package: &str,
    privilege: crate::mas_worker::ExecutionPrivilege,
    identity: &crate::mas_worker::StartedIdentity,
) {
    log.line(&format!(
        "MAS Worker 已启动：插件={package}，权限档={}，令牌={}，SID={}，PID={}，会话={}，策略版本={}。",
        privilege.as_str(),
        if identity.elevated { "elevated" } else { "ordinary" },
        identity.sid,
        identity.pid,
        identity.session,
        crate::mas_worker::POLICY_VERSION,
    ));
}

pub struct Worker {
    child: Child,
    input: Option<ChildStdin>,
    output: ChildStdout,
}

impl Worker {
    pub fn start(command: &mut Command) -> io::Result<Self> {
        let mut child = command
            .args(["-m", "app.execution_session.worker_entry", "--execution-worker"])
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .spawn()?;
        Ok(Self {
            input: child.stdin.take(),
            output: child.stdout.take().unwrap(),
            child,
        })
    }

    pub fn handshake(&mut self, token: &str) -> io::Result<()> {
        if token.is_empty() {
            return Err(invalid("缺少握手令牌"));
        }
        self.send(&json!({"type":"hello","version":1,"token":token}))?;
        let reply = self.receive()?;
        if reply != json!({"type":"ready","version":1,"token":token,"pid":self.child.id()}) {
            return Err(invalid("MAS 进程身份或协议不匹配"));
        }
        Ok(())
    }

    pub fn send(&mut self, frame: &Value) -> io::Result<()> {
        write_frame(self.input.as_mut().ok_or_else(|| invalid("执行器已关闭"))?, frame)
    }

    pub fn receive(&mut self) -> io::Result<Value> {
        let frame = read_frame(&mut self.output)?;
        if frame["type"] == "terminal" {
            self.input.take();
        }
        Ok(frame)
    }
}

impl Drop for Worker {
    fn drop(&mut self) {
        self.input.take();
        if !matches!(self.child.try_wait(), Ok(Some(_))) {
            let _ = self.child.kill();
            let _ = self.child.wait();
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::collections::HashSet;
    use std::sync::atomic::{AtomicBool, Ordering};
    use std::time::{Duration, Instant};

    #[test]
    fn wire() {
        let frame = json!({"type":"run","name":"通道一"});
        let mut bytes = vec![];
        write_frame(&mut bytes, &frame).unwrap();
        assert_eq!(bytes[..4], ((bytes.len() - 4) as u32).to_be_bytes());
        assert_eq!(read_frame(&bytes[..]).unwrap(), frame);
        for end in 0..bytes.len() {
            assert!(read_frame(&bytes[..end]).is_err());
        }
        for n in [0u32, LIMIT as u32 + 1, u32::MAX] {
            assert!(read_frame(&n.to_be_bytes()[..]).is_err());
        }
        assert!(read_frame(&b"\x00\x00\x00\x02{}"[..]).is_err());
    }

    #[test]
    fn launch_metadata_is_strict() {
        let hash = "a".repeat(64);
        let args = format!(
            "-I -B -X utf8 -m yomori_worker YomoriMas_{} --mas-package auto-mas-bettergi-adapter --mas-module bettergi_adapter --mas-runtime {} --mas-hash {}",
            "0123456789abcdef0123456789abcdef", hash, hash
        );
        let launch = parse_launch(&args).unwrap();
        assert_eq!(launch.package, "auto-mas-bettergi-adapter");
        assert_eq!(launch.module, "bettergi_adapter");
        assert_eq!(launch.runtime_hash, hash);
        assert!(parse_launch(&args.replace("--mas-hash", "--mas-other")).is_err());
        assert!(parse_launch(&args.replace("yomori_worker", "yomori_other")).is_err());
        assert!(parse_launch(&args.replace("YomoriMas_0", "YomoriMas_X")).is_err());
        assert!(parse_launch(&format!("{args} --mas-package auto-mas-other")).is_err());
        assert!(parse_launch(&format!("{args} extra")).is_err());
        assert!(parse_launch(&format!("{args} --inherit-admin")).is_err());
        let thirteen = "-I -B -X utf8 -m yomori_worker YomoriMas_0123456789abcdef0123456789abcdef --mas-package auto-mas-bettergi-adapter --mas-module bettergi_adapter";
        assert!(parse_launch(thirteen).is_err(), "all four component values are required");
    }

    #[test]
    fn remote_launch_metadata_is_strict() {
        let hash = "a".repeat(64);
        let execution = "0123456789abcdef0123456789abcdef";
        let args = format!(
            "--mas-remote --mas-package auto-mas-bettergi-adapter --mas-module bettergi_adapter --mas-runtime {hash} --mas-hash {hash} --mas-execution {execution}"
        );
        assert!(is_remote_arguments(&args));
        assert!(!is_remote_arguments("-I -B -X utf8 -m yomori_worker"));
        let remote = parse_remote_arguments(&args).unwrap();
        assert_eq!(remote.package, "auto-mas-bettergi-adapter");
        assert_eq!(remote.module, "bettergi_adapter");
        assert_eq!(remote.runtime_hash, hash);
        assert_eq!(remote.plugin_hash, hash);
        assert_eq!(remote.execution_id, execution);
        assert!(parse_remote_arguments(&args.replace("--mas-execution", "--mas-other")).is_err());
        assert!(parse_remote_arguments(&format!("{args} extra")).is_err());
        assert!(parse_remote_arguments(&args.replace(execution, "0123")).is_err());
        assert!(parse_remote_arguments(&args.replace(execution, "0123456789ABCDEF0123456789abcdef")).is_err());
        assert!(parse_remote_arguments(&args.replace(&hash, &"A".repeat(64))).is_err());
        assert!(parse_remote_arguments(&args.replace("auto-mas-bettergi-adapter", "bettergi-adapter")).is_err());
        assert!(parse_remote_arguments(&args.replace("bettergi_adapter", "bettergi-adapter")).is_err());
        assert!(parse_remote_arguments("--mas-remote").is_err());
        assert!(parse_remote_arguments("--mas-remote --mas-remote").is_err());
        assert!(parse_remote_arguments(&format!("{args} --inherit-admin")).is_err());
    }

    #[test]
    fn manifest_validation_rejects_mismatch_and_missing_marker() {
        let nanos = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH)
            .map(|value| value.as_nanos()).unwrap_or(0);
        let root = std::env::temp_dir().join(format!("yomori-mas-test-{}-{nanos}", std::process::id()));
        let hash = "b".repeat(64);
        let runtime = root.join("mas-runtime").join(&hash);
        let package = root.join("auto-mas-probe-adapter").join(&hash);
        fs::create_dir_all(&runtime).unwrap();
        fs::create_dir_all(package.join("src").join("probe_adapter")).unwrap();
        fs::write(runtime.join("python.exe"), b"test").unwrap();
        fs::write(runtime.join("python312._pth"), b"Lib\n").unwrap();
        fs::write(runtime.join(".ready"), &hash).unwrap();
        fs::write(package.join("src").join("probe_adapter").join("__init__.py"), b"").unwrap();
        fs::write(package.join(".ready"), &hash).unwrap();
        let launch = Launch {
            pipe: format!("YomoriMas_{}", "0123456789abcdef0123456789abcdef"),
            package: "auto-mas-probe-adapter".to_string(),
            module: "probe_adapter".to_string(),
            runtime_hash: hash.clone(),
            plugin_hash: hash.clone(),
        };
        let task: TaskSpec = serde_json::from_value(json!({"mas_plugin":"auto-mas-probe-adapter"})).unwrap();
        let python = runtime.join("python.exe");
        assert!(validate_launch_at(&root, &task, python.to_str().unwrap(), &launch, runtime.to_str().unwrap()).is_ok());
        let wrong = TaskSpec { mas_plugin: Some("auto-mas-other".into()), ..task.clone() };
        assert!(validate_launch_at(&root, &wrong, python.to_str().unwrap(), &launch, runtime.to_str().unwrap()).is_err());
        fs::write(package.join(".ready"), "wrong").unwrap();
        assert!(validate_launch_at(&root, &task, python.to_str().unwrap(), &launch, runtime.to_str().unwrap()).is_err());
        let _ = fs::remove_dir_all(root);
    }

    #[test]
    #[ignore = "requires pinned MAS and BetterGI sources"]
    fn bettergi_worker() {
        let mut cmd = Command::new(std::env::var_os("MAS_PYTHON").unwrap());
        let mut worker = Worker::start(&mut cmd).unwrap();
        worker.handshake("yomori-isolated-ci").unwrap();
        let paths: Value = serde_json::from_str(&std::env::var("MAS_PATHS").unwrap()).unwrap();
        let roots: Value = serde_json::from_str(&std::env::var("MAS_ROOTS").unwrap()).unwrap();
        // An intentionally mismatched task must be rejected *after* importing the real adapter.
        worker
            .send(&json!({"type":"run","module":"bettergi_adapter","paths":paths,
            "import_roots":roots,"global_statistics":false,"tree":{"info":{"script_type":"WrongType"}}}))
            .unwrap();
        let terminal = worker.receive().unwrap();
        assert_eq!(terminal, json!({"type":"terminal","code":"error","message":"插件类型与托管不符"}));
        assert!(worker.child.wait().unwrap().success());
    }

    struct ScenarioHost {
        task_uid: String,
        script_uid: String,
        snapshot: Value,
        active_locks: HashSet<String>,
        lock_events: Vec<(String, String)>,
        game_events: Vec<(String, String)>,
        histories: Vec<Value>,
        patches: Vec<(String, Value)>,
        script_patches: Vec<Value>,
        notices: Vec<Value>,
        local_notices: Vec<Value>,
        proxy_results: Vec<Value>,
        statuses: Vec<(String, String)>,
        account_admissions: Vec<bool>,
        stop_sent: bool,
        history_seq: usize,
    }

    impl ScenarioHost {
        fn new(task_uid: &str, script_uid: &str, snapshot: Value) -> Self {
            Self {
                task_uid: task_uid.to_string(),
                script_uid: script_uid.to_string(),
                snapshot,
                active_locks: HashSet::new(),
                lock_events: Vec::new(),
                game_events: Vec::new(),
                histories: Vec::new(),
                patches: Vec::new(),
                script_patches: Vec::new(),
                notices: Vec::new(),
                local_notices: Vec::new(),
                proxy_results: Vec::new(),
                statuses: Vec::new(),
                account_admissions: Vec::new(),
                stop_sent: false,
                history_seq: 0,
            }
        }

        fn dispatch_result() -> Value {
            json!({
                "attempted": 0,
                "queued": false,
                "succeeded": [],
                "failed": [],
                "succeeded_ids": [],
                "failures": [],
            })
        }

        fn call(&mut self, method: &str, data: &Value) -> Result<Value, String> {
            match method {
                "try_user" => {
                    let uid = data["uid"].as_str().ok_or("try_user missing uid")?.to_string();
                    if uid != self.task_uid {
                        return Err(format!("unexpected try_user uid: {uid}"));
                    }
                    if !self.active_locks.insert(uid.clone()) {
                        self.lock_events.push(("busy".to_string(), uid));
                        return Ok(json!("busy"));
                    }
                    self.lock_events.push(("lease".to_string(), uid));
                    Ok(json!({
                        "plans": {},
                        "snapshot": self.snapshot.clone(),
                        "report_policy": null,
                        "statistics": false,
                    }))
                }
                "release_user" => {
                    let uid = data["uid"].as_str().ok_or("release_user missing uid")?.to_string();
                    if !self.active_locks.remove(&uid) {
                        return Err(format!("release_user without lease: {uid}"));
                    }
                    self.lock_events.push(("release".to_string(), uid));
                    Ok(Value::Null)
                }
                "acquire_user_game" => {
                    let uid = data["uid"].as_str().ok_or("acquire_user_game missing uid")?.to_string();
                    if !self.active_locks.contains(&uid) {
                        return Err(format!("acquire_user_game without lease: {uid}"));
                    }
                    self.game_events.push(("acquire".to_string(), uid));
                    Ok(json!({"game": null}))
                }
                "release_user_game" => {
                    let uid = data["uid"].as_str().ok_or("release_user_game missing uid")?.to_string();
                    if !self.active_locks.contains(&uid) {
                        return Err(format!("release_user_game without lease: {uid}"));
                    }
                    self.game_events.push(("release".to_string(), uid));
                    Ok(Value::Null)
                }
                "patch_user" => {
                    let uid = data["uid"].as_str().ok_or("patch_user missing uid")?.to_string();
                    if !self.active_locks.contains(&uid) {
                        return Err(format!("patch_user without lease: {uid}"));
                    }
                    let patch = data.get("patch").ok_or("patch_user missing patch")?;
                    if patch.as_object().is_none_or(|object| object.is_empty()) {
                        return Err("patch_user patch must be a non-empty object".to_string());
                    }
                    self.patches.push((uid, patch.clone()));
                    Ok(Value::Null)
                }
                "patch_script" => {
                    let uid = data["uid"].as_str().ok_or("patch_script missing uid")?.to_string();
                    if uid != self.script_uid {
                        return Err(format!("patch_script uid mismatch: {uid}"));
                    }
                    let patch = data.get("patch").ok_or("patch_script missing patch")?;
                    if patch.as_object().is_none_or(|object| object.is_empty()) {
                        return Err("patch_script patch must be a non-empty object".to_string());
                    }
                    self.script_patches.push(patch.clone());
                    Ok(Value::Null)
                }
                "record_history" => {
                    let uid = data["uid"].as_str().ok_or("record_history missing uid")?.to_string();
                    if !self.active_locks.contains(&uid) {
                        return Err(format!("record_history without lease: {uid}"));
                    }
                    let record = data.get("record").ok_or("record_history missing record")?;
                    let object = record.as_object().ok_or("record_history record must be object")?;
                    for key in ["time", "username", "script_name", "status", "message", "logs"] {
                        if !object.contains_key(key) {
                            return Err(format!("history missing field: {key}"));
                        }
                    }
                    let status = object.get("status").and_then(Value::as_str).unwrap_or_default();
                    if !["success", "error", "skipped", "cancelled"].contains(&status) {
                        return Err(format!("invalid history status: {status}"));
                    }
                    self.histories.push(record.clone());
                    self.history_seq += 1;
                    Ok(json!({
                        "id": format!("00000000-0000-4000-8000-{:012x}", self.history_seq),
                        "time": record["time"].clone(),
                        "username": record["username"].clone(),
                        "script_name": record["script_name"].clone(),
                        "status": record["status"].clone(),
                        "message": record["message"].clone(),
                        "storage_error_count": 0,
                        "data": record.get("data").cloned().unwrap_or_else(|| json!({})),
                        "attachments": [],
                        "storage_errors": [],
                        "log_path": null,
                        "has_log_fallback": false,
                    }))
                }
                "notice" => {
                    let notice = data.get("notice").ok_or("notice missing notice")?;
                    if !notice.is_object() {
                        return Err("notice payload must be object".to_string());
                    }
                    self.notices.push(notice.clone());
                    Ok(Value::Null)
                }
                "local_notice" => {
                    let notice = data.get("notice").ok_or("local_notice missing notice")?;
                    let object = notice.as_object().ok_or("local_notice payload must be object")?;
                    for key in ["title", "message", "ticker", "duration_seconds"] {
                        if !object.contains_key(key) {
                            return Err(format!("local_notice missing {key}"));
                        }
                    }
                    self.local_notices.push(notice.clone());
                    Ok(Value::Null)
                }
                "proxy_result" => {
                    self.proxy_results.push(data.clone());
                    Ok(Self::dispatch_result())
                }
                "statistics" | "notify" => Ok(Self::dispatch_result()),
                "maintenance" => Ok(Value::Null),
                "user_history" => {
                    let uid = data["uid"].as_str().ok_or("user_history missing uid")?;
                    if !self.active_locks.contains(uid) {
                        return Err(format!("user_history without lease: {uid}"));
                    }
                    Ok(Value::Null)
                }
                _ => Err(format!("unexpected host method: {method}")),
            }
        }
    }

    fn unique_temp_root(label: &str) -> PathBuf {
        let nanos = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .map(|value| value.as_nanos())
            .unwrap_or(0);
        let root = std::env::temp_dir().join(format!(
            "yomori-mas-{label}-{}-{nanos}",
            std::process::id()
        ));
        fs::create_dir_all(&root).unwrap();
        root
    }

    fn wait_worker_exit(child: &mut Child, timeout: Duration) -> std::process::ExitStatus {
        let deadline = Instant::now() + timeout;
        loop {
            if let Some(status) = child.try_wait().expect("try_wait MAS Worker") {
                return status;
            }
            if Instant::now() >= deadline {
                let _ = child.kill();
                let _ = child.wait();
                panic!("MAS Worker 未在 {timeout:?} 内退出");
            }
            std::thread::sleep(Duration::from_millis(25));
        }
    }

    struct WorkerWatchdog {
        done: Arc<AtomicBool>,
        timed_out: Arc<AtomicBool>,
        handle: Option<std::thread::JoinHandle<()>>,
    }

    impl WorkerWatchdog {
        fn start(pid: u32, timeout: Duration) -> Self {
            let done = Arc::new(AtomicBool::new(false));
            let timed_out = Arc::new(AtomicBool::new(false));
            let done_watch = Arc::clone(&done);
            let timed_out_watch = Arc::clone(&timed_out);
            let handle = std::thread::spawn(move || {
                let deadline = Instant::now() + timeout;
                while !done_watch.load(Ordering::SeqCst) {
                    if Instant::now() >= deadline {
                        timed_out_watch.store(true, Ordering::SeqCst);
                        let _ = crate::proc::terminate_process_tree(pid);
                        break;
                    }
                    std::thread::sleep(Duration::from_millis(50));
                }
            });
            Self { done, timed_out, handle: Some(handle) }
        }

        fn timed_out(&self) -> bool {
            self.timed_out.load(Ordering::SeqCst)
        }

        fn disarm(mut self) {
            self.done.store(true, Ordering::SeqCst);
            if let Some(handle) = self.handle.take() {
                let _ = handle.join();
            }
        }
    }

    impl Drop for WorkerWatchdog {
        fn drop(&mut self) {
            self.done.store(true, Ordering::SeqCst);
            if let Some(handle) = self.handle.take() {
                let _ = handle.join();
            }
        }
    }

    fn patch_fields(host: &ScenarioHost) -> HashSet<(String, String)> {
        let mut fields = HashSet::new();
        for (_, patch) in &host.patches {
            if let Some(groups) = patch.as_object() {
                for (group, content) in groups {
                    if let Some(values) = content.as_object() {
                        for field in values.keys() {
                            fields.insert((group.clone(), field.clone()));
                        }
                    }
                }
            }
        }
        fields
    }

    fn patch_values(host: &ScenarioHost, group: &str, field: &str) -> Vec<Value> {
        let mut values = Vec::new();
        for (_, patch) in &host.patches {
            if let Some(value) = patch.get(group).and_then(|content| content.get(field)) {
                values.push(value.clone());
            }
        }
        values
    }

    fn final_status<'a>(host: &'a ScenarioHost, uid: &str) -> Option<&'a str> {
        host.statuses
            .iter()
            .rev()
            .find(|(item_uid, _)| item_uid == uid)
            .map(|(_, status)| status.as_str())
    }

    #[test]
    #[ignore = "requires pinned MAS and BetterGI sources"]
    fn bettergi_worker_executes_real_scenarios() {
        let python = std::env::var_os("MAS_PYTHON").expect("MAS_PYTHON is required");
        let base_paths: Value = serde_json::from_str(&std::env::var("MAS_PATHS").expect("MAS_PATHS is required")).unwrap();
        let roots: Value = serde_json::from_str(&std::env::var("MAS_ROOTS").expect("MAS_ROOTS is required")).unwrap();
        let fixture = Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("tests")
            .join("fixtures")
            .join("mas_bettergi_scenario");
        assert!(fixture.join("sitecustomize.py").is_file(), "fixture missing: {}", fixture.display());
        let mut python_entries = vec![fixture];
        if let Some(existing) = std::env::var_os("PYTHONPATH") {
            python_entries.extend(std::env::split_paths(&existing));
        }
        if let Some(values) = roots.as_array() {
            for value in values {
                if let Some(text) = value.as_str() {
                    let path = PathBuf::from(text);
                    if !python_entries.contains(&path) {
                        python_entries.push(path);
                    }
                }
            }
        }
        let pythonpath = std::env::join_paths(python_entries).unwrap();
        let preflight = Command::new(&python)
            .args([
                "-c",
                "import sys; assert any(type(finder).__name__ == '_BettergiPatchFinder' for finder in sys.meta_path), 'scenario fixture finder not installed'",
            ])
            .env("PYTHONPATH", &pythonpath)
            .env("PYTHONUTF8", "1")
            .env("MAS_RUST_WORKER_SCENARIO", "success")
            .output()
            .expect("run MAS scenario fixture preflight");
        assert!(
            preflight.status.success(),
            "MAS scenario fixture preflight failed: {}",
            String::from_utf8_lossy(&preflight.stderr)
        );

        for scenario in ["success", "cancel", "exception"] {
            let root = unique_temp_root(scenario);
            let script_root = root.join("BetterGI test");
            fs::create_dir_all(&script_root).unwrap();
            fs::write(script_root.join("BetterGI.exe"), b"").unwrap();
            let work = root.join("work");
            let data_dir = work.join("data");
            fs::create_dir_all(&data_dir).unwrap();
            let work_text = work.to_string_lossy().into_owned();
            let data_text = data_dir.to_string_lossy().into_owned();
            let script_text = script_root.to_string_lossy().into_owned();
            let hit_file = root.join("fixture-hit.txt");
            let mut paths = base_paths.clone();
            paths["work_path"] = json!(work_text.clone());
            paths["cwd"] = json!(work_text);
            paths["data_path"] = json!(data_text);

            let task_uid = "00000000-0000-4000-8000-000000000011";
            let account_uid = "00000000-0000-4000-8000-000000000012";
            let script_uid = "00000000-0000-4000-8000-000000000013";
            let script_id = "00000000-0000-4000-8000-000000000014";
            let snapshot = json!({
                "info": {
                    "name": "验证账号",
                    "remained_day": -1,
                    "enabled": true,
                    "id": "",
                    "mode": "independent",
                    "if_quick_config": true,
                },
                "Data": {
                    "LastProxyDate": "2000-01-01T00:00:00+04:00",
                    "ProxyTimes": 0,
                    "LastProxyStatus": "未知",
                },
                "OneDragon": {"BossClaimCounts": "{}"},
                "custom_webhooks": [],
            });
            let mut users = serde_json::Map::new();
            users.insert(task_uid.to_string(), json!({"user_id": account_uid, "name": "验证账号"}));
            let run = json!({
                "type": "run",
                "module": "bettergi_adapter",
                "plugin_hash": "b".repeat(64),
                "plugin_package": "auto-mas-bettergi-adapter",
                "session_kind": "local_user",
                "global_statistics": false,
                "setting": {
                    "Data": {"IfShowNotice": true},
                    "Notify": {
                        "IfSendStatistic": false,
                        "IfSendSixStar": true,
                        "IfPushPlyer": false,
                        "SendTaskResultTime": "仅失败时",
                    },
                    "Update": {"ProxyAddress": "127.0.0.1:7897", "Channel": "beta"},
                    "Plugin": {"max_operations": 8},
                    "Function": {"HistoryRetentionTime": 30},
                    "Download": {"max_running": 2},
                },
                "proxy": "http://127.0.0.1:7897",
                "service_plugins": [],
                "config": {
                    "Info": {"Name": "验证", "RootPath": script_text.clone()},
                    "Run": {
                        "AccountSwitchMethod": "BGI",
                        "ProxyTimesLimit": 0,
                        "HardTimeLimit": 120,
                        "RunTimeLimit": 10,
                        "RunTimesLimit": 3,
                        "UseAdmin": false,
                        "failure_replay_enabled": false,
                    },
                    "Update": {"TakeoverEnabled": false, "Channel": "stable"},
                },
                "plans": {},
                "game": null,
                "yomori_script_root": script_text,
                "paths": paths,
                "import_roots": roots,
                "tree": {
                    "task": task_uid,
                    "task_info": {"mode": "AutoProxy", "name": "CI 验证"},
                    "script": script_uid,
                    "queued": false,
                    "info": {
                        "script_type": "BetterGI",
                        "script_id": script_id,
                        "name": "CI 验证",
                        "execution_session": {"kind": "local_user", "channel_id": "one"},
                    },
                    "users": Value::Object(users),
                },
            });

            let mut command = Command::new(&python);
            command
                .env("PYTHONPATH", &pythonpath)
                .env("PYTHONUTF8", "1")
                .env("MAS_RUST_WORKER_SCENARIO", scenario)
                .env("MAS_RUST_WORKER_HIT_FILE", &hit_file);
            let mut worker = Worker::start(&mut command).unwrap();
            let watchdog = WorkerWatchdog::start(worker.child.id(), Duration::from_secs(60));
            worker.handshake(&format!("yomori-{scenario}-ci")).unwrap_or_else(|error| {
                panic!("{scenario}: handshake failed (timed_out={}): {error}", watchdog.timed_out())
            });
            worker.send(&run).unwrap();

            let mut host = ScenarioHost::new(task_uid, script_uid, snapshot);
            let terminal = loop {
                let event = worker.receive().unwrap_or_else(|error| {
                    panic!("{scenario}: receive failed (timed_out={}): {error}", watchdog.timed_out())
                });
                let kind = event["type"].as_str().unwrap_or_default().to_string();
                match kind.as_str() {
                    "call" => {
                        let id = event["id"].as_i64().expect("call id");
                        let method = event["method"].as_str().expect("call method");
                        let data = event.get("data").expect("call data");
                        let value = host.call(method, data).unwrap_or_else(|error| {
                            panic!("{scenario}: RPC {method} failed: {error}")
                        });
                        worker.send(&json!({"type": "reply", "id": id, "value": value})).unwrap();
                    }
                    "log" => {
                        if scenario == "cancel" && !host.stop_sent {
                            host.stop_sent = true;
                            worker.send(&json!({"type": "stop_requested"})).unwrap();
                        }
                    }
                    "status" => {
                        let uid = event["uid"].as_str().unwrap_or_default().to_string();
                        let status = event["status"].as_str().unwrap_or_default().to_string();
                        host.statuses.push((uid, status));
                    }
                    "account_admission" => {
                        host.account_admissions.push(event["admitted"].as_bool().unwrap_or(false));
                    }
                    "details" | "analysis" | "current" | "pong" => {}
                    "terminal" => break event,
                    _ => panic!("{scenario}: unexpected frame {kind}: {event}"),
                }
            };
            let exit = wait_worker_exit(&mut worker.child, Duration::from_secs(15));
            watchdog.disarm();
            assert!(exit.success(), "{scenario}: worker exit {exit:?}");
            assert_eq!(
                fs::read_to_string(&hit_file).unwrap_or_default(),
                scenario,
                "{scenario}: scenario fixture did not install"
            );

            assert_eq!(terminal["code"], if scenario == "cancel" { "cancelled" } else { "ok" }, "{scenario}: {terminal}");
            assert_eq!(host.stop_sent, scenario == "cancel", "{scenario}: stop flag");
            assert!(host.account_admissions.iter().any(|admitted| *admitted), "{scenario}: no admitted account");
            assert!(host.active_locks.is_empty(), "{scenario}: active locks {:?}", host.active_locks);
            assert_eq!(
                host.lock_events,
                vec![
                    ("lease".to_string(), task_uid.to_string()),
                    ("release".to_string(), task_uid.to_string()),
                ],
                "{scenario}: account lease events"
            );
            assert_eq!(
                host.game_events,
                vec![
                    ("acquire".to_string(), task_uid.to_string()),
                    ("release".to_string(), task_uid.to_string()),
                ],
                "{scenario}: game lease events"
            );
            assert_eq!(host.histories.len(), 1, "{scenario}: history count");
            assert!(host.script_patches.is_empty(), "{scenario}: script patches {:?}", host.script_patches);
            assert_eq!(host.proxy_results.len(), 1, "{scenario}: proxy results");

            let expected_status = match scenario {
                "success" => "完成",
                "cancel" => "已取消",
                _ => "异常",
            };
            assert_eq!(final_status(&host, task_uid), Some(expected_status), "{scenario}: task status");
            assert_eq!(final_status(&host, script_uid), Some(expected_status), "{scenario}: script status");

            let history = &host.histories[0];
            assert_eq!(history["username"], "验证账号", "{scenario}: history username");
            assert_eq!(history["script_name"], "CI 验证", "{scenario}: history script name");

            let expected_fields: HashSet<(String, String)> = if scenario == "success" {
                vec![("Data", "LastProxyDate"), ("Data", "ProxyTimes"), ("Data", "LastProxyStatus")]
            } else {
                vec![("Data", "LastProxyDate"), ("Data", "LastProxyStatus")]
            }
            .into_iter()
            .map(|(group, field)| (group.to_string(), field.to_string()))
            .collect();
            assert_eq!(patch_fields(&host), expected_fields, "{scenario}: patch fields");
            for (uid, _) in &host.patches {
                assert_eq!(uid, task_uid, "{scenario}: patch uid");
            }
            assert_eq!(
                patch_values(&host, "Data", "LastProxyStatus").last().and_then(Value::as_str),
                Some(if scenario == "success" { "成功" } else { "失败" }),
                "{scenario}: last proxy status"
            );
            if scenario == "success" {
                assert_eq!(
                    patch_values(&host, "Data", "ProxyTimes").last().and_then(Value::as_i64),
                    Some(1),
                    "success: proxy times"
                );
                assert_eq!(history["status"], "success", "success: history status");
                assert_eq!(history["logs"], "BetterGI 自动代理完成\n", "success: history logs");
                assert!(host.notices.is_empty(), "success: notices {:?}", host.notices);
                assert!(host.local_notices.is_empty(), "success: local notices {:?}", host.local_notices);
                assert!(
                    host.proxy_results[0]["title"].as_str().unwrap_or_default().contains("自动代理任务报告"),
                    "success: proxy title {:?}",
                    host.proxy_results[0]
                );
                assert_eq!(host.proxy_results[0]["report"]["title"], "自动代理任务报告", "success: report title");
            } else {
                assert!(patch_values(&host, "Data", "ProxyTimes").is_empty(), "{scenario}: proxy times must stay unchanged");
            }

            match scenario {
                "cancel" => {
                    assert_eq!(history["status"], "cancelled", "cancel: history status");
                    assert_eq!(history["message"], "任务被用户手动中止", "cancel: history message");
                    assert_eq!(history["logs"], "未捕获到任何日志内容", "cancel: history logs");
                    assert!(host.local_notices.is_empty(), "cancel: local notices {:?}", host.local_notices);
                }
                "exception" => {
                    assert_eq!(history["status"], "error", "exception: history status");
                    assert_eq!(history["message"], "BetterGI 运行异常: 受控异常", "exception: history message");
                    assert_eq!(history["logs"], "运行中\n", "exception: history logs");
                    assert_eq!(host.notices.len(), 1, "exception: notices");
                    assert_eq!(host.notices[0]["level"], "error", "exception: notice level");
                    assert_eq!(
                        host.notices[0]["message"],
                        "BetterGI 自动代理任务出现异常: 受控异常",
                        "exception: notice message"
                    );
                    assert_eq!(host.local_notices.len(), 1, "exception: local notices");
                    assert_eq!(host.local_notices[0]["title"], "BetterGI 运行异常", "exception: local title");
                    assert_eq!(host.local_notices[0]["ticker"], "异常", "exception: local ticker");
                    assert_eq!(host.local_notices[0]["duration_seconds"].as_i64(), Some(3), "exception: local duration");
                    assert!(
                        host.local_notices[0]["message"].as_str().unwrap_or_default().contains("验证账号"),
                        "exception: local message {:?}",
                        host.local_notices[0]
                    );
                }
                _ => {}
            }
            let _ = fs::remove_dir_all(&root);
        }
    }

    #[test]
    #[ignore = "requires pinned MAS and synthetic adapter"]
    fn exercise_worker() {
        for wait in [false, true] {
            let mut cmd = Command::new(std::env::var_os("MAS_PYTHON").unwrap());
            let mut worker = Worker::start(&mut cmd).unwrap();
            worker.handshake("yomori-probe-ci").unwrap();
            let paths: Value = serde_json::from_str(&std::env::var("MAS_PATHS").unwrap()).unwrap();
            let roots: Value = serde_json::from_str(&std::env::var("MAS_ROOTS").unwrap()).unwrap();
            worker
                .send(&json!({"type":"run","module":"yomori_probe","paths":paths,
                "import_roots":roots,"global_statistics":false,"plans":{},"game":null,"config":{},
                "tree":{"task":"00000000-0000-4000-8000-000000000001","task_info":{},
                    "script":"00000000-0000-4000-8000-000000000002","users":{},"queued":false,
                    "info":{"script_id":"00000000-0000-4000-8000-000000000003",
                        "script_type":"YomoriProbe","params":{"wait":wait},
                        "execution_session":{"kind":"local_user","channel_id":"one"}}}}))
                .unwrap();
            let mut observed = false;
            loop {
                let event = worker.receive().unwrap();
                match event["type"].as_str().unwrap() {
                    "probe" => {
                        assert!(!observed);
                        observed = true;
                        println!("Probe memory (bytes): {event}");
                        if wait {
                            worker.send(&json!({"type":"stop_requested"})).unwrap();
                        }
                    }
                    "terminal" => {
                        assert_eq!(event["code"], if wait { "cancelled" } else { "ok" }, "{event}");
                        assert!(observed);
                        break;
                    }
                    "call" => panic!("unexpected RPC: {event}"),
                    _ => (),
                }
            }
            assert!(worker.child.wait().unwrap().success());
        }
    }
}
