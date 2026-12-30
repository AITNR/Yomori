# 外部脚本实时日志深度适配计划书 — MAA_bbb（识宝小助手，实现版）

> 本文保留样本统计和章节编号。当前识别以[前端适配器](../winui3/src/Yomori.App/Models/MaaBbbLogAdapter.cs)与[适配指南](../winui3/docs/external-log-adapter-guide.md)为准，不能凭通用文件名识别全部同框架项目。

文档版本：2026-11-10
状态：方向已定，按主推值实施；改完自测后汇报，等待提交指示
适配对象：`D:\Program Files\bh\MAA_bbb（修改完成_1023_0301）`（MFW-PyQt6 v4.10.2 / MaaFramework v5.14.0 / 资源 v1.13.13）
上游源码：`https://github.com/miaojiuqing/Maa_bbb`
项目预设：`Presets/launch_presets.json` → `projects[id=maabbb]`，`frontend: mfw`，`entries: ["mab.exe", "Maa_bbb.exe"]`

## 0. 必要条件（先读）

1. 深度适配只影响实时显示。归档、`raw` 原文视图保持原始行，`node` 视图保留全部业务行。
2. 未识别脚本必须逐行等价地退回粗略链路（`ExternalLogFilter.Parse` → `ExternalLogProjector`），该分支一个字符不改。
3. 适配器位于 `Models/` 层，纯逻辑、无文件 IO、不得出现 `Microsoft.UI.Xaml` 任何类型。
4. 关键字命中、WARNING、ERROR 绝不因降噪被吞；不认识的行 `Pass` 原样放行；输出必须幂等。
5. 修改代理链接复用的 `Models/` 后，`Yomori.Agent.csproj` 的 `<AgentVersion>` 必须 +1。
6. 样本是实时增长的文件时取固定前缀快照。
7. 实现类需求先给计划书；改完先自测（编译 + 冒烟）再汇报；等待指示后才提交。
8. 跨项目同形的族禁用内容探针；通用文件名与通用模块名不得作为独立识别信号。

## 1. 结论

本次登记第四族 **`maabbb`：MFW Python 侧混合单行族**，覆盖预设默认采集的 `debug/gui.log`。该日志在界面上是两行旧形态：元信息行是整条 Python logger 长行，正文行是 `[INFO] …` 中文短句；同时约 90% 的行是框架 DEBUG/INFO 噪声，任务结束时还一次性追加 55–77 行与业务行重复的通知正文。专属适配器把这些中文业务短句压成单行 Compact，滤掉框架噪声，把通知块改为「面板不上屏、原文进归档」。

同一项目的 `debug/maafw.log` 属于**第三族 MaaFW 内核事件族**（与已落地的 MaaEnd 完全同形），不另写一套规则：注册表按日志文件名分流，命中 `maafw.log` / `maa.log` 时复用 `MaaEndLogAdapter`。两类日志因此都能得到单行中文形态。

不改动 `ExternalLogProjector` 的投影逻辑、`ExternalLogFilter`、`RdpLiveLog`（协议仍为 1）、桥接层、界面单行模板与既有三族适配器。

## 2. 样本与实测统计

### 2.1 采集目标

`projects[id=maabbb]` 无项目级 `log` 段，按 `frontends[id=mfw].log` 取默认：

| 项 | 值 |
|---|---|
| `dirs` | `["debug"]` |
| `pattern` | `gui.log` |
| `encoding` | `auto` |
| `followTail` | `true` |
| `recursive` | `false` |
| `keywords` | `["任务出错", "ERROR"]` |
| `enabled` | `true` |

即实时日志默认跟 `debug/gui.log`，不是 `debug/maafw.log`。用户手动把模式改为 `maafw.log` 时走 §1 的复用分支。

### 2.2 固定快照

`debug/` 下 `gui.log` 按天轮转（`gui.log.2026-11-05` 等），统计取四份已轮转文件与当前文件的**完整内容**（这些文件不再追加，本身即固定快照）。`maafw.log` 统计取运行期文件的固定前缀 12,524 行（4,177,128 字节）；`maafw.bak.*.log` 共 13 份、单份 16–107 MB，未纳入本次统计。

### 2.3 `gui.log` 形状分布

