# 外部脚本实时日志「逐脚本深度适配」计划书 · 第一期：March7th Launcher

日期：2026-11-05
范围：`repo/winui3/src/Yomori.App`、`_smoke`
状态：**计划书，未实施**。等待确认后进入编码；按既有约定，改完先编译 + 冒烟，再等指示才提交。

---

## 0. 必要条件与边界（先读）

1. 本次交付只写计划书，不修改任何代码。
2. 深度适配**只作用于实时显示**。Yomori 的外部日志归档（`external_logs\<通道>\<通道>-YYYY-MM-DD.log`）、脚本自己保存的日志、以及「原文」视图一律保持原样，事后排障要能对上原始行。
3. 未识别到已深度适配的脚本时，**必须逐行退回现有的粗略适配链路**（`ExternalLogFilter.Parse` → `ExternalLogProjector`），输出与改造前一致。识别或解析失败不得吞行、不得抛异常。
4. 主控端与代理端共用一套判定逻辑。远程通道的日志由代理读取、过桥回传，两端都要更新并重新部署代理，否则用户看到的是新旧混合形态。
5. 本期只做 `m7a`（March7th Launcher / March7th Assistant 两个入口同属一个项目）。其它脚本的适配沿用本计划书建立的框架，逐个接入，不在此期改动。
6. 现有 `panel / node / raw` 三档视图保留：`raw` 不做精简，`node` 保留全部业务行（仅去掉纯分隔线），`panel` 走本计划书的精简形态。

---

## 1. 现状与问题

### 1.1 现有链路

```
脚本日志文件（ExternalLogTail 逐行读）
  → ExternalLogFilter.Parse       规整 / 级别识别 / 关键字（粗略适配，所有脚本共用）
  → ExternalLogProjector.Project 只对 MaaFramework 内核日志做深度投影；
                          其余脚本一律 Pass（原样放行）
  → ScriptRunner 发 TaskExternalLogLine
  → ① RdpAgentRunner（远程）/ MainViewModel（本地）写归档
    ② RdpLiveLog 过桥或直达 → RdpChannelSession.ExternalLogs
  → RdpChannelPage.xaml 的 DataTemplate：每条渲染成两行
       第 1 行  Time + Task（脚本名）+ Level
       第 2 行  Body（原始日志行）
```

关键代码锚点：

| 位置 | 事实 |
|---|---|
| `Services/ExternalLogTail.cs:561-609` | `AddLine()`：原始行 → `ExternalLogFilter.Parse` → 投影 → `ExternalLogLine`，分派点在此 |
| `Services/ExternalLogFilter.cs:211-233` | 粗略适配的全部内容：去 ANSI、压空白、截断 300 字、按级别字段识别、关键字命中 |
| `Models/ExternalLogProjector.cs:355-364` | 自动判定为 MaaFW 才投影；`false` 时 `Pass` 原样放行 |
| `Models/RdpModels.cs:1008-1017` | `RdpLiveLog`：Time / TaskName / Message / Level / IsAbnormal |
| `Views/RdpChannelPage.xaml:200-213` | 每条日志两行模板：元信息行 + 正文行 |
| `Views/RdpChannelPage.xaml.cs:18-53` | `RdpLogRow`：`unknown` 级别显示「信息」，其余直接显示英文级别 |
| `Services/RdpAgentRunner.cs:359-424` | 远程侧归档 + 过桥队列 |
| `ViewModels/MainViewModel.cs:6693-6743` | 本地侧归档 + 上屏队列 |

### 1.2 截图里多了什么

以 2026-11-05 21:32 的实际画面为例，同一条信息被重复了三遍：

```
21:32:05  March7th Assistant.exe  信息          ← 元信息行：脚本名 + 级别文字
2026-11-05 21:32:05,502 | INFO | 游戏启动：     ← 正文：完整日期时间 + 级别 + 内容
D:\mhy\Star Rail Game\StarRail.exe               ← 路径过长，窄栏里折成两行
21:32:15  March7th Assistant.exe  info
2026-11-05 21:32:15,503 | INFO | 窗口已切换到前台
```

