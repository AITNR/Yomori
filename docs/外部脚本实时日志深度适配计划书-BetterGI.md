# 外部脚本实时日志「逐脚本深度适配」计划书 · 第二期：BetterGI（更好的原神）

文档版本：2026-11-10
适用工程：`repo/winui3/src/Yomori.App`、`repo/winui3/src/Yomori.Agent`、`整合/_smoke/`
首个适配脚本：March7th（`m7a`，提交 `2d65404`）；本期目标：`bgi`
样本：`C:\Program Files\BetterGI\log\better-genshin-impact20261110.log`（BetterGI 0.66.0）
状态：**待确认，尚未修改任何代码**。确认 §12 待裁定项后进入编码。

## 0. 必要条件与边界（先读）

1. 深度适配**只作用于实时显示**。归档、`raw` 原文视图保持原始行；`node` 视图保留全部业务行。
2. 未识别脚本必须**逐行等价**地退回原有粗略链路（`ExternalLogFilter.Parse` → `ExternalLogProjector`），该分支的语句顺序与逻辑不得改动。
3. 适配器位于 `Models/` 层，纯逻辑、无文件 IO、**不得出现 `Microsoft.UI.Xaml` 任何类型**；状态按适配器实例持有，多通道不串台；`Reset()` 清空全部状态。
4. 解析永不抛异常；不认识的行返回 `ExternalLogProjection.Pass` 原样放行（fail-open）；关键字命中、WARNING、ERROR 绝不因降噪被吞。
5. 输出必须**幂等**：已精简文本再投一次不再加工（主控端会对老代理的行再投一次）。
6. 复用 `ExternalLogProjection.CompactLine(panel, node, kind, sourceTime)`：`node` 传原始行，`sourceTime` 传脚本行自带的 `HH:mm:ss`。
7. 改了代理链接复用的 `Models/` 之后，必须给 `Yomori.Agent.csproj` 的 `<AgentVersion>` +1（当前 `2.1.1` → `2.1.2`）。
8. 双端一致性：`RdpLiveLog` **不新增字段**，`RdpLiveLogProtocol.Current` 保持 1；老端忽略未知字段。
9. 按用户约定：实现类需求先提交计划书；改完先自测（编译 + 冒烟）再汇报；等待指示后才提交。

非目标：不改脚本自身日志内容、不改 Yomori 归档格式、不新增通知、不改变任务完成判定与清理名单、不改动其它脚本的既有行为、不改动 MaaFramework 投影器。

## 1. 现状与问题

### 1.1 现有链路

脚本日志文件 → `ExternalLogTail` 逐行读 → `ExternalLogFilter.Parse`（规整、级别、关键字）→ `raw` 视图原样返回 / 注册表识别 → 命中走逐脚本适配器，未命中走 `ExternalLogProjector`（MaaFW 投影或 `Pass`）→ `ScriptRunner` 发 `TaskExternalLogLine` → 归档与 `RdpLiveLog` 上屏 → `RdpLogRow` 单行或双行模板。完整契约见 `repo/winui3/docs/external-log-adapter-guide.md` §2、§3。

### 1.2 BetterGI 的日志形态：三行一组

真实片段（`20261110.log`，11:54:39）：

```
[11:54:39.123] [INF] [Primary:S2:P70396:T1794282807689] BetterGenshinImpact.Service.ScriptService
→ 开始执行JS脚本: "自动使用兑换码"

```

- **头行**：`[HH:mm:ss.fff] [LVL] [Primary:S…:P…:T…] BetterGenshinImpact.<模块类全名>`。只有元数据，没有消息体。
- **正文行**：紧随其后，一条日志 1 行（绝大多数）或多行（异常堆栈，实测最多 12 行）。
- **空行**：组分隔符。

`ExternalLogTail.AddLine` 在 `ExternalLogFilter.Parse` 之后有 `if (line.Text.Length == 0) { return; }`，**空行不会进入适配器**。因此适配器实际看到的流是「头行 / 正文行 / 头行 / 正文行 …」，必须用头行作为组边界，不能依赖空行。

与 March7th 的三点根本差异：

| 维度 | March7th | BetterGI |
|---|---|---|
| 时间 / 级别 / 正文 | 同一行 `yyyy-MM-dd HH:mm:ss,mmm \| LEVEL \| 正文` | 头行与正文分离成两行 |
| 级别来源 | 输出行自带，输出行的 `Classify` 即为真实级别 | 在头行上，正文行 `Classify` 恒为 `Unknown` |
| 结构行 | ASCII 框线 `+---+` / `\| 标题 \|` / `--- 完成 ---` | `→` 引导的任务边界行 + `------------------------------` 分隔 |

