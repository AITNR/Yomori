# MCP 窗口取帧与输入

## 明确选窗和权限（v2 试装）

先用 `yomori_windows_list` 传 `channel_id` 和 `process_exe`。每次最多 32 项，连接最多保留 128 个引用。`window_ref` 30 秒内仅用于选择，不是授权；不传则必须唯一。已开流独立复核身份。停止、断线、销毁后重新枚举，不跟随同名新窗口。锁屏、非活动桌面或无法核验时拒绝。

`yomori_window_screenshot` 在相同选择参数上加 `adapter_luid`（有符号十进制字符串）与 `access`。`observe` 可以观察非前台、被遮挡但仍提供新帧的普通窗口，不接受租约；`control` 要求控制权限、前台和新帧，已有 PNG 租约须传 `lease_id`。窗口最小化时不取图。参见[共享帧](shared-frames.md)。

激活可显式传 `method:foreground` 或 `method:restore`。后者只请求恢复最小化目标，分看 restored 和 foreground。真实点击需先调用 `yomori_window_pick`，传相同选择及客户区物理像素 `x,y`，确认 PNG 预览后在请求起算 5 秒内用相同参数加 `method:pointer`、`ticket` 调用激活。一次性使用，可能触发业务动作。遮挡、焦点或几何变化时拒绝；分看 dispatched、released、foreground。释放未确认等待清理，结果未知不重发。激活后重新枚举、取帧。凭证、引用及画面勿写入日志。

## 显式激活窗口

兼容 v1：`yomori_window_activate` 只传 `channel_id` 和 `process_exe` 时仍按唯一可见窗口执行一次原生请求，不模拟点击。需要控制权限。以下为此默认模式。

仅在目标活动副会话内尝试一次。窗口须唯一、可见、未最小化且可交互；任务、输入租约或采集占用时先等待原操作结束。能力协商通过后会撤销该通道的旧帧流，即使已在前台或系统随后拒绝也需重新开流。`activated` / `already_foreground` 只表示刚核验过前台，不授予输入权限。先重新观察，再按原流程申请租约。

`FOREGROUND_DENIED` 表示 Windows 拒绝；未确认、连接变化或超时不能视为成功，也不要自动重发。请用户在对应查看器内点选窗口，再重新观察。旧代理须先升级。

## 安装时授权

仅全新安装提供「允许本机 AI 助手协助配置 Yomori」，默认不勾选。勾选会同时开启本机 MCP 和控制权限，其他本机应用也可能查看画面、发送输入和管理任务。仅需观察时不要勾选，请在「设置 → 开发者」手动选择只读。安装不会启动任务。

安装器只新建配置，不覆盖已有或损坏的配置。启动主控后核对回环地址（默认 `127.0.0.1:23100`）和 `yomori_status.controlAllowed`。环境变量限制、端口占用仍可能阻止监听。可随时在开发者设置关闭。

静默安装默认不授权。仅当外层安装向导已向用户说明上述权限并取得主动勾选时，才可传 `/ALLOWAIMCP=1`。交互安装忽略此参数。静默退出码 `21` 表示安装完成但请求的授权未保存（例如检测到已有安装），不要自动重试或改写配置。

`yomori_window_screenshot` 截取指定通道前台窗口的客户区，按原生像素返回 PNG。它不改变焦点、不发送输入，也不启动或重连代理。普通模式需要 `window_capture_v1`。选择 `direct_gpu` 后，通道和窗口截图均要求配套的显存代理；未就绪、无新帧或旧代理不支持时直接报错。连续读取可使用[本机共享帧接口](shared-frames.md)。

AI 只需查看通道内的局部时，用 `yomori_screenshot`，例如 `{"channel":"<通道 ID>","xywh":[100,200,320,180]}`。在新版显存直连模式下，主控在 GPU 上裁剪，只读回该区域，随后按需缩放并编码 PNG。`frameSize` 表示原始尺寸，`xywh` 使用原图坐标。`max_width` 单独使用不会减少整帧读回量。通道截图不能取得窗口输入租约。窗口授权仍使用原生完整客户区。

