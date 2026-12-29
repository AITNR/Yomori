# Skydive dev.556 后续：整屏连续操作、后台运行与输入简化

状态：已确认。基线：PR #49 `feat/48-skydive-channel`，`a9f95913281d7e16560fc92b5b808912b4e1e7a7`，已核实与本地隔离树一致。实际构建与验收以对应运行记录为准。

## 1. 范围和目标

按 dev.556 检查清单，处理全部红色项和用户追加项，去重后 26 项：A1–A5（5 项）、B2/B4/B6/B8（4 项）、C1/C2/C5（3 项）、D1–D4（4 项）、F1–F10（10 项）。A6、B1、B3、B5、E2、E3 仅处理会使上述等待、长按或持续送音失效的联动分支。D5、D6 为顶栏文字协议和首发准备，不是开麦检查。F8 编号指网页文字项，不是 F8 急停键。

- 目标体验：在一个明确选择的副会话整屏中，游戏 → 活动网页或弹窗 → 网页操作 → 返回游戏，黑色加载帧照发，前台变化不结束共享，不要求再次开始、重新开麦或重发原指令。共享、正在做的任务和键鼠持有分别管理。模型看真实画面判断效果，Yomori 不做页面内容判断。
- 同时最多一个 Skydive 目标。其他独立通道可以启动、执行、停止及收尾，不打断该目标；反方向也一样。主控切换软件、失焦、最小化或收托盘不是撤权。手选单窗仍只操作该窗，不能因其弹窗就把授权扩大为整屏。
- 本次改动只授权普通本机顶栏，不改变外部委派、MCP、固定探针、普通 RDP 或 F9 路径。保留总锁、本人停止、实际接管、断线释放、同目标互斥和敏感输入保护。不改登录来源、上游服务字段、FreeRDP 锁文件或其他分支。
- 现场依据：06:48:41 代理先记录目标禁用，随后与主控同请求 ID 的帧确认失败，最终 SKY-549；具体窗口与拒绝分支未记录。06:51:56 SKY-543 为原生阶段 8、0x80004005，可能是过暗或像素读取失败。不能把两个故障合并认定为网页本身出错。

下文 `S` = `winui3/src/Yomori.App/Services`，`V` = `winui3/src/Yomori.App/Views`，`A` = `winui3/agent-rs/src`，`R` = `winui3/skydive-rs/src`。

## 2. 画面与整屏切换（A1、A2、A3、A4、A5、B2，关联 A6）

1. `S/WindowGpuCapture.cs::ReadAsync/CheckedImage` 删除本机普通预检的 32×32 亮度否决，仍核尺寸、格式、来源。`winui3/src/Yomori.SkydiveNative/encoder.cpp::encode/verify_visible` 与 `S/SkydiveLive.cs::EncodeTexture` 给普通直播走不按 RGB 拒绝、无需亮度回读的入口。保留 GPU 复制、NV12、硬件 H.264、IDR 和真实设备异常；旧 `sky_encode_v2/v3` 调用方、探针挑战和既有亮度测试按原约定，必要时新增内部导出并同步清单、组件检查和冒烟。`S/SkydiveEncoding.cs` 不把合法黑帧归为错误。黑帧不是无帧，不用替代图。
2. `A/sky_monitor.rs::monitor_frame/confirm_monitor/verify_idle`、`A/sky_frames.rs::read`、`A/shell_surface.rs::Desk::start/confirm/source/idle`：整屏来源按副会话、显示器、GPU、连接和授权固定；前台 HWND、焦点、模式和窗口寿命是当前输入上下文，不再决定整屏画面是否有效。预检、握手、空闲复查、重建、取帧中途和释放后统一处理。普通切窗不再要求预报目标、等待指定应用、两帧一致或 5 秒内完成。无前台、旧窗禁用、A→B→A、窗口刚创建或正在销毁时照发有效画面，临时不可投递就只看；拿到同屏新前台的有效新帧后换新输入代次。不得把不可验证目标当有效落点。
3. `S/WindowGpuCapture.Control.cs::ConfirmAsync/SceneAsync`、`S/FrameReplyValidation.cs`、`S/SkydiveLive.cs` 的握手和 `VideoFrame`、`S/BoundControlExecutor.cs::Sent/DispatchAsync/AwaitDestinationAsync`：删除普通整屏依赖旧前台不变的停会条件及强制预期交接。切换时记录已收到批次上界与时间，作废旧排队动作和旧组后缀，释放旧持有；指针重新取当前模式，等待模型基于新画面发新动作。旧投递已确认的前缀照实回一次，不能因换窗补点或把旧指令投给新窗。不依据进程启动时间猜窗口归属。
4. 迟到、重复或过旧单帧跳过，等下一张，不以 1.5/2 秒的单帧阈值杀会。编码前尽早检查时间戳；若编码后才决定丢帧，下一帧请求 IDR，避免参考帧缺失。丢帧不得推进已发送序号、最新画面、输入屏障或伪造成功。设备移除、原显示源不可核验或真实采集失败另报，不回退主桌面。