`Models/ExternalLogGrammar.cs` 的 `ForeignLine` 正则已经把 BetterGI 头行登记为「外族行」（注释记录 `zdh` 混合日志里有 4,227 行这类"只有类名、没有消息体"的行）。这一形状在既有 MaaFW 投影链路里本就被当作噪声原样放行；本期要把它变成语义来源。

### 1.3 实测统计

主样本固定取 2026-11-10 13:16 前的 **9,726 行前缀**：BetterGI 任务运行中文件持续追加（本次调研期间从 9,726 行增长到 10,233 行），取固定前缀保证数字可复算。另取 11-08、11-09、10-21 三份做交叉验证。

主样本形状分布：

| 行形状 | 行数 | 占比 |
|---|---:|---:|
| 元数据头行 `[HH:mm:ss.fff] [LVL] [Primary:…] BetterGenshinImpact.…` | 3,242 | 33.3% |
| 正文行 | 3,242 | 33.3% |
| 空行（组分隔） | 3,242 | 33.3% |

级别分布（头行）：`INF 2,453`（75.6%）/ `DBG 745`（23.0%）/ `WRN 28`（0.9%）/ `ERR 16`（0.5%）。

模块分布（头行，共 15 种）：

| 次数 | 模块 |
|---:|---|
| 2,717 (83.8%) | `BetterGenshinImpact.GameTask.Common.TaskControl` |
| 311 | `BetterGenshinImpact.Core.Script.Dependence.Log` |
| 111 | `BetterGenshinImpact.GameTask.AutoPick.AutoPickTrigger` |
| 59 | `BetterGenshinImpact.Service.ScriptService` |
| 13 | `BetterGenshinImpact.GameTask.TaskRunner` |
| 11 | `BetterGenshinImpact.ViewModel.Pages.OneDragonFlowViewModel` |
| 6 | `BetterGenshinImpact.Core.Recognition.ONNX.BgiOnnxFactory` |
| 其余 8 种 | 各 ≤ 3（`MaskWindow` / `ChooseFOptionTask` / `InstanceService` / `MainWindow` 等） |

高频正文（数字归一后，取前 20）：

| 次数 | 正文 |
|---:|---|
| 474 / 451 / 439 / 18 | `"茜特菈莉"` / `"爱可菲"` / `"夜兰"` / `"丝柯克"` `点按元素战技，cd:N.N 秒`（合计 **1,382**，占正文 42.6%） |
| 255 | `到达路径点附近` |
| 209 + 39 | `粗略接近途经点，位置("N.N","N.N")` / `位置("-N.N","N.N")` |
| 143 | `打开编队界面检查战斗是否结束` |
| 134 | `派蒙头像可见，提前跳出战斗结束检查` |
| 43 / 42 | `交互或拾取："霜仙花"` / `传送完成` |
| 38 / 38 | `Fetching: "Rect { X = N, …` / `Using coord: N N` |
| 29 | `识别到的队伍角色:"丝柯克,爱可菲,…"` |
| 27 | `------------------------------` |
| 26 / 24 | `匹配到战斗脚本："…"` / `执行 "自动战斗"` |

任务边界行（`ScriptService` / `TaskRunner` / `OneDragonFlowViewModel`，实测原文）：

- `→ "任务启动！"` / `→ "任务结束"`
- `配置组 "兑换码" 加载完成，共1个脚本，开始执行` / `配置组 "兑换码" 执行结束`
- `→ 开始执行JS脚本: "自动使用兑换码"` / `→ 开始执行地图追踪任务: "01-霜仙花-永凝冻土下方-5个.json"`
- `→ 脚本执行结束: "自动使用兑换码", 耗时: 0分1.500秒`
- `一条龙任务执行: 1/8` / `配置组任务执行: 1/4`

多行正文组：主样本 0 组；`20261109.log` 有 23 组（6 / 9 / 12 行，均为 `UnHandle Exception` / `System.Exception:` / `at …` 堆栈），`20261108.log` 有 7 组。适配器必须处理，且 ERR 级堆栈必须完整保留。

压缩估算（按 §3 规则对三份样本模拟，脚本口径见附录 A）：

| 样本 | 原始行数 | 日志组数 | 估算上屏行数 | 压缩率 |
|---|---:|---:|---:|---:|
| 20261110（固定前缀） | 9,726 | 3,242 | ≈ 311 | 96.8% |
| 20261109 | 7,375 | 2,414 | ≈ 519 | 93.0% |
| 20261108 | 12,720 | 4,227 | ≈ 566 | 95.6% |

