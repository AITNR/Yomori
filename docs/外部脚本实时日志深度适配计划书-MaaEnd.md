# 外部脚本实时日志深度适配计划书 — MaaEnd（实现版）

> 保留原始统计和 §5.1 的识别依据。现行[内核事件适配器](../winui3/src/Yomori.App/Models/MaaEndLogAdapter.cs)与[适配指南](../winui3/docs/external-log-adapter-guide.md)区分项目线索与共享的日志格式。

文档版本：2026-11-10（方向裁定后修订，取代调研版）
状态：方向已裁定为「MaaEnd 专属深度适配」，待确认后实施
适配对象：`D:\Program Files\MaaEnd`（MaaEnd v3.1.0-beta.2，MaaFramework v5.16.0-beta.2）

## 0. 必要条件（先读）

1. 深度适配只影响实时显示。归档、`raw` 原文视图保持原始行，`node` 视图保留全部业务行。
2. 未识别脚本必须逐行等价地退回粗略链路（`ExternalLogFilter.Parse` → `ExternalLogProjector`），该分支的语句顺序与逻辑不得改动。
3. 适配器位于 `Models/` 层，纯逻辑、无文件 IO、不得出现 `Microsoft.UI.Xaml` 任何类型。
4. 关键字命中、WARNING、ERROR 绝不因降噪被吞；不认识的行 `Pass` 原样放行；输出必须幂等。
5. 修改代理链接复用的 `Models/` / `Services/` 后，`Yomori.Agent.csproj` 的 `<AgentVersion>` 必须 +1。
6. 样本是实时增长的文件时取固定前缀快照。
7. 实现类需求先给计划书；改完先自测（编译 + 冒烟）再汇报；等待指示后才提交。

## 1. 方向变更与结论

用户裁定：**原来的不要了，采用单独的深度适配**。即 MaaEnd 不再走通用的 `ExternalLogProjector`，改为登记 `maaend` 族专属适配器，输出**单行 Compact 形态**。

调研版结论（「不该写第三族」）作为背景保留在 §2–§4，用以说明本次改动会的确替换掉什么、以及为什么必须额外解决三个冲突。其它 MaaFW 项目继续使用原投影器，本次不动 `ExternalLogProjector` 的投影逻辑。

专属适配相对现状的三点收益：

1. **单行渲染**：现状 MaaFW 投影输出走两行旧模板（元信息行 + 正文行）；专属适配器产 `Compact=true`，界面按 `HH:mm:ss + 正文` 单行显示。
2. **不再为 45+ 项目做保守取舍**：通用投影器把可读节点按 30 秒节流、WRN 按 100 次折叠、英文节点一律拦掉，实测 `bh3`（5.x + MaaEnd）185,655 行压到 462 行（0.25%）。专属规则可针对 MaaEnd 放宽，保留更多过程信息。
3. **补回被漏掉的提示**：实测 MaaEnd 的 `focus` 常是单键对象且**键不等于当前事件**（见 §5.5），`MaafwDetails.FocusFor(eventName)` 取不到，通用投影器因此丢掉这类中文提示。

## 2. 样本与实测统计（口径不变）

### 2.1 采集目标

`Presets/launch_presets.json` → `projects[id=maaend].log`：`dirs=debug`、`pattern=maafw.log`、`encoding=auto`、`followTail=true`、`recursive=false`、`keywords=[TaskChainError, SubTaskError, ERROR]`、`enabled=true`。实测文件 `D:\Program Files\MaaEnd\debug\maafw.log`。

### 2.2 固定快照

主样本运行期持续追加。统计取 `debug\maafw.bak.2026.11.10-13.30.38.549.log` **前 30,000 行前缀**（11,536,649 字节）写入 `_tmp_maaend/snapshot.log` 后统计。

### 2.3 形状与级别

| 行形状 | 行数 | 占比 |
|---|---:|---:|
| 标准行 `[时间][级别][Px][Tx][文件][Lnn][函数] 正文` | 29,992 | 100.0% |
| 续行/其它（启动横幅 `[Logger]` 无 `[Lnn]`） | 8 | 0.0% |

级别：`TRC 14,222`（47.4%）/ `DBG 9,481`（31.6%）/ `INF 6,210`（20.7%）/ `WRN 79`（0.26%）/ `ERR 0`。TRC+DBG 合计 79.0%。

高频正文（数字归一）：`| leave, Nms` 4,318、`!!!OnEventNotify!!! [msg=…]` 3,353、`[message=Controller.Action…]` 3,248、`[message=Node.Recognition…]` 2,268、`[message=Node.PipelineNode…]` 924、`Skip ensure_window_on_screen: confirmed` 914、函数进出 8,642、`reco [result={…}]` 346。

