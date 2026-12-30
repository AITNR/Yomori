# 本机应用读取直连显存帧

> 新接入先看[统一帧工具](window-mcp.md)与[接口发现](../../llmdoc/execution/mcp.mdx)。当前主控公开 `yomori_frames`，单槽使用 `open/acquire/release/close`，连续管道使用 `pipe_open/pipe_status/pipe_close`。下文的 `yomori_window_frames_open` 和 `yomori_frame_stream` 是旧调用兼容入口，不要求 `tools/list` 列出它们。不可直接互换新旧参数。

## 独立窗口 v2（本地试装）

按下文准备连接及硬件 LUID。在 `yomori_frame_stream.open` 的 `window` 对象中添加 `access:"observe"`，可另传 `window_ref`；仅支持只读 D3D11。单槽 `yomori_window_frames_open` 在顶层添加 `access`（observe 或 control）、可选 `window_ref` 和 `format`（d3d11 或 bgra8）。两种模式均不依赖查看器纹理。仅 control 在前台帧归还确认后可申请租约。操作前核对 `forInput`。

代理按窗口生命周期、访问方式与显卡区分最多八个来源；3 秒空闲释放采集资源，35 秒移除绑定。仍受主控八路、256 MiB 限制。多读者可共享同一观察来源，但不能合并控制与观察。窗口平移允许只读在下一帧重新核对，布局或尺寸变化需重开。未传 access 时使用下面的 v1 规则。

适用于声明 `frameProtocol: direct_gpu_v1` 的主控和配套 Rust 会话代理。免令牌订阅、区域读回和源时间复核已进入本地试装包，尚未正式发布。`open` 成功不代表已取得新帧。请遵守各游戏的用户协议，用自己的号。

## 准备

在「设置 → 开发者」启用本机 MCP，连接 `direct_gpu` 通道。只查看时不要开启控制。客户端与主控须在同一 Windows 用户、同一主会话内运行。连接主控显示的回环地址，不经代理，不带浏览器 `Origin`，`Host` 须匹配回环地址和监听端口。回环不区分本机用户，免令牌控制意味着其他可访问端口的本机进程也可请求控制。

用 `yomori_status` 核对通道 ID、模式和 `frameFormats`。`frameAccess: loopback` 表示本机默认免令牌；`bearer` 表示用户在主控启动前显式设置了 `YOMORI_MCP_TOKEN`，每次帧请求须发送 `Authorization: Bearer <token>`。帧接口不接受 URL 令牌。不要记录令牌、流 ID、租约或资源名。旧版没有 `frameAccess` 时，不能用 `tokenRequired: false` 推断允许免令牌订阅；例如 `dev.24` 仍须配置令牌才能订阅。

声明支持不代表显卡已就绪，以 `open` 和新帧响应为准。GPU 应用按实际 LUID 打开 AMD 或 NVIDIA 的硬件 D3D11 设备，不需要 CUDA，不允许换卡重试。需要图片的 AI 请使用[通道区域截图或窗口 PNG](window-mcp.md)，不要把本机纹理句柄发给模型。

如果首次状态查询时代理仍在初始化，主控会在显存生产者就绪后自动复查，核验成功后停止查询。预览显示画面不等于应用已经取得取帧权限。检查主控日志中的“显存源已核验”，再发起一次新的只读窗口检查。若启动期间一直未核验、显卡不匹配或连接已更换，请先检查对应通道的代理、显卡和连接状态，不要修改应用的点击延时、复用旧帧或切换到桌面采集。

## 独立只读窗口开流（可选，需配套代理）

通过 `tools/list` 确认 `yomori_window_frames_open` 存在。保持本机 `direct_gpu` 通道连接，客户端从本次 DXGI 枚举选择硬件卡，将 LUID 的高低 32 位按原位组合为有符号 64 位整数，再传规范十进制字符串。不要保存上次启动的 LUID。请求仅含 `channel_id`、`process_exe` 和 `adapter_luid` 三个字符串，不传 `action`、`format`、`for_input` 或租约。沿用帧接口回环和 Bearer 检查。

此入口不要求预览已启动，仍要求唯一前台窗口。成功后核对 `adapterLuid`、`scope=window`、`format=d3d11`、`forInput=false`，使用下文 `yomori_frames` 的 acquire、release、close，不再调用普通 open。首帧才创建窗口 WGC，开流成功不等于首帧通过。每个代理连接的独立采集器一次绑定一个窗口和显卡，约 3 秒空闲后释放采集资源。输入租约占用、硬件不符或代理不支持时拒绝，不换路径。该入口仍逐帧请求，不是持续推流或输入授权。

