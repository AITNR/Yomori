# Skydive 融入模块化架构：四层九域接入计划

> **历史集成记录**。以下状态指当时工作树，不是当前合并或交付状态。现在从[会话授权](../llmdoc/skydive/session.mdx)、[共享占用](../llmdoc/skydive/ownership.mdx)、[媒体](../llmdoc/skydive/media.mdx)和[回执核验](../llmdoc/skydive/input-evidence.mdx)进入；分支及交付状态另按 Git 与 CI 查询。

状态：已确认，架构工作树已完成 S1–S5 本地实施及非编译回归。合并未提交，云端构建及真机验收待授权。下文基线和预演为实施前记录。提交、推送、云端构建和设备操作分别授权。

## 1. 决策与范围

建议增加第九个业务域 **AI 操控（Skydive）**。四层仍是调用入口 → 业务（Application + Domain）→ 能力接口 → 适配实现。沿用 App → Core 的单向引用，不增加工程、服务、执行进程、事件总线或任务账本。

判断依据是生命周期而不是代码量：副会话可以一直共享而暂时没有指令；指令结束不等于共享结束；停止共享时可能还在等待输入释放证据。它既能在没有脚本批次时使用，也能与独立通道的任务并行。普通桌面显示并不需要 AI 账户、委派确认或多轮指令，因此不能让 RDP 或脚本队列持有这套状态。

具体例子：A 正被本机 Skydive 控制，日历同时准备 A、B。A（含同一副会话的别名）按现有忙碌规则处理，B 照常预检和派发；B 结束不停止 A，也不能自动关机打断 A。若 A 仅在只读预览，则按已有规则撤销预览让位，而不是一概禁止任务。

范围为已合入主线的产品功能及必要接线。保留五种桌面模式、键盘与失焦释放、设置问号 250 ms、原配置和日历格式、现有 Rust 代理、媒体进程与原生组件。不扩展权限、会话数量、支持的桌面模式或外部调用能力，不顺带改其他性能与功能。

## 2. 基线与预演

| 对象 | 核对结果 |
| --- | --- |
| 实施目标 | `codex/modular-architecture-20261228`，本地 `4b508078d99c6f67f6ba287625e581e9744e08cd`，保留 `ae9657a` 和 `4b50807`；远端架构分支 `497a4e80496fde067b3c0544bf21aeeaba419de2` |
| 功能来源 | `origin/main` 的 PR #49 合并提交 `dc2c2b438d7dce544b71de065ffd9eba2abebd62`，功能父提交 `6ea3b72eb9225bd12868514c87119ef9fa91342b`。不从有其他改动的 `feat/48-skydive-channel` 主工作树复制 |
| 共同祖先 | `6d5a2f8e567779518347ba2132ea25da3d21c420`，左右独有 26 / 72 个提交 |
| 只读预演 | `git merge-tree --write-tree --name-only --no-messages HEAD origin/main` 返回 1，预演树 `ad4e85c81256ed3c16e0d3cf4c1d55c1190e9688`。双方改过 41 个同路径文件，12 个冲突，29 个可自动合并；不是可交付版本 |

下文 App 路径相对 `winui3/src/Yomori.App/`。12 个冲突逐项处理，不整文件选任一方：

| 文件 | 合并策略 |
| --- | --- |
| `ViewModels/MainViewModel.CalendarDispatch.cs` | 预演树同时存在新旧文件。保持旧文件删除，把 `BeforeChannelWork` 和逐目标 `Allows` 语义移至 `Application/Scheduling/CalendarDispatch.cs`，不保留第二套派发 |
| `ViewModels/MainViewModel.DailyOrchestration.cs`、`ViewModels/MainViewModel.McpConfiguration.cs`、`ViewModels/MainViewModel.cs` | 接入旧日计划、MCP、批量/单通道/设置启动、实际写出及关机/退出保护。沿用 `RunSessionOwner`、`McpRunPort`、`AgentPreflight`，不恢复旧 VM 启动器 |
| `Services/RdpChannelSession.cs` | 兼容脚本输入占用 `InputOwner`、网关和端点租约、等待 ACK 停止与日历失败记录。所有权分别释放，不能互相替代 |
| `Services/YomoriMcpServer.cs` | 保留架构端口、主线批量输入协议、工具发现、原监听器身份及撤权；不得恢复 `_vm` |
| `Views/MstscaxCaptureView.xaml.cs`、`Views/RdpChannelWindow.cs`、`Views/RdpFullScreenCoordinator.cs`、`Views/SettingsPage.xaml.cs` | 合并自动化输入限制、页面契约、全屏原客户端身份、按键释放、设置开关和保存失败回拨 |
| `winui3/CHANGELOG.md`、`winui3/docs/agent-protocol.md` | 保留两侧有效说明，协议以实际实现为准。测试版日志只记录用户可见行为 |

