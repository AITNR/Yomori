// 差分测试用的完整性 CLI：不随代理发布，只让 C# 冒烟能对比"两边判出来的是不是一个级别"。
//
// 用法：integrity_cli
// 输出：{"elevated": true|false|null, "label": "high"|"medium"}
//   `elevated` 为 null 表示探测本身失败（`GetTokenInformation` 没成），
//   与"确实没提权"是两件事 —— 排查时方向完全不同。

use serde_json::json;
use yomori_agent::integrity;

fn main() {
    let elevated = integrity::is_elevated();
    println!(
        "{}",
        json!({
            "elevated": elevated,
            "label": integrity::label(),
            "describe": integrity::describe(),
        })
    );
}
