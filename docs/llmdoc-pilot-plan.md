# Yomori：使用官方 llmdoc 构建工程知识库（PR #52 试点）

状态：已确认，文档与本地检索验收完成。目标分支 `codex/modular-architecture-20261228`，计划基线 `87bf748`。仅交付开发文档和检索评测，不改产品、编译流程或用户环境。

## 1. 范围与来源

- 在仓库根使用官方 `@tokenroll/llmdoc@3.9.0`，不 fork。用 CLI 创建和维护 `llmdoc/`，用中文编写可检索的现行设计说明。根目录增加 `llmdoc.probes.json`；仅在确有需要时加入最小 `llmdoc.config.json` 及 `.gitignore` 中的 `/.llmdoc-tmp/`。新增 `docs/README.md` 作为短导航，指向现行架构、专项协议和历史计划，明确 `docs/overview.md` 是早期迁移报告。
- 不搬迁、批量转换或删除 `docs/`、`winui3/docs/` 下已有的 220 份已跟踪 Markdown 文档；不收录其他任务未跟踪的计划书。保留 `winui3/docs/agent-protocol.md`、`winui3/docs/window-mcp.md`、`winui3/docs/external-log-adapter-guide.md` 等专项原文。知识页只说明适用边界和入口，不复制协议字段表、历史实施过程或用户手册。
- 不写入全局 Skill、Hook、模型设置或 `AGENTS.md`；不引入远端知识源、向量数据库、应用依赖或 CI 门禁。无用户可见行为变化，不添加测试版更新日志条目。

## 2. 首批内容与源码接入点

路径以 `winui3/src/Yomori.App/` 为基准。先写根 `architecture.mdx`：从 `App.xaml.cs` 的共享实例装配、页面/MCP 窄接口追到 Application、`../Yomori.Core/Domain/` 和真实宿主，说明四层不是四个进程。每域一篇入口，高风险链路另写短页，目标 15 篇左右；主题只用一级目录。每篇写明问题、责任人（类/方法）、调用顺序、关键限制、失败路径及验证入口。

| 主题 | 从这里核实 | 必须解释的问题 |
| --- | --- | --- |
| 任务管理 | `Application/Editing/TaskListEdits.cs` 的 `InsertDraft`、`Services/ScriptSetup.cs` 的 `SaveEdit` | 实际插入与 `Order`、撤销和运行态限制有何不同？ |
| 计划调度 | `Application/Scheduling/CalendarScheduler.cs`、`Application/Scheduling/CalendarDispatch.cs`、`Services/CalendarStore.cs` 的 `TryClaimMany` | 如何认领、避免重复派发、处理等待回执？ |
| 脚本管理 | `Application/Editing/ScriptPackageWorkspace.cs`、`Views/TasksPage.ScriptCatalog.cs` | 如何从选择脚本进入安装、更新和任务草稿，异步返回时如何复验？ |
| 执行环境 | `Application/Runs/AgentPreflight.cs` 的 `EnsureAsync`、`Services/AgentSessionServer.cs` | 代理在线、目标就绪、命令已接收有何区别？ |
| 任务执行 | `Application/Runs/RunSessionOwner.cs` 的 `AuthorizeRemote`、`Complete`，`Application/Runs/RemoteDispatch.cs` 的 `ConfirmCommandAcceptedAsync`、`BuildSessionCompletion` | 谁持有批次？未知 ACK 为什么不重发？停止受理和结算如何区分？ |
| 远程桌面 | `Services/SurfaceCoordinator.cs`、`Services/SurfaceWindowLease.cs`、`Services/WindowGpuCapture.cs` | 窗口接管与断连如何区分？怎样核验 GPU 取帧和释放？ |
| 日志与反馈 | `Application/Feedback/RunLogFeedback.cs`、`Services/ExternalLogFilter.cs` 的 `CanClaimCapture` | 整理展示、原始归档、截图与任务终态如何分离？ |
| 应用管理 | `Application/Configuration/ConfigSaveCoordinator.cs` 的 `TrySaveEdit` | 谁写盘、失败如何回滚、何时仅刷新展示？ |
| AI 操控 | `Application/Skydive/CodexSessionCoordinator.cs`、`Application/Skydive/HeaderSession.cs` 的 `PrepareHeaderAsync`、`Services/CodexObservationGuard.cs` 的 `BeginStop` | 如何复验目标、限制授权、共享占用并处理未确认释放？ |

另设开发验证入口，指向 `winui3/tests/RunnerMemoryChecks/`、`winui3/tests/CalendarV2Checks/`、`winui3/tests/DiagnosticChecks/` 和 `.github/workflows/ci.yml`。区分源码断言、云端行为测试和实机证据。计划中的设计若与实现冲突，按目标提交的实际代码及测试记录，不将历史结论当作当前事实。