本机 MCP 默认免令牌，但不会自动允许控制。只启用需要的权限。已设置 `YOMORI_MCP_TOKEN` 时，控制和帧订阅请发送 `Authorization: Bearer <token>`；原有只读 PNG 接口的权限不变。

排查连续取帧延迟时，按[共享帧分段诊断](shared-frames.md)区分只读和控制。普通只读窗口流的 `release` 在主控核对槽、连接和帧龄，已有窗口绑定时不再请求代理确认。控制流另走 `gpu_confirm`，确认前不能据此操作窗口。

## 截取前台窗口

“本会话没有前台窗口”表示代理未取得前台窗口。新版会在能够完整枚举时补充无匹配、唯一匹配可见或多个匹配可见三类信息，均不授权采集。即使预览在更新，也不能据此认定目标在前台。“目标不是前台窗口”表示唯一匹配窗口未置前；“匹配窗口不唯一”表示有多个匹配窗口，即使属于同一进程也不例外。代理每次重新枚举可见、未最小化且未被 DWM 隐藏的窗口。若无法确认某个候选的归属，请检查进程权限或窗口是否已退出；代理不会跳过该候选继续取帧。

1. 在主控的「设置 → 开发者」启用 MCP。只读模式即可。客户端连接设置中显示的本机回环地址。
2. 确认目标通道的会话代理已在线，并把目标应用置于该会话的前台。用 `yomori_status` 获取通道 `id`。
3. 调用 `yomori_window_screenshot`，传入确切 ID 和带 `.exe` 的可执行文件名。不传通道名、用户名、文件路径、PID 或 HWND。例如：

   ```json
   {"channel_id":"<通道 ID>","process_exe":"Client-Win64-Shipping.exe"}
   ```

成功时，`content` 包含 `image/png` 图像和元数据文本。`structuredContent` 提供同一份元数据：

| 字段 | 含义 |
| --- | --- |
| `channelId`、`channelName` | 本次取帧的通道。 |
| `sessionGeneration` | 当前代理连接的代次；代理重连后变化。 |
| `windowBinding` | 该连接内的窗口不透明标识。它不是 HWND，也不授予输入权限。 |
| `width`、`height` | 输出客户区的物理像素尺寸，不缩放。 |
| `frameSeq`、`capturedAtMs` | 观察序号与 Unix 毫秒时间。直连用 WGC 源时间；只读帧和可用于输入的观察序号不能混用。 |

工具在取帧前、读取帧时和返回前核对窗口。如果目标无法唯一确认、不在前台、最小化，或核验发现连接、窗口身份或客户区变化，工具返回错误。只有 WGC 帧尺寸与已核验的窗口边界匹配时才裁出客户区。不支持的显示模式、捕获超时或 PNG 超过协议上限也会报错，不返回桌面或缓存画面。

`yomori_input` 仍是通道级接口，不接受这份绑定。不要用窗口 PNG 的客户区坐标直接调用通道级输入。

## 按下后根据画面决定何时松开

在主控启用 MCP 的控制模式，并更新主控及会话代理以支持 `window_input_v1`。所有 `yomori_window_input` 调用都传同一个实际 `channel_id` 和截图中的 `sessionGeneration`（参数 `session_generation`）。不要根据通道名或新连接重试旧动作。

1. 调用 `yomori_window_screenshot`。用返回的 `windowBinding` 和 `frameSeq`（参数 `window_binding`、`frame_seq`）调用 `action: "acquire"`。从成功结果读取 `leaseId` 和 `leaseMs`。
2. 传 `lease_id`、最新窗口绑定和帧序号，调用 `key_down` 或 `mouse_down`。键盘每次只接收一个 `key`，或一个 `scancode`（1–255，可加 `extended`）。鼠标按下传 `button`（`left`、`right` 或 `middle`）和客户区坐标 `x`、`y`。
3. 需要时继续截取同一窗口。直连 PNG 租约持有者须在后续截图中附带 `lease_id` 才能更新输入观察；其他截图只供读取。共享流则必须继续用申请租约前的同一控制流。`move` 和 `wheel` 使用最新帧及客户区坐标；`wheel` 另传 `delta`（-24 至 24 的非零格数）。拖动依次调用 `mouse_down`、`move`、`mouse_up`。只接受最近一次成功观察，且帧龄必须小于 5 秒。
4. 调用 `key_up` 或 `mouse_up`，传原 `lease_id` 与要松开的键或鼠标键，不传新坐标，也不必先截图。结束时调用 `close` 清理并归还租约。

