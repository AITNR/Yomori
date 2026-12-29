# Skydive：对齐 OpenDive 的持续交互会话

状态：已确认，普通入口待真机验收。基线：PR #49 `feat/48-skydive-channel`，`403a726cab56ecf8cb6ac77b67cf3a78242b9442`（dev.555）。只改本人从普通顶栏开始的交互会话，覆盖已授权单窗口和整屏；不把权限延伸到外部委派、普通 MCP、专用探针或其他通道。取代旧方案中本机任务 90 秒、60 次动作、单次开麦 15 秒、正常结束关麦及连续拒绝收尾的约定。只在隔离工作树开发，不合并 main、不正式发布。

## 1. 对照和实证

唯一上游 `MARYCOMPLEX/OpenDive`（仓库 ID 1502867073），远端 HEAD 与 main 同为 `b283c08347a8ca66637720e2a468bf3e4fa07fa8`。与 `ce92d3455ad58a07003ce7226f57e3b81c0dd61d` 相比只有 CI、发布工作流和 README 改动，`src/`、LICENSE 无差异。对齐的是官方 RTC 的图形交互行为，不是带参数的 headless 或自定义传输。`src/ui/mod.rs:665,764` 无默认会话时限、用户切换麦克风；`src/core/session.rs:1297,1370,1424,1974` 正常完成后等待下一条，普通运行中 error 提示，session.closed 和断开单独结束。`src/input/executor.rs:1032` 完成时释放输入。保留实际移植来源、版权、旧 pin 和已验证的 confirm / label_text 两项兼容声明，记录这次核对的最新 pin，不复制其工作流、原文错误日志或额外服务字段。

dev.555 原包合成时钟验证：14999ms 麦克风开启、15000ms 关闭，89999ms 任务剩 1ms、90000ms 到期，正常 EndRound 也关麦，动作上限 60；同一解析器第 4097 个不同命令 ID 触发 302。三组规则是“连续同类失败后停止本轮”，不是成功三次就拒绝。最近两次实际退出都是 `peer-stage=51, peer-rejection=1100 → SKY-542`，一轮有拒绝，另一轮零拒绝。删除计时器不能代替修复错误分流；现有数据不足以判断服务端具体原因。

## 2. 生命周期：一个连接，持续文字与语音

下述 C# 文件位于 `winui3/src/Yomori.App/Services/`。`SkydiveLive.RunAsync` 持续收发视频、用户文字和显式开麦的音频；保持同一登录身份、目标、授权代次和 RTC 对端。只把共享、麦克风、当前待执行指令分开管理，不新增用户可见的轮次、限时开关或后台服务。

- `SkydiveVoice.cs::SkyConsoleRound` 删除 `_started/Expired/RemainingMs` 和按 90 秒关闭的分支，只保留正在处理指令、文字/声音来源及提交时序。`SkydiveLive` 的视频调度、首条文字、运行循环、`Authorized` 不再因正常经过时间过期。新文字仍可纠正、替换旧操作，待命可继续使用同一连接；不要把服务 `input.accepted` 当作用户再次授权。
- `BoundControlExecutor.cs::DispatchAsync/Resumable/EndRound` 和 `SkydiveLive` 删除本机 60 次累计动作限制以及相应的自动收尾。计数仅用于显示和诊断。对 `UnifiedInputSession.ExecuteAsync` 传本批实际成本作为代理核对值，单批执行时限按原代理契约，不再从任务剩余时间扣除；`agent-rs/src/automation.rs` 保留所有者、顺序、持有释放与单个有界作业看门狗。长会话不等于一次按键可以永不释放。不影响外部授权票据或挑战测试的独立边界。
- 删除本机 `lastReason/refusals >= 3` 触发的结束、静音和提示。每个新 ID 的同类动作（含重复移动、同键短按）按原顺序独立执行；单项无效时只按原协议结算该组，后续新组仍可执行。不能让失败的前置点击之后的按键误入别处。保留 `replace_queued`、真实重复 ID 防重放、已成功前缀、一次 K 和不明结果不补发。
- `skydive-rs/src/opendive/session.rs::Stream::ingest`、`SkydiveCommands.ReadGroup` 去掉累计 4096 次即终止的双重上限。以同一连接为作用域保留准确去重记录，保留开草稿、并发队列及单消息边界；不得清空老 ID 让旧操作再次执行。长时回放测内存增长，连接释放时回收。累计统计不得变成新的操作上限。
- `done/task.finish/computer.task.finished`：只结算当前任务，释放持有、核实真实回执、退休旧命令，回待命；不关闭共享或麦克风，不丢弃已明确提交的新纠正。`SkyRunControl.BeginClosing/Idle` 与 `SkydiveLive.EndRound` 拆开正常完成和真正中止，不再把普通完成当作 `Disconnect`。未明确收到终态只算同一会话追加，不伪造任务完成。

## 3. 麦克风由用户开关

