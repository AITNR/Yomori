# 原版 WinUI 作为 Yomori 唯一前端的改造计划

> **实施中，尚未放行。** 本文第 1–8 节记录设计目标及改造前的调用关系。当前工作树的进度见[实施记录](#实施记录)，使用入口见[候选版指南](yomori-host-workspace-guide.md)。未验收的设计不能当作当前产品承诺。

## 1. 改完以后怎么用

**双击就看到熟悉的主窗口。** 桌面、开始菜单、安装完成后启动和绿色版都一样。左侧仍是主舞台、画面、任务设置、编排、通道、统计、日志和设置。保留原有亚克力、主题、壁纸、看板娘、侧栏、顶栏、快捷操作、动画和对话框。改任务、拖动队列、看多画面都按原来的习惯操作。

- **第一次打开**，新用户走原版引导。升级用户先看到原来的内容或迁移预览。有几份数据时，按来源、最近使用时间、通道名和任务数量辨认，选定前不合并、不覆盖、不执行。读取失败会显示原因和重试入口，不能把空日历当成升级成功。
- **平时打开**，程序自动接入正在运行的后台。后台没开就按授权启动，原窗口显示「正在连接」「已连接」「需要确认权限」或明确的故障。用户无需选择工作区、记编号、点启动后端或输入命令。打开窗口本身不增加权限，不触发一轮新任务。
- **选择「仅退出界面」**，窗口进程真正退出。后台保留正在执行的任务、必要连接和已经授权的未来计划。再双击或点击托盘、通知，回到原批次、进度和日志，画面重新挂接，手动输入须重新授权。主控账户注销、系统关机或后台故障会影响运行。
- **退出全部**，先说明当前任务、连接和后续计划受何影响。可取消、等结束或明确停止后再退出。成功后后台不再调度，另行启动且已脱离队列的程序、系统远程桌面窗口和 Windows 登录会话不会被一并强杀或注销。

**只保留这一套 WinUI。** 删除新开发的独立工作区界面、用户入口、编号、选择器和手动启动面板，不留隐藏、诊断或备用窗口。原版应用内的编辑器、弹窗、全屏和画面弹出仍属同一套界面。独立 Host、控制客户端、本机通信、内部数据标识、隔离目录和已有数据继续保留。

**阅读基线。** 第 2–8 节中的「现状」和待拆文件按 `71c13dd4496fdf55abe6c57006b74721edaeffd3` 的已提交文件描述。旧窗口链接指向该提交，方便删除后追溯。并行 Web 工作的既有能力需迁回原设置页，不由本计划扩大网络授权。

## 2. 哪些能直接用，哪些会把旧主控一起带回来

本轮桌面方向取代[原入口计划](yomori-default-workspace-launch-plan.md)及[分离总计划](yomori-frontend-backend-separation-plan.md)第 11.173 节的入口安排。[候选版指南](yomori-host-workspace-guide.md)已按原窗口更新。沿用总计划的唯一写入方、隔离、A01–A18 和 S9 要求。旧记录不改写，旧包验证不能代替新入口验收。

| 基线接入点 | 已核实的行为 | 拟改与禁止项 |
| --- | --- | --- |
| [Program.Run](../winui3/src/Yomori.App/Program.cs)、[StartupRouting](../winui3/src/Yomori.App/StartupRouting.cs)、[WorkspaceLaunchStore](https://github.com/AITNR/Yomori/blob/71c13dd4496fdf55abe6c57006b74721edaeffd3/winui3/src/Yomori.App/WorkspaceLaunchStore.cs) | 无参经 `TryResolveDefault` 和 `GetOrCreate` 取得编号，显式入口经 `TryParseWorkspace`，都在旧单实例之前启动 XAML。`--legacy-ui` 确认后走原主控 | 将「要打开哪个窗口」和「接哪份数据」分开。默认只创建 `MainWindow`。旧绑定只作发现依据，不先分配空库，不恢复旧主控启动链 |
| [App 构造器与 OnLaunched](../winui3/src/Yomori.App/App.xaml.cs) | 当前 Host 分支只创建 `WorkspaceWindow` 并设置 `Home`。旧路径创建向导、Skydive、`MainViewModel`、配置保存、相对鼠标、通知和 MCP。多数静态页面入口直接指向 `ViewModel`，`MirrorCredentials` 绑定旧凭据函数 | 在创建窗口之前装配前端对象和异常处理。页面、`Home`、`BooleanSettings`、凭据和图形接口全改指向同一前端会话。保留 UI 卡死监测、主线程调度和独立脱敏诊断 |
| [MainViewModel 构造及 Initialize](../winui3/src/Yomori.App/ViewModels/MainViewModel.cs)、[日历时钟](../winui3/src/Yomori.App/ViewModels/MainViewModel.CalendarClock.cs) | 构造已创建 `RunSessionOwner`、配置、日志、统计、代理服务，注册静态探针，调用 `LoadForStartup`、`StartListeners` 和 `InitializeCalendarClockState`。`Initialize` 再开启自动保存和日历时钟等 | 前端完全不构造这份 VM，包括字段初始化、延迟单例和静态回调。只跳过 `Initialize` 仍会启动第二套服务。提取纯展示计算，写入及执行迁到 Host |
| [MainWindow.xaml](../winui3/src/Yomori.App/Views/MainWindow.xaml)、[窗口与导航](../winui3/src/Yomori.App/Views/MainWindow.xaml.cs)、[主页](../winui3/src/Yomori.App/Views/HomePage.xaml.cs) | `NavigateToCore` 用 `ContentFrame` 加载原页面。主页判断 `Program.HostWorkspace` 后隐藏快捷设置和暂停。关窗会保存、释放嵌入客户端、ActiveX 和代理 | 复用原 XAML 和导航，移除简化主页分支。重写加载、关闭与清理职责，不能靠换一行窗口构造或换 `DataContext` 完成 |

### 编译绑定和页面接口

建议在 App 端新增 `HostSession` 负责接入、状态同步和命令，`HostPageModels` 负责原窗口及各页的展示对象。名称为设计建议。依赖方向为 **原 XAML → 页面模型 → HostSession → HostClient → 本机管道 → HostState → 用例与 Windows 服务**。Host 不引用 WinUI，也不加载前端 DLL 来完成业务。

1. 核对 `App` 上的 `Shell / TaskPage / Settings / Channels / Calendar / Logs / Stats / Wizard / NotificationDetails` 和 `Renderer / Capture / SurfaceCell / RemoteChannel / MultiView`。为[IWindowShell / IWindowRunPanel](../winui3/src/Yomori.App/ViewModels/WindowContracts.cs)、[页面接口](../winui3/src/Yomori.App/ViewModels/PageContracts.cs)、[设置接口](../winui3/src/Yomori.App/ViewModels/SettingsPageContracts.cs)和[画面接口](../winui3/src/Yomori.App/ViewModels/SurfacePageContracts.cs)逐个标明读取、写入和生命周期。抽掉 `DisposeAgentSessions` 等宿主职责，将同步 `bool` 保存和有副作用的本地对象改成异步意图及可观察结果。禁止在 UI 线程同步等管道、伪造成功或用空实现通过编译。
2. `x:Bind` 按编译期类型生成。窗口 `VM` 仍满足收窄后的 `IWindowShell`，主页保持[HomePageModel](../winui3/src/Yomori.App/ViewModels/HomePageModel.cs)，[通道模板](../winui3/src/Yomori.App/Views/ChannelsPage.xaml)的 `VM.Channels`、`SelectedChannel` 和双向文本绑定使用独立草稿。变更类型时同步改 `x:DataType`、属性可见性、事件签名、转换器和模板。快照只读，文本输入不直接改权威对象。
3. 在 `MainWindow` 的 `InitializeComponent` 和首次导航前备好稳定的模型实例。未就绪时显示连接状态、禁用写入，不显示虚构的空任务。后台分批取数，UI 用 `DispatcherQueue.TryEnqueue` 按代次一次发布。保持选择、滚动、草稿和动画，拒绝已卸载页面的回调。快照回填期间抑制 `Toggled` 和双向写回，失败或取消还原开关。

## 3. 启动、单实例与权限

**现状。** [Host 入口](../winui3/src/Yomori.Host/Program.cs)解析 `--workspace`、`--tray` 和各项 `--allow-*`，创建服务并每秒驱动 `HostState.TickAsync`。[LocalPipe.Name / Listen / Verify](../winui3/src/Yomori.Transport/LocalPipe.cs)按用户 SID、会话、服务目录和内部标识命名，限制管道访问并核对对端进程、映像、用户、会话及完整性级别。[HostClient.SendAsync](../winui3/src/Yomori.Client/HostClient.cs)逐请求建连，握手核对工作标识、PID、协议、配套构建、能力和代次。[Protocol、Snapshot 与 Command](../winui3/src/Yomori.Contracts/Protocol.cs)为 1.78，配套[Rust 代理](../winui3/agent-rs/Cargo.toml)为 3.2.38。能握手不等于拥有执行权限。

**拟改启动顺序**

1. **解析 → 唤醒。** `Program.Run` 保持模型工作进程、旧代理调用、安装辅助、部署、诊断、`--rdp-host` 等合法专用分流在桌面单实例之前。未知或混合参数直接拒绝。图形自检若会构造旧主控，先改成隔离测试入口，不能绕行。旧 `--host-workspace` 及其可选 `--show-run` 只兼容严格格式、当前用户已有且匹配的绑定和所属批次，单独 `--show-run` 不合法。过期通知仅提示并回到原窗口，不创建库、不改默认、不触发执行。`--legacy-ui` 在目标包退役，旧快捷方式仅提示入口已合并并转到同一原窗口，绝不进入本地执行分支。
2. **锁定 → 识别。** [SingleInstance.TryClaim / SignalExisting / StartListener](../winui3/src/Yomori.App/Services/SingleInstance.cs)目前用会话内固定互斥体和唤醒事件，`TryClaim` 异常时会放行，新路径须改成拒绝取得写入权。拟为同一用户和登录会话设一个主窗口，受限激活通道仅传经校验的定位意图，既有窗口在 UI 线程复核后唤醒。由后台在整个持有期保留旧互斥名 `Local\Yomori.MainWindow` 作兼容屏障，不能让屏障随 UI 退出而消失。另设跨目录、跨会话的数据所有权锁，覆盖旧源与目标。重复双击、托盘、安装后启动和登录启动只让一个协调者启动后台，其他调用等待或唤醒。
3. **先接入。** 有可信绑定时，使用同套 `server` 目录读取快照，先确认当前 Host 的运行、维护、授权和未决状态。找不到绑定、旧绑定指向空目录或识别有歧义时先走第 5 节。业务读取之外，原窗口先以只读连接状态显示，后台初始化不能阻塞首屏。已在线的 Host 不因前端打开、缺少权限或版本升级而被重启。其他路径已有持锁 Host 时提示使用原套件或空闲退出后再接入。
4. **确认未运行才启动。** 新增可区分「不存在、忙、无权、错版、协议失败」的探测结果。当前连接等待 2.5 秒、请求总期限 12 秒，单次超时不能推断离线。校验组件路径、构建与目录安全，在启动锁内二次探测，确认无冲突后仅启动同目录配套的 `server/Yomori.Host.exe`，内部传绑定和托盘参数。后台仍独占[Workspace 的数据锁](../winui3/src/Yomori.Infrastructure.Windows/Workspace.cs) `.host.lock`。有限退避等就绪，重握手并比较实际 PID、启动时间和权限。若另一实例胜出，以实际快照为准，不把拟申请权限显示为已生效。
5. **失败可恢复。** 缺包、混装、访问拒绝、会话不符、锁冲突、坏数据或启动超时，在原窗口说明原因，提供重试、核对来源、修复整套程序或退出。保留草稿与最后可信状态并标「离线」，停止写入和输入。仅可自动重试只读接入。用户明确退出全部、维护或反复崩溃后禁止循环拉起，后端无法确认时不另建空库、不启动旧主控。

**权限边界。** [桌面清单](../winui3/src/Yomori.App/app.manifest)现为 `requireAdministrator`，[WorkspaceStartup.Status / Set](../winui3/src/Yomori.Infrastructure.Windows/WorkspaceStartup.cs)现写当前用户登录启动项，参数只有内部标识和托盘。普通登录启动的 Host 与提升后的 WinUI 可能完整性不同。首版建议保持原 UAC 行为，主程序与 Host 同用户、同会话、同完整性运行。取消系统提权就停止本次启动。登录自启另经明确同意设置同级、同账户的受支持入口，未验证前禁用冲突的自动拉起并提示，不能放宽管道检查。只迁移本程序可证实拥有的启动项，备份原值，冲突不覆盖。通道代理仍按原管理员要求单独核验。

- 新装和未确认迁移先启动无执行授权的后台，且新增只读检查模式须早于任何配置创建、恢复与升级。正常模式按已批准的长期范围恢复本机执行、指定通道和计划，界面显示实际生效范围。仅保存「允许本机队列」不足以授权后台启动程序。`HostState` 构造会在本机或代理执行开放时调用 `AuthorizeInstalledPrograms`，须先核对程序集合、路径、文件身份和摘要，新增或替换文件不能借重启自动获权。
- 手动输入、回放、修复、截图、自动连接、断开或注销、外部控制分别核对，原有一次性授权不转为长期授权。延续现有依赖和互斥，例如输入依赖图形，自动连接依赖代理和图形。权限不够时由对应操作说明影响、申请并复验。当前启动参数固定，需换权限时仅在空闲、用户同意后有序重启并重接，撤销高风险能力须即时阻断后续动作。不开新监听，不自动延长已有外部访问。

## 4. 原页面与 Host 能力对照

下表中命令均按[HostState.DispatchAsync / Write / Project](../winui3/src/Yomori.Host/HostState.cs)及其分文件核对。命令存在只说明已有接入点。**原功能未对齐就不切默认入口**，联调版对缺失能力明确标出原因，禁止转调旧服务。

| 原版界面或功能 | 当前可复用 | 拟补齐的行为 |
| --- | --- | --- |
| 主舞台、顶栏、右栏、通道独立操作 | `snapshot`、`preflight`、`start`、`stop`、`stop-script`、`activity`。[首页数据源](https://github.com/AITNR/Yomori/blob/71c13dd4496fdf55abe6c57006b74721edaeffd3/winui3/src/Yomori.App/ViewModels/WorkspaceHomeSource.cs)的开始与暂停仅导航 | 恢复原状态文字、进度、自动切换、停止范围、执行前确认。补批次和单通道暂停、继续、能力回执及不可暂停阶段。现有 `resume` 是退出维护，绝不能绑到继续任务 |
| [任务设置](../winui3/src/Yomori.App/Views/TaskWorkspacePage.xaml.cs)、[编排](../winui3/src/Yomori.App/Views/DailyOrchestrationPage.xaml.cs) | `save-task`、`save-child`、`move-entry`、`calendar-rule`、`undo`、`automatic` 等。[LocalCalendar.Edit / LastEdit](../winui3/src/Yomori.Infrastructure.Windows/CalendarEdits.cs)已有最多 20 步撤销 | `ICalendarPage.CreateCalendarEditor/CreateTaskLibrary` 返回本地编辑器。改为带版本的只读详情、草稿和领域命令。补完整任务字段、引用、等待、跨队列移动、每日/每周/指定日期及休息日。一次拖动一次撤销，恢复通道和顺序，不撤销运行和画面布局 |
| 脚本库、子任务、标注、下载与更新 | `catalog`、`package-check`、`package-install`、`task-paths`、`arguments`、`save-replay`、`update-check`、`update-download` | 保留目录搜索、选择本地目录、手动追加空任务并聚焦、专用脚本配置和日志预设。现有程序范围限受控目录，补显式选定原安装目录的校验、原位更新和失败还原。分别验证坐标、模板和控件识别。应用安装另走维护确认 |
| [通道与账户](../winui3/src/Yomori.App/Views/ChannelsPage.xaml.cs) | `channel-target`、`configure-channel`、`preview-removal`、`remove-channel`、`inspect-agent`、`repair-agent`。[WorkspaceAgents](../winui3/src/Yomori.Infrastructure.Windows/WorkspaceAgents.cs)读取独立目标清单 | 补创建账户、分辨率、输入锁、部署与卸载、登录任务、凭据和删除迁移的受控命令。核对目标账户、会话、端口、代理载荷、触发器和在线代次。远程预检只读，本机修复确认后复查同一目标再接续，旧值不得套用到新账户 |
| 设置、引导、关闭偏好 | `profile`、`settings`、`complete-wizard`。[WorkspaceConfiguration.Edit / CheckCurrent](../winui3/src/Yomori.Infrastructure.Windows/WorkspaceConfiguration.cs)仅开放部分字段 | 补外观、窗口、开发者、运行收尾与系统设置的完整读写、验证、撤销和错误回显。原引导读后台状态，重看不重置已选权限。不在前端改系统策略、写旧配置或直接读取密钥 |
| 单路、多画面、截图及 Skydive | `surface-*`、`manual-input`、`shots`、`shot-part`、`sky-review`、`control.live` | 复用原布局和交互，另验五种模式、授权、失焦和真实输入。原有紧急停止与撤权在后台有效，未获本机确认的委派不执行。详见第 7 节 |
| 统计、日志、异常和通知 | [ILogsPage / IStatsPage 实现](https://github.com/AITNR/Yomori/blob/71c13dd4496fdf55abe6c57006b74721edaeffd3/winui3/src/Yomori.App/ViewModels/WorkspacePageSource.cs)、`history`、`stats-page`、`script-lines`、`findings`、`notices`、`read-notice` | 现有归档来源返回空集合，打开目录有限制。补历史检索、原始归档、详情回放、未读与清除语义。GPU 模型由后台按需共享和释放，展示失败不改结算。任务、通道、整轮通知分别按开关去重，代理静默 |

**要查到页面内部。** [任务库恢复](../winui3/src/Yomori.App/Views/TaskWorkspacePage.Library.cs)直调 `OrchestrationBackup.RestoreCalendarV2`，[异常分析缓存](../winui3/src/Yomori.App/Views/StatsPage.ErrorLog.cs)、[设置目录](../winui3/src/Yomori.App/Views/SettingsPage.xaml.cs)和[日志目录](../winui3/src/Yomori.App/Views/LogsPage.xaml.cs)使用旧 `AppPaths`。连同对话框、快捷键、后台回调、脚本设置和菜单一并扫描。改由后台处理备份恢复、受限目录解析、缓存与凭据，不能只替换 `App.ViewModel`。

## 5. 升级后沿用数据，切换前先证明不会双写或重跑

### 5.1 发现来源与防止误建空库

- **原主控。** [AppPaths.ResolveBaseDir](../winui3/src/Yomori.App/Services/AppPaths.cs)从程序目录向上查找配置或资源，最多检查八层。识别实际运行目录、安装记录和用户明确选择的原目录，区分安装版与绿色版。不能从新包路径推定唯一来源，不能把只含 `assets` 的目录判为已找到完整数据。核对 `config.json`、`daily_orchestration.v2.json`、旧日历 `daily_orchestration.json`、配置内旧队列、引导标记、日志、统计、备份和脚本引用。
- **试用版。** `WorkspaceLaunchStore.Binding` 按当前用户和应用目录摘要读取 `WorkspaceLaunch/.../default.id`，数据在 `%LOCALAPPDATA%/Yomori/HostWorkspaces/<内部标识>`。原绑定、孤立目录、只建过编号的空壳和真实使用过的库分别识别。保留已有 `host-settings.json`、操作记录、恢复标记、撤销、代理清单、脚本包、通知与历史。目录名和内部标识不作为用户操作项。
- **判定。** 新增只读发现器，先检查目录归属、重解析点、可读性、格式和锁。无历史证据才走全新初始化。单一且完整的已绑定库直接接回。仅有旧数据时自动准备预览，确认后迁移。多份有效来源、空绑定旁有旧数据、目录搬迁或同名冲突时，在原窗口提供一次性「找回原数据」流程，按来源位置、最近时间、脱敏通道、任务数、下一计划和未决状态辨认。选一份为主，其他保留，明确选择的差异另做预览。取消则不写、不运行，可稍后重试。损坏、无权或有未完成事务时先恢复，不能创建默认数据掩盖故障。

### 5.2 迁移事务与失败恢复

**已有边界。** [ConfigManager.LoadForStartup / LoadForWorkspace](../winui3/src/Yomori.App/Services/ConfigManager.cs)会涉及恢复、旧队列升级或创建默认文件，不能拿来只读探测原件。现有 `preview-import/import-calendar` 只面向受限 V2 副本，要求空目标，拒绝绑定和非保留连接的收尾等情况，导入时关闭自动模式并清空 `Runs`。`ProfileView.Migrated` 仅反映旧队列升级是否有备份，不能证明全部生产数据已接管。

**拟新增 Host 迁移用例**，由同一安装套件的受限迁移模式执行，先于常规服务装配，期间禁用调度、代理监听、自动连接和外部写入。前端只提交确认过的来源引用、预览摘要和决策，不接受任意路径覆盖。每步记录事务号、状态、校验摘要和可恢复位置，写临时文件、刷盘、同卷原子替换。跨文件以持久事务记录和最终绑定为准。

| 阶段 | 动作与通过条件 | 中断处理 |
| --- | --- | --- |
| 冻结 | 核对同用户各套件、启动项、旧互斥、Host 锁、代理目标、脚本目录与活动批次。已有 Host 先正常进入维护、空闲退出。旧主控退出后按固定顺序独占来源和目标，复读版本、文件身份及摘要 | 有活动、未知派发、下载、旧写入者或锁归属不明就等候或中止。老版本不认识新锁，须同时处理已知旧自启和并存进程。无法可靠排除并发时不开放执行 |
| 备份和转换 | 受限目录内保留原程序整包及源、目标、绑定、启动项的不可覆盖备份与哈希清单。仅操作暂存副本，复用[LegacyQueueRetirement.Upgrade](../winui3/src/Yomori.App/Services/LegacyQueueRetirement.cs)、[CalendarImport.Preview / Backup](../winui3/src/Yomori.App/Services/CalendarImport.cs)和[CalendarStore](../winui3/src/Yomori.App/Services/CalendarStore.cs)。对旧队列、V2 共存、删除中断逐项恢复和去重 | 空间不足、文件被占、来源变化、歧义或无法无损转换即保留原件和原因。下一次按事务号重新校验，不能重复导入 |
| 核对 | 对比任务与子任务身份、通道引用、每日/每周/指定日覆盖、休息日、等待顺序、路径、时间、撤销、认领和统计。展示未匹配、需重授权和暂不支持的条目。用固定时钟对比今天及后续计划，确认没有遗漏或新增 | 未解决冲突禁止切换执行权，禁止按显示名猜账户、按同名文件换脚本或吞掉未知字段。既有库不原地试写 |
| 切换 | 原有有效 Host 库优先保留内部身份，升级副本通过后按事务恢复或替换。原主控数据迁入独立新目标。复核源目标未变，发布数据和唯一权属记录，最后原子更新绑定。重开后仍保持暂停，核对快照、计数、未决运行、权限与下次计划，再显式恢复授权范围内的未来执行 | 发布前失败继续使用原绑定。发布中崩溃根据事务阶段、清单和绑定完成或撤回，期间两端均禁止调度。发布后未确认只读重试，不补跑错过时段。重复启动不得新建副本或二次认领 |

**需要单独处理的内容**

- 配置保留显式选项和未知字段，缺字段才按原默认值补齐。窗口外观、关闭策略、应用更新渠道、系统代理偏好、脚本镜像、三类通知、任务结束动作、隐私与引导状态逐项比对。`Profile.Version`、`Settings.Revision`、日历 `Revision` 分开校验。禁止把旧自动启动队列转成自动执行授权。
- 迁移保留任务、时段、队列、通道和绑定的稳定身份，以及已执行、已认领、失败和未决证据。配置与日历联合修改用同一事务，不让旧撤销栈覆盖新修订。已存在的运行与通知只读归档，历史统计按来源和批次去重。脚本目录尽量原位保留，无法校验的外部路径保留原引用并阻止执行，等用户重新指定或授权，不复制覆盖脚本配置。
- [RdpCredentialStore.Read / WorkspaceKey / WorkspaceStatus](../winui3/src/Yomori.App/Services/RdpCredentialStore.cs)的旧键与隔离键不同。原库原身份继续使用匹配键。换身份时默认不搬密码，按通道显示已有、缺失、读取失败，用户确认后由[GraphicsWorker.ResolvePassword](../winui3/src/Yomori.Infrastructure.Windows/GraphicsWorker.cs)走 Windows 凭据提示，重新核对账户与目标。取消不覆盖、不删除旧键、不发起连接。已有新键冲突时禁止静默覆盖。自动连接仍须满足 `AutomaticTarget` 的独立会话、目标清单和凭据条件。
- Mirror 酱沿用[MirrorCredentialAsync / RejectMirrorIntent](../winui3/src/Yomori.Host/HostState.MirrorCredential.cs)配套 UI 单次确认和隔离保存。GitHub 令牌、更新代理凭据、Skydive 登录和外部令牌单独核对或重新授权。凭据不进迁移清单、明文备份、命令行、操作记录、快照、异常或日志。含敏感内容的旧文件只允许本机受限加密备份。凭据库与文件事务分开，仅对本次新建且能核实的条目做补偿。

## 6. 同步与执行，断线不能再派一次

1. **建立视图。** 单一订阅读 `HostClient.ReadSnapshotAsync`，按 50 条分页，保持首个 `Cursor(Epoch, Sequence)`。日历修订、日期、有效规则或配置版本改变就丢弃拼接并重取，持续变化提示重试。日志、通知、历史、异常和截图按需另取，结果须匹配原代次、批次和页面。避免全量模型逐帧刷新。
2. **处理漏事件。** `HostState.Changed` 仅保留最近 128 条变化提示。`WatchAsync` 在空闲时约每 750 毫秒轮询 `changes`，有变化或 `resync` 就重读快照。拟把它与旧窗口轮询收敛为一个循环，检测序号倒退、跳号、代次改变、慢消费和连接异常。缺口全量重建，合并重复提示，定期对账活动批次和今日范围。旧请求晚到直接丢弃。重连先恢复权威状态，再核对草稿与未决操作，不重放旧事件、输入或通知。
3. **提交编辑。** 日历命令带修订，配置命令带所需修订和 `Profile.Version`，通知总开关用 `Settings.Revision`，今日操作还核对 `ExpectedDay` 与 `Scope`。Host 复核目标、权限和运行状态，落盘后发变更。离线、冲突或刷新失败保留本地草稿和原基准，展示差异、重载或明确重新应用。不能换上最新修订自动覆盖。两个客户端可以用配套控制端和 UI 制造冲突，不再需要第二套界面。
4. **意图与回执。** `Request.Id` 只关联一次响应，进入 `Write` 的写操作按 `Command.Operation` 关联持久记录。同意图返回原记录，不同参数冲突。发送前在本机仅保存无敏感参数的待核对索引。响应丢失、超时、`MayHaveApplied` 或写后刷新失败时，显示「结果待核实」，按原操作查 `operation`、`diagnostics`、批次与历史。`unknown` 不代表没执行。有明确成功但刷新失败时只重读。`stop`、维护、租约及凭据等并非全部经过 `Write`，分别查实际状态或重新确认，不假设统一幂等，不盲重发。
5. **单一执行链。** `TickAsync → LocalCalendar.AdvanceAsync` 与手动 `start` 汇入 Host 校验，[LocalCalendar.Claim](../winui3/src/Yomori.Infrastructure.Windows/LocalCalendar.cs)通过 `CalendarStore.TryClaimMany` 认领。[RunOwner.Start / Stop / StopScript / Settle](../winui3/src/Yomori.Application/RunOwner.cs)统一管理批次和通道。[AdmitAgentAsync](../winui3/src/Yomori.Host/HostState.AgentAdmission.cs)在等待、修复或重连后复核身份。按批次、认领、通道、命令和代理代次对齐回执。拒收、下发前异常、迟到 ACK 和重复终态分别记账，单通道一次有效结算，整批只收尾一次。前端没有第二个日历时钟、执行器、通知发送器或统计写入者。
6. **区分窗口丢失和后台丢失。** 前者重接同 PID 和代次。后者核对操作文件、恢复标记、代理回执与真实进程证据，利用[TickRecovery](../winui3/src/Yomori.Host/HostState.Recovery.cs)恢复观察。证据不足时锁住冲突操作，说明已知事实。`acknowledge-interruption` 仅在用户核实且后台允许时确认中断，解除维护另行确认。不得把确认当完成、自动重发或按进程名结束程序。

## 7. 画面、输入和退出由谁负责

**原版 UI 管布局，Host 管连接。** [单通道页](../winui3/src/Yomori.App/Views/RdpChannelPage.xaml.cs)改读会话快照和显示句柄，不持有真实 `RdpChannelSession`。[多画面页](../winui3/src/Yomori.App/Views/RdpMultiViewPage.xaml.cs)保留 `RelayoutWithFlip`、分隔条、主副切换、冻结模糊图和 16:9 布局。换主画面、全屏和弹出只改变显示归属。冻结图只用于过渡。

1. 原通道连接对话框沿用[ConnectGraphicsAsync 的逻辑](https://github.com/AITNR/Yomori/blob/71c13dd4496fdf55abe6c57006b74721edaeffd3/winui3/src/Yomori.App/Views/WorkspaceWindow.Graphics.cs)。核对用户确认、目标、模式、配置和代次，调用 `surface-prompt → surface-prepare → 等待 ready → surface-connect`。已存在实例优先重新挂接，等待超时先查原操作。[StartSurface / SurfaceControl / TickSurfaces](../winui3/src/Yomori.Host/HostState.Graphics.cs)和[GraphicsSession.Mount / Unmount](../winui3/src/Yomori.Infrastructure.Windows/GraphicsSession.cs)继续负责实例唯一性、查看者身份和过期回收。
2. 从[RenewAsync / UnmountAsync](https://github.com/AITNR/Yomori/blob/71c13dd4496fdf55abe6c57006b74721edaeffd3/winui3/src/Yomori.App/Views/WorkspaceTile.cs)提取挂接、续租、捕获与纹理释放。会话按代次、通道、实例、租约、绑定和所属进程核实。只关显示走 `surface-unmount`，涉及直传时再核实 `surface-released`。真正断开才发 `surface-close`。释放不明时不能复用旧绑定。断线后只对仍存在的原实例申请新租约，不自动重连账户。
3. 五种模式分开验。`mstsc` 由[WorkspaceDesktop.Open / IsAlive](../winui3/src/Yomori.Infrastructure.Windows/WorkspaceDesktop.cs)追踪系统窗口，补齐原通道选择。`mstscax` 验独立窗口归属、遮挡和切页。`mstscax_capture` 验 WGC 的新像素和缩放。`embedded` 验 FreeRDP 实际协商、硬软解、AVC420/444 和呈现。`direct_gpu` 另验代理代次、适配器 LUID、纹理绑定及释放。直显须从解码至呈现均在 GPU，不能仅凭心跳或帧率判断。静默降级、串台或必须重连才能恢复均阻断切换。
4. [ManualAsync / ExpireManualGrant](../winui3/src/Yomori.Host/HostState.Input.cs)校验窗口、进程、聚焦、输入锁、目标版本和有效租约。多画面观察默认只读，控制须对当前可操作视图授权。手动、脚本、回放与 Skydive 互斥，切页、失焦、断线、锁定或退出时停发、释放按键与拖动、撤销授权。客户端消失由服务端到期兜底。输入结果不明先冻结控制，禁止补投。分别测跨屏 DPI、黑边坐标、相对鼠标、组合键和紧急停止。

### 关闭窗口、退出全部和异常结束

| 用户动作 | 前端职责 | Host 及其他资源 |
| --- | --- | --- |
| 最小化到托盘 | 保留窗口进程，隐藏并释放独占输入，降低不可见画面开销 | 仅[Host 托盘](../winui3/src/Yomori.Infrastructure.Windows/WorkspaceTray.cs)提供恢复、状态、紧急操作和退出。安装托盘失败提示并保留任务栏恢复路径 |
| 仅退出界面 | 先确认未保存草稿，撤销共享与输入，等待有界解绑，停止订阅、计时器和 UI 看门狗，释放本地纹理、捕获、弹窗与视图 | Host 继续计时、执行、代理监听、结算、归档和通知。必要连接与已授权后台观察保留，按需释放无消费者的捕获和模型资源。前端崩溃也应达到同一结果 |
| 退出全部 | 显示活动批次、下载、修复、未决结果、连接和计划。忙时等待、取消或明确停止指定范围，等待真实结算 | 空闲后 `prepare-shutdown` 冻结准入，复查同一代次后 `shutdown`。取消已进入的维护时仅在允许且由本次进入时 `resume`。核实原 PID 和启动时间对应的进程退出、锁和资源释放。超时显示未确认，不能直接强杀或报告已退出 |
| 任务成功后自动退出、注销、关机 | 沿用已保存语义，草稿或未确认操作通过 `cancel-auto-exit` 阻止自动退出，取消失败须明确提示。系统会话结束只作有界清理 | 由 Host 判定批次终态，自动退出、延迟关机和注销分别确认，不能互相替代。托盘 `TryExitWhenIdle` 与窗口退出要共用准入，不能绕过草稿或未决检查 |

将[CloseDecision.Decide / PersistFor](../winui3/src/Yomori.App/Models/CloseDecision.cs)扩充为明确的关闭选择。`OnAppWindowClosing` 先拦截，异步确认完成再真正关闭。拆开 `RequestExit`、`BeginRequestExit` 和 `Closed`，去掉旧 `TryFlushAutoSave`、`VM.Stop`、`DisposeEmbedClient`、`DisposeAllMstscaxSurfaces`、`DisposeAgentSessions` 及本地托盘、MCP 的清理路径。窗口位置等偏好提前通过版本化命令保存，不能在 `Closed` 临时启动本地服务。正常退出与异常释放都要幂等。

## 8. 先迁出逻辑，再删独立工作区界面

以下文件是**迁出来源**，实施时先给每项能力建立替代调用和回归测试，再删除对应 UI。不能按 `Workspace` 名称批量删除。

| 待拆来源 | 要留下的能力与目标 |
| --- | --- |
| [WorkspaceWindow 主文件](https://github.com/AITNR/Yomori/blob/71c13dd4496fdf55abe6c57006b74721edaeffd3/winui3/src/Yomori.App/Views/WorkspaceWindow.cs)、[启动与选择](https://github.com/AITNR/Yomori/blob/71c13dd4496fdf55abe6c57006b74721edaeffd3/winui3/src/Yomori.App/Views/WorkspaceWindow.Launch.cs) | 迁出 `LaunchAsync`、`PollAsync`、`RefreshAsync`、`SendAsync`、`QueryAsync`、`ResolveAsync`、`ShutdownAsync` 的校验、查询、授权与恢复。删除选择器、编号输入、手动启动按钮和对应跳转 |
| [主页](https://github.com/AITNR/Yomori/blob/71c13dd4496fdf55abe6c57006b74721edaeffd3/winui3/src/Yomori.App/Views/WorkspaceWindow.Home.cs)、[页面路由](https://github.com/AITNR/Yomori/blob/71c13dd4496fdf55abe6c57006b74721edaeffd3/winui3/src/Yomori.App/Views/WorkspaceWindow.Pages.cs)、[向导](https://github.com/AITNR/Yomori/blob/71c13dd4496fdf55abe6c57006b74721edaeffd3/winui3/src/Yomori.App/Views/WorkspaceWindow.Wizard.cs)、[配置](https://github.com/AITNR/Yomori/blob/71c13dd4496fdf55abe6c57006b74721edaeffd3/winui3/src/Yomori.App/Views/WorkspaceWindow.Profile.cs)、[授权](https://github.com/AITNR/Yomori/blob/71c13dd4496fdf55abe6c57006b74721edaeffd3/winui3/src/Yomori.App/Views/WorkspaceWindow.Policy.cs) | 将快照、事件游标、草稿冲突、权限及首次确认接回原页面。去掉单独开页及工作区专用构造器。保留原任务页 `TaskWorkspacePage` 和完整引导 |
| [日历](https://github.com/AITNR/Yomori/blob/71c13dd4496fdf55abe6c57006b74721edaeffd3/winui3/src/Yomori.App/Views/WorkspaceWindow.Calendar.cs)、[排序](https://github.com/AITNR/Yomori/blob/71c13dd4496fdf55abe6c57006b74721edaeffd3/winui3/src/Yomori.App/Views/WorkspaceWindow.Reorder.cs)、[子任务](https://github.com/AITNR/Yomori/blob/71c13dd4496fdf55abe6c57006b74721edaeffd3/winui3/src/Yomori.App/Views/WorkspaceWindow.Steps.cs)、[脚本包](https://github.com/AITNR/Yomori/blob/71c13dd4496fdf55abe6c57006b74721edaeffd3/winui3/src/Yomori.App/Views/WorkspaceWindow.Packages.cs) | 抽取规则、顺序、路径、回放和下载确认，接原编排、任务设置与脚本对话框 |
| 图形分文件、[截图](https://github.com/AITNR/Yomori/blob/71c13dd4496fdf55abe6c57006b74721edaeffd3/winui3/src/Yomori.App/Views/WorkspaceWindow.Shots.cs)、[异常](https://github.com/AITNR/Yomori/blob/71c13dd4496fdf55abe6c57006b74721edaeffd3/winui3/src/Yomori.App/Views/WorkspaceWindow.Findings.cs)、[Skydive 偏好](https://github.com/AITNR/Yomori/blob/71c13dd4496fdf55abe6c57006b74721edaeffd3/winui3/src/Yomori.App/Views/WorkspaceWindow.Sky.cs)、[登录](https://github.com/AITNR/Yomori/blob/71c13dd4496fdf55abe6c57006b74721edaeffd3/winui3/src/Yomori.App/Views/WorkspaceWindow.SkyAccount.cs) | 显示和输入接回原画面控件，截图、异常、登录与紧急停止回到各自页面。替换 `WorkspaceTile` 与[通道简版](https://github.com/AITNR/Yomori/blob/71c13dd4496fdf55abe6c57006b74721edaeffd3/winui3/src/Yomori.App/Views/ChannelsPage.Workspace.cs)对 `WorkspaceWindow.SurfaceLabel` 的静态依赖 |

最终删除 `WorkspaceWindow.cs` 及全部 `WorkspaceWindow.*.cs`、`App._workspaceWindow`、简版主页判定、[设置简版](https://github.com/AITNR/Yomori/blob/71c13dd4496fdf55abe6c57006b74721edaeffd3/winui3/src/Yomori.App/Views/SettingsPage.Workspace.cs)、[任务简版](https://github.com/AITNR/Yomori/blob/71c13dd4496fdf55abe6c57006b74721edaeffd3/winui3/src/Yomori.App/Views/TaskWorkspacePage.Workspace.cs)等仅服务该界面的代码。逐一审查 `WorkspaceDisplay`、预览窗、独立控制窗、`WorkspaceHomeSource` 和 `WorkspacePageSource`，保留并改接可用能力，删除无调用的旧视图。清理窗口标题、凭据提示、托盘、通知、自动化名称、启动脚本、快捷方式和错误文案中的编号操作。最终打包后检查类型、资源、激活路径和可见 UI，不能靠隐藏按钮达标。保留 Host 自身的图形工作进程、数据隔离与可独立使用的 `Yomori.Control`。

## 9. 实施阶段与放行条件

本轮已按原版主窗口方向开始实施，阶段验收另计。开发验证使用隔离副本和专用测试构建，禁止通过正式包暗开第二套窗口。先在候选构建里完成删除与验证，达标后才替换默认交付，避免用「先上线再清理」代替验收。

| 阶段 | 工作与门槛 | 失败时停在哪里 |
| --- | --- | --- |
| P0 固定基线 | 在同一版原 `MainWindow` 留存导航、主题、各页操作和关闭行为清单。按第 4、8 节逐项对照原版与试用版调用，给所有写入口、命令和资源指定唯一持有者。补齐新版测试预期 | 未覆盖的行为先补规格，保留原件与原包 |
| P1 原窗口只读接入 | 完成第 2、3 节装配、单实例、受限启动与第 6 节同步。云端编译所有 XAML，逐页打开，验证无本地业务监听、计时、配置或凭据写入。无窗口 Host 可由配套 Control 独立查询 | 仅在隔离库排查，禁止生产接管 |
| P2 编辑与迁移演练 | 补齐展示与配置、任务、日历、备份恢复和通道命令。完成第 5 节副本往返、冲突、断电与回退验证，证明未自动执行且无数据丢失 | 丢弃未发布暂存，保留源和备份，禁止开启调度 |
| P3 执行与后台 | 本机及两条测试通道验证批次、代理、暂停与停止、统计、通知、脚本更新和独立退出。关闭 UI 后继续当前批次并准确执行未来计划，重接不重复 | 停止新增派发，保留未决证据，未核实不切回其他执行者 |
| P4 图形与唯一界面 | 逐模式完成第 7 节，原页覆盖所有试用能力后按第 8 节删除窗口、入口和专用代码。验证旧链接只到原窗口，安装和绿色候选包均无第二套 UI | 保持候选构建隔离，修复缺项，不提供旧窗口兜底 |
| P5 交付复验 | 按下表完成 A01–A18、长测、安装升级、已有多份数据及回退演练。对原计划第 15 节六项逐条提交可查证据，经人工复核和另行授权再切默认、迁移生产数据 | 任一未过不放行，不删除旧数据，不发布 |

### 实施记录

本轮按 `codex/host-split-20261231` 的未提交工作树核对。`71c13dd4496fdf55abe6c57006b74721edaeffd3` 是改造前基线，不能作为候选包的 `headSha`。第 1–8 节的旧入口和迁出清单保留作历史对照。

| 阶段 | 当前能在源码核对的内容 | 放行前缺口 |
| --- | --- | --- |
| P0 | 第 4、8 节的清单已对照[原版行为基线](../winui3/tests/OriginalBehaviorBaselineChecks/BASELINE.md)和[总计划的候选版对照](yomori-frontend-backend-separation-plan.md#123-原版-winui-候选证据) | 逐页核对实际行为、录屏和所有写入者，优先复查 C02、T08、G02 |
| P1 | [桌面路由](../winui3/src/Yomori.App/StartupRouting.cs)与[应用装配](../winui3/src/Yomori.App/App.xaml.cs)只创建原版 `MainWindow`。`HostPageModels` 七个页面刷新入口共用同一 `HostSession`，另接脚本适配刷新和释放。[配套接入](../winui3/src/Yomori.App/ViewModels/HostSession.Windows.cs)先探测，持锁再查，确认未运行才启动 | 云端联编 XAML，核对单实例、重复激活、坏绑定、无窗口独立运行和实际权限 |
| P2 | [数据选择](../winui3/src/Yomori.App/HostMigrationDialog.cs)、[来源发现](../winui3/src/Yomori.Host/HostMigrationDiscovery.cs)、[切换事务](../winui3/src/Yomori.Host/HostMigrationTransaction.cs)和[离线交接](../winui3/src/Yomori.Host/HostMigrationRollback.cs)已分开。任务和通道页保留草稿，按配置版本和日历修订提交 | 副本往返、历史和认领、凭据缺失、中断恢复、两客户端冲突及原位回退 |
| P3 | [设置授权](../winui3/src/Yomori.App/Views/SettingsPage.PlanApprovals.cs)区分本次权限和长期计划。[调度](../winui3/src/Yomori.Host/HostState.PlanRuntime.cs)、[未决查询](../winui3/src/Yomori.App/ViewModels/HostSession.Pending.cs)、[关窗](../winui3/src/Yomori.App/Views/MainWindow.Close.cs)和[后台退出](../winui3/src/Yomori.App/ViewModels/HostSession.Shutdown.cs)各有独立校验 | 普通重启与显式授权重启、等待中撤权、跨日、本机与两通道实际回执、暂停和停止、退出及三类通知 |
| P4 | [画面](../winui3/src/Yomori.App/ViewModels/HostPageModels.Graphics.cs)、[授权](../winui3/src/Yomori.App/Views/SettingsPage.Host.cs)和[远程 Web](../winui3/src/Yomori.App/Views/SettingsPage.Lan.Desktop.cs)接入原页。`Views/WorkspaceWindow*` 和通道、设置、任务三份 `*.Workspace.cs` 简版已从源码移除，入口预检通过 | 仍须在安装版和绿色包核对类型、资源与全部激活路径。五种画面、单路弹窗、输入释放及 Web 撤权未在同包实测 |
| P5 | [整包驱动](../winui3/tests/check_workspace_ui.py)和[回退驱动](../winui3/tests/check_workspace_rollback.py)已改测原窗口与兼容前代。旧试用包仅作升级输入 | 当前候选提交的 Actions、安装与绿色包、真机、长测及冷回退证据均待补。S9 六项保持未勾选 |

#### 第 5 轮免编译阶段结果

窗口和脚本适配前后端改动落盘后，按当轮工作树统计。后续并行修改须另行复验，不把本轮数字算作最终构建或运行验收。

| 检查 | 当轮结果 |
| --- | --- |
| 模块回归 | 45 个模块分五组，分别为 146、131、60、121、124 项，合计 **582/582**。无失败、错误、跳过或加载失败。六组短测 98 项已包含在内 |
| 打包脚本 | [打包检查](../winui3/tests/test_modular_package.py) **17/17**，未生成候选安装包 |
| 离线专项 | [CI 清单](../winui3/tools/ci_checks.ps1)按 PowerShell 语法树核对 29 个不同的工程 XML。11 个显式脚本和 4 个自动发现脚本共 119 项，另有 10 个顶层脚本 77 项，合计 **196/196** |
| 并行检查 | `ci_parallel` 独立 **8/8** |
| 交付预检 | 普通模式退出码 **0**，`PASS source`。严格模式退出码 **2**，`BLOCKED S9 pending=6` |

清理前曾因 `FAIL retired-window` 返回 1，该阻断已解除。第 5 轮记录时在仓库根目录重跑 `py -3.11 -X utf8 -B winui3/tests/test_modular_host_delivery.py` 及同命令加 `--require-acceptance`，结果仍分别为 0 和 2。仅核对源码、工程引用、协议和验收清单，未传 `--backend`。

#### 原版行为基线与复验范围（2027-01-02）

[行为对照](../winui3/tests/OriginalBehaviorBaselineChecks/BASELINE.md#行为对照)以固定提交的原主窗口和试用窗口为参照，按 A01–A18 索引 68 个场景。[资源归属](../winui3/tests/OriginalBehaviorBaselineChecks/BASELINE.md#写入命令和资源归属)列出 60 项资源的持有者，[命令分流](../winui3/tests/OriginalBehaviorBaselineChecks/BASELINE.md#命令分流与核查边界)列出 139 条去重指令。[历史索引](../winui3/tests/OriginalBehaviorBaselineChecks/baseline.json)用于追溯旧入口。基线的「当前」列指制表时的源码。PostUnload 与 AfterParity 两次稳定归档各含基线检查 16/16，仅验证静态对照。P0 仍待逐页运行和写入核对。

以下三项在制表时标为「缺口」。PostUnload 的 1092 项未纳入 C02、T08、G02 的后续实现与验证。AfterParity 已纳入相关源码和离线检查，实际行为仍须从原页或托盘触发并取证。

| 场景 | 对应验收 | 变更后要核对的行为 |
| --- | --- | --- |
| C02 托盘 | A04、A16 | [单托盘](../winui3/src/Yomori.Host/HostState.Tray.cs)新增状态和整批紧急停止，未恢复空闲时启动。菜单打开后切换批次或操作号，旧点击不得误停新批次。停止请求与实际结算分开核对，另验隐藏、恢复、退出和托盘不可用时的回退 |
| T08 逐项授权 | A12、A13 | 在[任务页](../winui3/src/Yomori.App/Views/TaskWorkspacePage.StepPermissions.cs)选择已保存的队列和步骤。核对 `read-arguments`、`preview-replay` 后再确认 `grant-arguments`、`grant-replay`，分测拒绝、撤销、离页和过期。启动级许可不能替代逐项授权。坐标、模板、控件分开测 |
| G02 画面邀请 | A11、A13 | 从[核对外部连接](../winui3/src/Yomori.App/Views/RdpChannelPage.Invite.cs)领取 `surface-invite`，复核原目标、实例和确认码。分别验证同意、`decline-invite`、过期和离页，未明确同意断开时保留原画面 |

**C02 的时间范围。** 上表“未恢复空闲时启动”记录的是 AfterParity 快照。此后，[托盘菜单](../winui3/src/Yomori.Host/HostState.TrayStart.cs)在打开和点击时复核空闲状态、后台代次和事件序号、配置版本和日期，唤回[原主窗口](../winui3/src/Yomori.App/Views/MainWindow.TrayStart.cs)核对今日安排。只有同一后台代次、窗口在前台、无草稿和未决操作，且通过预检并由用户确认，才可提交。仍须实测取消、双击、换代和仅退出界面后再唤回。

#### 离线复验记录（2027-01-02）

以下归档位于 `C:/Yomori-LocalChecks/OriginalUI/`。每次完整运行独立读取 `<目录>/runs/<运行 ID>/summary.json`，按 `before.json` 和 `after.json` 区分输入。专项和重复执行的用例不相加。

- **代理跨绑定与单实例。** `HostMigrationChecks/test_migration_proxy.py`、`HostMigrationChecks/test_migration_mutex.py`、`HostOriginalSettingsChecks/test_proxy_recovery.py` 及关联设置、工作集和计划检查已进入两轮稳定归档的离线清单。专项交接记录的迁移、互斥和恢复组合为 52/52。它们覆盖旧绑定与原所有者分开核对、同身份就地接回、跨绑定缺口拒绝、待处理记录、发布后复查和同端点单实例边界。结果属于离线夹具和源码合同，尚未证明真实代理进程、真实账户或两个通道的行为。
- **批次、契约和阶段归档。** 百批次入口、通知容量、失败归档、同提交和实际检出字段已纳入独立脚本。验收审计已修正早期把 100 个批次误当成 300 条通知的统计方式，保留按批次和唯一通知 ID 分开计数。当前 `test_original_batch_job.py`、`test_original_batch_recovery.py`、`test_original_contracts.py` 和 `test_original_host_soak.py` 只能证明入口、合同与负例可检查，不能把合成批次或长测准备当作产品运行证据。

| 目录与运行 ID | 原始结论 | 证据与限制 |
| --- | --- | --- |
| ZeroGuard `20270102T074610-851499Z` | `FAILED` | 1606 份输入中 4 份变化。模块 582/582、打包 17/17、并行 8/8。显式 91/91、自动 89/89、顶层 179/192，离线 359/372。当时缺故障恢复作业契约。互斥脚本补直接入口后已执行 3/3 |
| StableIntegration `20270102T080944-209713Z` | `FAILED` | 1633 份输入前后相同，93 个文件。模块 579/582、打包 17/17、并行 8/8，离线 433/434（90/91、108/108、235/235）。三处卸载断言失败，外置回退检查另误拦一项 |
| PostUnload `20270102T083122-094172Z` | `FAILED` | 输入 1655 → 1656，9 份变化。草稿否决与行为基线两个入口被拦，按当轮预期计 1071/1088，不能仅按已启动项计算 |
| PostUnload `20270102T083346-147064Z` | `CHANGED` | 输入 1656 → 1657，新增 `HostSessionChecks/HANDOFF.md`。即使 1092/1092，仍因运行中变化排除 |
| PostUnload `20270102T083523-596778Z` | `PASS-OFFLINE` | 1657 份输入前后一致，99 个文件逐项收集、开始、通过均非零且相等，**1092/1092**。这是 PostUnload 三轮中唯一稳定的一轮 |
| AfterParity `20270102T090421-676573Z` | `PASS-OFFLINE` | 1706 份输入前后一致，108 个文件、48 个计分作业，**1162/1162**。运行、立即 `--check` 和独立 `audit` 均退出 0 |

早期两轮的立即复核均未发现归档后的新变化，原运行仍退出 1。ZeroGuard 的输入摘要由 `27344b804ba272475a453290896b0306de55c342de9f20325616b42afc31bf63` 变为 `d01a04bfef9921ba3ace72c148e18f67d54be7c81ff416959cd0c320bb13edfb`。StableIntegration 前后均为 `f3979d7c0325183316768e61186fb29b5ea1fca73c3fc87e73f3d5e5e99ecc68`。输入稳定只说明运行期间没有变化。

**两项定向修复。** StableIntegration 的[扩展页检查](../winui3/tests/test_modular_extension_ui.py)旧行 414、458 和[远程桌面后端检查](../winui3/tests/test_modular_settings_rdp_backends.py)旧行 65 已修正测试断言。当时的卸载专项记录为 `winui3/tests/OriginalUnloadChecks/HANDOFF.md`。核对同一同步回调中离页、代次递增、取消权限确认、重置扩展扫描、清空后端选择、作废卸载确认的顺序。两文件由 11/14 到 15/15，含相关检查的专项共 92/92。外置运行器单独修正 `test_workspace_rollback.py` 的参数顺序误拦，`StableIntegration/focused/20270102T081226-304346Z` 为 14/14。两项均保留原失败记录，未据此认定产品运行时卸载或真实回退通过。

**PostUnload 第三轮。** 输入清单前后摘要均为 `3be4f4920f59ac702fdba3d46be9275c7026536daa665d002c22d58fc920043f`。模块 583/583、打包 17/17、并行 8/8、离线 484/484（显式 91/91、自动 158/158、顶层 235/235）。其中上述两份卸载测试分别为 12/12 和 3/3，回退文件 14/14。长测准备 14 项只覆盖该版解析与夹具。验收核验器 36 项与故障恢复 12 项已计入顶层，专项 48/48、Python 3.12 重复核对的故障 12 项及标签 14 项均不另加。普通预检退出 0，严格预检退出 2，`BLOCKED S9 pending=6`。

**PostUnload 后续变化。** 按 `PostUnload/HANDOFF.md`，第三轮运行与立即复核均退出 0，独立审计通过。`PostUnload/comparisons.json` 的 `late` 随后记录任务库、基线交接和空闲观测测试三处差异。1092 项只对应上述归档。后续复验单独计数。

#### AfterParity 新增的 70 项

正式轮前后清单的 SHA-256 均为 `76bad693a4a325eb50619bef9df258d27ec7f1beff58b6bcbf61d323ff08ee95`，含工作树 1692 份和外置运行输入 14 份。相对 PostUnload 稳定轮，工作树新增 46 份、修改 39 份，外置新增 3 份、修改 9 份。按 `AfterParity/delta.json`、两轮 `expected.json` 和逐作业报告比对，原 99 个文件的 1092 个用例 ID 全部在原文件保留，新增 70 项，删除 0、替换 0。每个文件实际收集、启动和通过的 ID 一致且非空，无跳过、重复或载入错误。

| 检查 | PostUnload | AfterParity | 增量来源 |
| --- | --- | --- | --- |
| 模块、打包、并行 | 583/583、17/17、8/8 | 583/583、17/17、8/8 | 数量不变 |
| 离线显式入口 | 91/91 | 91/91 | 11 个文件，用例数不变 |
| 离线自动发现 | 158/158 | 224/224 | 18 → 27 个文件。画面邀请 8、历史统计 5、空闲观测 10、手动添加 8、操作记录 7、查找已安装脚本 6、工程覆盖 6、时段编辑 8、托盘 8，合计新增 66 项 |
| 离线顶层 | 235/235 | 239/239 | 23 个文件。长测汇总 14 → 17、验收核验器 36 → 37，合计新增 4 项 |

离线三组合计由 484/484 增至 **554/554**。Python 3.11 和 3.12 的预收集一致。故障恢复 12 项已在顶层，3.12 复核及标签检查 14 项不另加。普通预检退出 0，严格预检退出 2，`BLOCKED S9 pending=6`。P3、P4、P5 和 S9 均未放行。

**T08 原断言复验。** 邀请专项曾记录[前端边界检查](../winui3/tests/test_modular_workspace_frontend.py)为 12/13。逐项授权模型两处引用 `TaskLibrarySession`，随后将编辑器复核移回页面。原 `test_modular_workspace_frontend.py` 摘要未变。`AfterParity/focused/20270102T090309-015031Z` 单跑 `test_all_frontend_partials_exclude_local_business_owners_and_writes` 为 1/1，另测工程覆盖 6/6。正式轮 `modular-4.0.json` 中该 ID 收集、启动、通过各一次，前端文件 13/13。定向结果不另加。该断言扫描 `HostPageModels.Tasks.StepPermissions.cs`，未扫描 `StepPermissionFlow.cs` 和 `TaskWorkspacePage.StepPermissions.cs`，不能证明实际授权或回放成功。

#### AfterContracts 实施变化与离线复验

2027-01-02 核对了以下源码变化。实际操作仍按候选包矩阵取证。

| 范围 | AfterParity 之后的变化 |
| --- | --- |
| 旧队列和统计迁移 | 绑定前可[逐行关联已有定义或另存新定义](../winui3/src/Yomori.App/HostMigrationDialog.Queue.cs)，确认后在暂存副本转换。[迁移事务](../winui3/src/Yomori.Host/HostMigrationTransaction.cs)持锁按当天重扫，预览、日期或绑定变化就中止。确认后按冻结日期转换，复核[旧桥和代理统计来源](../winui3/src/Yomori.Host/HostMigrationHistorySources.cs)，避免重复导入 |
| T07 任务策略、T09 标注 | [原任务页](../winui3/src/Yomori.App/Views/TaskWorkspacePage.TaskPolicy.cs)可核对超时、监控转换和静止提醒，退出清理与静止强停按执行环境授权。新截图与模板先留在草稿，保存时[校验任务引用和所需文件](../winui3/src/Yomori.Infrastructure.Windows/WorkspaceReplayImport.cs)。[坐标和模板回放](../winui3/tools/GuiReplay.ps1)在移动前和按下前复核目标、窗口几何和 DPI，失配即停 |
| G04 画面交接、K03 本机控制 | 弹出和回板复用原画面，离页只关闭[本页临时全屏窗](../winui3/src/Yomori.App/Views/RdpMultiViewPage.FullScreen.cs)。[独立窗口 F8](../winui3/src/Yomori.App/Views/RdpChannelWindow.cs)仅在 Skydive 忙碌时停止本轮。[本机暂停](../winui3/src/Yomori.App/Views/WorkspaceSkyConsole.Pause.cs)中断共享和输入，撤权确认、无未决输入且原目标有新帧后，仍须本机重新确认。外部不能恢复旧授权 |
| S06 上传许可 | 当前后台只保存工作区许可，不上传使用统计或原始脚本日志。关闭许可不影响其他副本，也不清理其待传队列。[回退到单体版](../winui3/src/Yomori.Host/HostMigrationRollback.cs)时在导出副本显式关闭上报并回读校验 |

**两轮独立归档。** 两轮各自保留 `AfterContracts/runs/<运行 ID>` 下的输入清单、汇总和 76 份子日志。退出码依次对应 `regress.py --run-window`、同轮 `regress.py --check`、`audit.py`、`verify_archive.py`。两轮成绩不合并。

| 运行 ID 与执行记录 | 输入 | 收集 / 启动 / 通过 | 结果与退出码 |
| --- | --- | --- | --- |
| `20270102T105047-891861Z` · `window-20270102T105034-654947Z.json` | 1872 份，零漂移 | 1346 / 1346 / 1342，计划 1352 项 | `FAILED`，1 / 1 / 1 / 1 |
| `20270102T115830-434382Z` · `window-20270102T115810-899755Z.json` | 1878 份，零漂移 | 1355 / 1355 / 1355 | `PASS-OFFLINE`，0 / 0 / 0 / 0 |

**首轮失败。** 首错为当轮 `test_modular_saves.py:175`。窗口偏好保存、启动偏好失败后刷新、操作记录和旧桥历史共四项断言失败。另因外置输出捕获器的 `Capture.reconfigure` 不接受 `errors="replace"`，[VC 运行库检查](../winui3/tests/test_vc_runtime.py)导入时报 `TypeError`，六项均未收集。三项复查均拒绝该归档。

**第二轮复查。** 比对两轮输入清单，仓内变化限于四份测试脚本、A09 交接和并行 Web 计划，生产源码摘要未变。更新后的断言核对受控追踪后的原失败处理、[操作记录五字段与本地诊断的隔离](../winui3/tests/OriginalOperationHistoryChecks/test_operation_history.py)，以及[锁内重扫与冻结日期](../winui3/tests/OriginalBridgeHistoryChecks/test_bridge_history.py)。外置捕获器修正双流参数并核对预期输出。125 个文件原有 1352 个 ID 全部保留，新增三项，分别核对绑定变化、映射与冻结日回放、跨午夜历史。65 个计分作业逐文件收集、启动、通过的 ID 一致，首轮四项和 VC 六项均在内，无重复、遗漏或跳过。

- **计数。** 模块 583、模块打包 17、并行 8、显式 91、自动发现 365、顶层 245、工作流直调 46，合计 **1355/1355**。相对 AfterParity 新增 17 个文件、193 项，分别来自自动发现 141 项、顶层验收核验器 6 项和直调 46 项。直调中，[任务脚本](../winui3/tests/verify_tasks_script_settings.py)和 [Web 启动](../winui3/tests/test_remote_web_startup.py)在早期专项分别为 18/19 和 6/7，第二轮分别为 19/19 和 7/7，另有扩展清单 14 项和 VC 6 项。[任务反例](../winui3/tests/OriginalTaskContractChecks/test_task_contract.py) 34 项已计入自动发现。Python 3.12 重复检查、标签和打包脚本的 165 条断言不另加。
- **日志。** 夹具和[日志检查](../winui3/tools/Test-WinUiLogCoverage.ps1) `-Check` 均退出 0。591 份文件共 1723 处 `catch`，应审查的诊断路径覆盖 1541/1548，未分类、过期证据、错配和无效路由均为 0。默认直接记录 1286 处，距目标仍差 403 处。计入 405 条已核验的受控追踪路径后差距为 0。
- **快照边界。** 第二轮从预检到三项复查结束，输入清单 SHA-256 均为 `18c13b5bf0cff5db2b20c1220bb71d705350b1c63627f57461577760259151d3`。窗口于 2027-01-02 12:00:47 UTC 结束。**1355/1355 只对应当时的快照。** 本次两份计划的增补晚于该快照。普通交付门禁退出 0，严格门禁退出 2，`BLOCKED S9 pending=6 | checked source`。云端联编、实包和真机均未验收。

### 候选包验收矩阵

| 对应总计划 | 操作和故障 | 必须看到的证据 |
| --- | --- | --- |
| A01、A02、A13 | 移走前端独立启动 Host，随后还原整包。并发双击、异目录/会话、旧主控并存、低权限、混装、损坏绑定、错误激活参数 | 单一主窗口、单写者、单调度器。错误身份拒绝且无副作用。托盘和通知定位原批次，无编号选择和第二窗口 |
| A03、A04、A07、A08 | 无 UI 跨午夜、时区、夏令时和休眠。预检、等待、执行及收尾分别关闭或终止 UI。整批、单路和仅脚本停止 | 原 Host 与认领延续，未来计划、休息日正确。至少 100 次可控执行，重复启动、漏结算、重复通知为零。未停止通道继续 |
| A05、A06、A10 | 超过 50 条分页、超过 128 条变化、丢回复、慢客户端、重复意图、代理迟到 ACK、后台在写入前后中断 | 重取一致快照，原命令至多一次生效，无新目标误判。未决均明确展示，旧输入不重放，不能凭中断确认伪造终态 |
| A09、A15 | 两客户端冲突，跨通道移动任务与子任务后连续撤销 20 步。旧队列和 V2 并存、多来源、坏档、源变更、路径含空格和中文、凭据缺失、脚本更新或迁移各步中断 | 对比草稿、文件、摘要、历史、路径、权限和计划。无静默覆盖、空库替换、重复认领或敏感信息泄露 |
| A11、A12 | 五种画面实机逐项测试，换主、弹出、全屏、失焦、重开和观测中断，键鼠与脚本争用、跨屏缩放 | 保存脱敏实例与代次、首帧和实际像素、输入落点和释放证据。越权、粘键和串台为零，未测模式不得标通过 |
| A14、A16、A18 | 三类通知、历史异常回放、引导、拒绝授权、托盘异常、自动退出、注销再登录及既有外部访问撤权 | 代理静默，通知和统计不重复，模型按需释放，原关闭选择有效，无新增长期访问或授权 |
| A17 | 安装版和绿色版各做全新、同目录覆盖、跨目录、旧试用版升级、在用文件、更新中断及冷回退 | 按实际安装路径启动配套程序。程序和数据可恢复，旧自启不抢占，未决不丢，用户始终只看到原版 WinUI |

沿用总计划第 13 节**建议目标**。热态状态查询、轻量命令各至少 200 次，P95 ≤ 100 ms。握手后恢复关键状态 P95 ≤ 2 秒。动态画面目标稳定 60 FPS，帧间隔与输入延迟 P95、稳定期 CPU、私有提交和专用显存相对同场景基线增幅各 ≤ 10%。固定通道、分辨率、编码路径和负载，预热后至少三轮，按进程单列共享显存和近零基线绝对差。连续 8 小时、至少 50 次退出重开，租约、句柄、线程和内存无持续增长。模拟、Actions、整包和授权真机分别记录。

**S9 仍有六项待验。** 总计划第 15 节的独立启停、唯一负责方、退出后继续与重接、A01–A18 全证据、画面输入隐私权限及长时稳定、安装迁移升级回退，均不因本计划或删除窗口而通过。保留[交付门禁](../winui3/tests/test_modular_host_delivery.py)的 `--require-acceptance` 和人工复核。改写旧入口断言，保留六项检查，不能通过删除检查或改勾选绕过 S9。

## 10. 测试、交付与回退

### 变更后复验

**1162 项只对应 AfterParity 正式轮。** 放开写入后，追加 `--check` 退出 1。迁移专项和收尾快照的输入不同。

- **迁移专项。** `AfterParity/followup/20270102T090759-562298Z` 相对正式轮有 4 份变化。新增 `TaskPolicyFlow.cs`，修改 `HostMigrationDiscovery.cs`，`HostMigration*.cs` 通配新增 `HostMigrationHistoryScope.cs` 和 `HostMigrationHistorySources.cs`。专项前后摘要均为 `e79b6600b994bdc2c30289b0d9a92870c2391b6bff8196ab5bac4697154066fa`。仅复跑迁移契约 7、互斥 3、代理 10 和来源预览 6，共 **26/26**，均为已有用例。未验证任务策略，不计入 1162 项。
- **收尾快照。** `AfterParity/late.json` 在 2027-01-02 09:09:37 UTC 记录 1711 份输入，摘要 `81c220e758ac13389b52e46e0624d68a32b2ef9fad07b2a19d1ba894689f220a`。相对正式轮有 8 份变化（任务策略 3、迁移 5），受审脚本未变。相对迁移专项仍有 5 份变化，新增 `HostPageModels.Tasks.TaskPolicy.cs` 和 `TaskWorkspacePage.TaskPolicy.cs`，修改 `HostMigrationConversion.cs`、`HostMigrationTransaction.cs`，且 `HostMigrationHistorySources.cs` 再次修改。这些版本均未由专项证明。8 份仅是当时的差异，当前工作树须重新比对。

下一轮应分别补齐以下证据。

- **空闲证明和长测解析。** AfterParity 已覆盖[首页观测 ID](../winui3/tests/OriginalIdleObservationChecks/test_idle_observation.py)的源码与模拟，另须验证同批次旧确认迟到时不能替代、撤销或延长新证明。[长测汇总测试](../winui3/tests/test_original_host_soak.py)与[验收核验器测试](../winui3/tests/test_original_acceptance.py)以合成材料核对两条 `ready` 记录、第二个 PID、样本与 `host` 对象类型。真实连续 8 小时、至少 50 次退出重开仍待取证。
- **原页与托盘。** 按第 9 节逐项核对 C02、T08、G02。[T10 手动添加](../winui3/src/Yomori.App/Views/DailyOrchestrationPage.ManualTask.cs)须区分任务库与日常编排。`DailyOrchestrationPage.ManualTask.cs` 在选择器关闭后打开空白草稿并请求聚焦名称，后台确认任务定义后才复核原通道并追加可撤销的排期草稿，排期须另存。仍须实测选中、焦点、撤销和改绑时拒绝误写，仅创建库定义不能证明通道已追加。
- **类型审核和稳定复验。** 复核新增类型、项目引用、XAML 绑定及测试入口。以 108 个文件和 1162 个用例 ID 为逐文件下限，先核查上述迁移、任务策略及其后新增的输入，审查新增、替换和漏跑。用独立归档重跑并立即复核，逐文件比较收集、启动、成功和输入摘要。任何遗漏、跳过、失败或运行中变化均单独报告。离线检查不能替代 Actions 联编、实包和真机。

**AfterContracts 后的复验起点。** 上述 108 个文件、1162 项是 AfterParity 之后的下限。[两轮复验](#aftercontracts-实施变化与离线复验)完成后，下一轮应从第二轮清单逐文件保留 125 个文件、1355 个 ID，先比对本次文档增补及后续全部变化，另建归档并立即复查。空闲证明、T10 原页交互和真实长测仍须取证。

- **工程与绑定。** 下文 37 个 CI 工程的统计截至 AfterParity。第二轮清单新增 `OriginalTrayStartChecks`、`OriginalQueueMappingChecks` 和 `OriginalLocalPauseChecks`，共 40 个工程，另核对 2 份关联 XML。静态核对不能证明 XAML 联编通过，交付前须检查邀请、操作记录和通道统计对应的分部类是否随候选提交带齐。
- **A09 撤销。** [整包驱动](../winui3/tests/OriginalUndoJourneyChecks/driver.py)要求原版编排页和任务设置页交替完成 11 次跨通道移动与 10 次子任务调序，每次保存，再撤销最近 20 步。逐次核对 41 次修订，最终保留首次保存后的状态，第 21 次撤销应禁用。[八项合成检查](../winui3/tests/OriginalUndoJourneyChecks/test_undo_journey.py)已计入第二轮。仍须在[整包工作流](../.github/workflows/verify-host-package.yml)核对实际操作及 `original-undo-<runId>-<attempt>-<headSha>` 归档，VC 运行库也须在实包验证加载。

### 交付与回退要求

- **源码与整包分开核对。** [启动路由](../winui3/tests/StartupRoutingChecks/Program.cs)、[分离边界](../winui3/tests/test_modular_host_split.py)、[前端边界](../winui3/tests/test_modular_workspace_frontend.py)和[打包检查](../winui3/tests/test_modular_package.py)以候选源码为准核对唯一 `MainWindow`、无旧业务副作用、真实数据接回和错误拒绝。[旧绑定测试](https://github.com/AITNR/Yomori/blob/71c13dd4496fdf55abe6c57006b74721edaeffd3/winui3/tests/WorkspaceLaunchStoreChecks/WorkspaceLaunchStoreChecks.csproj)仅作历史对照。[整包驱动](../winui3/tests/check_workspace_ui.py)与[UI 自动化](../winui3/tests/check_workspace_ui.ps1)已转向原页面控件，实际截图、动画、键盘、草稿、故障、通知、撤销与重开须在整包核对。[回退测试](../winui3/tests/check_workspace_rollback.py)按同分支同工作流的成功祖先、协议与迁移文件及包内类型筛选前代。含 `WorkspaceWindow` 的祖先包只作升级输入。没有合格前代时冷回退检查返回 2，工作流可保留候选并标记 `rollback=blocked`，不能记为已验证回退。
- **只在 GitHub Actions 编译。** 按实际分支与路径核实[分离验证](../.github/workflows/verify-host-split.yml)、[整包验证](../.github/workflows/verify-host-package.yml)是否触发，补齐[CI](../.github/workflows/ci.yml)和[构建](../.github/workflows/build.yml)覆盖。核对[安装器](../winui3/tools/installer.iss)、[产物检查](../winui3/tools/verify_modular_artifacts.ps1)与安装后启动。保留 `Yomori.exe`、`server/Yomori.Host.exe`、`client/Yomori.Control.exe` 及配套运行时、代理和原生组件。升级前先停妥旧服务与代理、确认文件解锁，未退出就中止覆盖。打包自动化原有的内部测试编号只在隔离环境生成，无参路径必须另测。每次独立归档，按运行 ID、`headSha`、全部作业、`app-package`、版本、大小及 SHA-256 核对安装与绿色包。[正式发布](../.github/workflows/release.yml)另行授权。
- **同步用户说明。** 按同一候选版本复核[项目说明](../README.md)、[桌面说明](../winui3/README.md)、[使用指南](yomori-host-workspace-guide.md)、[协议说明](../winui3/docs/agent-protocol.md)和对应知识页。同步 `check_versions` 对版本、配套组件和旧参数的断言。协议扩展同步 Host、Client、Control、测试和文档。每次获准提交推送前核实暂存范围，在[测试版更新日志](../winui3/CHANGELOG.md)合并替换相反的未发布说明，只写实际可见的启动、数据恢复、权限与退出变化。
- **回退。** 未完成切换只在原事务允许时撤回。已完成切换走[停止后台与离线回退](yomori-host-workspace-guide.md#安装版降级与绿色版切回)。校验同一次正常停机、数据锁、绑定、未决记录和启动项，以可信 SHA-256 [核对完整绿色包](../winui3/src/Yomori.Host/HostMigrationPackage.cs)。核对最新数据及操作记录的加密备份后才冻结交接。通过兼容检查的配套版须原位恢复整包并复查文件和数据，在维护状态重新核对。兼容单体版只导出暂停的 V2 数据副本，历史和新增操作另存，凭据不迁移。无法核实就保持停机只读，禁止混装、双开调度或启动独立工作区窗口。

**离线回退复核的单文件边界。** 构建工作流和整包验证使用单文件 Host、Control 交付。MigrationBundle.OpenAssembly 对真正的 loose apphost、bundle 指针和 overlay 分开处理。只有 bundle 指针为零且没有 overlay 的 loose apphost 返回空值，带 bundle 的单文件继续解析清单及内嵌程序集，格式错误或不支持的 bundle 会拒绝，不能借旁边的 DLL 回退。verify-host-package.yml:139 调用 Package/verify.py，ci_checks.ps1 的 --checks 仅把已构建的 Yomori.Host.dll 传给 test_original_bundle_metadata.py 核对生产检查逻辑。仍须按 package 和 split 两次成功运行的同一完整 headSha 核对安装包、绿色 ZIP、版本、大小和 SHA-256，以及离线核验、冻结、原位恢复和整包冷回退。工作流成功不能代替这些结果。

#### 同提交证据操作路径与当前限制

候选证据必须来自同一分支、同一完整 SHA 的成功 GitHub Actions 运行。verify-host-package.yml 和 verify-host-split.yml 分别保存整包与分离运行的 runId、尝试次数、实际检出和作业结论。OriginalAcceptance/README.md 规定两个来源目录、服务端归档命名和同 SHA 绑定，候选证据不得从历史阶段数据或待查归档推断。

- 百批次已经从 backend 作业拆为独立的 original-batches 作业。准确归档名为 `original-batches-<runId>-<attempt>-<headSha>`，运行器暂存路径为 `original-batches/original-batch-recovery/{offline.log,live.log,evidence.json}`，上传 ZIP 根级为 `source.txt` 与 `original-batch-recovery/{offline.log,live.log,evidence.json}`。故障恢复是另一个 job，归档名为 `original-fault-recovery-<runId>-<attempt>-<headSha>`，根部按 OriginalAcceptance/README.md 保留五份场景报告。`backend-<runId>-<attempt>-<headSha>` 只表示后端联调归档，`host-soak-<runId>-<attempt>-<headSha>` 是单独的长测准备归档，不能把长测材料计入 backend 通过数。
- [CI 工程清单](../winui3/tools/ci_checks.ps1)从 PostUnload 的 32 个增至 AfterParity 的 37 个，9 个 `Original*` 工程各列一次。另核对通知投影子工程和 `CalendarV2Checks` 的 XML，不计入 37 个。按[工程覆盖专项](../winui3/tests/OriginalProjectCoverageChecks/test_project_coverage.py)核对新增的 `OriginalTrayControlChecks`（托盘停止）、`OriginalGraphicsInviteChecks`（邀请审核）、`OriginalStepPermissionsChecks`（逐项授权）、`OriginalOperationHistoryChecks`（操作记录）和 `OriginalHistoryParityChecks`（历史统计）。五项均走普通 Release 分支，仅核对了清单、工程引用、生产源码链接和入口，未编译或运行 C#。Python 自动发现与工程注册分开计数。
- 仅 `HostSessionChecks` 接收会话临时目录。`HostMigrationChecks` 成功后才由 `test_original_bundle_metadata.py --checks` 读取已构建的 `winui3/tests/HostMigrationChecks/bin/Release/net8.0-windows/Yomori.Host.dll`。五个新增工程均不接收此参数。
- MigrationBundle.OpenAssembly 只在确认是真正的 loose apphost、bundle 指针为零且没有 overlay 时返回空值。带 bundle 的单文件会继续解析其清单和内嵌程序集，格式错误或不支持的 bundle 会拒绝，不能回退到旁边的 DLL。整包工作流在 verify-host-package.yml:139 调用 winui3/tests/HostMigrationChecks/Package/verify.py。单文件包的边界是清单、内嵌程序集和完整包摘要一致，不是要求额外提供独立的 server/Yomori.Host.dll 或 client/Yomori.Control.dll。
- check_original_delivery.py、OriginalPlanUiChecks、OriginalPhaseUiChecks 和 check_workspace_rollback.py 仍须逐项绑定运行 ID、尝试次数、headSha、产物 ID、版本、大小和 SHA-256。候选证据需要 package 和 split 两次成功运行使用相同完整 SHA。隔离长测仍单列，真实预检、两条测试通道、安装版、绿色包、真实远程画面、输入权限和连续长测没有验收证据。

在故障恢复归档、候选 package/split 同 SHA 绑定和实包校验都稳定前，不把离线联验写成候选包通过。构建、安装、联网、设备、真实代理和提交推送按独立授权处理。

### 产品选择与当前实现边界

1. **启动和关闭。** 无参、快捷方式和安装后启动都走原版主窗口。`--legacy-ui` 仅提示入口合并。旧 `--host-workspace` 只匹配既有绑定并接入已运行的后台，`--show-run` 必须附在其后并核对原批次。[新建配置](../winui3/src/Yomori.App/Services/ConfigManager.cs)点 × 默认提示仅退出界面。已有配置按[关闭策略](../winui3/src/Yomori.App/Models/CloseDecision.cs)处理，旧「退出」仍指退出全部。最小化到托盘、仅退出界面、退出全部是独立操作。新建、旧值和缺字段须分开实测。
2. **本次后台授权。** 本次启动仅授予明确勾选的权限。执行程序须按[本次清单](../winui3/src/Yomori.Host/HostState.ProgramApprovals.cs)核对路径、文件身份、大小和摘要。重开界面不会增加权限，启用本机队列不等于批准执行。即使显式清空本次权限，也不会在该次重启恢复长期清单。
3. **长期计划授权。** 完成引导、开启日历模式、保存草稿并等后台空闲。在「设置 → 开发者 → 管理长期计划授权」按每日、每周或指定日期选定自动时段。按[完整匹配规则](../winui3/src/Yomori.Contracts/PlanApprovals.cs)选齐所涉执行位置和程序，整组批准，不得增减。[队列检查](../winui3/src/Yomori.Infrastructure.Windows/LocalCalendar.PlanApprovals.cs)要求本机队列已启用或本机代理目标可核实，保留连接，每个参与队列均有可核实脚本。带有效启动参数、回放、退出清理、旧监控或通道静止监控等不支持的时段不进入清单。
   - 保存替换原清单并暂停原授权。空闲时退出全部再正常打开，只有无本次票据、无额外授权且未处于引导、维护、阻断等状态的后台才尝试恢复。按[清单校验](../winui3/src/Yomori.Host/HostState.PlanApprovals.cs)复核数据与安装目录、配置版本、日历修订及摘要、目标与程序身份。单纯运行认领不改变计划摘要。[窗口位置、大小和最大化状态](../winui3/src/Yomori.Infrastructure.Windows/WorkspaceConfiguration.WindowPlacement.cs)单独保存，不放宽配置版本校验。
   - 仅当天实际生效的已选时段可自动认领。认领前、持锁后和等待恢复时复核。清单或依赖失效则暂停，未选时段不认领，错过不补跑。撤销阻止后续按该清单认领，不中断已派发任务，不撤销另行确认的本次权限。不得借用长期授权手动启动、对外控制、输入、修复、自动连接、断开、注销、自动退出或关机。
4. **迁移与登录自启。** 已核实的现有绑定可直接接回。未绑定时选择一份来源，确认准备并复核后保持暂停。没有来源且再次核对为空才可明确初始化。原窗口保留管理员要求，[开机自启动](../winui3/src/Yomori.App/ViewModels/HostPageModels.Settings.cs)暂不允许新开，只能关闭归属已核实的本套件启动项，冲突不覆盖。重新登录后手动打开。通道代理登录任务另验。
5. **本机 RDP 卸载。** 「设置 → 环境预检」仅对能核实安装事务、组件摘要和系统版本的本机随包组件开放。[后台](../winui3/src/Yomori.Host/HostState.RdpUninstall.cs)核对空闲状态和一次确认，[卸载服务](../winui3/src/Yomori.App/Services/RdpUninstallService.cs)备份后还原并复查。旧版、第三方或来源不明时拒绝，不调用其他卸载器。账户、通道与凭据保留。残留和未知结果须核对原操作，服务复查不能证明能够登录。

以上为候选源码边界。长期授权跨重启、实际登录、服务还原、迁移与整包回退仍须按第 9 节取证。
