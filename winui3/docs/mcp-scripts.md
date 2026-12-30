# 本机 MCP：脚本与配置管理

> 先[发现工具](../../docs/mcp-agent-integration.md)，再核对用户授权、运行状态和目标。日历写入有独立令牌检查，不能从本机可连接推断全部操作可用。脚本包安装与[适配数据更新](../../llmdoc/scripts/adaptations.mdx)分开处理。

在主控「设置 → 开发者」开启本机 MCP 后，默认回环地址为 `http://127.0.0.1:23100/mcp/`。不设令牌不等于只读；需要令牌保护时设置 `YOMORI_MCP_TOKEN` 并重启 Yomori，重新连接后核对工具列表及令牌要求。请遵守各游戏的用户协议，用自己的号。

## `yomori_scripts`：脚本包与旧版队列

工具不统一弹出二次确认框。调用前自行核对操作范围；导入时未指定路径仍需手动选择。这里使用 `channelId` 等驼峰字段，不要照搬 `yomori_config` 的字段名。

| `action` | 作用 | 常用参数 |
|---|---|---|
| `catalog` | 查询支持的脚本目录与预设 | 可选 `projectId` |
| `installed` | 查询已识别入口与脚本任务（含实际路径与参数） | 可选 `projectId`、`channelId` |
| `download` | 发起下载；有 SHA-256 时校验。已有安装先查 `installed`，下载成功不代表安装器已执行 | `projectId` |
| `update` | 原地更新受管脚本包 | `projectId`、`entryId` |
| `inspect` / `cancel` | 查询下载进度或取消下载 | `operationId` |
| `import` | 登记本机已装 EXE、目录或 ZIP（传 `path` 直接导入，不传则弹窗选择） | `projectId`、可选 `path` |
| `task_create` | 一步创建脚本任务（默认 `enabled: true`，可直接指定 `path`、`presetId`、`args`） | `projectId`、`channelId`、`entryId` 或 `path` |
| `task_update` | 修改指定通道已有的脚本任务；入口优先取 `entryId`，其次取 `path`，否则沿用原路径。子任务另走配置工具 | `projectId`、`channelId`，另选 `taskId` 或 `taskRef` |

## `yomori_config`：一站式配置与代理管理

- 读取示例：`{"action":"get","section":"settings"}`。`section` 每次只传一个值，也可选 `layout`、`appearance`、`notifications`、`materials`、`channels`、`tasks`、`subtasks`、`task_library` 或 `calendar`。
- 旧队列用 `{"action":"get","section":"tasks","channel_id":"<channel>"}` 查普通任务，指定 `task_id` 查详情。`subtasks` 必须同时指定 `channel_id` 和父任务 `task_id`。返回值可能包含路径和启动参数，不要复制到公开日志。
- 写入按工具定义选择设置、通道、任务或子任务动作。`expected_revision` 可选，建议先读取同一范围的 `revision`；跨通道移动还可核对 `target_revision`。冲突时重新读取，不移除版本条件重试。删除通道会级联删除对应任务；输入锁定或忙碌时可能被拒绝。
- `task_library` 和 `calendar` 对应日历 V2。`calendar_task_*`、`calendar_rule_*` 写入要求主控已配置令牌并通过验证，不会切换编排模式。`calendar_rule_replace` 替换整份规则时段，不是追加。
- `{"action":"agent_check","channel_id":"<channel>"}` 只读检查。核对 `scope`、`deployment`、`payload_verified`、`agent_online` 和 `mcp_ready`。`agent_deploy` 不是安装器：仅在 `can_register` 时尝试注册登录任务，已注册时返回 `already_registered`。可传检查所得 `revision` 作为 `expected_revision`。收到 `created_needs_verification` 必须复查；注册成功也不代表代理已经在线。

## `yomori_tasks`：任务队列启停

- `list`：查看全部或指定 `channel` 的任务。
- `start`：启动全部任务，或传 `channel` 仅启动单个通道，或传 `tasks`（任务 ID/名称/序号数组）仅运行选中任务（不改动其它任务的启用开关）。
- `stop`：停止全部队列，或传 `channel` 仅停止单个通道。
- `enable` / `disable`：按任务 ID、名称或 1 基序号开关任务。

`start`、`enable`、`disable` 使用 `list` 返回的全局 `index`（从 1 开始，不计收尾项）。筛选通道和翻页都不会从 1 重新编号。例如 B 通道显示 5–11，传 `channel: "B", tasks: ["5"]` 选中列表的第 5 项；传 `"1"` 会因不属于 B 而拒绝。批量启动中有任何一项无效，整批都不会启动。

纯数字按序号解析。若任务名是数字，或需要跨队列调整保存引用，请优先使用完整列表中的 `taskId`；调整顺序后请重新查询 `index`。
