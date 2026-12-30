# Yomori：改用 llmdoc 驱动日常开发，按风险保留计划书

状态：已确认。基线 `7a5dea2`。本轮只修改目标工作树的项目规则、文档和检索评测，不改全局助手配置，不新增 `agent.md`，不提交或推送。

## 1. 为什么不批量迁移

`87bf748` 的 `docs/` 和 `winui3/docs/` 有 190 + 30 份已跟踪 Markdown 文档。`7a5dea2` 新增导航和试点记录，共 222 份（不含本计划和未跟踪文件）。原 220 份中，90 份文件名含 `plan`，另有 92 份含“计划”。这是筛选线索，不是完成状态。

在当前跟踪文件中，按相对路径解析常规 Markdown 内联链接，有 49 份旧文档被指向；按文件名在常见非 Markdown 源码、配置和脚本中检索，另查到 7 份被提及（两组可能重合，不含仓外引用）。例如 `winui3/docs/tasks-by-channel-plan.md` 在 `TaskScopePlanner.cs` 中仍有引用。旧计划可能同时包含历史数字、过期进度和仍有效的兼容规则；文件名、最近更新时间或没有入链都不能作为删除依据。

## 2. 已确认的工作规则（后续以项目根 AGENTS.md 为准）

只调整 `AGENTS.md` 的“工作流程”和“仓库与代码入口”，同步 `docs/README.md` 的导航与示例。项目规则是审批依据，llmdoc 是知识导航，不把临时方案当成已实现事实。

| 场景 | 开工条件 | 记录位置 |
| --- | --- | --- |
| 分析、比较、排障 | 先只读，按问题核实证据，不自动修复 | 聊天回答，不为了留痕写文件 |
| 目标清晰、可回退的日常改动 | 用户已要求实施时，简述范围和检查后直接做，不另等计划确认 | 仅长期规则发生变化才更新对应知识页；纯样式、文案、局部修正通常无需新增页 |
| 需求有歧义、存在互斥方案 | 聊天说明选项、推荐及影响，确认关键取舍后继续 | 默认不单独落盘 |
| 高风险变更或用户明确要求计划 | 动手前在 `docs/` 写或复用一份短计划，给出路径并等确认 | 保留范围、接入点、数据流、失败回退、验收。完成后只把生效结论写回知识库 |

高风险按影响判断，不看文件数量：改变跨域所有权或运行结算、协议兼容、持久数据迁移、输入授权与目标隔离、不可逆批量操作、仓库审批或发布规则。普通跨文件重命名不自动升级。中途才发现风险时，在风险操作之前停下确认；同一范围已确认的计划不重复审批。用户要求先讨论、只检查或不实施时优先遵守。提交、推送、发布、安装、设备操作等仍须各自授权，禁止本地编译等其余规则原样保留。

## 3. 检索、回写和验证

1. 从当前工作树读取 `AGENTS.md`，涉及工程知识时按问题调用固定版本 `npx.cmd --yes @tokenroll/llmdoc@3.9.0`。未知入口用 `search`，已知路径用 `context --files`，按需 `show` 相关页及 `requires`；小问题直接读对应页即可。不得传入凭据、用户日志或其他私密数据。无 CLI、网络不可用或未映射时，直接读 `llmdoc/architecture.mdx`、`docs/README.md` 和相关源码，不因工具缺失自行改全局环境。
2. 沿调用者 → 用例 → 能力接口 → 真实宿主和测试复核。文档偏差记录为待查，不能反过来修改代码迎合过时文档。修改完成后将实际差异与 `status`、`delta` 对照，只处理本任务涉及的主题。任意未映射文件都可能触发深入检查，不能因其他工作树改动或无关计划书而扩展任务。
3. 变更边界、业务规则、协议或验证入口时，更新现有 MDX、`code.paths` 和相应探针。专项协议只维护一处，MDX 只写必要约束和仓库相对路径。知识库外可点击链接放在 `docs/README.md`，避免 `link.invalid-path`。不为每次改动新增日记、版本快照或第二份计划。
4. 知识库改动运行 `validate`、`eval` 并抽查实际 `search` 和 `context`；其他改动仍按业务范围验收。`fingerprint --update` 只能针对已核验且对应代码已进入当前 HEAD 的页面，工作区代码还没提交时不冒充已核实；无提交许可就保留待复核状态。禁用自动 `llmdoc commit`、无条件 `--all` 和无关文件暂存。CLI 不可用时明确报告未完成的校验。

## 4. 旧文档首批处理（不移动原件）

- `docs/README.md` 分开列出现行指南、专项规范和历史记录，补一组“历史问题 → 当前入口”。`docs/overview.md`、`docs/helptip-hover-delay-plan.md` 等保留为历史，不复制进检索库，也不凭标题改为“已完成”。
- `docs/dev49-r17-r22-plan.md`、`docs/dev569-r23-r29-architecture-reduction-plan.md` → 检查 `RunSessionOwner.Complete`、`RemoteDispatch.ConfirmCommandAcceptedAsync` 和 `RunSessionOwnerChecks`，只把尚缺的结算、回执约束补入 `llmdoc/execution/lifecycle.mdx` 或 `remote.mdx`。
- `docs/skydive-domain-integration-plan.md` → 对照 `SkyWindowChoices.MayStart`、`CodexObservationGuard.BeginStop` 及现有 `llmdoc/skydive/`，核实占用与授权。不将“合并未提交”等当时状态当成当前状态。
- `docs/mcp-agent-integration.md`、`winui3/docs/agent-protocol.md`、`winui3/docs/external-log-adapter-guide.md` 保留为专项原文。按职责把协议、指南路径关联到最贴近的现有知识页，不复制参数表。用 `llmdoc/development/checks.mdx` 关联 `AGENTS.md` 和 `docs/README.md`，说明工作流入口，不在多处重复维护审批门槛。
- 其余文档随对应业务变更逐步复核。本次不重排目录、不批量改旧页、不处理五份并行任务计划，不增加插件、自动钩子、CI 工具或产品依赖。

## 5. 验收与回退

- 用四个场景走查：只读分析不写文件；修改悬停延迟直接实施；调整代理协议兼容性或输入授权先确认；用户明确要计划时仍先交计划。核对根规则和导航没有互相冲突、没有隐含 Git 或设备授权。
- 保留 `llmdoc.probes.json` 原 47 条预期，新增流程检索、规则与专项文档路径归属、历史计划不误映射的反向检查。验证 `context --files AGENTS.md docs/README.md winui3/docs/agent-protocol.md` 不再像当前基线一样三项全部未映射；逐项核对预期归属。`validate` 无错误，`eval` 全部通过，复核本地链接、源码路径和 `git diff --check`。
- 只检查本轮白名单差异；任一规则冲突、引用失效或并行修改时，停下对应操作，保留用户改动，必要时仅撤回本轮相关段落。无产品改动，无需编译、安装、重启或修改用户更新日志。
