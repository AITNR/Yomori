# Yomori dev.38：接续 R1 的 R2–R4 实施计划

**状态：已确认，迁移记录见第 5 节。** 工作分支 `refactor/dev38-r2-r4`，从交接 R1 原提交接续。本文将交接包的 `dev38-r2-r4-plan.md` 和 `Yomori-4x8-Frontend.html` 落到现有调用路径。只在本分支开发、提交、推送和验证；不合并 main，不发布，不安装到维护者设备，不操作真实账户或会话。

## 1. 基线与接入结论

| 核对对象 | 结果与取舍 |
| --- | --- |
| `origin/test/shared-rdp-rollout/modular-phase2-20261228` | 远端实查和显式抓取均为 `6e0ed52faeb79ec4ad5c4a8791d1eefbf08eb370`，即交接指定的 dev.38。原跟踪引用 `b2123e8` 落后两次提交。`origin/main` 的 `6d5a2f8` 是其祖先，差 8 次提交。 |
| Skydive | `D:\yomori` 保持 `feat/48-skydive-channel@458d5c1`。与 dev.38 的共同祖先为 `e9ef2d7`，两侧独有提交数为 19 / 17；远端 Skydive `c281e71` 与 dev.38 为 64 / 8。原树 25 个已跟踪修改、35 个未跟踪条目，其中更新日志与 R1 同路径，不带入新树。 |
| `origin/codex/modular-architecture-20261228` | `a20a41b` 与 dev.38 在 `5d13cd0` 分叉，各有 1 / 7 次独有提交。另一侧的 Win 键与焦点修复不混入此轮。 |
| R1 | 随包浅仓库只用于核对差异；在完整仓库验证 bundle，原样引入 `7eac7ed61a23c7e1cb31ddf253ad076d06ac62e7`。唯一父提交是上述 dev.38，差异 8 个文件，含更新日志及回归。独立工作树 `D:\yomori\.worktrees\dev38-r2-r4`，不复制文件、不重复提交 R1。 |

[R1 计划](dev38-channel-removal-plan.md)对应的 `MainViewModel.RemoveChannelAsync` 已先调用 `ChannelRemovalPlan.Prepare`，等待 `PromptReassignAsync` 后在配置线程调用一次 `TryApplyTasks`。没有普通任务不弹改派框；有普通任务时取消、无窗口或选择无效不改派。确认时复核源、目标、相关队列、修订和忙碌状态，成功后才删除通道、释放相关资源、保存并刷新。保留本地、其他通道和保持未知三种选择。此路径不承诺跨文件、连接和 GPU 的原子回滚。

**已复验**：R1 相对父提交 `git diff --check` 通过；在新工作树运行 `python -B -m unittest discover -s winui3/tests -p "test_modular_*.py"`，430/430 通过。这是源码和离线检查，不是 C# 运行证明。确认后先对 R1 做仅产物云端验证，核对 `ChannelRemovalChecks.Run` 的取消、仅收尾、改派、重入和过期决策；未通过则先修复，不把基线故障归给 R2。

## 2. 依赖方向和责任边界

沿用[原模块化计划](yomori-modular-architecture-plan.md)与 dev.38 的 P1–P12。四层为**调用入口 → 业务领域 → 抽象能力接口 ← 具体适配实现**。WinUI、MCP、定时器并列，分别处理交互、权限和触发；执行回报只传事实。`App.xaml.cs` 负责组装。业务用例只收必要输入、返回只读结果，不访问页面、主 VM、应用单例或其他域内部状态。纯规则可进 `Yomori.Core`；依赖 App 模型的用例先放 `Yomori.App/Application`，不让 Core 反向引用 App。

| 业务域 | 本轮唯一责任及复用点 |
| --- | --- |
| 任务管理 | 旧队列行身份、有效变更和撤销；复用 `ApplyTaskToggles`、`TaskMoves` 与页面投影。 |
| 计划调度 | `CalendarCoordinator` / `CalendarStore` 保留时段占用和防重，只向执行域交付已获准集合。 |
| 脚本管理 | 保留预设、目录和日志适配选择；安装、更新与执行分离，P12 只读预检。 |
| 执行环境 | 通道目标及会话租约由 `ChannelSessionRegistry` 等现有宿主管理；代理在线与写入能力独立于桌面是否可见。 |
| 任务执行 | 负责选择、组批、发令、回执和结算；本机 `ScriptRunner` 与远端网关保持不同适配，不再增加执行器。 |
| 远程桌面 | 会话连接与画面挂载分开；窗口、输入、纹理及释放归显示适配器，不流经命令用例。 |
| 日志与反馈 | 原始归档、投影、历史、任务/通道/整轮通知保留原判据；日志或展示失败不重启任务。 |
| 应用管理 | 配置写入统一经过 `ConfigSaveCoordinator`，保留自动保存、退出冲刷和 MCP 权限设置。 |