| 文件 | 总行数 | Python logger 标准行 | `[HH:mm:ss][中文级别]` 通知块 | 空行 |
|---|---:|---:|---:|---:|
| `gui.log.2026-11-05` | 525 | 448 | 77 | 0 |
| `gui.log.2026-11-06` | 460 | 405 | 55 | 0 |
| `gui.log.2026-11-09` | 321 | 321 | 0 | 0 |
| `gui.log`（11-10 当前） | 107 | 107 | 0 | 0 |
| 合计 | 1,413 | 1,281（90.7%） | 132（9.3%） | 0 |

Python logger 标准行形状：

```
[2026-11-06 07:46:51,123][INFO][logoutput_widget.py][L1234][_append_log] | [INFO] 开始加载资源……
```

即 `[yyyy-MM-dd HH:mm:ss,mmm][LEVEL][源文件][L行号][函数] | 正文`。正文分两类：框架自带文本，以及 `logoutput_widget.py` 转发的 `[INFO] ` / `[WARNING] ` / `[ERROR] ` 前缀中文业务行。

11-06 快照级别分布：`INFO 190 / DEBUG 204 / WARNING 9 / ERROR 2`；通知块 `信息 53 / 警报 2`。模块分布 top：`logoutput_widget.py 102`、`__init__.py 61`、`task_flow.py 43`、`maafw.py 36`、`update.py 19`、`notice.py 18`、`list_widget.py 17`、`list_item.py 17`。

高频正文（数字归一）：`[LogImage] Got frame: NxN, ndim=N, dtype=uintN` 45、`跳过通知 WHEN_TASK_SUCCESS (N)，未启用对应的发送时机` 15、`Invoking callback` 10、`Waiting for thread #N to stop...` 10、`Thread #N stopped` 10、`未找到语言 zh_cn 的翻译文件配置` 7、`interface 配置翻译完成，当前语言: zh_cn` 6、`Submitting callback functools.partial(…)` 5、`Setting Future result: True` 5、`==================================================` 4。这些全部是启动、配置、回调、监控与更新期噪声。

### 2.4 业务行时间线（11-06 07:46:51–07:52:13，真实片段）

```
07:46:51  [INFO] 开始加载资源……
07:46:52  [WARNING] 资源哈希不匹配，请考虑重新下载资源包。
07:46:52  [INFO] 开始连接设备 / 自动搜索Win32窗口... / 尝试启动程序 / 等待程序启动中...100 秒
07:46:56  [INFO] 设备连接成功（连续两条）
07:46:56  [INFO] 执行任务: 登录方式选择接口
07:47:35  [INFO] 执行任务: 任务奖励领取-任务开始层
07:47:56  [INFO] 舰长您已经达成了所有历练值奖励，请明日再来
07:47:56  [INFO] 第一段奖励未解锁 … 第五段奖励未解锁
07:48:01  [INFO] 执行任务: 材料远征-开始任务层
07:48:34  [INFO] 未找到"已完成"标识，点击切换到材料界面寻找
07:51:49  [INFO] 点击领取可领取奖励
07:52:05  [INFO] 初始水晶: 1391, 结束水晶: 1391, 收益: 0
07:52:13  [INFO] 所有任务都已完成
07:52:13  [INFO] 停止任务中...
```

一次完整运行共 17 条 `执行任务: <entry>` 边界行；`11-09` 快照另有 `[ERROR] 任务初始化失败` 3 条。

### 2.5 通知正文块（须去重）

通知块位于文件第 369–423 行（11-06）/ 412–488 行（11-05），紧跟在

```
[2026-11-06 07:52:14,129][DEBUG][notice.py][L1062][send_notice] | 发送通知 WHEN_POST_TASK (6): Task Flow Completed - [07:46:51][信息]开始加载资源……
```

之后，形状为 `[07:46:52][信息]执行任务: 登录方式选择接口`，是 MFW 发出任务完成通知时把历史日志正文整块写进 `gui.log`。它与 §2.4 的 `logoutput_widget.py` 业务行**逐条重复**，且在任务结束瞬间一次性追加 55–77 行；若在面板上全量放行，会出现一次刷屏。该块中文级别（`信息` / `警报`）不被 `ExternalLogFilter.Classify` 识别，级别恒为 `Unknown`。

### 2.6 `maafw.log` 形状（复用分支）