## 3. 等待和真实回执（B4、B6、B8）

- `S/BoundControlExecutor.cs::EvidenceAsync/ReleaseAsync/NoFrame`、`S/SkySampleGate.cs`、`S/SkyFramePolicy.cs`：移除操作后 3 秒一刀切失败。原来源和连接仍健康且明确空闲时，进入可取消的等画面状态，不能再被 15 秒无帧、交接 5 秒、滚动超时等相邻路径误杀。视频、收包、撤销、开麦、续期独立运行；只用真实同源且 QPC 晚于投递/释放的合格新帧继续，含有效黑帧。区分无画面、输入已释放和输入状态未知；没有在途动作时不因纯等待制造未决。不得把空闲回包、旧帧或迟到回执冒充成功，既有未决只按产品证据回收。
- `S/SkyCommandGroup.cs::Interrupt`、`S/BoundControlExecutor.cs::DispatchAsync`、`S/SkydiveLive.cs` 命令循环：已确定部分完成、失败行明确未投递时，回成功前缀、interrupted 和 skipped 后缀，只结束该组，不再强设任务 Finish。先释放持有，再等待新帧及模型下一步，不强迫用户重新说话。已确认零投递的普通切窗预检同理。已尝试但结果不明、序号不匹配、释放失败仍停止输入并按原保护处理，不重放。
- `R/opendive/session.rs::live` 和事件循环：`computer.task.incomplete` 不再直接以 56 退出；本机非致命未完成通知经本机管道传给主控，按终态时间和已接收批次划界、清理本轮输入，保留同一 RTC、麦克风、视频并等服务后续或新指令。服务已终止的任务不伪装仍在执行。可确认无操作含义的未知通知忽略或提示，不因新增通知类型默认断会；真实安全事件、关闭、身份不符、不可恢复错误及无法验证的控制消息不当作普通通知。兼容旧有 W/N/Z，不自动重连、重提或补发。

## 4. 后台与独立通道（C1、C2、C5）

- `V/MainWindow.xaml.cs::OnWindowActivated/SyncOcclusionGate/SyncHeaderRunVisibility`、`V/MainWindow.SkydiveHeader.cs::DriveConflict/DriveCurrent/StartDriveAsync`：取消普通本机顶栏失焦撤权。最小化和托盘仅影响本地显示，不停副会话来源。沿用顶栏，`S/TrayIcon.cs` 显示共享及开麦状态、停止入口。共享期间为主控会话临时注册后台 F8 急停，UI 线程统一转原停止逻辑；冲突时明确提示并提供托盘停止，不劫持其他程序按键或安装键盘记录钩子。停止、异常和退出注销。只停止当前 Skydive，不触发其他通道停止。
- 去掉本机顶栏对全局 `VM.IsRunning/CanStop`、其他通道启动中、停止待定和全局按钮显隐的依赖。检查 `MainWindow.CalendarHeader.cs`、`MainWindow.ScriptSettings.cs`、`TasksPage.LegacyRun.cs` 与常规任务入口，两种启动顺序都能用。保留顶栏停止/麦克风入口及其他通道各自的任务操作；不改日历入口。`ViewModels/MainViewModel.Codex.cs::CodexTargetFor`、`S/CodexObservationGuard.cs::Target.Matches/TryObserve/TryControl` 在同一同步边界只允许一个 Skydive，按实际副会话、账户、代理、通道判同目标。批量任务冲突只排除冲突目标，其他通道继续；同一会话的别名不能绕开互斥。不同通道的人工输入、锁、清理和任务事件不得误撤销当前目标。
- C5：`S/WindowGpuCapture.cs::ReferenceExpired/OpenAsync`、顶栏选择及 `A/window_selection.rs::Registry` 不再因手选后经过 27 秒或代理列表 30 秒就要求重选。手选时仅保留该选择的寿命凭据，不采集、不开网、不输入；开始前由原连接代理验证同一 HWND 寿命、进程启动、账户及窗口身份，换发短期引用。释放选择时清理，原窗口已销毁、复用或连接变更则不替换。外部票据保持不变。

