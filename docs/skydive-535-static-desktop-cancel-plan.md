# Skydive dev.535：静止桌面持续共享与画面锁误取消修复计划

状态：已确认。基线为 `feat/48-skydive-channel` 的 `a0b918e97b0571410f1a028affe4005fed35b497`，dev.535 测试合并 `d0155c551b59cb459e76e455235d99bb161e1cca`。只在 PR #49 隔离树实施，不改主线、不正式发布。

## 1. 现场判断和范围

- 使用者确认目标是静止桌面，没有切换主窗口。新一轮首帧读取等了约 1.2 秒，同源重建约 0.11 秒返回成功，阶段从 546 进入 547，说明至少一次视频写入得到本地收发器回执。其后连续 5 次读取空闲。重建回包至 `sky.header-drive 305` 仅约 6.59 秒，不是 15 秒无有效画面的终止条件。没有证据证明服务已看见画面或执行过输入。
- 普通运行日志在本次退出同一秒记录同一通道的“已锁定画面输入”，通道、Windows 会话和代理端口核对一致，配置中总锁关闭。语音工作循环已观察到取消，约 36 毫秒后代理才拒绝运行了约 209 毫秒的在途取帧；拒绝类别 7 不是唯一根因，主控拒绝记录的数字是监听端口。画面锁有直接取消路径，是这次 305 的强证据。历史其他 305 没有同样的锁定记录，不归为同一原因；旧日志不能还原所有撤销来源。
- `sky.frame-idle` 表示在期限内没有合格的新源帧、共享槽未写入；不能证明没有回调，也不能证明画面损坏。当前实现把一次空闲与失去媒体、操作资格和文字发送能力捆绑。原包离线回放确认：只有重建帧时不再开放重建额度；每次空闲重置模式，单帧不能恢复两帧稳定条件。现场普通成功帧未逐张记录，单帧是复现条件而非现场帧数结论。
- 仅处理普通 Skydive 副会话整屏和已授权窗口；不改默认选择、一键授权、RTC 登录、模型、MCP 公开接口、日历、普通 RDP 渲染和共享 DLL。参考 MARYCOMPLEX/OpenDive 固定提交 `a5ab2084ee5e2ef029bcac5bb662a683be9431a6` 的主动采样思路，保留副会话 GPU 路径，不引入主控截图、GDI、CPU 视频或高频 PNG。

## 2. 将人工画面锁与控制授权分开

1. `winui3/src/Yomori.App/ViewModels/MainViewModel.cs::SetSurfaceInputLocked` 目前按 `Testing && 同通道` 调用 `StopAsync()`；`Services/CodexSessionCoordinator.cs::DriveAsync` 也会把普通控制设为 `Testing=true`。改为显式判断操作类型：只有同目标的专用探针测试仍因人工上锁停止。普通整屏、指定窗口在锁定或解锁时不撤销。保持用户偏好保存、刷新、人工按键收尾与失败处理，不能通过强改配置避免停止。
2. `Views/MainWindow.SkydiveHeader.cs::StartDriveAsync/DriveCurrent/DriveRestriction` 和 `_driveWatch` 复用同一锁策略。移除普通目标对启动时 `_driveManualLocked` 的相等性要求，禁止在异步 `Validate` 和 350 ms 监视器中二次撤销。探针必须持续满足人工解锁；总锁始终单独检查，不将 `IsSurfaceInputLocked` 的复合值当作唯一授权条件。
3. `ViewModels/MainViewModel.Codex.cs::SetControlLock/CodexTargetFor`、`Services/CodexObservationGuard.cs` 与 `RdpEmbeddedClient` 保持原有安全边界：同目标及别名总锁立即撤销；独占期间解除人工画面锁也不放行手动穿透；不屏蔽 F8、本人停止、显式接管、主控失焦、实际切页、断线、换代或输入释放不明。任务期间人工解锁维持既有行为。不得删除所有 `InputStarting` 检查。

## 3. 静止不等于失联：真实采样、连接与动作证据分开