自动合并与单边新增也要复核。预演中 `YomoriMcpServer.Input.cs`、`YomoriMcpServer.Skydive.cs` 仍读 `_vm`，后者还调 `App.MainWindow`；`YomoriMcpServer.Activation.cs` 和 `CodexSessionCoordinator.cs` 调 `MainViewModel.SharingTarget`，`Views/RdpView.InputProbe.cs` 直接读 `App.ViewModel`。新顶栏、设置与多画面分部类用 `VM.CodexSessions` 等，架构侧 `VM` 已是页面接口。直接合并文本不能解决这些依赖。

## 3. 唯一所有者和数据流

| 业务域 | 拥有的决定和接点 |
| --- | --- |
| **AI 操控** | 以 `Services/CodexSessionCoordinator.cs` 为起点演进为 `Application/Skydive/` 的唯一会话协调器。收回 `MainWindow.SkydiveHeader.cs` 的会话代次、目标、顶栏所有权和操控状态，及 `MainWindow.SkyAgent.cs` 的外部选择、去重、过期和撤销。`SkyRunControl` 仍管当前连接内的轮次、指令和语音；不另建镜像会话 |
| 远程桌面 | 拥有 RDP 客户端、窗口、GPU 源、人工输入与 F9。`SurfaceCapabilities`、`McpDesktopPort` 提供现有目标和输入限制；不判断 AI 任务是否成功 |
| 执行环境 | 提供已连接代理、WTS、目标代次和能力证明。将 `MainViewModel.Codex.cs` 的 `SharingTarget`、`WorkTarget`、`CodexTargetFor` 分成只读事实适配和资格判断，不因查询创建网关、连接、修复或注销 |
| 任务执行 | `RunSessionOwner`、`RunBatch` 是脚本唯一登记与结算方。使用共用目标占用接口；Skydive 不注册成脚本会话，不计入脚本完成通知 |
| 计划调度 | `CalendarDispatch` 和旧日计划在预检前按目标申请占用，复核后仍由原 `CalendarStore` 认领；忙碌不产生第二次派发或额外账本 |
| 应用管理 | 保存 `SkydiveConfig`、总锁和偏好；负责退出、关机、设置和凭据适配。不得持久化实时同意、窗口引用、会话、帧或对话 |
| 日志与反馈 | 只消费脱敏状态、停止原因及诊断类别；不由 `RunLogFeedback` 推断操控结果，不把指令、语音或视频送入脚本日志 |
| 任务管理、脚本管理 | 两域不新增 Skydive 任务类型、队列、安装器或脚本预设，保持既有编辑和安装边界 |

**跨域共享的是目标占用能力，不是 AI 会话。** 复用 `CodexObservationGuard` 与 `ChannelControlCoordinator` 的同一把锁、唯一观察者和写者集合。提取窄接口（拟 `IChannelControlAccess`）供脚本、日历、普通 MCP、AI、人工和相对鼠标调用；按实际能力分离查询和申请。保留通道 ID、同一服务对象、本机 WTS、同一本机账户的别名判断；不把远端同名账户当本机目标。不另建互斥表，不用全局 `IsRunning` 代替逐目标判断。锁内不执行 UI 回调或网络等待。

