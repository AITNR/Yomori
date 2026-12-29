# Yomori 四层八域：R11–R16 实施计划

状态：方案 1 已确认；R11–R16 本地迁移及非编译回归已完成，尚未通过云端构建与真机验收。工作树 `D:\yomori\.worktrees\dev38-r2-r4`，分支 `refactor/dev38-r2-r4`。起点为 `9a0f5d85353fae9511d196d269a9bc2027f4052b` 加上本地未提交的 [R5–R10](dev45-r5-r10-plan.md)；不能用远端同名分支替代当前工作树。下文应用路径相对 `winui3/src/Yomori.App/`，计划部分行号按本地起点，实际接入点见文末。

## 目标和执行顺序

沿用调用入口、业务层、能力接口、适配实现四层。业务层内分应用用例和纯规则，不新增工程或 HTTP 服务。按任务管理、计划调度、脚本管理、执行环境、任务执行、远程桌面、日志与反馈、应用管理分配状态所有权，不按文件数量验收。保留 App → Core、现有 WinUI 绑定与 Rust 代理、五种桌面模式、文件格式和协议。

确认后按 R11a → R11b → R11c → R12 → R13 → R14 → R15 → R16 顺序执行。每步先固定已有行为和失败用例，切换生产入口，验证后移除旧写入或转发。一次只替换一个实际操作，不保留双写、双派发或两份可变运行状态。不以改名、搬文件或去掉测试断言代替迁移。提交、推送、云端构建、发布和设备操作不包含在本计划的本地开发授权内。

## R11：普通配置只有一个运行期提交入口

### R11a：先迁移四类轻量保存

**现状。** `ViewModels/MainViewModel.cs` 的 `SaveHomeBanner`（1796）、`SaveWindowPreference`（1908）、`SaveCloseAction`（1931）、`PersistSurfaceToggle`（6637）直接调用 `_configManager.Save`。不能统一替换成 `SaveNow(syncStartup: false)`：`Application/Configuration/ConfigSaveCoordinator.cs` 中 `ConfigFileCommit.Write` 仍会重排任务、重建列表；完整保存还会确认自动保存版本、协调代理端点并通知订阅者。

**接入。** 在现有 `ConfigSaveCoordinator` 增加轻量提交方法，复用 `Run` 的配置线程调度、重入拒绝和退出冲刷逻辑；由窄宿主能力提交当前 `Config` 的隔离副本，复用 `ConfigManager.SnapshotForSave` 和 `SaveCore` 的临时文件替换。常规完整保存与轻量保存共用串行入口，不共用副作用。轻量写入仍是同一份完整 JSON，不引入第二份偏好文件，也不承诺文件只包含某个字段。

- 在配置线程核对目标和旧值。由协调器保护应用与回拨，恢复原有通知抑制状态；拒绝同步重入，不在回调内等待当前提交。轻量写入不调用完整保存的 `BeginExplicit/EndApply`，不消费 `ConfigAutoSaver` 的待存任务版本，不重置去抖计时，不触发自启同步、端点重绑或全量保存通知。保存期间产生的新编辑和退出冲刷不得丢失。
- 背景图与关闭动作：同值直接成功；写失败只恢复本次修改并返回失败。窗口位置、侧栏及导航：沿用 `_windowPreferencesPending` 和 `FlushWindowPreferences`，失败或忙碌保留待重试标记，成功只确认已纳入快照的修改。画面开关：运行时立即生效，写失败保留当前选择并记录诊断，空 ID 不借用默认通道；若目标被替换，不向新实例写旧偏好。
- `MainViewModel` 构造函数（199–215）的 `ScriptTaskIdentity.Migrate` 发生在 `Tasks` 和运行期协调器就绪前。作为启动迁移单列并限制调用位置，不强行提前构造宿主。配置加载修复、导出和日历文档不改走普通配置事务。

**验收。** 四条运行期路径不再直接调用存储。测试计数验证一次实际修改至多发布一次；在任务有待保存版本、保存回调重入、文件锁定和退出冲刷时验证版本、重试及回拨。比较写前写后的任务顺序、对象身份、启动项调用次数、保存通知次数和重新加载的偏好值。

### R11b：通道删除共用规则，保留入口差异

`MainViewModel.RemoveChannelAsync` 与 `Services/YomoriMcpServer.Configuration.cs:RemovePublicChannel` 复用 `Application/Editing/ChannelRemovalPlan` 的只读准备、确认后复验、单次提交和失败恢复。将处理策略显式区分为改派、保留未知归属、删除关联任务；仅 MCP 现有 `channel_remove` 使用删除关联任务策略，不把它变成界面默认值。保持原授权、可选修订校验、错误码及 `removed_tasks` 计数口径。取消不改动任何集合；旧收尾项不改派，日历绑定不改写。

