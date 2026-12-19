//! AUTO-MAS execution_session v1. The caller owns session identity and timeouts.
//!
//! The agent never imports the third-party adapter in-process. For a MAS task it validates
//! the host-selected runtime and plugin manifest, then launches the isolated Python Worker
//! with private stdio and a separate stderr log.
use crate::log::AgentLog;
use crate::proc::{ProcessOwner, StartError};
use crate::task::TaskSpec;
use serde_json::{json, Value};
use std::fs::{self, OpenOptions};
use std::io::{self, Read, Write};
use std::path::{Path, PathBuf};
use std::process::{Child, ChildStdin, ChildStdout, Command, Stdio};

const LIMIT: usize = 32 * 1024 * 1024;
const CREATE_NO_WINDOW: u32 = 0x08000000;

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

fn validate_launch_at(root: &Path, task: &TaskSpec, file: &str, launch: &Launch, working_directory: &str) -> Result<PathBuf, String> {
    if task.mas_plugin.as_deref().map(str::trim) != Some(launch.package.as_str()) {
        return Err("MAS 插件包名与任务不符".to_string());
    }
    let root = canonical(root)?;
    let runtime = canonical(&root.join("mas-runtime").join(&launch.runtime_hash))?;
    if !runtime.starts_with(&root) {
        return Err("MAS 运行时路径无效".to_string());
    }
    check_marker(&runtime, &launch.runtime_hash)?;
    let expected_python = canonical(&runtime.join("python.exe"))?;
    let actual_python = canonical(Path::new(file))?;
    if expected_python != actual_python {
        return Err("MAS 解释器与运行时清单不符".to_string());
    }
    let working = canonical(Path::new(working_directory))?;
    if working != runtime {
        return Err("MAS 工作目录与运行时清单不符".to_string());
    }
    if !runtime.join("python312._pth").is_file() {
        return Err("MAS 运行时隔离配置缺失".to_string());
    }
    let package = canonical(&root.join(&launch.package).join(&launch.plugin_hash))?;
    if !package.starts_with(&root) {
        return Err("MAS 插件路径无效".to_string());
    }
    check_marker(&package, &launch.plugin_hash)?;
    let plugin = canonical(&package.join("src"))?;
    if !plugin.starts_with(&package) {
        return Err("MAS 插件源码路径无效".to_string());
    }
    if !plugin.join(&launch.module).join("__init__.py").is_file() {
        return Err("MAS 插件入口文件缺失".to_string());
    }
    Ok(runtime)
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
pub fn start_worker(
    task: &TaskSpec,
    file: &str,
    arguments: &str,
    working_directory: &str,
    log: &AgentLog,
    command_id: &str,
    task_index: i32,
    report: &mut impl FnMut(&'static str, i32),
) -> Result<ProcessOwner, StartError> {
    let launch = parse_launch(arguments).map_err(StartError::Failed)?;
    validate_launch_at(&component_root(), task, file, &launch, working_directory).map_err(|message| {
        report("mas_worker_manifest_rejected", 0);
        StartError::Failed(format!("MAS 执行前校验失败：{message}"))
    })?;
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
    let mut command = Command::new(file);
    command
        .args(split_arguments(arguments))
        .current_dir(working_directory)
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::from(stderr));
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        command.creation_flags(CREATE_NO_WINDOW);
    }
    match command.spawn() {
        Ok(child) => {
            report("mas_worker_spawn", 0);
            Ok(ProcessOwner::Child(child))
        }
        Err(error) => {
            report("mas_worker_spawn_failed", error.raw_os_error().unwrap_or(-1));
            Err(StartError::Failed(format!("启动 MAS Worker 失败：{error}")))
        }
    }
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
        let thirteen = "-I -B -X utf8 -m yomori_worker YomoriMas_0123456789abcdef0123456789abcdef --mas-package auto-mas-bettergi-adapter --mas-module bettergi_adapter";
        assert!(parse_launch(thirteen).is_err(), "all four component values are required");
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
