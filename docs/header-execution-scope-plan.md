# 悬浮岛只选择执行编排（不跳转）增量计划

2026-12-26 · 基线 `72f82232d5`（build-496） · 待确认，未实施

## 改完怎么用

顶部左边的下拉只负责决定右边「今日安排」接下来要运行哪一套安排。无论你正在多画面、首页、设置还是编排，选完后留在原页面，不保存、不改变页面正在编辑的日期、不启动任务。

例：今天是周六，已经为今天单独关掉 BetterGI，但周六模板和每日模板中它仍开启：

| 顶部选择 | 再点「今日安排」时读取哪套规则 |
| --- | --- |
| 指定日期（默认） | 今天的指定日期安排。没单独设置今天则按原有顺序继承周六模板、每日模板。 |
| 每周循环 | 今天对应的周六模板。没有周六模板就继承每日模板；忽略单独设置的今天。 |
| 每日循环 | 每日默认模板；不套用周六和今天的覆盖。 |

明确保存为休息（空时段）的规则不继续向下继承。选「每周循环」或「每日循环」是你主动指定只在本次手动启动用这套模板，并非修改今天的安排或自动日历模式。自动定时任务仍按实际日期 → 星期 → 每日的优先级运行，页面内「预检并运行」仍按原有逻辑执行。

如果正在编排页编辑今天的指定日期，并且顶部也选的是「指定日期」，仍保留原来选中时段的运行能力；其他情形使用选定模板的手动时段优先策略（没有手动时段才按时间寻找可运行的定时时段），不使用正在查看的其他日期或其他模式的选中时段。

## 技术设计

### 1. 分离 UI 编辑模式与实际执行来源

- `Views/MainWindow.xaml.cs`：将 `_recentPlanScope` 改为主窗口独立的执行来源（拟 `_headerExecutionScope`），初值 Date/指定日期，仅本次进程内有效。标题、菜单勾选与右侧按钮提示使用同一状态。
- `OnCurrentChannelFlyoutOpening` 始终为三项。移除 `AddCalendarScopeChoice` 的 route 参数、对编排页 `SwitchScopeFromHeaderAsync` 的调用和 `NavigateTo`；三项只更新执行来源和标题并收起菜单。保留原页面实例、菜单代次、退出中/启动中校验，重复点击当前项无副作用。源代码中实时画面、同屏和管理入口仍照旧导航。
- 移除 `DailyOrchestrationPage.HeaderScope`、`CanSwitchFromHeader`、`SwitchScopeFromHeaderAsync` 和 `RefreshPlannerHeader` 等仅为上一版导航同步服务的耦合（逐引用确认）。页面自身 Scope 选择、Undo、导航和读取继续工作，不能重置顶栏执行选择。
- 菜单选择不走草稿对话框、不写入配置、不调用 VM.Start/SetMode/SelectedScope。真正点击今日安排时，仍按原规则保存当前页面草稿；失败不得派发。对目标模式不同的编排页面，也先走已有草稿保护，避免以未保存改动执行或覆盖；仅选择下拉项不触发保存。

### 2. 统一选定规则与执行确认