不拆八个工程、不增加 HTTP 服务、不重画 WinUI，不改配置、日历文件、Rust 协议及渲染协议。按操作切换唯一生产路径；未迁移的入口明确保留，不以新增接口数或移动文件数验收。

## 3. 分批实施与验收

以下生产路径相对 `winui3/src/Yomori.App/`。各批先锁定现有行为，再改生产调用和对应测试，单独提交，验证通过后进入下一批。

### R2a · 旧队列任务开关

- **现状**：`Views/TasksPage.xaml.cs` 的 `FlushTaskToggles` / `ApplyTaskToggles` 合并并回拨开关；`ViewModels/MainViewModel.LegacyTasks.cs` 的 `LegacyTaskPageSession.TrySaveTaskToggles` 解析显示行后经 `_vm.TrySaveTaskToggles` 转交已有的 `Application/Editing/ApplyTaskToggles.Apply`。首页还有独立调用方，不能直接删主 VM 的全部入口。
- **转移职责**：页面保留合并、控件回拨、提示和撤销登记；只传当前页面的脱离配置行标识、预期旧值、目标值和关联号，接收失败原因与实际变更行。把整批去重、同值跳过、旧值比较和一次提交移到无 WinUI 的编辑用例。会话适配只负责 `AllowedEdit`、`TryResolve`、忙碌保护与 `CompleteChange` 刷新；通过窄契约调用现有应用器，不再经主 VM 二次转发，也不由页面读取 `VM.IsRunning` 决定此操作的失败原因。
- **提交**：配置线程核对页面仍活动、修订匹配、引用唯一、未运行且未应用配置；任何失效行、重复真实目标、非法收尾或缺失基线使整批拒绝。已有目标值不重复写入、不记撤销。其余行共用现有 `ConfigSaveCoordinator.TrySaveEdit`，提交前失败按原值回拨；已写盘但显示刷新失败不得再写。只在仍绑定原模型的控件上静默回灌。
- **验收**：单项、快速连续切换、混合批量、换页/替换清单、同值、保存失败与撤销重试。有效批次保存一次，仅为实际成功项按原粒度登记撤销，撤销走同一契约，保留最近 20 步；不影响子任务、首页及多画面布局。更新 `test_modular_legacy_task_projection.py` 中旧转发断言及 UI 生命周期约束，补 `RunnerMemoryChecks/TaskEditingChecks.cs` 行为用例。

### R2b · MCP 指定任务启动

- **入口**：`Services/YomoriMcpServer.cs` 的 `TasksAsync` 保留协议参数检查、原回环/Host/Origin 与可选令牌规则、UI 调度和响应结构。`App.xaml.cs` 注入专用启动契约，接收通道查询和 `tasks[]`，返回选择错误或启动结果及只读状态。指定启动分支不再用 `_vm.Config.Tasks` 选择任务或直接调用 `_vm.StartFromMcp`；`ViewModels/MainViewModel.McpConfiguration.cs` 的 `StartFromMcp` 过渡期只转发。列表、停止、其他 MCP 命令不整体改写。
- **选择**：按 ID、名称、用户名匹配已配置通道，不为查询创建代理。非空 `tasks[]` 才指定任务：从普通队列排除收尾，先按通道过滤，再依次用候选内从 1 开始的序号、`McpTaskId`、显示名/名称匹配；保持首个命中和去重，任一未命中整次拒绝。`list` 是先全局编号再筛通道，不能拿展示编号替代启动规则。缺省或空数组保留按通道或全队列启动。
- **执行**：用例保留传输忙碌拦截和 `SaveConfig` 原时序，只在选中任务的副本上启用，补相应范围的有效收尾。复用 `RdpChannelPlanner.Plan` 排序、待配置过滤、本地/RDP 开关和兼容检查。空闲经宿主 `StartWithChannelAgentsAsync` → `StartCore`；运行中拒绝全队列，仅允许追加恰好一个无活动运行的远程通道、无本地任务且未请求停止。`StartAdditionalScopeFromMcpAsync` 仍在原批次以 `mcp` 登记，预检失败走原收尾。与日历共用执行宿主，不调用 `TryClaimMany`、`AddDailyScopes` 或套用日历写令牌要求。`started` 不代表代理已接收。
- **验收**：以假宿主覆盖跨通道同名、筛后编号与全局编号不同、重复和缺失查询、禁用原项、仅收尾、空数组、RDP 关闭、忙碌与停止、追加注册失败。检查错误响应与 `started/isRunning/message/channels/statusText`、原队列不被启用、无日历写入、预检失败只收尾一次。补 `RunnerMemoryChecks` 启动用例；保留 `McpBrowseChecks`、`McpOrchestrationChecks`、`AgentWindowChecks` 和 `test_modular_run.py` 的既有保护。

