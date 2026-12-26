# #48 / #49 · 按 MARYCOMPLEX/OpenDive 校正 Skydive 接入和界面

状态：已确认，按用户最新要求移除旧实现。基线为 PR #49 `9b5ac64`，已安装 `dev.508`（测试合并 `3c248ea`）。不自动修改账户、授权或安装版。

## 纠正参考项目

用户指定的唯一参考为 [MARYCOMPLEX/OpenDive](https://github.com/MARYCOMPLEX/OpenDive/tree/a5ab2084ee5e2ef029bcac5bb662a683be9431a6)（GitHub ID 1502867073，MIT，Copyright (c) 2026 MARYCOMPLEX）。此前参考的同名仓库 ID 1499141434，是另一个项目。旧计划关于“OpenDive 只需要 Codex 图文回合”的结论不适用于本项目。以下引用均固定在上述提交。只参考协议与交互；如后续移植源码需保留 MIT 原文、版权、提交和修改说明，不据此推定其他 DLL 具有同一许可。

- `src/core/session.rs:64,273,304,385`、`src/net/signaling.rs:144,196`：以 `sd-fast`、`low` 为默认参数，生成 WebRTC offer 后使用带身份的固定 `/realtime/sd` 请求。初始文字在 `session.input`，后续 `input.text.append` 见 `session.rs:837`。遍历该提交 `src/` 未发现 `tbo/primary`、`model/list` 或 `thread/start` 前置要求。默认参数不证明服务授权或兼容性。
- `src/net/rtc.rs:224,253,357` 使用 `SkydiveRTC.dll`。`src/core/session.rs:860`、`src/input/protocol.rs:68,165` 和 `src/input/executor.rs:96` 分别负责命令接收、聚合与回执、实际执行。不能直接照搬本地桌面采集或系统输入到 Yomori 多会话环境。
- `dev.508` 的 `MainWindow.SkydiveHeader.cs:266,269,292` 筛选配套测试窗并调用 `CodexSessionCoordinator.DriveAsync`，后者在 `:218` 创建 `CodexChannelSession`。原生 `SkydiveEngine.cs:141,301` 在信令前强制要求发现结果；历史 `SKY-533 / 05 / 640` 来自此处，不是实时服务对 offer 的拒绝。原生 `winui3/skydive-rs/src/main.rs:110` 收到 ready 即交还，`SkydiveLive.cs:137` 随后退出，未执行输入。解除通道输入锁不会改变这两条路径。

## 实施顺序

1. **先单独验证原生信令。** 在 `Services/SkydiveEngine.cs` 分开历史目录诊断与实时连接。沿用 `SkydiveBackend.OpenAsync` 专用登录、工作区和有效期校验，固定 HTTPS 目标，不代理代发、不自动换号、不伪装官方客户端。按所选模式和明确授权生成一次视频与数据通道 offer，不先依赖目录中出现 URL；服务明确拒绝即停止，不重试或降级。`ExchangeAsync` 校验响应中的会话身份、类型、SDP、通道和模型一致性。仅声明已实现能力。先用模拟服务验证请求和失败分类；再经用户确认做不传图、不发指令、不接麦克风的握手测试，成功即释放。若现有收发器不能兼容，不下载、复制或替换外部 DLL，报告具体不兼容点。仅握手不算控制成功。
2. **设置与悬浮岛分工。** `Models/SkydiveConfig.cs` 和 `Views/SettingsPage.Skydive*.cs`、`SettingsPage.xaml` 集中管理登录、Skydive 模型、推理强度、文字任务和窗口偏好。保留用户显式选择，删除旧图文控制与目录流程；仅保留旧偏好以兼容已有配置，不将它们当作实时模型或授权。`MainWindow.xaml`、`MainWindow.SkydiveHeader.cs` 只保留选窗和启动，运行时启动原位变成停止；目标核对和当轮授权属于启动前确认，不保存在配置。把窗口按通道分组平铺，避免嵌套下拉收起整块面板。选窗不依赖云端模型目录，不上传图片。无连接、输入锁、无配套窗口、窗口不支持分别解释，不能静默空白。无任务时引导到设置，不能误启动日历。切换模式或目标立即撤销旧许可。
3. **接通原生动作闭环。** `CodexSessionCoordinator.cs` 按明确的入口路由，`SkydiveLive.cs` 和 `winui3/skydive-rs/src/main.rs` 使用现有受限进程与指定窗口 GPU 帧。初始文字只发送一次；不重复追加。先验证首帧和数据通道，再按会话、批次与命令 ID 聚合 begin/delta/ready/cancelled，严格限长、去重和串行。只有 ready、目标仍相同、命令引用的画面可核实且仍新鲜时，才能交给主控 `FreeRdpChannelInput`。没有视频帧与指令的可信关联时必须停止，不靠时间猜测。第一阶段仅同构建随机测试窗的右方向键、中央单击、下滚一格。用 `SkyTestRun`、`SkyReceipt` 核对实际窗口事件、按住归零、绘制和新帧后才报告 `computer.command.results`；入队不算成功。停止、切窗、断线、失焦、人工接管、授权或账号变化时禁止后续提交及上传，未决不重放。保持 90 秒、最多 5 步上限。普通游戏和外部运行库变更不在本轮范围。

## 验证和验收

- 使用 `DiagnosticChecks/SkydiveChecks.cs`、`SkyTestChecks.cs`、Rust 离线回环、`verify_tasks_script_settings.py` 与 `RunnerMemoryChecks/SkydiveConfigChecks.cs` 验证无需旧目录、拒绝不降级、无音轨、初始文字不重复、命令取消/重放/过期、错误回执、设置迁移、日历互斥及空列表提示。编译与需编译的测试仅使用 GitHub Actions。更新测试版日志，交付限 #49。
- 真机分层记录：选择窗口后面板状态、信令应答、RTC 就绪、首帧、模型命令、窗口事件、回执和后续新图。仅记录阶段、计数和错误码，不记录凭据、账号、任务、原图、SDP 或回包正文。隔离副会话中使用同次构建 `WindowInputProbe.exe --drive`，先单步再重开验证五步九事件，100%/150% DPI、主动停止与失焦另验。不得以模型列表、离线回放或固定自检代替真机通过。沿用[测试窗验收边界](../winui3/tests/WindowInputProbe/Skydive.md)。