## 调用示例

以下为 SDK 调用顺序。`call` 表示调用 MCP 工具并取成功结果的 `structuredContent`，`consume` 表示按下一节的约定读取并完成本机复制。只读示例不申请输入，也不保存图像。

```python
def read_one(call, consume, channel_id, process_exe):
    opened = call('yomori_frames', {'action': 'open', 'scope': 'window',
                  'channel_id': channel_id, 'process_exe': process_exe, 'format': 'd3d11'})
    stream = opened['stream']
    try:
        f = call('yomori_frames', {'action': 'acquire', 'stream': stream,
                 'after_seq': 0, 'timeout_ms': 3000})
        if any(f[k] != opened[k] for k in ('channelId', 'sessionGeneration', 'stream',
                                          'adapterLuid', 'width', 'height', 'format')):
            raise RuntimeError('source changed')
        if f['slotGeneration'] != stream or f['sourceSeq'] <= 0:
            raise RuntimeError('obsolete slot')
        if f['format'] != 'd3d11' or (f['acquireKey'], f['releaseKey']) != (1, 0):
            raise RuntimeError('unexpected GPU slot')
        result = consume(f)  # 在返回前按下文完成 GPU 同步。
        ack = call('yomori_frames', {'action': 'release', 'stream': stream,
                   'source_seq': f['sourceSeq']})
        if any(ack[k] != f[k] for k in ('stream', 'channelId', 'sourceSeq',
                                       'sessionGeneration', 'capturedAtMs')):
            raise RuntimeError('delivery not confirmed')
        return result
    finally:
        call('yomori_frames', {'action': 'close', 'stream': stream})
```

- `scope: channel` 读取副会话主显示器，不传 `process_exe`；`window` 需要唯一前台窗口的准确 `.exe` 文件名，不接受路径、PID、HWND 或自定义资源名。
- `acquire` 的 `after_seq` 首次为 0，后续传上次成功归还的 `sourceSeq`。该值是 WGC 时间刻度（100 纳秒），不要当成 Unix 时间。用 `capturedAtMs` 检查帧龄。每个流只能有一个未归还帧。`timeout_ms` 为 1–5000，默认 4000；代理等待新画面最多约 1200 毫秒。静止场景可能无新帧。
- 失败时丢弃结果，关闭原流。不要自动重试、切换通道或将上次画面当成新帧。若打开了多个读取流，分别维护各自的源序号和资源；不保证它们获得同一瞬间的帧。
- 主控保留最近 64 个成功回收的流 ID。若取帧失败时主控已释放资源，随后对原流调用 `close` 仍可收到 `closed: true`。这只确认流已关闭，不代表取帧成功或输入租约已释放。其他流、仍在处理中的请求和无法确认回收的流不返回成功。
- 会话代理只在源时间领先不超过 50 ms 且请求期限允许时，按实际差值等待并复核同一帧。复核后仍超前、已超时或来源变化时拒绝交付，不修改源时间戳。

## 读取资源

`resource` 是主控生成的 `Local\YomoriRead_` 加 32 位十六进制随机名。首次读取后固定名称、尺寸、代次和显卡。不得创建同名对象。归还前必须把需要保留的像素复制到应用自己的资源中。

- 默认 `d3d11`：在 `adapterLuid`（有符号十进制字符串）对应的硬件设备上，用 `ID3D11Device1::OpenSharedResourceByName` 以 `DXGI_SHARED_RESOURCE_READ` 打开 `ID3D11Texture2D`。验证 BGRA8 UNORM、原生宽高、单采样、单层。查询 `IDXGIKeyedMutex`，用有限超时 `AcquireSync(1, timeout)`，只接受 `S_OK`。完成 GPU 读取并提交后 `ReleaseSync(0)`，成功后再调用 `release`。超时或所有者异常时销毁本地引用、关闭流，不能仅靠 HTTP 归还。
- `bgra8`：用 `OpenFileMappingW(FILE_MAP_READ, ...)` 和 `MapViewOfFile` 只读映射 `length` 字节。`stride = width * 4`，`length = 16 + stride * height`。前后各 8 字节为小端有符号 `sourceSeq`，偏移 8 起为从上到下的 BGRA 行。核对首序号，复制或转换像素，再核对尾序号和首序号；两者均须匹配元数据。解除映射并关闭句柄后归还。不要保留指向共享区的数组视图。

## 窗口控制与预算

