# Issue #50 第二阶段：指定窗口独立持续发布与安装实测

状态：方案 3 已确认。云端构建与真机对照结果以对应提交和实测记录为准。目标：[PR #51](https://github.com/AITNR/Yomori/pull/51)，独立工作树 `feat/50-continuous-window-stream`，已核对远端与本地均为 `8d643cef078b693c4b31e16a98f4ba03a953fd1e`，相对 `origin/main` 的 `723fe64` 领先 2 个提交。只更新 #51，不合并 #49，不修改多画面、SkyDrive 或主分支。下文源码路径相对 `winui3/`。

## 1. 现状与可验证假设

- 本次只读检查：安装目录 `C:\Program Files\Yomori` 的主控为 `2.6.6-dev.483`，对应 Actions `51844745992`。随包代理与 `C:\ProgramData\Yomori\agent` 部署副本 SHA-256 相同，启动日志和 `yomori_status` 均显示三路 `3.2.22` 在线，其中一路 `direct_gpu` 画面 Connected。配置中连续视频已开启，30 FPS。这是检查时的状态，安装前复核；不能再用上一次的 dev.484 来解释当前表现。
- 多画面：`agent-rs/src/gpu_direct_capture.rs` 的 `wgc-publisher` 独立调用 `capture_latest_to_shared_gpu`，成功才 `publish_seq`；`Services/DirectGpuControlBlock.cs`、`DirectGpuBridge.cs` 和 `Views/RdpView.xaml.cs` 根据激活状态、帧率上限与 `PublishedSeq` 消费。预览不靠一帧一次的 MCP 请求。只借鉴生产方式，不拿桌面整屏代替指定窗口，也不修改已有 64 字节控制块。
- #51 第一阶段：`Services/YomoriMcpServer.Frames.cs::CreateGroup` → `ReadOnlyFramePump.cs::WindowFrameProducer` → `AgentSessionServer.ReadWindowVideoAsync` 每轮发 `gpu_video_read`。`agent-rs/src/window_video.rs::Workers::read` 的线程等待请求，`Capture::read` 每次以 `max(ticks(), last)` 为下界，随后 `WindowSource::next_until` 等另一张新帧。已与传统长按线程分离，但仍受请求往返、主控调度、逐帧 UI 复核和重复限频影响。源码不能证明这就是整段按住期间停帧的唯一原因。
- 入口和客户端也是独立变量：`yomori_frames(action=pipe_open)` 与 `yomori_frame_stream(action=open)` 进入同一双槽管道；普通 `open/acquire/release`、PNG、控制帧不走这里。`LocalFramePipe.RunAsync` 和 `tools/frame-sdk/window_pipe.hpp::read` 要求读者主动借还，未读旧帧会被覆盖。若读者线程同步等待输入返回，不可能靠服务端保留所有中间帧。先记录实际入口和连续读者基线，再做对照，不把单槽接入误报为视频路径。

## 2. 交付边界

保留原设置及缺字段默认关闭、1–60 FPS（默认 30）、本机同用户同会话管道认证、D3D11、25 字节票据、`forInput=false` 和旧控制校验。仅开启后的指定窗口双槽管道改为持续发布。不开启、未订阅或只开流未借帧均不启动发布线程。无编码、录制、网络推流、桌面回退或控制授权。单槽继续按需取得请求之后的帧，不静默改成读取历史最新帧。文档和 `pipe_status` 明示是否进入持续模式；提供独立读帧示例和实测程序，避免用户误把同步截图当持续订阅。

## 3. 数据流与接入点

`首位读者借帧 → 主控建立本轮共享资源并发一次 start → 代理独立 WGC 到帧 → 写空闲纹理、发布真实时间和序号 → 主控等通知、取最新完成帧 → 读者独立双槽 → 最后活跃读者退出、stop、释放`

### 3.1 生命周期与协商

1. `YomoriMcpServer.Frames.cs::ProbeFrameAsync / OpenBufferedWindowAsync / CreateGroup / ReleaseReaderAsync` 保留每次开流身份检查、`GroupKey`、预约数和绑定计数。按连接协商新增的版本化发布能力，分别验证前台无租约及 v2 observe 的规则。新主控遇旧代理明确要求更新并重连，不假装进入持续模式。旧主控与新代理保留既有协议。同步更新代理 Cargo 版本与锁文件，按远端基线确认版本号。
2. `AgentProtocol.cs`、`AgentSessionServer.cs`、Rust `proto.rs / session.rs::read_loop / window_video.rs` 增加版本化 `start / stop`，沿用 `gpu_video_info / release` 的探测与配对归还。请求带只读绑定、原生尺寸、显卡、不可复用的运行代次及主控生成的资源标识。先登记组再启动，启动回执只表示就绪，首个像素须另验。稳定运行不再调 `gpu_video_read`，不逐帧发送回执或把帧塞进会话写队列。调 FPS 通过控制块更新。
3. 组状态为预留、启动中、运行中、停止中、已回收。最后实际借帧的读者离开立即取消本轮，即使另有未借帧的预约。若新读者恰在停止时加入，等旧轮退场，用新代次和新资源启动，旧回执不得清掉新轮。启动超时、握手失败、关开开关或连接换代时成对回收；每次成功探测只归还一次。

### 3.2 窗口生产与同步

1. 新增窗口专用共享控制块（C# `WindowVideoControlBlock.cs` 与 Rust 对应模块），沿用 `DirectGpuControlBlock` 的跨会话命名对象权限思路。主控创建、代理仅打开，拒绝重名、字段越界、代次或 SID 不符。固定布局含 magic、版本、大小、运行代次、尺寸、LUID、停止标志、FPS、健康状态、双向心跳、发布计数；每槽有对齐的原子状态、发布序号、WGC 源 ticks、`capturedAtMs`。双方测试尺寸及字段偏移。另配每组一个可合并的新帧唤醒事件，事件仅作提示，真值为控制块与纹理锁。所有句柄在停止后释放，不对外暴露内部资源名。
2. `window_video.rs::Workers / Capture` 用每源一个线程持有 WinRT、WGC 帧池、D3D11 上下文、窗口销毁跟踪与两个缓存写入目标。`frame_export.rs` 从 `wait_candidate / next_until / copy_checked` 抽取仅适用于发布的读取路径，保留旧调用语义。以 WGC `FrameArrived` 唤醒；第一次以本轮启动后为下界，后续按最后成功的真实源时间推进，丢弃重复、过期和跨代帧。限频只在生产端做一次，按单调时钟跟随目标间隔，限频期间排空过期候选、只留最新有效帧，不补发积压、不用当前时间替代源时间。静止时等事件，只更新健康状态，不产生帧、不重复旧像素。
3. 保留进程创建时间、HWND 生命周期、DPI、客户区、会话、LUID、权限和停止代次检查；复制前后及发布前复核。短锁内只取状态快照，不等 GPU、WGC、UI 或客户端。输入仍串行，急停先撤销发布并按原有路径松键，不等发布线程退出。视频不写 `Pending`、租约或控制帧序号，拒绝 `afterInputSequence` 和输入参数。
4. `DirectFrameSlot.cs` 为持续模式提供两张组输入纹理，保留每位读者的两张独立输出。用同一 D3D11 设备，限定只有本组分发线程提交复制。每槽 `空闲 → 写入 → 就绪 → 读取 → 空闲`：生产者 CAS 占空闲槽，拿 keyed mutex 键 0，提交并释放到键 1，填本槽元数据后以 release 发布就绪状态及序号，再触发事件。消费者 acquire 读状态，CAS 认领最新完成槽，核对代次和序号，取得键 1，复制完毕归还键 0 后才置空闲。较旧就绪槽亦须正确取还互斥键才能跳过。两槽都忙时跳过新候选并计数，不阻塞、不覆盖读中槽；超时和设备丢失分开处理。源失效或写入后复核失败时禁止发布，整轮退役，不复用状态不明的槽。
5. 预算按 `(2 + 2 × 活跃及预留读者数) × 宽 × 高 × 4` 核算，上限仍为 8 个订阅、256 MiB。按资源实际创建时点预留/返还。1080p 单读者像素纹理约 31.64 MiB，比原 3 张增加约 7.91 MiB；不含驱动及 WGC 帧池。`BufferedPair` 不得按新增的双输入总预算再次翻倍收费。预算不足明确拒绝并回滚。

### 3.3 主控消费与故障处理

- `ReadOnlyFramePump.cs::WindowFrameProducer` 连续分支改等发布事件、取消或健康检查，移除逐帧 `Task.Delay` 和 `ReadWindowVideoAsync`。唤醒前后复查序号，避免事件合并造成漏读。仅取最新完整帧，不能把发布计数当 WGC 源 ticks。`WindowFrameFanout.cs / ReadOnlyFrameBuffer.cs` 保持借还、忙槽跳过和独立超时；迟加入者记录加入水位，只收之后的新帧。保留每读者借还 5 秒、空闲 30 秒限制。客户端端到端读取不改成无界排队。
- 不用每帧两次 UI 往返推动发布。将原 `ValidateAsync` 中的连接、通道、用户和桥检查拆为开流/变更时复核与每轮交付前的可撤销快照检查。覆盖连接替换、账户变化、通道删除、MCP 关闭、急停及关开设置；无法证明快照有效时拒绝交付。主控卡住或死亡时代理靠有界心跳超时退出，静止窗口不按丢帧判死。先撤销、唤醒并排空复制，再释放共享资源，停止回执仅在代理资源已析构后确认；失败须报告，不能假报已释放。
- `YomoriMcpServer.FramePipe.cs` 在 `pipe_status` 增加兼容字段：实际模式、目标 FPS、源发布数、主控接收数、源槽忙丢弃、读者丢弃、已确认数和最近真实源时间。避免逐帧日志；拒绝、超时及回收失败按 `FailureLog` 记录，不写像素、密钥、绑定和资源名。可由计数区分源未发布、主控未分发、客户端未读取。

## 4. 验证、安装与验收

1. 只在 GitHub Actions 编译。先提供可在 dev.483 与新版共用的测试窗口和独立读者：扩展 `tests/WindowInputProbe`、`tools/frame-sdk/window_pipe.hpp` 配套测试及 `.github/workflows/build.yml`，将实测工具作为独立工件。读取线程独立于输入和 UI；用可见递增帧号、移动块或像素标记核对帧内容，不保存用户截图。补一个故意同步等输入的对照读者，证明客户端阻塞与生产者停顿可区分。
2. `tests/AgentWindowChecks` 及 Rust 单测覆盖跨语言控制块布局、只启动一次、无逐帧 RPC、跨代/错槽/错时间拒绝、旧读者超时、慢读与全忙恢复、无订阅零生产、停启竞态、断线、旧代理提示和视频不可授权输入。用同步屏障卡住输入和主控消费，分别断言生产仍可推进或有界丢帧，急停不排队。CI 明确检查新增测试执行数量。更新 `CHANGELOG.md`、`docs/shared-frames.md` 和 `docs/agent-protocol.md`，核对暂存差异后推送原 PR #51，按 head SHA、运行 ID、作业和归档核实。
3. 覆盖安装前先测当前 dev.483 基线，核对正在使用的通道和任务，保留可回退安装包及用户配置；只使用确认的专用测试窗口，不向实际游戏、其他通道或未授权应用输入。若有运行任务、目标不明确、管理权限或 UAC 待处理，暂停并告知。取新版匹配 SHA 的 `app-package`，核实 EXE 大小、产品版本与 SHA-256。经正常安装器覆盖升级，确认旧代理已退出、部署副本与随包代理一致、登录自启正常。重启主控、重连原测试通道，复查版本、设置和 `pipe_status` 实际模式后再开流。失败则停测并按授权回退，不修改 #49 分支或合并 PR。
4. 固定 1920×1080、相同设备、窗口、预热及可见状态，分别在 30/60 FPS 下测无输入、短按、长按 1/3/5 秒、组合键及拖动，每项至少 3 轮，分别记录源时间间隔、实际确认间隔 P50/P95/P99 与最大值、动作期间变化帧数、输入时延、错误及急停释放。对比正常读者、慢读者、断管和多画面开关。持续运动下每个完整按住秒内必须有多张真实变化帧，不能只有首尾；建议目标为有效帧率不低于同负载无输入基线的 80%，最大空档不超过 max(250 ms, 基线 P99 的 3 倍)。静止窗口不要求造帧。实测不足时按阶段计数定位、修复并重试。
5. 对比关闭、开启无订阅、开启有订阅状态的 CPU、GPU、进程内存、专用及共享显存、输入延迟；最后退出后核验线程、句柄和预算回收。分别报告云端测试、真机结果和待验证项，不把编译成功当作画面验收。