### R3a · 条件写入与执行边界

- **接入**：`ViewModels/MainViewModel.cs` 的 `RunChannelCoreAsync` 在准备阶段取得 `calendarGeneration` / `stallGeneration`，写入时强转 `AgentSessionGateway`。在 `Services/IRdpChannelGateway.cs` 附近声明可选能力，由 `Services/AgentSessionGateway.cs` 接回原 `WriteCommandCore`。只暴露必要的代次读取、按代次写入及传输回调；停滞探测按需独立适配，不向业务暴露 `Server`，不强迫普通网关伪造支持。
- **分支**：日历要求有效代次，缺失即按启动失败收尾。可选卡死探测未成立时保持原本仅提醒策略；一旦决定按代次发送，能力缺失、代次变化或目标失效必须拒绝，不得回退 `WriteCommand`。只有原本无代次要求时走普通写入。
- **顺序**：冻结任务与目标 → 准备后复验 → `RunBatch.TakeWriteDirective` 一次 → 观察 `WriteStarted` 后复查 → `RdpChannelSession.TryWriteCommand` 内 `TransportStillOwned` 复核批次、会话、命令、停止及日历归属 → 传输回调 → `RunHostActions.ShouldAwaitCommandReceipt`。明确未写、已写但本地准备失败、拒收、送达未知分别处理；不因异常或超时补发，不为同一尝试再次取授权。P3 只观察，P5 `RunHostSettlementLedger` 只接纳一次真实结果。
- **验收**：假网关记录授权、普通写、条件写、回调、收尾及通知次数。覆盖无能力、旧代次、写前停止、会话替换、传输前后抛错、回执缺失和重复终态。先加行为保护，再同步修改 `test_modular_observation.py` 的具体类型断言和 `test_modular_calendar_lifecycle.py` 的顺序断言，不能仅删检查。

### R3b · 画面资源生命周期

- **接入**：`Services/SurfaceCoordinator.cs` 继续拥有挂载状态。把 `Mount`、`Release`、`CompleteGpuRelease` 和当前身份判断收窄为显示侧契约。`Views/RdpView.xaml.cs` 用真实 client 作为 owner；`Services/MstscaxCaptureSession.cs` 仍用无 owner 重载。活动槽按归一化通道、连接实例和可选 owner 定位，窗口只参与 token 校验，不加入槽键。新挂载先使旧 token 失效，锁外通知；旧回调不得摘掉新画面。
- **释放**：`DetachClient` 只归还借用，不替代 `Disconnect`。`Bind/Unbind` 核对面板；异步帧提交复核窗口、挂载代次与渲染代次或帧池修订，仅真实呈现才更新帧证据。退役不等于释放成功：本地渲染器和 AVC 资源均拆除后汇总结果，WGC 清理后独立回报；`CompleteGpuRelease` 仅接纳匹配的已退役且仍在 `Releasing` 的 token。`DirectGpuBridge` 远端停发仍按 generation 和 start request 单独确认，普通 ACK 不等同 `worker_joined`，不拿它推断本地 GPU 状态。
- **验收**：保留 mstsc 独立窗口、mstscax 控件、mstscax 纹理、DXGI 显存直传、FreeRDP 内嵌的能力差异。用假显示宿主和 `test_modular_surface_lifecycle.py` 覆盖重挂、全屏借还、换面板、旧帧迟到、重复释放、部分释放失败及过期回退；检查旧 token 不能修改新画面，关闭预览不停止脚本、断开会话、注销或触发结算。

### R4 · 清理已被替代的路径

