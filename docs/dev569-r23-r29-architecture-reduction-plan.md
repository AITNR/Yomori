# Yomori R23–R29：保留四层九域与既有行为，精简实现

状态：已完成 R23–R29 本地改造、一次独立源码审查和非编译回归。减半目标未达到，见第 6 节。下文记录提交前的本地验收结果，不含后续 PR 构建、安装和设备验收。

## 1. 目标、基线与并行工作

目标按优先级排序：**现有行为和保护条件不变 → 四层九域及有效抽象不退化 → 减少需要维护的实现，争取交付源码总量减半**。减半是挑战目标，不以删除功能、兼容、诊断或验证换取。不把“主 VM 减半”“重复片段减半”替换成“整个产品减半”。

- 工作树 `D:\yomori\.worktrees\dev38-r2-r4`，分支 `codex/modular-architecture-20261228`。立项时本地与远端均是 `499357c91d1221a1f7b5ae2f24902ee4d9b23abf`，包含 `origin/main` 的 `559052494ee142f1cc64583697b6a5bfbf5be30f`。PR #52 的 CI #569（运行 `52660740079`）成功，作为**改动前**参照。延续 [R17–R22](dev49-r17-r22-plan.md) 和 [Skydive 融合](skydive-domain-integration-plan.md)。
- 当前另有窗口输入、MCP、代理等工作。实施前重新读取分支、HEAD、暂存与未暂存清单、未跟踪文件和相关差异，记录起点哈希。保护 `agent-rs`、`WindowActivation.cs`、`YomoriMcpServer.Activation.cs`、`YomoriMcpServer.Frames.cs` 等同期改动及其他计划；清单随现场更新。对有人同时编辑的目标先做不重叠切片，不还原、覆盖、暂存、吸收或替别人发布。依赖冲突无法隔离时单列阻塞；不切分支、不动主工作树。
- 若实施前基线已前进，保留 `499357c` 参照，同时列出实施起点和本轮净变化。既有未提交内容按文件和区块单独核算，不把同期新增功能或删除量记作本轮效果。

## 2. 代码量口径和可行性

以 `git ls-tree -r` 枚举指定提交，读取 Git 文件内容，按 UTF-8 去 BOM、`splitlines()` 计物理行；空白、注释计入物理总量，另报非空行。实现阶段对实际文件和本轮新增文件按同一规则计算，并把迁到新路径、其他语言、模板、配置或生成器的等价实现纳入，不重复计算链接文件。

统计范围相对 `winui3/`：`src/`、`agent-rs/src/`、`skydive-rs/src/`、`shared/` 下 `.cs .xaml .rs .c .cpp .h .hpp .hlsl`，以及 `tools/GuiLocatorMath.cs`、`tools/GuiTemplateMatch.cs`、`tools/task-log-worker/main.cpp`、`tools/minibicross-tasklog/minibicross_tasklog.cpp`。含源文件内嵌的 Rust 测试，不删除或外移它们以换减量。独立测试、文档、官网、CI、工程文件、外部依赖补丁、第三方源码及生成产物不在分母内；另报测试和工具变化。这是交付源码口径，不是整个 Git 仓库总行数。

| 独立统计项 | 文件 | 物理行 | 非空行 |
| --- | ---: | ---: | ---: |
| Yomori.App（C# + XAML） | 520 | 176,612 | 158,635 |
| Yomori.Core | 19 | 2,760 | 2,458 |
| Watchdog、RDP 原生、Skydive 原生、UU 修复 | 22 | 10,923 | 10,035 |
| Rust 代理、收发器及共享命令 | 64 | 33,580 | 31,540 |
| 上述四个工具源文件 | 4 | 1,009 | 916 |
| **合计** | **629** | **224,884** | **203,584** |

