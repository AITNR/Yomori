# MCP 相对鼠标位移（3D 视角控制）技术方案

## 1. 背景与范围

### 问题现状
当前 Yomori 本机 MCP 的 `yomori_input` 工具仅支持 `click`、`double_click`、`move`、`drag`、`wheel`、`key`、`type` 七种动作；Rust 会话代理 [`winui3/agent-rs/src/desktop.rs`](../winui3/agent-rs/src/desktop.rs) 中所有鼠标移动均使用 `MOUSEEVENTF_MOVE | MOUSEEVENTF_VIRTUALDESK | MOUSEEVENTF_ABSOLUTE`（绝对桌面坐标），并校验 `0 <= x < sw`、`0 <= y < sh`。

对于锁定光标或直接消费原始鼠标增量的 3D 游戏/应用（如视角旋转、镜头转向），绝对坐标移动无法产生有效的相对位移（Raw Input / `WM_INPUT` delta），因此当前 MCP 无法控制 3D 视角。

### 决策：合并到 `yomori_input`（不新增第 11 个工具）
- Yomori 已将本机 MCP 工具面收敛为 **10 个核心工具**（见 [`docs/mcp-simplification-plan.md`](mcp-simplification-plan.md)），[`winui3/tests/WindowInputProbe/check_http.py`](../winui3/tests/WindowInputProbe/check_http.py) 也对 10 工具集合做精确断言。
- 将相对鼠标位移作为 `yomori_input` 的新动作 `action = "move_relative"` 合入，可保持 10 工具契约不变，并直接复用 `_inputGate` 并发串行门控、通道解析、`yomori_stop` 紧急中止与按键释放、窗口输入租约互斥（`blocks_legacy()`）以及 `notify_input_activity()` 显存采集唤醒。

### 本次范围
- Rust 会话代理（[`winui3/agent-rs/`](../winui3/agent-rs/)）：实现 `move_relative` 相对鼠标注入与分段算法，版本号由 `3.2.19` 升至 `3.2.20`，补齐单元测试与协议契约测试。
- C# 本机 MCP 与代理会话层（[`winui3/src/Yomori.App/Services/`](../winui3/src/Yomori.App/Services/)）：扩展 `yomori_input` 参数与校验，增加 `3.2.20+` 代理能力门控，避免旧代理返回模糊的未知操作错误。
- 测试与文档：补充 `AgentWindowChecks` 回归用例、更新 [`winui3/docs/window-mcp.md`](../winui3/docs/window-mcp.md) 与 [`winui3/CHANGELOG.md`](../winui3/CHANGELOG.md)。
- 非范围：不修改 10 工具列表，不修改窗口输入租约协议，不在本机执行任何编译或需编译测试（全部交由 GitHub Actions）。

---

## 2. 现有文件与函数接入点

| 模块 | 文件 | 接入点 | 改动说明 |
| --- | --- | --- | --- |
| Rust 代理版本 | `winui3/agent-rs/Cargo.toml` / `Cargo.lock` | `package.version` | `3.2.19` → `3.2.20`，供主控识别相对鼠标能力 |
| Rust 桌面输入 | `winui3/agent-rs/src/desktop.rs` | `execute`、`mouse_move_relative`、`resolve_relative_plan`、`distribute_relative_steps`、`run_relative_move`、`desktop::tests` | 分发 `"move_relative"`，按纯 `MOUSEEVENTF_MOVE` 分段注入并保证可选按键释放 |
| Rust 会话调度 | `winui3/agent-rs/src/session.rs` | MCP 工作线程 `is_input` 判定（约 L611） | 将 `"move_relative"` 纳入 `is_input`，接入租约互斥与失败后的 `legacy_uncertain` 标记 |
| Rust 协议测试 | `winui3/agent-rs/src/proto.rs` | `proto::tests::window_mcp_wire_contract` | 验证 `move_relative` 含负位移 `x`/`y`、`delta`、`holdMs`、`button` 的往返编码 |
| C# 代理能力 | `winui3/src/Yomori.App/Services/AgentSessionServer.cs` | `MinimumRelativeMouseVersion`、`SupportsRelativeMouse` | 校验已连接 Rust 代理版本 `>= 3.2.20` |
| C# MCP 服务 | `winui3/src/Yomori.App/Services/YomoriMcpServer.cs` | `ServerInstructions`、`ToolDefinitions` (`yomori_input`)、`InputAsync`、`ToolArgs` | 新增 `move_relative` 动作、`dx`/`dy`/`steps`/`step_delay_ms` 参数与校验、能力门控及超时计算 |
| C# 协议回归 | `winui3/tests/AgentWindowChecks/Program.cs` | 主回归流程与 `FakeAgent` | 验证 `move_relative` 帧往返、`3.2.5` 拒认能力、`3.2.20` 能力放行与载荷透传 |
| 文档与日志 | `winui3/docs/window-mcp.md`、`winui3/CHANGELOG.md` | `yomori_input` 说明与 `## 未发布 → ### MCP` | 说明 `move_relative` 用法及需更新部署通道代理并重连 |

