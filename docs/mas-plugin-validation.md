# MAS 插件宿主会话验收与测量流程

本文对应已批准的 [MAS 插件宿主计划书](mas-plugin-host-plan.md) 中的测量与验收要求，配套工具为 [`winui3/tools/Measure-MasSession.ps1`](../winui3/tools/Measure-MasSession.ps1)。

## 当前状态

- **真实设备尚未实测。** 仓库目前只完成了脚本的 PowerShell 语法解析与内部合成数据自检；真实环境下的单路至四路任务、取消、异常收尾、60 秒残留、内存数字、启动耗时、结果展示与通知均未在本流程下实测。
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

脚本把「负载 / 取消 / 异常」视为任务场景：必须先观察到至少一个 `Worker` 进程；当某次采样中 `Worker` 数量回到 0 时判定任务进程结束，随后继续按 `-ResidualSeconds`（默认 60 秒）采样残留窗口。若超过 `-TaskTimeoutSeconds` 仍未结束，则进入残留窗口并记录问题。

## 只读与隐私边界

脚本只读取以下信息：

- `Win32_Process` 的 `ProcessId`、`ParentProcessId`、`Name`、`SessionId`、`CreationDate`；
- `Win32_Process.GetOwnerSid` 返回的用户 SID；
- `Win32_PerfRawData_PerfProc_Process` 的 `WorkingSetPrivate`、`WorkingSet`、`PrivateBytes`、`WorkingSetPeak`、`PageFileBytesPeak`、`ThreadCount`、`HandleCount`，计数器不可用时回退到 `Get-Process` 的部分计数；
- 本机 UTC 时间与采样相对时间。

明确的禁止项：

- 不读取、不保存进程命令行、环境变量、访问令牌、MAS 配置内容、账号信息、日志正文或任何凭据；
- `ExecutablePath` 只在内存中用于角色分类，不写入 CSV/JSON 的 `processes`、`route_groups` 或 `session_groups`，输出也不包含该字段；
- 不读取任务日志来判断结果，不修改、注入或结束任何进程；
- 输出仅包含 PID、父 PID、镜像名、会话 ID、SID、创建时间、角色、路由归属及内存/句柄/线程计数。摘要中的 `privacy` 段会记录上述采集边界，便于核对。

## 角色分类与会话关联

脚本按以下顺序给 PID 定角色（`role` / `role_reason`）：