- 减半需降至 **112,442 行**。App 内 `Services` 90,594 行、`Views` 45,660 行、`Models` 16,223 行、`ViewModels` 15,215 行、`Application` 5,061 行；`MainViewModel*.cs` 27 个文件共 14,364 行，是子集，不能重复加总。即便主 VM 行数减半也只相当于总量的约 3.2%，迁移不等于删除。
- 初筛 App + Core 的 514 个 C# 文件：逐行去首尾空白，忽略空行和以 `//` 开头的行，不改标识符、字符串或行内空格。文件内滑动连续 8 行，跨文件及同文件比对，合并重复命中位置。138,289 个候选行中 2,450 行参与重复（约 1.77%），连续 15 行则为 842 行。**包含第一份实现，且不识别改名或语义重复**，不能据此估算可删上限或承诺 50%。
- 每个切片列 `基线 / 新增 / 删除 / 净减少 / 非空行变化 / 涉及行为 / 验证证据`，工程级净减少 = 起点总量 − 结束总量。另跟踪 C# 非注释语法标记数、同口径重复覆盖行数、同一决策的实现数及跨层引用，防止纯排版缩行。不得合并语句、删必要注释、移除防护、隐藏代码到大字符串、反射或新依赖来达标。仅为精简的抽取若没有净收益或让差异更难看清则不做；为去掉明确业务耦合而增加的代码单列成本。

## 3. 必须保留的架构与行为

1. 调用入口 → 业务（Application + Domain）→ 能力接口 → 适配实现。App 单向引用 Core；Core 不依赖 WinUI、主 VM、文件、进程或 GPU。保留任务、计划、脚本、执行环境、任务执行、远程桌面、日志与反馈、应用管理、AI 操控九域。保留窄端口、页面契约、能力探测、测试替身边界，不把业务塞回主 VM。不为缩行增加统一服务定位器、总线、HTTP 后端、额外进程或泛型万能框架。
2. `RunSessionOwner` 唯一脚本运行宿主；`RunBatch` 与 `RunHostSettlementLedger` 接纳真实结果，观察器只比较，单次写授权与结算保留。`CalendarScheduler` → `CalendarDispatch` → `CalendarStore` 是新版日历唯一派发与认领路径。`CodexSessionCoordinator` 唯一 AI 会话协调器。共享目标占用只保留一组记录，预检、运行期、端点、窗口挂载各自的租约不能合并。
3. 保留 WinUI 样式、动画、焦点、250 ms 悬停、选择与撤销、默认值和旧配置迁移；配置、日历、脚本更新、备份恢复、权限、MCP 及代理协议、错误码、超时、事件顺序、通知与诊断口径不变。保留五种桌面模式、独立通道并行、输入释放、F8/F9/F11、原目标与代次复核。画面、纹理、音视频不穿业务总线。保持 `499357c` 的按需取帧和外部委派边界，不倒退到早期版本假设。
4. 同一业务入口已存在的可观察差异，先分别固定，再把共同判断和显式策略参数放到同一处。例：专用开关拒绝运行中修改，通用 `task_update` 的既有检查不同。**本轮不静默收紧或放开任何入口**。若要改产品语义、修独立行为缺陷或改变外部协议，另列建议，不阻塞无关重构。

## 4. 实施顺序与接入点

以下 C# 路径相对 `winui3/src/Yomori.App/`。所有阶段先读生产实现、真实调用方和对应测试，再固定成功、取消、失败及迟到回调。一次替换一条链，删除旧决策实现，禁止同时执行新旧写路径。优先复用已有类型；以下描述职责，不要求一项一个新类。

### R23 · 任务编辑、配置与脚本入口

- 从 `ViewModels/MainViewModel.cs` 的 `AddTaskToScope`、`AddTaskRelativeToSelection` 和 `MainViewModel.LegacyTasks.cs` 的 `AllowedEdit`、`ApplyRows` 入手，核查命令绑定、XAML、快捷键、自动化入口和测试。共用草稿默认值、收尾项维护及排序原语，保留追加与随选中项插入、脚本 ID 与等待任务、选中项与焦点、提示及保存时机差异。不能因静态检索不到调用就删公开绑定。
- `Application/Editing/ApplyTaskToggles.ApplyProjected/Apply`、`TaskListEdits.Update`、`TaskMoves` 与 `Application/Runs/McpQueue.Toggle`、`Services/YomoriMcpServer.Configuration.cs` 的 `EditPublicTask` 统一身份、字段差量、可编辑性及回拨的共同规则。用命令来源和操作种类明确既有差异，不让组合补丁先单独保存开关再保存其他字段。入口 → 校验原对象/版本 → 单次 `ConfigSaveCoordinator.TrySaveEdit` → 成功后刷新，失败恢复原对象、顺序、子集合和脏状态。保持最近 20 步撤销，不把布局或 MCP 无关改动纳入 UI 撤销。
- `Views/TasksPage.xaml.cs:OnBrowseScript` 与 `TasksPage.ScriptCatalog.cs:OnChooseScriptDirectory` 复用选取前的草稿意图和回 UI 后的失效检查。保留目录额外的通道、原路径、本地/远程及入口校验。沿用 `ScriptPackageWorkspace` 和 `ScriptPackageInstall.StageAsync` 的解包及更新能力，不合并交互选目录与受管安装的权限和发布策略。
- 验证矩阵：运行中/预检中/空闲 × UI/专用 MCP/通用补丁 × 无变化/真实修改/保存失败；检查文件写次数、返回值、混合字段回拨、跨通道撤销、选取期间换页或删任务。

