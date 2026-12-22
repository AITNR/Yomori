# 移除 MAS 后端与专属前端计划

## 交付状态

- 本文是后续实施的技术计划。当前只新增本文。
- 本文基于本地与远端 `main` 的 `2fd2749a86c0e5048e09abdbb59631816bcd53ba`，工作树干净。
- 计划确认后才修改代码。提交、推送、正式发布和设备安装按本次授权范围执行。
- 所有编译和编译型测试只在 GitHub Actions 执行。本地只做源码、差异和无需编译的检查。

## 目标与边界

最终版本不再提供 MAS 插件宿主。用户界面移除 MAS 插件中心、入口菜单、分类、按钮、设置、账号编辑器和任务编辑分支。

删除 MAS 宿主、下载与维护服务、组件清单、Worker、传输协议实现、捆绑运行时和专属发布流程。保留现有普通脚本设置、可搜索脚本目录、手动添加、任务库、日历、MCP、RDP、多画面和相对鼠标改动。

旧任务配置继续留在原位置。原任务顺序、字段值和 `mas_profile_json` 密文不自动修改。旧任务不再执行，也不会被交给仍支持 MAS 的旧代理。

升级、启动和更新不得自动删除机器上的 MAS 残留。不得删除历史 Release、标签、资产或 Actions 记录。新版本不再生成或发布新的 MAS 资产。

本次范围不是清理所有叫“MAS”的文字。基线已有的普通脚本预设、日志识别和 `AUTO-MAS.exe` 启动配置属于普通脚本能力，继续保留。MAS 插件宿主新增的专用逻辑才删除。

## 基线与 Git 策略

PR #37 的合并提交是 `189354765bb213a8faf2359ee5c808ac323e656c`。它包含 49 个提交和 103 个文件。此后主线第一父线有 35 个直推提交，其中 25 个与 MAS 有关或混有其他改动。

已有反向补丁检查只能证明 32 个文件不能直接套用，不能替代 Git 合并模拟。本计划不依赖该数字决定提交范围。

实施时保留全部历史。不要反向合并 PR #37。不要批量 `git revert` MAS 提交。不要用旧版本文件整份覆盖混合文件。

采用面向当前源码的前向删除提交。整目录和仅服务于 MAS 的文件可以整份删除。共享流水线和协议只删除 MAS 分支，并保留后来加入的通用能力。

以下混合提交必须拆开处理。

| 提交 | 保留 | 移除 |
| --- | --- | --- |
| `7ecb0d1ac5` | 普通脚本设置总览、脚本目录、导航和通用编辑流程 | MAS 草稿、MAS 分组、MAS 摘要和保存分支 |
| `9cd27193b8` | 任务库、日历、队列、MCP 编排和备份恢复 | 日历中的 MAS 账号解析、账号租约和配置同步 |
| `fc047103a9` | 任务库和普通入口 | MAS 插件中心、专属卡片、分类、菜单和插件发布渠道 |
| `bb91c32416` | 正常应用打包、更新包识别和安装包校验 | MAS 组件清单、运行时、插件 ZIP、下载和安装规则 |
| `cb992a8bae` | 精确提交复用的通用验证与脚本适配复用 | MAS 验证种类、规则、产物和 `mas-host` 依赖 |
| `54ab3851a8` | 相对鼠标、多画面视角和普通 MCP、RDP 能力 | 无。不要回退本次提交 |

## 删除边界

以下路径可以整体删除。删除前先完成兼容保护和共享代码解耦。

- `winui3/mas-host/` 整个 Python 宿主和测试。
- `winui3/agent-rs/src/` 下的 `mas.rs`、`mas_assets.rs`、`mas_downloads.rs`、`mas_transport.rs`、`mas_worker.rs` 和 `zip_safe.rs`，以及 `winui3/agent-rs/build.rs`。
- `winui3/agent-rs/tests/fixtures/mas_bettergi_scenario/`。
- `winui3/src/Yomori.App/Models/Mas*.cs`。
- `winui3/src/Yomori.App/Services/Mas*.cs`。
- `winui3/src/Yomori.App/Views/MasPluginCard.cs`、`TasksPage.Mas*.cs`。
- `winui3/tests/MasComponentsChecks/`、`MasHostServiceChecks/`、`MasNotificationArchiveChecks/`、`MasProfileChecks/`、`MasRedactionChecks/`。
- 通用测试项目中的 MAS 专用文件和夹具，例如 `MasComponentTransportChecks.cs` 与 `MasRemote*Checks.cs`。
- `winui3/tools/Measure-MasSession.ps1`、`winui3/tools/Run-MasCiSuite.ps1` 和 `winui3/tests/verify_mas_packaging.py`。
- `.github/workflows/mas-catalog-release.yml`、`mas-components.yml` 和 `mas-upstream-candidate-review.yml`。
- `.gitignore` 中只为 MAS 构建产物存在的条目。

