# MAS 插件宿主会话验收与测量流程

> 历史文档：MAS 插件宿主已移除，本文件仅保留历史设计记录，不再代表当前版本。

本文对应已批准的 [MAS 插件宿主计划书](mas-plugin-host-plan.md) 中的测量与验收要求；配套的 `winui3/tools/Measure-MasSession.ps1` 已随 MAS 宿主移除，不再提供。

## 当前状态

- **真实设备尚未实测，当前没有合规真实测试数据。** 仓库只完成了脚本的 PowerShell 语法解析与内部合成数据自检；真实环境下的单路至四路任务、取消、异常收尾、60 秒残留、跨机映射、内存数字、启动耗时、结果展示与通知均未在本流程下实测。
- 2026-12-20 本机只读元数据核查结果：
  - 已安装 `Yomori 2.6.6-dev.352`（`C:\Program Files\Yomori\Yomori.exe` 产品版本 `2.6.6-dev.352+b244c27cbcc5701e857dc19437b162978feaaa6f`），安装位置与卸载登记一致。
  - 实际组件根路径按生产代码（`MasComponents.ComponentRoot` 与 `winui3/agent-rs/src/mas_assets.rs` 的 `component_root()`）为 `C:\Program Files\Yomori.Components\MAS`（`%ProgramFiles%\Yomori.Components\MAS`）；本机该目录不存在，因此没有已部署的 `mas-runtime\<hash>\python.exe`、插件包或受信组件目录缓存 `.catalog\mas-catalog-v1.json`，测量脚本识别的 `\Yomori.Components\MAS\mas-runtime\` 路径规则与生产代码一致。`%LOCALAPPDATA%\Yomori\MAS` 仅有官方插件目录缓存 `catalog-cache.json`（`MasCatalog`），不是组件安装根目录，不能据此判断组件是否已安装；`winui3/tests/build/mas-measure` 不存在。
  - 已安装配置未发现 MAS/插件执行配置键；核查时没有运行中的 Yomori、Agent、MAS 后端、Worker、BetterGI 或游戏进程。
  - 本机另有独立安装的 `AUTO-MAS v5.10.0-beta.1`（`C:\Program Files\AUTO-MAS`）和用户既有 `%APPDATA%\AUTO-MAS` 数据；其日志是既有测试/启动日志，不是 Yomori MAS 宿主任务，不能作为本计划第一阶段或第三阶段的真实验收数据。
  - 未发现第二个 Windows 账户、已连接目标会话或第二台测试机的运行证据。
- 当前缺失的实测条件：已部署并由 Yomori 管理的 MAS 运行时与固定插件、可用测试账号与脚本/游戏环境、获授权的真实任务派发与取消/异常场景、目标端文件可读性/权限核验条件，以及至少一台受控目标机用于跨机验收。缺少这些条件时不得给出通过结论。
- 禁止在未获授权时操作设备、结束进程、重复登录或注销账号；测量脚本本身只读，不会启动、停止、连接或注销任何进程与设备。
- 本文中的通过条件和验收步骤需由操作者在真实测试机上逐项执行并留存输出。未执行的项目应在验收记录中明确写为「未实测」，不能以合成自检替代真实结论。

## 目标与范围

测量脚本用于在以下场景中按 PID 记录 MAS 会话相关进程的内存、会话/用户归属、启动耗时和任务结束后的残留：

| 场景 | 参数 | 用途 |
| --- | --- | --- |
| 未启用基线 | `-Scenario disabled -RouteCount 0` | 确认未启用 MAS 时不存在完整后端与 Worker |
| 主控空闲基线 | `-Scenario idle -RouteCount 0` | 确认仅有主控与在线 Agent 时的空闲占用 |
| 单路负载 | `-Scenario load -RouteCount 1` | 1 路 MAS 任务执行与结束后 60 秒残留 |
| 双路负载 | `-Scenario load -RouteCount 2` | 2 路并行对照 |
| 四路负载 | `-Scenario load -RouteCount 4` | 4 路并行对照 |
| 取消验收 | `-Scenario cancel -RouteCount 1..4` | 任务执行中取消后的收尾与残留 |
| 异常验收 | `-Scenario exception -RouteCount 1..4` | 任务异常收尾后的状态、残留与不自动重跑 |
| 跨机主控采样 | `-HostRole controller -RouteCount <总路数> -DurationSeconds <窗口>` | 主控端固定窗口采样，核对最多一份后端且无本地 Worker |
| 跨机目标采样 | `-HostRole target -RouteCount <本机路数>` | 各目标机独立采样本地 Worker、会话与残留 |
| 跨机合并审计 | `-AuditPaths <摘要列表> -RunGroup <组名>` | 核对多机时间窗、总路数、后端、残留与证据哈希 |

脚本把「负载 / 取消 / 异常」视为任务场景（`-HostRole controller` 除外）：必须先观察到至少一个 `Worker` 进程；当某次采样中 `Worker` 数量回到 0 时判定任务进程结束，随后继续按 `-ResidualSeconds`（默认 60 秒）采样残留窗口。若超过 `-TaskTimeoutSeconds` 仍未结束，则进入残留窗口并记录问题。

「任务路数」以实际观察到 `Worker` 的路由组（`active_route_group_count`）为准，空闲的在线 Agent 不计入任务路数；`route_group_count` 仍保留全部已观察路由组（包括空闲 Agent）用于核对现场。跨机时主控端按 `-DurationSeconds` 固定窗口采样，不把远端 Worker 不可见误判为缺失；目标端仍执行完整的 Worker 退出与 60 秒残留判定。

## 只读与隐私边界

脚本只读取以下信息：

- `Win32_Process` 的 `ProcessId`、`ParentProcessId`、`Name`、`SessionId`、`CreationDate`；
- `Win32_Process.GetOwnerSid` 返回的用户 SID（仅在内存中用于归属和一致性核对）；
- `Win32_PerfRawData_PerfProc_Process` 的 `WorkingSetPrivate`、`WorkingSet`、`PrivateBytes`、`WorkingSetPeak`、`PageFileBytesPeak`、`ThreadCount`、`HandleCount`，计数器不可用时回退到 `Get-Process` 的部分计数；
- 本机 UTC 时间与采样相对时间。

明确的禁止项：

- 不读取、不保存进程命令行、环境变量、访问令牌、MAS 配置内容、账号信息、日志正文或任何凭据；
- `ExecutablePath` 只在内存中用于角色分类，不写入 CSV/JSON 的 `processes`、`route_groups` 或 `session_groups`，输出也不包含该字段；
- 原始用户 SID 不写入 CSV/JSON；输出只保留本次测量内的匿名分组 `owner_sid_group`（`sid-1`、`sid-2`… 或 `sid-unknown`），同一 SID 在同一 `run_id` 内映射到同一分组，Worker 与 Agent 的 SID 是否一致仍通过内存中的原始值判断；
- 不自动采集主机名、用户名、绝对输出路径或脚本外的文件路径；`host_label`、`run_group` 仅使用操作者显式传入的标签；
- `-HostLabel` 与 `-RunGroup` 应使用不含账号名、IP 地址或真实主机名的中性标签；
- 不读取任务日志来判断结果，不修改、注入或结束任何进程；
- 输出仅包含 PID、父 PID、镜像名、会话 ID、匿名 SID 分组、创建时间、角色、路由归属及内存/句柄/线程计数。摘要中的 `privacy` 段与 `evidence.json` 会记录上述采集边界，便于核对。

## 角色分类与会话关联

脚本按以下顺序给 PID 定角色（`role` / `role_reason`）：

1. 镜像名为 `Yomori.Agent` / `yomori-agent`（忽略 `.exe` 等可执行后缀）的进程：`Agent`（`agent-image`）。
2. 镜像名为 `Yomori` 的进程：路径包含 `\Yomori\agent\` 或 `\Yomori\agent_b\` 时为旧式 `Agent`（`legacy-agent-path`）；否则为 `Controller`（`controller-image`，路径不可读时按 `-ControllerSessionId` 或主控会话判断）。
3. 路径包含 `\Yomori.Components\MAS\mas-runtime\` 的 `python.exe`：`Worker`（`mas-runtime-path`）。提升权限启动时，初始 Worker 与通过受限令牌创建的子 Worker 会同时出现，两者都归为 `Worker`，并按最上层 Worker 归入同一个 `worker_root_pid`。
4. 路径包含 `auto-mas\` 的 `python.exe`：`Backend`（`mas-backend-path`），用于检查主控端与目标端是否存在完整后端。`-HostRole controller` 时所有 `Backend` 计入主控后端并发峰值；`-HostRole target` 时所有 `Backend` 计入目标端完整后端（任何一份都判失败）；`standalone` 按 `ControllerSessionId` 区分主控会话与目标会话。
5. 命中 `-GameProcessNames` 的进程：`Game`；命中 `-ScriptProcessNames` 的进程：`Script`。
6. 其他普通 `python.exe`：路径可读时为 `Other`，路径不可读时标为 `Unclassified`，不会凭猜测归为 Worker 或脚本。
7. 默认 `-ClassifyWorkerDescendantsAsScript $true` 时，Worker 后代中的 `Other` 进程按 `worker-descendant` 归为 `Script`，用于观察脚本及其子进程。

关联字段：

- `agent_pid`：目标侧最近祖先 `Agent` 的 PID；
- `worker_root_pid`：同一任务链最上层 `Worker` 的 PID（初始 Worker 本身为其自身）；
- `route_key`：优先为 `agent:<PID>`，没有 Agent 祖先时回退为 `session:<会话ID>`；
- 每路路由输出 `route_groups`（Agent/Worker/Script/Game/Unclassified 计数、`has_worker`、Worker 根 PID 列表、会话 ID、匿名 SID 分组、峰值汇总），摘要另含 `session_groups` 按 `会话 ID + 匿名 SID 分组` 分组。

Worker 新出现时会核对：

- Worker 的 `SessionId` 是否与所属 Agent 相同；
- Worker 的 `owner_sid` 是否与所属 Agent 相同（SID 不可读时记录警告与计数，不误判为不一致）。

主控端最多一份后端的判定使用同采样时刻的并发峰值 `controller_backend_peak_concurrent`，不再把先后出现的不同 PID 直接当成并发多份；若出现多个后端进程身份但峰值仅一份，摘要会给出重启/替换警告。`disabled` 仍要求全程未观察到任何完整后端。

## 指标口径

| 输出字段 | 来源 | 说明 |
| --- | --- | --- |
| `private_working_set_bytes` | `WorkingSetPrivate` | 专用工作集（进程私有物理内存），不是总工作集 |
| `commit_bytes` | `PrivateBytes` | 专用提交（私有字节）当前值 |
| `peak_working_set_bytes` | `WorkingSetPeak` | 进程总工作集峰值，不是专用工作集峰值；若需专用/提交峰值请结合 `max_single_private_working_set_bytes`、`max_commit_bytes`、`max_peak_commit_bytes` |
| `peak_commit_bytes` | `PageFileBytesPeak` | 提交峰值 |
| `startup_creation_offset_seconds` | `CreationDate - 测量开始 UTC` | 进程创建时间相对测量起点，可跨采样间隔回溯；用于启动耗时对比 |
| `first_seen_lag_seconds` | 首次观察到的时间 `- CreationDate` | 受 `-IntervalSeconds` 采样间隔约束，仅作为辅助核对 |

汇总层同时给出两种口径，不能混用：

- `peak_sum_private_working_set_bytes` / `peak_sum_commit_bytes`：同一采样时刻同一角色（或同一路由）存活进程的专用工作集/提交之和的峰值，用于观察会话总占用；
- `max_single_private_working_set_bytes` / `max_single_commit_bytes` / `max_single_peak_working_set_bytes` / `max_single_peak_commit_bytes`：单个 PID 的观测最大值，用于观察单进程峰值。

注意：

- 已有独立 MAS 后端的历史采样不能当作 Worker 预算；Worker 的基准与峰值必须取本脚本按 `mas-runtime` 路径识别出的进程。
- 性能计数器不可用时会记录 `metric_missing_samples`、`metric_source` 与 `metric_error`；回退到 `Get-Process` 时没有 `WorkingSetPrivate`，该字段会为空，需在结论中注明。
- 采集到的内存是采样观测值，不是连续精确峰值；同一采样时刻的并发进程之和也可能因进程启动/退出落在两次采样之间而偏低。对照时应保持相同 `-IntervalSeconds`、分辨率、通道可见数和预热/启动阶段。
- 摘要 `sampling` 段记录有效采样次数、全窗口最大间隔、残留窗口最大间隔和单次快照最长耗时；若最大间隔超过 `2 × IntervalSeconds + 1` 秒，或单次快照耗时超过 `IntervalSeconds`，会写入 `warnings`，说明采样曾受阻或实际采样频率受 WMI 快照耗时限制，需结合有效采样次数与原始 CSV 复核。
- 摘要 `residual` 段记录残留窗口起止 UTC、任务结束观察时刻（UTC 与相对测量起点秒数）、残余 Worker 身份和新 Worker 身份，用于与 `samples.csv` 和人工操作时间对齐。

## 输出文件

测量摘要 schema 为 `yomori.mas.measure.v2`。每次测量在 `-OutputDirectory`（未指定时默认 `winui3/tests/build/mas-measure/<时间>-<run_id>`）生成：

- `samples.csv`：逐采样点、逐 PID 的固定列明细，包含 `phase`、`owner_sid_group`、角色、路由、内存计数与指标来源；
- `summary.json`：包含主机角色/标签、运行组、参数、隐私声明、指标定义、角色汇总、采样间隔、路由组、会话组、进程摘要、残留时间线与结果、启动耗时、检查项、问题列表与采集器脚本 SHA-256；
- `evidence.json`（`yomori.mas.evidence.v1`）：记录 `summary.json` 和 `samples.csv` 的字节数与 SHA-256、脚本 SHA-256、主机角色/标签和运行组；文件内只写文件名，不写绝对路径；
- 使用 `-ComparePaths` 时额外写出 `comparison.md` 与 `comparison.json`（`yomori.mas.compare.v1`），表格包含主机、期望路数、活动路数、主控后端身份数/并发峰值、目标后端、Worker 指标与残留结果；
- 使用 `-AuditPaths` 时写出 `cross-machine-audit.json` 与 `cross-machine-audit.md`（`yomori.mas.cross-machine-audit.v1`）。

脚本不修改仓库中其他文件，也不要求本地编译。摘要中的 `output` 只记录固定文件名，不记录用户目录绝对路径。

## 真实设备执行步骤（待执行，未实测）

> 以下步骤需要在已按计划部署 MAS 宿主组件、插件包与测试脚本的测试机上进行。真实执行、取消和异常收尾均需授权；不要采集或导出任何账号凭据。

### 1. 准备与基线检查

1. 确认测试机当前安装的 Yomori 版本、代理通道（`agent` / `agent_b`）、`C:\Program Files\Yomori.Components\MAS` 下的 MAS 运行时与插件包安装标记（`%LOCALAPPDATA%\Yomori\MAS\catalog-cache.json` 仅是官方插件目录缓存，不等同于组件已安装），并确认没有遗留的 Worker 或旧测量任务。
2. 确认 BetterGI 及测试脚本、测试账号可用；记录分辨率、显示/可见通道数、主控是否内嵌 RDP 等环境信息，便于同负载对照。
3. 先运行未启用基线：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File winui3\tools\Measure-MasSession.ps1 `
    -Scenario disabled -RouteCount 0 -DurationSeconds 60 `
    -OutputDirectory winui3\tests\build\mas-measure\disabled
```