- **入口**：`App.xaml.cs` 组装单实例和窄端口。顶栏、设置、多画面只读快照、发命令、提供选窗/明确确认、草稿版本、可见性和发回 UI 线程的能力；不允许页面写 `HeaderOwns`。外部 HTTP 处理经专用委派端口进入同一实例，不由 MCP 调窗口或直接启动媒体。设置预览和顶栏不能各建协调器。
- **业务**：在 `winui3/src/Yomori.Core/Domain/Skydive/` 放不依赖 WinUI、HWND、网络或 GPU 的授权范围、指令结果与新帧证据判定。`Application/Skydive/` 持有会话和委派状态，沿用 `ExecuteAsync → PreviewAsync → DriveAsync/TestAsync → StopAsync/ReleaseAsync` 的实际时序。分离共享存续、当前轮次、输入持有、释放未决，不用单个 Busy 标志替代。所有异步返回、定时器和 UI 回调先核对原会话、目标和代次。
- **实时数据**：`WindowGpuCapture` / `DirectFrameSlot` → `SkydiveLive` → `YomoriSkydive.dll` / `yomori-skydive.exe`，语音由 `SkydiveMicrophone` 和现有语音通道处理。保留 `CodexAppServerClient`、`CodexRpc`、`SkydiveBackend` 的登录、工作区和信令适配。业务只收状态、授权、回执和证据摘要，不通过 VM 转发逐帧纹理、音频或键鼠数据。
- **输入**：保留 `SkydiveCommands`、`SkyCommandGroup`、`BoundControlExecutor`、`UnifiedInputSession` 和 Rust 代理的真实执行链；`SkyTestRun` 专用探针与普通操控只复用应有的回执检查，不共享授权。纯判定迁到 Core 后删掉原地重复判断，不复制执行器。
- **设置适配**：主线 `Views/SettingsPage.Skydive.cs` 的 `TrySaveToggle` 和 `VM.TrySaveEdit` 不可直接沿用。改为设置命令返回保存结果，页面只同步开关和提示。`SettingsPage.xaml.cs` 卸载时同时保留架构分支的加载代次、待处理命令、计时器清理和主线 `LeaveSkydive()`，不得误停顶栏持有的会话。

## 4. 不可改变的行为

1. **资格与授权**：总开关、普通控制、外部委派、语音缺省均关闭，保留显式设置。控制只用已连接且符合主线条件的本机 Direct GPU 副会话；检查唯一通道、非主控 WTS、客户端及原生会话、桥与 LUID、服务对象、连接代次、捕获 epoch、弹出/F9、总锁和别名占用。`CodexTarget.Current/Verify` 及真实写出前的目标复验都保留。账户、来源、配置、权限变化按原规则失效；不能自动换目标。
2. **共享与控制分离**：`TryObserve` 只预览，`TryControl` 必须再次授权。单窗不扩为整屏；本机顶栏显式选择的副会话整屏才可进入 `desktopControl`。整屏发布不赋予任意前台输入权；无有效绑定时只看，切换后按新绑定和新帧重核。主控失焦不取消本机普通共享，但仍释放人工按键；外部委派和探针按各自规则撤权。普通画面锁与禁止全部输入不同，保留人工接管、F8、F9、断线和退出语义。
3. **外部委派**：`yomori_skydive` 发现与调用均核对令牌、原监听器、总开关、控制及外部开关。目标与调用者、配置引用和有效期绑定；`start` 只产生本机待确认请求，确认前不发送视频或任务。保留请求去重、心跳、本人暂停优先、交还、断开撤权、禁用外部语音和外部更严格的空闲限制。不得向外部开放本机专属整屏权限。普通 `yomori_input` 使用主线 `McpInputBatch` 契约及迁移错误，不恢复旧单步后门，不借用 AI 授权；任务 MCP 的 `started` 和 `isRunning` 语义不变。
4. **回执与恢复**：提交、部分投递、释放回执、合格的新发布帧、实际画面效果分别处理。保留 `SkySampleGate.PublishedEvidence` 的绑定条件、非采样帧和 `ticks > floor`；`BoundControlExecutor.CanSample` 禁止在持有、保留或结果未决时盲目重采。停止返回、持有归零、生成报告都不是实际效果证明。未知不重发，恢复连接不重放旧文本或自动开麦。保留 `SkyPendingMarker` 96 字节格式；异常恢复须完整非空 WTS 枚举证明旧会话已不存在，不能靠断线或手删标记解锁。采集/媒体清理未确认时继续阻止新会话，与输入未决分开。
5. **保存与隐私**：`OnSkydiveEnabledToggled`、`SaveSkyConfig`、`SetControlLock` 经现有 `ConfigSaveCoordinator.TrySaveEdit`，保留副本、原引用和原 `syncStartup` 语义。关闭或锁定先撤销，保存失败回拨配置与界面但不复活旧授权。日志仅固定类别、关联号和必要数字码，不记录令牌、账户、设备、窗口标题、路径、正文、搜索、按键、坐标或媒体，新增异常分支纳入 `FailureLog` 门禁。

## 5. 实施顺序（确认后）

每一步先固定真实入口的成功与失败行为，再迁移、撤下旧决策并复测；仅替换外部能力。以下阶段是实施顺序，不是各自新增一套服务。