---

## 3. 关键逻辑与数据流

### 3.1 调用链路
```text
MCP Client
  └─ POST /mcp/ tools/call (name="yomori_input", action="move_relative", dx, dy, [steps], [step_delay_ms], [button])
      └─ YomoriMcpServer.InputAsync
          ├─ 参数校验 + 自动分段计算 + SupportsRelativeMouse (>= 3.2.20) 门控
          ├─ _inputGate 串行锁
          └─ AgentSessionServer.CallMcpAsync(McpCallFrame)
              └─ TCP JSON Line -> Rust agent session.rs
                  ├─ is_input 租约互斥检查（blocks_legacy）
                  └─ desktop::execute("move_relative")
                      ├─ resolve_relative_plan -> distribute_relative_steps
                      ├─ run_relative_move: [可选 button down] -> N 次 SendInput(MOUSE_MOVE) -> [无条件 button up]
                      └─ notify_input_activity() -> 返回 McpReplyFrame
```

### 3.2 MCP 参数契约（`yomori_input`）
- `action`: `"move_relative"`
- `dx`: 整数，`[-20000, 20000]`，正数向右、负数向左，省略默认 `0`
- `dy`: 整数，`[-20000, 20000]`，正数向下、负数向上，省略默认 `0`（要求 `dx` 或 `dy` 至少传入一项且不能同时为 `0`）
- `steps`: 可选整数，`1..=100`；省略时按 `clamp((max(|dx|, |dy|) + 99) / 100, 1, 100)` 自动分段（每段约 ≤100 像素，超过 10000 像素时受上限 100 段约束）
- `step_delay_ms`: 可选整数，`0..=200`；省略时若 `steps > 1` 默认 `10` ms，若 `steps == 1` 默认 `0` ms；硬约束 `(steps - 1) * step_delay_ms <= 6000` ms
- `button`: 可选 `"left" | "right" | "middle"`；**在 `move_relative` 中省略时不按任何鼠标键（纯相对移动）**，与 `click`/`drag` 默认 `"left"` 严格区分；显式传入时在移动前按下、结束后（含异常或中止）无条件释放

### 3.3 零破坏线协议复用（复用现有 `McpCallFrame` / `Frame::McpCall` 字段）
不改动线协议结构体字段布局，避免影响现有调用点与黄金样本：
- `op = "move_relative"`
- `x = dx`（有符号 `i32`）
- `y = dy`（有符号 `i32`）
- `delta = steps`（`1..=100`；代理侧也兼容 `0` 表示按上述公式自动分段）
- `holdMs = step_delay_ms`（`0..=200`；代理侧也兼容 `-1` 表示按多段 10ms / 单段 0ms 取默认）
- `button = ""`（不按键）或 `"left" | "right" | "middle"`