此外，脚本用于宽控制台的三行 ASCII 边框在 360px 窄栏里全部折行，一条「开始运行」变成 5～6 行虚线：

```
------------------------------ 完成 ------------------------------
+-----------------------------
|      开始运行      |
+-----------------------------
```

因此用户看到的是：每条信息占 2～3 行、时间重复两次、级别重复两次、脚本名重复 N 次、分隔符号占掉大半屏。

### 1.3 脚本保存的日志本身并不乱

实测 `C:\Program Files\March7thAssistant_v2.7.0\logs\2026-11-05.log`：正文是中文短句，层级由 ASCII 边框表达，在宽控制台里清晰可读。可读性差的不是脚本日志，而是「元信息行 + 原始正文行」的双层渲染，以及窄栏下的折行。

```
2026-11-05 21:32:05,502 | INFO | 游戏启动：D:\mhy\Star Rail Game\StarRail.exe
2026-11-05 21:32:15,503 | INFO | 窗口已切换到前台
+-------------------------------------------------------------------+
|                              开始运行                               |
+-------------------------------------------------------------------+
--------------------------------------- 完成 ------------------------
```

### 1.4 实测统计（2026-11-05 全天，497 行）

| 行形状 | 行数 | 占比 |
|---|---:|---:|
| 标准行 `yyyy-MM-dd HH:mm:ss,mmm \| LEVEL \| 正文` | 389 | 78.3% |
| 框线 `+---+` | 42 | 8.5% |
| 框内标题 `\|  标题  \|` | 21 | 4.2% |
| 完成分隔线 `--- 完成 ---` | 19 | 3.8% |
| 横线子步骤 `--- 开始刷… ---` | 19 | 3.8% |
| 等号小标题 `==== 标题 ====` | 6 | 1.2% |
| 无时间戳续行 | 1 | 0.2% |

级别分布：`INFO 353 / WARNING 25 / ERROR 11`。
高频正文：`切换到：…`（100+ 行）、`当前界面：…`、`未识别出任何界面…`（13）、`winotify 通知…`（22）、`[config-watch]…`（10）、`开拓力: …` 等状态重复行。
结论：真正需要上屏的是阶段边界、结果、异常，以及少量状态变化；纯分隔线（86 行）与内部机制噪声（30+ 行）可以直接消化，过程类重复行需要节流。

### 1.5 问题的定性

粗略适配解决的是「去哪找日志、按什么编码读、什么级别不要」，没有解决「这一行在这个脚本里是什么意思」。深度适配要补的正是这一层：按脚本文法把原始行解释成阶段 / 步骤 / 结果 / 异常，再交给界面用一行显示。

---

## 2. 目标与非目标

### 2.1 目标（五条硬约束）

1. **不显示脚本名**：单通道页面已经知道在跑什么，元信息行取消。
2. **不显示日志级别文字**：正文的 `| INFO |`、元信息行的「信息 / info」都不出现；级别改由符号与颜色承载，数据里的 `Level` 字段保留，供「全部级别」筛选器与告警着色使用。
3. **只保留一次时间**：去掉正文的 `2026-11-05 21:32:05,502`，每行只留一列 `HH:mm:ss`，取自脚本日志自带时间（与保存的日志对齐，不受跨进程传输延迟影响）。
4. **不出现纯分隔符号**：`+---+`、`---- 完成 ----`、`====…====` 等不单独出行；其中带标题的压成一行语义标题。
5. **简短、高可读**：每条日志占**一行**；长路径压成文件名；噪声行丢弃；同类过程行节流合并；多行消息合并；ERROR / WARNING 与关键字命中行必出。

### 2.2 非目标

