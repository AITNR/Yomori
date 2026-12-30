# 外部 Agent 接入 Yomori

我先在「设置 → 开发者」核对本机 MCP 的实际地址。它只面向本机回环访问。**未配置令牌不代表只读**：不需要时关闭服务，不要把监听端口转发到外网。配置令牌时使用 `Authorization: Bearer …`，不把令牌写进 URL、工具参数或日志。请遵守各游戏的用户协议，用自己的号。

以下示例只做发现和查询，不安装、连接、运行脚本或投递输入。按客户端的 MCP 生命周期完成初始化。先看 `tools/list` 返回的名称和参数，不要直接重放其他版本保存的请求。检查 `result.isError` 和 `result.structuredContent`，不要只看文字提示。

```jsonl
{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"desktop-client","version":"1"}}}
{"jsonrpc":"2.0","method":"notifications/initialized"}
{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}
{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"yomori_status","arguments":{"view":"summary"}}}
```

## 1. 定位通道

我按唯一 ID 匹配目标，核对代理在线、版本、桌面和当前运行状态。看到画面不表示代理已接单。以下 JSONL 各行是独立的 `tools/call` 参数，尖括号内容要换成同一次查询返回的值，不要逐行批量执行。

```jsonl
{"name":"yomori_status","arguments":{"view":"capabilities"}}
{"name":"yomori_tasks","arguments":{"action":"list","day":"<YYYY-MM-DD>","rule":"date","channel_id":"<channel-id>"}}
```

任务摘要必须指定单个通道。分页默认 10 条、最多 50 条，只有摘要支持分页。范围或顺序变化后从头查询，游标不能当任务 ID。普通任务按全局序号选择，停用项仍占位，收尾项不编号。

## 2. 检查安装；下载和本地登记二选一

```jsonl
{"name":"yomori_scripts","arguments":{"action":"catalog"}}
{"name":"yomori_scripts","arguments":{"action":"installed","channelId":"<channel>"}}
```

先找已有安装和停用任务。需要安装或更新时，按[脚本接口](../winui3/docs/mcp-scripts.md)核对项目、版本、来源、安装路径与用户授权，再决定下载、更新或登记本地入口。下载操作号用于查进度，不能当作运行实例号。安装器落地不等于脚本安装完成。

## 3. 首次配置与创建任务

入口存在不表示登录、游戏路径、首次配置和副会话文件权限都符合要求。先确认脚本自己的设置，再通过日历定位目标时段与通道。`yomori_scripts` 只管理脚本包与登记入口；任务库和排期走 `yomori_config`，日历写入与启动要求令牌。不要把退役队列的名称或 ID 当作新版定义或步骤标识。

## 4. 预检与精确提交

运行前核对目标通道、任务范围、顺序、启用状态、收尾方式和当前占用。只在用户授权的范围内发起操作。指定任务无法唯一定位时停止，不改为启动整队。连接或配置变化后重新核实，不沿用先前的就绪结论。

## 5. 监控、停止与恢复

```jsonl
{"name":"yomori_status","arguments":{"view":"run","channel":"<channel>","batch_id":"<batch>"}}
{"name":"yomori_tasks","arguments":{"action":"wait","run_id":"<run>","after_seq":0,"timeout_ms":5000}}
```

已知原 `run_id` 时优先核实该实例。没有它时，等待事件要同时指定 `channel` 和 `batch_id`。按序号推进查询。只查通道可能看到后来的运行。响应丢失、等待超时或 `RUN_NOT_FOUND` 都不证明没有执行，不能换号重发。停止被受理不代表进程已退出，更不代表输入已释放。见[运行证据与结算](../llmdoc/execution/lifecycle.mdx)。

## 全屏观察与绑定输入

查看[窗口操作](../winui3/docs/window-mcp.md)和[共享帧](../winui3/docs/shared-frames.md)。截图、窗口列表、连续帧和实际输入权限分别核对。窗口引用与桌面坐标不可混用。投递成功只说明动作已提交；释放不明确或连接已替换时不重放。Skydive 外部委派还需本机确认，见[会话边界](../llmdoc/skydive/session.mdx)。

## 旧版示例如何识别

当前通用工具表不提供旧 `yomori_conditional_queue`、`yomori_script_package`、`yomori_script_task` 或 `yomori_fullscreen_input` 入口。旧确认票据、操作号和参数不能直接套用到现行接口。诊断、脚本、配置及输入分别从 `yomori_status`、`yomori_scripts`、`yomori_config`、`yomori_input` 的当前 schema 开始核实。工具不存在时停止该操作，不以其他写入方式替代。
