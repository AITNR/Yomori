# 外部 Agent 接入 Yomori

主控「设置 → 开发者」启用本机 MCP。默认回环端点 `http://127.0.0.1:23100/mcp/`，以界面实际地址为准。配置了令牌时使用 `Authorization: Bearer …`，不要写入 URL、日志或工具参数。写入、连接和运行需要允许控制；条件队列还需单独开启。请遵守各游戏的用户协议，用自己的号。

先初始化，再查 `tools/list`。示例是独立请求，不是可直接批量执行的脚本。下文每行 JSONL 是 `tools/call` 的完整 `params`，按实际返回替换尖括号。检查 `result.isError` 和 `result.structuredContent`；不要只读自然语言提示。

```jsonl
{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"desktop-client","version":"1"}}}
{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}
{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"yomori_diagnostics","arguments":{}}}
```

## 1. 定位通道

```jsonl
{"name":"yomori_status","arguments":{"log_lines":0}}
{"name":"yomori_channel_agent","arguments":{"action":"check","channel_id":"<channel>"}}
{"name":"yomori_connect","arguments":{"channel":"<channel>","disconnect":false}}
```

按唯一 ID 匹配。最后一步仅在断开且用户同意时调用；已经在线不要重连。复查 `agentOnline`、`mcpReady` 和版本，不能把桌面已连接当作代理已接单。`yomori_diagnostics` 显示控制权限、队列开关、通道、编辑占用和全局设置。可执行性以该次快照为准。

## 2. 检查安装；下载和本地登记二选一

```jsonl
{"name":"yomori_scripts","arguments":{"action":"catalog","projectId":"okww"}}
{"name":"yomori_scripts","arguments":{"action":"installed","channelId":"<channel>"}}
{"name":"yomori_script_package","arguments":{"action":"download","projectId":"okww"}}
{"name":"yomori_script_package","arguments":{"action":"download","projectId":"okww","confirmation":"<confirmation>"}}
{"name":"yomori_scripts","arguments":{"action":"inspect","operationId":"<operation>"}}
```

先找已有入口和停用任务。仅在未安装时预览，核对版本、地区、包和摘要，获用户确认才再次调用。更新受管安装改用 `update` 并附 `entryId`。通过 `inspect` 查询下载进度，`manual_required` 不代表安装完成。重查 `installed` 获取实际入口。镜像由用户独立选择。

```jsonl
{"name":"yomori_script_package","arguments":{"action":"import_preview","projectId":"okww"}}
{"name":"yomori_script_package","arguments":{"action":"import","projectId":"okww","confirmation":"<confirmation>"}}
```

由用户在主控选择目录、EXE 或 ZIP。核对项目、入口、版本和预设后确认；一次性凭据 120 秒有效。`local_unverified` 不代表官方来源。禁止传入路径、命令行或 URL。登记不启动、不授权、不覆盖。重复登记重新查询 `installed`。

## 3. 首次配置与创建任务

`entries[].readiness` 中入口存在不等于游戏路径、登录、运行环境或副会话访问已经验证。`unknown` 表示没有证据，`available_tasks` 为空且 `task_discovery=unknown` 不是脚本没有任务。普通 ok-ww、ok-ef、SRA、OneDragon 没有可靠内部配置适配时，需要用户在对应副会话完成首启和每日项目确认。禁止仅凭 `task1-exit` 推断每日内容。

```jsonl
{"name":"yomori_script_task","arguments":{"action":"create","projectId":"okww","channelId":"<channel>","entryId":"<entry>","presetId":"<preset>"}}
{"name":"yomori_script_task","arguments":{"action":"create","projectId":"okww","channelId":"<channel>","entryId":"<entry>","presetId":"<preset>","confirmation":"<confirmation>"}}
{"name":"yomori_config","arguments":{"section":"script_settings","channel_id":"<channel>"}}
{"name":"yomori_config","arguments":{"section":"tasks","channel_id":"<channel>"}}
{"name":"yomori_config_edit","arguments":{"action":"task_update","channel_id":"<channel>","task_id":"<task>","expected_revision":"<tasks_revision>","patch":{"enabled":true}}}
```

仅创建缺失任务。编辑已有停用任务用 `update` 加最新 `taskRef`。创建默认停用；最后一条是独立的持久写入，只能在用户授权启用且满足受管任务条件时执行。`taskId` 对应队列 `task_id`，不是 `taskRef`。专用配置只对用户已授权且版本、入口、预设匹配的任务开放，按 [受管设置契约](mcp-managed-script-settings.md) 查询选项和更新，不能套用到普通版本。

## 4. 预检与精确提交

旧包装任务没有项目绑定时，`projectHint` / `project_hint` 只在文件名或展示名唯一匹配时给出，且 `verified=false`。不要用它替代项目授权、路径验证或用户选择。任务级终态明细保留最近 32 条带明细的操作；更早的操作号和队列终态仍保留。

仅在 `capabilities` 含 `selected_tasks_v1` 且工具支持相应动作时选择子集。不支持时停止，不能退回整队。仅支持同一通道 1–128 个唯一、已启用脚本。按配置顺序执行，不按输入顺序执行，不更改原开关。若要完整运行该通道，用 `snapshot` / `start`，不传 `task_ids`。

