# Yomori 新版编排动画对齐计划

## 一、先说人话：改完你会看到什么

**最明显的是拖任务。** 现在把第三个任务往第一个位置拖，新版主要靠一条线告诉你会放在哪，列表本身不让位。计划改成和「旧版任务」一样：选中的那一行跟着手走，前面的两行滑开。松手才真的换顺序；按 Esc 就原样放回。不会因为拖过一行就改一次排期。

另外两处也会对齐：

- **点开或收起通道**：只让这个通道下面的任务轻轻展开、收回。旁边的通道不跟着闪。里面没有任务就不播。
- **换日期、循环方式或时段**：按钮先选中，下面显示新安排，内容像旧版切详情一样，从右边轻轻进来。再点已经选中的时段，不动。进入整个页面本来就有动画，不再加第二层。

这是改“怎么显示”，不是改“怎么执行”。保存、撤销、等待、通道连接和脚本启动仍按原来的规则办。关掉 Windows 动画，列表就直接到位；拖动仍有落点提示。**这次只交计划，不改程序。**

## 二、技术方案

### 1. 对照基线：改哪一页，照哪一页

源码基线：本地 `main` 与远端 `refs/heads/main` 均为 [287a58e6](https://github.com/AITNR/Yomori/tree/287a58e6ba3e11c3d1bfb997bbd946eac195c8b5)。以下“现状”是代码核对结果，不是真机视觉验收。正式实施前重查最新基线及相关差异。

| 界面 | 已核对的关系 | 实施决定 |
|---|---|---|
| 侧栏「编排」 | [MainWindow.xaml](https://github.com/AITNR/Yomori/blob/287a58e6ba3e11c3d1bfb997bbd946eac195c8b5/winui3/src/Yomori.App/Views/MainWindow.xaml#L402-L410) 和 [NavigateToCore](https://github.com/AITNR/Yomori/blob/287a58e6ba3e11c3d1bfb997bbd946eac195c8b5/winui3/src/Yomori.App/Views/MainWindow.xaml.cs#L3187-L3236)：`daily-orchestration`、指定日期、每周、规则深链都进入 `DailyOrchestrationPage`；`legacy-calendar` 也是这个页面的别名。 | 只改实际入口的日历编排看板。`TaskWorkspacePage.Calendar.cs` 虽名含 Calendar，却不是当前侧栏「编排」的入口；不在那里补动画。 |
| 侧栏「旧版任务」 | `tasks → TasksPage`。其任务/子任务拖放、子任务列表开合和选中详情，是“旧版编排”动作参照。 | 读旧版实现对齐视觉，不迁移旧队列编辑器，不改变旧版行为。 |
| 整页入场 | 新旧两个子页在启用了导航动画时都经过 `MainWindow.PlayChannelPageEntrance`，透明度入场并从 Y=12 DIP 回到 0，220 ms。 | 保留外层，不再在 `Loaded`、切路由或重建卡片时播放整页动画。 |

### 2. 动作对照表：什么动，什么不动

单位 DIP 为 Windows 逻辑像素，不是物理像素。以下毫秒数是旧版代码设定的时长，不是性能实测。

| 用户动作 | 旧版参照 | 新版现状 → 方案 |
|---|---|---|
| 用手柄调整同一队列内顺序 | [TasksPage 拖动与让位](https://github.com/AITNR/Yomori/blob/287a58e6ba3e11c3d1bfb997bbd946eac195c8b5/winui3/src/Yomori.App/Views/TasksPage.xaml.cs#L2263-L2453)：纵向移动达到 4 DIP 后才起拖，活动行跟手、淡至 0.4；落点间的兄弟行按一个源行高度让位，120 ms、Cubic EaseOut。 | [新版手柄](https://github.com/AITNR/Yomori/blob/287a58e6ba3e11c3d1bfb997bbd946eac195c8b5/winui3/src/Yomori.App/Views/DailyOrchestrationPage.Channels.cs#L539-L638) 目前按下后只把手柄设为 0.5，移动时标目标行边线。改为整行跟手、相邻行让位，保留清晰的落点线。实时跟手不套 120 ms；120 ms 给其他行。 |
| 通道任务列表展开 / 收起 | [AnimateSubtaskBody](https://github.com/AITNR/Yomori/blob/287a58e6ba3e11c3d1bfb997bbd946eac195c8b5/winui3/src/Yomori.App/Views/TasksPage.xaml.cs#L2979-L3035)：展开时 Opacity 0→1，Y −6→0；收起反向，180 ms、Cubic EaseOut。 | `OnExpand` 当前切换 `_collapsed` 后 `RefreshChannel` 替换行，`x:Bind QueueVisibility` 立即切换。改为只过渡选中通道的队列正文；标题、按钮与其他卡片不做淡入淡出。 |
| 切换要看的内容 | [PlayDetailTransition](https://github.com/AITNR/Yomori/blob/287a58e6ba3e11c3d1bfb997bbd946eac195c8b5/winui3/src/Yomori.App/Views/TasksPage.xaml.cs#L2520-L2558)：详情 Opacity 0→1，X +8→0，180 ms、Cubic EaseOut。旧版没有日期/时段，这里对齐的是“选中另一项后换内容”的动作，不照搬详情布局或滚动归零。 | `SwitchTo` 当前使用 [ViewMotion](https://github.com/AITNR/Yomori/blob/287a58e6ba3e11c3d1bfb997bbd946eac195c8b5/winui3/src/Yomori.App/Helpers/ViewMotion.cs#L12-L77) 对 `ChannelCards` 做 160 ms、80%→原透明度的浅淡入；`OnSelectSlot` 只有 `Render()`。两条用户选中路径共用新版局部 180 ms 切换，**替换**原来的浅淡入，不叠加，不按翻周方向改变旧版曲线。 |
| 页面加载、保存、撤销、刷新、开关、对话框 | 不是旧版的换详情/展开/拖拽手势；标准控件已有自身反馈。 | 不新增全板闪烁、每行入场、延时关闭对话框、按钮缩放等。上移/下移按钮及 Alt+↑/↓ 仍一步到位并保留焦点，不强迫键盘用户经历拖动状态。 |

### 3. 改动位置及数据流

主要目录 `winui3/src/Yomori.App/Views/`。计划新增 `DailyOrchestrationPage.Motion.cs` 存放本页私有的播放、取消和拖动预览代码，避免修改 `ViewMotion.Show` 默认值影响全项目。不引入第三方动效包，不改配置格式。

**A. 看板内容切换。** 在 `DailyOrchestrationPage.xaml` 的 `BoardScroll` 内为 `ChannelCards` 设置独立视觉容器，透明度及水平位移只作用在该容器。`Scope`、日期条、时段条、提示栏、滚动条、保存/执行按钮不动。以 `(scope, ruleKey, displayedDate, selectedSlot.Id)` 表示当前视图，空时段有明确空值，不能只拿数组下标当身份。

- `DailyOrchestrationPage.xaml.cs::SwitchTo` 保留 `WithDialog`、草稿保存/放弃/取消、`ReadCurrent` 顺序；只在用户切换、成功读取、已装载、前后目标不同且不是 `refresh` 时播放。路由首次恢复与外层导航入场不叠加，同一页面内的选择才播放内部动效。日期改变但继承同一模板仍更新选中日期，不因内容相似吞掉操作。
- `DailyOrchestrationPage.Plan.cs::OnSelectSlot` 验证索引和稳定 slot ID；重复点击不销毁/重建按钮。确实换槽才更新 `_slotIndex`、取消旧拖动、`Render`，复核新键后启动动画。`RenderPlanBar` 和 `RefreshStrip` 会重建按钮，键盘操作只在原焦点被重建时用 slot ID 或日期还原；不把焦点抢到看板，不新增滚动复位。
- `Render`、`BuildChannels`、`ReadCurrent`、20 秒时钟和 `Loaded` 都不是自动播放入口。保存失败、草稿弹窗取消、冲突、跨日刷新、导入、浏览历史或其他程序性刷新不因重绘补播。用户主动切到某个历史日期可播放内容切换，但只读约束不变。现有 `_busy` 拒绝的操作不排队、不重放。

**B. 单通道折叠。** `DailyOrchestrationPage.Channels.cs::OnExpand` 先核对通道 ID 和非空队列，用 `_collapsed` 作最终状态。当前 `PlanChannelRow` 为记录、正文可见性为一次性绑定；仅在现有 `RefreshChannel` 后找旧控件做退场，必定太晚。实施时把纯开合从通道数据重建中分离：引入模板内轻量正文宿主（例如 `QueueBodyHost`）与可更新的标题/正文显示状态，仅展开状态、摘要、折叠符号、无障碍名称发变更通知，不替换 `Scripts` 或整个行。业务数据真正改变时仍走原 `RefreshChannel/BuildChannels`，新容器无动画同步 `_collapsed` 的终态。

- 展开：正文先可见，按参数淡入/复位。收起：先把正文内的悬空焦点移回本卡标题，关闭正文命中及 Tab 进入，再做退场，完成时收布局空间。标题/可访问状态不等 180 ms。不要动画改变 `Height`。
- 每张正在动画的卡片单独持有句柄与代次；重按同一张从当前呈现值反向，不从头闪烁；两张卡片互不停止。完成回调必须匹配页面代次、通道和仍挂载的控件。卸载、整板重建、容器改绑或系统关闭动画时停止并落到最新终态。无脚本则不创建动画。

**C. 同通道拖动。** 在 `ScriptLine` 模板拆开“逻辑槽位”和“动的行内容”：外层负责布局/命中，内层有专用 `TranslateTransform`，落点线或跟手预览层不命中输入。保留 `RowOpacity`（停用时 0.55）的绑定；活动行用外层系数 0.4 压暗，不把绑定改成永久 1。源行跨过兄弟时保证在上层，可在本通道的共同容器上分层；仅对子元素设 ZIndex 不能跨父容器置顶。

1. `OnGripPressed` 检查可编辑、非忙、同一指针且至少两行，捕获指针，但未超过阈值不进入拖动态。记录规则、时段 ID、通道、源 EntryIndex、本轮行引用及视图代次；到达阈值时缓存该队列已实现行的未变换槽位、各自实际高度、抓取偏移。等待行的 `wait:n` 和重复任务的 task ID 都不能充当跨渲染的唯一键。
2. `OnGripMoved` 只做几何计算与视觉更新。使用一致的队列局部坐标及未平移的行槽位；按行中点确定插入位置，向后移动时扣掉被抽走的源行。位移量用源行实际占位，而非硬编码 44 DIP；允许换行说明及不同高度。仅当目标索引改变时更新区间内兄弟行；改变方向时从当前呈现位置接续。返回原位、离开可落队列、进入另一通道都要清掉预览和指示线，**不新增跨通道移动**。滚动时维持同一逻辑坐标；布局或数据失效而无法重定位就取消，绝不用上次坐标提交。
3. `OnGripReleased` 保存候选源/目的后先清理视觉，再复核仍在原时段/通道、索引与行代次有效，调用原来的 `Edit`/`EntryMatches` 及 `InvalidBeforeConnectWaitCount`。有效移动才提交一次并保留原 `RefreshChannel/RefreshStrip/UpdateFooter/OnUpLoaded` 路径；非法「连接前等待」仍提示且不改顺序。无位移、取消、失焦、指针捕获丢失和越界均不写日历、不多一条撤销。重排只改原有草稿，不自动保存。
4. `CancelDrag`/`OnGripLost`/Esc/页面卸载统一取消。先清会话再释放指针，防止捕获丢失回调重入；还原所有本次跟手行/让位行、透明度和指示线。不得以动画完成事件来决定是否更新任务列表。

### 4. 生命周期、可访问性与性能预算

- 使用有名称的局部视觉层；不覆盖原有绑定、样式、控件模板变换、焦点环或自动化 ID。使用 `ViewMotion.IsEnabled()` 判断系统设置；在活动期间如收到动画偏好变化，仅在页面已加载时切回 UI 线程停止当前动画并落终态，卸载解除订阅。设置读取失败也直接显示终态。
- 关闭动画：换内容和开合立刻完成；拖动仅用源行静态标记与目标线，不做跟手镜像或相邻行补间，操作结果与开动画一致。高对比度下落点线采用可区分主题色，不能只靠透明度判断落点；禁用行、焦点环仍可识别。
- 一次内容切换仅一组动画；每个正在开合的正文至多一组；每个正在让位的行至多一组；所有句柄在停止、完成和页面卸载时清掉。指针移动不触发 `Render`、磁盘访问、预检、全页可视树扫描或每帧新建 Storyboard；只在落点变化时更新必要行。没有 UI 线程等待、额外定时器、布局尺寸逐帧动画或人为启动延迟。

### 5. 验证与签收

| 场景 | 通过条件 |
|---|---|
| 和旧版并排对照 | 同一台 Windows、相同 DPI 和窗口大小，分别录旧版及新版，逐项比较拖动让位、开合、换内容的方向、距离、时长和曲线。代码参数与表格一致；60 fps 录屏检测起止允许约 1 帧采样误差，不把显示帧数当作性能承诺。整页入场仍只一次。 |
| 快速输入和重建 | 快速来回点两个时段、连续切日期、同一卡反复展开收起、同时开合两卡、动画中导航离开再返回。最终内容、选中态、焦点归属对应实际成功的最后一次操作；无残影、空白正文、永久透明或跨卡隐藏。 |
| 拖动正确性 | 1 项、3 项、长队列、重复脚本、多个等待步骤、停用行及不等高行；覆盖首尾、向上/向下、回原位、滚动、越过通道边界、Esc、失焦、松手、拒绝非法连接前等待。拖动中顺序不变，一次合法松手只有一次移动、一次撤销能复原；所有取消/拒绝不留变换，不改原数据。 |
| 键盘与辅助功能 | Tab、Enter/Space 开合、上/下移按钮及 Alt+↑/↓ 均可用；收起的子项不可命中、不可 Tab 到；保存/取消对话框顺序和 `AutomationProperties` 名称正确。分别验证动画开/关、高对比度、100%/150% 缩放、960×640 和宽窗；缩放/拖拽时命中与显示一致。 |
| 非动画回归 | 手动刷新、后台跨日、读失败、保存冲突、草稿取消、浏览历史、启用/停用和撤销都没有无关入场。无需开启任何真实通道即可测动效；手动执行/自动连接遵守已有入口与测试，不为验动画派发真实任务。 |

实施验证分三层：① 源码静态检查：扩展 `winui3/tests/verify_tasks_script_settings.py`，检查真实路由、唯一触发点、禁用路径、卸载清理与现有等待约束；② 对不依赖 WinUI 的落点/身份/取消判定做可重复的测试（覆盖重复条目、可变高度、反向与失效代次），随 `.github/workflows/ci.yml` 的日历验证执行，保留 `CalendarV2Checks`，Windows x64 编译和打包只用 GitHub Actions；③ 在 Windows 真机按上表与旧版对照验收。静态断言及 CI 成功不能代替第③层。此计划阶段未跑编译，也未声称做过真机对照。

### 6. 交付顺序与回退

先落“内容切换 + 通道开合”，再落“拖动跟手 + 行让位”，最后做比较与回归；每一步可独立审查。实施经确认后，在 `winui3/CHANGELOG.md` 记录用户看得见的行为。若仅拖动特效出问题，可单独退回当前目标线，保留排序校验、同通道限制、键盘路径和已通过验收的开合/切换；整组撤回只还原本页 UI 与测试，不迁移、回滚或覆盖用户排期。**当前交付是这份计划；没有修改应用代码、提交、推送或发布。**
