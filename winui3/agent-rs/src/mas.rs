//! AUTO-MAS execution_session v1. The caller owns session identity and timeouts.
use serde_json::{json, Value};
use std::io::{self, Read, Write};
use std::process::{Child, ChildStdin, ChildStdout, Command, Stdio};

const LIMIT: usize = 32 * 1024 * 1024;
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

pub struct Worker {
    child: Child,
    input: Option<ChildStdin>,
    output: ChildStdout,
}

impl Worker {
    pub fn start(command: &mut Command) -> io::Result<Self> {
        let mut child = command.args(["-m", "app.execution_session.worker_entry", "--execution-worker"])
            .stdin(Stdio::piped()).stdout(Stdio::piped()).spawn()?;
        Ok(Self { input: child.stdin.take(), output: child.stdout.take().unwrap(), child })
    }

    pub fn handshake(&mut self, token: &str) -> io::Result<()> {
        if token.is_empty() { return Err(invalid("缺少握手令牌")); }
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
        if frame["type"] == "terminal" { self.input.take(); }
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
        assert_eq!(bytes[..4], ((bytes.len()-4) as u32).to_be_bytes());
        assert_eq!(read_frame(&bytes[..]).unwrap(), frame);
        for end in 0..bytes.len() { assert!(read_frame(&bytes[..end]).is_err()); }
        for n in [0u32, LIMIT as u32 + 1, u32::MAX] {
            assert!(read_frame(&n.to_be_bytes()[..]).is_err());
        }
        assert!(read_frame(&b"\x00\x00\x00\x02{}"[..]).is_err());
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
        worker.send(&json!({"type":"run","module":"bettergi_adapter","paths":paths,
            "import_roots":roots,"global_statistics":false,"tree":{"info":{"script_type":"WrongType"}}})).unwrap();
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
            worker.send(&json!({"type":"run","module":"yomori_probe","paths":paths,
                "import_roots":roots,"global_statistics":false,"plans":{},"game":null,"config":{},
                "tree":{"task":"00000000-0000-4000-8000-000000000001","task_info":{},
                    "script":"00000000-0000-4000-8000-000000000002","users":{},"queued":false,
                    "info":{"script_id":"00000000-0000-4000-8000-000000000003",
                        "script_type":"YomoriProbe","params":{"wait":wait},
                        "execution_session":{"kind":"local_user","channel_id":"one"}}}})).unwrap();
            let mut observed = false;
            loop {
                let event = worker.receive().unwrap();
                match event["type"].as_str().unwrap() {
                    "probe" => {
                        assert!(!observed);
                        observed = true;
                        println!("Probe memory (bytes): {event}");
                        if wait { worker.send(&json!({"type":"stop_requested"})).unwrap(); }
                    }
                    "terminal" => {
                        assert_eq!(event["code"], if wait {"cancelled"} else {"ok"}, "{event}");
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