- 不改脚本日志的落盘内容，不改 Yomori 归档格式。
- 不改动其它脚本的显示行为（包括已深度投影的 MaaFramework 系）。
- 不新增通知、不改变任务完成判定、不触碰清理名单。
- 本期不引入 March7th 专用心跳（见 §8 风险 R5，列为 P1）。

---

## 3. 深度适配后的日志形式（本期交付形态）

### 3.1 形态规范

每条日志 = **一行两列**：`HH:mm:ss` + 语义正文。没有元信息行，没有正文里的时间与级别，没有分隔线。符号沿用现有 MaaFW 面板档，保证全项目观感一致。

| 语义 | 前缀 | 颜色（用主题画笔，不硬编码） | 数据里的 Kind / Level |
|---|---|---|---|
| 阶段开始 | `▶ ` | 强调色、加粗 | `TaskStart` / Info |
| 阶段完成 | `✔ ` | 次要色 | `TaskDone` / Info |
| 子步骤 / 小节 | `▸ ` | 正文色 | `Node` / Info |
| 普通正文 | 两个空格缩进 | 正文色 | `Notice` / Info |
| 告警 | `⚠ ` | 橙色 | `Warn` / Warn |
| 错误 | `✗ ` | 红色 | `TaskFail` / Error |
| 空档 / 节流累计 | `⋯ ` | 弱化色 | `Heartbeat` / Info |

时间列宽度固定、右对齐感；正文超长时按当前栏宽截断并留 `…`，**不折成两行**（需要全文时切到「原文」视图）。`Level` 字段只用于筛选与着色，不写成文字。

### 3.2 前后对照（21:31:57 – 21:33:07 真实片段）

**改造前（当前界面实际观感，节选）**

```
21:31:57  March7th Assistant.exe  信息
2026-11-05 21:31:57,209 | INFO | GitHub 发现新版本: v2026.10.31
21:32:05  March7th Assistant.exe  信息
+--------------------------------------------------------------------------
|                            开始检测更新                                 |
+--------------------------------------------------------------------------
21:32:05  March7th Assistant.exe  信息
winotify 通知发送完成
------------------------------ 完成 ---------------------------------------
21:32:05  March7th Assistant.exe  信息
+------------------------------
|            开始运行          |
+------------------------------
21:32:05  March7th Assistant.exe  info
2026-11-05 21:32:05,502 | INFO | 游戏启动：D:\mhy\Star Rail Game
\StarRail.exe
21:32:15  March7th Assistant.exe  info
2026-11-05 21:32:15,503 | INFO | 窗口已切换到前台
```

**改造后（深度适配，同一片段）**

```
21:31:57  ▶ 检测更新
21:32:05    发现新版本 v2026.10.31
21:32:05  ✔ 完成：检测更新
21:32:05  ▶ 开始运行
21:32:05    启动游戏 StarRail.exe
21:32:15    窗口已切换到前台
21:32:48  ✔ 完成：开始运行
21:32:48  ▶ 获取最新兑换码
21:32:48    没有找到有效兑换码
21:32:48  ✔ 完成：获取最新兑换码
21:32:48  ▶ 开始获取培养目标
21:32:49    切换到：手机菜单
21:32:54    切换到：星际和平指南-生存索引
21:32:58    识别到副本：侵蚀隧洞·密伶之径
21:33:07    培养目标：侵蚀隧洞(密伶之径/霜风之径)、饰品提取(浴火钢心)
```

含告警与错误的片段：

```
21:32:15  ⚠ 未识别出界面，按 ESC 重试
21:36:42  ⚠ 背包已满且无可分解的低星遗器，停止任务
21:36:50  ✗ 副本未正常运行，重试 1/3
21:37:34  ▸ 准备分解四星及以下遗器
21:38:00  ■ 停止运行
```

对比结果：原片段 20+ 显示行 → 12 行；时间、级别、脚本名各出现 1 次 / 0 次 / 0 次；无 `---` 与 `+++` 符号；每条信息占一行。全天 497 行原始日志预计压缩到 180～220 行以内（其中 `切换到 / 当前界面` 类按节流合并，噪声行丢弃）。