在配置所属线程复验源和目标实例、任务身份与顺序、忙碌状态、修订。对于过去仅检查配置忙碌的 MCP 删除，拟在运行中或 RDP 忙碌时也拒绝并返回 `MCP_CONFIG_BUSY`，不静默删除活动通道；这是需要确认的行为变化。保存成功后由宿主复用 `MainViewModel.ChannelRemoval.cs:CaptureRemovedChannelResources`，只释放原实例，按入口刷新列表与任务修订。保留 MCP 不同步开机自启的选项。文件已替换后刷新失败只记录并报告，不回滚文件、不再次提交。

**验收。** 分别覆盖取消、陈旧确认、忙碌拒绝、空通道、改派、保留未知、MCP 级联删除、最后一个通道、锁文件回拨、同 ID 重建和刷新异常。失败前后比对任务及收尾项、选择状态、自动保存意图和释放次数。

### R11c：任务编辑事务

沿 `YomoriMcpServer.Configuration.cs:EditPublicTask/MovePublicTask`、`MainViewModel.LegacyTasks.cs`、`Application/Editing/TaskMoves.cs` 和 `ApplyTaskToggles.cs`，依次迁移排序、移动、增删改与子任务编辑。入口将协议序号或页面令牌解析为稳定目标和预期修订；应用用例复核作用域、任务身份、目标顺序及收尾规则，再通过 `TrySaveEdit` 提交。MCP 不接收活集合，不伪造 UI 撤销记录。保持全局 1 基序号和原有协议；页面保留 20 步撤销和跨通道恢复，外部修改导致旧目标失效时拒绝错误回放。

**验收。** 相同输入在两入口产生相同的排序和归属；保存失败还原源、目标、子任务及序号。覆盖重名、跨通道误选、旧修订、同值、重复请求与写失败。普通配置、日历文件分别只有一个提交机制，不跨文件伪造原子事务。

## R12：任务执行域接管运行协调

1. **启动与登记。** 从 `MainViewModel.Start/StartLegacyTasks/StartCore/BeginRunBatch` 和 `MainViewModel.McpConfiguration.cs:McpStartHost` 提取运行命令与只读快照。沿用 `Application/Runs/McpTaskStart.cs` 的入口选择差异和 `RunLifecycle`，区分新批次与追加通道。将 `RunLifecycle.Overflow` 依赖中文原因文本的判断改为由规划端给出类型化原因，展示文字不参与决策。`App.xaml.cs` 组装同一个协调器；现有 `Services/RunCoordinator.cs` 中的观察器不是执行器。
2. **派发与停止。** 从 `RunChannelCoreAsync`、`Stop`、`StopScope` 分步迁移准备、授权、发送、停止决策。本机运行器、代理网关、配置线程和会话租约仍由宿主提供。准备等待后及传输前核对批次、会话实例、命令、目标、代次、停止状态及日历授权。保留 `IConditionalCommandWriter` 和真实传输回调；条件失败不降级，送达未知不重发，不跨网络等待持有全局锁。
3. **终结与投影。** 从 `FinishRunPart/FinalizeRunSummary` 迁移批次结算顺序及通知条件。`RunBatch` 与 Core 的 `RunHostSettlementLedger` 仍是唯一结算依据，P3 只观察，P5 只接纳宿主实际结果。接纳后发布只读状态；任务、单通道与整轮通知独立，日志与通知失败不重启或重复结算。实际 UI 刷新和窗口退出仍在宿主，回调后检查批次未切换。

**验收。** 无主窗口、使用可控宿主运行新批次和追加场景，记录授权、实际写出、接纳、通知、资源释放次数。覆盖准备失败、停止先到、重复及乱序回报、失效代次、送达未知、旧批次迟到和通知失败。启动请求获准、代理收到和进程退出分别断言。

## R13–R16：按入口替换并移除旧依赖