分类构成（20261110 固定前缀）：丢分隔符 28、丢启动期噪声 38、任务边界 52、ERR/WRN 43、**过程行 2,898（86%）**、普通业务 311。

### 1.4 问题定性

1. 一条日志被拆成两行上屏：头行在界面上是「时间 + 脚本名 + 级别 + 一长串类名」，正文另起一行；类名在窄栏折行，实际一条日志占 3～4 行。
2. 过程行占 86%（路径点、战技 cd、编队检查），把任务边界与错误淹没。一天一万行里真正需要看的只有任务开始/结束、结果、异常、告警与少量业务提示。
3. 空行占三分之一，在粗略链路里被丢弃，不构成上屏噪声，但说明文件形态必须按「组」理解。
4. **级别错配**：级别在头行、正文在下一行。跨行合成后输出行的 `Classify` 恒为 `Unknown`，会同时影响「只看错误」筛选器与 TRACE/DEBUG 归档闸（详见 §4.3）。这是本期与 March7th 首期最大的不同，也是唯一需要动分派层的理由。

## 2. 目标与非目标

目标：

1. 面板档每条日志占一行，形如 `HH:mm:ss  语义正文`；不出现脚本名、级别文字、重复时间、纯分隔符。
2. 任务边界、结果、异常、告警可读；高频过程行按窗口折叠，不淹没主线。
3. 未识别脚本逐行等价；归档与 `raw` 视图保留原始行；`node` 视图保留业务行。
4. 远程通道新旧主控/代理混跑不崩、不丢行；主控编译、代理发布、冒烟全绿。

非目标见 §0。

## 3. 深度适配后的日志形式（本期交付形态）

### 3.1 形态规范

沿用 `external-log-adapter-guide.md` §6.3 的符号与 `ExternalLogKind` 映射：`▶` 任务开始 / `✔` 完成 / `▸` 子步骤 / `✗` 错误 / `⚠` 告警 / `⋯` 折叠汇总 / 两空格缩进普通正文。`SourceTime` 取头行的 `HH:mm:ss`（丢弃毫秒）；`NodeText` 传正文行原文（形态见 §12 待裁定 ②）。

### 3.2 前后对照

改造前（界面渲染形态，取自 11:54:31–11:54:43 真实片段；每条两行，头行的类名在窄栏折行）：

```
11:54:39  BetterGI.exe  信息
[11:54:39.123] [INF] [Primary:S2:P70396:T1794282807689] BetterGenshinImpact.Service.ScriptService
11:54:39  BetterGI.exe  信息
→ 开始执行JS脚本: "自动使用兑换码"
```

改造后（按 §3.3 规则复算）：

```
11:54:31  ▶ 一条龙任务执行 1/8
11:54:39  ▸ 配置组「兑换码」加载完成，共 1 个脚本
11:54:39  ▶ 开始执行 JS 脚本：自动使用兑换码
11:54:40  ✔ 脚本执行结束：自动使用兑换码（0分1.500秒）
11:54:41  ✔ 配置组「兑换码」执行结束
11:54:43  ⚠ 获取版本号失败，请在调度器中右键本脚本 -> 修改通用设置 -> JS HTTP权限-> 禁用改为启用
11:54:43  ▸ 配置组「日常」加载完成，共 1 个脚本
11:54:43  ▶ 开始执行 JS 脚本：(对话+成就)全自动蒙德地区每日委托
12:14:40  ✔ 脚本执行结束：(对话+成就)全自动蒙德地区每日委托（19分56.850秒）
```

异常、告警与过程折叠的实际形态（取自同日相邻片段）：

```
11:56:01  ✗ 获取委托目标坐标时出错: "Unexpected end of JSON input"
12:08:52  ⚠ 疑似卡死，尝试脱离...
12:23:11  ✗ 卡死脱困超时！
13:16:52  ⋯ 路径追踪 ×86（最近：交互或拾取："幽光萤石"）
```

规则只做「剥 `→ ` 前缀、去引号、路径压缩、保留耗时」，不把中文硬翻译成另一套措辞，避免超范围。

### 3.3 行形状 → 输出规则表

每条规则均指向 §1.3 的实测行。