### 3.3 行形状 → 输出规则表

| # | 原始形状 | 输出 | 说明 |
|---|---|---|---|
| 1 | `+---+` 框上/下边 | 丢 | 只作为「框内标题」的上下文 |
| 2 | `\|  标题  \|` | `▶ 标题` | 三行边框压成一行；`停止运行` 用 `■` |
| 3 | `---- 完成 ----` | `✔ 完成：当前阶段名` | 阶段名取最近一次框内标题；详见 §12 待裁定 1 |
| 4 | `==== 标题 ====` | `▸ 标题` | 小节 |
| 5 | `---- 开始刷 X，总计1轮，每轮包含6次 ----` | `▸ 刷 X（1轮×6次）` | 去掉全部横线，参数压成括号短句 |
| 6 | `yyyy-MM-dd HH:mm:ss,mmm \| INFO \| 正文` | `  正文` | 剥日期、毫秒、`\| INFO \|`；正文走清洗 |
| 7 | 同上，`WARNING` | `⚠ 正文` | 级别不写文字 |
| 8 | 同上，`ERROR` | `✗ 正文` | 必出，不参与任何节流 |
| 9 | 无时间戳续行 | 并入上一行 | 例：`培养目标真珠的待刷副本:` + 后续两行 → 一行 |
| 10 | 纯空行 | 丢 | — |

### 3.4 正文清洗与降噪规则

| 规则 | 输入 → 输出 | 依据 |
|---|---|---|
| 路径压缩 | `游戏启动：D:\mhy\Star Rail Game\StarRail.exe` → `启动游戏 StarRail.exe` | 窄栏里折 2～3 行 |
| 版本号去重 | `GitHub 发现新版本: v2026.10.31`（一次运行多条）→ 只出首条 `发现新版本 v2026.10.31` | 实测重复 |
| 通知机制噪声 | `准备发送 winotify 通知…` / `winotify 通知发送完成` → 丢 | 22 行，无用户价值 |
| 配置机制噪声 | `[config-watch]…` / `[config-save]…` → 丢 | 10 行，内部机制 |
| 界面状态节流 | `切换到：…` / `当前界面：…` 同类：30s 窗口内只出首条与状态变化，窗口结束补 `⋯ 界面切换 ×8（最近：地图）` | 100+ 行，占全天四分之一 |
| 告警折叠 | 连续同一 `未识别出任何界面…` → 首条 `⚠ 未识别出界面，按 ESC 重试`，后续累计 `⚠ 未识别出界面 ×3` | 13 行 |
| 状态值去重 | 同一 `开拓力: 300/300` 重复 → 只出首条；数值变化才出 | 实测 |
| 连续重复行 | 2 秒内完全相同的正文 → 只出首条 | 双线程重复打印 |
| 强制放行 | `KeywordHit = true` 或 `Level = Error` → 不受任何丢弃 / 节流影响 | 既有 fail-open 纪律 |

所有丢弃只影响 `panel` 档；`node` 档保留全部业务行（仅去掉纯分隔线），`raw` 档为原始行。

### 3.5 与既有 MaaFW 面板档的一致性

现有投影器已经用 `▶ / ✔ / ✘ / ▸ / ⚠ / ⋯` 表达任务边界与心跳（见 `Models/ExternalLogProjector.cs:488-696`）。March7th 适配复用同一套符号和 `ExternalLogKind` 枚举，不新增一套视觉语言；差异只在「时间列由 UI 提供、正文不带时间与级别」。

---

## 4. 架构：识别 → 分发 → 兜底

### 4.1 三层职责

