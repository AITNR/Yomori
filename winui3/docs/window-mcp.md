# 本机 MCP：自适应显存截图、显存帧流与键鼠控制

## 单任务交接与退出验收（代理 3.2.31 起）

仅对已连接的本机副会话，在 `view=run` 得到 `state=running`、`batchId`、`currentRunId` 后使用。全部请求固定同一个随机保密 `X-Yomori-Input-Client`，每个新决定使用不同的随机 `request_id`（均为 32 位小写十六进制 UUID）。下列示例为 `yomori_tasks` 参数，标识替换成真实返回值：

```json
{"action":"handoff","channel":"example","batch_id":"aabbccddeeff","run_id":"0123456789abcdef0123456789abcdef","request_id":"fedcba9876543210fedcba9876543210"}
```

- `handoff` 在安全监控点停止本项登记脚本；`review` 仅适用于直接进程监控，预约本次脚本自然退出后、关游戏前验收，不写入任务配置。两者互斥。只允许已确认启动、单一已登记脚本、无并行子任务、无卡死监督作业且没有此前留运行项的场景。不满足时返回 `HANDOFF_NOT_READY` 或 `HANDOFF_UNAVAILABLE`，不降级到全停。
- `{"requested":true,"confirmed":false,"next":"wait"}` 只是受理（节选）。通过 `wait`/`view=run` 等待 `state=handoff`，核实 `scriptExited`、`gameAlive` 和 `inputReleased`。`inputReleased` 的按需复查仅代表同一代次的代理输入空闲，不证明外部进程退出或业务完成。交接期间只允许申请方使用 `yomori_input` 和**原副会话前台窗口**的新鲜 `window_ref`；不允许桌面输入，其他通道独立运行。
- `continue` 记录人工处理后继续，`skip` 记录跳过，`restart` 从头重新启动本项并产生新 `runId`。调用参数同上，替换 action 和请求编号。旧尝试在 `previousAttempts`，不会重跑已结束项。当前没有通用检查点恢复，`resume` 不会冒充恢复。重复的同一请求返回原受理结果，不能代替状态查询。
- 有效期从申请开始计时，最多 120 秒，含等待脚本自然退出的时间。尚未进入交接时，验收预约过期或连接中断即失效，仍按原任务策略收尾。已进入交接后，不能核实退出、原连接失效或超时，不自动接着派发。释放回执缺失时，下一项决定会先核验原代理是否空闲；复查不通过仍拒绝操作。`HANDOFF_UNCONFIRMED` 不得盲目重发。不能根据退出码或继续决定判定业务成功。
- `detail=true` 的增量事件中，`script_log` 仅提供已识别的通道日志类别，`runId` 为空，不按任务名关联。原始文本仍保留在本机。心跳不推进有效进度，真实任务事件注明 `progressSource`、`progressConfidence` 和 `progressAgeMs`。缺少业务证据时显示未知。

## 按通道查询执行证据（代理 3.2.29 起）

`yomori_tasks {"action":"start","channel":"example","tasks":["<持久任务ID>"]}` 返回的 `batchId` 表示受理批次，预检仍可能失败。以下 `<batch>` 替换为返回的 12 字符 `batchId`，`<run>` 替换为对应的 32 位小写十六进制 `runId`，不要填任务 ID。

旧队列和日历的执行记录均可查；查询不启动任务、不改配置。用 `yomori_status {"view":"run","channel":"example","batch_id":"<batch>","detail":true}` 读取状态和各项 `runId`；本机组用 `local`。`taskId` 来自执行快照，未配置的等待或收尾项不虚构持久 ID。`kind=finish` 是收尾。按 `run_id` 选择历史项时，`currentRunId` 仍指向该执行组最后观察到的项。

`yomori_tasks {"action":"wait","run_id":"<run>","after_seq":7,"timeout_ms":5000}` 传上次的 `next_seq`。仅在游标与当前序号相等、执行组未结束且指定实例仍活动时等待新事件；没有 `run_id` 时须同时传 `channel` 和 `batch_id`。超时 `changed=false`，游标落后且 `gap=true` 时重读快照。最多同时等待 16 个请求，每次最多 15 秒。按执行组保留最近 128 条脱敏事件，单次最多 64 条。重启或记录淘汰后 `RUN_NOT_FOUND` 不表示任务未执行。事件不返回原始脚本输出。

`stop_script_only=true` 仅支持明确指定配套代理通道。`stopped` 兼容旧字段，仅等于 `requested`，不是退出证明。通过 `view=run` 查询 `scriptExited`（已登记脚本）、`gameAlive`（可核验的受保护目标）、`inputReleased` 和 `exitCode`。缺字段或 null 表示未知，第三方脚本仍可能自行退出或关闭子进程。`ended` 表示执行结束，不证明每日目标完成；心跳与耗时不是进度，`businessOutcome` 无验收证据时为 `unknown`。