`Yomori.App.csproj` 删除嵌入 `mas-components.json` 和 `admin_policy.json` 的项。Rust 工程删除 MAS 模块、构建脚本引用和仅供 MAS 使用的依赖。更新 `Cargo.lock` 时核对差异，保留其他依赖的锁定版本。需要编译的验证在 GitHub Actions 执行。

旧的 MAS 设计文档退出有效产品文档集合。`docs/ci-exact-validation-reuse-plan.md` 仍需保留，因为它记录通用 CI 复用机制。实施提交时再更新 `winui3/README.md` 和 `winui3/CHANGELOG.md`，本次计划不改它们。

## 共享入口与修改粒度

| 文件 | 保留 | 删除或调整 |
| --- | --- | --- |
| [TaskConfig.cs](../winui3/src/Yomori.App/Models/TaskConfig.cs) | 普通任务字段、顺序、克隆和 JSON 结构 | `ReadMasProfileJson`、`SetMasProfileJson`、`BindMas`、`SynchronizeMasScriptRoot` 及字段清理 |
| [CalendarPlan.cs](../winui3/src/Yomori.App/Models/CalendarPlan.cs) | 任务定义复制、日历引用和通用校验 | `EnsureEncrypted` 对旧 MAS 字段的重写 |
| [AppConfig.cs](../winui3/src/Yomori.App/Models/AppConfig.cs) | 通用应用设置 | `mas_preview_plugin_ids` 及归一化 |
| [App.xaml.cs](../winui3/src/Yomori.App/App.xaml.cs) | 启动和通知初始化 | MAS 绑定和后台组件状态刷新 |
| [ScriptRunner.cs](../winui3/src/Yomori.App/Services/ScriptRunner.cs) | 等待、收尾、普通脚本、监控、清理、`RaiseTaskCompleted` 和完成事件 | `RunOneTaskCore` 的 MAS 绑定、`HandleTimeout` 的 MAS 分支和 MAS 清理 |
| [AgentProtocol.cs](../winui3/src/Yomori.App/Services/AgentProtocol.cs) | 普通会话、命令、日志、截图和相对鼠标消息 | MAS 数据帧、组件上传、下载业务模型和处理路由 |
| [AgentSessionGateway.cs](../winui3/src/Yomori.App/Services/AgentSessionGateway.cs) | `WriteCommandCore` 的普通命令派发、日志和终态处理 | 双向 MAS 流、组件计划、远端拉取和 `RunRemoteMasAsync` |
| [AgentSessionServer.cs](../winui3/src/Yomori.App/Services/AgentSessionServer.cs) | `ReadLoopAsync`、`SendCommand`、普通消息路由和 `SendRelativeMouse` | MAS 流、资产表、`CurrentMasAgent` 能力判断和拒绝提示 |
| [RdpBridge.cs](../winui3/src/Yomori.App/Services/RdpBridge.cs) | `WriteCommand` 的文件桥普通命令 | MAS 拒绝分支和对 MAS 字段的复制清理 |
| [MainViewModel.CalendarDispatch.cs](../winui3/src/Yomori.App/ViewModels/MainViewModel.CalendarDispatch.cs) | 通用日历冲突、队列、派发和结算 | `ReadCalendarMasAccount`、MAS 账号租约、配置读取和脚本根同步 |
| [TaskWorkspacePage.Library.cs](../winui3/src/Yomori.App/Views/TaskWorkspacePage.Library.cs) | `QueueNewTask` 的任务库、普通脚本、归档和通用编辑 | `OnFilter` 的 MAS 分类、MAS 菜单、摘要和新建分支 |
| [TaskWorkspacePage.xaml](../winui3/src/Yomori.App/Views/TaskWorkspacePage.xaml) | 任务库、普通脚本和归档筛选 | “MAS 插件”筛选菜单 |
| [TaskWorkspacePage.Queues.cs](../winui3/src/Yomori.App/Views/TaskWorkspacePage.Queues.cs) | 队列展示、搜索和运行 | MAS 名称展示和对旧任务的可执行假设 |
| [TasksPage.ScriptCatalog.cs](../winui3/src/Yomori.App/Views/TasksPage.ScriptCatalog.cs) | `ShowScriptCatalogAsync` 和普通脚本选择 | `OnOpenMasPluginCenterClick`、`OnManageMasComponents`、`OnChangeMasProgram` 和 MAS 路径处理 |
| [TasksPage.ScriptSettings.cs](../winui3/src/Yomori.App/Views/TasksPage.ScriptSettings.cs) | `SaveScriptSettingsDraftAsync` 的普通脚本总览、启动、日志、子任务和路径校验 | MAS 草稿保存、MAS 分组、账号页和计划页 |
| [TasksPage.xaml](../winui3/src/Yomori.App/Views/TasksPage.xaml) | 普通控件和脚本编辑区 | MAS 模板、入口、卡片、切换按钮和详情区 |
| [TasksPage.xaml.cs](../winui3/src/Yomori.App/Views/TasksPage.xaml.cs) | 普通任务选择、保存、校验和运行提示 | MAS 草稿、脚本根同步、MAS 超时文案和 MAS 编辑状态 |
| [agent-rs 协议与会话](../winui3/agent-rs/src/session.rs) | 普通握手、命令、输入、日志、截图和相对鼠标 | MAS 命令分支、流管理、Worker 启动和组件同步 |
| [ci_validation_reuse.py](../winui3/tools/ci_validation_reuse.py) | 精确运行、来源、产物和脚本适配复用 | MAS 种类、重打标签、规则和 `mas-host` 导入 |
| [package_release.py](../winui3/tools/package_release.py) | 普通应用、代理、安装版和绿色版打包 | MAS 参数、清单验证、运行时复制和组件检查 |
| [installer.iss](../winui3/tools/installer.iss) | 正常覆盖安装和旧代理处理 | MAS 文件部署和升级时自动删除旧 MAS 目录 |

