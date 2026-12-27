# Skydive dev.539：输入派发顺序、拒绝回执与注销后恢复

状态：已确认。仅在 PR #49 `feat/48-skydive-channel` 实施，当前基线 `f502960167ba8dd0aa5f208ccfb6bdcd1d28f242`，dev.539 测试合并 `17c16f41939bdb8bd4b1c8f6e4a3c8d844215ef1`。不改主线、不正式发布。

## 1. 已核实的现象与判断边界

- 主控、原生组件、收发器及部署代理与同次构建一致。失败轮次收到 6 张临时复采真帧的本地收发器回执，常驻帧为 0。随后出现一个常驻源空闲回包、另一个请求被拒、`sky.bound-command-denied 303` 和顶栏 `403`，并保留输入未确认标记。不是此前的 `305`，也没有本次 HTTP 403 的证据。
- 依据代理结束时间及 1203 ms 耗时，常驻读取约早于未决标记创建 12 ms。两个请求编号不同；旧代理没有记录被拒请求的动作种类和精确原因，不能断定具体按键、是否进入执行线程或应用是否响应。原包离线验证了采样锁交接时 `TrySample` 可返回空，未向真实会话发输入。
- `Services/SkydiveLive.cs::VideoFrame` 在未获得采样锁时仍发普通读。`agent-rs/src/session.rs` 把读取与 `input_batch_v1` 预检交给同一 `mcp_rx` 线程；`sky_frames.rs::idle_reply` 会清除 `input_gpu/latest_input`，而 `sky_scope.rs::automation_target` 正需要该绑定。结果是普通读可能抢在动作前清空授权，`prepare_automation` 无法生成作业。这是可从代码构造的竞争，符合本次时序，尚不能认定是现场唯一原因。
- 系统注销事件、应用注销完成记录、会话列表和代理换代证明原副会话已消失，同账号已进入新会话。旧标记仍指向原会话。`FreeRdpChannelInput.CheckRecovery` 目前在协调器初始化及预检取图后触发，注销完成本身不会立即刷新。新会话不应再次被注销。

## 2. 让输入先于下一次读取入队

- 修改 `winui3/src/Yomori.App/Services/{SkyFramePolicy,SkydiveLive,BoundControlExecutor,UnifiedInputSession}.cs`。将 `SkySampleGate` 从“拿不到复采锁就读常驻帧”改成明确的三种结果：允许正常取帧、等待派发入队、只允许常驻证据帧。对普通读和复采统一仲裁，状态转换由同一授权段管理；不依赖 `Task.Yield()`、线程唤醒顺序或增加睡眠时间。
- `DispatchAsync` 在等待采样结束前登记派发意图。已开始的读必须完成确认或确定未写槽后退出，后续读不得抢跑。派发前复查用户轮次、最早分片、授权、目标和代次、前台、绑定、模式与剩余预算。若画面即将过期且尚未持键或预留输入，只允许视频泵在原目标执行一次有界的优先真帧复核；等待期间不创建输入标记。无有效前台、场景或模式变化、超时均不得沿用旧授权或执行旧指令。
- 在 `AgentProtocol.cs::WriteAsync`、`AgentSessionServer.cs::CallMcpAsync`、`UnifiedInputSession.cs::ExecuteAsync` 复用同连接串行写入。增加仅内部使用的一次性写入进度通知，只有完整 `input_batch_v1` 请求在同一连接写入并刷新成功后才允许下一次原源读取入队；不把写入当成执行成功。写前拒绝、取消、半写、断线都必须唤醒等待者，区分明确未发送与可能发送。不得持门等待整批完成或等待证据帧。释放请求也走同一顺序；续期、F8、总锁、停止和实际释放不能被等帧阻塞。
- 代理继续在原工作线程串行核验窗口和 GPU，不跨线程共享 WGC 对象。`session.rs` 在处理同一连接的输入预检后才允许后续读影响绑定。长动作或持键期间不得把临时复采当证据，禁止新输入穿透；投递和释放完成后只接受同目标、同代次且源 QPC 严格晚于回执屏障的常驻真帧。像素相同本身不构成失败；缓存、临时复采、空闲、视频写入时间和服务回执都不能替代操作后的真帧。保持 3 秒证据预算和不重放原则。若常驻源确实无后续帧，明确提示缺少证据，不谎报成功。