### 3.1 副会话代理

- 在 `winui3/agent-rs/src/session.rs`、`sky_frames.rs::LiveFrames`、`sky_monitor.rs::monitor_frame/confirm_monitor`、`window_gpu_v2.rs::gpu_v2`、`window_gpu.rs::confirm_gpu` 增加受协商的普通实时复采能力。仅用于已授权实时段，预检、探针、通用截图和旧协议保持严格语义。主控和代理显式协商，能力不足明确提示更新代理，不把旧回包误判为新协议。
- 常态保留原 WGC 连续源、最新帧优先和 10 FPS 上限。静止时先短等主源；在**未写槽**且来源仍有效时，按限频策略在同一采集线程对同一显示器或窗口做独立、单次 WGC GPU 采样，使用 `frame_export.rs::WindowSource::new_monitor/new`、`wait_candidate/next_until` 的真实首帧路径。主源保持，来帧即优先恢复连续流；临时采样与主源串行，共用一次交付，不能同时写槽。初始目标为静止约 1 次/秒，最多一个在途；首帧后第二个模式样本、文字或开麦准备可优先请求一次，但合并重复请求并限频。验证启动成本、资源释放和成功率，不以反复销毁主源、无间隔重试或无限重建作为保活。
- `frame_clock.rs::Candidate` 延用真实 WGC 源时间。独立采样必须严格晚于采样启动前下限、最近确认时间和相应屏障。复核原会话、连接及授权代次、来源令牌、单屏映射、适配器、显示器/窗口身份、尺寸、客户区、DPI、遮挡和前台变更代次，防止 A→B→A。确认须关联本次采样来源和真实 LUID，不能只验常驻主源。指定窗口不得扩大为桌面。禁止给 `last_gpu_tex` 重新打时间戳，禁止用普通发布器心跳、重发包或预检 PNG 伪造新帧。
- `automation.rs::streaming_source/can_reopen_capture` 与主控共同限制：只在同所有者、无执行中批次、无持键、无未决输入和未撤销时发起独立采样；调度、写槽前、交付和确认均复查。复采期间不得与新动作竞速。原源失败、目标不一致、复制或互斥锁不明直接停，不用复采绕过；复采也无新帧则退避，保留首帧 4 秒、运行 15 秒真实无帧保护和主源一次修复上限，不能靠空闲或心跳刷新保护时间。暂停、停止、异常均排空在途请求并在原线程释放临时资源。

### 3.2 主控与顶栏

- `Services/AgentSessionServer.cs::CaptureGpuAsync`、`WindowGpuCapture.cs::ReadSourceAsync/ReadVideoAsync` 和 `WindowGpuCapture.Control.cs::ConfirmAsync` 区分连续真帧、同目标独立真帧、无写入空闲及失败。复用 GPU 确认、序号与时间、纹理交接和原 `V → F/f` 回执。只有合格真帧且收到本地视频回执才更新已写入时间；不把回执称为模型已经看见。空闲不换锁、不升序、不生成输入绑定。无合格前台的 `monitor-only` 只能观察。
- `SkyFramePolicy.cs`、`SkydiveLive.cs::VideoFrame/VideoLoop`、`SkydiveVoice.cs::SkyRunControl` 和 `Views/MainWindow.SkydiveHeader.cs::RefreshDriveHeader` 区分启动、连续共享、已验证的低频共享、失去新鲜画面、停止。主源短暂无候选只是采样内部状态，不立即调用 `WaitForFrame/NoFrame/RetireEarlierCommands`；同目标低频真帧持续成功显示“静态共享”，保留文字交互和当前轮次。真帧失效或双路径无法确认时才进入等待，保留草稿、停麦、阻止新操作，旧队列不复活。处理等待期间的服务批次，按序及时拒绝或中断过期项，不能堵住回执或延迟执行。文字只发送一次，未确认不自动重试。
- `SkydiveLive.SendAudio` 现有 350 ms 画面条件和 `SkydiveMicrophone` 同步处理：点击开麦先请求真实复核，只有可持续满足新鲜度才启动或继续；无法满足时明确提示并保持静音，不出现“显示录音但持续丢包”，恢复不自动开麦。不放宽采音授权或用缓存保活绕过门槛。
- `BoundControlExecutor.cs::Sent/NoFrame/DispatchAsync/EvidenceAsync/CloseAsync`、`InputModeResolver.cs` 保留两次真实、同绑定、单调、模式一致的样本；不同采样物理对象不得跳过目标一致性核实。场景跨代、过期或真空闲时失效，未稳定不下发。派发前与在途采样互斥，重新核对最新真实画面、命令和授权时效。普通动作后只接受原连续源且严格晚于投递/释放 QPC 的真帧，独立复采不得给旧动作补证或在收尾中结算。无证据、持键或不明状态保持原有释放、3 秒证据上限及未决保护。不能通过重放动作验证效果。