| 层 | 位置 | 职责 |
|---|---|---|
| 适配器接口与注册表 | `Models/ExternalLogAdapter.cs`（新增） | 声明 `IExternalLogAdapter`、识别输入 `ExternalLogAdapterHint`、注册表 `ExternalLogAdapterRegistry`；纯逻辑、无文件 IO、无 WinUI 依赖 |
| 脚本适配器 | `Models/March7thLogAdapter.cs`（新增） | March7th 文法（正则、噪声、节流、阶段状态）；状态按 tail 实例持有，支持 `Reset()` |
| 分派点 | `Services/ExternalLogTail.cs::AddLine()` | 读到的每一行先问注册表；命中走适配器，未命中走**原样**的粗略链路 |

接口形状（示意）：

```csharp
public interface IExternalLogAdapter
{
    string Id { get; }
    ExternalLogProjection Project(string rawLine, long nowMs);
    ExternalLogProjection? Tick(long nowMs);   // 本期 March7th 返回 null
    void Reset();
}
```

复用现有 `ExternalLogProjection`（`Emit / UseRaw / PanelText / NodeText / Kind`）：`UseRaw = true` 即单行 fail-open 退回粗略输出。适配器不新增投影结果类型，避免两套协议。

### 4.2 识别优先级

`ExternalLogAdapterHint` 由 `ScriptRunner.StartExternalLogTail(task, scriptDirectory)` 组装，随 `ExternalLogTail` 构造传入：

| 优先级 | 信号 | 例子 | 结论 |
|---|---|---|---|
| 1 | `TaskConfig.LaunchPresetId` 的项目段 | `m7a:main` → `m7a` | 直接命中注册表 |
| 2 | 入口可执行文件名 | `March7th Launcher.exe`、`March7th Assistant.exe` | 命中 `m7a` |
| 3 | 日志文件路径 + 模式 | `…\March7thAssistant_v2.7.0\logs\2026-11-05.log` | 命中 `m7a` |
| 4 | 内容探针（前 32 行） | 出现 `yyyy-MM-dd HH:mm:ss,mmm \| LEVEL \|` 或 ASCII 框 | 命中 `m7a`；须同时排除其它族标记 |
| 5 | 以上都不成立 | — | 返回 `null` → 粗略兜底 |

三条判定纪律：

1. **注册表白名单**：只登记已深度适配的脚本 id。未登记的一律返回 `null`，即使内容探针「看起来像」，也不启用精简。
2. **一次绑定**：适配器在 `ExternalLogTail` 实例构造时确定，整份文件生命周期内不再切换，避免通道内日志形态前后不一致。
3. **内容探针只做加法**：文件刚建立（followTail 起点尚无内容）时不提前否定，先按显式信号判定；显式信号缺失时保持「未识别」并继续探测，命中才切换。切换前的行已按粗略链路上屏，不做回溯改写。

### 4.3 分派流程

```
AddLine(raw)
  ├─ view == raw        → 原样（不看适配器）
  ├─ adapter == null    → 现有流程：Filter.Parse → ExternalLogProjector（MaaFW / Pass），逐行等价
  └─ adapter != null    → Filter.Parse 得到 level / keywordHit
                          → adapter.Project(raw, now)
                            ├─ UseRaw        → 粗略输出（单行 fail-open）
                            ├─ !Emit         → 丢这一行（归档仍写原始行）
                            └─ 成功          → ExternalLogLine {
                                                  Text     = 精简正文,
                                                  NodeText = 原始行（或 node 档文本）,
                                                  Raw      = 原始行,
                                                  Kind / Level / KeywordHit,
                                                  Compact  = true,
                                                  Time     = 脚本行的 HH:mm:ss
                                               }
```

归档侧 `ExternalLogStore.Append(..., line.ArchiveText)` 取 `NodeText`，因此自动写回原始行，与脚本保存的日志一致；上屏侧取 `Text`。这与现有 MaaFW 投影的「面板档 / 节点档」语义完全同构。

### 4.4 粗略兜底的等价性

未识别脚本的输出必须与改造前**逐行一致**，包括：级别字段、`[错误] / [警告]` 前缀、300 字截断、关键字命中、TRACE/DEBUG 归档闸、两行渲染。因此不改变 `ExternalLogFilter`、`ExternalLogProjector`、`ExternalLogText` 的任何逻辑，只在分派点前加一层判断。

