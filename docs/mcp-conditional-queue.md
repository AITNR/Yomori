# MCP 条件队列 · Tonkic fork 实施计划

目标：按已审阅的目标通道和固定任务启动，不靠全局空闲或模糊名称判断上一轮运行。该能力默认关闭。

## 当前执行契约

以 [外部 Agent 接入指南](mcp-agent-integration.md) 为准。原有整队与双通道组仍可用。新增单通道 `snapshot_selected`、`start_selected`；传入 `task_ids` 的动作只能是 `snapshot_selected`。复用在线代理，条件运行不触发 UU 修正、切回主控、关机或自动退出，独立连接遗留的修正等待或运行中需重新预检。快照同时返回旧 `blocker` 和详细 `blockers`，展示信息在 `task_details`，不可替代执行摘要。旧快照升级后重新获取。

## 第一阶段范围（历史设计）

- 在独立单工具提供 snapshot、start、receipt、cancel。沿用回环 MCP，必须启用 MCP 控制，仅在已配置令牌时要求 Bearer。只允许已有在线 Rust 代理的本机副会话；拒绝未就绪、范围不完整、排程跳过、主会话运行以及关机、自动切回和非 Keep 收尾。易变脚本版本、专用设置、非 Keep 收尾和无人值守实机验收另做。
- 在主控 UI dispatcher 内核对完整有序快照，包括启用的脚本、完整收尾和运行策略；稳定任务 ID 保存在配置中。预检不自动修复或连接。通过校验才克隆运行配置并进入现有执行器；同轮普通、单通道和设置页启动不得添入额外任务。
- 同一个 dispatch 边界在首次写指令前持久化回执，含库代次、操作号、运行号及批准摘要；相同操作只能查原结果。取消先于启动时持久登记不派发；已经派发则调用现有停止并等待对应命令终态。重启不重放，缺少 ACK 或运行证据时保持未决。不得将队列全局空闲冒充某个运行结束。
- 接入点：YomoriMcpServer.DispatchToolAsync、MainViewModel.Start / StartScopeAsync / ConnectAndRunAsync、RdpChannelPlanner.Plan、StartCore / RunChannelAsync、ReportSessionCompletion / FinishRunPart；旁路 Finish 使用冻结的 Keep 策略。持久回执独立纯逻辑，可不运行 WinUI 单测。

## 验收

覆盖插入/删除/重排/参数变化、取消先于派发、响应丢失、同号异请求、控制器回执库换代、状态错配、重启未决，以及一次用真实 Windows 二进制通过回环 MCP 的联调。如真实代理无法校验是否已经接单，界面与回执明确报未决，不自动清除。


## 联调使用

默认关闭。在「设置 → 开发者」启用「本机 AI 接入（MCP）」「允许控制」和「允许 AI 按通道启动任务」。兼容 `YOMORI_CONDITIONAL_QUEUE=1` 强制开启；移除后重启恢复界面设置。关闭队列后不再列出工具，仍可按已有操作号调用 receipt/cancel，不能启动新任务。默认本机免令牌，显式配置 `YOMORI_MCP_TOKEN` 后必须通过 Authorization: Bearer 发送，不把令牌写入命令记录或文档。工具名 yomori_conditional_queue，使用 action=snapshot/start/receipt/cancel；start 必须带快照版本、主控身份、Finish 摘要、按序任务清单与新操作号。prepare 为缺少标识的任务保存 ID，不启用或执行任务。单通道入口只运行一条已批准的本机通道。可选双通道组需要两条分别验证的 Windows 子会话并绑定各自的回执，不能视为全局启动或自动重试。任一快照 executable=false 时不发启动。

终态只表示对应代理报告的本轮结束，不表示目标应用已达到预期状态。取消已下发任务时仍需该命令终态；若主控重启时旧操作未决，先核对副会话和对应脚本/命令，不能删日志或按新操作号重跑。当前未实现代理端跨重启的终态恢复。

- 每日编排走独立入口。有未确认的受管回执时，界面不会占用日期或把任务追加到受管队列。
