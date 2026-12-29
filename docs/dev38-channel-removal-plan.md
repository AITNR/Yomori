# dev.38 首批重构：删除通道前只读预检

状态：已确认，首批改动已接入分支工作树；C# 编译、行为测试和真机验证待执行。基线 `6e0ed52faeb79ec4ad5c4a8791d1eefbf08eb370`，工作分支 `refactor/dev38-channel-removal`。

## 目标与范围

先把「删除通道会影响哪些任务、能否继续」从 WinUI 对话框中分离。执行环境负责删除，任务管理提供队列规则。只处理普通队列；保留现有界面、配置格式、日历绑定策略、Rust 代理和桌面模式。不批量移动文件，不新建工程。

## 改动前的证据（行号为基线版本）

- `winui3/src/Yomori.App/ViewModels/MainViewModel.cs`：`RemoveChannelAsync` 在 4426 行先移除收尾任务，4439 行才等待 `PromptReassignAsync`；取消分支直接返回。`OnTasksCollectionChanged` 在 1675 行安排自动保存。存在取消后队列被修改的风险，尚未真机复现。
- `winui3/tests/test_modular_channel_lifecycle.py:750` 只检查成功路径的删除、保存、重载顺序，不能证明取消无副作用。

## 计划改动

1. **基线与回归。** 准备隔离的 A、B 两通道，A 有普通脚本和末尾「断开」收尾项，B 有原队列。自动保存空闲后，分别立即取消和等待超过去抖周期后取消；记录对象、顺序、收尾值、写盘与资源释放次数。能否重现与代码风险分别记录。
2. **只读准备。** 拟在 `winui3/src/Yomori.App/Application/Editing/ChannelRemovalPlan.cs` 增加无 WinUI 的小型预检对象。复用 `TaskScopePlanner.TasksForScope` 与 `TaskTypeResolver.IsFinish`，区分普通任务和待移除收尾项。只向页面提供只读影响摘要，不暴露可变任务集合，不提前移除任何项目。
3. **确认后复核。** `RemoveChannelAsync` 暂留为兼容入口，调用 `PromptReassignAsync`。取消、关闭或弹窗异常不提交，不取消其他编辑先前排入的自动保存。确认后在配置所属线程核对运行/连接忙碌状态、源通道实例、任务归属和收尾项、目标通道有效性。`TaskListRevision` 只能辅助判断清单替换，不能代替实际对象及内容复核。失效则终止并提示重新操作。
4. **一次应用。** 无普通任务沿用原交互，不强加改派弹窗。确认后才移除源收尾项，普通任务按本地、其他通道或 `KeepOrphan` 处理，复用 `EnsureFinishTask` 与 `NormalizeOrdersByChannel`。保留原有成功路径 `SaveConfig` → `ReloadChannels` 及现有保存协调器，不新增写入方。保存失败的全量回滚和资源释放顺序另案，不在此批承诺跨资源原子性。

## 验证与交付边界

- 追加 `winui3/tests/test_modular_channel_lifecycle.py` 的顺序保护；在 `RunnerMemoryChecks` 中链接预检源码并接入行为用例，覆盖取消、空通道、仅收尾、改派、保留未知、重入、来源或目标已变。源码检查不能替代行为测试。
- 取消后，内存队列、重启回读、任务归属与收尾值保持原样；不因本次操作新增配置写入、断开连接或释放画面。确认改派时源收尾不迁移，目标非空队列只有一个末尾收尾项。
- 本地只做差异检查和无编译测试；所有编译及需编译的测试只通过 GitHub Actions。提交、推送、云端构建、安装或真机连接另按授权执行。用户可见的修复在提交前同步更新 `winui3/CHANGELOG.md`。
- 若确认路径出现行为偏差，停止扩大范围，独立回退该切片，保留回归样本。后续再迁移任务开关、MCP 和网关，均不属于本次首批改动。

## 本次接入

- `ChannelRemovalPlan` 只向对话框交付名称和改派选项，内部保留任务与通道身份。窗口不可用、取消或没有有效选择时，不默认改派本地；没有普通任务时仍无需弹出改派框。
- 宿主在同一配置线程复核并应用，继续负责通道移除、资源释放、保存与刷新。原顺序检查已在旧代码上捕获询问前的集合修改；该静态结果不能替代实际弹窗、自动保存与重启回读验证。