界面入口以任务库和通道任务页为准。两边都移除 “MAS 插件中心” 和 MAS 新建入口。任务库只保留通用任务、普通脚本和归档视图。普通脚本设置总览继续复用 [MainWindow.ScriptSettings.cs](../winui3/src/Yomori.App/Views/MainWindow.ScriptSettings.cs) 和 [TasksPage.ScriptSettings.cs](../winui3/src/Yomori.App/Views/TasksPage.ScriptSettings.cs)。不要回退整个设置总览提交。

## 旧配置兼容

`TaskConfig` 继续接受三个原 JSON 键。

| JSON 键 | 新含义 |
| --- | --- |
| `mas_plugin` | 旧任务标记，不提供插件功能 |
| `mas_community_hash` | 旧任务原始值，不参与解析 |
| `mas_profile_json` | 不透明字符串，不解析或解密 |

三个字段改为原始兼容字段。setter 不裁剪、不验证、不加密、不解密。删除 `MasProfile` 依赖后，应用不再调用 DPAPI 处理这些值。旧配置中偶见的明文值也保持原样，不在启动或保存时迁移。

这些字段必须继续参与 `TaskConfig` 的克隆、JSON 保存、导入导出、备份恢复和任务定义复制。不能让它们落入会被序列化器丢弃的未知字段。应用不得读取旧脚本目录中的 `yomori-mas.json`，不得改写或删除该文件。

`Order`、`ScopeOrder`、通道归属和日历引用保持原值。升级不自动停用、归档、重排或删除旧任务。只有用户通过现有通用操作才能改名、停用、调整顺序、归档或删除。

旧任务判定只看任务对象中的非空兼容字段。不要根据任务名、脚本路径、`AUTO-MAS.exe` 或目录名称猜测。这样可以避免把普通 AUTO-MAS 脚本误判为 MAS 插件任务。

