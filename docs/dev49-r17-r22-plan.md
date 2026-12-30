# Yomori 四层八域：R17–R22 核心业务收尾计划

状态：R17–R22 已完成本地开发、一次独立源码审查及非编译回归，待云端编译与真机验收。工作树 `D:\yomori\.worktrees\dev38-r2-r4`，分支 `codex/modular-architecture-20261228`，基线 `497a4e80496fde067b3c0544bf21aeeaba419de2`。保留另行开发的 [HelpTip 悬停调整](helptip-hover-delay-plan.md) 及其测试、更新日志，不纳入本轮迁移或回退。下文应用路径相对 `winui3/src/Yomori.App/`，计划中的行号按本基线。

## 一、目标、授权和交付规则

接续 [R11–R16](dev45-r11-r16-plan.md)。页面和 MCP 已不直接引用主 VM，但 `App.xaml.cs:93` 仍组装嵌套的 `MainViewModel.McpStartHost`，时钟、预检和执行回报也经主 VM 作决定。本轮以实际操作能否不构造主 VM 运行并验证为标准，不以新增接口、工程或删减行数为指标。

- 确认后按 R17 → R18 → R19 → R20 → R21 → R22 连续开展本地开发，无需逐阶段重复确认。每个子步骤先固定现有行为和失败场景，切换一条生产链并删除旧决策路径，通过对应非编译检查再继续。测试只替换外部能力，不复制业务决策。
- 保持 App → Core 单向引用。纯规则留在 Core；有状态的用例和协调器位于 App 的 Application，依赖小范围能力接口；真实文件、网络、Windows、Rust 代理、图形和进程操作留在适配器。`App.xaml.cs` 组装共享实例，页面和主 VM 负责交互、快照投影与窗口生命周期。不引入 HTTP、额外进程、通用事件总线或新的运行账本。
- 保持五种桌面模式、输入释放、现有配置及日历格式、权限、代理与 MCP 协议。暂不新增重试调度、无界面产品模式、模型功能或远程日志轮转修复。提交、推送、Actions、发布、安装、连接设备和执行真实任务分别另行授权。

## 二、R17：让一个运行宿主拥有实际批次

**R17a：先统一新批次和追加的登记。** 从 `ViewModels/MainViewModel.cs` 的 `StartWithChannelAgentsAsync`、`StartCore`、`BeginRunBatch`、`ResetSessions`、`StartScopeAsync`、`PublishAdditionalScope` 及 `ViewModels/MainViewModel.McpConfiguration.cs:986` 的 `McpStartHost`、`StartAdditionalScopeFromMcpAsync` 切入。在 `Application/Runs/` 建立共享运行宿主（拟名 `RunSessionOwner`），接管当前 `RunBatch` 引用、会话成员关系、启动中与停止状态，复用 `RunStartGate` 和 `RunLifecycle`。先迁移新建，再迁移单通道追加和日历多通道追加。转接期旧调用只读同一实例，不维护影子集合、可写的第二份 IsRunning 或额外执行线程。保留现有线程调度和跨线程可见性。

- UI、MCP、日历分别验证权限及选择范围，产生计划与入口策略。`Application/Runs/McpTaskStart.cs` 保留全局序号、选中任务克隆、收尾项和入口差异；不让旧队列或指定任务强制占用日历。配置保存可能同步重入，保存前后复核忙碌、传输与新建/追加意图。登记租约只保护同步步骤，不跨网络等待；先登记再通知，回调后重新核对当前批次。
- `App.xaml.cs` 将运行命令和查询直接接给共享宿主，撤掉嵌套启动宿主对主 VM 的反向调用。预检先用窄能力接入现有实现，R19 再迁出其内部决策。对内区分拒绝、请求受理、完成登记、实际写出、收到回执和进程终态；`Services/YomoriMcpServer.cs:727` 既有 `started`、`isRunning`、消息和错误映射不变。不能把请求受理当作脚本已运行，不改成同步等待脚本启动。

**R17b：派发、停止、回报与结束。** 迁移 `RunChannelCoreAsync`、`StartLocalRunCore`、`StopScope`、`Stop`、`FinishScopeStartup`、`FinishRunPart` 的编排。宿主接收带批次、实例、命令和序号的事实；真实 runner、网关、租约及清理证据由适配器提供。保留 `Services/RunHostActions.cs`、`Services/IRdpChannelGateway.cs:85` 的条件写入与传输回调。授权后、写出前复核归属及停止；要求代次时不可降级为普通写，送达未知不重发。`LocalRunnerStarted` 仍以真实调用证据为准。

