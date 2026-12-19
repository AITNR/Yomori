# MCP 受管脚本设置

## 授权与生效范围

1. 在「设置 → 开发者」开启「本机 AI 接入（MCP）」和「允许控制」。服务仅监听回环，默认免令牌；同机其他会话的程序也可能访问。主控启动前显式设置 `YOMORI_MCP_TOKEN` 后，条件队列、代理检查与部署、配置写入（含子任务绑定、启用和脚本设置）均需正确的 `Authorization: Bearer`。只读配置接口不变。代理部署仍需预检和单独确认。
2. 在「脚本授权」一行点击「管理」，核对通道、任务、预设、路径及 SHA-256。仅选择自己确认支持该参数协议的包装程序，放在其他用户不可写的本地固定盘目录中。可同时授权同一摘要、符合预设和启动要求的其他任务，确认页列出本次范围，不自动授权以后新增的程序。确认时才补齐缺失的任务 ID。随时可撤销选中任务，无需手改 JSON。
3. 支持既有 `managed_script_profiles`。当前适配器为 OKWW-DualPC 1.0.0 的 `daily-activity-v1`、`remaining-natural-sixty`，`tacet_domain` 可选 `chenxin`、`fangqing-xifeng`。原版 OKWW 不实现此协议，不能通过选择预设获得支持。要求直接等待进程、超时终止并继续；不接受已有启动参数、退出清理、外部日志、子任务和启动输入。不会自动改写这些选项。
4. 保存仅修改主控配置，不写第三方文件、不启动程序。开启「允许 AI 按通道启动任务」，重新取得快照后，冻结命令才接收 `--yomori-managed-settings-v1 <domain> <revision>`。包装程序应拒绝无效或缺失参数。普通启动不注入这些参数。「AI 修改脚本设置时二次确认」由客户端再次提交确认请求，不会弹窗要求用户批准。关闭它只影响受管设置更新与回滚，不取消版本检查或其他工具的确认。

## 调用

- `yomori_config` 传 `section: "script_settings"` 和 `channel_id` 列登记项，支持 `limit` / `cursor`。列表只列标识，不代替实际入口校验。再带 `task_id`、`script_id`、`preset_id` 查 `settings`、`options`、`revision`、`confirm_edits`、`queue_enabled`、`applies_to`。
- `yomori_config_edit` 传 `action: "script_settings_update"`、上述四个标识、`expected_revision` 和 `patch: {"tacet_domain":"fangqing-xifeng"}`。若返回 `confirmation_required`，核对预览后原样重发并附上 `confirmation`。回滚使用 `script_settings_rollback` 和最新版本，不带 patch。回滚产生新版本，旧队列快照不再有效。
- `MCP_SCRIPT_SETTINGS_CONFLICT_*` 表示静态启动条件不兼容；`ENTRY_CHANGED` 表示入口无法验证，请重新核对。在线状态、队列忙碌和收尾方式仍由启动流程复查。
- MCP 受管归档更新只有在来源和包摘要已校验、原入口符合旧授权、新入口匹配归档且适配器支持目标版本时才刷新原授权。不按版本标记或程序名称推断信任。当前目录没有 DualPC 包，手动更换包装程序后请在界面重新核对。

## 开发验证

`ManagedScriptSettings.Adapters` 描述 v1 的单个枚举字段、预设、兼容版本和参数格式，工具 schema 与处理器共用。新增适配器需核对真实参数契约；不开放路径、命令或凭据。运行 `dotnet run --project winui3/tests/RunnerMemoryChecks` 检查本机访问策略、分页、确认、回滚、冲突、升级和无害进程参数。隔离测试不代表已运行真实游戏。
