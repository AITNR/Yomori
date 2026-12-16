# 显存直传 WGC 采集崩溃修复计划书

## 范围与证据

修复 `direct_gpu` 采集器在共享纹理写入超时后重建，或在显示拓扑变化与主动停止时销毁的生命周期问题。目标是让代理在可恢复故障中继续在线，并在同一 RDP 会话上恢复实际画面。沿用现有共享纹理换绑协议、150 ms 写入判定和恢复期限。涉及 `GraphicsCapture.dll` 的改动落在 Yomori 的 Windows Graphics Capture（WGC）调用侧。

- 2026 年 12 月 15 日，`bh3` 于 `22:40:11.767`、`zdh` 于 `22:40:11.824` 报共享纹理写入超时。`zdh` 于 `22:40:11.847` 记录 `recovery_rebind`。随后 Windows Application Error 1000（记录 `46163`）记录 `Yomori.Agent.exe` PID `44488` 在 `22:40:12` 因 `GraphicsCapture.dll_unloaded`（`10.0.26100.10068`）发生 `0xc0000005`，偏移 `0x10c7c`。主控在 `22:40:16` 报副会话代理已离线或更换。 [zdh 代理日志](<C:/ProgramData/Yomori/logs/agent-zdh-2026-12-15.log:99>) · [主控日志](<C:/Program Files/Yomori/logs/2026-12-15(15).log:3075>)
- 12 月 13 日 `17:17:21` 和 `17:37:34` 的 Windows 事件（记录 `45310`、`45313`）具有相同模块版本、异常代码和偏移。`bh3` 在 12 月 15 日第一次超时后发布了新帧，第二次超时后两次换绑均停在 `seq=84198`，代理仍在线。验收同时检查进程存活与新画面，单凭换绑回执无法确认恢复。 [bh3 代理日志](<C:/ProgramData/Yomori/logs/agent-bh3-2026-12-15.log:63>) · [主控日志](<C:/Program Files/Yomori/logs/2026-12-15(15).log:3145>)
- 当前代码在 `recovery_rebind` 之前已从清空旧捕获器的调用返回。已有事件能定位到这段恢复时间窗口，具体故障线程和指令调用链仍待转储确认。每次重建都重新进入、退出 WinRT 公寓，可能与 WGC 内部异步工作重叠。此次优先修正该生命周期并记录各阶段时序。 [换绑分支](../winui3/agent-rs/src/gpu_direct_capture.rs#L1086) · [WinRT 初始化](../winui3/agent-rs/src/wgc_capture.rs#L764)
- 本次 ETL 的 `DxgKrnl` 事件集中在 `22:42:17–22:42:21`，未覆盖 `22:40` 的两次超时。首次超时的触发原因待用同时覆盖 GPU 活动与 CPU 调度的采样确认。 [现场 ETL](D:/Yomori-WPR/Yomori-DirectGPU-20261215-224131.etl)

## 代码接入点

| 现有入口 | 计划调整 |
| --- | --- |
| [`start_publisher`、`wgc-publisher` 线程与 `stop_publisher_in`](../winui3/agent-rs/src/gpu_direct_capture.rs#L1037) | 由线程持有 WinRT 初始化守卫。统一记录采集器关闭、重建和线程退出阶段。 |
| [`WgcCapturer::new`、`create_target`、`Drop`](../winui3/agent-rs/src/wgc_capture.rs#L764) | 显示器路径复用线程的 WinRT 初始化。为成功创建和部分初始化失败提供一致的资源清理顺序。 |
| [`FrameArrivedHandler`、`remove_frame_handler`、`close_capture_object`](../winui3/agent-rs/src/wgc_capture.rs#L351) | 关闭时停止旧一代实例发出帧唤醒，检查事件订阅、`Close` 和 COM 引用的释放顺序，保留每步原始错误。 |
| [`SharedWriteTimedOut`、`GpuCmd::Rebind`、`GpuCmd::ResetWgc`](../winui3/agent-rs/src/gpu_direct_capture.rs#L1086) | 超时后弃用旧纹理代际，收到有效换绑后重建并发布新帧。复用同一关闭路径处理设备丢失、适配器变化、桌面切换和停止。 |
| [`capture_window_bgra`](../winui3/agent-rs/src/wgc_window.rs#L12)、[`WindowSource::new`](../winui3/agent-rs/src/frame_export.rs#L192) | 单窗口取图和窗口 GPU 导出在各自的调用线程管理 WinRT 初始化，验证共用的 `create_target` 和清理逻辑。 |

## 实施步骤

1. **将 WinRT 的作用域提升到发布线程。** 在交互桌面就绪、首次需要创建 WGC 时，于 `wgc-publisher` 线程获取 MTA 守卫。`S_OK` 和 `S_FALSE` 各对应一次同线程 `RoUninitialize`。成功后在该线程所有捕获器重建之间保留守卫，退出时先释放捕获器，再释放守卫。初始化失败时保留原始 `HRESULT` 并沿用启动重试与终态上报。`RPC_E_CHANGED_MODE` 作为发布线程公寓配置异常处理。单窗口取图在其调用线程自行初始化。 [RoInitialize](https://learn.microsoft.com/windows/win32/api/roapi/nf-roapi-roinitialize) · [RoUninitialize](https://learn.microsoft.com/windows/win32/api/roapi/nf-roapi-rouninitialize)
2. **集中处理捕获器关闭。** 停止当前实例接收有效唤醒和发布，解绑共享纹理，注销已注册的 `FrameArrived`，关闭捕获会话与帧池，再释放回调持有引用及其余 WinRT、D3D 引用。以实际资源所有权为准逐步取走资源，使显式关闭、`Drop` 和部分创建失败均只清理一次。覆盖事件注册失败、创建会话失败和 `StartCapture` 失败。已持有的帧在关闭帧池前归还。打开新纹理失败时，按现有恢复状态报告实际失败阶段。
3. **处理迟到的帧回调。** 在应用侧同步回调唤醒与关闭标记，确保关闭生效后旧实例无法再发送有效帧唤醒。`FrameArrived` 仅操作自己持有的唤醒状态，保持 COM 引用计数语义。调用注销、`Close` 和 `Release` 时释放回调涉及的锁。以 Windows SDK `10.0.26100.0` 核对过的接口槽位为基础，保留 `FrameArrived` 注册与注销、`CreateFreeThreaded` 及 `IClosable::Close` 的 ABI。对系统内部回调是否已退出，依据 API 契约或复现证据判断。
4. **沿用现有恢复状态与代际校验。** 超时时先撤销 GPU 活跃标记并要求新一代共享纹理，旧代停止写入。关闭旧捕获器后，存活的代理继续处理换绑命令和刷新心跳。换绑受理后按现有桌面就绪条件创建新采集器并挂接新纹理。新代帧序号推进且主控实际呈现后，才验收画面恢复。停止、设备丢失或重试耗尽时，沿用现有终态与资源清理流程。
5. **记录阶段并保留崩溃证据。** 复用 `[direct-gpu]` 日志，在解绑、注销事件、关闭会话、关闭帧池、释放回调和 WinRT 反初始化的调用前后记录阶段，另记重建开始及首帧发布。沿用 PID、WTS 会话、请求 ID、适配器 LUID 和帧序号，补充关闭原因和阶段耗时，记录失败的原始 `HRESULT`。这些事件只在启动、重建和停止时产生。若仍出现相同崩溃，收集该 PID 的 WER 或 WinDbg 转储，核对异常线程调用栈、指令地址、卸载模块表和最后一条阶段日志。

## 验证与验收

| 场景 | 通过条件 |
| --- | --- |
| WinRT 和资源生命周期 | 在首个实例与多次重建之间仅有一次成功的 WinRT 初始化。覆盖 `S_FALSE`、初始化失败、部分创建失败及重复关闭。线程退出时先完成实例清理，再一次配对反初始化。模拟注销或关闭期间迟到的回调，验证旧实例无法再产生有效唤醒。 |
| 写入超时、换绑与再次超时 | 真机先正常呈现。使用验证专用故障注入走共享纹理写入超时分支，先单通道，再双通道，并在恢复后对同一通道重复触发。每次可恢复超时都能在现有期限内完成换绑，代理 PID 和 WTS 会话保持连续，新代序号推进并实际呈现。并发故障时按通道检查实际结果。 |
| 资源清理与普通操作 | 覆盖锁屏和解锁、分辨率或适配器变化、显式 `ResetWgc`、恢复中主动断开及重新连接。复测单窗口取图和窗口 GPU 导出。关闭过程可结束，无句柄或显存占用随重建次数持续上升。持续故障触发现有错误终态，日志能区分采集器创建、挂接新纹理、等待首帧和呈现。 |
| 原场景与 Windows 事件 | 核对测试安装包与两个 WTS 会话实际运行的 Rust 代理载荷。用原机器、两路同分辨率和相近负载复测。记录测试次数与观察时长，并按 PID 检查 Application Error 1000。须复现恢复路径并通过画面验收，且观察窗口内无同签名崩溃。若仍崩溃，保留转储与日志继续定位。 |

- Rust 回归放在现有 `gpu_direct_capture::tests` 和 `wgc_capture::tests`。使用现有 GitHub Actions 作业编译、测试和打包，核对运行 ID、`headSha`、作业结果与对应产物。真机 WGC 和实际呈现由上表的场景验收。 [构建工作流](../.github/workflows/build.yml#L428)
- 再现首次超时时同时记录 WPR **GPU Activity** 和 **CPU Usage**，复现后立即保存 ETL。先检查 `DxgKrnl`、CPU 上下文切换与线程就绪事件都覆盖代理日志中的超时前后，再按 PID、WTS 会话、适配器 LUID 和时间对齐 GPU 队列、显存分页与线程调度。 [原超时恢复计划书](显存直传写入超时自动恢复计划书.md)
