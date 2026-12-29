# MCP 任务序号一致性修复计划

状态：已确认。基线为 `refactor/dev38-r2-r4` 的 `c3ac93c1f51350b5a2d530335b540cabc4e74dea`（dev.44）。本次只修 `yomori_tasks` 的任务选择，不修改更新渠道、Skydive 分支、配置格式、代理协议或日历。此修复取代 [R2b 原计划](dev38-r2-r4-plan.md) 中保留筛后编号的要求。

## 原因与期望

完整列表 `YomoriMcpServer.TasksAsync` 与摘要 `BrowseTaskRows` → `McpBrowse.Tasks` 都先排除收尾，再对全部普通任务从 1 编号，最后筛选通道及分页。`McpTaskStart.Start` 和 `TasksAsync` 的 enable/disable 分支却先筛通道，再由 `LegacyQueueQuery.Find` 按局部位置取任务。若 A 有 4 项、B 有 7 项，B 的 `list` 返回 5–11，传 `5` 会选到全局 9。该差异已通过真实列表和离线解析核实，未启动真实脚本。

**目标：同一份队列中，列表返回的 `index` 在 start、enable、disable 中始终指向同一行；通道只能限制可操作范围，不重新编号。**

## 实施

1. 在 `winui3/src/Yomori.App/Application/Runs/McpTaskStart.cs` 的 `LegacyQueueQuery` 统一解析：在配置线程按当前队列顺序生成 `Ordinary` 快照，不包含收尾，保留禁用项。将完整候选和解析过的通道 ID 分开传入。数字先定位全局行，再校验通道；零、负数、越界、溢出或跨通道均拒绝，不回退到局部位置或另一任务。名称、非数字 ID 只在指定通道内匹配，保留 ID 优先、忽略大小写、同名先命中的行为。纯数字按序号处理，纯数字名称请改用任务 ID。
2. `McpTaskStart.Start` 对同一批 `tasks[]` 复用一个快照，全部命中才允许保存和交接；重复引用去重，无效项不启动、不追加、不保存。保留空数组/未指定任务、传输门禁、禁用项副本、收尾补全与日历隔离。`Services/YomoriMcpServer.cs` 的 enable/disable 使用同一解析器，成功才修改启用位及冲刷保存。列表、摘要、分页和 stop 行为不变。
3. 更新工具参数说明、`winui3/docs/mcp-scripts.md` 和 `winui3/CHANGELOG.md`。原先自行使用通道内第 N 项的调用方应改用列表 `index`，长期保存的引用优先使用完整列表的 `taskId`。序号不是稳定身份，重排后需重新查询，不增加新接口或双重猜测。

## 验收与交接

- 在 `winui3/tests/RunnerMemoryChecks/McpTaskStartChecks.cs` 调整旧局部序号样本，新增 A/B 交错、收尾、禁用、同名、跨通道、越界、重复和部分失败样本。用 `McpBrowseChecks.cs` 对照分页索引。B 的 5 必须选中全局 5，11 必须可选，1 必须拒绝；失败时保存、启动、追加、开关修改次数均为零。用 `test_modular_entry_boundaries.py` 固定三个动作都通过同一解析入口。
- 本地仅做无编译回归与 `git diff --check`。所有编译和 C# 行为测试通过 `verify-shared-rdp-rollout.yml` 在独立分支验证；核实远端 SHA、运行 ID、各作业及 `app-package`。不安装、不操作实际账户，不合并 main、不发布。
- 将修复、测试和用户可见日志放在同一独立提交。交付永久 commit 链接及验证运行链接，明确版本基线。另一开发线 `feat/48-skydive-channel@f9abe4d` 仍在 `Services/YomoriMcpServer.cs` 的 `TasksAsync` / `FindTaskByQuery` 内实现解析，需按其原有结构移植规则和测试，不直接合并整条重构分支。若回归不通过，只回退本次编号修复。