4. 启动主控并保持 MAS 空闲（不派发任务），运行空闲基线：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File winui3\tools\Measure-MasSession.ps1 `
    -Scenario idle -RouteCount 0 -DurationSeconds 60 `
    -OutputDirectory winui3\tests\build\mas-measure\idle
```

### 2. 单路负载与结束后 60 秒残留

1. 先启动测量脚本（默认在 `Worker` 出现并全部退出后采样 60 秒；`-TaskTimeoutSeconds` 建议不小于任务的最长可接受耗时）：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File winui3\tools\Measure-MasSession.ps1 `
    -Scenario load -RouteCount 1 -TaskTimeoutSeconds 900 -ResidualSeconds 60 `
    -OutputDirectory winui3\tests\build\mas-measure\load1
```

2. 在 Yomori 中派发 1 路 BetterGI / MAS 任务，等待任务自然结束；期间不要手动结束 Worker、脚本或游戏进程。
3. 确认脚本在任务结束后继续运行完整 60 秒再退出，记录 `summary.json` 的 `status`、`checks`、`role_summary`、`route_groups`、`residual`、`startup` 与 `issues`。
4. 若任务在超时前未观察到 Worker，或任务结束后残留窗口仍有 Worker，按失败处理并保留输出；不要清理现场后重跑掩盖问题。