按 R2a、R2b、R3a、R3b 分别列出生产调用、写入方、订阅注册与解除点。对照 XAML 绑定、委托和测试链接，删除确认无调用的兼容转发、重复提交与重复订阅；不靠全局替换删掉首页、非指定启动、截图、暂停等仍在使用的路径。记录仍依赖主 VM 的调用者、原因和后续边界。验收以迁移范围内无反向依赖、每次操作一个生产写入方、一次真实结算及订阅配对为准，不宣称整个主 VM 已清空。

## 4. 验证、交付与回退

1. 每批核对 `git diff --check`、暂存范围、相对 dev.38 的历史及源码链接；重跑第 1 节 Python 命令，按需追加定向检查。用户可见改动随对应提交更新 `winui3/CHANGELOG.md`，纯内部重构不写成用户功能。所有编译及需编译的测试只在 GitHub Actions 执行。
2. 仅推送 `refactor/dev38-r2-r4`，复核远端 SHA 后手动指定该 ref 运行 `.github/workflows/verify-shared-rdp-rollout.yml`。该分支不匹配其自动 push 规则。核实 `adaptations`、`calendar-v2`、`package` 各自结论、运行 ID、`headSha` 和 `app-package`，保留独立产物。`build.yml` → `ci_parallel.py` → `ci_checks.ps1` 内无参 `RunnerMemoryChecks` 才覆盖 R1 新用例，不能用 `--adaptations` 或 `--calendar-v2` 代替。不调可能创建 Release 的常规 `ci.yml` 或 `release.yml`。若不能调度，报告阻断，不改 main 或绕过工作流。
3. 以固定样本比较任务顺序、通道、发送/回调次数、配置写入、结算与通知次数，分开报告静态、C# 行为、构建、真机结论。真实弹窗和重启回读、真实账户、五模式像素/GPU、多通道及安装回退待另行设备授权。
4. 任一切片发生无法解释的目标、顺序、发送或资源差异，停止后续迁移，保留复现用例，独立回退该切片。配置先收束在途提交，执行以整轮为切换单位；不重发可能已送达的命令，不清理原 Skydive 树。

## 5. R4 迁移结果与保留边界

| 操作 | 生产路径 | 保留的宿主职责 |
| --- | --- | --- |
| 旧队列开关及撤销 | `ILegacyTaskToggleEditor.ApplyRows` → `ApplyTaskToggles.ApplyProjected` → `Apply` → `ConfigSaveCoordinator`。首页凭自己的令牌校验后直接复用 `Apply`，不再需要 `TrySaveTaskToggles`。 | 页面会话仍维护脱离真实配置的投影、修订和刷新。首页、子任务、移动与其他编辑的选择语义不同，不互换其身份。 |
| MCP 启动 | `TasksAsync` 的 start 分支 → `IMcpTaskStart` → `McpTaskStart` → `IMcpStartHost`。没有其他 `StartFromMcp` 调用者，故直接删除旧方法。显式通道匹配复用 `McpChannelQuery`，不为启动探测画面。 | `McpStartHost` 提供已有配置、运行状态和启动/追加能力。主 VM 仍管理批次和预检；MCP 列表、启停开关、停止、配置和其他工具仍有未迁移的 VM 依赖。定时入口保留自己的日历上下文。 |
| 条件派发 | `IRdpChannelGateway` 的条件扩展验证 `IConditionalCommandWriter`，适配器将原代次交给 `SendCommand`；`ITaskStallProbe` 只做能力探测。 | `RunChannelCoreAsync` 仍编排预检、派发和收尾。暂停、截图、握手版本、停滞目标核实与确认等专用操作未改成条件写接口。 |
| 画面 | `RdpView`、`MstscaxCaptureSession` 每个显示宿主各有一个 `SurfaceMountLease`；只有它写入或清空当前令牌。`ISurfaceMountLifetime` 由 `SurfaceCoordinator` 实现。 | 帧证据仍由协调器记录。借用归还和断开都调用 `UnhookClient`，仅后者销毁连接；WGC 帧池事件按原池和修订解绑。页面的草稿与投影事件保留开始前先解绑和停止时解绑，防止重入重复订阅。 |

本轮的内部职责调整不新增用户功能，删除通道的可见修复已随 R1 更新测试版日志。R1 的仅产物运行 `52365688677` 成功；R2 初次运行 `52367119915` 的无参 Runner 发现新增 MCP 测试把前一次模拟启动误当作空闲，已拆分运行中拒绝与空闲放行断言。各构建按对应提交单独验收，不能用 R1 结果代表后续提交。