| 输入形状 | 输出 | Kind |
|---|---|---|
| 头行 `[HH:mm:ss.fff] [LVL] [Primary:…] BetterGenshinImpact.…` | 不单独上屏；缓存 `hms` / `lvl` / `mod` 供紧随的正文行使用 | — |
| `→ "任务启动！"`、`一条龙任务执行: N/M`、`配置组 "X" 加载完成…`、`→ 开始执行JS脚本: "X"`、`→ 开始执行地图追踪任务: "X"` | `▶ <清洗后的任务名>` | `TaskStart` |
| `→ "任务结束"`、`→ 脚本执行结束: "X", 耗时: …`、`配置组 "X" 执行结束` | `✔ <清洗后的任务名>（耗时）` | `TaskDone` |
| `配置组任务执行: N/M` | `▸ 配置组任务执行 N/M` | `Node` |
| 正文属 `ERR` 组 | `✗ <正文>`（**必出**，不参与去重与节流） | `TaskFail` |
| 正文属 `WRN` 组 | `⚠ <正文>`（**必出**） | `Warn` |
| 正文属 `INF` 业务行 | `  <正文>` | `Notice` |
| 正文属 `DBG` 业务行 | 按 §3.4 折叠（绝大多数为过程噪声） | `Heartbeat` |
| `------------------------------`、`==== 不影响脚本正常运行 ====` | 丢弃 | — |
| `[ONNX]…`、`[GpuAuto]…`、`已加载默认背景图片`、`主窗体实例化`、`实例 IPC v2 已启动`、`更好的原神 "0.66.0"`、`遮罩窗口已启动…`、`启用一条龙配置`、`启用任务总数量: N`、`启用一条龙任务的数量: N`、`启用配置组任务的数量: N`、`正在加载步骤处理器…`、`发现 N 个步骤处理器文件`、`注册步骤处理器: "…"`、`创建了类型为 "Paddle" 的 OCR服务` | 丢弃（一次性启动期噪声，guide §11 结论） | — |
| §3.4 清单内的高频过程行 | 每类首条出，窗口内累计，`Tick` 补 `⋯ <类名> ×N（最近：…）` | `Heartbeat` |
| 多行正文组（异常堆栈，实测 6/9/12 行） | 首行按级别出 `✗/⚠/  <首行>`；后续行按 §12 ④ 处理 | 同首行 |
| 不认识的行**且**当前无 pending 头 | `Pass` 原样放行 | — |

### 3.4 正文清洗与降噪规则

1. **路径压缩**：Windows 绝对路径压成文件名（与 `March7thGrammar.WinPath` 同源，正则独立定义在 `BetterGIGrammar`）。实测 `ReadTextSync 异常: "Could not find file 'C:\Program Files\BetterGI\User\JsScript\…'` 这类 ERR 正文折三行，必须压。
2. **任务名清洗**：剥 `→ ` 前缀；去掉包裹任务名的双引号；`耗时: N分N.N秒` 保留在括号内；`配置组 "X"` → `配置组「X」`。
3. **2 秒内同文去重**：只作用于 INF/DBG 普通正文；结构行、ERR/WRN 不受影响。
4. **过程行 30 秒窗口折叠**：按正文前缀归类的清单 —— `点按元素战技` / `到达路径点附近` / `粗略接近途经点` / `精确接近目标点` / `打开编队界面检查战斗是否结束` / `派蒙头像可见` / `Fetching:` / `Using coord:` / `OCR结果:` / `解除VK_` / `动作：` / `识别到的队伍角色` / `匹配到战斗脚本` / `执行 "自动战斗"` / `传送完成` / `交互或拾取` / `识别到战斗结束` / `战斗超时结束` / `点击候选列表` / `切换到区域` / `区域选择动画等待` / `检测委托N的完成状态` / `视角转动到目标角度超时` / `记录恢复点位` / `已到达上次点位` / `疑似卡死` / `卡死脱离结束` / `切换盾、回血角色` / `使用元素爆发` / `开始传送：` / `使用新方法获取角色编号位置失败` 等。每类独立计数，窗口到期由 `Tick` 补一条汇总；首条原文照常出，保证「现在在做什么」不丢。
5. **ERR/WRN 不参与任何去重与节流**；关键字命中行由分派层强制放行（冲突处理见 §4.3）。
6. **状态值同值去重**（如 `识别到的队伍角色:"…"` 重复 29 次）并入过程行折叠，不单列规则。

### 3.5 跨行组状态机（本期核心）

```
Project(头行)   → 若上一组尚未收尾则先收尾；缓存 hms/lvl/mod；返回 Drop（见 §4.3）
Project(正文行) → 若有 pending 头：合成一条输出（NodeText = 正文行原文，
                   SourceTime = 头行 hms，Level = 头行级别）
                   若该组已输出过主行：ERR/WRN 逐行补出，其余折叠成一行摘要
                 若无 pending 头：Pass（fail-open）
Tick(now)       → 超时仍未等到正文的头行：把头行原文 Pass 出去，绝不静默丢行；
                   到期的节流窗口补汇总行
Reset()         → 清空 pending 头、输入/输出队列、节流窗口、去重缓存、已完成组状态
```