## 5. 麦克风（D1、D2、D3、D4）

- `S/SkydiveVoice.cs::SkyRunControl/SkyVoiceGate`、`S/SkydiveMicrophone.cs::RunAsync`、`S/SkydiveLive.cs::SendAudio/Authorized` 和 `R/voice.rs::VoicePackets::packet`、`R/opendive/session.rs`：本人点击后按已选设备与真实音频通路就绪开始采发，取消 2.4 秒、两张帧、350 ms 断帧停音、6 包和音量阈值对本机授权的限制。语音可用性不再依赖视频刷新、文字提交或任务完成；无可用画面时可以说话，仍等有效画面才投递。取消纯语音下一轮依赖 `NonSilentAudioSent`，用本次明确开麦代次、真实新音频传输与服务命令时序隔离旧任务，不让旧 ACK 唤起新一轮。
- 移除本机 4 包、150/200 ms 固定年龄和单包 1 秒 ACK 迟到即关麦的策略，实时采发与回执异步关联，按代次及递增序号处理迟到回执。用有界实时缓冲和背压处理真实拥塞，不无限堆积、不回放旧音频。录音权限、默认静音、本人显式开关、设备选择、硬件格式、代次隔离和关麦即时停止不变。本人已开麦时失焦仍在采发，需在界面及隐私说明明确告知；关麦不取消已接受任务，F8 停全部本轮操作。暂停、撤权、断线、设备丢失不偷偷重开或切设备。

## 6. 键鼠、网页、游戏与桌面（F1–F10）

