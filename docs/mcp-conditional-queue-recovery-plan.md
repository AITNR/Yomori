# 条件队列重启恢复与缺失脚本回执修复计划

## 范围及已核实问题

基线 `a750875`，安装版 `2.6.6-dev.379`。只读对照安装目录对应的回执库和 MCP `receipt`：一条旧操作落盘为 `accepted / Sent=true / Running=true`，有命令号和四条任务，公开回执却是 `unknown / send_unconfirmed / terminal=false`，四个阶段均为 `unknown`。这些是历史接收证据，不证明代理目前仍在执行。现场日志也确认同一任务同一秒先报脚本不存在、随后显示已完成。实施、测试均不自动结案现场记录。

- `winui3/src/Yomori.App/Services/ConditionalQueueJournal.cs`：`QueueOperation.Public` 将旧 Owner 的非终态一律投影成未知；`Cancel`、`Set` 不允许旧 Owner 写入；`Reserve`、`ReserveGroup` 和 `IsPending` 检查全库非终态。保留这些保护，不按超时、全局空闲、重启次数或进程缺失自动清账。
- `ViewModels/MainViewModel.ConditionalQueue.cs`：每次启动创建新 `_conditionalOwner`，`BoundQueue` 的通道和连接信息未持久化。`ObserveQueueProgress` 仅更新内存且丢失原因，`UpdateConditionalReceipt` 正常终态才写回；`BlocksManualQueueStart` 同样受未决保护。
- `winui3/agent-rs/src/runner.rs` 和 `Services/ScriptRunner.cs` 已在脚本缺失时发异常结束事件。`Models/RdpModels.cs` 的 `RdpTaskEvent.Headline` 将所有 `TaskDone` 输出为“已完成”，`MainViewModel.cs` 直接追加该标题。需要修复事件投影和结果传递，不是屏蔽第一条日志。

## 一、人工恢复契约

沿用 `yomori_conditional_queue`、`conditional-queue-v1`、控制权限和已有 Bearer 验证。扩展 `YomoriMcpServer.cs` 的工具 schema、`ConditionalQueueAsync` 和 `LocalMcpAccess.QueueActionAllowed`。关闭按通道启动后仍允许处理已有记录，不开放启动。每个动作严格拒绝重复、未知或类型错误字段；不支持批量结案。

1. `recovery_list`：只读列出当前库非终态，返回 `controller_id / operation_id / run_id`、是否旧 Owner、已知通道、原派发阶段、是否需人工介入。`receipt` 保持旧状态语义，另给 `last_known_dispatch_stage` 和恢复入口。启动冲突提示先查未决，不另建操作号循环试探。
2. `recovery_inspect`：精确传上述三个 ID。只检查旧 Owner、非终态、无当前绑定的记录。返回 `agent_state`、`script_processes`、`input_release`、`blockers[]`、`can_resolve`、`allowed_outcomes`、证据时间和 `revision`。分开表示“现在已停止”和“当时结果未知”。检查无副作用，不派发、停止、释放输入、重连、部署或修改执行记录。若有可核验的原命令终态，显示原证据，走原命令终态核对，不允许手工覆盖为其他结果。
3. `recovery_resolve`：传三个 ID、`expected_revision`、短期一次性 `confirmation`、`outcome`、受限 `reason_code` 及 `confirm_resolution:true`。主控本地弹窗显示通道、命令、任务、三项核查结果和结案影响，默认取消，须由用户明确确认；MCP 客户端自行回传令牌不能代替人工确认。仅支持 `interrupted`（有中断证据）或 `outcome_unknown`（确认不再运行但原结果不可恢复），禁止成功或伪造取消。拒绝现 Owner、仍在运行、未确认释放、错误 ID、过期、证据改变、并发重复与权限撤销。用户拒绝不写入。

示例为工具 arguments，按步骤单独调用，不能批量执行：

```jsonl
{"action":"recovery_list"}
{"action":"recovery_inspect","controller_id":"<controller>","operation_id":"<operation>","run_id":"<run>"}
{"action":"recovery_resolve","controller_id":"<controller>","operation_id":"<operation>","run_id":"<run>","expected_revision":"<revision>","confirmation":"<ticket>","outcome":"outcome_unknown","reason_code":"terminal_evidence_lost","confirm_resolution":true}
```

## 二、证据、旧格式与竞态

- 在 `Reserve/ReserveGroup` 写入新记录时一并保存批准通道、账户/目标指纹；`BindConditionalCommand` 首次发送前补齐原连接代次、命令和有序任务绑定。代理按命令保留有限的任务进程身份（会话、PID、创建时间、映像指纹，含可跟踪子进程），不能把同名进程、复用 PID 或当前配置当原目标。只向 MCP 返回脱敏结论和原因。
- **已有记录不能依赖新字段**。先按原命令号查同库对应的历史派发/代理证据，结合任务 ID 与通道绑定交叉核对。仅凭任务当前归属或调用方指定通道不得结案。缺少唯一归属时返回候选和缺口，提供主控本地逐项核查入口：人工核实原账户、通道、脚本及相关进程，必要时检查全部可能副会话，记录核查依据。原目标无法排除、仍有活动命令、进程存活、代理离线或释放无法确认时保持阻塞并提示下一步，不能用“我确认”跳过安全条件。旧版本缺少历史退出证据不等于无法核实当前安全状态；仅可在当前三项安全核实后结为结果未知。无命令的预留单独核对未写入不变量，不把已绑定命令当作未派发。
- 在 `AgentSessionServer.cs` 和 Rust `session.rs` 增加协商后的只读核查 RPC，使用当前已认证连接、账户和 Windows 会话，核对目标命令、其他活动命令、busy、可关联终态。`Hello.ActiveCommandId/LastPhase` 只作线索。`proc.rs` 复用带完整性标记的快照和进程身份核对；`window_input.rs` 在锁内核对租约、持键、待释放点击、清理重试，另核查旧桌面输入在途状态。采样不完整、旧代理不支持、超时、连接变化均不能宣称安全。提示先更新、恢复对应会话或完成独立清理后重查。
- `MainViewModel` 在 UI 线程冻结身份并检查 `_boundQueues`、活动任务和授权，异步取证，不持文件锁等待网络或人工。令牌绑定当前主控实例、库、行版本、目标、证据摘要和允许结果；有效期 120 秒。确认后重新取证，时间戳不参与稳定摘要。通过主控启动互斥和代理端短时核查保护避免核查至写入间新命令或输入进入；失败、断线、取消均释放保护，不重放请求。旧 Owner 仍活跃或无法排除并发写主时拒绝。