- 空行在采集层已被过滤，**组边界只认「下一条头行」**，不依赖空行。
- 采用输入队列 + 输出队列 + `Tick` 排空，一次 `Project` 可能产出两条（先收尾上一组、再出自己），绝不扣住流末尾最后一行。
- 幂等：开头用 `BetterGIGrammar.LooksCompact(raw)` 判定，命中直接 `Pass`；判定必须**排除 BetterGI 头行形状**，避免把 `[11:54:39.123] …` 误判成已精简文本。
- 结构行（头行）永远不能被当作续行合并；`→` 引导的正文也不是续行。

## 4. 架构：识别 → 分发 → 兜底

### 4.1 三层职责

复用 guide §2.1：注册表负责「是谁」，适配器负责「这一行在这个脚本里是什么意思」，采集端负责把结果落成 `ExternalLogLine`。本期不改层次。

### 4.2 识别优先级（`ExternalLogAdapterRegistry` 白名单新增 `bgi`）

| 优先级 | 信号 | 实测依据 |
|---|---|---|
| 1 | `PresetId` 的 `:` 前段 = `bgi` | `Presets/launch_presets.json` → `projects[id=bgi]`（命令 `oneDragon` / `start` / `groups`） |
| 2 | `EntryName` = `BetterGI.exe` | 同上 `entries` |
| 3 | `LogPath` 含 `BetterGI\log`（或末段 `log`）+ `LogPattern` = `better-genshin-impact*.log` | 同上 `log.dirs` / `log.pattern` |
| 4 | 前 32 行内容探针：≥ 2 条 `BetterGIGrammar.HeaderLine` 且模块名含 `BetterGenshinImpact.`、≥ 1 条非头行正文，且无外族标记 | 11-10 头 32 行全是启动期日志 |
| 5 | 以上都不成立 | 返回 `null`，粗略兜底 |

内容探针排除标记：`!!!OnEventNotify!!!` / `[msg=` / `MaaNS::` / `][INF][Px` / March7th 标准行 / ASCII 框线。**注意**：`ExternalLogGrammar.ForeignLine` 与 BetterGI 头行同形，不能拿它当排除项；否则会把本族全部否掉。探针只做加法，文件刚建立时不提前否定，切换前的行不回溯改写。

### 4.3 分派层的冲突与最小扩展（本期唯一需改 `ExternalLogTail.AddLine` 之处）

由「级别在头行、正文在下一行」引出两个必须处理的问题：

**问题 1 · 级别字段错配。** `AddLine` 里 `line = ExternalLogFilter.Parse(raw, …)` 解析的是**当前行**；适配器在正文行才输出，于是 `ExternalLogLine.Level` 恒为 `Unknown`。后果有二：

- 界面级别筛选器 `RdpChannelPage.SyncExternalLogs` 按 `l.Level == "error"` / `"warn"` 过滤，用户选「只看错误」时看不到 BetterGI 的 `✗` 行；
- 归档闸 `ExternalLogFilter.ShouldArchive(line.Level)` 不按真实级别取舍（`DBG` 组的正文行本不该进归档，现状却因 `Unknown` 被保留）。

**问题 2 · 头行的 fail-open 冲突。** 头行 `[WRN]` / `[ERR]` 经 `Classify` 得到 `Warn` / `Error`；若适配器对头行返回 `Drop`，分派层 `!Emit` 分支的强制放行（`line.KeywordHit || line.Level is Warn or Error`）会把这条「只有类名的元数据行」以两行旧形态推上屏。主样本 44 个 ERR/WRN 组会多出 44 条无信息行。

**主推方案 A（§12 待裁定 ①）**：给 `ExternalLogProjection` 追加两个可选字段，均为追加式、默认空，不影响任何既有静态工厂，也不改桥协议：

```csharp
public ExternalLogLevel? Level { get; private init; }   // 适配器从头文件带来的真实级别
public bool MetaOnly { get; private init; }             // 结构/元数据行：语义已并入后续业务行
```

`CompactLine` 增加可选参数；`ExternalLogTail.AddLine` **已适配分支**两处调整：

- `Level = adapted.Level ?? line.Level`；
- `!Emit` 的强制放行条件改为 `if ((line.KeywordHit || Warn/Error) && !adapted.MetaOnly)` —— 关键字命中的头行仍然放行，保证用户配置的关键字绝不丢。

