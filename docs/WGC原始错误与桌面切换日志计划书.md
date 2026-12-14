# WGC 原始错误与桌面切换日志计划书

## 问题和范围

2026 年 12 月 13 日 17:32:13，`zdh` 和 `bh3` 的显存直呈同时进入 `online=True, gpuActive=False`。主控在 [`DirectGpuBridge.Tick`](../winui3/src/Yomori.App/Services/DirectGpuBridge.cs#L584) 直接进入现有的致命错误处理。该分支没有查询 `gpu_direct_status`。Rust 代理运行时持有的 `lastError` 可能随重建成功被清空，桌面变化也只有内存中的状态名。因此，已有记录无法还原该次故障对应的 API、错误码或桌面变化原因。

本次为所有 `direct_gpu` 通道补充会话代理诊断，覆盖 WGC 初始化、取帧、共享纹理挂载与提交、桌面检测触发的 WGC 重建。完整证据写入现有 `%ProgramData%\Yomori\logs\agent-<账户>-<日期>.log`。改动限于 Rust 代理日志链路，沿用当前重试、心跳、共享控制块、MCP 协议和主控错误提示。17:32:13 的历史故障用于定义验收场景，触发源要靠后续复现取证。

## 接入点和数据流

1. [`session.rs`](../winui3/agent-rs/src/session.rs#L199) 启动桌面 MCP 工作线程时，克隆现有的 `shared.log: Arc<AgentLog>`。经 [`desktop::execute`](../winui3/agent-rs/src/desktop.rs#L109) 的 `gpu_direct_start` 分支传给 [`start_publisher`](../winui3/agent-rs/src/gpu_direct_capture.rs#L539)，由显存推流线程持有。日志写入复用 [`AgentLog`](../winui3/agent-rs/src/log.rs#L18) 的文件追加逻辑，时间使用 `time::now_iso8601()`，带小数秒和本地时区偏移。无需主控在线即可写入。
2. 推流线程在进入异常分支时先获取时间和当前上下文，并在释放 WGC、清除 `FLAG_GPU_SHARED_ACTIVE` 或覆盖异常状态前追加关键记录。每条带 PID、通过 [`wts::current_session_id`](../winui3/agent-rs/src/wts.rs#L30) 获取的会话 ID、现有共享控制块名和最近帧序号。文件名区分账户，共享控制块名可与主控现有的创建记录对应。适配器 LUID、分辨率和状态字段按实际取得的值填写。
3. [`gpu_direct_capture.rs`](../winui3/agent-rs/src/gpu_direct_capture.rs#L670) 的失效分支写出实际命中的判断。复用同一次桌面和显示器探测结果生成日志，避免事后再探测得到另一状态。输入桌面探测区分可读但名称异于 `Default`、`OpenInputDesktop` 失败、`GetUserObjectInformationW` 失败。失败码在对应 Win32 调用返回后立即读取。对现有前台进程判断保留 `LockApp.exe`、`LogonUI.exe` 或 `CredentialUIBroker.exe` 的实际命中值。主显示器变化时记录绑定句柄、当前句柄和现有探测得到的分辨率。进程只记用于判定的文件名。
4. [`WgcCapturer::new`](../winui3/agent-rs/src/wgc_capture.rs#L616)、[`attach_shared_texture`](../winui3/agent-rs/src/wgc_capture.rs#L943) 和 [`capture_latest_to_shared_gpu`](../winui3/agent-rs/src/wgc_capture.rs#L1114) 的返回错误优先沿用已有 API 名和原始错误文本。保留 HRESULT 的完整 32 位十六进制值或 Win32 错误码。帧尺寸不符时记录捕获帧与共享纹理的实际宽高。`get_ContentSize` 和 `Recreate` 当前会忽略失败返回值，补充观测并继续走原有处理路径。只在这些调用失败时保留诊断信息。

## 事件和异常处理

| 事件 | 记录内容与时机 |
| --- | --- |
| 桌面或主显示器变化 | 现有判断命中时记录 `waiting_desktop`、`waiting_unlock` 或 `rebuilding_monitor_changed`，附实际判据、探测值和原有后续状态，然后沿用现有重建流程。探测值不可用时记为未知并保留可用的错误码。 |
| WGC 初始化或共享纹理挂载失败 | 记录阶段、API、原始错误、尝试次数与现有分支的下一步。覆盖初次挂载和切页换绑失败。 |
| 运行中取帧或提交失败 | 记录原始错误和帧序号，覆盖 `TryGetNextFrame`、`get_Surface`、纹理接口获取、帧尺寸不符以及共享纹理提交报错。API 返回成功但对象为空时明确记录空对象和实际返回码。提交超时沿用已有超时描述。 |
| 主控明确请求重建或换绑切换适配器 | 在现有相应分支记录命令原因和可取得的适配器 LUID。日志可以区分这些动作与桌面探测触发的重建。 |
| 重新开始出帧 | 之前已记录失败或失效时，在重新挂载后的首个成功发布帧追加一次恢复记录。用帧序号确认采集侧恢复，主控侧是否重新呈现仍由主控日志确认。 |

- 第一次失败、出错原因变化、最终失败和恢复分别即时记录。同一推流线程在一次连续异常中的重复提示合并计数，计数随下一条原因变化、最终失败或恢复记录写出。后续再次发生的异常重新记录首条。
- 稳态帧处理、正常无新帧、共享双缓冲正常忙、后台零拷贝休眠和心跳走原有流程。正常帧率下无逐帧写盘。推流线程只在事件发生时使用现有追加写入，写盘放在状态和命令互斥锁之外。日志不可写时沿用 `AgentLog` 的失败处理，采集和连接流程照常执行。
- 原始错误内容限制在单行，保留完整错误码和根因字段。诊断使用 API 名、状态、数值和桌面分类，避免写入脚本命令、凭据及前台程序完整路径。

## 验证与验收

1. 源码检查逐项核对失效分支与日志先后顺序，确认真实失败的原始错误进入文件日志。检查桌面探测仍沿用现有默认桌面、前台锁屏和 `HMONITOR` 的判断优先级。新增代码验证聚焦三项容易漏掉的行为，即首条错误原样保留、重复抑制后恢复仍可见，以及探测失败与实际桌面切换的区分。
2. 实施获准并具备远端验证授权后，通过 GitHub Actions 的 [CI](../.github/workflows/ci.yml) 和 [构建](../.github/workflows/build.yml) 验证 Rust 代理及 `app-package`，按运行 ID 和 `headSha` 核对并保留独立归档。需要编译的测试在 Actions Windows 作业执行。现有打包步骤运行 `cargo build`，验收时分别核实 Rust 测试和打包的作业记录。
3. 真机使用包含更新版 Rust 代理的构建，经现有代理部署和启动流程核对两个副会话已运行新版本。两路进入 `direct_gpu` 并稳定出帧后，在测试窗口内用受控的锁屏/解锁复查桌面状态记录。能切换测试显示拓扑时复查旧、新 `HMONITOR`。逐项核对同一账户的 PID、WTS 会话和主控通道是否一致，稳定预览及正常休眠期间检查日志量。
4. 对 WGC 原始错误，用定向测试覆盖已知错误码的传递和落盘。真机如复现 17:32:13 类故障，应能从两份代理日志取到首次失效时间和实际判据或 API 原始错误。真机无法复现的错误类型按实际覆盖报告。

最终以故障发生后主控离线、代理停止或 `lastError` 清空时，仍能从代理日志对齐通道、会话、失效原因和采集恢复记录为验收口径。