- `SkyVoiceGate.Enable/Enabled/Mute` 删除开麦 `_until`、`Remaining` 和读取状态时的自动静音。默认静音，点击开麦后持续采音并发送，点击关麦立即丢弃待发包并作废采音代次，不影响视频和文字。`Views/MainWindow.SkydiveHeader.cs` 移除倒数和“最多 15 秒”，展示持续开麦状态，关麦按钮在收尾和临时等待时仍可用。同步 `Views/SettingsPage.xaml`、使用说明、隐私提示，不保存或自动恢复上一次开麦授权。
- 正常任务完成、单项拒绝、追加文字不调用 `Voice.Mute/Disconnect`。持续开麦时不靠 `ActiveEpoch` 改变来启动下一轮；按终态之后新鲜且已确认的非静音音频建立下一条语音指令的有效边界。只清前一条任务的语音判定、待发旧包和旧命令，不重启录音设备，不重置同一次开麦的递增包序号；迟到 ACK 不能沿用上轮声音或唤醒旧任务。手动关麦只停止新音频，不把普通关麦当作结束共享或取消已接受任务；停止/F8 才是紧急撤销。无法判明归属的旧指令不执行。
- `SkyRunControl.CheckMic/WaitForFrame/PublishedVideo`、`SkydiveMicrophone.RunAsync`、`SkydiveLive.SendAudio`：区分短时画面抖动和真实故障。单次超过 350ms 或一次空帧不能永久拨回静音；同一授权内出现短时断帧暂停提交旧音频和输入、清空积压，显示“等待画面”，有同源新帧后只送新音频。手动静音、设备丢失、授权撤销、目标变化、真实连接错误后不得自动开麦。语音设备独立故障告知用户，能保留文字共享就保留；音频包有效时长、回执关联和撤销机制不是开麦倒计时。

## 4. 运行时错误、退出及暂停

- `skydive-rs/src/opendive/session.rs::classify/live/rejection_detail` 和 `SkydiveLive.Receive/pump/PeerFailure`：区分建会失败、运行中普通 `error`、服务明确结束、RTC 关闭和真实安全异常。对本人正常运行中的可恢复错误，按上游提示并继续监听；错误作用于当前指令时如实结算，绝不重发。不要再把所有顶层 `error` 直接 `return Err(51)` → `deadline.Cancel()`。未分类事件保留脱敏分型，暂停受影响输入、释放并退休旧队列，在会话确实可用且有新用户指令时继续；不能确认是否还有效则明确停控，不能忽略真实终止或盲目换连接。只扩展本机进程间状态通知，不添加服务字段；日志无错误原文、令牌、用户内容、坐标、按键或音视频。
- `stop/hangup`、`session.closed`、RTC 或媒体故障、身份失效、明确致命错误、服务安全停机、目标或授权丢失、输入/释放不明仍立即停止相应控制，保留 F8、总锁和人工接管。出错后不重放旧任务。区分普通操作失败和共享失效，顶栏不要把它们都显示为同一错误。
- `Views/MainWindow.xaml.cs` 的页面切换和 `MainWindow.SkydiveHeader.cs` 的页面引用比较同步核对：本人普通导航且同一目标、共享状态和停止入口仍有效时，不以换页本身终止；不得跨越实际目标卸载、连接换代、撤权、失焦或退出后继续采集。`CodexSessionCoordinator`、`SkyRunControl.WaitForResumeAsync` 不对本机手动暂停再设 15 秒强制退出；暂停停止传输及输入，恢复需用户操作并复核原授权，过期明确要求重新选择，不自动续接、改目标或开麦。整屏暂停仍撤销授权。
- 不新增全局倒计时。启动握手、单次采集、卡死检测、输入回执与断线释放仍有故障判定时间；不把它们用作健康会话的寿命。外部 Agent 的 15 秒心跳、120 秒委派票据、非本机交互时限、专用探针和普通 MCP 不获无限授权。

## 5. 验证与交付

1. 本机先做合成时钟与匿名事件回放。`winui3/tests/DiagnosticChecks/SkydiveChecks.cs`、Rust 会话和语音测试、必要的代理回环覆盖：15 秒、90 秒、60/61 次动作、4096/4097 个不同 ID 前后都可继续；累计至少 1 万个新 ID，旧 ID 重放仍拒绝；多组相同合法动作都执行、三组同类失败后下一合法组仍执行，未决不重试。检验长会话内存和日志增长。
2. 同一对端验证“开麦 → 任务完成 → 不重新开麦说下一句 → 文字纠正 → 手动关麦 → 继续文字 → 再开麦”，检查无重复首条、无旧语音复用、无额外连接；覆盖临时断帧、关麦与迟到 ACK 竞态、页面切换、暂停、F8、失焦、设备与连接错误。模拟普通 error 后仍能接收新的有效事件，另验 `session.closed`、真实断线及安全事件确实停止。不得用合成测试冒充真实服务可恢复。
3. 更新 `winui3/CHANGELOG.md`、`winui3/docs/agent-protocol.md`、`winui3/tests/WindowInputProbe/Skydive.md` 及相关提示。检查工作树、上游来源与依赖许可、脚本及语法。所有编译只用 GitHub Actions；仅快进 PR #49，核对运行 SHA、测试实际执行与原包。真机验收由用户主动开麦、连续使用跨越原限制，区分共享持续、任务执行及实际效果。
