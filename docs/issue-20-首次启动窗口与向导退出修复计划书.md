# Issue #20 首次启动窗口与向导退出修复计划书

## 范围与依据

修复首次启动时主窗口越出工作区、初始化向导按钮无法操作，以及退出向导时报窗口已关闭的异常。覆盖全新安装和已生成配置但尚未完成向导的安装。[Issue #20](https://github.com/AITNR/Yomori/issues/20)

- v2.6.1 的 `ConfigManager.CreateDefaultConfig()` 把 `(66, 635, 2567, 1205)` 写入新配置。`MainWindow.RestoreWindowPlacement()` 把这组值当作历史位置恢复。`WindowPlacement.Resolve()` 限制尺寸，但在标题栏仍可见时保留位置。1080p 工作区会因此裁掉窗口下半部，也会裁掉模态向导底部的按钮。[v2.6.1 默认配置](https://github.com/AITNR/Yomori/blob/v2.6.1/winui3/src/Yomori.App/Services/ConfigManager.cs#L76-L95) · [窗口定位规则](https://github.com/AITNR/Yomori/blob/v2.6.1/winui3/src/Yomori.App/Services/WindowPlacement.cs#L51-L92)
- `InitWizardDialog` 在首次向导的 `Closing` 事件中调用 `Application.Current.Exit()`。`App.OnLaunched()` 内等待向导结束的回调随后调用 `MainWindow.Activate()`。报告者的 `crash.log` 中，同一调用栈两次抛出 `0x800710DD`，错误信息为 `The WinUI Desktop Window object has already been closed.`。[启动回调](https://github.com/AITNR/Yomori/blob/v2.6.1/winui3/src/Yomori.App/App.xaml.cs#L96-L125) · [日志附件](https://github.com/user-attachments/files/36175482/logs.zip)

## 窗口定位

1. 从 `Services/ConfigManager.cs` 的 `CreateDefaultConfig()` 去掉 `X`、`Y`、`Width`、`Height` 四项固定预设。保留窗口配置中的通道事件栏宽度。缺少几何记录时由 `WindowPlacement` 提供 `1320 × 860` 默认尺寸，并按显示器工作区收敛。
2. 在 `App.OnLaunched()` 创建 `MainWindow` 前读取 `InitWizardState.IsPending()`，把同一次判定用于窗口定位和稍后显示向导。这样 v2.6.1 已经落盘的坐标也能进入向导定位路径。向导状态仍由 `init-wizard.json` 决定。
3. 在 `Views/MainWindow.xaml.cs` 的 `RestoreWindowPlacement()` 接收「待初始化」状态。有效的历史坐标用于选择对应或最近的显示器。缺少完整坐标时优先取主显示器。把 `DisplayArea.WorkArea` 相对显示器的偏移与 `OuterBounds` 的屏幕原点相加，再传入 `WindowPlacement.Resolve()` 并调用 `AppWindow.MoveAndResize()`。任务栏偏移以及副屏的负坐标都纳入计算。[Windows App SDK `DisplayArea.WorkArea`](https://learn.microsoft.com/en-us/windows/windows-app-sdk/api/winrt/microsoft.ui.windowing.displayarea.workarea)
4. 在 `Services/WindowPlacement.cs` 给 `Resolve()` 增加首次向导的完整可见选项。先按现有规则将尺寸限制到工作区，再判断整个窗口矩形能否放进工作区。能放下则使用已有坐标，越界或坐标缺失时在目标工作区居中。已经完成向导的普通启动继续按现有规则恢复用户的窗口位置和最大化状态。复用现有窗口位置保存流程，配置加载阶段保留已保存的几何和其他字段。
5. 工作区无效时尝试主显示器工作区。仍无法取得有效工作区时交由 Windows 放置窗口及决定可见位置。向导继续复用当前的滚动内容区和独立底部按钮区。验收时核对实际缩放下的按钮可见性。

## 向导结束与退出

1. 删除 `App.OnLaunched()` 中 `await DialogHelper.ShowAsync(dialog)` 返回后无条件执行的 `MainWindow.Activate()`。主窗口在启动时已激活。向导完成时由 `Completed` 回调导航至首页，可一并移除该回调里的重复激活。
2. 继续通过 `DialogHelper.ShowAsync()` 显示向导。向导的「退出 Yomori」和 Esc 沿用 `InitWizardDialog.Closing` 的取消与退出行为。点击「完成」仍由 `InitWizardDialog.Complete()` 写完成标记、结束向导并回到首页。写入失败沿用日志提示，下次启动再次显示向导。
3. 设置页 `SettingsPage.xaml.cs` 的「重新观看引导」继续传 `replay: true`。退出重看时返回设置页。

## 验证与验收

- 更新 `winui3/tests/RunnerMemoryChecks/Program.cs` 的 `TestDefaultConfig`，检查首次加载和重读后 `X`、`Y` 为空，宽高为 `0`，事件栏宽度为 `311`。用 `TestExistingConfig` 确认有效旧配置及显式保存的窗口设置在加载时保留。
- 将纯计算的 `WindowPlacement.cs` 链入同一组检查。覆盖 1080p 工作区内的居中默认窗口、旧预设 `(66, 635, 2567, 1205)` 且向导待完成、原点非零或为负的工作区、合法的历史位置、已完成向导时的原有标题栏可见规则。向导分支断言完整矩形在工作区内。
- 通过 GitHub Actions 的 `ci.yml` 和复用的 `build.yml` 编译并执行 `RunnerMemoryChecks`。按运行 ID、提交 SHA 和作业结论核验构建。
- 使用该运行产出的安装包在 Windows 上验证。先用 1920 × 1080、100% 缩放的双屏扩展模式启动干净配置，再用带 v2.6.1 窗口预设且未完成初始化的配置启动。两次都应直接看见并能点击「下一步」和「退出 Yomori」。在单屏 1080p、非主屏和任务栏位置有偏移的场景复核窗口与任务栏的相对位置。
- 分别通过「退出 Yomori」、Esc 和在退出按钮获得焦点时按 Enter 退出。进程应正常结束，`crash.log` 无新增 `0x800710DD`，重新启动仍弹向导。走完向导后应返回首页，重启后继续使用已保存的窗口位置。设置页重新观看后退出应返回设置页。