默认只读。需要控制时在 `open` 指定 `scope: window` 和 `for_input: true`，主控必须允许控制。首次成功 `release` 后，使用其 `windowBinding`、`sessionGeneration` 和 `frameSeq` 单独申请窗口租约。后续观察沿用同一流。`sourceSeq` 不授予输入权限。结束时先用原租约释放键鼠并关闭租约，再关闭流；关闭流不代替释放输入。

主控最多同时分配 8 个流或一次性 PNG 请求，像素缓冲区合计上限 256 MiB。1920×1080 下每个 D3D11 流的两张纹理约 15.82 MiB；BGRA 流的写入纹理、读回暂存和共享映射约 23.73 MiB。预算不包含 WGC 帧池、驱动、应用副本或 PNG 编码。没有读请求时不额外复制。窗口采集器空闲约 3 秒释放，未归还帧 5 秒、空闲流 30 秒失效，主控每秒清理。外部进程仍持有的旧资源无法强制收回，不再写入或向其他订阅复用。

停用 MCP 时，主控立即回收空闲订阅；在途请求或定时检查退出时负责回收已标记的订阅。非连续模式下，代理的每个 WGC 采集器最多保留一个持续订阅的写入纹理和互斥锁，不能作为截图来源。相同目标、尺寸、设备下只复用写入对象，每次仍须取得新帧。换槽、复制失败、解绑或采集器销毁时释放；无新请求时约 3 秒后回收。一次性 PNG 不保留写入对象。`close` 回执仅确认主控已关闭该流，不保证驱动或其他进程已归还所有资源。

排查开销时同时记录进程和整卡专用、共享及提交计数。重复打开共享纹理可能只增加进程专用计数，不能据此单独判定物理显存泄漏。代理限频记录未交付请求的范围、操作、原因及耗时，`clock-budget` 表示剩余时间不足，`epoch` 表示输入代次已变化，均不表示输入成功。

## 分段诊断（可选）

使用包含此功能的主控和代理。在启动主控的进程环境中设 `YOMORI_FRAME_TIMING=1`，重新启动主控后，用同一只读测试窗口开流、读取并关闭。主控日志中查找 `[frame-timing-us]`。移除变量并重启即可关闭。默认关闭，不改公开的 v1 请求，不记录像素、目标标识、流名或租约。一次性 PNG 不采样。旧代理未回传的阶段不显示。

主控在开流分配后的失败或最终回收时输出一次。`阶段=累计次数:P50/P95/P99` 使用最近 512 个观测，单位微秒，含预热和进入该阶段后失败的尝试。`confirmed` 是主控确认归还次数；`discarded` 是回收时尚未确认的在途帧，不是源掉帧。`failed` 统计开流、操作异常和失效回收，不含开流前拒绝、并发拒绝和可纠正的参数错误。`timeouts`、`cancelled`、`expired`、`changed` 是按异常类型、截止状态和已有错误文本归类的子集，不能单凭分类确定根因。

| 阶段 | 计时边界 |
| --- | --- |
| `Open` / `Validate` | 申请名额后协商和建立槽 / 单次 UI 与连接复核 |
| `CaptureGate` / `CaptureRpc` / `ConfirmRpc` | 通道门控 / 采集往返 / 需要代理确认时的往返 |
| `AgentQueue` / `AgentWork` / `ConfirmQueue` / `ConfirmWork` | 采集或确认在代理的排队、工作耗时，见[代理协议](agent-protocol.md) |
| `NewFrame` / `Clock` / `Export` | 窗口候选等待及初检 / 时间复核 / 写槽。显示器等待已含生产端复制，不单列 `Export` |
| `Mutex` / `Submit` / `Map` / `Rows` | 每次互斥获取 / 复制和 Flush 提交 / 暂存映射 / 复制到 BGRA 映射。提交不代表 GPU 已完成 |
| `Acquire` / `Release` / `Age` | 主控处理时间，不含 HTTP 传输 / 归还处理时间 / 确认时按源时间计算的毫秒级帧龄，换算为微秒 |

开启诊断后，配套代理的每个工作线程每收集 100 个进入身份核验的窗口 `gpu_read` 或 `gpu_window_read` 请求，就在代理日志输出一次 `[window-identity-us]` 的 P50/P95/P99，随后清空，不足一批不输出。每个样本累计该请求实际进入的核验耗时（正常为请求开始、复制前和复制后三次，含中途失败时已执行的部分）。同一线程可混合不同订阅，不含开流探测、控制、PNG 或显示器请求。此时间包含在 `AgentWork` 内，不扩展 `frameTimingUs` 的五项格式。