**验收。** `Services/RunBatch.cs:103` 和 Core 的 `RunHostSettlementLedger` 仍然只接纳一次真实结果；P3 只观察，P5 不推测终态。释放日历绑定、停滞监控和端点租约后按原条件发布结果，任务、通道和整轮通知独立。无窗口测试覆盖保存/通知重入、启动前停止、追加冲突、预检失败、旧代次、乱序重复回报、写出后异常、迟到完成、通知失败。分别统计授权、写出、结算、释放和通知次数；旧回调不得修改新批次。

## 三、R18：日历时钟和调度独立于页面

1. `ViewModels/MainViewModel.CalendarClock.cs:386` 的时钟入口只提供时间、时区、电源事件和线程调度。沿 `EvaluateCalendarClock`、`StartCalendarDispatch`、`DrainCalendarDispatchQueueAsync` 将基线、已处理集合、待派发队列、代次与取消归入 `Application/Scheduling/` 的单一调度器。复用 `CalendarSchedule.Advance`；同一时刻只允许一个出队流程，结束与新入队交错时不丢事件。睡眠恢复、时间跳变、跨日与模式切换保留现有补发/跳过语义。
2. 迁移 `ViewModels/MainViewModel.CalendarDispatch.cs:183` 的 `StartCalendarSlotAsync`、`CompleteCalendarStart`、`BindCalendarSession` 和失败收敛。定时与手动入口传入来源、日期、时段、预期修订、范围和取消身份。预检后复核代次、目标和文档；复用 `CalendarSchedule.Claim` 与 `Services/CalendarStore.cs:108` 的锁内修订及防重复验，只将匹配获准令牌的候选交给 R17。`ViewModels/MainViewModel.DailyOrchestration.cs:AddDailyScopes` 复用运行入口，旧日计划保留自己的占用记录与新旧防重。
3. 按实际会话实例和交接证据绑定令牌，分别处理未交接、已交接、回执和终态。`NoteBatch` 失败仅重试原有记录收敛，不再次启动；旧代次不得清除新占用。页面只显示预览、确认与结果。

**验收。** 用可控时钟和存储验证午夜、时区变更、重复时段、过期修订、取消、部分占用、追加、快速结束和记录失败。无主窗口完成从触发到实际获准集合交接的生产用例，不将交接视为代理送达。

## 四、R19：代理预检与交互修复分开

从 `ViewModels/MainViewModel.cs:2748` 的 `EnsureChannelAgentsAsync`、`CheckChannelAgentAsync`、`ConnectChannelFromMcpAsync` 和日历 `CheckCalendarTargetAsync` 接入同一预检协调器。记录原通道实例、主机、账户、端口、代理路径与操作代次；复用 `Services/AgentStartGate.cs` 的实际检查、超时、串行保护和本机修复。协调器返回就绪、缺项、需确认、已取消或目标过期等结果，WinUI 负责对话框，用户选择作为输入返回。禁止在业务用例里直接调用 `DialogHelper`。

保留入口策略：显式 MCP 连接不弹修复框；其他入口按现有交互权限执行，不将所有 MCP 请求统一放宽或收紧。远端只读，不把未知或停用目标回退成本地。修复、等待和重连后复核同一实例及目标；代理载荷与自启配置合格不等于实时在线，连接、实际指令回执与任务进度仍分别判断。只读查询不创建网关。R17、R18 改接新协调器后移除旧决策。

**验收。** 模拟部署缺失、离线、拒绝修复、超时、等待中改账户、同 ID 重建、停止和取消；过期目标零连接、零派发，允许的本机修复成功后继续原请求一次。P12 保持只读。

## 五、R20：日志归档与展示分别处理

从 `ViewModels/MainViewModel.cs:9286` 的 `BuildCaptureFindings`、`OnExternalLogLine` 迁出本机归档、模型结果有效性、异常关联和实时队列策略。复用 `Services/ExternalLogTail.cs`、原投影管线和 `TaskLogFindings.Append`。输入保留运行身份、来源时间、捕获 ID、原始记录和模型代次。归档与展示分流：面板队列沿用 4000 条上限及原省略计数，界面只消费展示结果；模型不可用时保留规则截图关联，过期模型结果不写入当前分析。远端路径不重复累计目标账户历史，模型仍按需共享和释放。

**验收。** 比较相同样本的归档条数、异常与截图身份、面板截断和旧代次处理，覆盖模型失败、空分析、归档错误与显示订阅者异常。日志、通知和预览都不能启动、停止或重新结算任务。新增异常按 `FailureLog.Write` 记录固定操作名，不记录凭据、帮助正文或原始敏感配置。

## 六、R21：收拢页面残留写入

