// 差分测试用的进程 CLI：不随代理发布，只让 C# 冒烟能直接对比两边的
// Toolhelp32 快照 / 后代枚举 / 整树终止结果。
//
// 用法：
//   proc_cli snapshot <pid>
//   proc_cli terminate <pid>

use serde_json::json;
use yomori_agent::proc;

fn main() {
    let args: Vec<String> = std::env::args().collect();
    if args.len() < 3 {
        eprintln!("用法：proc_cli snapshot|terminate <pid>");
        std::process::exit(2);
    }

    let pid: u32 = match args[2].parse() {
        Ok(value) => value,
        Err(_) => {
            eprintln!("PID 非法：{}", args[2]);
            std::process::exit(2);
        }
    };

    match args[1].as_str() {
        "snapshot" => {
            let snapshot = proc::snapshot_processes();
            let descendants = proc::descendants_of(pid, &snapshot);
            let entries: Vec<_> = snapshot.iter().map(|item| json!({
                "pid": item.pid,
                "parentPid": item.parent_pid,
                "name": item.name,
            })).collect();
            let children: Vec<_> = descendants.iter().map(|item| json!({
                "pid": item.pid,
                "parentPid": item.parent_pid,
                "name": item.name,
            })).collect();
            println!("{}", json!({
                "count": snapshot.len(),
                "entries": entries,
                "descendants": children,
            }));
        }
        "terminate" => {
            let result = proc::terminate_process_tree(pid);
            println!("{}", json!({ "ok": result.ok, "detail": result.detail }));
        }
        other => {
            eprintln!("未知模式：{other}");
            std::process::exit(2);
        }
    }
}
