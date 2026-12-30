# 外部脚本实时日志逐脚本深度适配指南

文档版本：2026-12-28
适用范围：`repo/winui3/src/Yomori.App` 的外部脚本实时日志采集与通道页显示

修改日志路径、匹配模式或单行面板展示规则时，可提交项目 JSON。[社区脚本适配指南](../../script-adaptations/README.md)
首个适配脚本：March7th Launcher / March7th Assistant（`m7a`，提交 `2d65404`）
第二个适配脚本：BetterGI 更好的原神（`bgi`，2026-11-10）
第三个适配脚本：MaaEnd（`maaend`，2026-11-10，MaaFW 内核日志专属适配）
第四个适配脚本：MAA_bbb / 识宝小助手（`maabbb`，2026-11-10，MFW-PyQt6 前端 `gui.log`）
P1b 模块化迁移：四族选择描述和工厂均登记于 `Modules/ScriptAdapters/BuiltInCatalog.cs`，保留旧族顺序和兼容回退。

## 0. 必要条件（先读）

1. 深度适配**只作用于实时显示**。`raw` 视图直接保留输入行。归档写入的是实际发出的 `ExternalLogLine.ArchiveText`，深度适配行通常由 `NodeText` 保留原文；适配器明确标记 `MetaOnly` 且被过滤的结构头行不会产生归档行。事后排障要能区分发出行与被过滤头行。
2. 未识别到已适配脚本时，必须**逐行等价**地退回原有粗略链路（`ExternalLogFilter.Parse` → `ExternalLogProjector`）。该分支的语句顺序与逻辑不得改动。
3. 适配器位于 Models 层，为纯逻辑实现。无文件 IO、无 WinUI 依赖，不得出现 Microsoft.UI.Xaml 类型。两个回归工程都显式链接生产 Models 与 Modules/ScriptAdapters 源码，新增模块文件必须与它们的 glob 或 Compile Include 匹配。
4. 状态按适配器实例持有。多通道并行时阶段名、节流计数、合并组不得互相污染；`Reset()` 清空全部状态。
5. 解析永不抛异常。不认识的行返回 `ExternalLogProjection.Pass` 原样放行；关键字命中、WARNING、ERROR 不得因降噪规则被丢弃。
6. 输出必须幂等。主控端会对老代理发来的行再投一次，已精简文本不得被二次加工。
7. 先取得真实日志样本并完成行形状统计，再编写规则。每条规则须能指向样本中的实测行。
8. 修改代理链接复用的 `Models/`、`Services/`、`Helpers/` 后，先按当前载荷身份逻辑核对部署结果。`RdpSessionService.IsAgentPayloadCurrent()` 通过 `FindCurrentAgentPayload()` 筛选 Rust 代理，再由 `AgentPayloadIdentity.Matches()` 比较随包与已部署同名 EXE 的文件长度和 SHA-256；任一文件缺失或读失败都判为不一致并触发替换。当前这条路径不以 `<AgentVersion> +1` 作为判定条件。
9. 实施范围与是否需要计划书按[项目规则](../../AGENTS.md#工作流程)判断。常规适配在既有文档或用例保留脱敏证据。需要编译的验证仅在 GitHub Actions 完成，区分本地源码检查、云端测试和真机结果；提交与推送另需授权。

## 1. 术语与边界

| 术语 | 定义 |
|---|---|
| 粗略适配 | 与脚本无关的通用处理：`launch_presets.json` 的日志位置/模式/编码预设，`ExternalLogFilter` 的去转义、规整、级别识别与关键字命中，以及非 MaaFramework 日志的原样放行 |
| 深度适配 | 针对某个脚本的日志文法，把原始行解释成阶段、步骤、结果、异常，并重写成单行短句 |
| 面板档 / 节点档 / 原文 | `panel`（默认，精简）/ `node`（全业务行，排障）/ `raw`（原始行）三档视图 |
| Compact 行 | 由深度适配器产出、界面以单行渲染的日志行 |
| 适配器注册表 | 白名单式脚本识别，返回 `null` 即表示走粗略兜底 |

非目标：不改脚本自身日志内容、不改 Yomori 归档格式、不新增通知、不改变任务完成判定与清理名单、不改动其它脚本的既有行为。

## 2. 现状架构

### 2.1 模块职责

| 层 | 位置 | 职责 |
|---|---|---|
| 注册表与接口 | `Models/ExternalLogAdapter.cs` | 声明 `ExternalLogAdapterHint` / `IExternalLogAdapter` / `ExternalLogAdapterRegistry`，按线索判定脚本 |
| 解析器 | `Models/*LogAdapter.cs`、`Models/ExternalLogGrammar.cs` | 按流解析四族日志，保存和重置当前流的状态 |
| 目录 | `Modules/ScriptAdapters/BuiltInCatalog.cs` | 显式登记、校验描述、全局排序、选择规则和调用工厂 |
| 描述 | `Modules/ScriptAdapters/Contracts/ScriptAdapterContracts.cs`、`BuiltIns/*/*AdapterDescriptor.cs` | 定义匹配规则、可选内容探针和四族工厂 |
| 回归测试 | `tests/Yomori.LogChecks/Program.cs`、`tests/RunnerMemoryChecks/ScriptAdaptationChecks.cs` | 分别验证日志投影与适配数据 |
| 分派点 | `Services/ExternalLogPipeline.cs::AppendProjected` | 原文直接返回。未绑定时在预算内探测，已绑定时调用当前流的解析器 |

### 2.2 数据流

```
脚本日志文件（构造 ExternalLogTail 时按显式线索选择一次）
  → ExternalLogTail 逐行读（BOM / 编码 / \r 进度刷新 / 超长行）
  → ExternalLogFilter.Parse（规整、级别、关键字）
  → [view == raw 时原样返回]
  → 仅未绑定且仍有预算时调用 DetectByContent（最多前 32 行）
  → 命中：adapter.Project(raw) → ExternalLogLine（Compact / SourceTime / NodeText=原始行）
    未命中：ExternalLogProjector.Project（MaaFW 投影或 Pass），逐行等价
  → ScriptRunner 发 TaskExternalLogLine
  → ① 归档（实际发出的行优先写 `ArchiveText`/`NodeText`；被 `MetaOnly` 过滤的头行不产生记录）
    ② AgentLogProjector / AgentSessionGateway（远程）与 MainViewModel（本地）过桥或直达
  → RdpLiveLog → RdpChannelSession.ExternalLogs
  → RdpChannelPage 单行或双行模板
```

### 2.3 与 MaaFramework 投影器的关系

`ExternalLogProjector` 是 MaaFW 内核日志的深度投影器，依赖 `[msg=Tasker.*]` 事件与 `details.focus`。它对三月七、BetterGI 等脚本不适用，因此这些脚本原先一律 `Pass`。逐脚本适配器与它并列：注册表命中时用脚本适配器，未命中且判定为 MaaFW 时用原投影器，两者都不命中时 `Pass`。两者共用 `ExternalLogProjection` 与 `ExternalLogKind` 符号体系（`▶ ✔ ✘ ▸ ⚠ ⋯`），保证界面观感一致。

## 3. 契约

### 3.1 Models 层 API

```csharp
public sealed class ExternalLogAdapterHint
{
    public string PresetId   { get; init; } = string.Empty;  // "m7a:main"
    public string EntryName  { get; init; } = string.Empty;  // "March7th Launcher.exe"
    public string LogPath    { get; init; } = string.Empty;
    public string LogPattern { get; init; } = string.Empty;  // "20??-??-??.log"
}

public interface IExternalLogAdapter
{
    string Id { get; }
    ExternalLogProjection Project(string rawLine, long nowMs);
    ExternalLogProjection? Tick(long nowMs);
    void Reset();
}

public static class ExternalLogAdapterRegistry
{
    public const string March7thId = "m7a";
    public const string BetterGIId = "bgi";
    public const string MaaEndId = "maaend";
    public const string MaaBbbId = "maabbb";
    public static IExternalLogAdapter? Select(ExternalLogAdapterHint? hint);
    public static IExternalLogAdapter? DetectByContent(IReadOnlyList<string> lines);
}

// 可选能力：需要项目资源中文标签的适配器实现它（目前只有 MaaEndLogAdapter）。
public interface IExternalLogLabelAware { void SetLabels(LogLabelMap labels); }
```

`ExternalLogProjection` 既有成员保持默认：`Emit` / `UseRaw` / `PanelText` / `NodeText` / `Kind` / `Drop` / `Pass` / `New` / `PanelOnly` / `NodeOnly`。深度适配新增 `bool Compact`、`string SourceTime`，以及工厂 `CompactLine(panel, node, kind, sourceTime)`；`node` 传原始行，`sourceTime` 传脚本自带的 `HH:mm:ss`。

第二期（BetterGI）追加两个**可选、默认空**的字段，只被已适配分支读取：`ExternalLogLevel? Level`（适配器从头文件带来的真实级别）与 `bool MetaOnly`（结构/元数据行，语义已并入紧随的业务行），以及静态工厂 `MetaDrop`。原因见 §3.2 与 §11.2：BetterGI 的级别在头行、正文在下一行，跨行合成后当前行的 `Classify` 恒为 `Unknown`。既有静态工厂的默认值不变，MaaFW 投影与未适配分支逐行不受影响。

`ExternalLogLine` 新增 `bool Compact`、`string SourceTime`；`ArchiveText` 仍优先取 `NodeText`。归档只对实际加入结果的行生效，`MetaOnly` 头行在 `AppendProjected` 中被过滤时不会凭空生成归档记录。

### 3.2 采集侧分派

`ExternalLogTail` 通过第 8 个参数 `adapterHint` 接收线索。`AddLine` 解析级别和关键字后把原文交给 `ExternalLogPipeline.Append`。`AppendProjected` 与前面的采集步骤按以下顺序工作。

1. `ExternalLogFilter.Parse` 得到 `Level` 与 `KeywordHit`；
2. `view == raw` 原样返回；
3. 未绑定适配器时把前 32 行喂给 `DetectByContent`，命中即绑定，不回溯改写已上屏的行；
4. 未命中时执行原封不动的 MaaFW 投影链路；
5. 命中时调用 `adapter.Project`：`UseRaw` 走粗略输出；`!Emit` 时关键字命中生成一条单行告警并把原文放入 `NodeText`/`Raw`，Warn/Error 仅在 `MetaOnly` 为 false 时强制原样放行，`MetaOnly` 结构头可被过滤；成功则构造带 `Compact` / `SourceTime` / `Raw` 的 `ExternalLogLine`，`Level` 优先取 `adapted.Level ?? line.Level`。

`Tick()` 返回 `IReadOnlyList<ExternalLogLine>`，循环排空适配器内部队列；`ScriptRunner.ExternalLogTailLoopAsync` 用 `foreach` 消费。单次只返回一条会积压输出并可能扣住最后一行。

### 3.3 桥接与界面

`RdpLiveLog` 追加 `bool Compact`、`string Kind`（追加式，`RdpLiveLogProtocol.Current` 保持 1；老端不写即默认 false / 空串）。Compact 行上屏文本不套 `ExternalLogText` 的 `[警告]/[错误]` 前缀，级别改由 `✗ / ⚠` 与数据里的 `Level`（供筛选器）承载；`Time` 优先取 `SourceTime`。

`RdpLogRow` 的 Compact 分支置空 `Task` 与 `Level`，正文 `NoWrap` + `CharacterEllipsis`，元信息行折叠；非 Compact 分支保持原映射与 `Wrap` / `None`，逐像素不变。

### 3.4 兼容矩阵

| 代理 | 主控 | 结果 |
|---|---|---|
| 新 | 新 | 深度适配单行形态 |
| 旧 | 新 | 老行无 `Compact` → 两行旧形态，不崩 |
| 新 | 旧 | 老主控忽略 `Compact` → 两行旧形态，不崩 |
| 旧 | 旧 | 现状 |

## 4. 识别机制

### 4.1 先按适配族，再按该族的线索顺序

旧文档把所有脚本的信号排成一张全局表，容易让人误以为入口名会跨族比较，或把 BetterGI 的路径抢在 March7th 的预设之前。真实顺序是先按族优先级，再在族内按 preset、entry、log-path。每个族命中一条自己的线索就绑定，后面的族不再参与。

| 族顺序 | 当前入口 | 族内线索顺序 | 备注 |
|---|---|---|---|
| 1 | March7th（m7a） | LaunchPresetId 前段 → 入口文件名 → 日志路径与模式 | `BuiltIns/March7th` 描述和工厂，保留内容探针 |
| 2 | BetterGI（bgi） | preset → entry → log-path | `BuiltIns/BetterGI` 描述和工厂，保留内容探针 |
| 3 | MaaEnd（maaend） | 预设 → MaaEnd.exe → 路径含 MaaEnd | `BuiltIns/MaaEnd` 描述和工厂，不启用内容探针 |
| 4 | MAA_bbb（maabbb） | 预设 → mab.exe / Maa_bbb.exe → 路径含 Maa_bbb | `BuiltIns/MaaBbb` 描述和工厂，不启用内容探针，内核分支复用 MaaEnd 工厂 |
| 5 | 未命中 | 走原有粗略链路 | 返回 null，不启用深度适配 |

因此混合线索的预期结果是前面的族赢。例如 m7a 预设配上 BetterGI 路径仍选 m7a，BetterGI 入口配上 March7th 路径仍选 m7a。这是保持旧族顺序，避免一次迁移改变已有行为。

### 4.2 显式规则与内核分流

BuiltInCatalog.Default 登记 March7th、BetterGI、MaaEnd、MAA_bbb 四项描述。目录按全局 LegacyOrder 排序，三月七规则为 -30、-29、-28，BetterGI 保留 0、1、2，MaaEnd 为 100、101、102，MAA_bbb 前端为 210、211、212。MaaEnd 描述另有 200、201、202 三条 MAA_bbb 内核分流规则，工厂仍返回 MaaEndLogAdapter。

- preset 识别 bgi:oneDragon 等值的冒号前段，大小写不敏感。
- entry 识别入口路径的文件名严格等于 BetterGI.exe，大小写不敏感。
- log-path 识别日志路径含 `BetterGI` 或 `better-genshin-impact`；日志模式只识别含 `better-genshin-impact` 的模式，不把模式中的 `BetterGI` 单独当命中。模式线索放在 MatchInput.OtherHints[0]。路径和模式任一条命中即可，不要求两者同时出现。

`ExternalLogAdapterRegistry.Select` 和 `DetectByContent` 共享一次延迟加载。目录就绪后分别调用 `BuiltInCatalog.Select` 和 `Probe`，命中时经同一个工厂入口创建实例。注册表不会在目录探测前扫描内容或过滤外族标记。健康目录未命中直接返回 `null`，交给管线继续处理。

只有目录静态初始化抛出 `TypeInitializationException` 时，才记录一次本地警告及根异常的数字错误码，并启用独立的 `LegacySelect` 和 `LegacyDetectByContent`。兼容入口使用原文法和解析器，不能引用可能初始化失败的描述或目录。新适配器统一在目录登记。

MaaEnd 只认 `maaend:*`、入口文件名 `MaaEnd.exe` 或包含 `MaaEnd` 的路径。MAA_bbb 只认 `maabbb:*`、入口 `mab.exe` 或 `Maa_bbb.exe`、包含 `Maa_bbb` 的路径。`MFW.exe`、`gui.log`、`maafw.log` 和 `maa.log` 等通用名字单独出现时均不足以识别项目。

命中 MAA_bbb 后先取路径末尾的文件名，比较时忽略大小写。内嵌预设和分片库的项目默认值均为 `debug/maafw.log`。

| 日志路径 | 日志模式 | 实际解析器 |
|---|---|---|
| 文件名为 `maafw.log` 或 `maa.log` | 任意，包括混合模式 | MaaEnd 内核 |
| 其他路径或为空 | 含 `gui.log`，包括 `gui.log;maafw.log` 及相反顺序 | MAA_bbb 前端 |
| 其他路径或为空 | 不含 `gui.log`，含 `maafw.log` 或 `maa.log` | MaaEnd 内核 |
| 其他路径或为空 | 其他模式或为空 | MAA_bbb 前端 |

### 4.3 内容探针、原文视图与绑定生命周期

- ExternalLogTail 构造时先用 ExternalLogAdapterHint 做一次显式选择。入口线索齐全时，不等待内容探针。
- 显式线索未命中时，`ExternalLogPipeline` 最多累计传入的前 32 行。第 32 行仍参与探测，第 33 行无法补齐缺失的条件。命中即绑定，已显示的行保持原样。`Reset()` 清空缓存，恢复显式绑定或重新开放探测预算。
- view == raw 在投影前直接返回原文。它既不会被 BetterGI 适配器改写，也不会因为前 32 行探针而延迟或丢失。
- March7th 需要一条标准行和一条完整框线、框内标题或完成线。BetterGI 需要至少两条模块名含 `BetterGenshinImpact.` 的头行和一条非分隔正文，且不能有 March7th 标准行。两个探针都会排除 MaaFW 标记。MaaEnd 与 MAA_bbb 只接受显式线索。
- 适配器只负责绑定后的文法解释。它返回 UseRaw、Drop 或精简投影时，管线仍保证关键字、Warn/Error 和异常路径 fail-open，解析异常保留原始 ExternalLogLine。

### 4.4 入口线索的本地与远端差异

ExternalLogAdapterHint 有 PresetId、EntryName、LogPath、LogPattern 四个字段。主控本地的 ScriptRunner.StartExternalLogTail 能从任务的 ScriptPath 填入 EntryName，所以本地 BetterGI 常在构造时立即命中。Rust 代理回传日志时，AgentLogProjector.ConfigureTasks 刻意不填可执行文件名，远端通常只有预设、路径或模式。远端没有这些显式线索时，前两行可能先按粗略链路显示，直到前 32 行探针命中，前面的显示不会回溯。显式设置 bgi:* 后，本地与远端都可以立即绑定。

## 5. 新脚本接入步骤

1. **采集样本**。取得真实运行日志，记录脚本版本、入口、日志路径、文件模式和本地与远端两种调用方式。不要用归档前缀代替脚本原文。
2. **统计形状**。按脚本版本统计行形状、级别与高频正文，记录脱敏后的代表行和异常反例，不把原始日志放进仓库。
3. **确定边界**。给出前后对照、规则表和验收判据。复用现有管线；若要改动跨域职责、协议或隐私边界，先按项目规则确认。
4. **实现 Models 适配器**。在 Models/<Script>LogAdapter.cs 写纯逻辑适配器，文法常量放入 Models/ExternalLogGrammar.cs 的独立类型。适配器必须按实例保存状态，Reset 清空状态，未知行走 Pass。
5. **创建内置描述**。模块化族在 Modules/ScriptAdapters/BuiltIns/<Family>/<Family>AdapterDescriptor.cs 提供 AdapterDescriptor。描述至少有 AdapterId、族内 MatchRule 和 Create 工厂，Probe 是可选能力。需要按日志模式复用另一现有适配器时，登记到实际返回该适配器 ID 的描述中，保持实例 ID 校验。MatchRule 的 LegacyOrder 必须保留旧族内顺序，Create 每次返回独立实例，不在描述或目录中缓存日志状态。
6. **只在一个目录登记**。把描述放入 BuiltInCatalog.Default 的列表。四族各有一个生产描述登记，MAA_bbb 的 MaaFW 内核分支登记在 MaaEnd 描述中以复用旧工厂。不要再向 ExternalLogAdapterRegistry.Select 添加重复的生产分支。目录初始化失败的兼容旧入口只保留为回退路径，并由测试覆盖。
7. **接入分派与双端线索**。确认 ScriptRunner.StartExternalLogTail 填入本地四字段，确认 AgentLogProjector.ConfigureTasks 的远端缺少 EntryName 是有意行为。显式命中、前 32 行探针、未命中粗略链路三条路径都要验证。
8. **确认原文与透传**。raw 视图直接保留输入行，发出的适配行由 `NodeText`/`Raw` 保留原文，`MetaOnly` 被过滤的头行不进入归档。再检查 `RdpModels`、`AgentLogProjector.Shape`、`AgentSessionGateway`、`RdpChannelSession`、`MainViewModel` 的 `Compact`、`Kind`、`SourceTime` 透传，旧主控与代理仍按旧形态显示。
9. **按两个真实测试工程接线**。RunnerMemoryChecks.csproj 与 Yomori.LogChecks.csproj 都链接 Models/*LogAdapter.cs、Modules/ScriptAdapters/Contracts/*.cs、BuiltInCatalog.cs、BuiltIns/**/*AdapterDescriptor.cs。文件名和目录必须匹配这些 Compile Include。
10. **核实云端运行**。编译和 C# 回归仅在 GitHub Actions 执行。按第 8 节核对 `Yomori.LogChecks`、`RunnerMemoryChecks` 的实际运行及作业结论。

新增同类适配时提供描述和工厂，并在 `BuiltInCatalog.Default` 登记一次。兼容旧分支仅保存迁移前的四族行为，不扩充为第二份生产登记表。

## 6. 规则设计方法

### 6.1 从统计到规则

形状分布决定规则优先级。以 March7th 的既有样本为例，纯分隔线占 17.3%、过程类重复行约占三分之一，因此先处理结构行与节流，再处理正文清洗。每条规则须能追溯到脱敏样本或回归用例。

### 6.2 规则优先级

1. 结构行：阶段开始、完成、子步骤、纯分隔符丢弃；
2. 级别行：ERROR 与 WARNING 必出，不参与去重与节流；
3. 正文清洗：路径压缩、机制噪声丢弃、版本号与状态值去重、连续重复行去重；
4. 节流：高频过程行、同类告警折叠，窗口到期由 `Tick` 补一条汇总。

### 6.3 输出形态规范

每条日志占一行，形如 `HH:mm:ss  语义正文`。不显示脚本名、级别文字、正文自带时间与级别、纯分隔符号。符号沿用既有 MaaFW 面板档：

| 语义 | 前缀 | `ExternalLogKind` |
|---|---|---|
| 阶段开始 | `▶ `（停止用 `■ `） | `TaskStart` |
| 阶段完成 | `✔ ` | `TaskDone` |
| 子步骤 / 小节 | `▸ ` | `Node` |
| 普通正文 | 两空格缩进 | `Notice` |
| 告警 | `⚠ ` | `Warn` |
| 错误 | `✗ ` | `TaskFail` |
| 心跳 / 节流汇总 | `⋯ ` | `Heartbeat` |

级别数据保留在 `Level` 字段供筛选器使用；颜色维度可用 `Kind` 透传实现，但不得把 `Foreground` 绑定到可能为 `null` 的画笔。

### 6.4 状态、合并与幂等

- 多行消息以冒号结尾时先扣住，后续续行追加，遇任何非续行或超时收尾成一行。使用输入队列 + 输出队列 + `Tick` 收尾，不得使用「暂存上一拍再交换」的方案（会扣住流末尾最后一行）。
- 结构行永远不能被当作续行合并。
- 适配器开头识别已精简形态，直接 `Pass`，保证幂等。
- `Reset()` 清空全部状态；两个实例交替喂行时阶段名与计数不得串台。

## 7. 归档、视图与降级

- 归档只写实际发出的 `ExternalLogLine.ArchiveText`，它优先取 `NodeText`。深度适配的发出行通常把原始行放进 `NodeText`，因此可与脚本日志对照；被 `MetaOnly` 过滤的 BetterGI 结构头行没有发出行，也不会进入归档。
- `raw` 视图在 `AddLine` 最前面返回，不做任何投影；`node` 视图保留全部业务行，仅去纯分隔符。
- 关键字命中在适配器 `!Emit` 时由 `ExternalLogPipeline.AppendProjected` 生成单行告警，`NodeText`/`Raw` 仍保存原文；Warn/Error 仅在 `MetaOnly == false` 时由分派层强制原样放行，`MetaOnly` 头行可被过滤。
- TRACE/DEBUG 归档闸、`YOMORI_EXTERNAL_LOG_VERBOSE=1` 逃生口、级别筛选、清空显示、跟随底部等行为不变。

## 8. 验证

### 8.1 离线检查与云端验证

在仓库根目录使用 Python 3.11 标准库执行离线检查。

    py -3.11 -B -X utf8 winui3/tests/test_modular_adapters.py -v

脚本核对两个测试工程的源码引用、生产登记、预设和分片、故障分支、探针预算及测试入口。它按源码中的规则顺序组合 250 组已匹配线索，并将文法中的部分正则用于固定探针样本。它不执行 C# 谓词、工厂、日志流或故障恢复，也不模拟完整 MSBuild 求值。

Yomori 禁止本地编译。外部日志适配的真实 Actions 入口是 winui3/tools/ci_checks.ps1，它由 winui3/tools/ci_parallel.py 的 checks 车道调用。核心命令如下。

    dotnet run --project winui3/tests/Yomori.LogChecks/Yomori.LogChecks.csproj --configuration Release

Yomori.LogChecks/Program.cs 直接列出并执行四族目录、规则顺序、描述校验、可选内容探针、构造拒绝、前 32 行绑定、raw 视图、投影、生命周期和本地与远端入口测试。它用于覆盖目录构造拒绝与正常目录行为；目录静态初始化失败时的真实兼容回退是另一条运行时路径，不能把构造拒绝测试写成回退已通过。RunnerMemoryChecks 不是这组日志专项的替代品，它在 ci.yml 的适配校验中按实际脚本适配包运行。

    dotnet run --project winui3/tests/RunnerMemoryChecks/RunnerMemoryChecks.csproj --configuration Release -- --adaptations payload icons

ci.yml 可以先尝试受信成功记录和依赖复用。解析或复用探针步骤允许继续，但记录步骤失败不会触发重跑验证；只有工作流本身定义的后续完整校验步骤才会按既定流程执行。主构建的 ci_parallel.py 对 host、agent、checks 三车道任一非零都返回失败，build.yml 随即停止打包。验证结论必须引用 Actions 运行 ID、作业结论和实际日志，不得用本地未运行替代。

Services、Helpers、Models 与 Modules/ScriptAdapters 改动是否进入代理副本，仍按对应工程的链接和当前载荷身份比较核对。该日志专项不要求修改 `<AgentVersion>`，也不把版本号变化当作代理已更新的证据。

### 8.2 适配专项断言清单

以下是 `Yomori.LogChecks/Program.cs` 登记的断言。实际通过情况以 Actions 运行日志为准。

- `TestCatalogInitializationFailure` 注入静态初始化异常，验证并发选择与探测只尝试加载一次，诊断只记录一次且不含私有输入。健康的测试目录应拒绝只符合旧规则的输入，也应允许独立探针接收含 MaaFW 标记的样本。坏描述在构造阶段被拒绝另有测试。
- `TestExternalLogSelection` 用同一批正反例和 250 组预设、入口、目录与文件名组合核对固定预期、生产目录和故障兼容链。另直接断言 15 条内置规则的 ID、顺序和工厂。
- `TestExternalLogProbe` 对照两个入口的内容判定，分别检查首条线索出现在第 1、32、33 行及最后一条所需线索在第 32、33 行的结果，覆盖锁定、原文旁路和重置。
- `TestAdapterReplay` 对四族及 MAA_bbb 内核分流用固定时间依次比较 `Project` 和 `Tick` 返回的所有公开字段，交错输入两个流，验证去重、重置、超时、心跳及收尾。`TestFixtureAdapter` 注入投影、节拍和重置异常。
- `TestAdapterEntryPoints` 对四族用本机临时文件和模拟代理帧检查面板、节点和归档。仅有入口名时本机可直接绑定，代理帧缺少该字段，补充预设后应与本机一致。该测试不连接真实会话。

两个项目的源码链接命名必须实际匹配。

- RunnerMemoryChecks/RunnerMemoryChecks.csproj 使用 Models/*LogAdapter.cs 与 Modules/ScriptAdapters/Contracts/*.cs、BuiltInCatalog.cs、BuiltIns/**/*AdapterDescriptor.cs。
- Yomori.LogChecks/Yomori.LogChecks.csproj 使用同一组生产源码 glob，并在 Program.cs 注册四族目录、探针和入口测试。

判据按源码文字锚点写，不按已废弃的旧模板猜测。Skip 不算失败。

### 8.3 验收判据

1. 面板输出不含脚本名、级别文字、重复时间、纯分隔符；
2. 每条日志占一行，窄栏不折行；
3. ERROR 与 WARNING 全部保留，关键字命中行不被节流吞掉；
4. 未识别脚本逐行输出与改造前一致，差异数为 0；
5. `raw` 视图逐行等于输入日志；实际发出的归档行按 `ArchiveText`/`NodeText` 对应原文，`MetaOnly` 被过滤的结构头行不产生归档记录；
6. 远程通道新旧主控/代理混跑不崩、不丢行；
7. 对应 GitHub Actions 的 Yomori.LogChecks、RunnerMemoryChecks 和构建车道全绿，失败时保留第一条具体错误。本地没有编译或运行证据时不得写成已验收。

## 9. 部署与版本

安装入口 `AgentAutoDeploy.cs` 的当前调用是 `AutoDeployForInstall()`，它在 `AgentAutoDeploy.cs:125` 调用 `RdpSessionService.AutoDeployForInstall()`；安装部署方法随后调用 `FindCurrentAgentPayload()` 决定复用还是重铺。`RdpSessionService.IsAgentPayloadCurrent()` 是同一底层判定的独立方法，不是该安装入口的直接调用。两条方法最终都依赖 `IsRustAgentPayload` 与 `AgentPayloadIdentity.Matches()` 比较随包和已部署的同名 Rust 代理 EXE。`AgentPayloadIdentity.SameFile` 先比文件长度，再比 SHA-256，任一文件不存在或读取失败都按不一致处理。当前这条路径不走 `AgentVersionInfo.Same`，也不要求 `<AgentVersion> +1`。

部署顺序：发布包含新代理载荷的版本 → 用户升级（安装器或 `AgentAutoDeploy` 重铺载荷）→ **注销目标账户重连**。部署前先由载荷身份比较决定复用还是替换，磁盘文件替换后，内存中的旧代理不会自行更换。若升级时任务正在执行，`StopAgentProcess` 会拒绝部署，需先「停止执行」，再到「通道管理」点「部署会话代理」，最后注销重连。`EnsureAgentPayload` 在载荷被占用时会退到备用槽 `%ProgramData%\Yomori\agent_b` 并改自启项。

排障须知：当前 Rust 代理载荷以 `AgentPayloadIdentity.Matches` 的同名 EXE 文件长度和 SHA-256 为准，不能用 mtime 推断新旧。旧托管全量副本时期才适用 DLL、`VersionInfo.ProductVersion` 尾 commit hash 或二进制字节搜索；Git Bash 无 `strings`，`strings dll | grep -c` 会静默得到 0。CI 产物的 mtime 是 UTC，不可作为任何载荷的新旧判据。

## 10. 参考实现：March7th（m7a）

### 10.1 实测统计

样本 `C:\Program Files\March7thAssistant_v2.7.0\logs\2026-11-05.log`，取 **2026-11-05 21:38 的 497 行快照**（该日志在 22:42 后又追加一轮，现为 555 行；接入新脚本须重新切样本并复算）：标准行 389（INFO 353 / WARNING 25 / ERROR 11）、框线 42、框内标题 21、完成线 19、横线子步骤 19、等号小标题 6、续行 1。`切换到：…` / `当前界面：…` 合计 178 行（约 36%）；winotify 通知 25 行、config-watch / config-save 11 行。该快照压缩至约 281 行（43%），固定样例 38 → 19 行。

### 10.2 规则表

| 输入形状 | 输出 |
|---|---|
| `+---+` 框上/下边、纯分隔符 | 丢弃 |
| `\|  标题  \|` | `▶ 标题`；`停止运行` → `■ 停止运行` |
| `---- 完成 ----` | `✔ 完成：<最近阶段名>` |
| `==== 标题 ====` / `---- 标题 ----` | `▸ 标题`；批量刷副本压成 `▸ 刷 X（N轮×M次）` |
| `yyyy-MM-dd HH:mm:ss,mmm \| INFO \| 正文` | `  正文`（剥日期、毫秒与级别） |
| 同上 WARNING / ERROR | `⚠ 正文` / `✗ 正文` |
| 无时间戳续行 | 并入上一条以冒号结尾的正文 |
| 不认识的行 | 原样放行 |

清洗：绝对路径压成文件名；`GitHub 发现新版本: vX` → `发现新版本 vX` 且同版本只首条；winotify / config-watch / config-save 丢弃；界面状态与识别失败告警 30 秒窗口节流；`开拓力/沉浸器 N/N` 同值只首条；2 秒内同文去重。

### 10.3 前后对照

改造前（界面渲染形态，取自 22:43 通道页截图；每条两行，时间、级别、脚本名三重重复，框线在窄栏折行）：

```
21:32:05  March7th Assistant.exe  信息
+------------------------------
|            开始运行          |
+------------------------------
21:32:05  March7th Assistant.exe  info
2026-11-05 21:32:05,502 | INFO | 游戏启动：D:\mhy\Star Rail Game
\StarRail.exe
```

改造后（按 `_lastHms` 规则与适配器实际输出复算）：

```
21:31:57    发现新版本 v2026.10.31
21:31:57  ▶ 开始检测更新
21:32:05    发现新版本：v2026.10.16  ——→  v2026.10.31
21:32:05  ✔ 完成：开始检测更新
21:32:05  ▶ 开始运行
21:32:05    启动游戏 StarRail.exe
21:32:15    窗口已切换到前台
21:32:15  ✔ 完成：开始运行
21:32:15  ▶ 获取最新兑换码
21:32:48    没有找到有效的兑换码
21:32:48  ✔ 完成：获取最新兑换码
21:32:48  ▶ 开始获取培养目标
21:32:48    当前界面：主界面
21:32:58    识别到副本: ('侵蚀隧洞', '密伶之径')
21:33:01    识别到副本: ('侵蚀隧洞', '霜风之径')
21:33:07    识别到副本: ('饰品提取', '浴火钢心')
21:33:07    培养目标真珠的待刷副本: 侵蚀隧洞 - 密伶之径, 霜风之径 饰品提取 - 浴火钢心
```

告警与错误的实际形态（取自同日相邻片段）：`21:34:43  ⚠ 未识别出界面，按 ESC 重试`、`21:36:50  ✗ 检测到该次副本未正常运行，重试：1/3`。ERROR 分支只做路径压缩，不改写正文。

### 10.4 已知偏离

续行在该版本带时间戳，故 `INFO` + 列表形状也并入合并组；框内标题保留原题；WARNING 仅对识别失败折叠；`Tick` 合成行无原始行，`NodeText` 用摘要本身。颜色和心跳的首期做法是历史选择，现行判断请对照 [March7thLogAdapter](../src/Yomori.App/Models/March7thLogAdapter.cs)。

## 11. 参考实现：BetterGI（`bgi`，2026-11-10 第二期）

### 11.1 形态与实测统计

BetterGI 的日志是 Serilog 风格的**三行一组**：头行 `[11:54:39.123] [INF] [Primary:S2:P70396:T…] BetterGenshinImpact.Service.ScriptService`（只有元数据、无消息体）、中文正文行、空行。样本 `C:\Program Files\BetterGI\log\better-genshin-impact20261110.log`（0.66.0）固定前 9,726 行：头行 / 正文 / 空行各 3,242 行（各 33.3%）；级别 `INF 2,453 / DBG 745 / WRN 28 / ERR 16`；`GameTask.Common.TaskControl` 占 83.8%。高频正文以 `"角色名" 点按元素战技，cd:N.N 秒`（1,382 行）、`到达路径点附近`（255）、`粗略接近途经点`（248）为主，过程行合计约 86%。异常堆栈会出现 6 / 9 / 12 行的多行正文组。

### 11.2 跨行组状态机（与 March7th 的根本差异）

采集层 `AddLine` 会先把空行丢掉，适配器看到的流是「头行 / 正文 / 头行 / 正文 …」，**组边界只认头行**。做法：头行到达时收尾上一组、缓存 `hms` / `lvl` / 模块并返回 `MetaDrop`；紧随的正文行借该元数据合成一条 Compact 行（`SourceTime` = 头行时间、`NodeText` = 正文行原文）；组内后续行只进归档（`PanelText` 为空），组收尾补一条 `⋯ 后续 N 行（原文见归档）`。输入 / 输出双队列 + `Tick` 排空，超时未配对的头行由 `Tick` 原文放行，绝不静默丢行。

**两个必须处理的分派层冲突**：

1. 输出落在正文行 → `ExternalLogLine.Level` 恒为 `Unknown`，「只看错误」筛选器与 TRACE/DEBUG 归档闸错配 → 由 `ExternalLogProjection.Level` 借用头行级别，`AddLine` 已适配分支用 `adapted.Level ?? line.Level`。
2. 头行 `[WRN]` / `[ERR]` 经 `Classify` 得到 Warn/Error → `Drop` 会被强制原样放行，推上一条「只有类名」的空壳行 → 由 `MetaOnly` 标记跳过级别强制放行；**关键字命中仍无条件放行**。

### 11.3 输出规则摘要

| 输入 | 输出 |
|---|---|
| 头行 | 不单独上屏（`MetaDrop`），元数据借给正文行 |
| `→ "任务启动！"` / `一条龙任务执行: 1/8` / `→ 开始执行JS脚本: "X"` / `→ 开始执行地图追踪任务: "X"` | `▶ …` |
| `→ "任务结束"` / `→ 脚本执行结束: "X", 耗时: …` / `配置组 "X" 执行结束` | `✔ …（耗时）` |
| `配置组任务执行: N/M` / `配置组 "X" 加载完成…` | `▸ …` |
| `WRN` / `ERR` 正文 | `⚠ …` / `✗ …`（必出，不去重不节流） |
| `[ONNX]` / `[GpuAuto]` / 窗口与配置加载等一次性启动行 | 丢弃 |
| 高频过程行 | 30 秒窗口按类折叠，`Tick` 补 `⋯ 类名 ×N（最近：…）` |
| `------------------------------` / `==== … ====` | 丢弃 |
| 不认识的孤立行（无 pending 头、不在组内） | `Pass` 原样放行 |

规则依据与旧样本统计见 [BetterGI 适配记录](../../docs/外部脚本实时日志深度适配计划书-BetterGI.md)。专项断言以 `Yomori.LogChecks/Program.cs` 当前源码为准。

### 11.4 已知偏离与实现取舍

1. 多行异常组的后续行只进归档、不上面板（面板由首行 + 摘要承载），保证归档逐行等于脚本自身日志；ERR/WRN 首行仍必出。
2. 头行作为结构行不单独归档，`NodeText` 取正文行原文（与 March7th 丢 ASCII 框线同类）；`raw` 视图仍逐行保留全部原始行。
3. 幂等判定收紧为「恰好两空格 + 非空白字符」，且只在「不在组内」时生效 —— 否则异常堆栈里 `   at …` 的三空格缩进续行会被误判成已精简文本短路，组计数少算。
4. 历史记录：当时曾把 `<AgentVersion>` 从 `2.1.1` 升到 `2.1.2`，部署后仍需注销目标账户重连。该记录只描述当期发布操作，不是当前 Rust 代理复用判据。

## 12. 待适配脚本

下列为早期非 MaaFramework 日志调研起点，不是当前覆盖清单。判断是否已有专用适配器，请核对 [注册与识别规则](../src/Yomori.App/Models/ExternalLogAdapter.cs) 及实际入口。

| 族 | 现状与处理要点 |
|---|---|
| BetterGI | **已适配（§11）**：三行一组、跨行借头行级别、启动噪声丢弃、过程行折叠 |
| ok-script 系 | 中文任务行 + 大量 http / 截图；丢 `ok.http` / `screenshot` / 心跳，留任务、完成、错误 |
| 一条龙 | 中文，高频「点击 xxx」；折叠连续点击行，保留任务轮次与退出码 |
| AUTO-MAS | `时间 \| 级别 \| 模块 \| 消息`，混 `POST /api/...`；丢 API 请求行，保留配置 / 进程 / 任务 |
| MaaFramework 系（MaaEnd 除外） | 仍由 `ExternalLogProjector` + `LogLabelStore` 深度投影，保持两行旧形态 |
| MaaEnd | **已单独适配（§12.1）**：`maaend` 族专属适配器，单行 Compact 形态；其它 MaaFW 项目不受影响 |
| MAA_bbb / 识宝小助手 | **已单独适配（§12.2）**：`maabbb` 第四族（MFW-PyQt6 前端 `gui.log`），单行 Compact 形态；显式跟 `maafw.log` 时复用 §12.1 的内核事件族 |

除 MaaEnd 外，各族没有 `focus` 与 `label` 机制，面板档与节点档差异主要在「是否折叠连续点击 / 一次性初始化行」。

### 12.1 参考实现：MaaEnd（`maaend`，2026-11-10 第三期）

MaaEnd 是 MaaFramework 系里唯一走专属适配的项目：`debug\maafw.log`（MaaFW 5.x 内核日志）由 `MaaEndLogAdapter` 处理，产出单行 Compact 形态；其余 MaaFW 项目仍用 `ExternalLogProjector`。固定 30,000 行快照里 100% 是单行内核行、TRC+DBG 占 79%，语义在 `[msg=…]` 事件与 `[details={…}]` 的 `entry` / `name` / `focus` 里。

三个与前两期不同的实现要点：

1. **中文标签注入**：新增可选接口 `IExternalLogLabelAware.SetLabels(LogLabelMap)`，由 `ExternalLogTail.BeginLoadLabels` 在异步装载完成后透传给适配器；不改 `IExternalLogAdapter` 签名。任务名取 `Resolve(entry)`，节点名取 `ResolveNode(name)`。
2. **内容探针不启用**：MaaFW 内核日志跨项目同形，探针一命中会把 45+ 项目一起劫持。只认 `maaend:*` / `MaaEnd.exe` / 日志路径含 `MaaEnd` 三类显式线索；线索缺失时退回原投影器（fail-open）。`maafw.log` 是通用文件名，不能当独立信号。
3. **专属改进**：`MaafwDetails.SingleFocus()` 补回「focus 是单键对象且键不等于当前事件」的中文提示；WRN 首条必出、同类每满 100 条再出一条，其余只进归档（用 `CompactLine("", 原文, …)` 而非 `Drop`，否则已适配分支会按 Warn 级别强制原样放行）；心跳与日志中断由适配器 `Tick` 自补。

本阶段没有改变投影逻辑、过滤器、桥协议及界面模板。规则和实测统计见 [MaaEnd 适配记录](../../docs/外部脚本实时日志深度适配计划书-MaaEnd.md)。

### 12.2 参考实现：MAA_bbb（`maabbb`，2026-11-10 第四期）

`projects[id=maabbb]`（`frontend: mfw`）在内嵌预设和分片项目配置中都含项目级 `log` 段，`dirs=["debug"]`、`pattern="maafw.log"`，当前预设采集目标取 `debug\maafw.log`。实测命令行入口 `mab.exe` 运行期间持续增长的是 MaaFW 内核日志，`debug\gui.log` 只在手动启动 MFW.exe 图形前端时才作为可选模式使用。该日志是第四类形态「MFW Python 侧混合单行族」：一行自带 `yyyy-MM-dd HH:mm:ss,mmm`、大写级别、源文件、行号、函数名与正文；业务正文集中在 `logoutput_widget.py`，再套一层 `[INFO] ` / `[WARNING] ` / `[ERROR] ` 前缀，本身已是中文短句；约 85% 的行是启动、配置、回调、GPU、更新与监控期的框架噪声。任务结束时 `notice.py` 会把整段 `[HH:mm:ss][信息|警报]…` 通知正文一次性写回文件，与前面的业务行逐条重复。

四份 `gui.log` 快照合计 1,413 行：Python logger 标准行 1,281（90.7%）、通知正文块 132（9.3%）、无空行。语义全在中文正文里，不依赖 `[details={…}]` 与 `LogLabelMap`，故本族不实现 `IExternalLogLabelAware`。

四个实现要点：

1. **正文前缀级别优先**：`logoutput_widget.py` 的 Python 行级别恒为 `INFO`，而正文写 `[WARNING]` / `[ERROR]`；适配器从正文前缀借级别并用 `CompactLine(..., level)` 带出，保证「只看错误」筛选器与归档闸不错配。
2. **通知块只进归档**：用 `CompactLine("", 原文, …)` 逐行交出（面板不上屏、原文进归档），不返回 `Drop`（已适配分支的 `Drop` 会按 Warn/Error 级别强制原样放行）。中文级别 `信息` / `警报` 不被 `ExternalLogFilter.Classify` 识别，适配器自行映射。
3. **内容探针不启用**：MFW 前端的 Python logger 行、`gui.log` 与 `logoutput_widget.py` 跨项目同形；只认 `maabbb:*` / `mab.exe` / `Maa_bbb.exe` / 路径含 `Maa_bbb` 三类显式线索，`MFW.exe` 不作为独立信号。
4. **按文件名分流**：同一项目显式跟 `maafw.log` / `maa.log` 时，日志属于 MaaFW 内核事件族，注册表直接返回 `MaaEndLogAdapter` 复用 §12.1 的实现，不另写一套规则；混合模式（`gui.log;maafw.log`）不算内核。

去重只做「紧邻完全相同正文」，不做跨轮次强节流，避免丢掉不同任务轮次里的同名提示。心跳与「日志中断」由适配器 `Tick` 自补。统计与前后对照见 [MAA_bbb 适配记录](../../docs/外部脚本实时日志深度适配计划书-MAA_bbb.md)。

## 13. 检查清单（提交前逐项确认）

- [ ] 现有指南或回归用例包含脱敏样本、预期展示和前后对照
- [ ] 真实样本统计表已附
- [ ] 适配器在 `Models/` 层、无 WinUI 依赖、状态按实例、fail-open、幂等
- [ ] 注册表为白名单，未登记脚本返回 `null`
- [ ] 未适配分支逐行等价，粗略链路未改动
- [ ] 实际发出的归档行以 `ArchiveText`/`NodeText` 对应原文；`raw` 视图保留输入行，`node` 视图保留业务行，`MetaOnly` 被过滤的头行不计入归档
- [ ] 关键字命中生成单行告警并保留原文；Warn/Error 仅在 `MetaOnly == false` 时强制放行
- [ ] 第二期：`Level` / `MetaOnly` 只影响已适配分支；关键字命中生成单行告警并保留原文，`MetaOnly` 只跳过级别强制放行
- [ ] 第二期：头行不单独上屏、多行堆栈逐行进归档、幂等判定不误吃三空格缩进续行
- [ ] 双端透传完整，`RdpLiveLogProtocol.Current` 保持 1
- [ ] 非 Compact 行界面逐像素不变
- [ ] Yomori.LogChecks 与 RunnerMemoryChecks 的 Actions 回归全绿，并记录运行 ID、作业结论和第一条错误
- [ ] 已按 `FindCurrentAgentPayload`、`IsRustAgentPayload` 和 `AgentPayloadIdentity.Matches` 核对载荷复用或替换结果；不以 `<AgentVersion>` +1 代替身份比较
- [ ] 本文档已补新脚本条目，`live-script-logs.md` 已修正「原样显示」类描述
- [ ] 第三期：`IExternalLogLabelAware` 只影响已适配分支；MaaEnd 未启用内容探针；`Reset()` 保留注入的标签
- [ ] 第三期：WRN 折叠用「面板为空、原文进归档」而非 `Drop`；心跳由适配器 `Tick` 自补
- [ ] 第三期修复：已适配族过滤裸级别词关键字（`ERROR` 等），关键字命中产出单行 Compact 而非两行旧形态
- [ ] 第三期修复：`$i18n` 词条键通过 `LogLabelMap.ResolveI18n` 解析（`locales/**/zh_cn.json` 顶层点分键）
- [ ] 第四期：`maabbb` 未启用内容探针；`MFW.exe` / `gui.log` 单独不构成识别信号
- [ ] 第四期：业务行级别从 `[WARNING]` / `[ERROR]` 正文前缀借用；通知块用「面板为空、原文进归档」而非 `Drop`
- [ ] 第四期：`maafw.log` 分流复用内核事件族；混合文件名模式不误走内核族
- [ ] 第四期：紧邻重复去重不吞跨轮次同名提示；心跳由适配器 `Tick` 自补
- [ ] Actions 验证运行 ID、作业结论和第一条错误已记录，等待提交指示

## 附录 A：代码锚点（按方法名定位，不写行号）

| 位置 | 事实 |
|---|---|
| `Services/ExternalLogTail.cs::AddLine`、`Services/ExternalLogPipeline.cs::AppendProjected` | 解析原始行后依次处理原文旁路、探测预算、通用投影或已绑定适配器 |
| `Services/ExternalLogTail.cs::Tick` | 返回集合，排空适配器内部输出队列 |
| `Services/ScriptRunner.cs::StartExternalLogTail` | 组装 `ExternalLogAdapterHint` |
| `Models/ExternalLogAdapter.cs` | 接口、Hint、注册表 |
| `Models/March7thLogAdapter.cs` / `Models/BetterGILogAdapter.cs` / `Models/MaaEndLogAdapter.cs` / `Models/MaaBbbLogAdapter.cs` / `ExternalLogGrammar.cs` | 四个脚本适配器与各自文法 |
| `Models/ExternalLogProjector.cs`（顶部） | `ExternalLogProjection` 定义处 |
| `Services/ExternalLogFilter.cs` / `ExternalLogModels.cs` | 粗略适配与数据结构 |
| `Services/AgentLogProjector.cs::ConfigureTasks` / `::Shape`、`Services/AgentSessionGateway.cs::TryReadLiveLogs`、`ViewModels/MainViewModel.cs::OnExternalLogLine` | 现行远端投影、协议字段透传、本地归档与上屏 |
| `Services/RdpAgentRunner.cs::OnExternalLogLine` | 旧架构名称，仅适用于历史主控/代理实现；当前源码没有该文件，不作为现行接入点 |
| `Views/RdpChannelPage.xaml(.cs)` | `RdpLogRow` 与单行模板 |
| `Services/AgentAutoDeploy.cs` / `RdpSessionService.cs::IsAgentPayloadCurrent` | 代理替换判据 |
| tests/Yomori.LogChecks/Yomori.LogChecks.csproj / tests/RunnerMemoryChecks/RunnerMemoryChecks.csproj | 两个 Actions 回归工程的生产源码链接，按当前 glob 命名匹配 |
| tools/ci_checks.ps1 / tools/ci_parallel.py | 云端 Yomori.LogChecks 入口、checks 车道和失败即停包 |

## 附录 B：相关文档与工具

| 资源 | 位置 |
|---|---|
| 现行流程 | [展示、文本归档、原始字节](../../llmdoc/feedback/logs.mdx) · [模型与历史重放](../../llmdoc/feedback/model.mdx) |
| 脚本实现 | [三月七](../src/Yomori.App/Models/March7thLogAdapter.cs) · [BetterGI](../src/Yomori.App/Models/BetterGILogAdapter.cs) · [MaaEnd](../src/Yomori.App/Models/MaaEndLogAdapter.cs) · [MAA_bbb](../src/Yomori.App/Models/MaaBbbLogAdapter.cs) |
| 识别与验收 | [日志语法](../src/Yomori.App/Models/ExternalLogGrammar.cs) · [专项回归](../tests/Yomori.LogChecks/Program.cs) |
| 用户向功能文档 | `repo/winui3/docs/live-script-logs.md` |
| WorkBuddy 技能 | `~/.workbuddy/skills/yomori-external-log-adapter/`（SKILL.md、契约、踩坑、参考实现、代码模板、统计脚本） |
