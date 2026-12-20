# MCP 条件队列与脚本管理实施计划

基线：`54a804aa`。状态：待确认。以下接口为拟议扩展，不代表当前版本已经提供。范围仅限 Yomori；调用方负责意图理解、任务选择和业务结果判断。下文源码路径相对 `winui3/src/Yomori.App/`。

## 一、P0：让 Keep 预检与派发一致

`ViewModels/MainViewModel.ConditionalQueue.cs:44` 的 `BuildConditionalPlan` 自初期审批队列实现起采用保守准入。当前 92–96 行合并七种条件。已在在线通道复现旧 blocker，配置中的 UU 开关命中该判断。`MainViewModel.cs:3208、3260、8636、9614` 已分别跳过条件运行的 UU 调度、主控切回、关机和自动退出。连接动作仍可独立触发修正。安装载荷警告不能解释这条预检分支。

抽取不可变运行策略，单通道和组快照、提交重算、`BindConditionalCommand`、派发及异常收尾使用同一策略。仅复用在线本机副会话，不创建连接、不修改或临时还原全局配置。将有效策略纳入审批摘要，旧快照失效时要求重新预检。

| 条件 | 处理与稳定原因码 |
| --- | --- |
| RDP 未开启 | 硬阻塞 `rdp_disabled`，不退回本地执行 |
| 完成关机 | 保留配置，条件命令固定关闭；核对批次及异常路径后才解除 `shutdown_after_done` |
| 完成退出 | 条件批次禁止自动退出；核对失败和取消路径后才解除 `auto_exit_after_done` |
| 自动切回 | 不主动连接、不请求切回；不能隔离时 `controller_return_conflict` |
| UU 修正 | 开关本身不阻塞。核对 `UuSessionFixScheduler.IsWaiting/IsRunning` 和连接并发窗口；无法隔离的既有操作返回 `uu_fix_pending` / `uu_fix_running`，不取消用户操作 |
| 非 Keep 收尾 | `finish_not_keep`，标出通道与实际动作，禁止静默改写 |
| 不支持的启用任务 | `unsupported_task_kind`，标出任务；不能直接丢弃等待、依赖或收尾行 |

`BuildConditionalPlan` 分开做可独立验证的检查与依赖有效计划的检查，避免无效范围、空数组或多通道时访问首项。保留旧 `executable`、`blocker` 和优先级，新增 `blockers[]`，含 code、category、scope、channel_id、task_id、field、current、中文 message、retryable、retry_after_ms、user_action_required、suggested_action、next_tool。仅返回已确定信息，已隔离设置放入有效策略说明。区分空选择、超限、身份冲突、代理离线、代次变化、能力不足与权限不足。结果附未派发、已派发或未知；未知先查原操作，不自动重发。拒绝未授权查询敏感信息。

## 二、P0：身份迁移和编辑事务

- `MainViewModel.ScriptSetup.cs:14` 已给 MCP 新建任务分配 ID；不重复生成。`MainViewModel.cs` 的 `AddTaskToScope`、`AddTaskRelativeToSelection`、导入、复制和配置加载完成处共用身份分配器。仅脚本任务需要 ID，含停用项；移动、撤销、快照克隆和编辑保留 ID，真正复制重新分配且不复制授权。
- `ConditionalSnapshot` 现有 prepare 扫描全表，`Services/YomoriMcpServer.cs:845` 未传 scope。正常配置加载成功后、开放编辑前在副本上按全局不区分大小写检查缺失、非法和重复 ID。唯一合法 ID 不变；已有托管授权存在歧义时拒绝猜测归属，不转移授权。经现有配置事务一次持久化，失败恢复原对象与磁盘状态，禁止覆盖损坏配置。只读查询不写入；显式 `prepare(scope_channel)` 复用迁移逻辑，仅写目标范围，全局查重；无变更不保存。失败给出可恢复操作。
- `Services/YomoriMcpServer.Scripts.cs:119` 合并编辑和传输占用；任务保存分支在获取传输租约之前返回。`Views/TasksPage.xaml.cs:1023` 还包含草稿、拖动、目录选择和待提交开关。现有证据不足以认定锁泄漏。先在隔离夹具记录请求、UI 事务、`SaveConfigNow`、`ScriptEditSaved/SyncForm` 和异步回调前后的占用变化，再修复可复现的残留。区分 queue_running、start_pending、config_applying、editor_dirty、toggle_pending、transfer_active 等；真实草稿不得清除。以 finally 释放本操作拥有的状态，传输回滚完成后才释放租约。异步操作返回 operationId，不以 sleep 或强制解锁代替完成。先保证四次连续写入，批量事务仅在需要跨任务原子性时另议。

## 三、P1：下载诊断与本地导入

历史 `mcp-script.request` 日志记录 native 10061（连接被拒绝），没有目标端点证据，不能归因为代理。另有确定的匹配缺口：`Presets/launch_presets.json:1424` 仅匹配中国区 7z，`ScriptPackageService.ReadRelease/AssetMatches` 不会选中已核实的 `ok-ww-win32-China-full-v3.8.35.zip`。两者分别测试。