| 阶段 | 生产接入和数据流 | 退出条件 |
|---|---|---|
| R13 调度 | `MainViewModel.CalendarClock.cs:OnCalendarClockTick/DrainCalendarDispatchQueueAsync` 只适配时间与取消；将 `CalendarDispatch.cs:StartCalendarSlotAsync` 和 `MainViewModel.DailyOrchestration.cs` 的业务协调迁入调度用例。`CalendarCoordinator` 生成候选，`CalendarStore.TryClaimMany` 锁内复验修订并占用，匹配获准集合后调用 R12 入口。 | 可注入时间验证跨日、时钟跳变、重复触发、部分占用、过期修订和失败收敛。交接不等于送达，只有获准通道可发；旧队列与 MCP 指定任务不强套日历占用。 |
| R14 MCP | 按 `YomoriMcpServer.Configuration.cs`、`.Orchestration.cs:SaveCalendar`、任务、脚本、诊断、画面等工具分批替换 `_vm`。协议层保留鉴权、字段校验、游标、错误映射；日历写入检查与刷新交由调度用例，画面与窗口请求交给专用宿主。 | `App.xaml.cs` 不再给 MCP 注入整个主 VM；不通过包装类取回主 VM。验证权限拒绝无副作用、旧 RPC 响应兼容、只读查询不创建连接。 |
| R15 页面 | 将 `HomePageModel`、`BooleanSettingsModel` 及 `MainViewModel.LegacyTaskPageSession` 所需快照和命令移到独立契约。依次迁移首页、任务、通道、设置、日历、日志、统计及向导；窗口只保留导航、公共展示和调度。 | 页面使用快照和窄命令；卸载退订，旧回调不刷新新页面。保留日历模式下首页与设置页不同的偏好展示、撤销和多画面布局行为。 |
| R16 适配与验收 | 对照 `SurfaceCoordinator`、`SurfaceCapabilities`、`ScriptRunner`、`ScriptPackageWorkspace` 拆分显示、输入、脚本准备、执行与文件操作。移除已替代的转发、重复订阅和临时宿主依赖；保留具体实现差异。 | 业务接口不传纹理或窗口句柄；释放预览不停止任务。P12 只读。检查所有入口真实依赖及无窗口用例，不能只看 Application 目录的字符串匹配。 |

## 验证、交付与停止条件

- 每个切片增加 `winui3/tests/RunnerMemoryChecks` 行为检查，按需接入 `TaskEditingChecks.cs`、`ChannelRemovalChecks.cs`、`TaskMoveChecks.cs`、`McpConfigurationRpcChecks.cs`、`RunCoordinatorChecks.cs`、`DispatchObservationChecks.cs`、`SurfaceMountChecks.cs`；核对项目链接及 `Program.cs` 默认入口。测试可替代外部能力，不复制生产决策逻辑。
- 本地仅做非编译检查：`git diff --check`、未跟踪文件检查、C# 语法解析、`python -B -m unittest discover -s winui3/tests -p "test_modular_*.py"`。重点更新 `test_modular_saves.py`、`test_modular_entry_boundaries.py`、`test_modular_dev45_boundaries.py` 等，新增违规不得增长，迁移后删除对应例外。
- 编译和 Windows 行为测试仅在另获授权后通过 GitHub Actions `verify-shared-rdp-rollout.yml` 验证，按运行 ID、`headSha`、作业和测试结果核实。需要提交推送时先核对远端、暂存范围及 `winui3/CHANGELOG.md`。未执行的检查单列，旧结果不得替代新代码验证。
- 真机验收另行授权：五种桌面模式、切换预览和重新连接、输入锁、任务实际退出、通知及资源回收。执行与观察分开，不以帧事件、日志文字或请求成功认定执行结束。
- 发现错目标、重复写入/结算、回滚丢失原编辑或需要改变未列出的协议语义时停止扩大范围。回退仅针对当前切片；运行中的批次不切换实现、不重新派发，不覆盖此前本地改动。

## 实施记录：本地工作树