- 共同入口：`winui3/shared/input_commands.rs::parse/normalize`、`R/opendive/session.rs::Stream::ingest`、`S/SkyCommandGroup.cs::Actions`、`S/ControlAction.cs::SkyPointer.ForInput`、`S/UnifiedInputSession.cs`、`A/session.rs` 与 `A/automation.rs::open_automation/prepare_automation/plan/Job::run`。为本机已授权 owner 协商新版能力，代理以一次有效来源验证，不接受外部调用自行标记；旧代理提示升级，外部及普通 MCP 的 `direct()` 合约不变。不要只删除主控判断而遗留解析器、代理或反向回执的旧限制。
- F1、F2：`A/shell_surface.rs::Surface::open/Scene/Gesture`、`window_selection.rs`、`window_activation.rs`、`sky_scope.rs`。取消普通应用一律禁止 owner、对话框和菜单类名的做法；按当前输入桌面、进程寿命、窗口归属链及真实焦点解析普通弹窗、浏览器子进程和菜单。不得只按同 PID 判定。失焦、禁用或窗口移动时重新解析当前接收者，不向不可见旧窗投递。系统授权、登录、密码窗口继续排除。
- F3、F4：以实时屏幕落点和实际接收窗口为准，允许普通标题栏、边框、跨窗点击、修饰键、正常多击、拖动与滚动；去掉整屏双击、仅左键、500 ms、四角/中心遮挡、2880 和 2–12 路径点等任意上限。保留坐标转换、实际命中和必要的拖动捕获归属，不按最近控件吸附。长路径可取消、分段执行且只结算原 ID 一次。
- F5、F6：`S/InputModeResolver.cs` 和 `A/sky_scope.rs::classify/check_mode` 不再把连续两帧、中心 ±4 像素、裁剪/捕获组合当硬门槛。按指令语义、当前光标状态和用户策略选择绝对或相对投递；不把含义不明的绝对点猜成转角。取消每轴 ±240、固定 24/10 ms 和持鼠标键拒绝相对移动，保留灵敏度与反转；用有限数值、安全转换、可取消分段实现完整增量，不丢余量、不重复放大。
- F7、F8：`A/automation.rs::names/click_modifiers`、`window_diagnostics.rs::edit_target/supervised_keyboard_focus`、`window_input.rs`。用正常可映射的键盘输入代替游戏键和组合白名单，支持独立修饰键、长按、符号及应用快捷键。主控急停与模型发给副会话的游戏键分流。取消文字仅 Edit/RichEdit、单行 2000 的产品门槛，支持浏览器、WebView、可验证的自绘编辑区和 Unicode、多行文本；用实际焦点与只读可访问性信息排除密码/受保护输入，直接投递，不读写剪贴板、不将正文解释为命令。不以回执声称页面实际接收，无法核实的敏感目标只拒当前动作。
- F9：`A/shell_metadata.rs::destination`、`shell_surface.rs::nav_action` 不以四种搜索词、固定应用名单、桌面特定快捷方式或单一 UIA 类名限制普通导航。保留真实画面与真实键鼠，不新增运行命令、提权或替用户确认敏感对话框的通路。
- F10：拆开动作时长、持续持有与失联保护。去掉本机同时持有 8 项、连续 6 秒、单批 15/16 秒造成的使用上限；长动作在原 owner 下按可中断片段续行，协调 `watch_automation`、`pulse_automation`、主控等待和回执顺序，不能让旧批次 20 秒调用超时变相截断。无重复 down、保持原命令 ID 及结果次序。停止、撤权、目标切换、任务结束和真实失联仍须反序释放；心跳不能替代真实执行进度或替失联主控续期。

## 7. 验证、交付和验收

1. 先在同包或独立非编译回放核对黑帧/迟帧、前台变更、部分回执和语音时间线。实现前后分别核对实际路径及差异。新增 `DiagnosticChecks`、`AgentWindowChecks`、`RunnerMemoryChecks`、Rust 代理及媒体测试，核对 `winui3/tools/ci_agent.ps1` 实际筛选；补 `skydive_encoder_smoke.py` 和 `skydive_sandbox_smoke.py`。本机只做无需编译的检查，所有编译与编译型测试只走 GitHub Actions。
2. 正例：黑屏启动、亮→黑→亮、有帧与无帧分开；点击前后及 ACK 前后切窗、普通弹窗、游戏→网页→游戏、A→B→A、加载超过 3/5/15 秒、迟帧后恢复；部分成功不重放，非致命 incomplete 后同连接继续；失焦、最小化、托盘和急停；两种先后顺序并行其他通道；过期列表仍是同一窗口。麦克风真人短句/小声、加载中说话、延迟 ACK、手动静音、任务结束后继续。键鼠覆盖大幅、斜向、持键/持鼠标转向、长按超过 6 秒和长动作超过 20 秒、滚动拖动、网页非敏感输入及常规搜索。
3. 负例：同目标别名抢占、第二个 Skydive、总锁、人工接管、窗口复用、换会话、不可验证落点、密码/UAC、断线、回执不明、停止与未决恢复。确认无多发、跨通道误操作、持有遗留或跨代音频，外部不扩权。日志只保留分类和计数，不写正文、具体按键、账号、音视频或凭据。真实设备与模型效果和模拟结果分别报告，不复用已消费测试锁。
4. 确认后仅在隔离树实施、复制本计划并同步 `winui3/CHANGELOG.md`、隐私说明、协议及验收文档。按明确文件范围集中提交，快进推送 PR #49，核对远端 SHA、Actions 运行及必要作业和实际用例。下载该运行 `app-package`，核对安装 EXE、绿色包、代理及媒体组件大小/版本/SHA-256，交付测试安装器和复测步骤。不开新 PR、不合并 main、不正式发布、不自行覆盖安装。若需用户现场的真实活动网页或语音，明确列为待复测，不用合成回放代替。