### R24 · 用真实结果替代文案判定

- `Services/ScriptRunner.cs` 的 `RaiseFinished(bool)` 目前把主动停止、清理未确认与异常都汇成同一标志。先为每个终止出口固定事实，再以一个结构化结果传到 `MainViewModel.OnRunnerFinished`；优先复用 `DispatchExecutionResult`、`DispatchCompletion.Classify`、`RunPartResult`，有必要才加最小的内部原因字段。保留既有订阅者兼容性，不发两次完成事件。
- 去掉 `StatusText.Contains("停止")` 和 `RunSessionOwner.Fail` 内 `status == "已停止"` 对正式结算的影响。将状态码、诊断阶段和展示文本分开，原有文案、异常摘要、统计与退出条件不变。旧代理 `StopAckedBy` 的文字兼容保留在协议适配边界，不能误删或把一般日志提升为成功证据。
- 验证主动停止、异常、任务失败后继续、清理未确认、预检拒绝、无回执、混合批次和晚到事件。固定结果只改展示文案时，结算、通知及自动退出判定不变。若现有证据不能区分，不猜测结果，保留兼容分支并记录。

### R25 · 单次远程派发与回执

- 从 `MainViewModel.RunChannelAsync/RunChannelCoreAsync/ConfirmCommandAcceptedAsync` 拆出与窗口无关的派发决策，接回 `Application/Runs/RunSessionOwner.AuthorizeRemote/CanWrite` 与 `Services/RunHostActions.AttemptCommandWrite/ShouldAwaitCommandReceipt`。主 VM 提供线程投递与提示，网关持有真实写入；不额外再包一层空转发。
- 数据流：批次与实例 → 原命令 ID 预留 → 核对代理及日历 → 一次授权 → 运行期输入租约移交 → 传输前复核 → 实际写出证据 → 接受/拒绝/未知 → 原会话 `Begin` 与 `ApplyDeferredStop`。区分未发出、可能送达、实际写出后初始化失败；要求指定代次时不退化为普通写。保持 1500 ms 回执窗口、100 ms 检查间隔及不支持回执时的现有策略。未知不重发启动，停止补发保持既有规则。
- 验证停止发生在授权前、授权后、传输中和等待回执时，另测换代、重入、确认拒绝、超时、重复回执、日历关联失败；断言同一命令最多写出一次，不误停新会话。

### R26 · 监控、收尾、调度和反馈

- 从 `PollRdpStatus/PollChannelAsync/ServiceStopRequest/ReportSessionCompletion` 收回与 UI 无关的快照消费、停止重试、终态判断；沿用 `RdpChannelSession.ReadPollSnapshot/Tick` 与 `RunLifecycle.CompletePart`。采样、日志归档、面板刷新及通知失败互不替代。保留先接纳再退役、回调后重验批次、最后一个会话才结算整轮的顺序。保持原 `RunHostActions.BuildRemoteCompletion`，不再建一套摘要算法。
- `MainViewModel.CalendarClock.cs:CalendarSlotFullyRun` 中整日占用、启用队列与通道集合判断移到已有调度规则；`Missed/EarlierToday` 沿用原数据，保持旧日计划与 V2 认领差异。不要把漏跑提示当作实际派发记录。
- `Services/ExternalLogTail.AddLine` 和 `AgentLogProjector.ClaimRuleCapture` 只复用可归档与非空资格。保留本地 `Text`、代理 `PanelText` 和各自认领范围；同一原始来源最多关联一次截图。`RunLogFeedback` 不判定任务结果。验证终态重复、停止升级、日志异常、旧模型、同帧多行、三类通知、自动退出与 AI 共享并存。

### R27 · Skydive 启动、目标与撤权

