# FreeRDP 内嵌画面恢复修复计划书

2026-12-15 · 已实施，待云端构建与真机验收

## 目标与故障证据

修复「内嵌到 Yomori 窗口（FreeRDP）」在切页、画面接管或窗口隐藏后恢复失败的问题。故障机运行 Yomori `2.6.4+bb6c6a12098f90f9832f8d50a2d897c989c1faca`，通道 1 连接本机的 `endfield` 会话。`2026-12-15(5).log` 在 15:05:31 记录恢复解码，15:05:36 记录关键帧等待超时。15:09:35 重新挂画面后再次复现。故障前已经建立 RDP 连接，硬解也已经产出帧。后续软解重连有出帧记录，真实桌面和反复切回仍需实测。

源码里的超时条件是恢复后未观察到期望的帧进展。现有诊断包缺少这一轮恢复的 `SuppressOutput`、`RefreshRect` 返回值和 GFX 入站、关键帧准入增量。修复时补齐这组数据，以核对服务端回帧、解码和呈现三个阶段。另一次控制台会话查询错误属于主控自动切回流程，范围限于普通 FreeRDP 画面恢复。

## 接入点与现行数据流

| 层 | 入口与现状 |
| --- | --- |
| 视图和可见性 | `RdpView.AttachClient` / `DetachClient` 更新消费者。窗口遮挡通过 `SetDecodePaused` 请求全局暂停。`OnPresentTick` 和 `MarkPendingFirstFrame` 负责恢复后的画面呈现。 [RdpView.xaml.cs](../winui3/src/Yomori.App/Views/RdpView.xaml.cs) |
| 托管桥接 | `RdpEmbeddedClient.AddFrameConsumer` / `RemoveFrameConsumer` 调用 `ApplyDecodePause`。首个消费者进入或最后一个消费者离开时传递会话级暂停意图。保持现有消费者计数以及连接就绪后补发意图的入口。 [RdpEmbeddedClient.cs](../winui3/src/Yomori.App/Services/RdpEmbeddedClient.cs) |
| FreeRDP 线程 | `ycn_rdp_set_decode_paused_v1` 和 `ycn_rdp_set_session_decode_paused_v1` 设置暂停及恢复请求。`event_loop` 执行 `SuppressOutput(0)`，延时约 120 ms 后执行 `SuppressOutput(1)` 与 `RefreshRect`。现行计时有路径在发包前启动，超时会退出事件循环。 [ycn_rdp.c](../winui3/src/Yomori.RdpNative/ycn_rdp.c) |
| 解码和帧发布 | GDI 解码暂停补丁记录恢复需求，H.264 补丁在参考链失效后等待主码流关键帧。`ycn_gfx_surface_command`、`ycn_avc444_publish` 和 GDI `EndPaint` 提供解码及帧发布证据。 [暂停补丁](../winui3/native-deps/patches/freerdp-3.32.0-ycnz-decode-pause.patch) · [关键帧补丁](../winui3/native-deps/patches/freerdp-3.32.0-ycnz-keyframe-gate.patch) · [原生桥](../winui3/src/Yomori.RdpNative/ycn_rdp.c) |
| 连接生命周期 | `RdpEmbeddedClient.OnNativeDisconnected` 结束客户端状态。`MainViewModel.OnEmbedDisconnected` 释放通道画面并显示断开原因。非终止的画面恢复状态走当前连接的视图更新。 [RdpEmbeddedClient.cs](../winui3/src/Yomori.App/Services/RdpEmbeddedClient.cs) · [MainViewModel.cs](../winui3/src/Yomori.App/ViewModels/MainViewModel.cs) |

## 修复方案