### 4.5 兼容矩阵（远程通道）

| 代理 | 主控 | 结果 |
|---|---|---|
| 新 | 新 | 深度适配形态 |
| 旧 | 新 | 老行没有 `Compact` 字段 → 两行旧形态，不崩 |
| 新 | 旧 | 老主控忽略 `Compact` → 两行旧形态，不崩 |
| 旧 | 旧 | 现状 |

`RdpLiveLogProtocol.Current` 保持 `1` **不升版本**：新增字段是追加式，老端反序列化忽略未知字段；升版本反而会让新主控把老代理判成「不支持独立实时日志」。

---

## 5. 数据契约改动

| 类型 | 新增字段 | 默认 | 用途 |
|---|---|---|---|
| `ExternalLogLine` | `bool Compact` | `false` | 标记这一行来自深度适配器，显示层据此切单行模板 |
| `ExternalLogLine` | `string SourceTime` | `""` | 脚本行的 `HH:mm:ss`；为空时退回采集时间 |
| `ExternalLogLine` | `string Kind` | 复用现有 `ExternalLogKind` | 着色；不新增枚举值，复用 `TaskStart / TaskDone / Node / Notice / Warn / TaskFail / Heartbeat` |
| `RdpLiveLog` | `bool Compact` | `false` | 过桥透传；老代理不写即为 `false` |
| `RdpLiveLog` | `string Kind` | `""` | 着色；默认空 = 正文色 |
| `RdpLogRow` | `bool Compact` / `string Kind` | — | 页面侧渲染决策 |

`Level` 字段不删、不改名：筛选器与 `IsAbnormal` 仍依赖它；只是不再把级别字符串画到界面上。

---

## 6. 文件级改动清单

| 文件 | 改动 | 影响代理工程 |
|---|---|---|
| `Models/ExternalLogAdapter.cs` | 新增：接口、Hint、注册表、识别函数（纯逻辑） | 是（Models 链接编译） |
| `Models/March7thLogAdapter.cs` | 新增：文法、规则表、节流状态、阶段状态 | 是 |
| `Models/ExternalLogGrammar.cs` | 增补 M7A 正则常量与噪声集合 | 是 |
| `Models/ExternalLogModels.cs` | `ExternalLogLine` 增 `Compact / SourceTime` | 是 |
| `Services/ExternalLogTail.cs` | 构造收 `hint`；`AddLine` 分派；`Tick` 转交适配器 | 是（**改后必须额外 `dotnet publish Yomori.Agent.csproj -c Release -p:Platform=x64`**） |
| `Services/ScriptRunner.cs` | `StartExternalLogTail` 组装并传入 `hint` | 是 |
| `Models/RdpModels.cs` | `RdpLiveLog` 增 `Compact / Kind` | 是 |
| `Services/RdpAgentRunner.cs` | 过桥时透传 `Compact / Kind / SourceTime`；归档保持原样 | 是 |
| `Services/RdpChannelSession.cs` | `AddExternalLogLine` 增加可选参数透传 | 是 |
| `ViewModels/MainViewModel.cs` | 本地路径透传 | 否 |
| `Views/RdpChannelPage.xaml.cs` / `.xaml` | `RdpLogRow` 增字段；`Compact` 时单行模板 + 按 Kind 着色 | 否 |
| `_smoke/Smoke.csproj` | 链接新 Models 文件 + 新断言文件 | 否 |
| `_smoke/ExternalLogAdapterCheck.cs` | 新增冒烟断言 | 否 |

纪律：Models 层不出现 `Microsoft.UI.Xaml` 任何类型（冒烟直接编译 `Models/*.cs`）；`Services/Helpers` 是「链接 + 排除」复用到代理工程，改完必须单独发布代理验证。

---

## 7. 界面