**未适配分支（`_adapter is null`）一个字符不改**；`RdpLiveLog` / `RdpLiveLogProtocol.Current` 不变；桥接层与界面不变。

**备选方案 B（不改分派层）**：头行一律 `Pass` 原样放行、正文行照常输出。代价：每个 ERR/WRN 组多一条旧形态元数据行，且「只看错误」筛选器仍不认正文里的 `✗`，归档闸仍按 `Unknown` 处理。

### 4.4 粗略兜底的等价性

`_adapter is null` 时按 guide §3.2 第 4 步原封不动执行 `_projector.Project(raw)`；本期只在注册表里**增加**一个白名单条目，未登记脚本的返回仍是 `null`，逐行等价。

### 4.5 兼容矩阵（远程通道）

| 代理 | 主控 | 结果 |
|---|---|---|
| 新 | 新 | 深度适配单行形态 |
| 旧 | 新 | 老行无 `Compact` → 两行旧形态，不崩 |
| 新 | 旧 | 老主控忽略 `Compact` → 两行旧形态，不崩 |
| 旧 | 旧 | 现状 |

`RdpLiveLog` 本期无新增字段，`RdpLiveLogProtocol.Current` 保持 1，兼容矩阵与首期一致。

## 5. 数据契约改动

| 位置 | 改动 | 影响面 |
|---|---|---|
| `Models/ExternalLogProjector.cs` | `ExternalLogProjection` 追加 `ExternalLogLevel? Level`、`bool MetaOnly`；`CompactLine` 追加可选参数 | 仅已适配分支读取；`Drop` / `Pass` / `New` / `PanelOnly` / `NodeOnly` 默认值不变 |
| `Services/ExternalLogTail.cs::AddLine` | 已适配分支 `Level` 优先取 `adapted.Level`；`!Emit` 强制放行跳过 `MetaOnly` | 未适配分支逐行等价 |
| `Models/ExternalLogAdapter.cs` | 注册表新增 `BetterGIId = "bgi"` 与四类信号、`DetectByContent` 加本族分支 | 白名单加法，未登记仍 `null` |
| `Models/ExternalLogGrammar.cs` | 新增独立静态类 `BetterGIGrammar` | 不动 `ExternalLogGrammar` / `March7thGrammar` |
| `Models/BetterGILogAdapter.cs` | 新增适配器（跨行组状态机） | 新文件，Models 层纯逻辑 |
| `Yomori.Agent.csproj` | `<AgentVersion>` `2.1.1` → `2.1.2` | 代理载荷替换判据 |
| `_smoke/Smoke.csproj` / `Program.cs` | 新增检查文件 + 2 条 `<Compile Include>` + 注册调用 | 冒烟工程 |

`ScriptRunner.StartExternalLogTail` 已组装四类 hint（`PresetId` / `EntryName` / `LogPath` / `LogPattern`），**无需改动**。`RdpModels` / `RdpAgentRunner` / `RdpChannelSession` / `MainViewModel` / `RdpChannelPage` 的 `Compact` / `Kind` / `SourceTime` 透传首期已完成，本期**逐项核对、不修改**。

## 6. 文件级改动清单

**新增**

- `repo/winui3/src/Yomori.App/Models/BetterGILogAdapter.cs`
- `整合/_smoke/BetterGIAdapterCheck.cs`

**修改**

- `repo/winui3/src/Yomori.App/Models/ExternalLogGrammar.cs`（追加 `BetterGIGrammar`）
- `repo/winui3/src/Yomori.App/Models/ExternalLogAdapter.cs`（注册表）
- `repo/winui3/src/Yomori.App/Models/ExternalLogProjector.cs`（两个可选字段）
- `repo/winui3/src/Yomori.App/Services/ExternalLogTail.cs`（已适配分支两处）
- `repo/winui3/src/Yomori.Agent/Yomori.Agent.csproj`（`AgentVersion` +1）
- `整合/_smoke/Smoke.csproj`、`整合/_smoke/Program.cs`
- `repo/winui3/docs/external-log-adapter-guide.md`（补 BetterGI 条目、§11 表格更新、检查清单）
- `repo/winui3/docs/live-script-logs.md`（§73 修正「BetterGI 仍原样显示」类描述）

**仅核对不改**：`ScriptRunner.cs`、`RdpModels.cs`、`RdpAgentRunner.cs`、`RdpChannelSession.cs`、`MainViewModel.cs`、`Views/RdpChannelPage.xaml(.cs)`、`Presets/launch_presets.json`。

## 7. 界面