## 三、持久化与解除阻塞

新增专用 `ResolveStale`，不放宽通用 `Set/Cancel`。在 `WithStore` 独占锁内重读并比较 controller、operation、run、旧 Owner、命令、行摘要、非终态和确认所绑定证据。原子写入终态及人工审计：保留原 Owner、请求摘要、命令、发送/接收证据、旧状态、任务明细、处理时间、结论、原因和脱敏核查摘要。人工结案证据独立于最近 32 条任务明细裁剪策略；写前检查 4 MiB 限制，失败保留原库和阻塞，不能生成下次无法读取的文件。保留全部幂等键，不删除历史、不改库身份、不重置全库。

`Terminal` 纳入两种人工终态。`Public` 返回 `terminal=true / is_running=false / dispatch_stage=manual_resolution / resolution_source=human / business_result=unknown`，不能显示为 `agent_terminal`，不把 `Sent` 抹成 `never_dispatched`。原 `operation_id` 同请求只读回原终态，异请求冲突；重复确认、迟到 ACK/终态不得改写结论。双通道分成员核查，另一条未决继续阻塞。最后一条结案后 `IsPending`、手动启动、单通道和组预留按原规则重新判断，必须重新快照并显式提交新任务，不自动启动。

## 四、缺失脚本与逐任务回执

- 将“结束事件”和“成功结果”分开。Rust `runner.rs::raise_task_completed`、`proto.rs::TaskEvent` 与 C# `ScriptRunner`、`RdpTaskEvent` 统一结果映射。缺失入口使用 `stage=skipped / reason_code=script_not_found / reason=脚本不存在，已跳过 / is_abnormal=true`；空路径、非法路径、不可访问、命令构建失败、进程启动失败分别编码，访问拒绝不能误判为缺失。其余正常任务保持原有 `ended`，异常保留 `abnormal` 或明确失败。失败后是否继续沿用既有策略。
- 兼容严格协议：扩展字段仅在双方协商后发送，未协商时保留旧帧，主控仅对已知异常 `task_done` 的固定状态及耗时后缀做精确映射。未知异常返回通用异常码，不解析任意日志，不对外返回路径、启动参数、错误原文或凭据。
- `Headline`、主控日志、任务通知和汇总按同一结果显示“已跳过：任务（脚本不存在）”或“失败/异常结束”，不再输出该任务“已完成”。保留真实的后续任务成功。核对脚本缺失时代理整轮 `terminalOutcome` 与异常标记，不能把只有跳过或含启动失败的执行呈现为全成功。
- `ObserveQueueProgress` 对齐通道、代次、命令及冻结任务序号，按事件序号去重。`QueueTaskReceipt` 增加可选原因字段；在阶段转换和任务结束时落盘，不每秒写，拒绝晚到进度覆盖终态。`ConditionalReceipt` 和 `UpdateConditionalReceipt` 同时返回/保存 `tasks[]` 的 `task_id / project_id / stage / current_phase / reason_code / reason / elapsed_seconds`。主控重启后保留已知任务结果；历史缺失证据保持 `unknown`，不靠日志猜写旧记录。

## 五、验证与验收

1. `ConditionalQueueChecks/ConditionalQueueCases.cs`：复现旧格式已发送且接收、四条未知任务、重启、取消无效、预留受阻；验证人工结案后重启可查、不重发、同号幂等、异号重新预检。覆盖未派发、错误 Owner/ID、双通道部分结案、并发写、迟到事件、审计保留和存储失败。
2. `AgentWindowChecks`、Rust 代理及模拟连接：活动命令、其他命令、脚本/子进程存活、PID 复用、采样失败、租约占用、未释放、断线换代、权限撤销、令牌失效和用户取消一律不解锁；无任何启动、停止或输入副作用。
3. `RunnerMemoryChecks` 和 Rust runner：不存在的测试路径、拒绝访问、启动失败、正常后续任务、同名任务、旧代理兼容。检查 UI 日志不再误报，运行中、终态和重启后的 MCP 任务原因一致，脱敏且不覆盖原事件。
4. 更新条件队列、MCP 接入指南、代理协议与测试版更新日志。本地只做静态解析、JSON 样例及差异检查；所有编译、测试和打包走 GitHub Actions。用隔离回执库及模拟代理做正向结案，现场仅只读查询。真实结案、提交推送和安装另按用户授权执行。
