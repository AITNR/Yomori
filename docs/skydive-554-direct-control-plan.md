# Skydive dev.554：让模型判断操作效果，Yomori 负责定向投递

状态：已确认，普通入口待真机验收。基线：PR #49 `feat/48-skydive-channel`，`f9abe4db864c7790c9acf466105f0cdb052c6c9f`。本方案取代 #551 游戏移植计划中把画面测量作为产品执行条件的部分。只在 PR 隔离工作树实施，不合并、不正式发布，不改设备设置。

## 1. 现状与取舍

现有链路（下述路径相对 `winui3/`）：

1. `src/Yomori.App/Views/MainWindow.SkydiveHeader.cs::StartDriveAsync` 选择目标、授权、登录检查；`Services/CodexSessionCoordinator.cs::PreviewAsync/DriveAsync` 绑定副会话与窗口、独占本轮输入。
2. `WindowGpuCapture.ReadVideoAsync/ConfirmAsync` 从代理取同一目标的显存帧和光标模式；`SkydiveLive.VideoFrame` 调原生 `sky_encode_v3` 编码。`skydive-rs/src/opendive/session.rs` 使用官方 RTC 持续送视频，接收文字追加或显式开麦的音频。不是把文字交给本地脚本解析。
3. Skydive 根据视频和指令产生 `computer.commands`。Rust `Stream::ingest` 重组，`shared/input_commands.rs` 归一化，经本机 D 消息到 `SkydiveCommands.ReadGroup`、`SkyCommandGroup.Actions`。`BoundControlExecutor.DispatchAsync` 目前还要求单项、整数标志、纯水平、操作前背景稳定；`UnifiedInputSession.ExecuteAsync` 将 `input_batch_v1` 交给通道代理。不是产品自己调用公开 MCP，也不是云端直接访问桌面。
4. `agent-rs/src/automation.rs::prepare_automation/plan/Job::run/apply` 在目标会话执行键鼠、报告已执行前缀和持有状态。主控 `EvidenceAsync` 等同源后续帧；当前版本还用 `CameraProof` 或旧 `CameraFeedback.Consistent` 判断转向，才回 K，媒体进程发送 `computer.command.results`。相对模式菜单切换、动态背景或转动过小都可能被误判。

现场 `111` 能定位到基线不是 `Still`（包括无法判断），不是模型没有给出动作；`102` 为移动格式拒绝，不能从旧日志还原具体轴；`105` 是模式不符，整屏 `screen_point` 要求绝对模式是其中一条可复现路径；`403` 是拖拽类策略拒绝，不是 HTTP 403。运行期 `542` 和建会前采集源 `548` 是不同阶段，不能承诺本次删除后消失。

唯一参考 `MARYCOMPLEX/OpenDive@ce92d3455ad58a07003ce7226f57e3b81c0dd61d` 的 `src/input/protocol.rs::resolve_coord_scaled` 与 `src/input/executor.rs::checked_xy/target_pin` 区分画面坐标和物理增量，也保留目标校验、中断和接管。游戏锁光标下的原始相对移动是 Yomori 的适配，不把上游普通相对坐标一律视为视角命令。

## 2. 直接删除，不保留隐藏开关

- 删除 `Services/SkyCamera.cs` 的背景相关性、静止门槛、方向投票、基线和多帧证明，删除 `ControlAction.cs` 的旧 16×16 方向判断，保留 `SkyPointer`。只保留简短的坐标转换和现有灵敏度运算，放回输入执行侧。删除 `BoundControlExecutor` 的 `_checkingCamera`、相机样本/序号、`VerifyCameraAsync`、`_publishedLuma`、方向超时及拒绝分支；不再要求画面静止、像素变化、两帧同向或幅度达标。
- 删除 `WindowGpuCapture.Control.cs` 专为镜头采样添加的 `RelativeBracketed` 和 550ms 前后时钟；删除 `SkydiveLive.cs` 的窄条读取、传递、方向不明停会分支，`SkyCommandGroup` 的 `CameraUnverified` 和专用 `Single`。`CodexSessionCoordinator` 不再按“单窗口才能做镜头测量”传参。停止生成 `sky.camera-proof`、`sky.camera-timeout` 等失去意义的事件；既有错误编号不重排。
- 删除 `src/Yomori.SkydiveNative/encoder.cpp` 的 `sky_camera_rows_v1`、`cameraStamp`、额外 staging 纹理、16 条扫描线和 CPU 读回。保留 `sky_encode_v3` ABI、编码器原有黑帧/设备检查；256 字节缓冲只在编码路径复用，不再逐帧复制到执行器。普通视频仍走 GPU H.264，不新增截图、录制或其他采集。
- 删除 Rust `Stream::ingest` 到 C# `Ready.IntegerPan` 的私有 `integer_pan` 二次资格标志和专用测试。对模型明确的相对数值只解析一次，不用额外标志判定；不得让取整把超范围值变成有效动作。移除仅水平、必须独占原始消息、禁止与合法持键并存等游戏专用限制。不取消原本对鼠标拖拽、敏感窗口和持键释放的保护。