### 2.4 结构分布

`[msg=]` 事件行 3,358；`[message=]` AgentClient 转发行 9,303（TRC 级，同一事件重复转发）；含 `focus` 行 9,423；函数 `| enter` / `| leave` 8,642；WRN/ERR 行 79。

事件类型 top：`Node.Recognition.Starting` 641、`Node.Recognition.Failed` 353、`Node.NextList.Starting` 331、`Node.Action.Starting` 314、`Node.Action.Succeeded` 311、`Node.Recognition.Succeeded` 288、`Node.PipelineNode.Starting` 258、`Node.NextList.Succeeded` 258、`Node.PipelineNode.Succeeded` 254、`Node.NextList.Failed` 73、`Tasker.Task.Starting` 3。

一份日志一行，无框线、无空行、无跨行组；语义不在正文里，而在 `[details={…}]` 与项目资源中。

### 2.5 其它日志文件（预设未采集）

| 文件 | 形状 | 规模 | 内容 |
|---|---|---|---|
| `debug/2026-11-10-2.log` | `yyyy-MM-dd HH:mm:ss LEVEL [模块] 正文` | 299 行（INFO 256 / DEBUG 43） | 启动期配置合并、`state-changed`、`任务已提交` / `停止任务`，无逐任务进度 |
| `debug/go-service.log` | zap JSON 单行 | 348,971 字节 | go-service 结构化日志 |
| `debug/mxu-agent-*.log` | `时间 [stdout] HTML 片段` | 2 行 | 告警提示 |

## 3. 形态判定

MaaEnd 是**第三类形态：MaaFW 内核事件单行族**。既不是 March7th 单行族（一行自带可读正文），也不是 BetterGI 跨行组族（头行 + 正文 + 空行）。一条日志自带时间戳、级别、文件、函数与正文，但可读语义在 `[details={…}]` 的 `entry` / `name` / `focus` 里，且要借 `LogLabelMap` 才能翻成中文。两套既有骨架都不能直接套，需按单行族骨架另写规则，但解析层复用 `MaafwDetails` / `ExternalLogGrammar`。

## 4. 现状链路与替换边界

现状逐环节：`ScriptRunner.StartExternalLogTail` 组装 hint → `ExternalLogAdapterRegistry.Select` 白名单只有 `m7a` / `bgi`，`maaend` 返回 `null` → `ProbeMaafw()` 512 KB 字节探测 → `ExternalLogProjector(maafw:true)` → `LogLabelStore` 装载中文映射 → 两行旧形态输出。

本次替换边界：

- `maaend` 命中后走 `AddLine` 的**已适配分支**，`_projector.Project` 不再被调用；`RdpLiveLog` 的 `Compact` / `Kind` / `SourceTime` 透传与界面单行模板已由第二期做通用，无需改动。
- **未适配分支一个字符不改**：其它 MaaFW 项目、March7th、BetterGI、未登记脚本行为全部不变。
- `ExternalLogTail.Tick()` 在绑定适配器后直接返回，不再调用 `_projector.Tick` → 心跳与「日志中断」由适配器自行补。
- `ExternalLogTail.Projector` 属性当前无任何外部使用点（全仓检索确认），适配器不回填状态条。

## 5. 实现方案

### 5.1 三个必须先解决的冲突

| 冲突 | 后果 | 解法 |
|---|---|---|
| **中文标签拿不到** | `IExternalLogAdapter` 只有 `Project(rawLine, nowMs)`；`LogLabelMap` 由 `LogLabelStore` 异步装载。直接输出 `entry` 会全是 `EnvironmentMonitoringMain` 这种英文 | 新增可选接口 `IExternalLogLabelAware { void SetLabels(LogLabelMap labels); }`（`Models/ExternalLogAdapter.cs`），只由 `MaaEndLogAdapter` 实现；`ExternalLogTail.BeginLoadLabels` 装载完成后同时透传给适配器。不改 `IExternalLogAdapter` 现有签名，m7a / bgi 无需改动；构造时捕获局部引用避免探针期竞态 |
| **内容探针会误伤 45+ 项目** | MaaFW 内核日志跨项目同形，没有 MaaEnd 专属标记；`DetectByContent` 命中即绑定，会把所有 MaaFW 项目一起劫持 | `maaend` **故意不启用内容探针**，只靠三类显式线索（PresetId / EntryName / LogPath）。线索缺失时退回原投影器，属于可接受的 fail-open 降级，写进文档 |
| **状态条 / 心跳断层** | 绑定适配器后投影器不再收行，`Tick` 也不再补心跳 | 适配器自持任务栈、节点计数、折叠窗口与计时，用输出队列 + `Tick` 排空补 `⋯ 进行中` / `⋯ 日志中断`；复用 `ExternalLogProjector.Duration(long)`（public static） |