12,524 行全部是 MaaFW 内核标准行 `[yyyy-MM-dd HH:mm:ss.mmm][LVL][Px][Tx][文件][Lnn][函数] 正文`，0 行其它形状。级别 `INF 5,346（42.7%）/ DBG 4,625（36.9%）/ TRC 2,372（18.9%）/ WRN 179（1.4%）/ ERR 2`；`[msg=]` 事件行 2,886、含 `focus` 2,880、`Tasker.Task.Starting` 8、`Tasker.Task.Succeeded` 7。事件类型 top：`Node.Recognition.Starting 819`、`Node.Recognition.Failed 617`、`Node.NextList.Starting 217`、`Node.Recognition.Succeeded 202`。`entry` / 节点名本身是中文（如 `材料远征-开始任务层`），与 MaaEnd 内核日志同为 MaaFramework 5.x 事件格式，没有项目专属标记。

### 2.7 形状统计脚本口径

`scripts/profile_log.py` 对 `gui.log` 输出 `460 100.0% 续行/其它`、`未识别到级别字段` —— 该脚本未收录 MFW Python logger 形状。本计划书的分布由独立统计脚本按 §2.3 的正则复算，命令见附录 A。技能统计脚本未作修改。

## 3. 形态判定

`gui.log` 是**第四类形态：MFW Python 侧混合单行族**。

| 维度 | March7th 单行族 | BetterGI 跨行组族 | MaaEnd 内核事件族 | **MAA_bbb gui.log** |
|---|---|---|---|---|
| 一条日志 | 一行自带日期/级别/正文 | 头行 + 正文 + 空行 | 一行自带时间戳/级别/文件/函数/正文 | 一行自带日期毫秒/级别/源文件/行号/函数 + ` | ` + 正文 |
| 可读语义 | 正文本身 | 中文正文 | `[details={…}]` + 项目资源 | `logoutput_widget.py` 正文里的 `[INFO] ` 中文短句 |
| 级别来源 | 输出行自带 | 头行 | 输出行自带 | Python 级别字段；通知块为中文级别（`Classify` 得 Unknown） |
| 结构行 | ASCII 框线 / 完成线 | `→` 任务边界 | `Tasker.Task.*` 事件 | `执行任务: X` / `所有任务都已完成` / `停止任务中...` |
| 噪声 | 少量 UI 切换 | 初始化行 | TRC/DBG 函数进出（79%） | 框架 DEBUG/INFO 回调、GPU、更新、监控（约 85%） |
| 重复 | 双线程重复打印 | 组内多行 | `[message=]` 转发 | **通知正文块整块重复业务行** |
| 骨架 | 单行族 | 跨行状态机 | 单行族 + `MaafwDetails` | 单行族骨架 + 按模块/前缀分类 + 通知块只归档 |

不能照搬任何一族：第一族的「正文本身可读」不成立（正文混框架英文与 `[INFO] ` 前缀）；第二族的 pending 头行不存在；第三族的语义在 payload JSON 里，而本族语义就在中文正文，不需要 `LogLabelMap`。

## 4. 现状链路与替换边界

现状：`ScriptRunner.StartExternalLogTail` 组装 hint → `ExternalLogAdapterRegistry.Select` 白名单只有 `m7a` / `bgi` / `maaend`，`maabbb` 返回 `null` → `ProbeMaafw()` 对 `gui.log` 返回 false → `ExternalLogProjector` 原样放行 → 两行旧形态。

本次替换边界：

- `maabbb` 命中后走 `AddLine` 的**已适配分支**；`Compact` / `Kind` / `SourceTime` / `Level` / `MetaOnly` 透传与界面单行模板由前两期做通用，无需改动。
- **未适配分支一个字符不改**，其它项目与未登记脚本行为不变。
- `ExternalLogTail.Tick()` 绑定适配器后不再调用 `_projector.Tick`，心跳与「日志中断」由适配器自补。
- `EffectiveKeywords` 会在已适配族剔除裸级别词，预设里的 `ERROR` 因此不会让 `save_on_error` 一类技术词刷屏；`任务出错` 等业务关键字保留。
- 已适配分支的 `Drop` 会被按 Warn/Error 级别强制原样放行，因此「折叠但保留原文」一律用 `CompactLine("", 原文, …)`（面板不上屏、`NodeText` 逐字进归档），不返回 `Drop` / `MetaDrop`。

## 5. 实现方案

### 5.1 识别信号（白名单，按优先级）