### 3.4 零误差整数分段算法
为避免大位移单帧跳变导致游戏丢帧或视角限速，同时避免浮点累加误差，使用对称整数四舍五入累计差分：
- 第 $i \in \{1, \dots, N\}$ 步的目标累计位移：
  $$c_i(d) = \operatorname{round\_div}(d \cdot i, N)$$
  其中 $d \ge 0$ 时取 $\lfloor (d \cdot i + \lfloor N/2 \rfloor) / N \rfloor$，$d < 0$ 时取其相反数（`i64` 运算防溢出）。
- 第 $i$ 步增量 $\Delta_i = c_i - c_{i-1}$。当 $i = N$ 时恒有 $c_N = d$，故 $\sum_{i=1}^{N} \Delta_i = d$ 精确守恒。
- 若某步增量为 `(0, 0)`，跳过无效的 `SendInput` 调用。
- 每次注入仅传 `MOUSE_MOVE`（`0x0001`），绝不附带 `MOUSE_ABS_DESK`（`0x4000 | 0x8000`）。

---

## 4. 边界与异常处理

1. **整数溢出防护**：先用闭区间 `[-20000, 20000]` 校验 `dx`/`dy`，再计算绝对值，防止 `int.MinValue` / `i32::MIN` 取绝对值溢出。
2. **按键释放保证**：若指定了 `button`，按下后在任意分段失败或 `yomori_stop` 触发 `abort` 标志时均立即跳出循环，并无条件通过 `agent_desktop_send_release` 发送对应的 `MOUSE_*_UP` 事件；若释放本身失败，优先返回释放错误并置位 `legacy_uncertain`。
3. **中途可中止**：多段间隔使用 `sleep_abortable`，零间隔多段也在每步前检查 `abort` 原子标志，确保 `yomori_stop` 可立即中断。
4. **旧代理版本兜底**：主控侧在发送前检查 `ch.Server.SupportsRelativeMouse`（Rust `>= 3.2.20`），若为旧代理直接返回中文提示，引导通过 `yomori_config(agent_deploy)` 或设置页重新部署并重连。
5. **超时匹配**：C# 侧调用超时按 `clamp((steps - 1) * step_delay_ms, 0, 6000) + 5000` 毫秒计算，覆盖最大合法总耗时并留足 RPC 余量。
6. **租约与活动通知**：`"move_relative"` 纳入 `session.rs` 的 `is_input` 集合，遵循窗口输入租约互斥，并在执行后触发 `notify_input_activity()` 刷新显存采集帧率。

---

## 5. 验证方法与验收标准

### 本地非编译校验（遵守 `AGENTS.md` 禁止本地编译规定）
- 运行 `winui3/tools/Test-WinUiLogCoverageFixtures.ps1` 与 `winui3/tools/Test-WinUiLogCoverage.ps1 -Check`，确认无未登记 `catch` 路由回归。
- 解析校验 `YomoriMcpServer.cs` 内嵌的所有工具 JSON Schema 语法合法且仍精确保持 10 个核心工具。
- 逐行审查 `git diff`，确认 Rust 与 C# 类型、借用、可见性、`unsafe` 访问与格式无误。

### GitHub Actions 云端验证（提交并推送后）
- `build.yml` 中的 `AgentWindowChecks` 回归通过（覆盖 `move_relative` 帧往返、`3.2.5` 版本拒绝、`3.2.20` 能力放行）。
- `cargo test --locked --manifest-path winui3/agent-rs/Cargo.toml --lib desktop::tests::` 全部通过（含新增相对移动分段、纯相对标志、可选按键异常/中止释放及非法参数拒绝测试）。
- `cargo test --manifest-path winui3/agent-rs/Cargo.toml --lib proto::tests::window_mcp_wire_contract` 通过。
- Rust Release 代理与 WinUI 主程序安装包在 Actions 成功构建。

### 验收标准
- `tools/list` 仍精确返回原有 10 个工具，`yomori_input` 的 `action` 枚举新增 `"move_relative"`。
- 升级主控并重新部署通道代理至 `3.2.20` 重连后，调用 `yomori_input(action="move_relative", dx=300, dy=0)` 可驱动 3D 游戏视角平滑右转且不触发多余点击；调用 `yomori_stop` 可立即中止多段移动并释放按键。