- **日历导入。** `Views/DailyOrchestrationPage.Plan.cs:589` 与 `Views/TaskWorkspacePage.Library.cs:465` 共用预览和确认提交用例。页面保留草稿处理、选择、确认与刷新；用例显式区分原编排页禁止覆盖已有规则和任务设置页允许预览合并。确认后复核运行条件、原预览修订及策略，通过 `Services/CalendarImport.cs` 备份，再用 `CalendarStore.SaveImport` 复验并提交。备份失败不写；写入冲突保留已生成备份、要求重新预览；提交成功后刷新失败不再次写入。不将多文件操作宣称为原子事务。
- **Mirror 酱凭据。** `Views/SettingsPage.xaml.cs:1559` 的读取状态、保存、清除改经设置命令调用 `Services/MirrorChyanUpdate.cs`。页面获得是否已配置及操作结果，不读回已存明文；保持输入框清空与失败提示语义。不改更新渠道、网络代理、脚本下载勾选或凭据存储位置。

**验收。** 覆盖两种导入策略、取消、确认期间修订变化、备份失败、保存冲突和刷新异常。凭据测试用假存储检查读写次数与失败结果，不读写真机凭据，不输出测试密钥。

## 七、R22：移除旧路径，验证后结束专项重构

- 沿 `App.xaml.cs`、`ViewModels/MainViewModel.PageBindings.cs`、页面契约、MCP 端口、时钟和执行回报追踪生产调用。删除已替代的转发、重复订阅和第二份可变状态；保留窗口、调度、显示和原生资源适配。检查卸载重挂、旧订阅退出及关闭预览不停止脚本。只清理本轮已替代路径，列出未覆盖的主 VM 职责，不以改名或移动文件宣称完成。
- `winui3/tests/RunnerMemoryChecks` 复用 `RunCoordinatorChecks.cs`、`McpTaskStartChecks.cs`、`DispatchObservationChecks.cs`、`TaskLogModelChecks.cs` 等；`winui3/tests/CalendarV2Checks` 复用 `CalendarClockCoordinatorChecks.cs`、`CalendarPreparationCoordinatorChecks.cs`。按需增加行为用例并核对两个测试工程的生产源码链接和默认 `Program.cs` 入口。测试中不构造主 VM、窗口或真实代理，必须调用生产流程并核对外部操作顺序、身份和次数。
- 每步本地运行受影响的 `test_modular_*.py`，更新原有位置断言时保留或加强顺序、唯一性、错误和隐私断言；补充生产组装边界检查，不能只在目录内搜索主 VM 名称。最终运行 `python -B -m unittest discover -s winui3/tests -p "test_modular_*.py"`、`python -B winui3/tests/verify_tasks_script_settings.py`、`python -B winui3/tests/verify_packaging.py`，做 Roslyn `ParseText`、XML、工程链接、未跟踪文件和 `git diff --check` 检查。禁止本地编译。
- 本地交付逐项记录生产入口、旧路径移除情况和未验证项。另获授权后通过 `.github/workflows/verify-shared-rdp-rollout.yml` 核对运行 ID、headSha、WinUI 编译、日志门禁、行为测试与产物。真机另验 UI/MCP 启停、日历实派、预检取消与修复、异常截图、通知、五种桌面模式及旧窗口失焦按键释放。不以之前 dev.49 的成功构建代替本轮验证。

**停止与回退。** 若发现错目标、同一请求重复写入/结算、旧回调污染新批次、恢复丢失原编辑、必须改变协议或扩大设备权限，停止相关切片并报告。只回退本轮对应改动，不重置工作树，不切换运行中的批次，不触碰主工作树。满足六段验收后结束该轮，不因主 VM 行数继续扩张范围。

## 八、本地实施记录