- `Compact = true` 的行使用单行模板：`[HH:mm:ss]  [正文]`，无元信息行、无第二行；`TextTrimming="CharacterEllipsis"`，`TextWrapping="NoWrap"`（避免折行占三行）。
- `Compact = false` 的行保持现有两行模板，逐像素不变。
- 颜色取主题画笔（阶段强调色 / 告警橙 / 错误红 / 弱化灰），不硬编码色值。
- 「全部级别 / 警告和错误 / 仅错误」筛选器、`跟随日志底部`、`清空` 行为不变；筛选依据仍是数据里的 `Level`。
- 「显示视图」保持三档：`panel` 精简、`node` 全业务行、`raw` 原文。切换视图需要重新起 tail，沿用现有行为。
- 顶部状态条（当前任务 / 节点数 / 失败数）本期不接 March7th 数据，保持现状。

---

## 8. 风险与对策

| # | 风险 | 对策 |
|---|---|---|
| R1 | 内容探针把别的脚本误判成 March7th，导致日志被精简错 | 注册表白名单优先；探针必须同时命中「标准行 + ASCII 框」且排除 MaaFW 标记；解析异常单行 `UseRaw` 退回 |
| R2 | 节流把关键进度吞掉 | ERROR / WARNING / `KeywordHit` 强制放行；`node` / `raw` 视图不做节流；归档始终写原始行 |
| R3 | 跨进程时间不一致（脚本时间 vs 采集时间） | 显示时间取脚本行自带的 `HH:mm:ss`；无时间戳的行沿用上一条或采集时间 |
| R4 | 代理副本未更新，远程通道仍是旧形态 | 兼容矩阵（§4.5）保证不崩；交付时按既有纪律重部署代理并注销重连后再验收 |
| R5 | 长时间无输出看起来像卡死 | 本期不新增 March7th 心跳；P1 复用 `ExternalLogProjector.Tick` 的空档机制补 `⋯ 运行中（最近：…）` |
| R6 | 修改 `Services` 层后代理工程编译不过 | 主控端单独发布 `Yomori.Agent.csproj` 验证；Models 层不引 WinUI |
| R7 | 「完成」行本身没有时间戳 | 显示时间取该行到达时刻或上一条脚本行时间；不据此计算耗时（见 §12 待裁定 1） |

---

## 9. 验收判据（可执行）

1. 以 `March7thAssistant_v2.7.0\logs\2026-11-05.log` 重放，面板输出中：不含 `March7th Assistant.exe`、不含 `| INFO |` / `信息` / `info`、不含 `2026-11-05`、不含连续三个及以上 `-` 或 `+` 组成的行。
2. 同一片段的显示行数较改造前减少 ≥ 40%；每条日志占一行（窄栏 360px 下不折行）。
3. 11 条 ERROR、25 条 WARNING 全部保留，且级别数据正确；`m7a` 预设里的关键字（`失败 / 错误 / 完成`）命中行不被节流吞掉。
4. 21 个框内标题各出现一次，形式为 `▶ 标题`；19 条完成线不产生任何 `----` 行。
5. 未识别脚本（用 `bh3` / `zdh` 归档以及一份任意纯文本）逐行输出与改造前一致，差异数为 0。
6. `raw` 视图逐行等于原始日志；Yomori 归档文件逐行等于原始日志（除既有的 `[HH:mm:ss]` 归档前缀与 TRACE/DEBUG 闸）。
7. 远程通道：新主控 + 新代理显示单行形态；旧主控 + 新代理不崩溃、不丢行。
8. 编译：主控端 `dotnet build` 通过；代理单独 `dotnet publish ... -p:Platform=x64` 通过；`dotnet run --project _smoke` 全绿，且 `_smoke\bin\Debug\net8.0-windows\Smoke.exe` 的 mtime 确实更新（冒烟**不带** `-p:Platform=x64`）。

---

## 10. 冒烟断言（新增 `ExternalLogAdapterCheck.cs`）

