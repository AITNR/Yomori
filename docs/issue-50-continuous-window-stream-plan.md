# Issue #50：指定窗口连续只读视频流

状态：方案已确认，按本计划独立开发。需求：[AITNR/Yomori #50](https://github.com/AITNR/Yomori/issues/50)。核对基线：`origin/main` 的 `723fe64509729d4cd3f90a2b472a5d978f7f407c`。已重新核对远端，在独立工作树从 `origin/main` 创建 `feat/50-continuous-window-stream`，单独向 `main` 提 PR，不携带 #48 / PR #49 的提交或工作区改动。

## 1. 用户行为与边界

- 在「设置 → 开发者 → 本机 AI 接入（MCP）」附近增加「指定窗口连续视频流」ToggleSwitch，下方说明：仅本机只读窗口管道使用；有读者取帧时才启动，可能增加 GPU 和内存占用。配套 NumberBox 设置每个源的目标上限，建议默认 30 FPS，范围 1–60；不是保底帧率。新装和旧配置缺字段默认关闭，保留显式选择。不开启 MCP 或没有订阅时不启动视频线程、计时器或采集源。
- 只改变本机 `yomori_frame_stream` 的 D3D11 指定窗口管道。兼容未传 `access` 的既有独立窗口及显式 `access:"observe"` 的 v2 窗口，分别执行原权限规则；v1 仍拒绝输入租约占用，需要与窗口租约并行时用 v2 observe。保留 `window_pipe_v1` 握手、双槽、25 字节票据与 `forInput=false`。单槽 `yomori_frames` / `yomori_window_frames_open`、PNG、桌面、显示预览、控制帧和 RDP 不改；不做录制、编码或网络推流。
- 开启后新开流使用新路径，已打开的普通流保持原样，提示客户端重开；调帧率作用于活动连续组。关闭时停止并回收连续组，客户端重新开流走旧路径；不重启 MCP、不打断输入。旧代理不支持时开连续流明确提示更新代理并重连，或关闭开关再开流；不暗中降级。

## 2. 已核实的瓶颈

以下路径相对 `winui3/`。这是源码结论，不是实机性能结论。

- `src/Yomori.App/Services/YomoriMcpServer.FramePipe.cs::FramePipeAsync` → `YomoriMcpServer.Frames.cs::OpenBufferedWindowAsync / CreateGroup / CaptureSourceAsync`。已有同源分组；`ReadOnlyFramePump.BorrowAsync` 首次借帧才加入 `WindowFrameProducer`，由 `WindowFrameFanout.TickAsync` 反复抓取并分发。不是缺少预取循环。`AgentSessionServer.cs` 的 `WindowCaptureGate` 和 `WindowInputGate` 已分开，但视频若复用普通取帧门，仍会与控制帧相互等待。
- `agent-rs/src/session.rs::read_loop` 将 `gpu_window_read`、`gpu_v2_read` 和普通输入交给同一个 `mcp_rx`，由 `session-desktop` 逐条处理。`desktop.rs::key_press / mouse_drag` 等待按住或拖动完成才返回，排在后面的窗口采集无法及时执行。`window_input.rs` 分开的 down/up 与长时间占用一次调用不同，必须分别验证。急停 `abort / release_all / window_input_stop` 在读线程处理，不能被视频队列阻塞。
- `window_gpu_v2.rs::gpu_v2` 同时服务观察与控制；`window_gpu.rs::confirm_gpu` 和 `window_capture.rs::for_input` 决定控制授权。不能把所有 `gpu_v2_read` 一并转发，也不能在另一个 `WindowFrames` 中重新按进程名选择窗口，后者会丢失原 `window_ref` 的选择上下文。

## 3. 计划改动及数据流

### 设置和开流

1. `Models/AppConfig.cs` 增加 `McpWindowVideoEnabled` 和 `McpWindowVideoFps`，补 `CloneWithTasks`、加载缺省和上下限处理。`Views/SettingsPage.xaml(.cs)` 复用 `SyncMcpControls`、`TrySaveToggle` 等同步和保存保护；失败回滚值及控件。`Services/YomoriMcpServer.cs` 持有线程安全的策略快照与连续流生命周期令牌；保存成功再应用。关停和并发开流用代次核对，禁止旧请求在关闭或重新开启后注册。
2. `OpenBufferedWindowAsync` 仍检查客户端身份、账户、连接、桥、硬件 LUID、预算和停止代次。仅连续模式使用新的内部只读探测（拟 `gpu_video_info`，成功即表示支持），不依赖客户端先查询输入扩展。`AgentProtocol.cs`、`agent-rs/src/proto.rs` 沿用 MCP 请求/响应封装，明确标识协议版本和只读模式；拒绝多余的租约、输入、诊断、控制与 `afterInputSequence` 参数。未启用时不向旧代理发新请求。
3. 探测在原桌面线程复用 v1/v2 的选择、身份和几何校验，返回稳定的只读绑定、尺寸和 LUID；不创建 WGC。按连接保存有上限、可过期的纯数据绑定，记录原窗口生命周期身份、访问模式、进程、设备、裁剪及停止代次，不跨线程传 COM 对象。相同已验证目标复用绑定，开流失败、窗口失效或换代撤销。`GroupKey` 加入模式与策略代次，保留原连接、监听周期、用户 SID、窗口绑定、尺寸和显卡隔离；不跨 v1/v2 或与控制源共享。每个组另有唯一的运行标识，防止旧组关闭误伤同窗口新组。

### 取帧和交付

4. 首次 `BorrowAsync` 后，`WindowFrameProducer` 基于单调时钟按源限频，错过时间点就跳过，不积累补帧任务。每组最多一个在途读取。`AgentSessionServer.cs` 新增受限的视频 RPC 入口，复用 `CallMcpAsync` 的请求 ID、超时、当前连接和停止代次复核，不占用 `WindowCaptureGate` 或输入门，不更新输入绑定与动作记录。普通读帧和控制确认不改。
5. `session.rs::read_loop` 仅将已验证的 `gpu_video_read` 送到专用采集线程，首次请求才创建；按运行标识限制并发，使用非阻塞有界投递，满时明确返回忙，不阻塞读线程。每源线程独占自己的 WGC、D3D11 设备上下文和写入槽；线程总数受原有来源和主控预算限制。短锁只查绑定、租约状态和代次，不持锁等待 WGC、GPU 或客户端。急停仍在原分支执行，先使在途视频失效，不等待线程退出；普通输入仍串行。视频线程不清零全局 abort 标志。
6. 复用 `frame_export.rs::WindowSource::next_until` 和 `frame_clock.rs` 的时间校验，传入取消检查。首次只接受加入之后的新帧，此后按上次真实源时间推进，丢弃重复、过期、倒序及跨代画面。复制前后和回复前复核原目标、尺寸、设备、槽、停止代次与访问条件。沿用 WGC `SystemRelativeTime` 的 100 ns 刻度和按帧龄换算的 `capturedAtMs`，不得用发送时间补帧。静止无帧是可取消的有界等待，不忙轮询，不伪造帧；达到原借帧超时按原协议结束。身份变化、设备丢失、纹理异常则停源并要求重开，不回退到桌面。
7. 返回经 `FrameReplyValidation.CheckCapture`、帧龄与连接复核后再进入 `WindowFrameFanout`。沿用一张组输入纹理、每读者两张独立输出纹理，最多 8 个名额、合计 256 MiB 像素预算。`DirectFrameSlot.BufferedPair.Copy` 当前每读者最多等 5 ms；连续路径改为非阻塞尝试，忙则跳过该读者、计丢帧并保持槽状态一致，不覆盖借出的槽；互斥异常只淘汰故障读者。`ReadOnlyFrameBuffer` 和 `TickAsync` 区分「本轮无人写入」与「已无读者」，避免全员忙一次后永久停泵。保留借出 5 秒、空闲 30 秒超时。
8. 视频只返回源时间和只读绑定，不建立 `Pending`，不写 `latest_input / input_source / input_gpu / input_fence`，也不接受控制确认。控制仍按原来的槽、租约、时间、动作序号和 epoch 检查。测试须覆盖用视频票据冒充控制帧被拒绝。

### 停止和回收

9. 以实际加入分发的读者而非仅已 `open` 的数量驱动采集。最后一个活跃读者离开即取消该轮取帧并发送按运行标识匹配的 `gpu_video_stop`，即使另有仅预留的管道也不继续采集。新读者加入时使用新运行标识。`ReleaseReaderAsync` 仍负责等待本地复制排空、释放双槽和最终组预算；不等待外部进程释放持有的旧纹理，不复用失效资源名。
10. 关闭开关、停用 MCP、会话断开、窗口失效和急停均触发取消。停止信号不排入可能已满的读帧队列；代理在采集线程上析构 WGC 与 GPU 资源，断线或停止通知丢失时由空闲期限兜底。迟到回执不能发布或恢复旧组。日志只记阶段、耗时、丢帧和失败原因，不记录令牌、管道密钥、纹理名或画面。

## 4. 验证与验收

- 本地只做源代码、差异、协议字段与无需编译的语法检查。提交前核对暂存范围，更新 `winui3/CHANGELOG.md` 测试版对应小节、`winui3/docs/shared-frames.md` 和 `winui3/docs/agent-protocol.md`。编译及需编译的测试只走 GitHub Actions，检查 `.github/workflows/build.yml` 过滤项确实执行新增用例，记录运行 ID、head SHA、作业结论。
- `tests/AgentWindowChecks` 扩展 `ReadOnlyFrameChecks`、`WindowFrameFanoutChecks` 和 `LocalFramePipeChecks`：缺省/显式配置、旧代理、无人借帧零采集、同源双读者只抓一次、慢读与全忙恢复、延迟回执、最后活跃读者退出、关开竞态和预算归还。Rust 测试用同步屏障让普通输入保持未完成，断言此时视频读可返回而第二次输入仍排队；覆盖满队列急停、拒绝控制字段、跨代、断线和取消清理。测试不以单纯 sleep 作为并发证据。
- 真机用配套主控和代理重连同一本机通道，在持续运动且能显示帧号的测试窗口，用 `tools/frame-sdk/window_pipe.hpp` 读票据并抽样核对实际像素。固定分辨率、显卡、负载、可见性、预热和目标 FPS，先测无输入，再测短按、1/3/5 秒长按、组合键及拖动；分别覆盖传统阻塞调用和 v2 分离按下/松开，长租约按需续期。每组记录源时间间隔与客户端确认间隔的 P50/P95/P99、最大值、动作期间变化帧数、输入延迟与超时。验收要求动作尚未结束就持续收到变化帧，不能只看到首尾；在稳定 30 FPS 基线下，以每个完整 1 秒动作区间均有多张变化帧、无与动作等长空档为最低标准。
- 同源一快一慢、断管、持槽超时、窗口销毁或尺寸变化、急停与重新连接时，核验其他读者和输入不被慢读者阻塞，急停能释放按键，不能跨目标交付。检查最后退订后线程、WGC、纹理与名额可回收。
- 对比关闭、开启无订阅、开启有订阅三态，补充关闭但使用旧管道的对照。分别记录主控和代理 CPU、GPU、进程内存、专用及共享显存、输入延迟和帧间隔；无订阅时无持续视频活动。区分预算估算、云端测试和真机实测，不承诺未经测量的性能增幅。PR 标明未完成的硬件验证，不把编译成功当成功能验收。