```jsonl
{"name":"yomori_conditional_queue","arguments":{"action":"snapshot_selected","scope_channel":"<channel>","task_ids":["<task>"]}}
{"name":"yomori_conditional_queue","arguments":{"action":"start_selected","contract":"conditional-queue-v1","controller_id":"<controller>","operation_id":"<unique_operation>","scope_channel":"<channel>","revision":"<revision>","finish_digest":"<finish_digest>","tasks":[{"task_id":"<task>","channel_id":"<channel>","binding_digest":"<binding_digest>"}]}}
```

只有 `executable=true`、`finish_policy=keep`、`task_details` 和 `skipped_task_ids` 符合用户要求才提交。按快照 `tasks` 顺序逐条提取上面三个字段，不自行计算摘要。提交前持久保存 controller、operation 和请求；获得 `run_id` 后一并保存。策略、授权、任务或连接变化需重新预检，不能绕过旧操作核对。

## 5. 监控、停止与恢复

```jsonl
{"name":"yomori_conditional_queue","arguments":{"action":"receipt","controller_id":"<controller>","operation_id":"<unique_operation>"}}
{"name":"yomori_conditional_queue","arguments":{"action":"receipt","controller_id":"<controller>","operation_id":"<unique_operation>","run_id":"<run>"}}
{"name":"yomori_conditional_queue","arguments":{"action":"cancel","controller_id":"<controller>","operation_id":"<unique_operation>","run_id":"<run>"}}
{"name":"yomori_diagnostics","arguments":{"diagnosticId":"<diagnostic>"}}
```

启动响应丢失用第一条找回，不换号重发。`reserved`、`sent`、`agent_accepted`、`agent_terminal` 分别代表预留、已写入、代理接收和终态。`send_unconfirmed`、`unknown` 或未找到不能当作未执行。取消仅在用户授权时使用；继续查同一命令终态。任务 `running` 是代理进度，`ended` / `abnormal` 来自结束事件，不证明业务成功；没有证据时不要推断进程退出、每日完成或奖励领取。

主控重启且 `terminal=false` 时，先用 `recovery_list` 找到旧 Owner，再用 `recovery_inspect` 核对三个 ID。`is_running=false` 不代表代理空闲。仅在用户要求结案且 `can_resolve=true` 时提交 `recovery_resolve`，仍须主控本地人工确认。不要自动重试、代选成功或绕过阻塞。按 [恢复步骤](mcp-conditional-queue.md#重启后的人工核查) 处理。

`tasks[]` 逐项检查 `stage / reason_code / reason / is_abnormal`。`skipped / script_not_found` 表示脚本不存在，未执行该项；不能用后续任务的 `ended` 覆盖它。旧记录缺少事件时保持 `unknown`。

| 诊断 | 恢复 |
| --- | --- |
| `unsupported_side_effect` | 看 `blockers[]`。`rdp_disabled` 检查通道；`finish_not_keep` 核对收尾；`unsupported_task_kind` 不跳过依赖；`uu_fix_pending/running` 等独立连接修正完成再预检。 |
| `task_identity_invalid` | 首次加载自动迁移。必要时经授权调用 `prepare` 并传 `scope_channel`；授权歧义手动核对。 |
| `invalid_selection` / `agent_offline` / `agent_capability_missing` | 重新查启用状态、连接和版本，不自动改任务或重连。 |
| `busy` | 看 `reason`。`editor_dirty`、`subtask_draft`、`drag_active`、`folder_picker` 等待用户处理；短期占用按 `retry_after_ms` 有限重试。 |
| `source_unreachable` / `proxy_error` / `api_rate_limited` | 检查应用网络、代理或限流；不更改全局代理。 |
| `release_not_found` / `asset_not_matched` / `ambiguous_asset` | 核对官方版本、地区和包类型，不猜测下载地址。 |
| `checksum_unavailable` / `hash_mismatch` / `directory_conflict` / `permission_denied` | 不绕过校验；核对来源、已有安装或权限。预览失败编号只在当前进程有限期内可查，过期重新预览。 |

## 全屏观察与绑定输入

在现有 `yomori_status` 确认通道在线后，先调用 `yomori_access_capabilities`。能力结果按当前连接返回，不从 `config.json` 或版本号猜测；离线、未就绪或旧代理只报告不可用。

调用顺序固定为：

1. `yomori_fullscreen_observe`，传 `channel_id`，可选 `region: [x,y,width,height]`。
2. 保存返回的 PNG、`frame_id`、`frame_digest`、`session_generation` 和宽高。
3. 用户明确确认后调用 `yomori_fullscreen_input`，传同一凭据、`action`、`position`、`confirm_input: true`。点击和按键都绑定到最近一帧；不接受裸坐标。
4. 输入成功只表示已派发，不表示应用完成了业务动作。遇到 `FRAME_STALE`、`FRAME_DIGEST_MISMATCH`、`SESSION_GENERATION_CHANGED`、`INPUT_UNCERTAIN` 或释放未知，不要自动重试；重新观察并由用户决定下一步。

`yomori_window_inspect` 可按 `process_exe` 或 `window_ref` 筛选。仅控制本机活动副会话的前台客户区；不自动激活、处理登录或验证码。任务回执的 `current_phase` 来自 `stage`，无法从任务事件核验归属的 `foreground_window`、`script_window` 为 `unknown`。旧窗口和队列接口继续保留。详见[全屏输入限制](../winui3/docs/window-mcp.md)。