| 断言 | 内容 |
|---|---|
| 识别 | `m7a:main` / `March7th Launcher.exe` / `March7th Assistant.exe` / `…\March7thAssistant*\logs\*.log` 四种 hint 都选中 `m7a`；未知 hint 返回 `null` |
| 兜底等价 | 未识别时，同一批输入经新旧两条路径输出逐行相同 |
| 形状 | 框线 3 行 → 1 行 `▶ 标题`；完成线 → `✔ 完成：…` 且无 `----`；等号/横线标题 → `▸` |
| 字段 | 标准行输出不含日期、毫秒、`\| LEVEL \|`；`Compact = true`；`SourceTime` 为脚本时间 |
| 必出 | ERROR / WARNING / 关键字命中行不受节流影响；`Level` 字段正确 |
| 清洗 | 长路径压成文件名；winotify / config-watch 丢弃；续行合并；重复行去重 |
| fail-open | 乱码、超长行、空行、非 March7th 格式混入时输出非空且等于原始行 |
| 幂等 | 对已精简文本再投一次不再加工（复用 `LooksProjected` 的纪律） |
| 状态隔离 | 两个适配器实例交替喂行，阶段名与节流计数互不串台 |

判据按源码文字锚点写，不跟着实现走；新断言当场跑，首跑红先检查判据。

---

## 11. 分期

| 期 | 内容 | 本期范围 |
|---|---|---|
| P0 | 框架（接口 / 注册表 / 分派 / 单行渲染 / 双端透传）+ March7th 适配器 + 冒烟 + 截图复核 | ✅ 本次 |
| P1 | 把现有 `ExternalLogProjector`（MaaFW）包成 `MaafwAdapter` 纳入注册表，统一入口；回归 `bh3` / `zdh`；March7th 心跳与空档 | 后续 |
| P2 | 逐个接入 BetterGI / AUTO-MAS / ok-script 系 / 一条龙（沿用 §3.6 既有五族调研结论） | 后续 |

---

## 12. 待裁定（确认后进入编码）

1. **完成线是否上屏**：主推压成 `✔ 完成：阶段名`（21 行，进度里程碑清晰）；备选直接丢弃完成线，由下一阶段标题自然分隔（更简短）。若选主推，是否附带耗时（完成线无时间戳，只能估算，主推不附带）。
2. **过程行节流窗口**：主推 30s（与 `ExternalLogProjector.NodeThrottleMs` 一致）；备选 10s（更实时但行数更多）。
3. **时间来源**：主推脚本行自带的 `HH:mm:ss`（与保存的日志一致）；备选采集时刻（与运行事件时间轴一致）。
4. **是否保留 `▸ 子步骤` 行**：主推保留（能看出在刷哪个副本）；备选只保留阶段与结果。

---

## 附录 A：实测样本

- `C:\Program Files\March7thAssistant_v2.7.0\logs\2026-11-05.log`（497 行 / 40 KB），统计口径见 §1.4。
- 截图：`PixPin_2026-11-05_21-32-44.png`，右侧「实时日志」面板 21:32:05 – 21:32:15 片段。
- 预设：`Presets/launch_presets.json` → `projects[id=m7a].log`：`dirs=["logs"]`、`pattern="20??-??-??.log"`、`encoding=auto`、`followTail=true`、`keywords=["失败","错误","完成"]`、`confidence=measured`。该模式已排除 `config_diag.log`。

## 附录 B：既有结论引用

- 《外部脚本实时日志降噪计划书》§3.6 与附录 C 已对 March7th 做过调研：「本来就是人话，投影对它不是翻译而是排版规整」，693 行 → 594 行，丢 66 行边框、31 行完成线。本计划书在此基础上进一步取消元信息行、剥离正文时间与级别、加入节流。
- 《外部脚本实时日志降噪计划书》附录 D 的代码锚点仍然成立（行号已有偏移，以 §1.1 为准）。
- 长期笔记中的两条纪律适用于本次改动：Models 层不引 WinUI；改 `Services/` 后必须单独发布代理工程。