### 3. 双路与四路对照

在相同环境、相同 `-IntervalSeconds` 与相同任务配置下重复上述步骤，分别使用：

```powershell
# 双路
powershell -NoProfile -ExecutionPolicy Bypass -File winui3\tools\Measure-MasSession.ps1 `
    -Scenario load -RouteCount 2 -TaskTimeoutSeconds 900 -ResidualSeconds 60 `
    -HostRole standalone -HostLabel local-host -RunGroup mas-load2 `
    -OutputDirectory winui3\tests\build\mas-measure\load2

# 四路
powershell -NoProfile -ExecutionPolicy Bypass -File winui3\tools\Measure-MasSession.ps1 `
    -Scenario load -RouteCount 4 -TaskTimeoutSeconds 900 -ResidualSeconds 60 `
    -HostRole standalone -HostLabel local-host -RunGroup mas-load4 `
    -OutputDirectory winui3\tests\build\mas-measure\load4
```

对照时确认每次 `active_route_group_count` 分别为 1、2、4（不是空闲 Agent 的总数），且 `route_count_matches` 为 `true`；记录每路的路由组、Worker 进程数（提升场景通常为初始 Worker + 受限子 Worker 两个 PID）、`peak_sum_private_working_set_bytes`、`peak_sum_commit_bytes` 与 `worker_earliest_creation_offset_seconds`。`route_group_count` 可大于任务路数，用于记录同时存在的空闲 Agent。

### 4. 取消验收

1. 启动测量脚本：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File winui3\tools\Measure-MasSession.ps1 `
    -Scenario cancel -RouteCount 1 -TaskTimeoutSeconds 900 -ResidualSeconds 60 `
    -HostRole standalone -HostLabel local-host -RunGroup mas-cancel1 `
    -OutputDirectory winui3\tests\build\mas-measure\cancel1
```