另需给 `MaafwDetails` 追加一个 `SingleFocus()`（单键 focus 对象返回其值，多键返回空），用于 §5.5 的 focus 取键规则。**只给数据类追加方法，不改 `ExternalLogProjector` 的投影逻辑**，未适配分支逐行等价仍成立。

### 5.2 识别信号（白名单，按优先级）

| 优先级 | 信号 | 实测值 |
|---|---|---|
| 1 | `PresetId` 的 `:` 前段 | `maaend:auto-on-launch` / `maaend:autostart` |
| 2 | `EntryName` | `MaaEnd.exe` |
| 3 | `LogPath` | 路径含 `MaaEnd`（不限盘符，实测装在 `D:\Program Files\MaaEnd`） |
| 4 | 内容探针 | **不启用**，理由见 §5.1 |

`LogPattern = maafw.log` 不作为独立信号：它是 MaaFW 通用文件名，单独命中会误伤其它项目；只在 `LogPath` 已含 `MaaEnd` 时作为辅助确认。

### 5.3 文法（`Models/ExternalLogGrammar.cs` 内新增独立静态类 `MaaEndGrammar`）

| 字段 | 形状 / 用途 |
|---|---|
| `KernelLine` | `^\[(?<date>\d{4}-\d{2}-\d{2}) (?<hms>\d{2}:\d{2}:\d{2})\.(?<ms>\d{3})\]\[(?<lvl>TRC\|DBG\|INF\|WRN\|ERR)\]\[\w+\]\[\w+\]\[(?<file>[^\]]+)\]\[L\d+\]\[[^\]]*\]\s*(?<rest>.*)$` |
| `EventName` / `DetailsStart` | 复用 `ExternalLogGrammar.EventName`、`DetailsStart` |
| `AgentForward` | `[message=`（TRC 转发行，整类丢弃） |
| `Noise` / `NoiseFiles` / `InternalFiles` / `WaitLike` | 复用 `ExternalLogGrammar` 既有集合 |
| `WinPath` | 复用 March7th / BetterGI 的路径压缩正则 |
| `LevelOf` / `IsErrorOrWarn` / `LooksCompact` | 三字母级别映射、必出判定、幂等判定 |

### 5.4 输出规则表（每条指向 §2 实测行）

| 输入 | 输出 | Kind | Level |
|---|---|---|---|
| `[msg=Tasker.Task.Starting]` + `details.entry` | `▶ 任务开始：<中文名>` | TaskStart | Info |
| `[msg=Tasker.Task.Succeeded]` | `✔ 任务完成：<中文名>（耗时）` | TaskDone | Info |
| `[msg=Tasker.Task.Failed]` | `✘ 任务失败：<中文名>（耗时） · <最近 WRN>` | TaskFail | Error |
| `[msg=Node.PipelineNode.Failed]` + `details.name` | `✗ 节点失败：<中文 desc 或原名>` | NodeFail | Error |
| 任意事件 + focus 非空 | `  <人话>`（两空格缩进） | Notice | Info |
| `[msg=Node.PipelineNode.Starting]` + 节点可读 | `▸ <中文 desc>` | Node | Info |
| 其它 `[msg=Node.*]` / `[message=]` / 内核 INF / TRC / DBG / `| enter` / `| leave` / 启动横幅 | 丢弃 | — | — |
| 内核 WRN 非事件行 | `⚠ <文件>: <正文>`（同类折叠） | Warn | Warn |
| 内核 ERR 非事件行 | `✗ <文件>: <正文>`（必出，不去重不节流） | TaskFail | Error |
| `Tick` 超时 | `⋯ 进行中（已 N，最近：<节点>）` / `⋯ 日志中断 N（脚本未写日志）` | Heartbeat / Gap | Info |
| 不认识的孤立行 | `Pass` 原样放行 | — | — |

`SourceTime` 取行自带 `HH:mm:ss`；`NodeText` 一律传原始行（归档依赖）；`Level` 用 `CompactLine(..., level: LevelOf(lvl))` 借用内核级别，保证「只看错误」筛选器与 TRACE/DEBUG 归档闸不错配。

