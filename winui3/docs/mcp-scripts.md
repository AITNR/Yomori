# 本机 MCP：脚本与配置管理

在主控「设置 → 开发者」开启「本机 AI 接入（MCP）」后即全面放权给本机 AI，默认免令牌直连 `http://127.0.0.1:23100/mcp/`（如需令牌保护，设置环境变量 `YOMORI_MCP_TOKEN` 后重启 Yomori）。请遵守各游戏的用户协议，用自己的号。

## `yomori_scripts`：一站式脚本管理（免二次确认）

| `action` | 作用 | 常用参数 |
|---|---|---|
| `catalog` | 查询支持的脚本目录与预设 | 可选 `projectId` |
| `installed` | 查询已识别入口与脚本任务（含实际路径与参数） | 可选 `projectId`、`channelId` |
| `download` | 直接下载并安装脚本包（有 SHA-256 时自动校验，上游未提供时仍允许下载） | `projectId` |
| `update` | 原地更新受管脚本包 | `projectId`、`entryId` |
| `inspect` / `cancel` | 查询下载进度或取消下载 | `operationId` |
| `import` | 登记本机已装 EXE、目录或 ZIP（传 `path` 直接导入，不传则弹窗选择） | `projectId`、可选 `path` |
| `task_create` | 一步创建脚本任务（默认 `enabled: true`，可直接指定 `path`、`presetId`、`args`） | `projectId`、`channelId`、`entryId` 或 `path` |
| `task_update` | 直接修改已有脚本任务（不限启用状态或子任务） | `projectId`、`channelId`、`taskId` 或 `taskRef` |

## `yomori_config`：一站式配置与代理管理

- 读配置：`{"action":"get","section":"settings|layout|appearance|notifications|materials|channels|tasks|subtasks"}`（读取 `tasks`/`subtasks` 直接返回脚本路径和启动参数；凭据管理器密码不外泄）。
- 改配置：直接调用 `settings_update`、`layout_update`、`appearance_update`、`notifications_update`、`channel_create`/`channel_update`/`channel_remove`、`task_create`/`task_update`/`task_reorder`/`task_remove`/`task_move`、`subtask_create`/`subtask_update`/`subtask_reorder`/`subtask_remove`/`subtask_bind`——**无需先查 `expected_revision`、无需二次确认、无需先停用任务或断开通道**。
- 代理预检与部署：`{"action":"agent_check","channel_id":"..."}` 与 `{"action":"agent_deploy","channel_id":"..."}`，一步完成。

## `yomori_tasks`：任务队列启停

- `list`：查看全部或指定 `channel` 的任务。
- `start`：启动全部任务，或传 `channel` 仅启动单个通道，或传 `tasks`（任务 ID/名称/序号数组）仅运行选中任务（不改动其它任务的启用开关）。
- `stop`：停止全部队列，或传 `channel` 仅停止单个通道。
- `enable` / `disable`：按任务 ID、名称或 1 基序号开关任务。