2. 派发任务，等待日志/界面显示任务已启动且脚本进入执行（此时脚本应观察到 `Worker`）。
3. 通过 Yomori 界面的正常取消入口取消该任务（不要在任务管理器手动结束进程）。
4. 预期行为：
   - 任务进入取消/停止收尾，Worker 在退出时限内全部退出；
   - `task_end_detected=true`，`residual_window_complete=true`，`residual_no_worker=true`，`residual_no_new_worker=true`；
   - `residual.sampled_seconds >= 60` 且 `residual.residual_samples` 与 `samples.csv` 中 `phase=residual` 的行一致；60 秒残留窗口内不出现自动重启的新 Worker（`new_worker_identities` 为空）；
   - 核对任务终态为已取消，通知不重复，无账号锁或队列重复结算；结果展示与 `terminal` 语义需结合应用日志确认。
5. 若取消后 60 秒内仍有 Worker 或出现新 Worker，记录失败及 `issues`，保留 CSV/JSON/证据文件与相关日志；核对 `residual.task_end_observed_utc` 与取消操作时间的先后关系。

### 5. 异常验收

1. 启动测量脚本：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File winui3\tools\Measure-MasSession.ps1 `
    -Scenario exception -RouteCount 1 -TaskTimeoutSeconds 900 -ResidualSeconds 60 `
    -HostRole standalone -HostLabel local-host -RunGroup mas-exception1 `
    -OutputDirectory winui3\tests\build\mas-measure\exception1
```

2. 在可控条件下触发一次任务异常收尾（例如使用允许失败/快速异常的测试任务配置，或让测试脚本以受控方式报错；不得通过杀进程、断网或破坏系统组件制造异常）。
3. 预期行为：
   - 任务以异常终态结束，`Worker` 退出，脚本进入 60 秒残留窗口；
   - `worker_observed=true`、`task_end_detected=true`、`residual_no_worker=true`、`residual_no_new_worker=true`；
   - 无残留 Worker、无自动重启的新 Worker；应用界面/通知显示一次异常结果，队列只结算一次；
   - 若 Worker 在 `-TaskTimeoutSeconds` 内未退出，摘要应失败并记录 `task-timeout-worker-alive`（或 `worker-not-observed-timeout`），这属于未通过项，不应忽略。

### 6. 单至四路对照

对已完成的摘要执行：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File winui3\tools\Measure-MasSession.ps1 `
    -ComparePaths winui3\tests\build\mas-measure\load1\summary.json,winui3\tests\build\mas-measure\load2\summary.json,winui3\tests\build\mas-measure\load4\summary.json `
    -OutputDirectory winui3\tests\build\mas-measure\compare
```

`-ComparePaths` 支持传入多个摘要路径字符串，或以逗号/分号分隔的列表。输出表格列含义：

- `run_id`、`host`、`scenario`、`rt`、`aRt`、`status`：运行标识、主机角色/标签、场景、期望路数、活动任务路数、通过状态；
- `ctrlBk` / `ctrlPk` / `tgtBk`：主控端完整后端进程身份数、同采样时刻并发峰值、目标端完整后端身份数；
- `agents` / `workers` / `wPrivMB` / `wCmtMB` / `wStartS`：Agent 进程数、Worker 进程数、Worker 峰值专用工作集合计（MB）、Worker 峰值提交合计（MB）、Worker 最早创建偏移（秒）；
- `residOk`：结束后残留窗口是否完整且无 Worker；精确残留秒数、采样次数和间隔见 `summary.json`。

表格结果应整理为验收记录；当前尚无真实设备数据。

### 7. 跨机验收（主控机 + 一台或多台目标机）

跨机时每台机器独立运行只读采集器，必须使用相同的 `-RunGroup`、相同的 `-Scenario`、`-IntervalSeconds` 和 `-ResidualSeconds`，并给每台机器不同的 `-HostLabel`。主控机 `-RouteCount` 填写全部目标机的总路数，`-DurationSeconds` 覆盖任务及残留采样的完整时段（建议不小于最长任务耗时 + 残留 + 30 秒余量）；各目标机 `-RouteCount` 填写分配给该目标机的本地路数。

1. 先在主控机启动采集（示例为 2 路总计，采样窗口 960 秒）：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File winui3\tools\Measure-MasSession.ps1 `
    -Scenario load -HostRole controller -RouteCount 2 `
    -HostLabel controller-pc -RunGroup cross-load2 -DurationSeconds 960 -IntervalSeconds 1 `
    -OutputDirectory winui3\tests\build\mas-measure\cross-load2\controller
```

2. 在目标机 A 启动采集（示例分配 1 路），再在目标机 B 启动采集（示例分配 1 路）；二者需在派发前同时运行：

```powershell
# 目标机 A
powershell -NoProfile -ExecutionPolicy Bypass -File winui3\tools\Measure-MasSession.ps1 `
    -Scenario load -HostRole target -RouteCount 1 -TaskTimeoutSeconds 900 -ResidualSeconds 60 `
    -HostLabel target-a -RunGroup cross-load2 `
    -OutputDirectory winui3\tests\build\mas-measure\cross-load2\target-a

# 目标机 B
powershell -NoProfile -ExecutionPolicy Bypass -File winui3\tools\Measure-MasSession.ps1 `
    -Scenario load -HostRole target -RouteCount 1 -TaskTimeoutSeconds 900 -ResidualSeconds 60 `
    -HostLabel target-b -RunGroup cross-load2 `
    -OutputDirectory winui3\tests\build\mas-measure\cross-load2\target-b
```

3. 在主控机派发任务；目标机各自等待本地 Worker 退出并完成 60 秒残留采样。取消与异常场景按相同方式使用 `-Scenario cancel` 或 `-Scenario exception`。
4. 将各机 `summary.json`（连同同目录 `samples.csv`、`evidence.json`）汇总到审计机后执行：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File winui3\tools\Measure-MasSession.ps1 `
    -AuditPaths run-controller\summary.json,run-target-a\summary.json,run-target-b\summary.json `
    -RunGroup cross-load2 -OutputDirectory winui3\tests\build\mas-measure\cross-machine
```

审计必须满足：恰好 1 台 `controller` 和至少 1 台 `target`；所有主机 `run_group` 一致且主机标签唯一；各摘要测量时间窗存在共同重叠；主控摘要无本地活动 Worker 路由且主控后端峰值不超过 1；目标摘要均 `status=pass`、无完整后端、完整覆盖 60 秒残留且无残留/新增 Worker；各目标 `active_route_group_count` 之和等于主控摘要的 `route_count`；每份摘要的 `evidence.json` 存在且 `summary.json`、`samples.csv` 的大小与 SHA-256 校验通过。任一条件失败时 `cross-machine-audit` 为 `fail`，不得手工忽略。

