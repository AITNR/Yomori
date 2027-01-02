# C02 托盘空闲时请求执行今日安排

对应[原版 WinUI 计划第 9 节](yomori-original-winui-host-frontend-plan.md)和[行为基线 C02、R02](../winui3/tests/OriginalBehaviorBaselineChecks/BASELINE.md)。本文件仅说明拟改动和验收方法。

从后台托盘选择「开始执行…（在主窗口确认）」后，回到原窗口核对今天的安排。用户必须看过原窗口的预检结果并点击「开始执行」。关闭提示、取消或发现状态变化时均不派发。普通打开、点击通知、紧急停止、托盘归属与空闲退出保持原行为。

## 入口与数据流

1. 在 Yomori.Host 的 Program.cs 将独立的 HostState.ReadTrayStartReview 回调交给 WorkspaceTray。菜单打开和点击时分别以非阻塞方式核对空闲状态、引导完成、手动运行权限、未决操作、维护和退出状态，拒绝过期点击。在菜单线程只查内存中的版本、日期和变更序号，日历修订由窗口读取和预检时复核。
2. 在 WorkspaceTray.Run 与 TrayIcon.ShowMenu 中增加独立的请求确认项。回调只唤起配套窗口。使用 StartupRouting.TryParseDesktop 与 DesktopActivation 传递工作区和后台代次，保留 34 字节单实例消息及旧类型。拟新增类型 4 对应 `--host-workspace <工作区> --review-today <后台代次>`，两项均为非空 GUID，代次严格使用 32 位格式。不能附加批次、目标、执行权或命令。该定位请求本身不证明用户同意执行。
3. App.ActivateAsync 经 HostMigration 核对已有绑定，只接入运行中的原后台。刷新快照，复核代次，拒绝重入与延迟重放。MainWindow 检查前台可见、草稿、关闭、手动权限、未决及运行状态。草稿留给用户处理，托盘不得触发自动保存。
4. 复用 MainWindow.StartTodayFromHeaderAsync 和 IWindowRunPanel.StartCalendarSlotAsync。沿用当前页选择、日期、配置版本与日历修订的校验和默认取消的确认框。确认后仍有效才由 HostSession.SendForEpochAsync 记录唯一操作并提交，HostState.Write 最终准入。结果未知时查询原操作，禁止自动重试。

## 失败与验收

- 仅有计划授权、锁忙、有活动批次、维护退出、引导未完成、未决、菜单已失效或图标已重建时不请求启动。窗口退出后可重新打开同一套界面，无法核对原绑定、代次或权限时拒绝执行。用户仍能正常打开主界面自行检查。
- 在 winui3/tests/OriginalTrayStartChecks 独立检查参数、消息编解码、菜单过期、权限及未决等反例，复跑现有托盘、主窗、启动、紧急停止与旧界面清理检查。项目本地只进行免编译验证。
- 获授权后在 GitHub Actions 编译及执行独立测试。实机分别从隐藏窗口、仅退出界面和现有窗口触发，验证草稿不变、取消零请求、明确确认仅一条请求、切换后台或时段拒绝、普通唤醒和气泡仍只定位。回退时撤下独立菜单项及该定位类型，无需修改配置、任务记录或后台授权。
