# #48 / #49 · 外部 Agent 调度 Skydive 与副会话统一输入

状态：已确认实施范围，开发中。基线为 [PR #49](https://github.com/AITNR/Yomori/pull/49) `53e4b0a74696bb427d4b147372c3866c5183da02`（dev.516），包含 `main@6d5a2f8`。本文件描述拟议行为，不是已交付功能。下文 C# 路径相对 `winui3/src/Yomori.App/`，Rust 代理路径相对 `winui3/agent-rs/src/`。

## 1. 本轮目标与授权边界

外部 Agent 管理计划、进度与异常，Skydive 负责实时视觉决策，Yomori 在已确认的副会话内执行并验证。悬浮岛和 MCP 共用同一会话状态，不创建两个执行循环。保留文字、点击式原生语音、暂停/继续、F8、专用登录和 10 FPS 推流目标；不另建聊天客户端、不恢复旧视觉模型回合。先交付外部 Agent 路径，独立内置模型大脑按前次范围留到后续。

**本轮已确认两项对旧方案的变更**：① 在用户主动选定「整个副会话桌面」且完成本轮本地预览和授权后，允许分享这一副会话的桌面，不能由窗口模式自动扩大；② 允许给新控制目标使用该副会话自己的已验证 Rust 代理执行受限输入，代替过去只允许测试窗 FreeRDP 的策略。仅在能力协商和释放保护通过时启用。保留原配套窗 FreeRDP 回归，失败后不自动切换执行器。禁止主控桌面/其他会话采集和输入、全局自动激活、剪贴板代填、绕过系统或游戏保护；既有人工 F9 不转作模型输入源。

本次代码交付仅限 `feat/48-skydive-channel`。不合入 `main`，不正式发布，不变更外部 `rdp-runtime`，不自动安装、重连、开麦、传真实画面或操作账号。新增能力默认关闭，确认开发不等于批准真实目标或真实费用。唯一同类参考为 [MARYCOMPLEX/OpenDive 固定提交](https://github.com/MARYCOMPLEX/OpenDive/tree/a5ab2084ee5e2ef029bcac5bb662a683be9431a6)，继续保留来源及许可。

## 2. 已核对的起点

- `Views/MainWindow.SkydiveHeader.cs::DriveRestriction/DriveCurrent` 同时要求专用窗口与输入解锁；`ViewModels/MainViewModel.Codex.cs::CodexTargetFor` 排除任务、弹出画面和人工相对模式冲突。`Services/CodexSessionCoordinator.cs::CanDrive/DriveAsync`、`SkydiveLive.cs::RunAsync`、`SkydiveCommands.cs::Authorize`、`FreeRdpChannelInput.cs` 还依赖画面码、固定中央位置与受限步骤。只删除界面筛选既不能实现通用控制，也会误导用户。
- `YomoriMcpServer.cs::InputAsync` 已提供通道级绝对输入与 `move_relative`；不能证明哪一窗口消费了事件。`AgentSessionServer.cs::WindowInputAsync/ValidateClick` 与 `window_input.rs::InputState` 已有窗口绑定、5 秒租约、停止代次和部分回执；公开工具集合并未暴露完整窗口租约输入。`window_gpu_v2.rs` 的 `sky-video-v1` 属于观察绑定，不能直接换成控制凭据。
- `RelativeMouseController` 的人工路径使用本机原始输入，`SendRelativeMouse` 只有本地写入结果。`desktop.rs::run_relative_move` 有分段执行逻辑；`session.rs` 会在窗口租约占用时拒绝旧桌面输入。新路径必须在同一授权和租约内部执行，而非临时释放租约转调旧接口。
- `SkydiveLive` 按 100 ms 节奏发送，原生 `encoder.cpp` 以 10 FPS、最长边 1280 编码。MCP 帧流上限与之独立。参考项目默认 8 FPS；视频发送频率不等于模型决策频率。

## 3. 实施批次和数据流

### A. 控制权与锁

新增进程内 `ChannelControlCoordinator`，逐步接管 `CodexObservationGuard.TryControl/BeginWrite/BeginManual` 的写入仲裁。以 Windows 会话、实际账户、代理对象与连接代次匹配通道别名；避免单纯按通道名称加锁。参与方包括悬浮岛、外部 Agent、普通 MCP 输入、人工输入、F9、单通道任务、批量和日历任务。批量任务保持只跳过冲突目标，暂停期间不允许别的写入者悄悄接管后原任务自动恢复。

- `Models/RdpChannel.cs::InputLocked` 保留为人工画面防误触；旧配置不因升级取得 AI 权限。`MainViewModel.cs::IsSurfaceInputLocked/SetSurfaceInputLocked` 和两种画面宿主分别处理人工锁、临时布局锁及新增「禁止本通道全部控制输入」。总锁优先；断开、F8、停止、释放操作始终可用。明确说明总锁不能阻止 Windows 外部程序自行产生的输入，任务运行时不能伪称已停止独立脚本。
- AI 授权仅驻内存，绑定目标、应用范围、来源、允许动作、账号/工作区、模型、通道连接代次、会话编号、到期时间及本轮预算。外部请求先进入本机待确认，不得自行解锁或使用既有麦克风许可。启用授权前明确展示“人工输入已锁但本轮允许 AI 操作”。旧行为兼容：未显式允许时锁定即阻断。撤销先推进代次、停发与停采，再等待释放。
- 统一状态：空闲 → 本地预览 → 待确认 → 连接中 → 运行 → 暂停/等待人工 → 清理 → 已完成/已取消/失败/结果不确定。每个动作带会话代次、模式代次、请求 ID、所属帧和时间预算；过期、重复、换窗、被接管或清理未确认时拒绝。保留同一专用账号仅一个活动 Skydive 目标。

### B. 两种目标与显存画面

把 `WindowGpuCapture`、`CodexTarget` 与 `CodexWindow` 适配为有类型的 `Window`、`SessionDesktop` 两种目标。`MainWindow.SkydiveHeader.cs::ListDriveWindowsAsync` 按通道显示桌面及合格应用；受限目标标原因。桌面模式与窗口模式分别预览并授权，不以选中 `explorer.exe` 代替整个桌面。保留 `WindowInputProbe.exe --drive` 独立测试入口，不把测试指令和随机码施加给普通窗口。

- 窗口：绑定实际窗口引用、进程创建时间、窗口寿命、客户区、DPI、前台状态和显卡 LUID。获取控制帧必须单独协商并确认直连窗口绑定，复用 `FrameReplyValidation`、`AgentSessionServer.CaptureGpuAsync` 和 `window_gpu_v2.rs`，视频与控制帧校验同一窗口寿命。不允许只读观察票据执行输入。目标消失、被遮挡或失焦时暂停/停止，不切桌面补救。
- 桌面：从 `DirectGpuBridge` 与现有桌面快照的代次和显卡校验抽取只读、独立的 GPU 帧副本交给现有 H.264 编码器；不能抢占预览纹理读者、退回主屏截图或经 MCP HTTP 循环抓 PNG。首版仅开放能证明采集范围等于输入桌面的单显示器副会话；多屏映射不完整、锁屏、安全桌面、分辨率变化、代理重连即停止。切换前台应用须符合用户本轮确认的应用范围，未知弹窗、凭据、付款、提权和安全检查交还本人。桌面授权须提示可见通知等隐私风险。
- 保留 `SkydiveEngine.ExchangeAsync` 及 `SkydiveLive` 的身份、工作区、音频方向与过期校验。分离帧生产和命令执行，视频仅保留最新有效帧并及时归还 GPU 槽；串行执行队列有界，不靠排队提高 FPS。每次指令关联先前展示的可验证场景；无可用帧关联时不得用“最近一次写入”冒充服务已看到目标。缺证据的动作只预览或要求确认。

### C. 统一输入与可靠释放

新增 `ControlAction`、`ControlReceipt`、`IControlExecutor`。`YomoriMcpServer.InputAsync`、Skydive 执行器及人工接管共用底层策略、所有权与停止机制，不从 Skydive 回调本机 HTTP，也不向模型开放通用 MCP 路由。保留现有公开工具兼容性，不能让一个控制者同时通过另一入口写入。`Services/AgentProtocol.cs`、`AgentSessionServer.WindowInputAsync`、`agent-rs/src/proto.rs`、`session.rs`、`window_input.rs`、`desktop.rs` 协商新版能力；旧代理可以继续旧人工功能，但缺能力时明确拒绝新模式。

1. 先实现单步绝对移动、点击、滚动、按键，再实现有界拖拽、组合键、短时保持与相对位移。仅允许显式授权的动作集合；高风险系统快捷键和越权输入拒绝。客户端像素按编码实际裁剪、缩放和客户区物理原点映射，越界拒绝。桌面动作同样要求专用租约、目标会话、前台及代次，不能直接透传无租约旧命令。
2. 在代理租约内复用相对分段与按放跟踪，每段复查停止、代次、目标、按键及预算。最大持续时间短于剩余租期。释放使用本地计时与断线清理，不依赖下一条云端命令。超时、部分提交或丢回包仅清理、不重发，沿用未决阻断并绑定原会话；禁止手工删除保护标记。不能确认释放时阻止后续控制。
3. 回执分开报告未派发、已投递、已释放、已取得后续帧、效果已证实、结果未知。复用 `input_sequence`、`released_at_100ns`、`after_input_sequence` 的同源时间逻辑；帧时间必须严格晚于释放或移动，且关联同一租约。成功投递和像素变化都不是任务完成证明。只在对应命令契约满足时发送 `computer.command.results`，不因模型自述结算成功。

### D. 菜单与 3D 视角自动混合

目标范围只由用户选择；输入策略为自动混合、绝对、相对，不能借切换扩大权限。`SkydiveCommands.Ingest/Authorize` 拆为流式组装、动作解释、策略校验；`SkydiveLive` 按模式声明真实可用键和能力。保留测试窗分支。模型相对坐标、鼠标设备增量、视角偏差是三种不同量，禁止把普通点击机械改成转向。

- 新增 `InputModeResolver`。在副会话读取光标可见性、限位矩形、前台/捕获窗口与连续位置，结合最近操作、可见菜单、准星和目标应用配置。自动策略内部为 `Absolute / Relative / Transition / Unknown`。单一隐藏光标不能证明正在转视角；自绘光标、信号冲突或目标失效必须停发。模式切换先释放按住状态、清旧动作并推进模式代次，至少两张新帧一致后再确认，超时交还用户。
- 菜单使用绝对位置与命中复核。视角使用限幅、按应用独立的水平/垂直灵敏度和反转设置，短分段执行后观察实际镜头变化；方向错误、无进展或连续偏差扩大即停止。人工 F9 仍只接收本机鼠标，不与 AI 并发。10 FPS 保持不变，分别量测帧龄、指令到达、派发、松键和效果延迟，不承诺游戏必然接受合成输入。

### E. Agent 工具与生命周期

将 `HeaderOwns` 的界面归属与真实会话所有权分开。悬浮岛继续使用现有输入框、麦克风、播放/暂停、停止和 F8；配置放在「设置 → Skydive」。外部控制开关默认关闭，开启仍需要已有本机 MCP 鉴权和本轮界面授权，不改变 MCP 全局开关或自动创建凭据。`LocalMcpAccess` 现有无令牌回环模式不足以授权新控制：外部 Skydive 控制要求已配置令牌，并通过请求头认证，不接受 URL 携带新控制票据。已有 10 工具契约默认不变；显式启用后 `YomoriMcpServer.ToolDefinitions/DispatchToolAsync` 增加 `yomori_skydive`，同步工具发现及兼容测试。

| 操作 | 约束与结果 |
| --- | --- |
| `status / targets` | 只读能力、忙碌状态与短期目标引用；不返回窗口原文、账号、截图、句柄或凭证。 |
| `start` | 显式通道、目标、范围、任务、策略、请求 ID；先返回待确认。仅本机预览并确认后启动。重复请求返回同一操作，不重复计费或派发。 |
| `instruct` | 只允许同一授权任务内的修正。经 `SkydiveLive` 的串行写入器与 `skydive-rs/src/main.rs` 发送 `input.text.append`，绑定命令 ID、会话和代次。区分排队、已发送、服务确认、效果已验证。无确认不重放，变更目标重新申请。 |
| `progress / result` | 返回阶段、已确认步数、最后结果等级、错误类别、是否需要人工及单调事件游标。终态只结算一次，短期保留脱敏摘要，不存任务原文或媒体。 |
| `pause / resume / stop / handoff` | 停止优先，不排在普通动作后。暂停停麦停传，恢复需原授权、同目标、新帧且无未决动作，不自动开麦。交还后原控制者失效。MCP 关闭、授权撤销、调用方失联或租约过期时收尾。 |

外部 Agent 使用例：查询可用目标 → 请求限定窗口任务 → 本机确认 → 查看进度 → 追加一次修正 → 验证结果或交还。已有脚本与视觉任务串行交接，释放确认后才能换执行者。保留测试窗 5 步/90 秒和命令去重；普通目标初版同样使用有界预算，超限转人工，不隐式开新轮。账号令牌、原始语音、画面、任务、服务端消息和桌面隐私不进入日志。

## 4. 回归、真机验收和交付

1. A/B：`RunnerMemoryChecks` 检查旧配置、新默认与保存回滚；`AgentWindowChecks` 验证连接换代、会话别名、只读与控制隔离、同名窗口、分辨率变化和多通道争用。桌面与窗口均在独立本机副会话测试，不允许主控画面或跨范围回退。
2. C/D：Rust 模拟计时、失焦、断线、超时、释放失败和旧代理；`DiagnosticChecks` 覆盖命令解析、重复/过时帧、坐标与模式切换。扩展 `WindowInputProbe` 的离线测试场景（菜单 ⇄ 视角、自绘光标、遮挡、同名第二窗）。核对 100% / 150% DPI、新帧时序、真实事件、停止后零新增及按住归零。再由本人用无敏感内容的记事本和允许测试的本地 3D 场景分别验证，不能以协议成功代替游戏响应。
3. E：`winui3/tests/WindowInputProbe/check_http.py`、MCP 模拟客户端及端到端演练覆盖默认工具列表、认证、待确认、跨客户端抢占、过期票据、追加指令、急停、无重复启动/结算；回归既有声画、旧配置、#51 帧流、脚本与日历。不新增常驻外部推理服务。
4. 每个批次在隔离树审查差异、更新用户可见的 `winui3/CHANGELOG.md`、同步 `winui3/docs/window-mcp.md`、`agent-protocol.md`、`shared-frames.md` 和隐私说明。本地只做非编译检查；GitHub Actions 核对运行 ID、head SHA、测试合并 SHA、各作业和同构建产物摘要。以 PR #49 交付，不强推。每阶段报告“已实现、已回归、已实测、仍阻塞”，缺少实际环境、授权或支持能力时明确挂起对应验收，不将其标成完成。