跨机文件映射还需人工核对并在验收记录中逐项填写：各目标机 `import_roots`、工作目录、资源与脚本路径是否已按该机安装位置映射；目标端 MAS 运行时/插件版本是否与主控记录一致；目标账户对下载目录与脚本目录是否有读写权限；下载产物在目标端是否实际可读；各目标机的 RDP/会话与 Worker 的 SID 关系是否正确。进程采集器不能代替这些文件与权限证据。

## 通过条件

任务场景（`load` / `cancel` / `exception`）摘要 `status=pass` 需同时满足摘要 `checks` 中的关键项：

- `worker_observed=true`；
- `task_end_detected=true`；
- `residual_window_complete=true` 且 `residual_sampled_seconds >= residual_required_seconds`（默认 60 秒）；
- `residual_no_worker=true`、`residual_no_new_worker=true`、`residual_no_unclassified=true`；
- `controller_backend_single=true`（`controller_backend_peak_concurrent <= 1`，主控后端同采样时刻最多一份）；
- `target_full_backend_process_count == 0`（目标端无完整后端）；
- `route_count_matches=true`（`active_route_group_count` 等于预期 1 至 4，空闲 Agent 不计入）；
- `worker_session_matches_agent=true`、`worker_sid_matches_agent=true`（关联 Agent 的会话与 SID 一致，SID 不可读仅记警告）；
- `snapshot_failure_count == 0` 且 `residual_snapshot_failure_count == 0`。

基线场景：

- `disabled`：`worker_absent=true`、`backend_absent=true`、`controller_backend_single=true`、`target_full_backend_process_count == 0`；
- `idle`：`worker_absent=true`、`controller_backend_single=true`、`target_full_backend_process_count == 0`。

跨机场景除上述各机条件外，还必须通过 `-AuditPaths` 生成 `status=pass` 的跨机审计，并完成文件映射、版本与权限人工核对。任何 `warnings`（例如采样间隔超阈值、快照耗时超过采样间隔、后端重启/替换、Worker SID 不可读、残留窗口仍见脚本或游戏进程）都需要在验收记录中说明。

## 脚本无法单独验证、需人工核对的项目

- `hello/ready` 握手与 Worker 实际执行链路的日志证据，以及 `ready` 延迟；脚本只采样进程创建时间与首次观察滞后，不能证明协议握手成功；
- 任务终态、结果展示、取消后 UI 状态与异常提示是否与实际执行一致；
- 通知是否只触发一次、是否与被控会话静默兼容规则一致；
- 队列是否只结算一次、账号是否出现锁定或登录异常；
- 外部脚本与游戏的实际行为、日志错误内容与截图判定；脚本只按进程名/路径/后代关系分类，不读取日志正文；
- `C:\Program Files\Yomori.Components\MAS` 下的 MAS 运行时与插件安装标记、HTTP/组件校验日志以及云端构建结果（本项目不在本地编译，编译验证由 GitHub Actions 完成）。
- 跨机时的 `import_roots`、工作目录、资源/脚本路径映射、目标端组件版本、目标账户权限和下载文件在目标端可读性。

## 自检与验证记录（2026-12-20）

目前已执行的验证仅限本地 PowerShell 解析与合成数据自检，未操作设备、未编译、未提交推送、未运行 CI：

- 文件编码：`winui3/tools/Measure-MasSession.ps1` 为 UTF-8 BOM + CRLF，兼容 Windows PowerShell 5.1；
- Windows PowerShell 5.1 与 PowerShell 7 的 `Parser::ParseFile` 均无语法错误；
- 两个版本的 `-SelfTest` 均通过（PASS），合成数据覆盖：
  - 角色分类（含旧式 `Yomori.exe` 代理路径、Agent、初始/受限 Worker、脚本、Worker 后代脚本、游戏、后端、路径不可读 Python、无关进程）；
  - Agent/Worker 根进程与路由分组、匿名 SID 分组与 Worker/Agent 归属；
  - 存在 3 个空闲 Agent 时，1 路负载仍按 `active_route_group_count=1` 通过，空闲 Agent 不计入任务路数；
  - 单路负载、取消、异常残留新 Worker 失败、超时仍存活 Worker 失败、未出现 Worker 失败、会话不一致失败；
  - `disabled` / `idle` 基线；
  - 单路、双路、四路 Worker 峰值聚合与对照表；
  - 摘要与 CSV 不含可执行文件路径、原始 SID、账号或凭据字段，JSON 往返比较正常；
  - 60 秒残留采样判定、采样间隔与残留时间线字段；
  - `evidence.json` 文件大小/哈希校验通过，篡改 `samples.csv` 后跨机审计失败；
  - 主控机 + 两台目标机的跨机合并审计通过，路由合计、时间窗重叠、后端与残留条件均被检查。

**仍待执行：** 真实设备上的 `disabled`、`idle`、`load`(1/2/4)、`cancel`、`exception` 测量与验收，跨机主控 + 目标机实测与人工文件/权限核对，以及对应的云端构建与运行验证。当前没有真实设备测量数据或通过结论；上述 PASS 仅为脚本内部合成数据自检，不能替代真实验收。

## 真实插件声明与运行契约验证（2026-12-19）

本节记录基于 `b244c27c` 的八插件兼容性验证。工作范围仅为测试与文档：新增 [`compatibility_check.py`](../winui3/mas-host/tests/compatibility_check.py)，强化 [`relocated.py`](../winui3/mas-host/tests/relocated.py)、[`worker_protocol_check.py`](../winui3/mas-host/tests/worker_protocol_check.py) 与 [`MasProfileChecks`](../winui3/tests/MasProfileChecks/Program.cs)。未修改宿主、打包、代理或工作流文件，未本地编译，未启动游戏、OBS 或设备，未提交推送，也未运行 GitHub Actions。

### 上游基线与固定检出