新增一个通用兼容检查。建议放在独立的 `TaskCompatibilityGuard` 中，提供单任务检查和批次检查。检查结果包含任务稳定 ID 和通用原因，不包含配置正文。

## 通用列表与失败状态

默认任务库仍显示旧任务。其名称、顺序、所属通道和启用开关原值保留。旧任务使用现有状态标签显示“当前版本无法执行（旧 MAS 任务）”。界面移除 MAS 分类、菜单和专用按钮。

“普通脚本”筛选继续只显示普通脚本。旧任务只在默认任务视图和它原有的日历、队列引用中可见。旧任务被用户停用后仍保留标签。界面不显示密文、插件配置或可编辑的 MAS 字段。

选中旧任务时使用现有通用提示区。提示写明当前版本已移除该执行方式，任务不能运行。用户仍可停用、重命名、调整顺序、归档或删除。应用不得把旧任务当作普通脚本打开脚本路径选择器，也不得提供静默转换。

随任务库重启后的普通脚本操作不得清理旧任务。克隆旧任务会继续复制兼容字段，因此会产生另一个已停用条目。若现有界面提供复制操作，应在兼容检查中说明结果或禁用该操作，不能把副本变成可运行脚本。

旧任务在通用列表、队列和日历中显示相同原因。执行尝试进入通用任务失败状态。不要为 MAS 新建通知类型、详情页或恢复入口。

## 执行数据流与队列结算

在本地执行组、任务库、通道任务页、日历与 MCP 的现有预检或执行入口识别旧任务。会话网关与文件桥在写出命令前复查。兼容检查沿用各入口已有的失败粒度。逐任务执行入口把启用的旧任务记为一次任务失败，并按现有规则继续处理普通任务。整批预检入口按现有拒绝路径结算一次，并在写命令或分配租约前返回。旧任务不会进入代理命令或启动进程。

停用的旧任务沿用现有过滤逻辑，同批普通任务仍可执行。预检拒绝后，用户停用或删除旧任务即可重试。

失败文案使用现有通用对话框和状态区。可写为“任务「名称」来自已移除的 MAS 功能，当前版本不会执行。请停用或删除该任务后重试。”日志记录任务 ID、来源入口和同一原因。不得记录密文、form payload 或插件配置正文。

[ScriptRunner.cs](../winui3/src/Yomori.App/Services/ScriptRunner.cs) 保留第二道运行时检查。若其他调用方绕过批次入口，旧任务在启动前通过现有异常完成路径结束。该路径只报告一次异常任务完成，不启动任何进程。正常批量入口已经失败时，第二道检查不得再次结算。

日历在创建通道占用和启动会话前标记计划受阻。旧任务不进入排队和派发。下次计划在用户停用或删除旧任务后按正常规则重新判断。MCP 直接运行入口返回现有运行拒绝，不创建远端命令。文件桥在写共享命令目录前拒绝整批。

代理端保留独立防线。新主控的安全检查不能替代代理检查，因为旧主控仍可能连接新代理。

## 主控与代理兼容

协议版本保持不变。移除 MAS 能力采用兼容缩减，不引入新的必填握手字段。

| 组合 | 行为 |
| --- | --- |
| 新主控到新代理 | 普通命令、日志、截图、状态和相对鼠标继续工作 |
| 新主控到旧代理 | 读取并忽略旧代理通告的 `masExecutor` 和 MAS 扩展。不得发送任何 MAS 命令 |
| 旧主控到新代理 | 新代理不再通告 MAS 能力。旧主控仍发送 MAS 命令时，新代理用现有负回执拒绝 |
| 旧任务到任意代理 | 主控在派发前拦截。新代理仍在命令入口独立拦截 |

[AgentProtocol.cs](../winui3/src/Yomori.App/Services/AgentProtocol.cs) 的读取器必须容忍旧代理仍然发送的 `masExecutor`。该字段只用于保持连接兼容，不参与能力判断。删除所有消费它的网关和服务端入口。

新主控读取器同时忽略旧代理残留的 `mas_*` 帧。忽略动作不建立流、资产或下载对象，也不断开普通会话。