| 优先级 | 信号 | 实测值 |
|---|---|---|
| 1 | `PresetId` 的 `:` 前段 | `maabbb`（预设项目 id） |
| 2 | `EntryName` | `mab.exe` / `Maa_bbb.exe` |
| 3 | `LogPath` | 路径含 `MAA_bbb` / `Maa_bbb`（实测 `D:\Program Files\bh\MAA_bbb（修改完成_1023_0301）\debug`） |
| 4 | 内容探针 | **不启用** |

硬约束：`MFW.exe` 是 MFW-PyQt6 前端通用入口，`gui.log` 与 `logoutput_widget.py` 也是前端通用文件名/模块名，跨项目同形，任一项单独命中都会把其它 MFW 项目一起劫持。故与 `maaend` 一致，只靠三类显式线索；线索全缺失时退回原投影器（fail-open 降级，写入文档）。

**按日志文件分流**（同一族识别之后）：

```
Select(hint) 命中 maabbb:
    LogPath / LogPattern 指向 maafw.log 或 maa.log → new MaaEndLogAdapter()   // 复用第三期内核事件族
    否则                                          → new MaaBbbLogAdapter()    // 本期第四族
```

分流只看文件名，不看内容；`gui.log` 或模式为空时走新族。

### 5.2 文法（`Models/ExternalLogGrammar.cs` 内新增独立静态类 `MaaBbbGrammar`）

| 字段 | 形状 / 用途 |
|---|---|
| `PyLine` | `^\[(?<date>\d{4}-\d{2}-\d{2}) (?<hms>\d{2}:\d{2}:\d{2}),\d{3}\]\[(?<lvl>INFO\|DEBUG\|WARNING\|ERROR\|CRITICAL)\]\[(?<file>[^\]]+)\]\[L\d+\]\[(?<fn>[^\]]*)\]\s*\|\s*(?<body>.*)$` |
| `NoticeBlockLine` | `^\[(?<hms>\d{2}:\d{2}:\d{2})\]\[(?<lvl>信息\|警报\|警告\|错误)\](?<body>.*)$` |
| `BusinessPrefix` | `^\[(?<lvl>INFO\|WARNING\|ERROR\|DEBUG)\]\s*(?<body>.*)$`（`logoutput_widget.py` 正文前缀） |
| `TaskStart` / `AllDone` / `Stopping` | `^执行任务\s*[:：]` / `^所有任务都已完成` / `^停止任务中` |
| `PureSeparator` | `^[=\-_*~\s]+$`（`====` 分隔线） |
| `LogImageFrame` | `^\[LogImage\]`（截图帧噪声） |
| `WinPath` / `CompressPaths` / `FileNameOf` | 路径压文件名 |
| `LevelOf` / `NoticeLevelOf` / `LooksCompact` | 级别映射与幂等判定 |

`LooksCompact` 收紧为「恰好两空格 + 第三字符非空白」，或行首为 `▶ ✔ ✘ ■ ▸ ⚠ ✗ ⋯ ✓`；且显式排除 `PyLine` / `NoticeBlockLine`，避免原始行被短路成 `Pass`。

### 5.3 输出规则表（每条指向 §2 实测行）

| 输入 | 输出 | Kind | Level |
|---|---|---|---|
| `logoutput_widget.py` + `[INFO] 执行任务: X` | `▸ 执行任务：X` | Node | Info |
| `logoutput_widget.py` + `[INFO] 所有任务都已完成` | `✔ 所有任务都已完成` | TaskDone | Info |
| `logoutput_widget.py` + `[INFO] 停止任务中...` | `■ 停止任务中` | TaskStart | Info |
| `logoutput_widget.py` + `[INFO] <其它中文短句>` | `  <短句>`（两空格缩进） | Notice | Info |
| `logoutput_widget.py` + `[WARNING] X` | `⚠ X` | Warn | Warn |
| `logoutput_widget.py` + `[ERROR] X` | `✗ X` | TaskFail | Error |
| `logoutput_widget.py` + `[LogImage] …` / 纯分隔线 | 丢弃 | — | — |
| 其它模块 + `DEBUG` / `INFO` 框架噪声 | 丢弃（但 Warn/Error 与关键字命中由分派层强制放行） | — | — |
| 其它模块 + `WARNING` / `ERROR` | `⚠ / ✗ <文件>: <正文>`（必出，路径压文件名） | Warn / TaskFail | Warn / Error |
| 通知块 `[HH:mm:ss][信息\|警报]…` | `CompactLine("", 原文, Plain, hms, level)`：面板不上屏、原文逐行进归档 | Plain | Info / Warn |
| `Tick` 超时 | `⋯ 进行中（已 N，最近：X）` / `⋯ 日志中断 N（脚本未写日志）` | Heartbeat / Gap | Info |
| 不认识的孤立行 | `Pass` 原样放行 | — | — |