## 窗口与输入回执（配套代理 3.2.28 起）

用 `yomori_status {"view":"capabilities"}` 检查能力。列窗的 `window_id` 和 `window_generation` 用于同一连接内核对匿名身份，不是操作凭据。`window_ref` 是短期引用，`expires_in_ms` 为剩余时间，最长 30 秒；重复枚举可能返回同一引用或新引用。激活同一窗口不续期。窗口销毁、重建、DPI 变化、停止或换代后重新核对；不能按进程名或坐标替代原引用。过期中止后续输入，仍释放已按下的键。显式 `window_ref` 即使省略 `adapter_luid` 也要核验；`access` 与 `for_input` 不得冲突。

需要事后查询时，在输入和查询中发送同一保密的 `X-Yomori-Input-Client`（随机非零 UUID，32 位小写十六进制）。每次新操作使用独立的 `request_id`。例如向已授权的前台窗口发 Esc：

```json
{"channel_id":"example","request_id":"0123456789abcdef0123456789abcdef","target":{"scope":"window","window_ref":"<原引用>"},"commands":[{"type":"press","keys":["esc"],"ms":100}]}
```

只读查询 `yomori_status {"view":"input_request","channel":"example","request_id":"0123456789abcdef0123456789abcdef"}`。已完成返回原工具结果（包括 `isError`）；处理中为 `pending`。未命中、监听器更换、调用方不符或代次变化为 `unknown`，不是未派发证明。账本仅在当前主控实例内有效，满额拒绝新请求。不要以重发代替查询。

失败保留 `content` 错误码，检查 `structuredContent`，例如 `{"success":false,"error":"INPUT_TARGET","reason":"reference_expired","stage":"target_validation","delivery":"not_dispatched","dispatched":0,"held":0,"released":true,"release_verified":true,"retry_safe":false}`（节选）。`delivery` 还可能为 `partial`、`dispatched`、`unknown` 或纯等待的 `no_input`。`released` 仅说明本次输入释放，不证明窗口发生预期变化，不保证没有其他控制方。无法核验时计数或释放字段可为 null；不自动重放。旧代理保留基础输入，不能提供新证据时按未知处理。更新主控和代理后重新连接。


在「设置 → 开发者」开启「本机 AI 接入（MCP）」后，本机 MCP 服务对外提供 **10 个精简核心工具**：

`yomori_status`、`yomori_connect`、`yomori_screenshot`、`yomori_frames`、`yomori_input`、`yomori_window`、`yomori_tasks`、`yomori_stop`、`yomori_scripts`、`yomori_config`。

## 显式激活窗口

先通过 `yomori_window` 的 `list` 在目标通道核对进程和窗口，遇到同名或结果不唯一时停止，不猜测对象。只有明确授权切换前台后才使用 `activate`，字段以当前主控返回的工具定义为准。主控与代理之间的能力检查见[通信协议](agent-protocol.md)。

激活改变的是窗口焦点，不是输入授权。目标变化时重新检查前台和当前窗口引用，重新取帧，不把旧图上的位置或旧租约用于新窗口。调用失败或结果未知时不重复提交。参见[输入与释放证据](../../llmdoc/skydive/input-evidence.mdx)。

## 1. 自适应显存直连截图（`yomori_screenshot`）

适合大模型及常规 AI 看图：
- `direct_gpu` 模式下，优先直接从 WGC GPU 显存抓取 1:1 原始像素 PNG（支持 `xywh` 显卡侧裁剪与 `max_width` 缩放），**完全不经过 FreeRDP 压缩**，也不依赖主控预览窗口。
- 直连桌面截图失败时可能回退到代理截屏。核对 `source`（`direct_gpu` / `agent_fallback` / `agent`）。
- 传入 `process_exe`（例如 `"Client-Win64-Shipping.exe"`）时截取该进程窗口客户区，不套用桌面裁剪和缩放。直连模式用 `direct_gpu_window`，目标不唯一、连接变化或显卡核验失败时返回错误；非直连模式可使用 `agent_window` 或 `agent_window_fallback`。两者都不改截整屏。
- 无 5 秒票据限制、无整屏 SHA-256 比对打回。

## 2. 统一 GPU 显存帧流（`yomori_frames`）