1. **短暂交接停止呈现，保留解码参考链。** 将普通 FreeRDP 的窗口隐藏、消费者归零合并为会话级可见性意图。无可见消费者时立即停止呈现，预留约 1 秒的交接时间。消费者在此期间重新进入时，取消暂停请求，从当前缓存或下一张帧继续显示。持续不可见超过交接时间才进入原生解码暂停。窗口隐藏和消费者归零交叠时只计算一次实际暂停到恢复的边沿。单独窗口参与可见性判断。交接时间是初始实现参数，按真实切页与全屏交接耗时校准。
2. **根据码流进展恢复。** 由 RDP 事件线程统一处理解码暂停和刷新，区分仅停止呈现、实际跳过 H.264 视频数据、已有输出抑制。普通 FreeRDP 接入时核对 GDI 的全局暂停闸门，确保它与会话的实际暂停状态一致。只有参考链已丢失的表面进入严格关键帧等待。对没有跳过视频数据的恢复，使用普通刷新和有效缓存。对已跳过数据的 AVC420、AVC444 表面，保持对应 H.264 参考链保护。原生计时从实际发送恢复输出或刷新后起算。请求未成功发送时记录原始错误并进入有限重试。帧序推进来自同会话、同一轮恢复的有效画面发布，单独记录解码成功和首帧提交时间。走 GDI 的非 H.264 更新按实际帧发布判断。
3. **同连接内有限恢复。** 首轮请求后仍无新帧时，在约 5 秒的总恢复预算内追加一次刷新，必要时重新请求恢复输出。先处理已经发出的 `SuppressOutput(0)`，避免一次暂停与恢复交叠后遗留在停图状态。预算耗尽且传输仍在线时，显示「远程会话仍在线，画面恢复超时」并提供现有画面重连入口。原生连接继续收包，后续有效帧到达并成功呈现后清掉提示。重试与清理绑定当前会话和本轮恢复，用户关闭画面、切换通道或出现新一次暂停时取消过期工作。真实传输断开、严重解码错误和用户手动断开沿用各自的终止流程。
4. **把证据写进诊断包。** 用现有原生发送诊断和后台日志队列记录通道、会话、暂停来源、实际丢帧数、恢复轮次、刷新发送结果、收到的 AVC 数据及关键帧准入、首帧发布和呈现耗时。恢复状态进入和结束时汇总一次。错误文案按观测到的阶段区分刷新发送失败、等待新帧超时和首帧呈现失败。

## 范围和异常处理

- 本次覆盖普通 FreeRDP 内嵌，包含自动硬解、显式软解、D3D11 和 SoftwareBitmap。复用现有解码策略、通道重连和任务状态逻辑。共享显存模式的停图状态由 `DirectGpuBridge` 管理，mstscax 纹理模式走独立控件，两者作为回归对照。
- 画面切换期间可保留同会话的上一张完整帧，等待期间标明画面状态。尺寸变化、切换目标或连接世代推进时丢弃旧画面。静止桌面且参考链完整时，允许有效缓存正常显示，避免把画面无变化计作失败。
- 合并多处可见性变化，避免脱离与重新附着分别排入过期的暂停与恢复动作。动作与原生会话生命周期绑定，旧线程回调经过实例和会话检查再进入 UI 线程。
- 保留长时间隐藏时的解码节省。实测记录短暂交接期间增加的解码开销，以及隐藏超过交接时间后的 CPU、GPU 解码和帧发布计数。画面恢复期间保持目标 Windows 会话、代理连接和任务进度，通过同一 session ID 与实际任务事件验证。

## 验证与验收

1. 在 GitHub Actions 上执行原生桥与 WinUI 构建。复用 `native_decode_checks.py`、`h264_decode_probe.py` 和 `DecodeChecks`，为恢复路径补充交接取消、两个暂停来源交叠、发送失败、恢复预算耗尽、迟到首帧和旧连接回调的回归覆盖。若修改 FreeRDP 补丁，同步更新依赖锁定记录并验证补丁实际进入构建产物。按运行 ID 与 `headSha` 留档。 [构建工作流](../.github/workflows/build.yml) · [依赖锁定记录](../winui3/native-deps/native-deps.lock.json)
2. 用同一目标、1080p 和动态帧号在故障机对照 2.6.4 与修复包。分别测硬解直显和「软件解码 + D3D11」，再用 SoftwareBitmap 做渲染对照。覆盖快速切页和 F11 交接、暂停 10 秒及 60 秒再回来、双通道切主画面、无变化桌面、切回后遇到分辨率变化。每个已复现的切回场景至少连续重复 10 次，记录首张可见新帧时间。
3. 动态桌面正常恢复时，实际帧号继续推进，快速交接无需新建 RDP 连接，长暂停后应在恢复预算内显示新画面。通过故障注入验证刷新发送失败和持续无新帧时最多执行一次额外尝试，提示出现且 RDP、代理和任务仍存活。后续有效帧到达时提示消失。显式重连能恢复同一 Windows 会话。
4. 核对真实传输断开的状态和错误文案，复测显存直传与 mstscax 基本建连。安装包以成功运行的 `app-package` 为准，核对安装 EXE 的版本、大小和 SHA-256。更新应用后先退出旧主控，再启动新版本并重新连接通道进行上述真机验证。