- `Views/MainWindow.SkydiveHeader.cs` 的 `StartDriveAsync`、`DriveRestriction`、`DriveCurrent`、定时复核，及 `MainWindow.SkyAgent.cs` 的候选筛选，提取共同许可判断。纯规则复用 Core `ControlPolicy`；有状态顺序由 `Application/Skydive/SkyTargetSelection`、`SkyDelegation`、`HeaderSession` 和现有 `CodexSessionCoordinator` 承担。窗口只提供选窗、明确确认、草稿、托盘可用性、当前页面和显示能力。
- 目标事实 → 按入口筛选 → 本机确认 → `TryBeginHeader` → 核验账户与原目标 → 预览/接管 → `BeginHeaderStop` 撤权 → 清理 → `FinishHeader`。每次异步返回仍须复查原配置、监听器、会话、当前代次与撤销，不把不同时间的检查视为重复。保留本机与外部、单窗与整屏、观察与控制的差异。`SkyMediaPort` 只提供工厂，保留原 GPU 直通路径。
- 验证外部请求待确认时无任务和媒体、同请求去重、心跳过期、目标重连、停止后迟到回包、人工接管、部分投递、旧证明、清理未确认。不得扩大权限、重放输入、自动开麦或手删未决标记。

### R28 · 输入能力、独立窗口和公共实现精简

- `IChannelControlAccess.BeforeChannelWork` 不再要求任务与日历直接认识 `CodexObservationGuard.Writer` 的实现细节；只暴露 `Allows`、阻止状态、取消和释放。继续用同一 `ChannelControlCoordinator.Gate` 与原拥有者集合，不复制锁或占用表。`Services/RelativeMouseController.Enter` 及持续检查、退出日志改由 `App.xaml.cs` 注入最小查询能力，消除 `App.ViewModel` 反查；保留窗口句柄、焦点、裁剪、原连接身份复核和键鼠释放。
- **首选去重**：`Views/RdpChannelPage.xaml.cs:1532`、`RdpMultiViewPage.xaml.cs:2681` 的 `PopOutSurface/FinishPopOutWindowClosed` 共用窗口租约接管、打开失败回收及归还实现。保留 `RefreshSurface` 与 `LayoutSurfaces` 回调、Mstscax 独立分支，以及页面代次和连接实例校验。验证迟到关闭不能清除新挂载，关闭预览不停止脚本。
- 设置和适配：`SettingsPage.WindowsStartup.cs:SubmitStartupPreference`、`SettingsPage.RdpBackends.cs:SubmitRdpBackendSelection` 仅共享异步投递和页面代次保护；保留独立版本、注册表回拨与选中项重入限制。`MainWindow.ScriptAdaptations.cs` 和 `SettingsPage.xaml.cs:OnCheckScriptAdaptation` 可共用结果回报，保留自动与手动检查时机。`RdpModels.cs` 与 `McpConfiguration.PatchOptions` 可共用 15–600 秒边界，旧值截断和补丁拒绝不可互换。
- 逐对审计 `ProcessHelper.RunHidden` 与 `RdpSessionService.RunCore/RunPowerShell` 的双管道收集，`UpdateService.TryDelete` 与 `RdpToolDownloader.TryDelete` 的清理。仅在日志、编码、超时预算、取消、进程树、PID/开始时间、失败分类均保持且净减少时合并。保留 `RdpToolRunner` 超时后复查，不改应用/脚本/RDP 的源、代理和下载发布策略。
- Rust 和原生计入总量，不为指标强改。`agent-rs/src/gpu_direct_capture.rs` 的共享写超时与设备丢失不能混用；`src/Yomori.RdpNative/ycn_rdp.c` 回调中相似查找的锁范围不同。只合并已证明语义等价的非热路径重复；不能证明锁、ABI、资源释放和性能不变时保留。不得删除协议分支、旧模式或恢复逻辑。

### R29 · 独立验证、清除旧路径、复测净减量

- 在每个阶段同步补用例，最后统一检查 `RunnerMemoryChecks`、`CalendarV2Checks`、`DiagnosticChecks`、`AgentWindowChecks` 等默认入口。优先补 `SettingsMaintenanceCommands`、`SettingsNetworkCommands` 和 `CodexSessionCoordinator`、`HeaderSession`、`SkyMediaPort`、`SkyTargetSelection` 对应决策的无窗口行为验证。编入真实生产用例，只替换时钟、存储、代理、窗口或媒体能力，不复制协调器，不引入 WinUI 主窗口。Core 用 `ProjectReference`，不重复编译领域源码。
- 对每条旧转发、重复订阅、无引用分支检查 XAML、反射/序列化、配置兼容、RPC、原生入口、启动参数、测试、CI 和打包；证据不足不删。复测重复片段和跨入口策略，若仍有可验证的同语义净减量机会，继续按上述切片处理，不进行仅为数字的第三轮搬家。
- 生产代码中预计仍需保留的必要抽象：页面契约、独立领域规则、条件写入、目标租约、媒体工厂、真实宿主和日志适配器。若只剩接口壳、多个实现本来就需要不同策略，或继续删减会引入共享可变状态、丢失错误上下文或扩大权限，停止对应方向并给出依据。