`RdpLogRow` 的 Compact 分支（置空 `Task` / `Level`、正文 `NoWrap` + `CharacterEllipsis`、元信息行折叠、时间列显示）首期已实现，本期不改。新增冒烟断言确认「非 Compact 行逐像素不变」；不启用 `Foreground` 颜色绑定（null 画笔会导致整行不绘制），语义由符号承载，`Kind` 已端到端透传。

## 8. 风险与对策

1. **内容探针误判**：白名单 + 双条件（≥2 头行 + ≥1 正文）+ 外族排除；`ForeignLine` 同形不作排除项；探针只做加法。
2. **关键字命中的头行被 `MetaOnly` 吞**：强制放行条件保留 `line.KeywordHit` 优先，仅在没有关键字命中时跳过 `MetaOnly`。
3. **多行异常组丢堆栈**：ERR/WRN 组逐行补出；`node` 视图与归档保留原文；`Tick` 收尾保证不扣住最后一行。
4. **空行不可见**：组边界只认头行，不依赖空行；超时未配对头行由 `Tick` 原样放行。
5. **已精简文本被二次加工**：`LooksCompact` 排除头行形状；主控二次投影不再加工。
6. **`<AgentVersion>` 漏改**：列入 §9 检查清单；冒烟只断言标签存在与格式，不写死数值。
7. **冒烟假通过**：不带 `-p:Platform=x64`；确认 `bin\Debug\net8.0-windows\Smoke.exe` 的 mtime 更新。
8. **程序开着 build 失败（pri 锁）**：自测前先完全退出 Yomori；主控 build 必须带 `-p:Platform=x64`。
9. **代理工程编不过**：`Services/` 是链接复用，改完必须单独 `dotnet publish Yomori.Agent.csproj`。

## 9. 验收判据（提交前逐项确认）

1. 面板输出不含脚本名、级别文字、重复时间、纯分隔符；每条日志占一行，窄栏不折行。
2. 任务边界（`▶` / `✔` / `▸`）与结果、耗时可读；`→` 前缀与包裹引号已清洗。
3. ERROR 与 WARNING 全部保留，关键字命中行不被节流吞掉；实测 44 条 ERR/WRN 不因头行 `MetaOnly` 丢失。
4. **级别筛选正确**：`✗` 行在「只看错误」下可见，`⚠` 行在「只看警告」下可见（方案 A 专属判据）。
5. 多行异常堆栈（12 行实测样例）首行必出、后续行不丢；`node` 视图与归档能对上原文。
6. 未识别脚本逐行输出与改造前一致，差异数为 0；粗略链路未改动。
7. `raw` 视图与归档保持原始业务行；`node` 视图保留业务行，仅去纯分隔符。
8. 远程通道新旧主控/代理混跑不崩、不丢行；`RdpLiveLogProtocol.Current` 仍为 1。
9. 非 Compact 行界面逐像素不变；Compact 行不套 `[警告]` / `[错误]` 前缀。
10. 冒烟覆盖十组判据且全绿；`Smoke.exe` mtime 已更新；`<AgentVersion>` 已 +1；两份文档已更新。

## 10. 冒烟断言（新增 `_smoke/BetterGIAdapterCheck.cs`）

复制技能 `assets/AdapterSmokeTemplate.cs`，类为 `internal static partial class Program`，样本**内联**（换机器也能跑），覆盖三行组、任务边界、ERR/WRN、启动期噪声、纯分隔符、多行堆栈、外族标记、幂等形态。十组判据：

1. 识别：四类信号 + 未登记脚本返回 `null` + `null` 线索 + 内容探针正例/反例（含 March7th 与 MaaFW 片段）。
2. 兜底等价：未识别时 `Filter.Parse` + 非 MaaFW 投影逐行一致。
3. 形状：头行不单独上屏、正文合成单行、无 `[INF]` / `[Primary:` / 类名残留、无纯分隔符。
4. 字段：`Compact` / `SourceTime` 为 `HH:mm:ss` / `NodeText` 等于正文行原文 / `Level` 等于头行级别。
5. 必出：ERR/WRN 不受去重与节流；关键字命中行不被 `MetaOnly` 吞。
6. 清洗：绝对路径压文件名；`→` 与引号清洗；启动期噪声零输出；过程行折叠汇总由 `Tick` 补出。
7. fail-open：孤立无 pending 头的行 `Pass`；别的族标记 `Pass`；超时未配对头行由 `Tick` 原样放行。
8. 幂等：`▶ …` / `  …` / `✗ …` 再投一次返回 `Pass`；头行形状不被误判为已精简。
9. 状态隔离：两个实例交替喂不同阶段，阶段名与节流计数不串台；`Reset()` 后状态清空。
10. 压缩率：内联片段输出条数明显少于输入，且任务边界与 ERR/WRN 一条不丢。

