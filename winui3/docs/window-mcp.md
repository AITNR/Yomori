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