新代理的问候不再携带 MAS 能力。旧主控把缺失值解释为不支持，并在发送前拒绝 MAS 任务。不能把缺失能力编码成任何非零值。

旧主控若绕过能力检查，代理在解析任务为普通 `TaskSpec` 前检查原始 JSON 对象。发现非空的 `mas_plugin`、`mas_community_hash` 或 `mas_profile_json` 后，代理立即返回现有 `Ack { ok: false }`，不写入状态目录，不创建 Worker，不启动 `script_path`，不继续执行该命令。检查不得读取或记录密文字段内容。

旧主控若继续发送 `mas_*` 帧，代理只保留最低限度的线级识别和丢弃逻辑。帧不得访问文件系统、下载网络、创建进程或进入普通任务路径。处理结果写一条不含载荷的兼容日志，连接继续服务普通命令。主控收到命令负回执后应结束原队列，不能等待不存在的正常状态流。

Python Worker、组件传输和跨机协议实现全部删除。上述识别代码只是兼容拒绝边界，不包含 MAS 业务、加密、安装、下载或执行代码。

## 分阶段实施

### 第一阶段，建立兼容保护

先把旧字段改为不透明原值，加入通用判定和执行入口检查。加入主控和代理双侧拒绝。尚未删除界面前，先证明旧任务不会被普通脚本路径执行。

验证重点是序列化原值、顺序、停用放行、预检拒绝和单次结算。先完成保护，再删除界面和执行模块。

### 第二阶段，移除专属界面

删除插件中心、入口菜单、分类、插件卡片、预览设置和 MAS 编辑分支。把任务库新建入口统一接到普通脚本选择器。保留普通脚本设置总览、外部日志、子任务、路径校验和任务库操作。

为旧任务增加现有通用状态和提示。移除任务库的 MAS 筛选和摘要。普通脚本筛选保持可用。队列与日历只显示通用受阻原因。

### 第三阶段，移除共享代码中的 MAS 路径

清理 `ScriptRunner`、会话网关、会话服务端、文件桥、日历派发、应用启动和更新流程中的 MAS 分支。删除 `Models/Mas*` 与 `Services/Mas*`。保留相对鼠标和普通消息处理。

更新普通测试项目的编译项和引用。把兼容拒绝测试放入通用项目，不保留以 MAS 功能命名的测试工程。

### 第四阶段，移除代理实现

删除 Rust MAS 模块、构建脚本、依赖和夹具。保留命令解析中对旧字段的拒绝与线级丢弃。验证普通命令、日志、截图、窗口输入和相对鼠标不受影响。

### 第五阶段，移除发布链路

先把 `ci_validation_reuse.py` 从 `mas-host` 解耦，再删除该目录。保留精确提交、工作流、运行、尝试、产物和真实步骤校验。只保留脚本适配等通用验证复用。删除 MAS 输入规则、重打标签和缓存路径。

删除 MAS Actions 工作流、组件作业、清单生成、归档校验、发布资产和包内目录。更新 `build.yml`、`ci.yml`、`release.yml` 和 `verify-shared-rdp-rollout.yml`。保留普通构建、验证复用、安装包校验和独立归档。

从安装器删除 MAS 目录部署和升级删除项。应用启动和更新器不得新增残留清理。旧安装产生的 `{app}\mas-components` 与 `Program Files\Yomori.Components\MAS` 留在用户机器上。历史 Release 和标签不删除。

### 第六阶段，文档和测试收尾

更新普通使用说明和更新日志。删除或标明已经失效的 MAS 产品文档。保留 CI 复用、RDP、MCP、日历和普通脚本文档。清理剩余源码引用，只允许兼容字段、兼容拒绝、测试夹具和本次移除记录出现 MAS 字样。

按上述顺序实施和检查。实施完成后审查累计差异，再按授权提交和推送。GitHub Actions 对实际推送的提交编译。正式发布和设备安装仍分别核对授权。

## GitHub Actions 验证

本计划执行期间不运行本地编译。通过授权分支或 PR 在 GitHub Actions 验证整合后的改动。按运行 ID、`headSha`、作业名和结论记录证据，并为每次构建保留独立归档。

建议的验证分层如下。