## 3. 拒绝分类与未决保护

- `winui3/agent-rs/src/{session,automation,sky_scope}.rs`：为 Skydive 增加显式协商的预检拒绝回执。区分排队过期、没有可用绑定、目标/前台变化、输入模式、策略、执行中断和释放不明。仅当同一授权、同序号的作业还未启动、未调用注入、没有遗留持键或未决操作，才能证明本批零投递。记录请求关联号、阶段、白名单数字原因、耗时及计数，不记录账号、令牌、画面、命令或按键。直接 MCP 保留原有接口和权限。
- `UnifiedInputSession`、`BoundControlExecutor`、`SkydiveLive`、`CodexRpc` 和 `MainWindow.SkydiveHeader` 对同一错误使用一致分类，避免无类型 `SkyReceipt.Invalid()` 在不同层分别变成 303/403。明确零投递、同授权仍有效且只是画面过期时，仅拒绝本组并恢复采样，按原顺序回执，不自动重投。真实换窗、换代、撤销及完整性异常仍停止。旧代理、回包缺失、序号不符、可能有部分输入或释放不明一律不能按零投递清除保护。
- 只有本轮自己创建且经核实尚未投递的标记才能按已有完成路径结算。不得清除历史标记、别的授权标记或持键未决标记。就地修正空闲统计顺序，确保发生空闲后即使立即终止也不会同时报告零次空闲。

## 4. 注销成功后刷新恢复状态

- `ViewModels/MainViewModel.SurfaceLogoff.cs::LogoffConnectedSurfacesAsync` 在本机目标注销成功、旧控制已结束后请求协调器复核；`Services/CodexSessionCoordinator.cs` 在新一次授权开始前也可独立检查，避免必须先取图或发起网络请求。复用 `FreeRdpChannelInput.CheckRecovery`、`RdpSessionService.EnumerateSessions(out complete)` 和 `CodexObservationGuard.RecoveryVerified`，严禁凭账号相同、连接断开或代理换代判断已注销。
- 仅在无在途派发、无持键、旧段已收尾、完整非空的本机会话列表中原标记对应会话确实不存在、标记仍为同一份时，由应用内既有恢复逻辑清理并同步 `InputUncertain`、内存保护和顶栏提示。复核与新授权、标记预留互斥，不能在后台拿旧结果覆盖新状态。原会话仍在（含断开）、枚举不完整、标记损坏、清理失败或身份有歧义时保留阻断并说明原因。不自动注销、重连、启动共享或重放任务。

## 5. 验证与交付

1. `winui3/tests/DiagnosticChecks/SkydiveChecks.cs`、`AgentWindowChecks/Program.cs` 用可控屏障与假代理跑真实调度及传输入口，复现“第六次复采结束 → 待派发 → 普通读提前约 12 ms → 1200 ms 空闲”。验证派发意图登记后普通读无法越过输入，写入成功后常驻证据帧不死锁；覆盖写前取消、半写、同一批拒绝、部分执行、持键释放、F8、切窗、过期和暂停。不能只断言信号量返回值。
2. Rust 离线验证队列先后、绑定失效是否零投递、序号和用户代次隔离。主控验证确认未投递才结算本轮保护，未知结果保留标记，操作后相同像素但更新的真实源时间可接受，复采和旧帧不可结算。复现断开未注销、注销后同账号新会话、标记被替换和 WTS 枚举不完整等场景，验证只回收已结束的原会话。
3. 更新 `winui3/CHANGELOG.md`、`winui3/docs/agent-protocol.md`、`winui3/docs/shared-frames.md` 和验收步骤。只在隔离树实施；本地静态解析和同包无设备离线验证，编译与编译型回归只走 GitHub Actions。按 PR 头、测试合并 SHA、运行及工件摘要核验安装器和配套探针。真实建会、采集、键鼠及程序效果由本人在独立无敏感副会话验收或另行明确授权，不用测试结果替代现场结论。