1. 镜像名为 `Yomori.Agent` / `yomori-agent`（忽略 `.exe` 等可执行后缀）的进程：`Agent`（`agent-image`）。
2. 镜像名为 `Yomori` 的进程：路径包含 `\Yomori\agent\` 或 `\Yomori\agent_b\` 时为旧式 `Agent`（`legacy-agent-path`）；否则为 `Controller`（`controller-image`，路径不可读时按 `-ControllerSessionId` 或主控会话判断）。
3. 路径包含 `\Yomori.Components\MAS\mas-runtime\` 的 `python.exe`：`Worker`（`mas-runtime-path`）。提升权限启动时，初始 Worker 与通过受限令牌创建的子 Worker 会同时出现，两者都归为 `Worker`，并按最上层 Worker 归入同一个 `worker_root_pid`。
4. 路径包含 `auto-mas\` 的 `python.exe`：`Backend`（`mas-backend-path`），用于检查主控端与目标端是否存在完整后端。
5. 命中 `-GameProcessNames` 的进程：`Game`；命中 `-ScriptProcessNames` 的进程：`Script`。
6. 其他普通 `python.exe`：路径可读时为 `Other`，路径不可读时标为 `Unclassified`，不会凭猜测归为 Worker 或脚本。
7. 默认 `-ClassifyWorkerDescendantsAsScript $true` 时，Worker 后代中的 `Other` 进程按 `worker-descendant` 归为 `Script`，用于观察脚本及其子进程。

关联字段：

- `agent_pid`：目标侧最近祖先 `Agent` 的 PID；
- `worker_root_pid`：同一任务链最上层 `Worker` 的 PID（初始 Worker 本身为其自身）；
- `route_key`：优先为 `agent:<PID>`，没有 Agent 祖先时回退为 `session:<会话ID>`；
- 每路路由输出 `route_groups`（Agent/Worker/Script/Game/Unclassified 计数、Worker 根 PID 列表、会话 ID、SID、峰值汇总），摘要另含 `session_groups` 按 `会话 ID + SID` 分组。

Worker 新出现时会核对：

- Worker 的 `SessionId` 是否与所属 Agent 相同；
- Worker 的 `owner_sid` 是否与所属 Agent 相同（SID 不可读时记录警告与计数，不误判为不一致）。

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

## 输出文件

每次测量在 `-OutputDirectory`（未指定时默认 `winui3/tests/build/mas-measure/<时间>-<run_id>`）生成：

- `samples.csv`：逐采样点、逐 PID 的固定列明细（`schema` 版本对应摘要中的 `yomori.mas.measure.v1`）；
- `summary.json`：`yomori.mas.measure.v1`，包含参数、隐私声明、指标定义、角色汇总、路由组、会话组、进程摘要、残留结果、启动耗时、检查项与问题列表；
- 使用 `-ComparePaths` 时额外写出 `comparison.md` 与 `comparison.json`（`yomori.mas.compare.v1`）。

脚本不修改仓库中其他文件，也不要求本地编译。

## 真实设备执行步骤（待执行，未实测）

> 以下步骤需要在已按计划部署 MAS 宿主组件、插件包与测试脚本的测试机上进行。真实执行、取消和异常收尾均需授权；不要采集或导出任何账号凭据。

### 1. 准备与基线检查

1. 确认测试机当前安装的 Yomori 版本、代理通道（`agent` / `agent_b`）、已安装的 MAS 运行时与插件包标记，并确认没有遗留的 Worker 或旧测量任务。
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
    -OutputDirectory winui3\tests\build\mas-measure\load2

# 四路
powershell -NoProfile -ExecutionPolicy Bypass -File winui3\tools\Measure-MasSession.ps1 `
    -Scenario load -RouteCount 4 -TaskTimeoutSeconds 900 -ResidualSeconds 60 `
    -OutputDirectory winui3\tests\build\mas-measure\load4
```

对照时确认每次 `route_group_count` 分别为 1、2、4，且 `route_count_matches` 为 `true`；记录每路的路由组、Worker 进程数（提升场景通常为初始 Worker + 受限子 Worker 两个 PID）、`peak_sum_private_working_set_bytes`、`peak_sum_commit_bytes` 与 `worker_earliest_creation_offset_seconds`。

### 4. 取消验收

1. 启动测量脚本：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File winui3\tools\Measure-MasSession.ps1 `
    -Scenario cancel -RouteCount 1 -TaskTimeoutSeconds 900 -ResidualSeconds 60 `
    -OutputDirectory winui3\tests\build\mas-measure\cancel1