- `Models/CalendarPlan.cs` 拟增加强类型执行来源枚举（Date/Weekly/Daily）及纯读取 `ResolveForExecution(day, scope)`。Date 复用 `Resolve(day)`；Weekly 使用 `Week[Weekday(day)]` 的副本，若缺键再读取 Daily；Daily 只读取 Daily。明确为空的键返回空列表。不新增 JSON 字段，不更改原 Resolve、任务引用、启停状态、环境覆盖或历史。
- `Services/CalendarHeaderTarget.cs::Choose` 接收执行来源，从同一来源解析候选。保留稳定时段 ID 校验、显式选中时段失效直接拒绝、手动优先、无手动才按时刻选首个能派发的规则，不跨来源找候选。
- `Views/MainWindow.CalendarHeader.cs::StartTodayFromHeaderAsync` 点击时捕获真实今天、页面实例、标题来源、编辑页上下文与规则快照。仅当顶部 Date 且编辑页明确处于今天指定日期时传入选中 slot ID；其他情况传 null 由目标来源自动选时段，避免同一 ID 在不同模式有不同任务时按错内容。仍使用 `ChannelLaunchPolicy.CalendarConnect`，预检包含已联机及允许自动连接通道。
- `SameContext / StillCurrent` 额外复核捕获的来源未变化，保留页面、日期、草稿、计划修订、启动/停止互斥；在全局开始过程中禁止菜单改变来源。候选为空按所选来源说明，没有回退到其他规则或旧队列。
- `ViewModels/MainViewModel.CalendarDispatch.cs::StartCalendarSlotAsync / CompleteCalendarStart / ValidateCalendarStart` 增加内部可选来源参数（默认 Date），从初读、异步远程目标检查后重读、最终 UI 线程准备派发均使用相同来源解析。自动调用和页面内预检调用仍按 Date 原语义，不接收来自悬浮岛的 Weekly/Daily 运行选择。不得在预览某个模板后用 `doc.Resolve(day)` 重新选不同模板中相同 ID 的时段。
- `CalendarStore.TryClaimMany`、`IsOccupied` 保留 day/slot/channel 防重和 expectedRevision 原键。继承和覆盖可能共用 slot ID：即使手动选择另一个模板，只要当天同一个 slot ID、同一通道已派发也不能再运行。不同稳定时段仍按原规则处理，重复通道及跨通道目标冲突继续拦截。保持旧版当天占用判断。
- `CalendarLaunchContext` 记录本次捕获的来源用于执行日志，已派发材料仍使用所选规则的副本。后续自动连接、revision/token 检查、取消和命令下发的安全约束保持原样；不允许选项改变导致已领取任务被重解释、重连或重发。

### 3. 验证

| 场景 | 预期 |
| --- | --- |
| 在多画面中连续选三项 | 不跳转、不发任何任务、不改实时画面、标题/勾选同步 |
| 编辑页有未保存草稿、查看另一个日期或正在填写 | 菜单不会提示保存或改变日期/时段/编辑模式；实际启动时按现有草稿保护 |
| 今天独立规则、星期模板、每日模板含不同脚本（包含相同 slot ID） | 从三项分别进入时，实际派发计划与所选来源一致 |
| 指定日期为空规则 / 星期为空规则 / 缺少星期规则 | Date 或 Weekly 的明确空规则不回退；缺星期规则继承 Daily |
| 当前已有已派发或正在运行的同 slot ID 同通道 | 换来源也不能重复启动；其他可运行候选遵循现有规则 |
| 今日、未来/历史的日期页、每周页、每日页选中时段 | 仅 Date+今天指定日期沿用明确时段，其他情况不泄漏编辑视图的 slot |
| 启动预检中切换页面/模式、跨日、外部保存或草稿保存失败 | 过期启动立即中止，未下发不冒充成功 |
| 自动日历、页面内预检、旧版页独立按钮与托盘 | 均保留原启动路径及优先级 |

- `winui3/tests/CalendarV2Checks/Program.cs`：追加三套模板、缺键/显式休息、相同 slot ID 不同内容、来源对应时段及防重的纯逻辑回归。已有单日选择与自动连接例不删除。
- `winui3/tests/verify_tasks_script_settings.py`：将旧的导航/同步要求改为菜单只赋值和更新标题；断言页面渲染不写运行来源；断言源参数贯穿 header、Choose、两阶段 Validate、Complete；固定自动调度/页面预检未传悬浮岛来源；保留运行控制无旧版启动及独立页检查。
- 修改 `winui3/CHANGELOG.md`，仅提交本需求涉及的源码、测试与计划。按 AGENTS.md 本地只做 Python 静态、XAML XML、C# 语法、日志覆盖门禁和 git diff 检查；需要编译的测试与 Windows 构建通过 GitHub Actions。确认推送授权后跟进 exact SHA CI、打包归档，实机界面和实际派发不以 CI 代替。