分段存在嵌套，不能相加分位数。不同流可能打印相同标签，定位单流时单独测量。对照诊断开关应保持同一分辨率、源负载和预览状态；有效 FPS 和最长停顿以客户端收到确认的墙钟记录为准。

## 可选的双槽只读窗口流：window_pipe_v1

先从 `tools/list` 确认 `yomori_frame_stream`。仅在本机回环按现有 Bearer 配置调用。该工具不改变 `direct_gpu_v1`，也不授予输入权限。首次借用才启动预取，之后取最新可用帧，不保证采集发生在请求之后。不支持时直接报错，不切换来源。

1. `open` 仅传 `action: "open"`、读者进程号 `client_pid` 和对象 `window`。对象内只有 `channel_id`、`process_exe` 和有符号十进制字符串 `adapter_luid`。核对响应的协议、通道、代次、尺寸、硬件、`format: "d3d11"` 和 `forInput: false`。
2. 读者与主控必须是同一 Windows 用户、同一会话。连接本机 `pipe`，反查 `serverPid` 和 `serverStarted`。5 秒内将 `secret` 从十六进制解成 32 字节发送一次。服务端核对进程身份、创建时间和密钥后才返回两个各 32 字节的 ASCII 资源后缀。不得把握手信息、资源名或票据写入日志或命令行。
3. 按 `Local\YomoriRead_` 前缀只读打开两张纹理。每次发送字节 `1`，读满 25 字节小端票据：槽号 u8、版本 i64、源序号 i64、采集时间 Unix 毫秒 i64。检查槽号、递增版本与序号和帧龄。仅在取得互斥键 1 后同步处理，提交复制并释放到键 0，原样回传票据，收到字节 `1` 才使用结果。每次只借一帧，不保留借用指针。
4. `status` 和 `close` 只传 `action` 与 `stream`。前者返回 `connected/confirmed/dropped`，后者须核对 `closed: true`。借还约 5 秒、空闲约 30 秒超时；错误票据、失联或来源失效会结束流。失败时也应释放本地资源并请求关闭。

[C++17 参考读者](../tools/frame-sdk/window_pipe.hpp)面向 Windows x64，链接 `dxgi.lib d3d11.lib`。调用方负责 MCP 协商与关闭，`yomori::window_pipe::read` 负责单次借还。

客户端故障默认写入标准错误，也可在构造 `window_pipe` 时传入 `window_pipe_log` 回调和上下文，把 `window_pipe_diagnostic` 写到调用方的日志。回调在当前调用线程执行。日志记录本地与预期对端 PID、发生阶段、系统调用及原始代码。协议校验失败用固定原因标记。`window_pipe_error` 携带同一条诊断记录，读取回调自行抛出的异常仍向调用方传播。互斥锁归还、I/O 取消与句柄关闭失败单独留痕。日志不包含管道名、握手证明、共享纹理名或帧票据。

### 指定窗口连续视频流（可选）

更新主控和通道代理（3.2.25），重连通道，在「设置 → 开发者」打开「指定窗口连续视频流」。新装和旧配置缺字段时均关闭。上限默认 30 FPS，可设为 1–60 FPS；是每个源的目标上限，实际速度取决于窗口刷新、GPU 和客户端。开启后请重新 `open`，已有普通流不自动升级。关闭会结束连续流，重新开流即可按原方式读取。开流失败时先核对目标、硬件和代理版本，不会自动改读桌面或控制帧。

只影响 `yomori_frame_stream(action=open)` 和等价的 `yomori_frames(action=pipe_open)` 双槽接口，不改变单槽和截图。无需更改握手和票据。与窗口输入租约并用时在 `window` 传 `access:"observe"`，必要时加 `window_ref`；未传 `access` 的旧入口仍要求唯一前台窗口、无窗口租约。视频票据不能用于申请输入。

仅打开设置或预留管道不会启动持续采集。首次借帧才开始，最后一个活跃读者退出后停止。输入与视频分开处理；慢读者会跳帧，检查 `status.dropped`。以源序号差除以 10000 得到毫秒间隔，并核对实际画面变化。静止窗口可能没有新画面，超时或窗口身份变化时须重新开流，不会重复旧帧。订阅时可能增加 CPU、GPU 和显存占用；不提供录制、编码或网络转发。