1. 从 `UpdateNetworkSettings.FromConfig` 经 `ScriptPackageTransfer.ResolveAsync`、`UpdateService.GetLatestGitHubReleaseAsync`、`ReadRelease`、`DeliveryAsync`、下载、校验、解压、注册分别记录阶段。按目录声明完整包 `ok-ww-win32-China-full-{tag}.zip` 并兼容已核实旧包，拒绝跨区、增量包、歧义和错误来源。保留版本、仓库、URL、SHA-256 与镜像手动选择规则，不改变应用更新代理。预览不请求付费交付链接。
2. 保留旧 status，附 diagnosticId、stage、reason、恢复动作。分类覆盖 source_unreachable、proxy_error、api_rate_limited、release_not_found、asset_not_matched、ambiguous_asset、checksum_unavailable、checksum_mismatch、directory_conflict、permission_denied、manual_setup_required。新增只读 `yomori_diagnostics` 按编号查询有限期脱敏记录，限制调用权限与作用域，不暴露路径、代理地址、原始异常或令牌。旧记录无额外证据时不推断。
3. `yomori_script_package` 增加 `import_preview` / `import`，由主控用户选择目录、入口或便携包，MCP 仅引用短期选择凭据。复用 `ScriptSetup`、`FindEntries`、`ScriptInstalledVersion`、`ScriptPackageInstall` 与确认机制；预览识别候选项目、版本、预设、来源及重复安装。确认绑定用户选择、规范路径、文件身份与内容摘要、目标和 revision，提交时重新核验。禁止任意路径浏览、重解析点逃逸、压缩包越界、超限解压及覆盖；目录就地登记，便携包隔离暂存后原子落盘。失败只清理自有新增内容。返回可重启复用的 entryId；本地来源不冒充已验证发布包，不自动执行、不授予配置权限。

## 四、P1：只读能力、任务选择与回执

- `yomori_diagnostics` 无编号时返回协议与主控/代理版本、通道就绪、有效 Keep 策略、相关设置、编辑占用、安装作业及适配能力。与快照共用检查结果，不发起连接或修复。`yomori_scripts installed`、任务清单与快照公开同一稳定 ID（沿用各自字段风格）；由目录和预设补齐名称、游戏、项目、脚本、预设、启用、顺序、超时、托管状态和设置版本。展示字段不作为授权凭据，不泄露自定义参数。
- 保留 `conditional-queue-v1` 完整队列和组行为。新增协商能力 `selected_tasks_v1` 与独立 `snapshot_selected` / `start_selected`，要求单一 scope_channel、非空唯一 task_ids，最多 128 项。旧服务不支持时停止，不回退整队。首版只接受该通道已启用脚本，停用项明确拒绝并提示另行确认启用。按配置顺序及原位置排序，列出未选项；无法满足依赖、等待或非 Keep 收尾时拒绝。
- 筛选发生在 `RdpChannelPlanner.Plan` 之前，仅构建选中脚本和必要 Keep 行的副本。`QueueRequest`、`QueuePlan`、`MatchesPlan`、`BoundQueue` 和 `ConditionalQueueJournal` 绑定模式、范围、有序 ID、binding_digest、finish_digest、revision、托管设置及代理代次。UI 同一事务重算、比对、持久预留、冻结派发；审批后变动拒绝，同一操作重放只读回执，身份冲突不复用。不得改原任务启用状态。
- `UpdateConditionalReceipt` 当前以命令、代次和代理终态结算。扩展 `ConditionalQueueJournal` 与任务事件映射，按 run、command、代次及冻结任务位置关联，记录阶段、耗时、失败、跳过、进程存活、安全继续和人工介入。保留重启恢复与取消；无可靠事件为 unknown。队列接受、启动、退出、脚本报告成功各自独立，不推断业务完成或奖励领取。

## 五、P2：首次配置与内部任务

在 `ManagedScriptSettings`、`LaunchPresetLibrary` 和 `YomoriMcpServer.ManagedScriptSettings.cs` 扩展版本化适配，优先核对普通 ok-ww、SRA、OneDragon 和 ok-ef 的真实配置样本。`yomori_config(section=script_settings)` 区分 installed、initialized、runnable、game_configured、supports_settings、supports_daily、needs_manual_setup、available_presets、available_tasks 和 blockers。标注证据来源，无法验证的值为 unknown，首启、依赖、登录和副会话可访问性分别报告。不能把第一个预设当作每日，也不能把专用版本授权套用到普通入口。仅已验证适配允许 `script_settings_update`，沿用逐任务授权、预览确认、字段白名单、版本复核与失败恢复；其余提供人工步骤。

## 六、验证和交付

1. 云端 `RunnerMemoryChecks` 已链接 `ConditionalQueueCases`、日志账本、脚本安装和配置服务。将新策略、迁移和选择器的生产实现链接进测试；另补真实 ViewModel/UI 调度验证，不能用替身通过代替界面验收。构建及编译测试只走 `.github/workflows/build.yml` 对应的 GitHub Actions。
2. 验证七类开关与多重冲突、UU 空闲/等待/运行、提交前代次变化、成功/取消/异常均不触发切回、关机、注销或额外修正。验证旧版整队、分组、选择顺序、遗漏/重复/跨通道/停用、设置变更、重复提交及响应丢失。核对冻结命令和持久配置不变。
3. 临时配置覆盖缺失、重复、复制、移动、重载、只读、作用域、保存失败和授权冲突；连续创建并修改四种脚本，注入真实草稿、取消、超时和回滚。模拟网络拒绝、限流、代理、混合资产、摘要错误、恶意归档、重复导入、预览后替换、首次配置未知和授权失效。
4. 本地仅做静态、协议样例和差异检查。实机先只读核对通道、四类脚本、停用项、能力和快照。真实任务写入、安装、连接、队列和游戏输入另需授权。分别报告源码、云端测试、产物和实机未验证项。
5. 同步 README、协议、错误码、`winui3/CHANGELOG.md` 及独立 `docs/mcp-agent-integration.md`，提供从发现、连接、安装、配置、创建、选取、预检、提交、监控到异常恢复的完整 JSON 示例。按授权核对上游基线、快进推送及同 SHA 构建，不创建正式发布。