| 层级 | Actions 内容 | 必须证明 |
| --- | --- | --- |
| 通用 CI | 脚本适配、任务库与日历、普通 C# 测试、Rust 测试 | 非 MAS 功能继续通过，兼容保护正确 |
| 编译 | WinUI 应用、代理、原生依赖和普通测试工程 | 删除模块后没有残留引用，普通协议仍可编译 |
| 构建打包 | 安装版和绿色版打包、清理包检查 | 产物不含 MAS 宿主、组件清单、运行时或插件 |
| 安装验证 | 隔离环境覆盖安装和目录保留检查 | 升级不自动删除旧 MAS 残留 |

在 `ci.yml` 中移除 `mas-compatibility` 作业和 `build`、`archive` 对它的依赖。保留 `adaptations`、`calendar-v2` 和普通 `build`。脚本适配仍可使用精确验证复用，但不得依赖已删除的 `mas-host`。

在 [build.yml](../.github/workflows/build.yml) 中删除 MAS 输入、工件下载、清单生成、内联校验、测试、内置文件检查和安装验证项。普通构建、文件清理检查、安装器和测试版归档继续保留。

在 [release.yml](../.github/workflows/release.yml) 中删除 MAS 组件作业和发布资产。只保留应用安装版和绿色版资产。不要在此计划中触发正式发布。

## 验收标准

1. 源码不再包含 MAS 插件中心、入口、筛选、专属设置、账号编辑器、Worker、组件安装、下载、维护或跨机传输实现。兼容拒绝、旧字段、测试和移除文档是允许的例外。
2. 旧任务 JSON 经加载、保存、克隆、导入导出和备份恢复后，三个兼容字段的原值、任务顺序、通道归属和引用不变。对这些兼容字段不调用 DPAPI。
3. 启用的旧任务在所有入口都不会启动进程或下发给代理。逐任务入口只为该任务记一次失败并沿用原有续跑规则。整批预检入口在分配通道租约前拒绝，队列只结算一次。
4. 停用旧任务不阻止普通任务。默认任务列表能看到旧任务及通用不可执行提示，普通脚本筛选不包含它。
5. 日历计划命中旧任务时在占用通道前受阻。MCP、文件桥和会话网关走同一判定。用户停用或删除后可以正常重试。
6. 新主控连接旧代理时只处理普通协议。旧代理通告的 MAS 能力不会重新启用任何入口。新代理不会启动普通 `script_path` 来替代旧 MAS 任务。
7. 新代理对旧主控的旧任务命令返回负回执。旧主控结束队列，不挂起。后续普通命令仍可执行。MAS 帧没有文件、网络或进程副作用。
8. 新构建和未来 Release 不含 MAS 宿主、组件清单、运行时、插件归档、MAS 工作流或 MAS 作业。历史 Release、标签、资产和 Actions 记录保持存在。
9. 覆盖安装、启动和更新不删除已有 MAS 目录。安装器不再携带旧的 MAS `InstallDelete` 规则。
10. 普通脚本设置、脚本目录、手动添加、任务库、日历、MCP、RDP、多画面和相对鼠标的现有测试与云端构建通过。
11. 证据来自对应 Actions 运行和提交。没有本地编译结果，也没有把尚未检查的发布或安装写成已完成。

## 实机确认

云端构建完成后，用包含旧 MAS 任务和旧组件目录的测试账户执行一次覆盖升级。安装操作需要单独授权。

升级前记录任务文件和相关目录。升级后确认旧任务仍在原通道和原顺序中，界面显示通用不可执行提示。保存一次普通任务，再检查旧任务字段值和密文未变。确认旧 MAS 目录仍在，且没有创建、下载或执行新的 MAS 组件。

在逐任务执行和整批预检入口分别运行包含旧任务和普通任务的测试队列。确认旧任务从未启动，失败只结算一次，普通任务按该入口原有的续跑规则处理。停用旧任务后，确认同批普通任务正常执行。再覆盖普通脚本设置、任务库、日历、MCP、RDP 与相对鼠标。

兼容握手需要旧版本和新版本两个确切的 Actions 产物。分别验证新主控连接旧代理和旧主控连接新代理。记录安装路径、构建 SHA、协议结果、队列状态和失败提示，不记录任务密文。