1. **S1 基线与兼容**：重新抓取并核对 SHA、祖先和工作树，若主线移动则单列增量，不夹带其他需求。以架构分支为接收方，保留两侧历史，在隔离的融合工作区按上述清单处理主线变更。先补预演发现的依赖、协议和默认测试入口检查，未解决冲突不作为可运行版本；不自动创建合并提交。
2. **S2 目标占用与任务**：接通 `RunSessionOwner.StartCheckedAsync/StartScopeAsync/StartSettingsChannel`、`McpTaskStart.Start` 和 `McpRunPort.Append`。在形成受理结果前筛掉忙碌目标，保留 `SkippedChannelPlan`、本机任务和独立通道；全部被拒不得回复已启动。`CalendarDispatch.StartCalendarSlotAsync` 在 `CheckCalendarTargetAsync` 前按目标筛选，旧日计划同步处理。等待前后复核原对象、停止代次、日历修订及占用；保留 `AgentPreflight` 的本机交互和远端只读规则。
3. **S3 写出与收尾**：预检期临时占用不能替代运行期占用。`RunChannelCoreAsync` 在写出前取得并绑定该会话的 `InputOwner`，避免准入与写出间隙；与 `CanWrite`、`AuthorizeRemote` 单次许可、日历令牌、条件网关代次及停止复核共同生效。未移交即失败时释放临时租约；已移交由原 `RunBatch.TryCompleteAndRetire → TryComplete → MarkCompletionReported` 仅释放一次，保留 `RunLifecycle.CompletePart` 的端点和日历清理。等待 ACK 停止、仅停脚本、明确升级和失败记录重试不提前让出目标。自动退出、关机及延迟回调重新核对共享所有权。
4. **S4 会话、设置与窗口**：按第 3 节迁移真实协调器、顶栏与设置预览、语音和外部请求状态；注入目标、媒体、时钟、UI 确认及配置能力。保留 `RdpChannelWindow`、`RdpFullScreenCoordinator`、`RdpView` 的原客户端身份和失焦释放；`MstscaxCaptureView`、`RdpSurfaceCell`、多画面、探针统一使用窄契约。设置开关和帮助提示分别回归。
5. **S5 MCP 与构建收口**：在 `App.xaml.cs` 接线委派和桌面端口，`YomoriMcpServer` 全链传递 `acceptedBy`，核对 `Input`、`Activation`、`Frames`、`WindowPublisher`、紧急停止和既有脚本端口。同步 `AgentProtocol.cs`、`AgentSessionServer.cs`、`agent-rs/src/{proto,session,desktop,sky_*,window_input}.rs`，检查原生互操作和协议文档。复核工作流、工程引用、打包及日志门禁，清除旧 VM 和重复调度路径。

## 6. 验收与停止条件
- **交付物核验**：预演树 `build.yml` 对 Skydive 三件套的显式哈希检查在 `dist/app`。扩展 `winui3/tools/verify_modular_artifacts.ps1` 和打包回归，在保留 Core 与依赖清单校验的同时，分别核对安装后目录及绿色版 ZIP 中的收发器、原生 DLL 和许可证清单与 `dist/app` 一致，拒绝缺失、重复或哈希不符。另核对 `window-input-probe` 归档与代理构建时绑定的 `YOMORI_SKY_TARGET_SHA256` 一致，探针不作为主程序载荷。

- **本地非编译**：核对差异、冲突残留、XML、Roslyn 语法、生产源码链接和重复项；运行 `test_modular_*.py`、`verify_tasks_script_settings.py`、`verify_packaging.py` 及相关 CI 脚本检查。扩展入口和反例断言：Views/MCP 不直连主 VM，Application 不依赖 WinUI；一套会话、一个目标占用表、一条日历派发路径。门禁按行为而非旧文件数验收。
- **真实用例**：`RunnerMemoryChecks` 保留 `RunSessionOwnerChecks`、`SkydiveConfigChecks`、`SkyAgentLoopbackChecks`，改为链接生产用例并替换外部能力，不以测试版窗口重演业务。覆盖同目标别名冲突、只读让位、独立通道并行、抢占/锁定时停止、等待 ACK、旧回调、部分投递、释放未决、取消授权、重复请求、监听器替换、保存失败和隐私。`CalendarV2Checks` 验证调度与代次；实际派发和占用用例放在已链接 `CalendarDispatch` 的工程。保留 `DiagnosticChecks`、`AgentWindowChecks` 的身份、探针、帧证据、语音和输入协议检查。
- **仅 GitHub Actions 编译**：授权后按确切 SHA 使用 `.github/workflows/verify-shared-rdp-rollout.yml` 核对模块化和日历验证，再跟踪 `build.yml`、`ci_parallel.py`、`ci_checks.ps1` 的 WinUI、日志覆盖、行为测试、Rust 与原生构建。检查 `skydive-rs` 离线协议、`skydive_encoder_smoke.py`、`skydive_sandbox_smoke.py`、配套测试窗、`Yomori.App.csproj` 的组件哈希元数据与成包的 `yomori-skydive.exe`、`YomoriSkydive.dll`、`Skydive-NOTICES.txt`；核对运行 ID、headSha、作业和归档。允许缺硬件的云端编码检查不等同于真机验证。
- **另行授权的真机验收**：先核对安装路径、主程序与代理版本、目标及未决状态。验证五种桌面模式、全屏切换与失焦释放、250 ms 帮助提示；在明确允许的副会话验证单窗/整屏、切换、语音、暂停、本人停止、外部确认及撤权，同时对照脚本/UI/MCP/日历与自动收尾。核对实际像素、帧序号、输入效果和释放，不仅看日志或心跳。
- **停止与回退**：错目标、越权、重复写入/结算、旧回调污染新会话、回拨丢编辑、清理未确认或必须改变主线协议时停止相关步骤。隔离未决目标，保留诊断和标记；只撤回本次对应改动，不重置其他工作树，不切换运行中批次，不自动重连、注销或重放。