**focus 取键规则（专属改进）**：先 `FocusFor(eventName)` 精确匹配；落空时若 focus 是**单键对象**则取该值（`SingleFocus()`）；最后退回 `FocusPlain`。实测行：`[msg=Node.Recognition.Starting] [details={"focus":{"Node.Recognition.Succeeded":"环境监测菜单未解锁"},"name":"__ScenePrivateMenuRegionalDevelopmentEnvironmentMonitoringLocked",…}]` —— 键是 `Succeeded` 而事件是 `Starting`，通用投影器取不到，专属规则能补回这条中文提示。文本统一过 `LogTextSanitizer.Clean` 去 HTML 标签与 i18n 键。

任务名取 `LogLabelMap.Resolve(entry)`（fail-open，查不到退回 entry）；节点名取 `ResolveNode(name)`，查不到且 `IsNodeReadable(name)` 为假则不上屏（避免英文长 ID 刷屏），但**节点失败行一律保留原名**。

### 5.5 前后对照（真实片段 12:28:11–12:33:46）

改造前（两行/条，元信息行重复脚本名与级别；通用投影器已产中文，但每条占两行）：

```
12:28:11  MaaEnd.exe  信息
▶ 任务开始：🌿环境监测
12:28:12  MaaEnd.exe  信息
▸ 进入地区建设-武陵-环境监测
12:28:13  MaaEnd.exe  信息
环境监测菜单未解锁
```

改造后（单行 Compact）：

```
12:28:11  ▶ 任务开始：🌿环境监测
12:28:12  ▸ 进入地区建设-武陵-环境监测
12:28:13    环境监测菜单未解锁
12:28:13  ⚠ Actuator.cpp: custom action target rect is empty, continue with empty rect
12:28:13  ▸ 进入地区建设-武陵
12:33:46  ✔ 任务完成：🌿环境监测（5分34秒）
```

（`🌿环境监测` 取自 `locales/interface/zh_cn.json` 的 `task.EnvironmentMonitoring.label`；节点描述取自 `resource/pipeline/nodes.json` 的 `desc`，实测 `EnvironmentMonitoringMain → 环境监测主流程`、`SceneEnterMenuRegionalDevelopmentWulingEnvironmentMonitoring → 进入地区建设-武陵-环境监测`。）

### 5.6 状态、节流与幂等

- 单行族骨架：输入队列 + 输出队列 + `Tick` 排空，一次 `Project` 最多产一条，绝不扣住流末尾最后一行。
- 任务栈按 `entry` 维护，跨 `Px` / `Tx` 双线程重复事件用「同一 entry 未结束就不再开」去重（实测 `Tasker.Task.Succeeded` 会被两个进程各打一遍）。
- 可读节点 30 秒窗口节流（比通用投影器的「同节点 30 秒 + 动态节点不上屏」放宽：有 `desc` 的节点全部可出）；WRN 同类 100 次折叠；ERR 与关键字命中不参与任何去重与节流。
- 心跳三档（60s / 300s / 600s，最多 6 条）与 `⋯ 日志中断`（空档 ≥ 5 分钟）由 `Tick` 补。
- 幂等：符号前缀与「恰好两空格 + 非空白」判定直接 `Pass`；`Reset()` 清空任务栈、折叠窗口、去重缓存、输入/输出队列与标签引用。
- 多通道状态按实例持有，不串台。

## 6. 改动清单

仓库内：

| 文件 | 改动 |
|---|---|
| `Models/MaaEndLogAdapter.cs` | **新增**：`maaend` 族适配器，实现 `IExternalLogAdapter` + `IExternalLogLabelAware` |
| `Models/ExternalLogGrammar.cs` | 追加独立静态类 `MaaEndGrammar` |
| `Models/ExternalLogAdapter.cs` | 加 `MaaEndId`、可选接口 `IExternalLogLabelAware`、`Select` 三类显式信号；`DetectByContent` **不**加 MaaEnd 分支 |
| `Models/ExternalLogProjector.cs` | 仅给 `MaafwDetails` 追加 `SingleFocus()`；投影逻辑不动 |
| `Services/ExternalLogTail.cs` | 仅改 `BeginLoadLabels`：装载完成后透传 `LogLabelMap` 给 `IExternalLogLabelAware`；未适配分支不动 |
| `Yomori.Agent.csproj` | `<AgentVersion>` `2.1.2 → 2.1.3` |
| `docs/external-log-adapter-guide.md` | 新增 §13 参考实现（MaaEnd），§12 表格标注 MaaEnd 已改为专属适配 |
| `docs/live-script-logs.md` | 修正「原样显示」类描述，补中文标签依赖与显式线索说明 |

