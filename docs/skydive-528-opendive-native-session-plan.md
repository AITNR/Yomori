# Skydive · 直接移植 MARYCOMPLEX/OpenDive 实时会话，默认副会话整屏、一键开始

状态：已确认；授权本机无设备 RTC 验证和一次空任务在线建会。交付 PR #49 `feat/48-skydive-channel`，核对基线 `51b9cd85098e4af8f9b83c99b3b7e02085ab4984`（Actions #528，测试合并 `38306c2c65fcd0a28b260a58b2621dec87d0b0fd`）。以本次需求替代旧的本机预览二次确认、自定义远端画面码和独立 WebRTC 路径。只使用 [MARYCOMPLEX/OpenDive](https://github.com/MARYCOMPLEX/OpenDive/tree/a5ab2084ee5e2ef029bcac5bb662a683be9431a6)，仓库 ID 1502867073，核对时 main 为 `a5ab2084ee5e2ef029bcac5bb662a683be9431a6`。上游源代码为 MIT，保留原版权、许可、提交和改动清单；上游许可证不作为第三方运行库再分发授权。

## 1. 复现依据和判断

- 已核对实际安装版本、同构建主程序、原生组件、收发器和部署代理，全部匹配 #528。普通控制已启用、存在活动本地显存直连副会话、无总锁、无任务工作线程、无未决输入标记。主控实际日志为 `sky.peer-stage 24 → sky.header-drive 542`，未出现该次的 `sky.receive-stop`、`sky.command-interrupted`。不是历史的 HTTP 400 或 #526 阶段 13。
- `winui3/skydive-rs/src/main.rs::run` 在数据通道打开后先执行 `wait_created`，成功才回 `R`。`classify` 的 24 同时包含 `error`、`session.error`、任意事件中非 null 的 `error` 字段。`Services/SkydiveLive.cs::RunAsync` 的握手直接读 `E` 时只记录阶段，运行中读泵则还会记 `sky.receive-stop`。现有证据强烈指向会话创建阶段，尚未进入本机常驻发送循环。原始错误原因未保留，不能把某个字段、账号、网络或设备认定为唯一原因；也不能把数据通道建立当成可用。
- 上游 `src/net/signaling.rs:144` 的 `build_bootstrap_payload` 包含 inspect、confirm、drawing、timing、label_text 和定义好的特殊键集合。#528 的 `SkydiveEngine.cs::ExchangeAsync` 将本地执行白名单直接当作协议键表、包含字母数字，且缺少多项能力。上游 `src/net/rtc.rs` 调用桌面版的 `SkydiveRTC.dll`；#528 使用 `webrtc-rs` 生成独立 offer。两者都属于应消除的差异，未证明哪个实际导致本次 24。
- `MainWindow.SkydiveHeader.cs` 仍有 `_driveArmed`、`DriveArm`、`DriveConsent`、`DriveReady()` 和 Flyout 打开时才置位的逻辑。`SkyRunControl` 在开始时固化设备，没有预备语音则连接后禁用麦克风。`DriveTargets` 仅从可见前台应用附加桌面行，不能开箱默认选择活动副会话桌面。普通任务另被要求回报自定义 `menu/camera/done` 画面码，这不是上游协议，也不是本次会话创建失败的原因。

## 2. 技术路线：先把原版链路独立接通，再接宿主

1. 在 `winui3/skydive-rs` 独立目录按上游文件组织移植 `src/net/rtc.rs`、`src/net/signaling.rs` 的请求及解析、`src/core/session.rs` 的会话事件循环、`src/input/protocol.rs` 的聚合和回执，以及 `src/input/executor.rs` 的命令语义。保留可追溯基线和必要的适配补丁，`third_party/opendive/` 与依赖说明随包交付。先做固定夹具的上游/适配器差分测试，不以旧 C# 命令解释器为规范。不要启动上游独立浮窗、Web 面板或第二个账号管理器。
2. 由可信主控定位当前用户已安装的 x64 `OpenAI.Codex` 包的 `app/resources/skydive/SkydiveRTC.dll`。本机已确认有此文件且上游引用的 12 个 PE 导出名全部存在，尚未加载或验证 ABI。主控校验包身份、路径、版本、依赖及完整性；`Yomori.SkydiveNative/sandbox.cpp` 和 Rust 侧在隔离进程内按受信路径加载，禁止从工作目录、用户 PATH 或不受信环境变量加载。先测 AppContainer 下可访问、证书生成、创建与销毁、回调生命周期和作业回收。缺失、导出不符、依赖或沙箱权限失败时原位提示，不自动下载、重打包 DLL、提升权限或偷偷换回旧 RTC。CI 使用模拟实现验证编译和事件顺序，无真实 DLL 的测试不宣称运行库已接通。
3. 按上游 `offer → exchange_offer → set_answer_sdp → session.created → Live` 顺序。由专用登录主控持有令牌、账号和工作区，使用上游请求结构，不给媒体子进程账户凭据。`Services/SkydiveEngine.cs`、`SkydiveLive.cs` 只承担宿主授权、信令受控发送和 IPC，不再拼另一套能力、改写 SDP、注入六位码提示或强制旧媒体布局。上游的能力与命令处理成套移植，区分协议键名和本地可派发动作，不虚报能力。保留真实客户端身份，不复制账号池、换号、自动重试、代理切换或原始数据记录。
4. 在 Rust 侧按上游区分创建前错误和运行中事件。保留服务 `error.type/code/param` 的白名单分类、首个失败阶段和本地可执行提示，区分请求字段、模型、权限、配额、媒体和未知；没有证据时显示未知，不通过忽略错误伪造成功。错误正文、完整事件、令牌、SDP、地址、任务、音视频、设备 ID 和账号均不写日志。账号/会话不符、服务安全事件、断线立即停传并释放。连接测试和正式运行使用同一运行库、能力与就绪条件；测试不用真实任务或画面。
5. 上游 `src/core/session.rs:577,615,832,852` 作为媒体、steer 和收事件的顺序依据。用户在顶栏点开始后就按所示范围共享副会话画面，明确显示“正在共享”；无文字可启动。初始明确输入按上游 `session.input` 发送，空白用 `[]`；仅草稿/配置模板不应在用户不知情时自动提交。运行时按 `input.text.append` 原格式直接追加，文字不再依赖识别光标、下一帧画面码或是否开麦。保留 10 FPS、H.264 及 inspect/关键帧请求；音频按上游 `audio_ready/audio_v2` 输入 48 kHz 单声道 960 样本，原生端负责选定端点采集。默认静音，连接以后无需重启就能点麦克风；未选可用设备时只提示选设备，不阻断文字。声卡线路输入继续需明确选择；关麦清队列，单次 15 秒、暂停与撤销停采，禁止系统回放或远程重定向。
6. `Services/SkydiveCommands.cs`、`ControlAction.cs`、`BoundControlExecutor.cs` 与 `agent-rs` 只保留映射和本地安全边界，不要求上游模型额外发送 `label + menu/camera/done`，不在普通画面叠加测试码。复用上游按 `command_id` 聚合及 `computer.command.results` 语义，支持 inspect、等待、确认回执和可执行的受限键鼠。上游的原生主桌面采集、直接注入、剪贴板代填及原始日志不可接入。画面来自实际副会话，动作必须经同会话代理，在最新有效帧、原连接与对应范围内校验前台、命中和租约，失焦/敏感目标/未决释放/系统快捷键均阻断。保留每轮动作上限、可靠释放、结果不确定不重放、F8 和专用测试窗原有挑战。没有服务端帧凭证时不得报告“模型已看见”或“效果已验证”。