## 5. 检查、验收和回退

1. **改动前后**：每个切片记录输入、接受/拒绝、时序、可见结果、写盘/写命令次数、资源与通知归属。先用当前生产路径建立基准，再用同一夹具验证新路径；不得对真实系统双写。保留反例：去掉代次、取消、单次消费或回拨保护后检查应失败。改动 `catch` 时核对 `winui-catch-review.json` 对应路径、成员、原始和追踪指纹，保留原因与命中计数；不得关闭检查或下调阈值。
2. **本地禁止编译**：阶段性运行相关 `test_modular_*`，最终运行 `python -B -m unittest discover -s winui3/tests -p "test_modular_*.py"`、`test_modular_package.py`、`verify_tasks_script_settings.py`、`test_ci_parallel.py`、`verify_packaging.py`、`verify_skydive_payloads.ps1`。另做 Roslyn 语法解析、XAML/XML、工程引用与测试链接、页面契约、唯一所有者、禁依赖、差异与未跟踪文件检查。源码断言随生产接线更新且保留原反例，不能替代实际行为测试。
3. **另行授权的云端验证**：按实际提交 SHA 核对 PR CI 或只生成产物的验证工作流、运行 ID 与各作业。核对 WinUI 日志门禁、Runner 行为、日历、诊断、代理、Rust、原生、安装版与绿色版载荷和探针隔离。所有编译仅用 GitHub Actions。若需云端结果才能安全继续，保留未验证切片并报告，不把语法通过称为构建成功。
4. **另行授权的真机对照**：相同配置、分辨率、通道数、负载、预热和解码路径，比较 UI 操作、编辑撤销、日历实派、代理停止、热键失焦、五种桌面模式、GPU 实际画面/帧序号、CPU/内存/显存和 AI 确认撤权。安装、重连、发送输入、执行任务或设备恢复均需明确授权。无真机结果时不声称完全等价或性能不变。
5. **停止和回退**：遇到目标错配、重复写入或结算、旧回调污染新会话、编辑丢失、释放未确认、协议变化、验证退化或同文件并行冲突，立即停止该切片。只撤回本轮对应改动，不重置工作树、不自动重连、注销或重放，不抹去别人的工作。其余独立项继续。
6. **交付**：逐项标注已实施、验证范围、为保持行为原样保留的差异和未验证项。给出总量、各域净增减、迁移量与真正删除量、目标差距。达到 50% 必须有同口径实测；不足时明确差距和保留原因，不能以牺牲可读性、功能、测试或架构换取数字。

## 6. 实施记录与验收边界

### 6.1 计量结果

实际开工时分支已到 `e67672d`（相对立项 `499357c` 增加任务交接等 1,030 行），开工后并行提交 `a92240a` 增加 42 行，涉及的交付源码与本轮 44 个源码路径无交集。保留两者；下表对照并行提交后的 HEAD 与含本轮未跟踪文件的工作树。仅将本轮作用于开工基线的反事实总量为 225,514 行，不是当前工作树总量。

| 指标 | `a92240a` | 本轮工作树 | 本轮变化 |
| --- | ---: | ---: | ---: |
| 交付源码物理行 | 225,956 | 225,556 | −400（约 0.18%） |
| 交付源码非空行 | 204,622 | 204,273 | −349 |
| App 物理行 | 177,262 | 176,862 | −400 |
| 主 VM 分部合计 | 14,368 | 14,157 | −211 |
| 改动的生产 C# 文件语法标记 | 214,505 | 212,559 | −1,946 |
| App + Core C# 连续 8 行重复覆盖 | 2,450 | 1,899 | −551（约 22.5%） |