| 阶段 | 生产入口与所有权 | 非窗口行为用例（待 Actions 执行） |
| --- | --- | --- |
| R17 | `MainViewModel` 创建唯一 `RunSessionOwner`，`App.xaml.cs` 把同一实例传给 `McpRunPort`。普通启动、追加、设置连接并运行、日历和 MCP 共用批次与登记门；停止代次使未登记的旧启动失效。`AuthorizeRemote` 消耗一次许可，传输前仍检查批次与会话。结算复用 `RunBatch`、`RunLifecycle` 和原账本。移除嵌套 `McpStartHost`。 | `RunnerMemoryChecks/RunSessionOwnerChecks.cs`：同步重入、停止、重复与迟到完成、预检失败、写授权和释放。 |
| R18 | `CalendarScheduler` 管理基线、代次、取消、去重与串行出队；`CalendarDispatch` 接手原主 VM 派发分部，页面和时钟共用预检、占用、交接、绑定及失败收敛。沿用 `CalendarStore` 锁内复验，已交接但未确认关联时只提示核对，不重派。 | `CalendarV2Checks/CalendarClockCoordinatorChecks.cs`：代次切换与迟到结果；`RunSessionOwnerChecks.CheckCalendarAsync`：临时存储、过期、快速结束、防重和关联冲突。 |
| R19 | `AgentPreflight` 排队前捕获对象与目标，等待、提示和本机修复后复查。`MainViewModel.AgentEffects.cs` 提供真实检查、对话框和本机修复。显式 MCP 连接仍不弹框，日历检查不修复，部署就绪不是在线或回执。 | `AgentPreflightChecks.cs`：缺项、取消、目标替换、超时和修复后重检。 |
| R20 | `RunLogFeedback` 接收本地 runner 事件和远端轮询投影。归档、模型有效性、异常关联和面板队列不再由主 VM 决策。保留真实归档与截图 ID，面板最多 4000 条、单次最多 500 条。投递失败释放占用，下一条事件可再次唤醒。 | `RunLogFeedbackChecks.cs`：过滤摘要、过期模型、空分析、截图、归档和显示异常、队列边界与投递恢复。 |
| R21 | `ICalendarPage.Imports` 统一 `EmptyOnly` 与 `Merge` 两种预览。页面只持有摘要和一次性确认请求。先复查运行、编辑状态和修订，再备份、锁内复验并写入，刷新失败单独报告。保留手动备份与恢复前备份。`App.MirrorCredentials` 提供设置命令，不向设置页返回已存明文，不改变脚本下载逻辑。 | `PageCommandChecks.cs`：取消、修订过期、备份失败、写入冲突、刷新失败、凭据读写次数与异常。凭据测试只使用假存储。 |
| R22 | `test_modular_dev49_wiring.py` 核对生产组装、旧入口移除、默认测试入口、分号和通配符展开后的生产文件链接。原专项检查改为沿入口追踪真实用例和适配器。 | 新用例不构造主窗口或主 VM；增加的源码检查不能替代运行行为用例。 |

**保留的职责。** 主 VM 仍持有真实桌面资源并实现多项页面契约及 effects。`StartLocalRunCore` 绑定 runner 事件并实际启动；`RunChannelCoreAsync` 仍处理连接、命令准备、条件写入及回执；轮询、通知、窗口和线程调度、展示投影及部分日计划适配仍在桌面侧。未把它们改成独立进程或无界面产品。仅以业务决策是否可单独调用和验证衡量本轮，不以引用扫描或代码行数推断完全解耦。

**验证边界。** 本地只做 Python 回归、Roslyn 语法解析、XML、工程引用与差异检查。新 C# 行为用例未编译执行；WinUI 构建和异常日志门禁待单独授权后通过 Actions 核验。已安装的 dev.49 不含本轮或 250 毫秒提示调整；真机清单见第七节及独立悬停计划。

### R22 审查修复与最终检查

- 旧日计划的 `ProbeAsync` 改为可调用实例预检的局部函数，并在等待后、占用前复查原通道和目标。旧日计划和新版日历均检查停止代次；MCP 整轮停止也转交尚在预检的请求，`isRunning` 仍反映实际运行状态。
- 停止整轮时取消记录重试，不提前释放待结算的日历绑定。已写出且等待回执的会话在 `Begin` 后按原模式补发一次停止，保留显式升级为完整停止的行为。未获启动授权、没有命令且仅等失败记录重试的会话由原账本结算。原有五个启动失败调用和新增的未派发停止调用分别精确检查关联号。
- UI 单通道和 MCP 追加共用 `CanAdmitRemote`，检查并发上限及同一主机和代理端口占用；MCP 追加不再跳过实际通道验证。发起自动切回主控前，在 UI 线程复核批次身份与停止标志。
- 最终非编译结果：模块化 449/449（含保留的 HelpTip 检查），脚本设置 19/19，打包及 CI 配置检查通过。Roslyn `ParseText` 解析 41 个新增或改动 C# 文件，语法错误 0；25 个 XAML 的 XML 解析通过。RunnerMemoryChecks 与 CalendarV2Checks 分别展开 190、24 个显式源码链接，无缺失、重复；375 个页面契约成员签名核对无缺失。
- 扫描 90 个视图文件与 13 个 MCP 服务文件，未发现直接引用主 VM；20 个 Application 文件未发现主 VM 或 WinUI 直接引用。`git diff --check`、21 个未跟踪文件行尾检查通过，暂存区为空。未提交、推送、触发 Actions 或安装。
