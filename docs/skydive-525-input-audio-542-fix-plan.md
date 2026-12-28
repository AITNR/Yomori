# Skydive · dev.525 录音设备、文字启动与 SKY-542 修复计划

状态：已确认修复与一次空任务握手；真实开麦、共享画面和控制仍需另行授权。目标为 PR #49 的 `feat/48-skydive-channel`，以 `1ada53fbaec2962e47fd1e8e55ec3a9eb22b49e8` 为核查基线，保留该提交的人工画面解锁修复。对应 Actions #525（52067616190），测试合并 `78453aa675282ba3bbaf845e0da974d2f0995dab`。仅修复此次反馈，不改模型、登录、代理、控制权限、动作预算、帧率或共享 FreeRDP 运行库。

## 现场证据与结论边界

- 安装版主控和安装目录中的收发器、原生组件绑定一致，部署代理与安装包中的代理一致。`sd-fast / low`；运行中语音偏好已打开，未保存设备。未决输入保护标记不存在。
- Windows 控制台、媒体和通讯三种默认录音端点都为 USB 声卡线路输入，类型是 LineLevel。仅调用已安装 `sky_microphones` 枚举，实际只返回 一个虚拟麦克风，且不是通讯默认。`microphone.cpp::microphone` 仅接受 Microphone / Headset，枚举与启动采集均过滤了声卡线路输入。未采音。
- `MainWindow.SkydiveHeader.cs::PrepareDriveDeviceAsync` 在语音偏好打开时也会挑选设备，找不到通讯默认时可选唯一剩余项。`HeaderDriveActionAsync` 把其 ID 传给 `SkyRunControl`，`SkydiveLive.RunAsync` 以 `VoiceAllowed` 决定协商方向。因此只输入文字也可能申请发送音频轨道，不等于已经开麦。不能据此断言已发生声音上传。
- 设置页：`sky.transport-pipe` HRESULT `0x80070026`，随后 `codex.settings-operation 542`。`SettingsPage.Skydive.cs` 的测试传入 `drive=null`，本来就不使用语音或视频帧。EOF 只说明读端未拿到完整回包，不能区分子进程退出、会话描述应用失败、数据通道未打开或超时。两种本地 offer 的无设备沙箱自检均通过，尚未重放真实信令。
- 悬浮岛两次启动：均为 `sky.signal-validation 4` → `sky.header-drive 542`。`SkydiveEngine.cs::SkydiveBackend.ExchangeAsync` 收到服务应答后在 `ValidMedia(answer:true)` 拒绝，尚未应用应答或发送首帧、键鼠；任务文字可能已随信令提交。现有第 4 阶段覆盖媒体区段、端口、方向、编码、来源及数据通道，并非某一具体字段的证据。不得归咎于账户、麦克风或权限，也不能假定与设置页同因。

## 方案和接入点

1. **录音设备选择。** 在 `winui3/src/Yomori.SkydiveNative/microphone.cpp` 将端点资格与类型分类封装成枚举、采集共用的检查。保留活动、`eCapture`、精确 ID 和采集前复查；增加明确标识的 LineLevel 录音输入，限本机用户看见并主动选择，注明可能包含声卡混音。保留普通麦克风/耳麦。不按品牌硬编码，不将扬声器、系统回放、立体声混音、未知类型或 RDP 重定向当麦克风。禁止 `LOOPBACK`；不为找不到的默认设备自动改选唯一虚拟麦克风。识别系统默认和通讯默认，分开标注；原 ID 不可用时明确要求重选。更新 `Services/SkydiveMicrophone.cs` 原生枚举契约、`Views/SettingsPage.Skydive.cs`、`SettingsPage.SkydiveSession.cs` 与 `SettingsPage.xaml` 的列表、刷新、保存失败回滚和设备拔插提示。列表操作绝不开始录音。
2. **纯文字和语音分开。** 在 `Views/MainWindow.SkydiveHeader.cs` 与 `MainWindow.xaml` 区分已保存偏好、本次允许语音、本次点亮开麦。普通文字默认走原 inactive Opus 占位，不因保存过设备或打开偏好自动升级。需要在本轮运行中开麦的用户可在预览中显式准备语音，或开始前点击麦克风。状态变化须重新确认，显示本轮设备/声音权限。`Services/SkydiveVoice.cs`、`SkydiveLive.cs` 只接收本轮不可变授权。未授权或设备异常不影响纯文字；明确请求语音但设备不可用时提示重选或手动改纯文字，不偷换设备、不自动重发任务。已授权时仍为首帧后点击式采集、15 秒上限、暂停停采与恢复静音。外部 Agent 和连接测试禁用语音。
3. **分开定位和修复应答被拒及管道提前结束。** `Services/SkydiveEngine.cs::ValidMedia/ExchangeAsync` 保留严格校验，同时输出固定数字原因，区分本轮模式、音频与视频方向、端口、编解码器和载荷、来源、区段结构、数据通道。`winui3/skydive-rs/src/main.rs::audio_direction/run/forward` 与 C# 两端统一判定；只按已验证的等价应答兼容，不擅自改写 SDP 或放行未授权的收发。保留真实数据通道打开、模型与工作区复查要求。若真实应答仅拒绝语音，允许用户明确改选文字重新发起，不在后台重试。
4. **收发器错误传递。** `SkydiveLive.RunAsync` 按启动、生成 offer、信令、读取/应用 answer、等待数据通道、首帧、运行中分段。Rust 对已知失败以有界固定码回传，无法发包时由主控区分 EOF、进程退出、超时、取消和作业清理；对齐各级超时，保留最初的失败原因，取消不误报协议错误。设置页和悬浮岛分别给出阶段和可执行提示。日志不记录设备 ID、任务、音频、画面、账号、令牌、SDP、网络地址、原始服务事件或异常正文。

## 验证及交付

- 本地只做源码差异、XAML/XML、非编译脚本和已核验产物的无设备回放。所有编译及需编译的测试仅在 GitHub Actions。`DiagnosticChecks/SkydiveChecks.cs`、`RunnerMemoryChecks/SkydiveConfigChecks.cs`、Rust 单测与 `skydive_sandbox_smoke.py` 补齐新旧设备、默认缺失/重插、纯文字不带发送音轨、语音授权、合法/异常应答、提前退出、超时、取消、未知回包和不重试。对照同一组脱敏合成媒体样本，防止 C# 接受而 Rust 拒绝。保留语音回环、MCP、控制租约及日历回归。
- 确认后在最新 PR 隔离树实施，同步 `winui3/CHANGELOG.md`、隐私说明和操作指南。只推送 #49，核对运行、合并 SHA、同构建产物和哈希；不合并主线、不正式发布、不自动安装或重连。
- 本机验收：新包只读枚举能列出原先缺失的 USB 声卡，并正确标出其默认身份；未指定设备不自动改选虚拟麦克风。纯文字启动无需录音端点。**另获授权后**，用专用登录做一次无任务、无音视频、无输入的在线握手（可能消耗额度），仅观察固定分类，成功以数据通道打开、复核账号与完成清理为准。若仍失败，按实际阶段继续修正，不能把新增诊断当成在线修复成功。
- 真实文字任务须本人预览并授权无敏感内容的副会话窗口；实际开麦、上传声音和键鼠验收另行授权。测试“只输入文字”与“语音就绪但未开麦”分别核对首帧、收发状态和输入回执。未实测项目单列，不以沙箱 offer 代替真实握手。