`SourceTime` 取行自带 `HH:mm:ss`（Python 行取逗号前，通知块取方括号内）；`NodeText` 一律传**原始行**；`Level` 用 `CompactLine(..., level)` 从 Python 级别字段 / 中文级别借用，保证「只看错误」筛选器与 TRACE/DEBUG 归档闸不错配。

### 5.4 前后对照（11-06 真实片段）

改造前（每条两行，元信息行是整条 Python logger 长行）：

```
07:46:56  MAA_bbb.exe  信息
[2026-11-06 07:46:56,012][INFO][logoutput_widget.py][L…][…] | [INFO] 设备连接成功
07:46:56  MAA_bbb.exe  信息
[2026-11-06 07:46:56,891][INFO][logoutput_widget.py][L…][…] | [INFO] 执行任务: 登录方式选择接口
```

改造后（单行 Compact）：

```
07:46:56    设备连接成功
07:46:56  ▸ 执行任务：登录方式选择接口
07:47:35  ▸ 执行任务：任务奖励领取-任务开始层
07:47:56    舰长您已经达成了所有历练值奖励，请明日再来
07:52:13  ✔ 所有任务都已完成
07:52:13  ■ 停止任务中
```

### 5.5 状态、去重与幂等

- 单行族骨架：输入队列 + 输出队列 + `Tick` 排空，一次 `Project` 至多产一条，绝不扣住流末尾最后一行；`Drain` 内 `try/catch` 保证解析永不抛到上层。
- 紧邻重复去重：`设备连接成功` 连续两条只出一条；不做跨轮次的 30 秒强节流，避免丢掉不同任务轮次里的同名提示。
- 通知块不做面板去重（它本身不上屏），原文逐行进归档；`node` 视图可回看。
- 心跳三档（60s / 300s / 600s，最多 6 条）与 `⋯ 日志中断`（空档 ≥ 5 分钟）由 `Tick` 补；`NoteOwnLine` 按**收到的任何原始行**更新活跃基准（框架 DEBUG 行虽被丢弃，仍证明脚本在写日志）。复用 `ExternalLogProjector.Duration(long)`。
- 幂等：`LooksCompact` 命中直接 `Pass`；`Reset()` 清空队列、去重缓存、折叠窗口与计时状态。
- 多通道状态按实例持有，不串台。

## 6. 改动清单

仓库内：

| 文件 | 改动 |
|---|---|
| `Models/MaaBbbLogAdapter.cs` | **新增**：`maabbb` 第四族适配器，实现 `IExternalLogAdapter`（不实现 `IExternalLogLabelAware`） |
| `Models/ExternalLogGrammar.cs` | 追加独立静态类 `MaaBbbGrammar` |
| `Models/ExternalLogAdapter.cs` | 加 `MaaBbbId`、三类显式信号与按日志文件名分流；`DetectByContent` **不**加分支 |
| `Yomori.Agent.csproj` | `<AgentVersion>` `2.1.4 → 2.1.5` |
| `docs/external-log-adapter-guide.md` | 新增 MAA_bbb 参考实现条目，修订 §12 表格（MaaFW 内核族复用范围） |
| `docs/live-script-logs.md` | 补 `maabbb` 条目、默认 `gui.log` 与 `maafw.log` 分流、显式线索说明 |

不改：`ExternalLogProjector`（投影逻辑与 `MaafwDetails`）、`ExternalLogFilter`、`RdpModels` / `RdpLiveLog`（协议仍为 1）、`Services/ExternalLogTail.cs`（分派层与标签装载）、桥接层、`Views/RdpChannelPage.xaml(.cs)`、`MaaEndLogAdapter.cs`、其它适配器与预设。

仓库外：本计划书、`_smoke/MaaBbbAdapterCheck.cs`、`Smoke.csproj` 补 2 条 `<Compile Include>`、`Program.cs` 注册检查。

