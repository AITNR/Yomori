# 本机 MCP：自适应显存截图、显存帧流与键鼠控制

在「设置 → 开发者」开启「本机 AI 接入（MCP）」后，本机 MCP 服务对外提供 **10 个精简核心工具**：

`yomori_status`、`yomori_connect`、`yomori_screenshot`、`yomori_frames`、`yomori_input`、`yomori_window`、`yomori_tasks`、`yomori_stop`、`yomori_scripts`、`yomori_config`。

## 1. 自适应显存直连截图（`yomori_screenshot`）

适合大模型及常规 AI 看图：
- `direct_gpu` 模式下，优先直接从 WGC GPU 显存抓取 1:1 原始像素 PNG（支持 `xywh` 显卡侧裁剪与 `max_width` 缩放），**完全不经过 FreeRDP 压缩**，也不依赖主控预览窗口。
- 当显存源暂时不可用（例如刚重连或非 `direct_gpu` 模式）时，**自动无缝回退到代理本地截屏**，并在返回元数据的 `source` 字段中标注来源（`direct_gpu` / `agent_fallback` / `agent`）。
- 传入可选 `process_exe`（例如 `"Client-Win64-Shipping.exe"`）时，截取该进程窗口客户区 PNG。
- 无 5 秒票据限制、无整屏 SHA-256 比对打回。

## 2. 统一 GPU 显存帧流（`yomori_frames`）

适合本机高频视觉脚本 / C++ / Python GPU 推理程序零拷贝读取 D3D11 纹理或 BGRA8 共享内存：
- **拉帧订阅**：`action` 为 `open` / `acquire` / `release` / `close`，支持 `scope: "channel" | "window"`、`format: "d3d11" | "bgra8"`；传入 `adapter_luid` 时自动开启不依赖预览窗的独立窗口显存流。
- **双槽高速连续管道**：`action` 为 `pipe_open` / `pipe_status` / `pipe_close`，直接建立本机命名管道连续双槽流（配合 `winui3/tools/frame-sdk/window_pipe.hpp` 使用，零 HTTP 往返）。
- 为保持向后兼容，`tools/call` 仍兼容旧工具名 `yomori_window_frames_open` 与 `yomori_frame_stream`。

## 3. 无状态键鼠输入与窗口操作（`yomori_input`、`yomori_window`、`yomori_stop`）

- **`yomori_input`**：直接执行 `click`、`double_click`、`move`、`move_relative`、`drag`、`wheel`、`key`、`type`，绝对坐标与 `yomori_screenshot` 1:1 一致；并发调用自动短排队，不再秒拒 `WINDOW_BUSY`；无需租约、无需 `confirm_input`、无需像素摘要绑定。
  - `action="move_relative"` 用于 3D 锁光标视角旋转等相对鼠标移动场景，传入 `dx` / `dy`（`[-20000, 20000]`，至少一项非零），可选 `steps`（`1–100`，默认按每段 ≤100 像素自动分段）、`step_delay_ms`（`0–200`，多段默认 `10` ms、单段默认 `0` ms，总间隔 ≤6000 ms）和 `button`（默认不按键，显式传入 `left`/`right`/`middle` 时按住移动并在结束、异常或 `yomori_stop` 中止时自动释放）；需通道部署 Rust `3.2.20+` 会话代理并重连。
- **`yomori_window`**：`action` 支持 `list`（枚举通道可见窗口，可按 `process_exe` 筛选）、`activate`（置前窗口）、`restore`（恢复最小化窗口）。
- **`yomori_stop`**：一键中断全部按住/拖拽动作并释放全部键鼠，可选同时停止任务队列。

## 4. 本机访问底线

- 默认仅监听 `127.0.0.1` / `localhost` 回环端口，拒绝携带浏览器 `Origin` 头或 `Host` 不匹配的请求，防止网页跨站访问本机服务。
- 默认免令牌；如需额外口令保护，可设置系统环境变量 `YOMORI_MCP_TOKEN` 并重启 Yomori，客户端发送 `Authorization: Bearer <token>` 即可。
- 环回烟雾校验：`python winui3/tests/WindowInputProbe/check_http.py --expect open`。