## 3. 替换为最短必要路径

**模型动作 → 按当前目标和输入模式转换 → 原代理执行一次 → 回报实际结果；模型看后续视频决定下一步。** 不增加新工具、新服务字段、自动补发或另一个本地识别器。

- 本机顶栏本人授权的单窗口与整屏前台应用统一适配。仅对当前稳定相对模式、可输入的同一应用绑定，且 `move` 的所有已给轴都是明确的 `{relative:数值}` 时，将 x/y 当物理增量映射为 `move_relative`；缺一轴补 0，支持左右、上下和斜向。原始 `move_relative` 不重复转换。沿用横纵灵敏度、反转和每轴 ±240 约束，不乘画面缩放，不擅自放大。相对值在专用媒体归一化边界保留有限原值到模式确定后再校验范围与取整；普通指针仍按原约定归一化，普通 MCP 共享解析不改。取整为零不制造位移。
- `SkyCommandGroup.Actions` 与 `DispatchAsync` 保持原顺序和 ID，按需在相对移动前后分段，不因同组有其他动作整组拒绝，不跨越先前失败或授权变化继续执行。每条只计一次；允许已授权且仍有效的键盘持有，不把鼠标按住/拖拽变为转视角。明确绝对坐标、混合轴和拖拽不能猜成原始转向；菜单光标模式、点击、键盘和文字走原有执行器。无证据时不擅自选另一种输入重试。
- 整屏只有 `DesktopControl` 且明确 `Shell == false`、有效应用绑定时，才在进入代理 `screen_point` 绝对坐标分支前完成上述转换。外壳、仅观察、切换中、未知模式不转换。复用 `automation.rs` 已有 `move_relative`、目标复核及分段执行，不改 FreeRDP、外部 Agent、普通 MCP、探针和其他通道的权限。外部调用不继承新映射。
- 删除所有仅为证明效果而等待的逻辑。保留代理回执、输入释放、常驻同源新帧 `QPC > floor` 的现有证据规则；只证明画面恢复更新，不看画面内容，也不增加第二套等待。保持原有跨消息持键和最终释放规则。完整或可信部分结果只回一次 K；确定未执行明确拒绝，结果不明停止、不补发，未决保护仍由产品恢复。文字及语音走同一动作执行器，正常一轮结束和关麦都不主动断开共享。

## 4. 不删除的职责与独立故障

- 目标账户、前台窗口和授权代次、用户停止/F8、失焦与人工接管、通道总锁、密码/UAC、服务安全停止、断线释放、去重及时限仍由本机负责。模型无法仅根据视频可靠判断输入是否投到了另一会话。模式识别只决定输入语义，不用游戏背景判断是否准许操作。
- `SKY-542` 对应本次服务运行中未分类错误，继续如实上报，不吞错误。`SKY-548` 涉及窗口引用/画面源打开，另行核实，不删除引用寿命、不自动改选窗口。此次不改登录、连接、语音权限或安装器。

## 5. 验证及验收

1. 先离线用固定样本覆盖：相对单轴、双轴、缺轴、小数、负值、上限与超限、零、混合轴、锁鼠标和菜单切换、同组多动作、持键后移动和释放、重复 ID、部分失败与撤销。对照单窗口与有效整屏应用，保证相同相对指令均只执行一次。静止、背景动画和纹理稀少不再影响准入或回执。
2. 更新 `tests/DiagnosticChecks/{DiagnosticChecks.csproj,SkydiveChecks.cs}`、`tests/skydive_encoder_smoke.py`、`skydive-rs/src/opendive/session.rs` 相关回归；移除已删模块和导出依赖，保留编码及安全反例。搜索运行路径确认无方向投票、相机读回、额外证明超时、`integer_pan` 及相机独占条件残留。更新 `CHANGELOG.md`，检查差异、语法、工程引用及打包，所有编译仅用 GitHub Actions，核对真实 SHA 和用例执行。
3. 在已授权目标实测普通顶栏：自然语言轻转、动态背景继续纠正、整屏前台应用与单窗各测、菜单普通光标、切换目标/急停与断线。以“服务返回的原动作、代理投递和释放、一次回执、后续视频、本人看到的实际效果”分开验收。禁止用硬编码动作代替模型，不能以画面变化推定用户任务完成。实机操作按当次授权执行。
