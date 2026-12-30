# 全仓文档重构：以 llmdoc 为工程知识入口

状态：已在 `codex/modular-architecture-20261228` 完成，迁移基线 `7a5dea2`。下文为迁移前方案，实际处置见[逐文件核对表](llmdoc-cleanup-inventory.md#执行核对表)和[执行结果](llmdoc-cleanup-inventory.md#执行结果)。本次提交包含此前的开发流程调整；两阶段记录中的授权与进度只对应当时，推送和发布另行授权。

## 1. 目标与盘点口径

**工程问题先从 llmdoc 找入口，真实实现由代码与测试证明，用户说明和正式协议仍有稳定地址。** 每个业务规则只维护一处，不把两百多份旧文件照抄成 MDX，不设第二个 archive 树，不按删减百分比验收。

- `git ls-files -z` 基线 1,401 项。清单列全 238 个 Markdown、14 个 MDX，及 28 个相关项（文档图片和表格、HTML、文章文本、LICENSE/NOTICE 等）。不把 CMakeLists、Unicode 数据表、程序资源当成待清理文档。站点样式、脚本和资源保留，检查引用，不改变网站部署。`llmdoc.probes.json` 和 `llmdoc/meta.json` 是检索测试与台账，不属于待删文档。
- `docs/` 与 `winui3/docs/` 目前有 192 + 30 = 222 篇已跟踪 Markdown。按主题和风险初分：**123 篇迁后清理候选 M、21 篇退役候选 R、32 篇保址整理 S、46 篇暂留 H**。即使候选全部通过，两个目录仍留 78 篇；这不是固定配额。全表还包含入口、知识库和保护资产。
- 已检查工作树实际内容，含前次未提交的 9 个规则、导航、MDX 和评测文件。已有 `docs/llmdoc-workflow-plan.md` 和另外五份未跟踪计划均不纳入删除或改写范围。这里的 280 项是逐路径盘点、标题/正文状态初筛、引用扫描和重点抽查，不是对每个历史功能的完成认证。外部书签、发布帖与所有动态链接无法靠仓内扫描穷尽。
- 现有 14 页、87 个精确映射、65 条评测通过。`context --files` 实测应用更新、使用数据、GPU 恢复、适配热更新、初始向导、Rust 协议、MCP 注册这七个代表入口全部未映射。优先补齐可检索的设计依据和测试入口，而非每个类各写一页。

## 2. 信息放在哪里

| 资料 | 权威来源与处理 |
| --- | --- |
| 面向使用者 | `README.md`、`winui3/USER_GUIDE.md` 和官网仍是普通阅读入口，校正过期说明与断链；不用安装 CLI 就能阅读。 |
| 工程知识 | `llmdoc/architecture.mdx` 导航到主题页；每页写触发问题、责任边界、关键调用与失败路径、证据及验证入口。按需在同页记录决策原因和不选替代方案的理由，不收录逐日流水。 |
| 专项规范 | `winui3/docs/` 和 `docs/` 中的公开协议保址；字段、兼容表和错误枚举只写在原文。`code.paths` 精确指向这些文件和对应源码；知识页之间用相对链接，库外可点击链接放 `docs/README.md`。 |
| 暂留与历史 | H 只提炼已证结论，不把未决事项转成现行规则，不以“已确认”代替实际验收。S 保留原地址、被引用的标题或章节号和关键实测，不以空跳转代替。已被取代且无独有价值的版本通过基线 Git 对象追溯。 |
| 工作方式 | 在 `AGENTS.md` 仅补生命周期：先核实、复用已有页面、证据迁移后按确认清单清理，平时默认保址。保留现有风险审批、验证和授权规则；专项旧指南不另设通用计划书门槛。 |

## 3. 按主题迁移，先建目标再去旧件

下表以 `winui3/src/Yomori.App/` 为默认源码根，目标以 `llmdoc/` 为根。带“新增”的为拟建页，若同一问题已有明确归属则合并，不机械扩目录。每批先读完整候选正文和调用链，区分设计、已落地、仍待验、已否决四类信息，再写目标并测试。

| 批次 | 现行源码或证据入口 | 迁移去向和需保留的语义 |
| --- | --- | --- |
| A 架构、任务、日历 | `App.xaml.cs`、`RunSessionOwner.Complete`、`RunBatch.TryCompleteAndRetire`、`CalendarScheduler.DrainAsync`、`CalendarStore.TryClaimMany`、`TaskListEdits.InsertDraft` | 更新架构、`tasks/edit`、`execution/lifecycle`、`execution/remote`、`scheduling/calendar`。分开集合与执行顺序、占用与 ACK、延迟停止与单次结算。核对 `RunnerMemoryChecks`、`CalendarV2Checks`。 |
| B 应用、安装、隐私 | `Services/UpdateService.cs` 的 `CheckAsync`、`TelemetryService.cs`、`TelemetryScriptLogs.cs`、`Views/InitWizardController.cs` 的 `RunAsync` 与 `InitWizardDialog.xaml.cs` | 新增 `application/updates.mdx`、`application/onboarding.mdx`。分清正式/测试渠道、脚本镜像、目录覆盖、用户显式选择和缺字段。隐私原文只引用，不更改采集行为或政策。 |
| C 代理、MCP、脚本 | `Services/YomoriMcpServer.cs` 的注册与分派、`YomoriMcpServer.Runs.cs` 的 `RunStatusAsync`、`Services/AgentProtocol.cs`、`winui3/agent-rs/src/proto.rs`、`ScriptAdaptationUpdates.CheckAsync`、`Models/TaskCompatibilityGuard.cs` | 新增 `execution/mcp.mdx`、`scripts/adaptations.mdx`，补 `environment/preflight` 和 `scripts/catalog`。分开工具发现、监听范围、操作授权、协议版本、代理能力、运行证据；校正 `docs/mcp-agent-integration.md` 里的历史条件队列和旧输入示例。旧 MAS 插件字段与普通 AUTO-MAS 预设分别核实。 |
| D 远程桌面与原生层 | `DirectGpuRecovery.TryBegin/CanPresent`、`SurfaceCoordinator`、`WindowGpuCapture.OpenAsync`、`winui3/src/Yomori.RdpNative/ycn_rdp.c`、`ycn_avc444_gpu.cpp`、`winui3/native-deps/rdp-runtime.lock.json` | 补 `desktop/surface`、`desktop/capture`，新增 `desktop/recovery.mdx`。区别源码和构建实际装载的共享运行时；记录五模式、首帧、旧帧、资源归还与故障恢复，历史 CPU/显存数字保留场景，不能当当前结果。 |
| E Skydive | `SkyWindowChoices.MayStart`、`SkyDelegation`、`CodexObservationGuard.BeginStop`、`UnifiedInputSession`、`SkySampleGate`、媒体收发代码及第三方许可 | 补 `skydive/session`、`skydive/ownership`，新增 `skydive/media.mdx` 与 `skydive/input-evidence.mdx`。按请求、投递、释放、同源新帧与实际效果分层；区分单独探针、独立客户端和产品端到端。过时参数不照抄，不对外放宽权限。 |
| F 日志和交付 | `RunLogFeedback.OnExternalLogLine`、`ExternalLogFilter.CanClaimCapture`、`TaskLogModel`、`RawLogArchive`、`winui3/tests/Yomori.LogChecks`、`.github/workflows/ci.yml` | 补 `feedback/logs`、`development/checks`，新增 `feedback/model.mdx`。文本投影与原始字节档分开，不把模型输出当任务事实，不纳入真实日志或私密数据。核对 `external-log-adapter-guide.md` 的样本规则和旧审批文字。 |

## 4. 删除条件与例外

1. 实施前复核分支、HEAD、暂存区、未跟踪清单，保存本次输入的路径、Git 对象、工作树 SHA-256 和改前副本到会话临时目录。保留现有未提交成果，不能在主工作树实施。若基线变化，只复核受影响文件，新增文件不自动进入删除名单。
2. **删除上限仅为清单 M/R 行**。逐件保留“原路径 → 核实的代码/测试 → 目标页或退役理由 → 引用处理 → 结果”。缺失唯一信息、存在未结验收、来源不明、有并行修改、未跟踪、无法从基线恢复，或被保留文件/代码/发布入口依赖时一律不删。无引用本身不是删件理由。不得按 `*plan*`、时间、目录或 Git 忽略规则批删。
3. 先更新 S 类导航和正式规范，检查所有入链，包括图片、中文路径、编码后路径、章节锚点、注释、项目文件、工作流、测试夹具、探针文件。旧记录彼此相互引用时按组评估；若 H/K 或外部公共入口仍依赖，降级保址。清单中以代码格式列出的路径是基线记录，不是运行引用。保留历史原因、对照条件、否决依据与重要反例，不能用“Git 里有”跳过知识核验。
4. 本次确认只放行此明细内合格文件的有条件清理，作为默认保留原路径的专项例外。K 中除现有知识页以外均不改；H 不改不删。S 只整理文档，无代码、测试源码、构建、安装器、网站、模型、许可或资源改动。不修改其他计划书的审批历史来制造完成结论。新增计划和清单属于本次审查材料，不纳入日常检索或重复复制成另一份档案。
5. 污染、新断链或评测退化时停止相关批次。只用本轮改前副本或已核实的基线对象恢复本轮路径；恢复前再比对工作树，出现并行修改则停下协调，不重置仓库、不覆盖其他工作。不得改写 Git 历史。若后续授权提交，限定清单差异，核实能按删除前提交和原路径找回。

## 5. 已定位的引用风险与验收

- `Yomori.App.csproj:59` 将根 `PRIVACY.md` 嵌入应用；`script-adaptations/build.py:271` 读取图标来源清单；`winui3/tools/package_release.py:517` 引用用户手册。`TaskScopePlanner.cs`、`InitWizardDialog.xaml`、`ycn_rdp.h` 及日志适配器注释引用的原文保址。保留原 65 条本地评测，包括历史文档不应路由到现行页的反向断言。
- 初筛 23 组“来源文件 + 未解析目标”，不是 23 份可删除文档：旧文章图片 10、旧日历入口 4、已撤 MAS 测试路径 4、代码行号写成路径 3、旧 MCP 链接 1、根手册缺失 1（同一目标两处）。核对现行入口并修正；H 中旧投稿等原始材料不擅自改写，单列遗留。仅检查仓内静态引用，不声称已验证外部 URL 或所有动态拼接。
- 分批用官方 `@tokenroll/llmdoc@3.9.0` 的 `new` 创建确需的新页；`validate`、`eval`、`search`、`context --files` 校验。扩充每个新主题的中文问题、文件归属、容易混淆的反向检查。现有 37 个问题继续全部 Top 3；七个缺口路径必须命中正确主题，不靠通配整仓。确认前置知识无环、映射存在且无错误重叠。`status`、`delta` 检查知识影响；增长超阈值先审重复和低价值内容，不改阈值、删探针或伪造台账。未提交实现保持待核实。
- 最终检查本地链接与锚点、`git diff --check`、删除白名单、旧输入哈希和未跟踪隔离。要求现行导航无失效入口、无新增断链、删除件不留活引用、用户仍能直接阅读手册和协议。分别报告实际删除数、迁入目标、暂留原因、评测结果和剩余缺口。文档操作不要求本地编译、连接设备或触发发布。