| 阶段 | 已接入的生产路径 | 保留在宿主的工作 |
|---|---|---|
| R11a | 背景、窗口偏好、关闭动作和画面开关调用 `ConfigSaveCoordinator.TrySavePreferences`。与完整保存共用配置线程和重入保护，但不确认待保存的任务版本。`ConfigFileCommit.Write` 也改在隔离副本上规范化；写失败恢复原列表与顺序。 | 宿主保留窗口偏好版本与重试、各偏好的回拨策略、启动项同步和启动时 `ScriptTaskIdentity.Migrate`。 |
| R11b/c | UI 与 MCP 共用 `ChannelRemovalPlan`，MCP 在运行或 RDP 忙碌时返回 `MCP_CONFIG_BUSY`，空闲时计入关联收尾项。MCP 的增删改、排序和移动接入 `TaskListEdits`；旧任务页列表编辑复用 `CaptureRestore`，子任务复用原保存入口。 | UI 仍管理草稿、选择和撤销，部分编辑动作仍由宿主执行。保存提交后按原资源实例清理；不把刷新异常当作文件回滚。 |
| R12 | `RunLifecycle` 负责启动路由、旧队列登记、派发顺序、停止和结果接纳后的发布顺序。并发截断使用 `ExceedsParallelLimit`。`RunBatch` 和 `RunHostSettlementLedger` 仍是唯一结算依据。 | `MainViewModel` 维护会话、调用代理预检、条件写入和本地运行器，执行真实释放、通知与退出。没有在 `App` 中创建第二个有状态协调器。 |
| R13 | `CalendarSchedule.Advance/Claim/Dispatch` 处理时钟分类、跨日去重、候选与实际占用匹配，以及新建或追加。日历仍由 `CalendarStore.TryClaimMany` 锁内复验；旧日计划仅共享派发分支。 | 定时器、异步预检、代次取消、计划物化、绑定、失败收尾与旧日计划的占用规则仍在宿主。 |
| R14 | `App.xaml.cs` 组装任务启动、队列、状态、桌面、编辑、脚本和日历端口。`YomoriMcpServer` 不再接收主 VM。读取运行状态只查现有代理；显式连接预检后复核原通道实例及目标，UI 线程不等待旧监听关闭。 | 协议层保留授权、字段验证及错误映射。编辑端口复制集合但保留对象身份；脚本登记跨异步等待使用深复制并在提交前复验。 |
| R15 | `PageContracts`、`SettingsPageContracts`、`SurfacePageContracts`、`LegacyTaskSession`、`WindowContracts` 按页面分开。窗口读取外观、位置和会话快照；编辑器按租约退出。 | 主 VM 仍实现宿主契约。日志使用稳定只读集合，统计保留原结果身份；任务和通道部分契约仍提供模型引用，不是全量不可变快照。 |
| R16 | `SurfaceFrameSubscription` 对重复挂载、部分订阅失败和旧租约分别处理；`SurfaceInputPolicy` 独立判断输入。`ScriptRunner` 拆开属性检查、准备、启动、子进程确认；`ScriptPackageWorkspace` 通过 `ScriptWorkspaceFiles` 执行移动和清理。 | 保留实际 FreeRDP、WGC、mstscax、文件系统和进程实现；订阅成功不代表已呈现，脚本启动不代表已退出。 |

### 审查后修复与回归

1. `RunStartGate` 保护同步登记，批次和追加通道先登记再通知。单通道预检前释放租约，不跨网络等待持有。MCP 保存前后复核启动、传输状态，并拒绝在保存回调中从新建切换到追加或反向切换。
2. 本地获得写许可后，在状态和日志回调之后复核批次、待处理会话与停止请求。`LocalRunnerStarted` 只在 `RunAsync()` 返回后标记；日历不再根据中文状态判断本地交接。启动前停止不算交接，启动后快速结束仍算交接。
3. 完整保存失败不替换无关子任务集合；任务字段回拨遇到通知异常仍继续恢复其他字段，最后报告错误。MCP 回拨在 `finally` 还原原任务列表引用。
4. 行为用例已接入 `RunnerMemoryChecks` 和 `CalendarV2Checks` 的工程及默认检查入口，包括保存重入、文件锁、订阅者异常、停止先到、交接证据、工作区所有权和重新挂载。**本地未执行这些 C# 用例。**

### 本轮验证与剩余验收

- 修复后 7 组专项源码检查 **141/141**；完整 `test_modular_*.py` **440/440**（57.641 秒，包含专项，不累加）。`test_modular_package.py` **7/7**，`verify_tasks_script_settings.py` **19/19**，`verify_packaging.py` 通过。
- Roslyn `ParseText` 解析 94 个改动或新增的 C# 文件，语法错误 0；应用目录 25 个 XAML 文件通过 XML 解析。对照 377 个页面契约成员的语法签名，未发现缺失。按分号和通配符展开工程 `Compile Include` 后，两个测试工程分别有 169、23 个源文件，均存在且不重复。
- 扫描 90 个 Views 源码及 XAML 文件、13 个 MCP 处理器文件，未发现直接引用主 VM；12 个 Application 源文件未发现主 VM 或 `Microsoft.UI` 引用。`git diff --check` 与 20 个未跟踪文件末尾空白检查通过。上述检查不能代替类型检查、XAML 生成或执行验证。
- **当前边界**：入口已隔离，但主 VM 仍负责部分编辑、预检、调度和真实资源生命周期，尚未达到只管理窗口和公共展示的最终目标。未提交、未推送。另获授权后才可按上文流程执行 Actions 构建、Windows 行为测试和五种桌面模式真机验收。