## 可选第 11 个工具：`yomori_skydive`

默认工具集合仍为 10 个。开启本机 MCP 并在启动 Yomori 前配置 `YOMORI_MCP_TOKEN`，再在「设置 → Skydive」打开普通目标和外部 Agent。不要把令牌放到 URL。`tools/list` 和调用都要求 `Authorization: Bearer …` 或 `X-Yomori-Mcp-Token`；调用还要设置每个客户端独立生成并保密的 `X-Yomori-Skydive-Client`，格式为无连字符的随机小写 UUID。客户端标识是本轮所有权凭据，不是另一个登录账号。只向可信本地客户端提供 MCP 令牌；原有输入、截图和配置工具仍有各自权限。

1. `{"action":"status"}` 查看是否忙碌。`{"action":"targets"}` 仅列出就绪通道的前台候选，返回 `channel`、短期 `target`、`scope`（`window` 或 `desktop`）和剩余毫秒。列表不采集画面；最终资格以本机预览核验为准。
2. `start` 必填 `channel`、`target`、`scope`、`strategy`（`auto`、`absolute` 或 `relative`）、`text`（单行，最多 800 字）和随机 `request`（同客户端标识格式）。返回 `operation` 和 `pending_local_preview`。同一客户端在保留期内复用 `request` 只返回原操作，不替换内容。用户核对顶栏的外部来源、任务和目标后，点击开始才授权。选窗列表不承担授权。不能自动授权或开麦。
3. `progress` 或 `result` 带 `operation` 查询，建议每 5 秒一次。15 秒未联系、原连接失效、监听器关闭或超时即撤销。只有本轮有效的进度、结果查询或获准的运行操作才刷新联系时间；`status`、重复启动和被拒绝的请求不续期。监听器重启后须重新列出目标并请求本机确认，旧 HTTP 请求、目标引用与操作摘要均不可转移至新监听器。操作总时限 120 秒，实时段共用 90 秒、5 步预算。`cursor` 单调递增；`steps` 表示已取得释放和后续帧回执的步数，不代表任务成功。终态仅保留脱敏摘要约两分钟，`ended_unverified` 需人工核对。
4. `instruct` 带 `operation`、新 `request` 和最多 256 字单行 `text`，只用于本轮修正。最多 8 条、一次一条；`queued` / `sending` / `sent` 分别表示排队、传输中、已写入数据通道。`discarded` / `unknown` 不重发；没有可校验的服务确认时 `serviceConfirmed` 和 `effectVerified` 保持 false。不得用修正扩大范围。
5. `pause`、`resume`、`stop`、`handoff` 均带 `operation`。暂停断开实时连接，15 秒内仅同一授权可继续；本机手动暂停后只允许本人手动继续。未发送修正不重放。`stopping` 仍在收尾，等待终态；`uncertain` 不应继续下发。F8 或悬浮岛停止始终优先。

Skydive 普通目标需要配套 `sky_control_v3` 代理。多击按实际次数计入 5 步，不按一次服务消息计算。模型注记只在主控顶栏短暂显示，`progress`、`result` 不回传原文。受限动作不执行，普通拒绝不等于整段连接已结束。此扩展不增加外部 MCP 请求字段，不允许直接提交代理手势、目标代填或跨批保持。

离线合约检查见 `DiagnosticChecks`；`RunnerMemoryChecks` 还通过临时 HTTP 回环地址检查工具发现、请求头、跨客户端拒绝、模拟授权、追加、暂停、交还与监听器撤销。该测试替换界面和目标枚举，不接触真实账号、录音或输入。已有获授权的本机测试环境可运行 `python winui3/tests/WindowInputProbe/check_http.py --expect token --skydive`，只检查工具发现、缺客户端标识拒绝和状态，不开始任务。