- 固定 SDK：AUTO-MAS `d6f9081c65c328d40a15d566289eab0806d1d490`，`plugins/auto_mas_core/pyproject.toml` 版本 `5.10.0b2.dev6`；对比旧基准 `0fa1cbabc0df397ab80b0ad5622f52da9601f18c`。
- 八个固定插件检出与 CI 一致：`bettergi` `53683fc707f85769c0d412fc15ab8b6b854683b3`，`maa` `5ef50a4576407df22592cad7983c12b9c324d41f`，`okww` `735e6331b3e1db2a0c9a2aea740aaacfd11820ba`，`whimbox` `515aecf3b5b8ecb228958769bf8af5ab399d5670`，`zzzod` `b3da3ef0420c74ebb99ec82b272421670ebf86e4`，`oknte` `15cb5bdba34d91183e2145a08ea8fce9776a1d07`，`src` `3ebe763343064598c8ed11653b34f855ca7568b1`，`baah` `2a369074f4d620e1a788673adc6f4205a700b766`。
- dev 与旧基准在仓库层面有 58 个文件差异，主要涉及 `app/core`、插件管理与 solver input、前端插件升级/启动流程及 `app/execution_session`。`app/execution_session` 的实际差异集中在四文件：`worker_entry.py` 把 `mount_client()` 移入带 `ExitStack` 的作用域；`games.py`、`rpc_bridge.py`、`services.py` 增加按授权绑定/撤销的游戏租约（`_bind_game`、`_has_game_lease`、`game_type_key`），并处理 `mount_client` 快照失败释放与同实例原位更新。RPC 方法名、帧结构、任务/账号配置模型与插件声明未变化。本次场景的 `acquire_user_game` 返回 `game=None`，因此上述 dev 游戏租约修复本身不在本次运行覆盖内。

### 逐插件能力与已验证契约

权限备注来自真实 `package_runtime.inspect_plugin`：`Whimbox`、`ZzzOd` 声明了可调用的 `execution_session_check`，但 `requires_elevation=True`，因此 `supports_execution=False`，仅带 `ELEVATION_NOTE`；`MAA`、`SRC`、`BAAH` 未声明执行会话支持，仅带 `INSTALL_ONLY_NOTE`；`BetterGI`、`Okww`、`OkNte` 无上述安装限制备注。

| 插件包 / 模块 / script_type | 声明与能力 | 本次真实验证内容 | 主要缺口与限制 |
| --- | --- | --- | --- |
| `auto-mas-bettergi-adapter` / `bettergi_adapter` / `BetterGI` | `wants=('obs.save_replay',)`；支持三模式；活动 `genshin`；无 `plan_type`；`execution_session_check` 可调用且返回 `None`；`requires_elevation=False`、`supports_execution=True`；`used_slots=False`；`script_root=Info.RootPath`；提权字段 `Run.UseAdmin` | 真实 `PLUGIN`/decl/config 默认值；真实 `host_schema` 与写回字段（`Data.LastProxyDate/ProxyTimes/LastProxyStatus`）；成功后 `ProxyTimes+1`、`成功`、历史 success、通知报告；跳过账号（当日次数上限）不执行 `run_account`，发 `task.notice` error 且生成报告；取消时终止码 `cancelled`、用户/脚本 `已取消`、历史 cancelled、写回失败；异常时用户/脚本 `异常`、历史 error、`task.notice` error、本地异常通知、写回失败；账号锁与游戏租约获取/释放配对；通知来源 canary 未进入写回、历史、通知或报告 | 未启动 BetterGI/OBS/游戏；未覆盖安装修复、脚本更新、回放、真实日志与 UI |
| `auto-mas-okww-adapter` / `okww_adapter` / `Okww` | `wants=('obs.save_replay',)`；支持三模式；活动 `wutheringwaves`；`plan_type` 存在；`execution_session_check` 可调用且返回 `None`；`requires_elevation=False`、`supports_execution=True`；`used_slots=False`；`script_root=Info.RootPath`（dev SDK 当前严格输出该字段） | 真实声明/config/计划模型默认值；成功写回 `LastTaskName=DailyTask`、`LastTaskIndex=1`、`ProxyTimes=1`、`LastProxyStatus=成功`、历史 success、报告标题含「自动代理任务报告」；跳过只发 warning 通知、无写回/历史并生成报告；取消终止码 `cancelled`、脚本 `已取消` 但账号为 `异常`（插件 `mark_user_cancelled=False`）、历史 cancelled、写回失败；异常历史 error/本地通知/写回失败；账号锁平衡；本场景不获取游戏租约 | 未覆盖 Okww 批量租约 `try_group`/`OKWW_SINGLE`、维护跳过流程、`Game.Enabled=true`/远程设备、真实 OK-WW/OBS/游戏；成功路径未观察到 `Data.LastProxyDate` 写回 |
| `auto-mas-maa-adapter` / `maa_adapter` / `MAA` | `wants=('obs.save_replay',)`；支持三模式；活动 `arknights`；`supports_mod_avd=True`；`plan_type` 存在；`provides_services` 三项阶段服务；`execution_session_check=None`；`requires_elevation=False`、`supports_execution=False`（`INSTALL_ONLY_NOTE`）；`used_slots=False`；`script_root=info.path` | 真实声明、配置模型默认值（`MaaPluginConfig.stage_cache` 默认内容/etag/时间、脚本/用户模型字段）、`mount_task_policy` 通知来源剥离、旧用户配置迁移（活动/基建计划备份与版本标记）、旧计划 `Days`/大写字段归一化且不修改输入；真实子进程确认类型不匹配时先发出 `host_schema`（`script_type=MAA`），在 `try_user`/锁/启用前以「插件类型与托管不符」`error` 终止 | 不调用 `on_enable`，不触发阶段网络抓取、OCR、模拟器或游戏；未验证 `provides_services` 实际服务调用、MAA 真实执行与计划投影字段（schema `projection.plan` 当前为空对象） |
| `auto-mas-whimbox-adapter` / `whimbox_adapter` / `Whimbox` | 支持 `AutoProxy`、`ScriptConfig`；`execution_session_check` 可调用且返回 `None`（`check_declaration` 未要求 `plan_type`）；`requires_elevation=True`、`supports_execution=False`（`ELEVATION_NOTE`）；`used_slots=False`；`script_root=Info.RootPath`；提权字段 `Run.UseAdmin`；身份字段 `info.name` | 真实声明、`inspect_plugin` 分类与权限备注、schema（`elevation_fields`、写回 `Data.LastProxyDate/LastProxyStatus/ProxyTimes` 类型）、配置默认值（`Run.UseAdmin=True`、`ProxyTimesLimit=0`、`Update.TakeoverEnabled=False`、`Info.RootPath=None`）、用户默认值（`Task.Options='{ }'`、`OneDragon.IfRunAllAccounts=False`、UTC+4 日期）及调用检查；独立进程类型不匹配失败场景确认在任何锁/历史/通知前拒绝 | 因管理员权限限制按安装检查型插件处理，未覆盖真实执行、成功/跳过/取消/异常业务路径；管理员限制的真实拦截行为由宿主/打包层验证 |
| `auto-mas-zzzod-adapter` / `zzzod_adapter` / `ZzzOd` | 支持三模式；`execution_session_check` 与 `execution_session_used_slots` 可调用；`new_user_defaults` 返回 `{'info': {'mode': 'native', 'if_quick_config': False}}`；`requires_elevation=True`、`supports_execution=False`（`ELEVATION_NOTE`）；`used_slots=True`；`script_root=Info.RootPath`；无 schema 提权字段 | 真实声明与 `used_slots` 能力（schema `capabilities={'used_slots': True}`）、schema 根路径与写回字段（含 `Data.LauncherLastGood`、`info.slot_idx int`、`Game.AccountSwitch`）、配置默认值（`Game.Enabled=False`、`Game.AccountSwitch='单实例切换'`、`ProxyTimesLimit=0`）、用户默认值（`Game.GamePath=None`、`OneDragon.AfterDone='关闭游戏'`、UTC+4 日期）；独立进程类型不匹配失败场景 | 因管理员权限限制未覆盖真实执行与成功/跳过/取消/异常业务路径；未验证多槽位 `used_slots` 实际调度 |
| `auto-mas-oknte-adapter` / `auto_mas_oknte_adapter` / `OkNte` | 支持三模式；`execution_session_check` 可调用，`(script, None)` 返回 `None`、`(None, None)` 返回 `'unsupported_config'`；`plan_type` 存在；`requires_elevation=False`、`supports_execution=True`；`used_slots=False`；`script_root=Info.RootPath` | 真实声明、schema 根路径与写回类型（`LastProxyDate/LastProxyStatus/ProxyTimes/LastTaskIndex`、`Game.LaunchMode`、`Run.RunTimeLimit`、`Script.ConfigPathMode`）、脚本默认值（`LaunchMode='Autoplay'`、`RunTimeLimit=120`、`ConfigPathMode='Folder'`、`Info.RootPath=None`）、用户默认值（`Task.TaskIndex=2`、UTC+4 日期）、计划默认值（`Info.Name='新 OkNte 计划表'`、`Info.Mode='Weekly'`、`ALL.Key.Configs` 非空）；独立进程类型不匹配失败场景 | 虽声明支持执行，本轮未覆盖成功/跳过/取消/异常真实业务路径，也未启动游戏 |
| `auto-mas-src-adapter` / `src_adapter` / `SRC` | 支持三模式；`execution_session_check=None`；`requires_elevation=False`、`supports_execution=False`（`INSTALL_ONLY_NOTE`）；`used_slots=False`；`script_root=info.path` | 真实声明与 `inspect_plugin` 权限备注、schema 根路径与写回类型（`data.last_proxy_date/proxy_times`、`run.task_transition_method`、`updates.takeover_enabled`）、配置/用户默认值（`ExitGame`、`TakeoverEnabled=False`、`info.path=None`、`stage.channel='Relic'`、`fuel_reserve=5`、UTC+4 日期）；独立进程类型不匹配失败场景 | 未声明执行会话支持，未覆盖真实执行与业务路径 |
| `auto-mas-baah-adapter` / `baah_adapter` / `BAAH` | 仅支持 `AutoProxy`；`execution_session_check=None`；`requires_elevation=False`、`supports_execution=False`（`INSTALL_ONLY_NOTE`）；`used_slots=False`；`script_root=Script.BAAHPath` | 真实声明与 `inspect_plugin` 权限备注、schema 根路径与写回类型（`Data.LastProxyDate/ProxyTimes`、`Script.IfManageConfig/PushLogEnabled`、`Run.RunTimesLimit`、`Update.TakeoverEnabled`）、配置默认值（`Script.BAAHPath=None`、`IfManageConfig=True`、`PushLogEnabled=True`）；独立进程类型不匹配失败场景 | 未声明执行会话支持，未覆盖真实执行与业务路径 |