```

2. 派发任务，等待日志/界面显示任务已启动且脚本进入执行（此时脚本应观察到 `Worker`）。
3. 通过 Yomori 界面的正常取消入口取消该任务（不要在任务管理器手动结束进程）。
4. 预期行为：
   - 任务进入取消/停止收尾，Worker 在退出时限内全部退出；
   - `task_end_detected=true`，`residual_window_complete=true`，`residual_no_worker=true`，`residual_no_new_worker=true`；
   - 60 秒残留窗口内不出现自动重启的新 Worker（`new_worker_identities` 为空）；
   - 核对任务终态为已取消，通知不重复，无账号锁或队列重复结算；结果展示与 `terminal` 语义需结合应用日志确认。
5. 若取消后 60 秒内仍有 Worker 或出现新 Worker，记录失败及 `issues`，保留 CSV/JSON 与相关日志。

### 5. 异常验收

1. 启动测量脚本：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File winui3\tools\Measure-MasSession.ps1 `
    -Scenario exception -RouteCount 1 -TaskTimeoutSeconds 900 -ResidualSeconds 60 `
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

- `run_id`、`scenario`、`routes`、`status`：运行标识、场景、预期路数、通过状态；
- `ctrlBk` / `tgtBk`：主控端/目标端完整后端进程计数；
- `agents` / `workers` / `wPrivMB` / `wCmtMB` / `wStartS`：Agent 进程数、Worker 进程数、Worker 峰值专用工作集合计（MB）、Worker 峰值提交合计（MB）、Worker 最早创建偏移（秒）；
- `residOk` / `residSec`：结束后残留窗口是否无 Worker、已采样秒数。

表格结果应整理为验收记录；当前尚无真实设备数据。

## 通过条件

任务场景（`load` / `cancel` / `exception`）摘要 `status=pass` 需同时满足摘要 `checks` 中的关键项：

- `worker_observed=true`；
- `task_end_detected=true`；
- `residual_window_complete=true` 且 `residual_sampled_seconds >= residual_required_seconds`（默认 60 秒）；
- `residual_no_worker=true`、`residual_no_new_worker=true`、`residual_no_unclassified=true`；
- `controller_backend_process_count <= 1`（主控后端最多一份）；
- `target_full_backend_process_count == 0`（目标端无完整后端）；
- `route_count_matches=true`（路由组数量等于预期 1 至 4）；
- `worker_session_matches_agent=true`、`worker_sid_matches_agent=true`（关联 Agent 的会话与 SID 一致，SID 不可读仅记警告）；
- `snapshot_failure_count == 0` 且 `residual_snapshot_failure_count == 0`。

基线场景：

- `disabled`：`worker_absent=true`、`backend_absent=true`、`controller_backend_process_count <= 1`、`target_full_backend_process_count == 0`；
- `idle`：`worker_absent=true`、`controller_backend_process_count <= 1`、`target_full_backend_process_count == 0`。

任何 `warnings`（例如快照失败、Worker SID 不可读、残留窗口仍见脚本/游戏进程）都需要在验收记录中说明。

## 脚本无法单独验证、需人工核对的项目

- `hello/ready` 握手与 Worker 实际执行链路的日志证据，以及 `ready` 延迟；脚本只采样进程创建时间与首次观察滞后，不能证明协议握手成功；
- 任务终态、结果展示、取消后 UI 状态与异常提示是否与实际执行一致；
- 通知是否只触发一次、是否与被控会话静默兼容规则一致；
- 队列是否只结算一次、账号是否出现锁定或登录异常；
- 外部脚本与游戏的实际行为、日志错误内容与截图判定；脚本只按进程名/路径/后代关系分类，不读取日志正文；
- MAS 插件与运行时的安装标记、HTTP/组件校验日志以及云端构建结果（本项目不在本地编译，编译验证由 GitHub Actions 完成）。

## 自检与验证记录（2026-12-19）

目前已执行的验证仅限本地 PowerShell 解析与合成数据自检，未操作设备、未编译、未提交推送、未运行 CI：

- 文件编码：`winui3/tools/Measure-MasSession.ps1` 为 UTF-8 BOM + CRLF，兼容 Windows PowerShell 5.1；
- Windows PowerShell 5.1 与 PowerShell 7 的 `Parser::ParseFile` 均无语法错误；
- 两个版本的 `-SelfTest` 均通过（PASS），合成数据覆盖：
  - 角色分类（含旧式 `Yomori.exe` 代理路径、Agent、初始/受限 Worker、脚本、Worker 后代脚本、游戏、后端、路径不可读 Python、无关进程）；
  - Agent/Worker 根进程与路由分组、会话与 SID 归属；
  - 单路负载、取消、异常残留新 Worker 失败、超时仍存活 Worker 失败、未出现 Worker 失败、会话不一致失败；
  - `disabled` / `idle` 基线；
  - 单路、双路、四路 Worker 峰值聚合与对照表；
  - 摘要与 CSV 不含可执行文件路径及凭据字段，JSON 往返比较正常；
  - 60 秒残留采样判定。

**仍待执行：** 真实设备上的 `disabled`、`idle`、`load`(1/2/4)、`cancel`、`exception` 测量与验收，以及对应的云端构建与运行验证。当前没有真实设备测量数据或通过结论。