## 3. 界面与默认目标

- `Views/MainWindow.xaml`、`MainWindow.SkydiveHeader.cs`、`MainWindow.CalendarHeader.cs`：保留顶部悬浮岛。左侧选择器只列出各通道的「整个副会话桌面」和窗口，点选即收起；移除该弹层中的预览、确认、权限说明、任务、设备、开麦准备、结果和启动操作。不从开始、发送、麦克风或失败路径弹出选择器。状态和错误在顶栏或已有非模态状态区显示，设备与偏好归设置页。原有测试窗自检保留在独立入口。
- `MainViewModel.Codex.cs`、`WindowConfig.SurfaceMainChannel`、`WindowGpuCapture.cs`：进入本机 Skydive 时只读选择已连接、可验证、非主控且空闲的本地副会话。优先多画面主通道，否则按配置顺序第一个合格通道；只在线但 Windows 会话断开的代理、其他任务占用、人工相对模式、总锁、身份不清、多屏映射不明不算候选。默认范围为该通道单屏桌面，不依赖手选某个前台应用；将桌面作为独立目标，不再由 `explorer.exe` 或某个偶然可见窗口充当桌面。无候选只在原位提示，不自动重连。
- **开始按钮是本轮唯一授权动作**。顶栏在用户点击前明确可见「通道名 · 整屏」或「通道名 · 指定窗口」及共享/控制含义，窄窗也不隐藏范围；选目标本身不连云端、不采音视频、不执行。点击后固定用户看见的目标快照、账号、范围和连接代次，自动执行预检；若目标变化立即失败并刷新提示，不在点击后暗换其他通道，不从窗口扩大到桌面。整屏只指副会话，不是主控显示器。手动选择优先，正在运行时不自动切换。总锁、撤销、人工接管、F8 与断开继续有效。
- `SkyRunControl` 与 `MainWindow.SkyAgent.cs`：开始后文本框常驻，回车和发送键共用发送入口，IME 选词不误发；可在同一连接交替打字、问问题和点击开关麦克风。保留可见的发出/失败/未确认状态；只显示上游实际有的回复或状态，不把发送回执当成回答。外部 Agent 必须将来源、任务和范围显示在选窗面板之外，由本人点开始确认，不能继承本机整屏权限或开启麦克风。

## 4. 验收与发布范围

- 离线：上游启动 JSON 逐字段对比（空任务、首条文字、键表及扩展）；会话创建前 `error`、普通带错误字段事件、`session.created`、检查通知、连续两句、交替文字和合成音频、命令聚合、正常完成、停止及迟到事件分别回放。增加默认目标排序、无候选、选择后换代、点击后不得换目标、纯选择器、整屏可见和发送不依赖语音的回归。`DiagnosticChecks`、`AgentWindowChecks`、Rust 测试、`verify_tasks_script_settings.py` 和沙箱检查同步更新。
- 在 PR 隔离树实施，保留其他改动。只在 GitHub Actions 编译，更新 `winui3/CHANGELOG.md`、隐私说明和指南，核对运行及包哈希；不合入主线、不正式发布、不自动安装、重连、开麦或控制真实设备。
- **另行授权的验证**：先用本机已安装 RTC 库做无设备加载/创建/销毁；再以专用登录执行一次空任务、无音视频与输入的在线建会，核对服务创建事件和阶段 24 的脱敏分类。该测试可能消耗额度；不重试、不换账号。若失败按实际拒绝继续定位，不称已解决。带真实画面、问题、语音或键鼠的端到端验收须本人在独立无敏感内容副会话中操作或另行明确授权；不能用模拟回环替代。验收重点：从默认整屏点一次开始，无授权弹窗，服务真正就绪，同一会话连续提交两句并可随后开启/关闭语音，停止后零新增输入。