### 隔离运行与测试门禁覆盖

- [`relocated.py`](../winui3/mas-host/tests/relocated.py)：清单校验严格限定为八个固定包；逐一核对 `module`、`script_type`、实际 manifest `entry`（`src/<module>/__init__.py`）、`supported_modes`、依赖 `auto-mas-core==<sdk>`、`declared_supports_execution` / `requires_elevation` / `supports_execution` 及后两者与声明的关系，并区分 `ELEVATION_NOTE` 与 `INSTALL_ONLY_NOTE` 不混用。每个包在独立的私有解释器（`python.exe -I -B -X utf8`，仅使用解压的 `mas-runtime`）中验证 `pyproject.toml` 名称与依赖、导入实际 manifest 入口、`PLUGIN` 实际路径等于入口、`script_type_key`、`execution_session_check` 可调用或为 `None`、提权/未声明插件保持仅安装，并验证 Worker 对错误 `script_type` 在加载前拒绝。原有清单、隔离导入、BetterGI 准备校验、协议/组件失败边界与 9 个真实插件场景（BetterGI/Okww 的成功/跳过/取消/异常及 MAA 类型不匹配）全部保留；Okww 的 schema 根已按 dev SDK 更新为严格 `Info.RootPath`。
- [`compatibility_check.py`](../winui3/mas-host/tests/compatibility_check.py)：新增八插件固定契约表、候选依赖路径与真实声明检查；核对 SDK 版本、`package_runtime.TRUSTED_PLUGINS` 的八包集合、每个模块 `__file__` 对应 `<checkout>/src/<module>/__init__.py`、`pyproject.toml` 名称与依赖、`inspect_plugin` 返回的模块/入口/类型/模式/权限备注；对八插件分别验证真实 `host_schema`（根路径、提权字段、写回白名单类型、`capabilities.used_slots`）、真实配置/用户/计划模型默认值与行为（含通知来源剥离与旧配置迁移/计划归一化）。类型不匹配场景扩展为八插件各一例，合计 14 个隔离进程场景，均在发出 `host_schema` 后、任何账号锁/历史/通知/写回前以「插件类型与托管不符」终止；`HostWire` 严格校验帧顺序、终态唯一、锁配对、游戏租约配对及写回 schema。
- CI 环境与工作目录：`.github/workflows/ci.yml` 的 `mas-compatibility` 检出 8 个固定上游目录到 `upstream/<folder>`，使用 Python 3.12 安装 `upstream/mas` 锁定依赖，从仓库根运行 `python winui3/mas-host/tests/compatibility_check.py`（不设置 `PYTHONPATH`）和 `worker_protocol_check.py`。`compatibility_check.py` 自身用 `Path(__file__).resolve().parents[3]` 定位仓库根，通过 `_ci_candidate_paths()` 将 `upstream/mas`、SDK `src`、八个插件 `src`、`winui3/mas-host` 与测试目录加入 `sys.path`，与当前工作目录无关，匹配 CI 检出布局。
- [`worker_protocol_check.py`](../winui3/mas-host/tests/worker_protocol_check.py)：不再依赖已移除的旧方法名 `AllowedUserValue`，保留并强化宿主连线检查：脚本侧 `ReservedScriptField` 先于 `ValidateValue("script", ...)`，用户侧走 `ValidateValue("user", ...)` 白名单及 `FilterState`；`SaveScriptPatch`/`SaveUserPatch` 先 `ValidatePatch` 再过滤；`HandleSchema` 过滤脚本和全部用户状态；`LoadUserState` 有 schema 时走 `FilterState`、无 schema 时走 `FilterFallback`，且 `FilterFallback` 保留 `SensitiveName` 过滤。Worker 侧继续覆盖帧尺寸/截断/非法输出/写入失败/非法终态、组件与选项校验、路径与提权约束、日志脱敏；`MasProfileChecks` C# 项目直接链接 `MasHostSchema.cs` 覆盖真实写回白名单、类型/nullable 校验、投影与状态过滤（需云端构建执行）。