租约自 `acquire` 起有效 5 秒，普通输入不会续期；需持续更久时，在到期前用同一 `lease_id` 和最新窗口帧调用 `renew`。应串行派发输入；只读观察不占用输入。租约阻止同一代理的旧 MCP 输入；已运行的代理任务会拒绝新租约，启动新的代理任务前会先清理已有租约。不要并行使用 RDP 手控、另一控制器或其他非 MCP 输入。Windows 会话内输入在派发前检查窗口与落点，不能锁住操作系统焦点，也不能以回执代替游戏内结果。

超时、代理断开、持键期间目标失效或调用 `close` 时，代理尝试释放这份租约记录的键鼠。紧急情况下调用 `action: "stop"`，只传目标通道 ID 和原连接代次，不传租约 ID 或帧。它不会停止任务队列或清理其他通道。发生超时、断开或释放未确认时，不要重发按下；等待原连接清理或租约到期，重新观察后再决定是否恢复。不能确认释放时，代理会继续尝试，不接受新输入。

若看门狗已释放全部键鼠，同一连接可用原租约 ID 再次调用 `close` 确认最近一份已清理的租约。新租约建立或代理断开后不再确认旧回执。该回执不会恢复输入权限或改变帧代次。请在关闭 MCP 控制权限前先释放键鼠、关闭租约和帧流；撤权后不能用控制接口补发清理操作。

代理调用失败时，错误结果的 `structuredContent.delivery` 为 `rejected` 或 `uncertain`。`cleanupConfirmed` 为 `true` 时表示原代理确认该租约已清理；`false` 表示未确认；省略或 `null` 表示没有单独的清理确认。即使已确认清理，也不要把该错误当作游戏已执行或未执行的证明。

## 租约内原位点击（窗口输入 v2）

先用 `yomori_window_input` 传 `channel_id`、`session_generation` 和 `action: capabilities`。查询不申请租约、不发送输入。确认 `atomic_click`、`pointer_feedback`、`input_frame_sync` 和 `input_frame_paths`，不要根据版本号猜测当前截图路径。旧代理仍支持独立按放，不能自动降级重试点击。

取得控制帧，`acquire` 后 `move` 到客户区物理像素坐标，检查 `actual_position` 和 `position_verified`，再取一张控制帧复核。下例的 `frame_seq` 来自复核帧：

```json
{"action":"click","channel_id":"<id>","session_generation":"<generation>","lease_id":"<lease>","window_binding":"<binding>","frame_seq":123,"x":305,"y":503,"button":"left","hold_ms":60}
```

按钮为 `left`、`right` 或 `middle`。`hold_ms` 为 1–1000 的整数，省略为 60。点击不移动鼠标，不续租；已有持键或租约余量不足时拒绝。`requested_position` 与按下前实测位置不符时不按下；读不到时实际位置为 null，验证为 false。`release_position` 是松开后的独立采样。`hold_us` 是实际注入间隔，不保证硬实时。

成功后可用 `input_sequence` 约束同一路控制帧，再检查画面，最后 `close`。回执仅确认输入派发，不证明应用已处理。遇到中断、超时或 `delivery: uncertain` 不重放，核实清理状态，重新观察。更新主控和代理并重连后，重新查询能力、取帧并申请租约。

## 可选诊断与移动同步（代理 3.2.16）

更新两端，重连并重新取控制帧。先调用 `yomori_window_input` 的 `capabilities`，逐项检查 `input_diagnostics`、`move_frame_sync`、`frame_diagnostics`。字段缺失按不支持处理。未做扩展协商时按原 v2 使用；扩展请求被拒绝时不要自动重发输入。

```json
{"action":"move","channel_id":"<id>","session_generation":"<generation>","lease_id":"<lease>","window_binding":"<binding>","frame_seq":123,"x":160,"y":120,"diagnostics":true}
```

