# 本机 MCP：脚本与配置管理

> 先[发现工具](../../docs/mcp-agent-integration.md)，再核对用户授权、运行状态和目标。日历写入有独立令牌检查，不能从本机可连接推断全部操作可用。脚本包安装与[适配数据更新](../../llmdoc/scripts/adaptations.mdx)分开处理。

在主控「设置 → 开发者」开启本机 MCP 后，默认回环地址为 `http://127.0.0.1:23100/mcp/`。不设令牌不等于只读；需要令牌保护时设置 `YOMORI_MCP_TOKEN` 并重启 Yomori，重新连接后核对工具列表及令牌要求。请遵守各游戏的用户协议，用自己的号。

## `yomori_scripts`：脚本包与已登记入口

工具不统一弹出二次确认框。调用前自行核对操作范围；导入时未指定路径仍需手动选择。这里使用 `channelId` 等驼峰字段，不要照搬 `yomori_config` 的字段名。

| `action` | 作用 | 常用参数 |
|---|---|---|
| `catalog` | 查询支持的脚本目录与预设 | 可选 `projectId` |
| `installed` | 查询已识别入口与脚本任务（含实际路径与参数） | 可选 `projectId`、`channelId` |
| `download` | 发起下载；有 SHA-256 时校验。已有安装先查 `installed`，下载成功不代表安装器已执行 | `projectId` |
| `update` | 原地更新受管脚本包 | `projectId`、`entryId` |
| `inspect` / `cancel` | 查询下载进度或取消下载 | `operationId` |
| `import` | 登记本机已装 EXE、目录或 ZIP（传 `path` 直接导入，不传则弹窗选择） | `projectId`、可选 `path` |

## `yomori_config`：一站式配置与代理管理

- 读取示例：`{"action":"get","section":"settings"}`。`section` 每次只传一个值，也可选 `layout`、`appearance`、`notifications`、`materials`、`channels`、`task_library` 或 `calendar`。
- 设置、通道和任务库规则各走当前工具 schema。`expected_revision` 可选，建议先读取同一范围的 `revision`。冲突时重新读取，不移除版本条件重试。删除有编排或环境绑定引用的通道必须通过主控界面预览并明确保留失效引用或改派；MCP 不会级联删除任务或自动转成本地。输入锁定或忙碌时可能被拒绝。
- `task_library` 和 `calendar` 对应日历 V2。`calendar_task_*`、`calendar_rule_*` 写入要求主控已配置令牌并通过验证，不会切换编排模式。`calendar_rule_replace` 替换整份规则时段，不是追加。
- `{"action":"agent_check","channel_id":"<channel>"}` 只读检查。核对 `scope`、`deployment`、`payload_verified`、`agent_online` 和 `mcp_ready`。`agent_deploy` 不是安装器：仅在 `can_register` 时尝试注册登录任务，已注册时返回 `already_registered`。可传检查所得 `revision` 作为 `expected_revision`。收到 `created_needs_verification` 必须复查；注册成功也不代表代理已经在线。

## `yomori_tasks`：按编排定位

1. `{"action":"list","rule":"date","day":"<YYYY-MM-DD>"}` 返回此日期实际生效的时段、通道、零基步骤位置和数字 `revision`；`weekly`、`daily` 可分别选周或每日来源。
2. `preview` 或 `start` 同时给出 `day`、`rule`、`slot_id`、`expected_revision`，并在 `channel_id`（本地为空字符串）或 `all_channels:true` 间二选一。启动只允许今天，需有效令牌。可用升序、唯一的 `step_indices` 指定**单个通道**的脚本步骤；不会因失配扩大为整队。相应的等待与收尾保持有效。
3. `enable` / `disable` 必须指定一个真实（非继承）规则、时段、通道和一个步骤位置，使用有效令牌及预期修订；冲突时重新读取，不按同名任务批量修改。运行时的停止、交接和查询仍按实际批次、实例及通道进行。
4. 旧的按名称或全局序号启动、`yomori_scripts task_create/task_update` 以及 `yomori_config` 的旧 tasks/subtasks 操作均返回 `LEGACY_QUEUE_RETIRED`。用 `calendar_task_*` 管理任务库，用 `calendar_rule_replace` 编辑编排，两者均不会立即执行任务。