## 7. 冒烟判据（`_smoke/MaaBbbAdapterCheck.cs`，内联样本）

十二组：识别（三类显式线索 + 未登记脚本 + 内容探针不劫持 + `MFW.exe` / `gui.log` 单独不构成信号 + maafw.log 分流复用）、兜底等价、形状（无完整日期 / 级别文字 / 重复时间 / 分隔符）、字段（`Compact` / `SourceTime` / `NodeText` / `Level` 借用）、必出（ERROR / WARNING / 关键字 / 任务边界）、清洗（路径压缩 / `[INFO] ` 前缀剥离 / 框架噪声零输出）、通知块（面板不上屏 + 原文进归档）、紧邻去重、fail-open、幂等（含三空格缩进与原始行不误判）、状态隔离、心跳与压缩率。

辅助方法一律 `Bbb*` 前缀（`BbbFeed` / `BbbCountOf` / `BbbVisible`），避免与 `partial class Program` 里其它检查的同名方法冲突。样本内联，不依赖运行时绝对路径。

## 8. 验收判据

1. 面板输出每条一行，不含脚本名、级别文字、完整日期、重复时间、纯分隔符。
2. ERROR / WARNING 与关键字命中全部保留；`Level` 借用正确。
3. 未识别脚本逐行输出与改造前一致，差异数为 0；其它 MFW 项目不被内容探针劫持。
4. `raw` 视图逐行等于原始日志；归档写原始行；通知块原文进归档；`node` 视图保留业务行。
5. 远程通道新旧主控 / 代理混跑不崩，`RdpLiveLogProtocol.Current` 保持 1。
6. 主控 `build`、代理 `publish`、冒烟全绿；`Smoke.exe` mtime 更新；`<AgentVersion>` 已 +1。
7. `gui.log` 460 行样本面板输出明显少于输入（目标 ≤25%，保留全部任务边界与业务提示）。

## 9. 待裁定项（括号内为主推值，不反对即按主推执行）

1. **主线**：`gui.log` 新写第四族 + `maafw.log` 复用第三期内核族（**主推**）／只做 `gui.log`。
2. **通知块**：面板不上屏、原文进归档（**主推**）／整块丢弃。
3. **心跳**：保留三档心跳 + 日志中断（**主推**）／不做。
4. **归档与视图**：不变（主推）。
5. **提交**：自测完成后汇报，等待指示才提交（主推）。

## 附录 A 统计命令

```
python <skill>/scripts/profile_log.py "D:\Program Files\bh\MAA_bbb（修改完成_1023_0301）\debug\gui.log.2026-11-06" --top 20
# 结果为 100% 续行/其它；补充统计按下列正则复算（见 §2.3 / §2.4 / §2.6）
#   PyLine:            ^\[yyyy-MM-dd HH:mm:ss,mmm\]\[LEVEL\]\[file\]\[Lnn\]\[fn\] \| body$
#   NoticeBlockLine:   ^\[HH:mm:ss\]\[信息|警报\]body$
#   MaaFW KernelLine:  ^\[yyyy-MM-dd HH:mm:ss.mmm\]\[TRC|DBG|INF|WRN|ERR\]…
```

## 附录 B 代码锚点

| 位置 | 事实 |
|---|---|
| `Presets/launch_presets.json` → `projects[id=maabbb]` | `frontend: mfw`，无项目级 `log` 段 |
| `Presets/launch_presets.json` → `frontends[id=mfw].log` | `debug` + `gui.log`，`keywords: ["任务出错","ERROR"]` |
| `Services/ScriptRunner.cs::StartExternalLogTail` | 组装 hint（PresetId / EntryName / LogPath / LogPattern） |
| `Models/ExternalLogAdapter.cs` | 接口 / Hint / 注册表白名单 / 内容探针 |
| `Services/ExternalLogTail.cs::AddLine` / `Tick` | 已适配分支分派、队列排空、`EffectiveKeywords` |
| `Models/ExternalLogProjector.cs`（顶部） | `ExternalLogProjection.CompactLine`、`Duration` |
| `Models/ExternalLogFilter.cs::Classify` | Python `[INFO]` 命中 Info；中文 `[信息]` 得 Unknown |
| `_smoke/Smoke.csproj` / `Program.cs` | 显式 Compile 列表与检查注册 |