`diagnostics` 是可选布尔值，仅用于 `move`、`click` 或支持诊断的控制帧 `acquire`。移动同步不要求开启诊断。`move_sync_available:true` 时以 `input_sequence` 约束同源控制帧，`moved_at_100ns` 和 `moved_at_us` 是系统移动调用成功返回附近的 QPC 时间，不是目标窗口收到消息的时间。复核帧后使用新的 `frameSeq` 点击。移动与点击各保留最近一次记录，后续移动不覆盖上次点击；新点击会撤销上次移动。

输入回执 `diagnostics`：`queue_us` 是代理工作线程取件前耗时，`dispatch_us` 是移动或按下路径耗时，不含按住时间。`move_dispatched`、`down_dispatched`、`up_dispatched` 反映投递结果，未尝试或未知为 null。`interrupted` 标示点击中断。`foreground_verified_before/after`、`position_verified_before/after`、`sample_before_100ns`、`sample_after_100ns` 为离散采样。`window_geometry_changed` 表示与绑定几何比较的结果，`pointer_drift_px` 是最近有效采样到请求点的欧氏距离。`capture_before/after` 的 `target`、`other`、`none_on_thread` 仅描述目标 GUI 线程捕获情况。未知数据为 null 或省略。比较 move 后与 click 前的采样只能判断这些时点是否匹配；不能证明持续稳定、窗口收件或绘制完成。

### 隔离验证

从同次 CI 的 `window-input-probe` 取出测试工具（需要 .NET 8 Windows Desktop 运行时），在独占的测试副会话运行 `WindowInputProbe.exe delayed > probe.jsonl`。仅对该窗口操作，使用客户区 `(160,120)`。对照 `immediate`、`delayed`、`unchanged`：松键后的第 1 次、第 4 次绘制或始终不改变 marker。独立的 paint 计数用于识别绘制轮次，不保证每轮都被采集。按 run、seq 和 qpc_100ns 比较窗口消息、绘制、代理回执及实际控制帧。测试窗口不监听其他进程。未协调独占时不要向现场发送输入。

在新版主控已监听时运行 `python winui3/tests/WindowInputProbe/check_http.py --expect control`，仅检查工具声明和必定无效的输入参数，不请求租约。只读模式改用 `--expect readonly`，允许控制但需要令牌时用 `--expect token` 验证缺少授权会被拒绝。脚本不读取令牌、不更改设置。

## 全屏完全访问模式

全屏工具只针对已经连接且代理在线的通道，不启动任务、不自动重连，也不根据窗口标题猜测业务按钮。先调用 `yomori_access_capabilities`，确认目标通道的 `full_frame_observe`、`window_inspect` 和（需要输入时）`full_frame_control`。

调用 `yomori_fullscreen_observe` 获取副会话完整 PNG。返回的 `frame_id`、`frame_digest` 和 `session_generation` 是短期、一次性输入凭据；`region` 可选且坐标仍以返回 PNG 的左上角为原点。

主控和代理更新后重连。凭据自观察开始最多有效 5 秒，每通道仅最新一张可用。`frame_digest` 是返回 PNG 字节的 `sha256:` 加小写十六进制。裁剪图同时复核整屏和局部。画面动画、时钟或悬停变化都可能要求重新观察。

用户明确确认且允许控制后，原样传回凭据并设置 `confirm_input:true`。`position:[x,y]` 必须落在已核验的前台窗口客户区；按键也要提供该窗口中的定位点，但不会移鼠标。`click`、`double_click`、`key`（单键）共用窗口租约，`hold_ms` 为 1–1000，默认 60。双击逐次复核，可能只执行第一次，不能保证应用识别为双击。`INPUT_UNCERTAIN` 或超时不重发。`input_sequence` 和 QPC 按放时间只证明派发，不代表业务完成；重新观察核对结果。

`yomori_window_inspect` 接受 `channel_id`，可选 `process_exe` 或 `window_ref`。最多列出 32 个已核验窗口；`partial:true` 表示可能有遗漏。边界为桌面物理像素 `[left,top,right,bottom]`。标题、模态状态和控件内容保守返回 `unknown`，不自动激活或点击。