判据按源码文字锚点写，不跟实现走；`Skip()` 不算失败；首跑红先检查判据，不为让断言通过而删断言或改恒真。

## 11. 分期

本期一次交付：适配器 + 文法 + 注册表 + 分派层最小扩展 + 冒烟 + 文档 + 版本号。后续脚本（ok-script / 一条龙 / AUTO-MAS）复用同一框架，只需新增适配器与文法，不再动分派层。

## 12. 待裁定（确认后进入编码）

1. **分派层最小扩展**（主推 **方案 A**）：给 `ExternalLogProjection` 追加 `Level` / `MetaOnly` 两个可选字段，修复级别错配（问题 1）与头行 fail-open 冲突（问题 2）；备选 **方案 B**：不改分派层，接受「只看错误」筛选器失效、ERR/WRN 组多 44 条元数据行、归档闸按 `Unknown` 处理。
2. **NodeText 形态**：主推「正文行原文」（头行作为结构行不单独归档，与 March7th 丢 ASCII 框线同类，`node` 视图定义即「仅去纯分隔符」）；备选「头行 + 换行 + 正文行」（归档还原两行，但 `node` 视图会显示两行，且 `ExternalLogText` 前缀只加在首行）。
3. **过程行节流窗口**：主推 30 秒（与 March7th / `ExternalLogProjector.NodeThrottleMs` 一致）；备选 10 秒（更实时但行数更多）。
4. **多行异常组**：主推「首行按级别必出 + `⋯ 后续 N 行（原文见归档）`」；备选「逐行全部上屏」（堆栈完整但面板会被 `at …` 刷屏）。
5. **启动期一次性行**：主推全部丢弃（guide §11 的既有调研结论）；备选保留版本与配置行。
6. **是否保留 `▸ 子步骤`**（`配置组任务执行: N/M` 等）：主推保留，便于看出进度。

---

## 附录 A：实测样本与统计口径

- 主样本：`C:\Program Files\BetterGI\log\better-genshin-impact20261110.log`，BetterGI `0.66.0`，固定前 **9,726 行**快照（任务运行中文件持续追加，取固定前缀保证可复算）。
- 交叉样本：`better-genshin-impact20261109.log`（7,375 行）、`20261108.log`（12,720 行）、`20261021.log`（14,924 行）。
- 多行堆栈样例：`20261109.log` 11:55:08 `UnHandle Exception` 共 12 行。
- 形状统计脚本：`~/.workbuddy/skills/yomori-external-log-adapter/scripts/profile_log.py`（对主样本输出：标准行·方括号级别 3,241 / 空行 3,241 / 续行·其它 3,213 / 横线 27 / 等号 1；级别 `INF 2,453 / DBG 745 / WRN 27 / ERR 16`）。该脚本按「单行」分类，不识别三行组；§1.3 的组级统计由本次补充的按头行配对脚本给出。
- 压缩率模拟：按 §3.3 / §3.4 规则对固定前缀分类，过程行按每类每 30 秒一条汇总估算，输出约 311 / 519 / 566 行；该数字为估算，实现后以冒烟内联片段的实测压缩率为准。
- 预设：`Presets/launch_presets.json` → `projects[id=bgi].log`：`dirs=["log"]`、`pattern="better-genshin-impact*.log"`、`encoding=auto`、`followTail=true`、`keywords=["任务出错","失败"]`、`confidence=measured`、`checkedOn=2026-10-29`。

## 附录 B：既有结论引用

- `repo/winui3/docs/external-log-adapter-guide.md` §10（March7th 参考实现）、§11（待适配脚本表：BetterGI「丢一次性初始化行，任务行原样」）、§12（检查清单）。
- `整合/外部脚本实时日志降噪计划书.md` §3.6：BetterGI 形态 `[INF] 模块名` + 中文，混 `[ONNX]` 初始化与 `[Primary:S…]` 标签。
- `整合/外部脚本实时日志深度适配计划书-March7th.md` §3 / §4 / §12：首个适配器的规则表、识别优先级、待裁定项格式。
- 技能 `references/contracts.md`（精确 API 与构建命令）、`references/march7th-example.md`（规则与已知偏离）、`references/pitfalls.md`（`AgentVersion`、冒烟假通过、fail-open、`strings` 假信号）。
- 长期笔记：Models 层不引 WinUI；改 `Services/` 后必须单独发布代理工程；冒烟不带 `-p:Platform=x64`；程序开着 build 必失败。