不改：`ExternalLogProjector` 投影逻辑、`ExternalLogFilter`、`RdpModels` / `RdpLiveLog`（协议仍为 1）、桥接层、`Views/RdpChannelPage.xaml(.cs)`、其它脚本的适配器与预设。

仓库外：新计划书、`_smoke/MaaEndAdapterCheck.cs`、`Smoke.csproj` 补 2 条 `<Compile Include>`、`Program.cs` 注册检查。

## 7. 冒烟判据（`_smoke/MaaEndAdapterCheck.cs`，内联样本）

十组：识别（三类显式信号 + 未登记脚本 + 内容探针不启用）、兜底等价（未适配分支逐行一致）、形状（无脚本名 / 级别文字 / 重复时间 / 分隔符，每条一行）、字段（`Compact` / `SourceTime` / `NodeText` / `Level` 借用）、必出（ERR / WRN / 关键字 / 节点失败保留原名）、清洗（`focus` 单键取键 / HTML 清洗 / 路径压缩 / 中文标签解析）、fail-open（孤立行 / 外族标记）、幂等（已精简文本再投一次）、状态隔离（两实例交替喂行）、压缩率。

辅助方法用族专属命名 `MxFeed` / `MxCountOf`，避免与 `partial class Program` 里其它检查的同名方法冲突。样本内联，不依赖运行时绝对路径。

## 8. 验收判据

1. 面板输出每条一行，不含脚本名、级别文字、重复时间、纯分隔符。
2. ERROR / WARNING 与关键字命中全部保留；`Level` 借用正确，「只看错误」筛选器能筛出 `✗ / ✘` 行。
3. 未识别脚本逐行输出与改造前一致，差异数为 0；其它 MaaFW 项目仍走原投影器。
4. `raw` 视图逐行等于原始日志；归档写原始行；`node` 视图保留业务行。
5. 远程通道新旧主控 / 代理混跑不崩，`RdpLiveLogProtocol.Current` 保持 1。
6. 主控 `build`、代理 `publish`、冒烟全绿；`Smoke.exe` mtime 更新；`<AgentVersion>` 已 +1。
7. 面板压缩率主推 ≤1%（比通用投影器 0.25% 放宽，保留更多过程信息）。

## 9. 待裁定项（括号内为主推值，不反对即按主推执行）

1. **替换范围**：仅 MaaEnd（三类显式线索）／全部 MaaFW 项目一起换（**主推：仅 MaaEnd**，其它项目保持原投影器）。
2. **内容探针**：启用／不启用（**主推：不启用**，MaaFW 内核日志跨项目同形，启用会把 45+ 项目一起劫持）。
3. **节点行**：30 秒节流但有 `desc` 全出（**主推**）／照搬通用投影器的严格拦截。
4. **心跳**：保留三档心跳 + 日志中断（**主推**）／不做。
5. **WRN 折叠**：同类 100 次（**主推**）／全部直出。
6. **归档与视图**：不变（主推）。

## 附录 A 统计命令

```
python <skill>/scripts/profile_log.py "D:\Program Files\MaaEnd\debug\maafw.log" --top 20
# 固定前缀快照：maafw.bak.2026.11.10-13.30.38.549.log 前 30,000 行
python <skill>/scripts/profile_log.py "_tmp_maaend/snapshot.log" --top 30
```

## 附录 B 代码锚点

| 位置 | 事实 |
|---|---|
| `Presets/launch_presets.json` → `projects[id=maaend].log` | `debug` + `maafw.log`，`enabled: true` |
| `Services/ScriptRunner.cs::StartExternalLogTail` | 组装 hint，传 `scriptDirectory` |
| `Models/ExternalLogAdapter.cs` | 接口 / Hint / 注册表白名单 |
| `Models/ExternalLogAdapter.cs::DetectByContent` | 前 32 行内容探针（MaaEnd 不接入） |
| `Services/ExternalLogTail.cs::AddLine` / `Tick` / `BeginLoadLabels` | 分派点、排空、标签装载 |
| `Models/ExternalLogProjector.cs`（顶部） | `ExternalLogProjection` / `MaafwDetails` / `LogTextSanitizer` |
| `Models/LogLabelMap.cs` / `Services/LogLabelStore.cs` | 中文任务名与节点 `desc` |
| `Services/ExternalLogFilter.cs::ShouldArchive` | TRC / DBG 归档闸 |
| `_smoke/Smoke.csproj` / `Program.cs` | 显式 Compile 列表与检查注册 |
