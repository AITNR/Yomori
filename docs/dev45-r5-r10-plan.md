# Yomori dev.45 后续重构计划：R5–R10

已按用户要求在指定分支实施；本地非编译检查和未验证项见文末。本地工作树 `D:\yomori\.worktrees\dev38-r2-r4`，分支 `refactor/dev38-r2-r4`，检查起点 `9a0f5d85353fae9511d196d269a9bc2027f4052b`。动代码前复核远端与本地历史；不切换主工作树，不覆盖其他开发者的改动。以下源码路径相对 `winui3/src/Yomori.App/`，行号为本次基线。

## 目标与不改项

继续四层八域的逻辑拆分，不按目录数判断完成。入口只依赖请求和结果契约；跨域用例放在主责域，其他域只提供公开操作，不互改内部对象。保留 App → Core 单向引用、WinUI 和 Rust 实际宿主、五种桌面模式、原存储格式与协议；不加 HTTP 服务。P3 仍只观察，P5 接纳宿主实际结果，P12 只读。每次只替换一条真实路径，不开两个执行器或写入方。

## 先做 R5、R6

### R5a：统一旧队列开关

- `Services/YomoriMcpServer.cs:706` 的 `TasksAsync` 目前直接写 `hit.Enabled` 再调用无返回值的 `FlushAutoSave`。替换为注入的旧队列编辑用例，在 `App.xaml.cs:72` 组装。MCP 留下权限、参数和协议响应；在配置所有者线程用 `LegacyQueueQuery.Ordinary/Find` 定位目标，交给 `Application/Editing/ApplyTaskToggles.cs` 现有应用器 → `ConfigSaveCoordinator.TrySaveEdit`。不把 UI 投影行、撤销记录或真实可变集合交给 MCP。
- 保留 dev.45 的全局 1 基序号、先按全局定位再校验通道、无效数字不回退名称、同名选择顺序与成功响应字段。保持 `start` 独立。目标值相同不重复保存；拒绝、冲突或保存失败返回明确错误。**行为变化：有实际修改的 MCP 请求与 UI 一样受运行中及配置忙碌限制；写盘失败不得报告成功。**
- 补充 `RunnerMemoryChecks` 的真实用例接线和假宿主测试；更新 `test_modular_entry_boundaries.py:37` 的旧写法断言，先覆盖跨通道序号、同值、拒绝、失败回拨和单次提交。不能仅删除断言。

### R5b：分离查询与停止

- `TasksAsync` 的 `list` 和 `stop`、`QueueBrowseTasks` 通过只读查询与停止契约访问宿主。列表保留全量、摘要、分页、游标及全局编号。禁止查询为了查找目标创建连接。停止保留单通道与整轮、仅停脚本、远端能力和原返回语义；请求已发不等于实际终止。其他 MCP 工具不顺带改变权限或协议。

### R6：删除通道以文件提交为界

- `ViewModels/MainViewModel.cs:4396` 的 `RemoveChannelAsync` 保留 R1 只读预检和取消路径。确认后在配置线程复核源、目标、任务身份与忙碌状态，捕获原通道及位置、任务顺序与归属、收尾项、选择和受影响配置引用。用 `Application/Editing/ChannelRemovalPlan.cs` 结合 `ConfigSaveCoordinator.TrySaveEdit` 或同等已有入口一次提交；避免嵌套 `SaveConfig`。
- 应用或写盘失败仅恢复本次有效变更，保留原自动保存意图，不触发画面清理或成功提示。文件提交后才移除对应客户端、释放旧画面、刷新列表；先核对资源身份，不能释放同 ID 的新连接。提交后刷新失败单独报告，不回滚已提交文件、不重复写。接入 `IConfigSaveHost.SaveConfigNow` 已有成功后端点协调，不重复解绑。日历文件不加入本次事务，不自动改派日历绑定。
- 补 `ChannelRemovalChecks`、配置保存与通道生命周期检查；同步替换 `test_modular_channel_lifecycle.py:748,774` 里要求旧顺序的断言。覆盖取消、陈旧确认、写失败、收尾仅一条、回调异常和资源重复释放。

## 后续独立切片

| 批次 | 接入点与数据流 | 保留边界 |
|---|---|---|
| R7 运行协调 | 从 `MainViewModel.McpConfiguration.cs:McpStartHost`、`StartCore`、`RunChannelCoreAsync`、`FinishRunPart` 分批提取启动准备、事实归并和结果发布；先移纯判断，再迁移一个真实主控动作 | 复用 `RunBatch`、Core 账本、现有会话租约。按批次串行登记/终结；日历只发获准集合；代次失效不降级写；送达未知不重发；不跨网络持有全局锁 |
| R8 页面解耦 | 从已迁移的旧队列开关、首页状态和设置命令开始，按页面替换 `App.ViewModel` 整体依赖为只读状态与窄命令；由 `App` 组装 | 旧属性按需转发，不改视觉。页面关闭解除订阅，旧结果不刷新新页面，保留原 20 步任务撤销，不影响执行 |
| R9 可替换能力 | 沿用 `SurfaceMountLease`、`SurfaceCoordinator` 和现有脚本宿主。按实际调用点分离画面订阅、输入授权、脚本准备与执行，先选择已有两种实现的边界 | 不把纹理传入普通业务接口，不让日志决定成功。切换预览不等于断连或停止；保留 GPU 释放证据及真实进程清理判据 |
| R10 收口 | 对照生产入口、XAML 绑定、订阅和测试链接逐项移除已替代的旧转发；增加新增依赖违规检查，列出剩余主 VM 调用与理由 | 不为缩行数搬文件；保留未迁移路径。未验证无界面完整运行前不宣称前后端完全分离 |