**指定进程激活。** 开流后，`yomori_window(action=activate)` 重复激活已在前台的同一窗口（按唯一进程或有效 `window_ref`）时，代理复核通过的连续管道保留原 `stream`，无需重开。确需从后台切回时只有 `access:"observe"` 的有效绑定可以保留；普通前台限定流不能跨失焦继续使用。激活仍撤销旧控制凭证，后续输入要重新观察。再次按引用激活前重新列举窗口。窗口被重建、目标不符、激活结果不确定、关闭、恢复、急停或断线时不要复用失效管道。不要自动重放激活动作。

**客户端需要独立读取。** 开流后在专用线程上循环调用 `window_pipe::read`，输入由另一线程发起。不要在持有票据时等输入结束。读者若同步等待长按返回才继续读，期间旧画面会被覆盖，恢复时只能看到最新帧。每个源共用两张输入纹理，每个读者另占两张输出；1080p 单读者约 31.64 MiB，不含 WGC 和驱动开销。仍受 8 个订阅和 256 MiB 预算限制。

`status`（或 `pipe_status`）中的 `video.mode=window_publisher_v1` 表示已选连续模式，不表示已经出帧。`targetFps` 是上限；`published` 是主控最近看到的源发布数，`busy` 是源槽均忙的跳过计数，`received` 和 `sourceTicks` 表示主控消费数与最后的真实源时间。对照同一轮的 `confirmed` 和 `dropped`：若发布、消费持续增长而确认停住，先查客户端是否在等输入；若 `busy` 同时增加，检查主控复制和调度。普通模式没有有效的 `video` 对象。

真机对照使用同一构建的 `window-input-probe` 和 `window-video-reader` 工件。在专用测试会话运行 `WindowInputProbe.exe motion`，确认唯一目标与 1920×1080 客户区。在主控会话先启动读者，以其 PID 开流。校验响应后通过私有标准输入写一行空格分隔的 `pipe serverPid serverStarted secret adapterLuid width height continuous`，不要落盘。末项改为 `step` 时每发一行 `r` 才读一次，可模拟等待输入。每行输出为源时间、确认时间（均为 100 ns QPC）及实际像素解码的 16 位绘制号。读者只回读标记的一行，不保存图像。比较输入期间的变化帧与间隔，不能用票据数量代替变化帧。测试后关闭管道与测试窗口。

### 同源多读者（P2.2）

每个客户端单独 `open`、握手、借还和关闭。主控每次开流都重新向代理核验。仅同一监听周期、通道、代理连接与代次、停止代次、直连桥、账户 SID、进程名、窗口绑定、尺寸及硬件 LUID 完全一致的只读管道共用采集。新读者从首次请求之后开始的采集轮次加入，不补发历史帧。窗口或连接失效时整组停止；单个读者断开不撤销其他读者。

N 个读者占用 N 个全局名额，像素预算为 `(1 + 2 × N) × 宽 × 高 × 4` 字节。每组只有一张代理输入纹理，每个读者两张独立只读输出，纯显存路径不建 CPU 暂存。旧版逐帧接口、显示器和控制帧不加入该组。预算不是驱动实测显存。

## 移动或点击释放后的窗口帧

仅适用于窗口控制槽和 GPU 控制 PNG。`yomori_frames` 的 `acquire` 在原有 `stream` 与 `after_seq` 之外传 `after_input_sequence`（最近一次成功点击，或已协商 `move_frame_sync` 且 `move_sync_available:true` 的移动序号）。沿用同一控制流；归还槽时仍用 `source_seq`，确认后返回的 `frameSeq` 才能用于输入。`yomori_window_screenshot` 使用原控制 PNG 路径，同时传 `lease_id` 和 `after_input_sequence`。

源帧时间必须严格晚于 `moved_at_100ns` 或 `released_at_100ns` 和本次代理取帧采样时间。同一租约内可复用该序号等待多帧，仍须推进流游标。新移动替换旧移动，新点击撤销旧移动和旧点击；停止、换代、关闭或过期后不得复用。超时不回退缓存。只读 `yomori_frame_stream`、桌面、CPU 截图不支持该约束。

协商 `frame_diagnostics` 后，窗口控制槽 `acquire` 可加 `diagnostics:true`，无须设置环境变量。响应 `diagnostics` 中 `acquire_work_us` 包含主控取帧和交付；`capture_rpc_us` 包含代理排队 `queue_us` 和工作 `agent_work_us`，不要累加。`capture_wait_us`、`clock_us`、`copy_submit_us` 分别为等待候选、时钟复核、代理导出调用的 CPU 侧耗时，不是 GPU 执行完成时间。`frame_delivery_us` 是主控交付调用耗时；归还时另报 `confirmation_us`，包含确认和复核。端到端往返由调用方自行计时。