适合本机高频视觉脚本 / C++ / Python GPU 推理程序零拷贝读取 D3D11 纹理或 BGRA8 共享内存：
- **拉帧订阅**：`action` 为 `open` / `acquire` / `release` / `close`，支持 `scope: "channel" | "window"`、`format: "d3d11" | "bgra8"`。更新主控和通道代理（3.2.27+）并重连后，本机直连通道无需打开多画面，也不必手填 `adapter_luid`。第一次 `acquire` 传 `after_seq: 0`，每次 `release` 传对应的 `source_seq`，不用时 `close`。旧代理不支持独立通道流时请升级。
- `yomori_skydive.targets` 也不要求预览已挂载，枚举只查显卡与窗口元数据。`status.fps` 为任务期目标 **8 FPS**，不是实际接收帧率。外部任务仍须本人在顶栏确认。
- **双槽只读窗口管道**：`pipe_open` 必填 `client_pid` 和 `window`（含 `channel_id`、`process_exe`、`adapter_luid`）。`pipe_status`、`pipe_close` 使用 `stream`。控制请求走 MCP，逐帧借还通过本机命名管道，无需逐帧 HTTP 请求。见[共享帧](shared-frames.md)和 `winui3/tools/frame-sdk/window_pipe.hpp`。
- 为保持向后兼容，`tools/call` 仍兼容旧工具名 `yomori_window_frames_open` 与 `yomori_frame_stream`。

## 3. 唯一键鼠入口 `yomori_input`

这是不兼容更新。更新主控和代理、重新连接通道，再让客户端刷新 `tools/list`。旧的顶层 `action` 不再执行，也没有 `input_v2` 或 `action: execute` 入口。单步和连续操作均使用以下四个字段。`yomori_input` 不用 Skydive 登录，不开麦、不启动云端；只有明确要委派自然语言任务时才使用可选的 `yomori_skydive`。

1. 从 `yomori_status` 读取通道 `id`，填入 `channel_id`。不会按名称猜测或自动选择唯一在线通道。
2. 窗口操作先用 `yomori_window` 的 `list` 获取当前连接的短期 `window_ref`，传 `target: {"scope":"window","window_ref":"…"}`，坐标为客户区物理像素。整屏必须显式传 `target: {"scope":"desktop"}`，坐标相对单屏副会话桌面。仅含 `move`、`click`、`drag`、`scroll`、`wait` 的桌面组可直接操作桌面、任务栏等，不要求前台应用。含键盘、文字或 `move_relative` 的组不走该路径，仍核验前台目标。缩放或裁剪截图要先反算原始坐标。引用过期或目标失效时不改投其他窗口。
3. 每次新操作生成随机的 32 位小写十六进制 `request_id`。同一主控进程、监听器、客户端、连接代次、请求内容和 ID 只执行一次。可用固定随机 `X-Yomori-Input-Client` 请求头隔离本机调用方；不作为认证凭据。请求冲突、超时或结果未确认时不要改 ID 重发。主控退出后不保留去重表，不能跨进程重放。

以下仅为参数示例，请替换通道、窗口和请求 ID。只在独立无敏感内容的副会话验收。

```json
{"channel_id":"example","target":{"scope":"desktop"},"request_id":"15aab416a26f493c85237204c92ff635","commands":[{"type":"hold","keys":["w","d"]},{"type":"wait","ms":500},{"type":"release"}]}
```

```json
{"channel_id":"example","target":{"scope":"window","window_ref":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"},"request_id":"06def2f20d544d4a87de8631c015f2d9","commands":[{"type":"click","x":500,"y":300,"button":"left","count":2}]}
```

| type | 参数与迁移 |
|---|---|
| `move` | `x,y` 均必填。每轴为非负整数或 `{"relative":整数}`，相对量以核实的光标或组内已知位置为基准。 |
| `move_relative` | `dx,dy` 为 3D 原始增量，至少一个非零，不是光标坐标；不再接受手动分段和延迟参数。 |
| `click` | `button` 为 left/right/middle，`count` 为 1–5；双击用 2。省略成对的 `x,y` 表示当前已核实位置。 |
| `scroll` | 原始 `dy` 必填，`dx` 可选，范围 ±2880。旧纵向一格为 120，正方向向上或向右；可指定 `x,y`。 |
| `drag` | `points` 为 2–12 个 `{x,y}`，可选 `button,ms`。不再使用 `end_x/end_y`。 |
| `press/hold/release` | `press` 和 `hold` 均用 `keys` 数组，1–4 个键，支持同时按下；`ms` 为毫秒。无时长 `hold` 必须在本组 `release`，可指定 `keys` 或释放本组全部持键。旧 `key/chord` 改为 `press`，无扫描码后门。 |
| `wait` | `ms` 为正整数，可被停止中断。 |
| `text` | `text` 为单行非空文本，最长 2000 个 UTF-16 单元。只在可核验、可写、非密码的标准编辑控件输入，不用剪贴板。 |

每组 1–64 项，计划时长最多 15 秒，按住和拖拽最长 6 秒，超限、格式不符或目标不能核实时预检拒绝。普通误触不能抢走控制权。F8 或 `yomori_stop` 紧急停止，不能撤销已投递的操作。回执 `results` 按原序列出逐项状态，`dispatched` 为完成的操作计数；`released` 仅表示已归还自有输入，`frameConfirmed` 和 `effectVerified` 不因投递成功而置真。