## 3. 建库与更新流程

1. 重新 fetch 并核对 PR 仍开放、分支及祖先关系、暂存区和未跟踪清单。使用现有 Node.js 与 `npx.cmd --yes @tokenroll/llmdoc@3.9.0`（下称 `llmdoc`），将 npm 缓存置于会话 scratch。先验证版本及各命令 `--help`，不全局安装、不在项目生成 Node 工程。仅使用官方已发布的 CLI，不在本机编译 Yomori。
2. 用 `llmdoc new` 创建根页和主题页骨架。源码和生产测试 → 逐条核实责任、异常和验证方法 → 填入 MDX。按实际 schema 维护 `code.paths` 精确相对路径和 `relations.requires` 前置知识；不让根页通配整个源码树，不将一份大型主 VM 映射到全部主题。中文业务表达与代码符号并列，链接原始规范。
3. `llmdoc validate` 校验结构，`llmdoc index` 列出元数据，使用 `search` 按需建立缓存，并通过 `context --files` 和 `eval` 实测。通过 `status`、`delta` 检查变更范围；仅对已核实页面按官方 CLI 规则建立或更新 `llmdoc/meta.json`，不能全仓无条件标记已核实。知识台账操作与 Git 提交分开，禁止工具自动暂存无关文件。
4. 文档维护原则：业务语义或所有权改变时同步复核对应主题；只有样式或实现细节改变时不机械重写。原始源码、测试和协议是核验依据，知识页提供导航，不替代读源码。

## 4. 验证和异常边界

- 固定探针集：至少 30 条中文概念问题，每域至少两条，包含“没收到回执能不能再发一次”“停止后为什么还不能接管”“日历如何防止同一时段重复启动”等；在 `llmdoc.probes.json` 预设期望知识页。另设每域至少一条文件映射和至少三条排除误关联的反向探针。先定预期再调文档，不用文件名充当全部自然语言问题。
- 验收：官方校验无错误；概念题前 3 名命中率至少 90%，按实际 `search` 排名统计，不把 `eval` 总通过率当作 Top 3。文件关联、反向探针及关键安全约束题全部满足预期。记录实际分母、未命中问题和 CLI 版本。检查本地链接、源码路径、关键符号、依赖循环和 `git diff --check`，抽查高风险链路能从问题追到测试。
- 包不可用、CLI 格式不符或 Windows 路径异常时，先通过固定版本帮助及官方源码定位，不伪造索引和测试结果。发现源码漂移或并行任务碰到同一路径时停下相应内容重新核对；试点未达标先修正文档并复测，不能解决则报告缺口，不作为已通过提交。
- 不读取用户运行数据，不复制凭据、账户、工作机绝对路径、截图或真实日志。禁止提交 `.llmdoc-tmp/`、npm 缓存、临时探针输出或第三方插件文件。

## 5. PR 交付

用户确认后实施并按本次授权交付。提交前核对完整白名单和实际暂存差异，仅包含本计划、文档导航、知识页、必要的台账/配置和探针。保留原有 5 份未跟踪计划及任何新增无关改动。远端若有推进，先核对差异与祖先关系，不强推。以独立文档提交快进推送 PR #52 的源分支，复查远端 SHA、PR head 及自动触发的检查；不合并 main、不发布、不安装。若 PR 已关闭或目标变化，停止推送并报告。

## 6. 试点验收记录

- 在 `87bf748` 使用 Node.js 24.14.1 和 `@tokenroll/llmdoc@3.9.0`。通过 `new` 建立 14 篇中文知识页，覆盖九域和开发验证。`docs/README.md` 提供协议及历史计划入口；既有文档未迁移。CLI 默认配置即可使用。
- 实际 CLI 不接受 `index build`；`search` 会在 `.llmdoc-tmp/` 建缓存。MDX 正文的相对链接只允许指向知识库内页面，因此跨库引用使用仓库路径和 `code.paths`，专项原文从导航进入。
- `validate` 通过；40 个本地链接和 78 个源码、测试及工作流映射均存在。`eval` 通过 47/47，其中中文概念 30、文件归属 14、排除错误关联 3。
- 对固定问题逐条执行 `--json --limit 3 search`：首位 29/30，前三 30/30，均为词法检索。“代理在线就能直接派发吗”首先返回日历，预检页排第二。没有前三名未命中项。结果仅代表这组工程问题，不衡量自由问答正确率或实际 Token 节省。
- 本轮只检查文档、映射及检索；文中列出的产品测试是后续验证入口，不表示本轮执行了真机操作。