Git 增删量计入 6 个新生产文件后为新增 587、删除 987；Views −420、ViewModels −211、Models −59、Application +207、Services +78、App 组装 +5。迁入应用层的代码已全额计入，不把移走的行当成净删除。独立测试与工程接线新增 511、删除 114，净增 397，不抵扣生产源码。两者合算净减 3 行，不含计划文档。相对立项挑战值 112,442 行，当前还差 113,114 行。没有足够的等价删除证据支持减半。

### 6.2 已实施和明确保留的行为

- R23：`TaskListEdits.InsertDraft` 共用默认值、集合锚点、ID 与收尾维护；`TaskEditPolicy` 区分活动队列及配置补丁，三个脚本选择入口统一草稿捕获。保留原运行态差异、目录校验、选中项和撤销。独立审查的两个疑点已核实：开关类型由 Core 的 `UseCases/Editing/TaskToggleApplyResult.cs` 提供，两个项目均引用 Core；开工前已存在集合按锚点插入、面板与执行按 `Order` 排列的差异。补了同时断言这两种顺序的用例，未擅自改变排序策略。
- R24：`ScriptRunner.EndReason` 区分完成、停止、失败与清理未确认，旧布尔完成事件仍只触发一次；`StartupFailure` 显式传递停止。日历绑定记录失败和日历连接准备是不同路径，不重写存储。只保留旧代理事件兼容与 UI 展示映射，不从中文界面文案判断正式终态。
- R25–R26：`Application/Runs/RemoteDispatch.cs` 接管条件与普通写入选择、回执等待、状态消费、停止重试、汇总异常回退。仍由宿主检查目标、原批次、命令和日历归属，沿用单次授权、传输锁、退场证据及账本。`CalendarSchedule.FullyRun` 用于漏跑提示；截图资格共用，去重状态不合并。
- R27：`Application/Skydive/SkyWindowChoices.cs`、`Services/CodexWindow.cs` 由生产和回环测试共用。`HeaderSession.PrepareHeaderAsync` 负责核验、账户、选取设备、预览及接管顺序。窗口保留本机确认、设备 UI、草稿与停止通道。复用旧授权与撤权，不改协议或媒体链路。
- R28：`IChannelControlLease` 复用原 writer，交接仍能核验真实实例。`RelativeMousePort` 去掉 F9 的全局 VM 反查。`SurfacePopOut`、`FreezeFrameEncoder`、`FreezeBlur` 共用弹出与静止过渡；`ResetRetiredView` 只共用渲染器释放后的复位。统一连接超时边界、进程名去重、四种日志文法的共有标记与路径处理。保留不同缩进、原始头行和级别规则。
- 经比较，未强并自启动和渲染设置的不同事件时序及系统回拨、自动和手动适配检查的回报、进程超时预算和进程树处理、下载清理的异常过滤与诊断等级、原生锁范围及 GPU 恢复分支。未改 Rust 或原生代码；以上候选不具备同时保持行为、可读性和净减量的充分证据。

### 6.3 验证

- R23 改前专项 73/73，新增两项源码检查在切换前均失败、切换后专项 75/75；R24 172/172；R25 157/157；R26 174/174；R27 26/26；R28 99/99、58/58、170/170。各专项有重合，不相加。完整非编译模块化回归 472/472；补顺序用例后相关专项再过 51/51。设置 19/19、模块化打包 7/7、并行 CI 脚本 8/8、打包静态检查与模拟载荷 24/24 通过。
- 56 个改动 C# 文件 Roslyn 语法解析无错误，11 个测试工程显式链接无缺失/重复，25 个 XAML XML 和 389 个页面签名核对通过。97 个 Views、18 个 MCP 文件和 28 个 Application 文件的指定禁依赖扫描通过。378 条既有异常审核记录和 352 条追踪路由按语法指纹复核通过，不等于完整的云端日志覆盖门禁。独立数学对照的 8 组静止图模糊结果逐字节相符，C# 生产实现仍须跑对应向量。
- R29：`RunnerMemoryChecks` 直接链接 25/28 个 Application 源文件，新增真实设置维护、网络配置、目标资格、派发回执、监控、窗口租约和像素检查。`CodexSessionCoordinator.cs`、`HeaderSession.cs`、`SkyMediaPort.cs` 不直接链接，设备与媒体协调仍由源码接线检查、后续云端编译和真机验收覆盖。没有为提高链接数字而模拟整个媒体宿主。
- 本地验收时暂存区为空，无冲突标记。云端 C# 行为、WinUI、打包与真机结果须按第 5 节另行核对；目前不能据此声称全部行为和性能已经验证等价。