### 发现与需后续处理

1. **Okww 脚本根路径已随 dev SDK 收敛**：当前 dev SDK 从 Okww 真实 schema 输出 `Info.RootPath`（其余插件为 BetterGI/Whimbox/ZzzOd/OkNte `Info.RootPath`、MAA/SRC `info.path`、BAAH `Script.BAAHPath`）。测试已从先前兼容 `Game.Path` 的写法改为严格断言 `Info.RootPath`，与插件 expander/AutoProxy 实际读取一致。
2. **异常清理由插件自身收尾，Worker 终态可为 `ok`**：BetterGI/Okww 的 `run_account` 抛出异常会被任务基类吸收，Worker 仍以 `terminal ok`（结算成功）结束，但会通过状态帧把用户/脚本置为 `异常`，并记录 error 历史、`task.notice` error 与本机异常通知。宿主展示与通知不能只看 Worker 终态码。测试已按此实际契约断言。
3. **跳过账号的通知级别随插件不同**：BetterGI 跳过发 `task.notice` error，Okww 发 warning；两者均生成代理结果报告且不写账号数据、不记历史。BetterGI 在执行前仍获取并释放了游戏租约。
4. **Okww 取消后的账号状态**：插件 `mark_user_cancelled=False`，取消时脚本为 `已取消`，用户状态为 `异常`；BetterGI 两者均为 `已取消`。历史均为 `cancelled` 且消息为「任务被用户手动中止」。
5. **用户回写保留字段已收紧**：宿主 `IsReservedUserField` 走 `MasHostSchema.AllowsWrite("user", ...)`，而 `MasHostSchema` 现在同时拒绝敏感字段名（`password`/`passwd`/`secret`/`token`/`cookie`/`credential`/`webhook`/`authorization` 以及精确的 `id`）、插件声明的 `identity_fields`（如 `info.id`、`info.name`），以及宿主从受信插件清单传入的账号输入字段（账号名、账号 ID、密码、启用开关、计划选择与计划 JSON 字段）。这些限制统一作用于 `AllowsWrite`、`ValidateValue`、`FilterState`，因此即使插件把 `info.id` 等字段声明进回写白名单，也不会写入未加密状态文件、不会被加载进快照覆盖主控账户；`Data`/`data` 的 `LastProxyDate`、`ProxyTimes`、`LastProxyStatus`、`LastTaskIndex` 等统计写回保持放行。`FilterFallback` 仍保留 `SensitiveName` 过滤，作为尚无 schema 时的兜底。
6. **未覆盖项**：五个新增插件的成功/跳过/取消/异常完整业务路径（Whimbox/ZzzOd 因提权限制不可执行，OkNte/SRC/BAAH 未声明或未覆盖执行）；MAA 真实执行/阶段服务/OCR/模拟器；Okww 批量账号、维护跳过与真实游戏设备；ZzzOd 多槽位调度；OBS 回放、截图、UI 与通知渠道实际投递；`statistics` 有目标时的上报（场景保持 `global_statistics=False`、`statistics=False`，无目标不触发 RPC）；历史保存失败的 `HistoryStorageIssue.stage="write"` 路径（宿主枚举尚无 `"write"`，本次避免触发 `save_error`）；`stop_unconfirmed`/`fluxdown_cancel_unconfirmed` 终态；云端打包后的隔离运行（需 Actions 产出 `mas-assets/` 后由 `relocated.py` 验证）。

### 本地无需编译的验证结果

- `py -3.12 -m py_compile winui3/mas-host/tests/compatibility_check.py winui3/mas-host/tests/relocated.py winui3/mas-host/tests/worker_protocol_check.py`：通过（仅语法解析，未本地运行 `relocated.py`）。
- 在临时 Python 3.12 环境安装固定上游依赖，设置 `http_proxy`/`https_proxy` 为 `http://127.0.0.1:7897`，按 CI 相同布局准备 dev SDK、八个固定插件源码和宿主路径后运行 `compatibility_check.py`：通过，输出确认完成 BetterGI、Okww、MAA、Whimbox、ZzzOd、OkNte、SRC、BAAH 八插件声明检查，并跑通 14 个隔离场景（`bgi_success`、`bgi_skip`、`bgi_cancel`、`bgi_exception`、`okww_success`、`okww_skip`、`okww_cancel`、`okww_exception`、`maa_mismatch`、`whimbox_mismatch`、`zzzod_mismatch`、`oknte_mismatch`、`src_mismatch`、`baah_mismatch`），canary 未出现在 14 个场景输出中。
- 默认 Python 3.8.6 与 Python 3.12 运行 `worker_protocol_check.py`：均通过。
- `relocated.py`：本地缺少打包产出的 `mas-assets/`，仅完成语法检查；八插件清单、逐包独立解释器加载、真实入口导入与失败边界需在云端 CI 运行 `package_runtime.py` 后执行验证。
- `MasProfileChecks`：C# 项目本地未编译，需云端构建运行验证；已补充宿主 schema 对账号 ID、账号名、凭据及主控账号字段的写回拒绝与状态过滤断言，并保留 `Data.ProxyTimes`/`LastProxyDate` 统计写回断言。