## 4. 可归因的停止与取帧日志

- 在 `CancelHeaderDrive`、`CodexSessionCoordinator.StopAsync`、`CodexObservationGuard.Revoke`、`SkydiveLive` 的取消源处先记固定原因再取消；每轮独立关联号，首个原因原子保留。区分本人停止、F8/接管、人工锁触发探针停止、总锁、失焦、切页、配置/目标/连接变化、外部撤销、服务撤回、等待超时和未知。`ReleaseAsync`、麦克风清理及迟到 RPC 不能覆盖首因。顶栏保留可读原因，非预期取消才显示对应诊断，不吞掉真正故障。
- 代理区分无候选、候选过旧、撤销/输入代次变化、来源失效、复制与确认失败；主控按请求号关联，按阶段汇总真实连续帧、独立采样、最后一次发布年龄、空闲和失败计数。固定事件名和白名单数字，不记录用户、通道名、目标原文、指令、凭据、设备标识、画面或声音。

## 5. 回归、交付与验收

1. Rust 离线测试及 `winui3/tests/AgentWindowChecks` 假代理：静止首帧后不再来帧、孤立首帧、两秒一帧、同像素但独立源时间、旧时间/缓存拒绝、无候选与全部过期、主源恢复、采样并发与取消、窗口和显示器换代、写槽不明、旧代理能力缺失。证明采样次数有界，无重复写槽与确认。
2. `winui3/tests/DiagnosticChecks/{SkydiveChecks,CodexChannelChecks}.cs`：回放本次 6.59 秒和前次 8.90 秒时序；静止至少 60 秒仍可共享和发送文字，严格区分“复采持续成功”和“两路均失效 15 秒”；首帧不足解锁、第二帧才稳定、只观察桌面不注入、操作后无帧不结算、语音门禁、暂停恢复静音、取消首因不被收尾覆盖。人工锁先锁再启动、运行中锁/解锁、其他通道操作均不误停普通共享；同通道探针上锁、总锁及别名、F8、失焦和断开仍停止。补齐实际入口测试，不能只测试脱离调用点的策略函数。
3. 更新 `winui3/CHANGELOG.md`、`winui3/docs/agent-protocol.md`、`winui3/docs/shared-frames.md` 和 `winui3/tests/WindowInputProbe/Skydive.md`。本地只做非编译检查；编译、Rust 和 WinUI 测试走 GitHub Actions，核对 PR 头、测试合并 SHA、运行、作业和工件。同包做合成 GPU 编码、时间线和假代理回放，检查采样次数与资源回收。硬件不可用或设备未验收要明示。
4. 本人更新主控及配套代理、重新连接无敏感内容的独立副会话后验收：静止桌面 60 秒仍能发文字，运行中反复切换人工锁不出现 305；恢复动态内容后回到连续共享，不改目标、不重发；总锁和 F8 立即停止。另测指定窗口、静态与动态切换时采样耗时、CPU、进程内存、专用及共享 GPU 内存，确认无持续增长。真实输入、收音、模型是否看到画面和应用效果分别确认。未经另行授权不代为安装、重连、建会、采集、开麦或发送输入。