`source_to_dequeue_us` 是读出候选源时间后采样的 QPC 与源时间之差，源时间领先时为 null。`input_to_source_us` 是本张帧的源时间减指定输入下界，未指定为 null。首次成功交付不等于合成器的第一帧。固定适配器、尺寸、负载和可见状态，把冷启动和预热分开，各记录至少 100 个有效样本并另记超时和重建次数。

## Skydive 私有控制帧

本机整屏使用独立的单显示器 WGC 来源和显存槽，非某个窗口的别名。窗口模式固定原进程、窗口寿命、前台、客户区、DPI 与显卡；副会话整屏按帧复核前台和操作落点，不允许跨主控或其他通道。锁屏、分辨率或映射变化、敏感前台、输入租约失效时停止。普通任务视频目标 8 FPS、最长边 1280，MCP 帧率选项不变。普通视频不再叠加验证码。H.264 数据按 OpenDive 拆分 SPS/PPS 和图像切片，经本机 RTC 运行库发送。角度控制的相对位移不等同于指针相对坐标。

统一输入后，普通 Skydive 的输入组与视频分别调度，代理投递回执附归一化 QPC 时刻。主控以持续视频的同源 `frameSeq` 严格大于该时刻作为新帧证据，不在每次动作后再执行 PNG 交付。`gpu_v2_png` 在该路径是显存槽复制操作名，并不意味着视频走 PNG。启动的本地预检及专用测试窗独立校验仍保留。直接 MCP 输入不启动视频流，因此没有后续帧时只报告投递与释放。

普通 Skydive 在 WGC 创建之前设定首帧下限，连续视频沿用原来源最近确认的真实 QPC 时间，允许读取两次请求之间产生的新帧，积压候选至多回看 350 毫秒。整屏记录前台切换代次，即使短暂切换后回到原窗口也不沿用切换前的排队画面。建会前复核身份和目标，预检证据仍有效时不重复读取 PNG。常驻源暂时没有合格帧时，普通共享可在同一线程、原适配器及同一授权目标上限频打开临时 WGC 源，取一次具有独立源时间的真帧；复用原采集线程的同一 D3D11 设备和捕获目标，独立帧池与会话只取真帧。静止待命约每秒一次，任务期间以 125 毫秒为目标间隔，设备较慢时不补发旧帧。同像素允许，同时间或旧缓存不允许。主源继续保留。复采与动作派发互斥，持键、未决输入时禁用；动作后只等常驻源真实后续帧。两路都没有合格帧时停麦并暂停操作，保持有限等待；仅在无待确认输入时对原来源有界重建，不转到其他显卡或目标。启动等待预算 4 秒，运行中连续 15 秒无有效画面即停止。空闲不更新视频时间，缓存画面和重建后的其他来源不能作为动作回执；按键持有或动作证据未决时停止优先。

Skydive 每段只有一个视频读取者。派发登记后，等待已开始的读完成，阻止下一次常驻读抢在输入预检之前清除绑定。帧将过期且安全时只借出一次优先复核；复核后重查同一场景、模式、授权和剩余预算。输入请求完整写出即解除读屏障，未决输入仅允许用常驻源取得后续证据；同一像素内容也必须有严格更新的源时间。停止与续期不等待证据或采样锁。原副会话注销后，只有完整的本机会话枚举证明原会话消失，才可清理内容仍一致的旧标记；仅断开或重连不算注销。

普通实时段的 `F/f/J` 表示已调用本机视频接口，不证明 RTC 发出。`sky.rtc-sent` 仅在取得实际统计样本时记录。首个 IDR 必须包含 SPS/PPS；同段固定编码参数下后续 IDR 可沿用该配置，不复用旧切片。PLI 和 inspect 请求合并，在下一张真实画面编码前限频请求关键帧；驱动返回值和实际 IDR 分开记录，不因请求而反复重建编码器。

任务期间距实际 IDR 达 500 ms 后尝试请求下一个关键帧，与 PLI 和 inspect 合并限频；失败仍以实际 IDR 为准。`sky.video-pace` 记录任务期帧数、最大采集间隔和段内帧时间跨度，`sky.video-size` 为编码宽高，`sky.idr-gap` 为 IDR 次数和已观察到的最大间隔。首帧、采纳、遥测和命令延迟仅表示本地观察到的时刻，不代表远端解码或推理耗时。