## 验证与交付

- 本地只做非编译检查：`git diff --check`、语法解析、`python -B -m unittest discover -s winui3/tests -p "test_modular_*.py"` 及相关独立脚本。每批先补行为保护再改旧结构断言；核对 `RunnerMemoryChecks.csproj` 及默认 `Program.cs` 入口。
- 每批核对差异与提交范围，用户可见变化更新 `winui3/CHANGELOG.md`。只在指定分支提交和推送，按目标仓库规则使用 GitHub Actions 的 `verify-shared-rdp-rollout.yml` 仅产物验证，核对远端 SHA、运行 ID、headSha 和作业结果。禁止本地编译，不合并 main、不发布、不安装或操作真实会话。
- 对照启停、保存、命令写出、结果接纳、通知和资源释放的次数及归属；遇到错目标、双写、重复执行或无法解释的行为差异，停止扩大范围，单独回退对应切片。运行中固定当前批次的实现，不能为回退重发命令。实机及未执行检查另列，不用历史构建替代。

## 实施记录与保留边界

- **R5**：`App` 组装 `McpTaskStart` 和 `McpQueue`。`yomori_tasks` 经 UI 调度后只收发值；`McpChannelQuery.Resolve` 不查询运行时。列表先分配全局序号；启停开关复用 `ApplyTaskToggles`，停止仍交给 `StopScope` / `Stop`，不以请求成功判定进程退出。
- **R6**：`ChannelRemovalPlan.Commit` 单次消费确认，在 `TrySaveEdit` 中执行任务改派、收尾行处理和通道移除。配置写入先排序，在独立副本上规范化，避免保存失败污染活对象的嵌套引用。加载时区分缺失 `channels` 与明确的空列表，独立设置账户仍保留。只有保存成功才按捕获的实例清理旧画面和刷新通道；代理路由仍由 `SaveConfigNow` 协调，日历绑定不改。
- **R7**：`RunLifecycle` 承接并发截断判断、旧队列批次登记、派发事实归并、账本接纳后的结果发布。`MainViewModel` 仍持有 UI 调度、日历授权、网关和会话租约、整轮终结与通知；不再保留独立的 `ObserveDispatchFactCore` 转发。`RunBatch` 和 Core 账本是唯一结算依据。
- **R8**：`HomePageModel` 提供首页绑定、进度汇总、快照和命令，`BooleanSettingsModel` 供首页与设置页共用。`App.CreateLegacyTaskSession` 为每个任务页创建投影，开关和撤销继续由原编辑会话处理。页面原有的订阅解绑和代次检查仍在页面内。
- **R9**：`SurfaceFrameSubscription` 只管理事件；FreeRDP 到帧与 WGC 呈现的时机仍不同。`SurfaceInputPolicy` 分别检查遮罩、面板归属、可见性和锁，不控制 GPU 和连接生命周期。`ScriptRunner` 的 `PrepareScript` / `StartScript` 在构造时确定，生产默认仍为原准备服务及进程启动器；Rust 代理、传输协议、进程跟踪和清理未替换。
- **R10**：`test_modular_dev45_boundaries.py` 检查应用层不能反向依赖页面、新入口不能恢复旧转发、默认启动器接线和测试工程链接。`TasksPage` 的其他编辑命令及持久化自测、`SettingsPage` 的启动项与 RDP 专项、`MainWindow` 的导航/窗口状态、通道与多画面宿主、向导、日历、日志及统计页仍各有主 VM 调用。它们持有现有窗口、状态订阅或专用命令，未在本次改写。首页适配器仍从主 VM 取值，并复用其嵌套快照类型；本次不代表完整无界面运行已验证。

### 验证边界

本地只执行 Python 源码检查、Roslyn 语法解析和差异核对。Windows 行为用例在 `RunnerMemoryChecks` 默认入口，包括跨通道开关、锁定文件后回滚及重试、最后一个通道重载、批次切换、画面退订和脚本准备失败。需在独立分支的 Actions 运行中核实实际执行结果。真机另验：运行时开关拒绝、删除失败后画面仍可用、同 ID 重连不误释放、两种内嵌模式切换及输入锁、脚本进程退出和资源回收。不可用历史构建推断本次结果。

本次本地结果：`test_modular_*.py` 438 项、`test_modular_package.py` 7 项、`verify_tasks_script_settings.py` 19 项及 `verify_packaging.py` 均通过；Roslyn 仅解析本次 27 个 C# 文件，无语法错误。`git diff --check` 及未跟踪文件空白检查通过。远端拉取因开发代理不可达失败，缓存的 `origin/refactor/dev38-r2-r4` 为 `c3ac93c`，不是实时远端证明。未提交、推送、云编译或进行实机操作。