## 4. 本机访问底线

- 默认仅监听 `127.0.0.1` / `localhost` 回环端口，拒绝携带浏览器 `Origin` 头或 `Host` 不匹配的请求，防止网页跨站访问本机服务。
- 默认免令牌；如需额外口令保护，可设置系统环境变量 `YOMORI_MCP_TOKEN` 并重启 Yomori，客户端发送 `Authorization: Bearer <token>` 即可。
- 环回烟雾校验：`python winui3/tests/WindowInputProbe/check_http.py --expect open`。

## 可选第 11 个工具：`yomori_skydive`

在「设置 → 开发者」启用本机 MCP 和 Skydive，再在「设置 → Skydive」允许普通目标和外部 Agent。此时本机客户端默认无需令牌即可发现和调用 `yomori_skydive`。本机回环不区分 Windows 用户，其他能访问端口的本机进程也能发起请求；执行仍需本人确认。

如已设置 `YOMORI_MCP_TOKEN` 并重启 Yomori，`tools/list` 和调用均需提供 `Authorization: Bearer …` 或 `X-Yomori-Mcp-Token` 才能使用第 11 个工具。两种模式都不接受带查询串的 Skydive 请求。每次调用都要带 `X-Yomori-Skydive-Client`：每个客户端独立生成并保密的随机小写 UUID（无连字符），同一轮保持不变。该标识用于区分任务归属，不是 MCP 令牌，也不是登录账号。

1. `{"action":"status"}` 查看是否忙碌。`{"action":"targets"}` 仅列出就绪通道的前台候选，返回 `channel`、短期 `target`、`scope`（`window` 或 `desktop`）和剩余毫秒。列表不采集画面；最终资格以本机预览核验为准。
2. `start` 必填 `channel`、`target`、`scope`、`strategy`（`auto`、`absolute` 或 `relative`）、`text`（单行，最多 800 字）和随机 `request`（同客户端标识格式）。返回 `operation` 和 `pending_local_preview`。同一客户端在保留期内复用 `request` 只返回原操作，不替换内容。用户核对顶栏的外部来源、任务和目标后，点击开始才授权。选窗列表不承担授权。不能自动授权或开麦。
3. `progress` 或 `result` 带 `operation` 查询，建议每 5 秒一次。15 秒未联系、原连接失效、监听器关闭或超时即撤销。只有本轮有效的进度、结果查询或获准的运行操作才刷新联系时间；`status`、重复启动和被拒绝的请求不续期。监听器重启后须重新列出目标并请求本机确认，旧 HTTP 请求、目标引用与操作摘要均不可转移至新监听器。操作总时限 120 秒，实时段共用 90 秒、60 次实际动作预算。`cursor` 单调递增；`steps` 表示已取得后续帧的投递计数，不代表任务成功。终态仅保留脱敏摘要约两分钟，`ended_unverified` 需人工核对。
4. `instruct` 带 `operation`、新 `request` 和最多 256 字单行 `text`，只用于本轮修正。最多 8 条、一次一条；`queued` / `sending` / `sent` 分别表示排队、传输中、已写入数据通道。`discarded` / `unknown` 不重发；没有可校验的服务确认时 `serviceConfirmed` 和 `effectVerified` 保持 false。不得用修正扩大范围。
5. `pause`、`resume`、`stop`、`handoff` 均带 `operation`。暂停断开实时连接，15 秒内仅同一授权可继续；本机手动暂停后只允许本人手动继续。恢复后只待命，原任务和未发送修正不重放；需要操作时请重新提交 `instruct`。`stopping` 仍在收尾，等待终态；`uncertain` 不应继续下发。F8 或悬浮岛停止始终优先。

Skydive 普通目标需要配套 `unified_input_v1` 代理。多击按实际次数计入 60 次预算，不按一次服务消息计算。模型注记只在主控顶栏短暂显示，`progress`、`result` 不回传原文。受限动作不执行，普通拒绝不等于整段连接已结束。此扩展不增加外部 MCP 请求字段，不允许直接提交代理手势、目标代填或借用本机控制权。

离线合约检查见 `AgentWindowChecks` 和 `DiagnosticChecks`；`RunnerMemoryChecks` 通过临时 HTTP 回环地址检查两种令牌设置下的工具发现和状态，以及跨客户端拒绝、模拟授权、追加、暂停、交还与监听器撤销。该测试替换界面和目标枚举，不接触真实账号、录音或输入。

在已开启上述许可的本机环境运行 `python winui3/tests/WindowInputProbe/check_http.py --expect open --skydive`。已设置令牌时，客户端使用相同的 `YOMORI_MCP_TOKEN`，将 `open` 换成 `token`。脚本只检查工具发现、缺客户端标识拒绝和状态，不开始任务。