## 7. 实施记录与验证边界

- 接收方 `4b50807`，合入 `dc2c2b4`，保留 `ae9657a` 和 R17–R22。12 处文本冲突已解决，旧 `MainViewModel.CalendarDispatch.cs` 仍删除。合并尚未提交；索引、后续修改及新文件共同组成当前实现，不能只按暂存区构建或提交。
- 任务和日历通过 `IChannelControlAccess` 取得预检占用，`ChannelAdmission.Filter` 保留独立任务。真实写出前再次核对授权、占用、原命令及会话；`RdpChannelSession.TryAttachInputOwner` 移交租约，`MarkCompletionReported` 负责释放。原脚本账本、停止与日历认领路径仍是唯一入口。
- `ControlPolicy` 承担授权范围、连续回执和帧证据规则。`SkyTargetSelection` 从 `ISkyTargetFacts` 读取现有资源，`App.xaml.cs` 将 `SkyMediaPort` 注入唯一会话协调器。顶栏、设置和外部委派共享会话，`SkyDelegation` 持有外部选择、监听器代次、去重及心跳。MCP 通过 `McpSkyPort` 调用，不再调用主窗口；`yomori_input` 仍走独立的批量输入协议。
- 打包工作流先运行 `verify_skydive_payloads.ps1`，再对真实安装目录和绿色 ZIP 逐件核对 Core、依赖清单与 Skydive 三件套。测试窗单独归档，上传前核对代理构建所用哈希。未改动主线收发器、原生编码器或共享输入命令实现。
- 独立审查返回部分报告，已按源码核实可见的四项问题。`yomori_stop` 在解析目标的同一次 UI 调用内按监听器、原代理及采集代次取得停止占用，条件发送 `release_all`，不跨连接重试。普通输入以每次隔离的独立凭证消费空闲证明，别名不可代为解除，旧证明不再清除后续隔离。
- 受控采集回包在取消检查前移交本轮绑定。若本地验证、显存预算或设备创建失败，按原连接与绑定关闭采集，最后释放本地名额；关闭未确认沿用清理隔离。首次队列预检按通道撤销待启动目标，提示及修复前筛掉撤销项，保留其他通道与本机任务。指定通道的停止结果来自原宿主或账本，未命中或写出被拒绝不报成功。
- 新增四项源码检查在修复前均失败，修复后受影响专项 147/147 通过。新增 C# 用例覆盖代理重连、旧采集代次、取消后迟到绑定、旧空闲证明、预检期间撤销、混合计划和拒绝写出停止指令；须在云端实际执行。显存不足和 D3D 设备创建失败的真实清理仍需设备验证。
- 本地非编译检查：模块化 460/460、设置 19/19、模块化打包 7/7、并行 CI 脚本 8/8、打包静态检查通过。临时目录及 ZIP 24 项正反例通过，不是真实安装包。Roslyn 仅解析 117 个改动 C# 文件，语法错误 0；25 个 XAML、11 个测试工程源码链接、389 个页面签名、3 份工作流及 7 段相关 PowerShell 解析或核对通过。
- `RunnerMemoryChecks` 新增控制占用、别名拒绝、撤权后解锁、等待 ACK 停止与释放检查；HTTP 回环夹具链接真实 `SkyDelegation`。这些 C# 用例与 WinUI、Rust、原生构建、日志覆盖率和实际成包仍须在授权的 GitHub Actions 运行中核对。未启动应用或对设备发送输入。
