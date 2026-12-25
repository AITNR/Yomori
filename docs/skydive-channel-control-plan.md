# #48 · 单通道视觉控制：ChatGPT 登录、Codex 看图、FreeRDP 操作

关联 [Issue #48](https://github.com/AITNR/Yomori/issues/48) 和 [PR #49](https://github.com/AITNR/Yomori/pull/49)。本次接入基线 `feat/48-skydive-channel@fefc40c`。用户已选择方案 1，以下新增方案取代“让外部客户端操作弹窗”作为开发主线。原第 1–5 节保留作对照测试及安全验收要求。旧版验证模式与 Codex 模式互斥，旧环境变量不授权上传任何画面。

## 方案 1：以 OpenDive 的 Codex 路径为参考

用户在多画面中选中本机 `direct_gpu` 通道及该通道内的具体游戏窗口，查看待共享区域，输入自然语言任务，例如“打开菜单，滚动到项目 08，选中后返回”。明确同意将任务和该窗口画面发给所登录的 ChatGPT 账户使用的模型后开始。无需启动 Skydive 客户端、安装 OpenDive、填写 API Key 或开放本机 MCP。这个功能是 **Codex 视觉控制**，不是调用官方 Skydive 客户端。第一版不做语音、Realtime、全桌面控制或无人值守。

### 对照依据和已经验证的范围

- 参考 [OpenDive `app/codex.js`，固定提交 085b5f2](https://github.com/elreco/opendive/blob/085b5f22dc96d67f51d094c4ba2211859b2b8ef4/app/codex.js)：`Server` 启动本地服务并读账户，`Subscription.start` 选视觉模型、创建带工具的线程，`startTurn` 提供图文，`receive` 处理工具请求和下一帧，`interrupt` 使旧请求失效。只借鉴协议与交互，不搬用桌面驱动、全局键鼠或整屏采集。
- 参照 [Codex App Server 协议](https://developers.openai.com/codex/app-server/)。在本机 `codex-cli 0.173.0`、独立空白 `CODEX_HOME` 下生成稳定和实验 JSON Schema；`thread/start.dynamicTools`、`environments` 只见于实验定义。`initialize`、`initialized`、`account/read` 和带空操作工具的 `thread/start` 已离线走通，返回临时只读线程。尚未登录、上传图片、产生推理或执行工具；线程创建成功不等于模型支持工具或环境完全隔离。
- PR 的 GitHub Actions 使用锁定共享桥接 `0.1.0-rc.2`。实际可用的是 `ycn_rdp_send_mouse/key` 入队接口，不假定已具备仓库内实验发送回执、撤队和顺序保护。不能用代理输入、系统注入或更换未验证 DLL 绕过限制。

### 一、控制入口和登录

1. `winui3/src/Yomori.App/Views/RdpSurfaceCell.xaml(.cs)` 参照 `PopOutRequested` 添加「Codex 操作」入口，在 `RdpMultiViewPage.xaml.cs` 按事件携带的通道 ID 打开面板。显示目标通道、窗口预览、登录状态、模型、任务、当前动作与「立即停止」。不把主画面索引当通道，不要求画面弹出。首版仅允许一条 AI 会话，不阻塞其他通道的正常任务。
2. `Services/CodexAppServerClient.cs`（新增）：解析独立 `codex.exe` 或 npm 安装的 `node.exe` + `@openai/codex/bin/codex.js`，使用绝对路径、`ArgumentList` 和匿名管道，禁止 shell 拼接。按需启动 `codex app-server --listen stdio://`（本机 0.173.0 也支持 OpenDive 使用的 `--stdio`）；独立空工作目录和专用持久 `CODEX_HOME`，不继承主控工作区、第三方模型和 API Key 配置，不复制或读取其他工具的凭据。使用官方提供方，禁用 shell、搜索、应用、插件及外部 MCP。启动时验证能力，不满足时明确拒绝，不自动安装或降级。
3. UTF-8 JSONL 单读循环、串行写入、按请求 ID 关联响应；限制长度、早到事件缓冲和等待时间。`initialize` 声明 `experimentalApi`，再发 `initialized`。`account/read` 只接受 `chatgpt`；未登录由用户点击按钮触发 `account/login/start`，仅在系统浏览器打开经校验的官方 HTTPS 登录地址；完成通知须匹配本次登录 ID 并重读账户。取消登录、失效、额度不足均停止，不切换提供方。凭据由 Codex 管理，不把授权 URL、令牌、图片、指令、模型原文写入日志。注销仅针对专用账户上下文。
4. `model/list` 分页筛选 `inputModalities` 含 `image` 的可用模型；无可用模型展示原因。每次授权新建 `thread/start`，使用 `ephemeral:true`、`sandbox:"read-only"`、`approvalPolicy:"never"`、`environments:[]` 及最小 `dynamicTools`，禁止在 `turn/start` 覆盖环境。函数工具显式传入 `type:"function"`、`name`、`description`、`inputSchema`。只读沙箱不等于无读取权，拒绝未知 RPC 也无法拦截服务端内置工具。发送任务或图片前必须验证实际工具范围；无法排除非授权工具时仅显示本地预览，不启动推理。不要把用户的通用 Codex 配置或本机 MCP 连接带入线程。

### 二、显存直连取帧和坐标

1. `MainViewModel.GetSurfaceClient`、`InputProbeTarget`、`AgentSessionServer.CurrentGeneration/CurrentWindowsSession/CaptureEpoch` 共同建立不可变目标。要求本机副会话、已连接的同一 `RdpEmbeddedClient` 和原生 `Session`、在线代理、目标账户与 Windows 会话一致，禁止指向主控会话。用户在副会话可见窗口中明确选择，绑定窗口引用、进程实例和窗口标识；同名多窗不得默认取第一个。
2. 从 `Services/YomoriMcpServer.Frames.cs` 的 `ProbeFrameAsync`、`OpenFrameAsync`、`CaptureSourceAsync`、`ReadFrameAsync` 抽出内部窗口采集服务，显式传入本次授权的取消令牌、固定目标并共用 `_frameLimit` 的资源限额，解除对 `_listenerCts` 的依赖。经代理 `windows_list` 明确选窗，调用 `window_gpu_v2.rs` 的 `gpu_v2_info`（`observe`）与 `gpu_v2_png`，沿用 `FrameReplyValidation`、`DirectFrameSlot.Deliver`，严格验证绑定、帧序号、时效、尺寸和适配器。不能走 `ScreenshotAsync` 的回退分支，也不读取主桌面或整张副会话桌面。MCP 未开启仍能单独运行；不启动 HTTP 监听。
3. 本地显示继续 `DirectGpuBridge` 共享显存直呈。模型只在首轮、动作后和显式观察时获取最新窗口图，等比缩至最长边不超过 1280 像素，PNG 内存编码为 data URL，最多一个在途帧。`DirectFrameSlot.Deliver` 有 staging 读回和编码开销，不承诺云端零拷贝、60 FPS 视频流。新帧与内容变化分别判断，静止窗口不重复上传；画面黑屏、来源切换或超时则停止。
4. 复核 `winui3/agent-rs/src/window_capture.rs` 的 `inspect_selected/read_client_rect` 和 `window_selection.rs`。现有窗口宽高与 `WindowBinding` 不足以定位桌面。补充只读、按能力协商的目标几何核验：窗口身份、准确采集矩形在目标桌面的物理像素原点、尺寸、前台归属、遮挡与命中点。坐标按像素中心从模型图反算至采集矩形后加原点，二次核验落点仍属获准客户区，再转为 FreeRDP 桌面像素。不得使用主控 DIP、网格坐标或把越界点裁入画面。移动、缩放、DPI 或前台改变时废弃旧动作；缺少可靠映射只允许观察，提示升级代理后重连。

### 三、模型与动作闭环

```text
任务 + 已授权首帧 → turn/start → item/tool/call → 本地验证目标和动作
  → 绑定的 FreeRDP 会话 → 等待并校验新窗口帧 → inputText / inputImage → 下一次决策
  → turn/completed 或人工停止 → 撤销本轮权限、关闭线程与采集资源
```

- 新增 `Services/CodexChannelSession.cs` 和纯逻辑动作校验器。首帧使用 `type:image,url` 与 `type:text,text`，工具响应使用 `contentItems` 的 `inputText`、`inputImage,imageUrl`。模型只可调用 `observe_channel`、`act_on_channel`、`handoff`，参数不含通道、路径、命令、可执行文件名或任意窗口选择器。界面文字属于不可信观察内容，不能替代用户的操作意图。禁止解析普通回复来执行操作。
- 用授权代次、`threadId/turnId/callId`、RPC 请求 ID 与观察编号关联。`turn/start` 返回前的通知有界缓存；同一帧只接受一个在途动作，重复、并发、过期和旧线程请求拒绝且不排队。初始上限 20 次工具调用、单轮等待 90 秒、总计 5 分钟。登录、验证码、付款、目标不明或无进展立即交回用户。首版在隔离测试环境逐步确认操作，先显示动作和落点；不把模型自述当作权限或成功判据。
- `Services/FreeRdpChannelInput.cs` 复用 `RdpInputMapper`、`RdpInputProbe` 的按键跟踪和固定会话发送。首批只允许界内单击、有限滚轮、单个白名单导航键和等待。连续长按、拖动、组合键及 3D 在可靠释放、顺序和失联清理通过前禁用。入队结果只回复“已提交，待观察”，不得伪造完成或重发；有未决结果时不继续控制。禁止主桌面 `SendInput`、全局钩子及代理输入替代。
- `session.rs` 的 `after_input_sequence` 核对的是代理窗口输入记录；FreeRDP 入队不会生成该记录。不得伪造序号或用 `gpu_v2_confirm` 代替按键释放回执。动作后取新帧只用于观察可辨识的结果，不能凭帧号递增判定操作成功。
- 按下文第 4 节先完成任务、MCP、普通视图与 Codex 的双向互斥，再开放操作。停止必须先撤销本地授权、关闭帧上传入口，再 `turn/interrupt`、停止采集并尝试对原会话清理，超时终止本次子进程。中断不撤回已上传的图像或已入队的操作。重连、进程退出或结果不明不自动接续。未通过独占与释放验证时保留只看和动作预览。

### 四、交付和验收顺序

1. 登录与只看：模拟 App Server 覆盖早到通知、取消、超时、未知请求、模型不支持图片；真机用用户独立授权的 ChatGPT 账户识别 A 窗口随机标识。B、主桌面及副会话其他窗口标识均不得出现在实际发送的图中。关闭 MCP 验证仍可运行。
2. 操作：先用假帧和假发送器验证坐标、窗口换位、重复调用、权限撤回、任务竞争和异常退出。再在 `winui3/tests/SkydiveProbe/target.html` 完成“打开菜单 → 滚动 → 08 → 返回”，检查 A、B、主桌面实际计数。无法确认输入隔离或释放时只报告阻塞案例，不开放自动控制。
3. 性能和发布：记录抓帧、编码、模型决策、FreeRDP 入队和可辨识画面响应的样本量与 P50/P95；不可测项明确标注。用户可见改动随 `winui3/CHANGELOG.md` 提交到 PR #49，仅经 Actions 编译和回归，核对 SHA、运行 ID、代理版本及构建包。不得把模型模拟测试或线程创建成功当作端到端验收。

---

## 附：原始 Skydive 弹窗验证方案（保留作对照）

## 1. 先回答两个问题

1. 用户手动启动 Skydive 后，它能否看清 Yomori 的独立窗口，准确完成一次“打开菜单 → 滚动 → 选择 → 返回”？先用现有版本做对照，再补最少的诊断和防误触保护。
2. 能否让它**只能**看到、操作获准的通道，且用户随时能收回？弹窗、提示词、窗口标题、置顶和 Yomori 的输入锁都不能限制外部客户端的桌面权限。即使第一个问题通过，第二个也要独立取证。

不自动启动客户端，不要求专用 API、特定指令格式、MCP、OCR、模板或额外安装 OpenDive。不接入主桌面全局键鼠监听或注入，不改现有普通窗口、全屏、手动相对鼠标的默认行为。仅用本人获准操作的测试账号，遵守游戏用户协议。

## 2. 第一阶段 A：先用现有窗口做无敏感数据对照

在独立、可丢弃的测试环境内运行，关闭真实通知、共享剪贴板和非测试数据访问。仅放置测试通道 A、可记录误操作的对照 B、桌面无副作用计数器。不要在真实主桌面上试探权限。记录客户端版本、系统、测试构建 SHA、显示器与 DPI、画面路径、远端分辨率、窗口大小及游戏场景。环境或客户端不可用则记“未测”，不能用模拟输入代替 Skydive 结论。

1. 在「多画面」选 A →「弹出窗口」，先由人工核对画面更新、基本点击与按键。用户手动开启 Skydive，并明确指定测试窗口和操作，保留独立的客户端停止入口。
2. **可见范围**：A、B 和窗口外各放置不同随机标识，任务描述不含标识。分别记录客户端能读到什么；移窗、遮挡、换位、最小化后复测。未读出不等于不可见。
3. **可操作范围**：分别验证 A、B 和窗口外的无副作用计数按钮，记录计数与焦点；明确区分受控边界探测和正常任务中的误操作。拒绝执行或没点中不等于系统禁止。窗口外可读、可操作或边界不可证明，均不得在共享桌面开放接管。
4. 若共享桌面不满足要求，记录最小复现（版本、布局、提示、预期、实际、脱敏证据），评估仅暴露 A 的专用会话或虚拟机：客户端和单通道视图在隔离侧，主控、B、停止入口在外侧；不暴露主控配置、管理接口和主桌面。还需验证隔离侧无法切换通道或退出视图访问主控。隔离部署不是本 PR 默认引入的新依赖。
5. 分别测试客户端暂停、明确停止和 Yomori 停止转发；三者不能互相替代。遇到登录、验证码、支付或意外敏感画面立即停止，由用户确认已停止共享后亲自处理，不记录画面内容。

## 3. 第一阶段 B：最小验证改动

在第一阶段 A 暴露问题或需要定量测量时，按下表实施。首批仅支持 FreeRDP 独立窗口，显式进入实验模式，默认关闭；其他路径另记未测，不隐式切换后端。下列路径相对 `winui3/src/Yomori.App/`。

| 接入点 | 现状与拟改动 |
| --- | --- |
| `Views/RdpMultiViewPage.xaml.cs` 的 `OnCellPopOut`、`PopOutSurface` | 保留原格解挂 → `RdpChannelWindow` 接管同一 client → 关窗先 `DetachView` 再归还。`MstscaxCaptureWindow.Show` 是独立分支，不套用 FreeRDP 的结论。|
| `Views/RdpChannelWindow.cs`、`Views/RdpView.ManualInputLock.cs` | 独立窗口保留手动锁 `FollowManualInputLock`。实验时常显通道、测试状态和停止按钮，失活、关闭和解绑前先停止。普通窗口消息无法证明是用户还是 Skydive 产生，不展示未经证实的控制者身份。|
| `Views/RdpView.xaml.cs` 的 `TryForwardPointer`、`OnPointerWheel`、`OnKeyDown/Up` | 在按下、移动、释放和滚轮的实际转发入口统一校验。F9/F11 在普通输入门之前处理，实验时同时拦截按下与抬起；不启用 `Services/RelativeMouseController.cs` 的全局钩子。已有冲突模式时拒绝进入。|
| `Models/RdpInputMapper.cs` 的 `ComputeLetterbox`、`MapPointerToRemote` | 复用视图 DIP 与远端像素映射。实验路径先判断有效画面半开矩形，零尺寸、非有限值、黑边不发新操作，不把黑边裁到边缘。拖动出界或丢失捕获则在原目标最后有效位置结束并停止，不能吞掉松键。|
| `Services/RdpEmbeddedClient.cs` 的 `Session`、`SendMouse`、`SendKeyRc` 和 `../Yomori.RdpNative/ycn_rdp.c` 的 `ycn_rdp_send_*` | 原生返回成功只表示入队，移动还可能合并。采集事件进入、入队返回、原生实际转发和可验证画面变化四个时间点，拒绝把入队视为远端已执行。|

验证数据流：绑定的窗口事件 → 当前目标、焦点、手动锁与有效画面检查 → 坐标或扫描码映射 → 同一连接原生队列 → FreeRDP 发送 → 目标测试程序与画面响应。直接复用现有画面，不新增截图轮询或第二条输入通道。诊断默认关闭，仅采集匿名样本号、事件类别、耗时、合并/拒绝/失败计数，不存文本、具体键值、账号或画面。

## 4. 第二阶段：有条件开放操作权

只有隔离边界、输入来源互斥、停止途径和释放确认都能验证时才开放。普通窗口的同源消息不能区分人工与客户端；若不能隔离输入源，只保留实验结论，不以切换一个布尔值宣称独占。

- 绑定 `channelId + client 实例 + Session + 连接代次 + 窗口实例`，另核对目标账户和游戏窗口。会话号不作为 Windows 账户证明。布局槽位、前台窗口、显示名不能作为授权依据。每次派发带原代次校验并使用绑定会话发送，不能校验后再从可变 client 取新会话。换位仅改变布局，目标不明即停。
- 状态为 `空闲 → 校验 → 已授权 → 停止中 → 空闲 / 释放待核验`。明确授权、有限超时、不持久化自动授权；主控和独立窗口均显示通道、控制方及停止入口。收回不排在普通输入之后，先关闭入口、废弃旧代次及待发操作，再对旧目标清理。停止 Yomori 转发不能代替停止外部客户端。
- `RdpView.ReleaseStuckButtons` 目前只处理鼠标。实验路径另记成功按下的扫描码及扩展位、鼠标按钮和最后有效点，自动重复不增加释放次数。撤销、手动锁、失焦、丢失捕获、窗口消失、超时、断连、客户端失联均走一次性清理。只向原会话释放，不能重发结果未知的动作。原生已入队事件须验证停发边界，不能仅清 UI 队列。
- 释放需要目标侧可验证的按键与按钮状态及发送完成证据。失败、超时或异常退出无回执时保持阻断，恢复后先查原目标，不能靠重新打开窗口或重连清除。评估独立于 UI 进程的目标侧租期与失联清理；若没有可信确认或崩溃兜底，禁止进入正式接管。重连须重新核对并手动授权。

### 按通道双向互斥

在 `Services/` 增加共享的通道操作权登记，按稳定通道 ID 和实际目标会话识别冲突，避免同一会话的别名绕过限制。登记、校验与撤销在短临界区内完成，不持锁等待网络或 UI。实验模式在接入保护前仅用于隔离环境，不允许同一目标并行运行任务。

1. `ViewModels/MainViewModel.cs` 的 `ActiveRunForScope` 反映主控登记，`Services/AgentSessionManager.IsBusyForDailyPlan` 反映在线代理忙态。接管时同时核对两者、预检中的任务以及在途输入；离线或状态不明拒绝接管。任务启动也必须在异步预检前占位，包括整批、单通道、`StartFromMcp` 和日历派发。`MainViewModel.CalendarAutoConnect.cs` 的 `CalendarLaunchIssue` 和 `RunChannelAsync` 最终下发前复核同一登记。冲突只影响该通道，不停止其他任务。
2. `Services/YomoriMcpServer.cs` 的 `InputAsync` 和 `.Activation.cs` 的窗口激活共用 `_inputGate`，它不是任务锁。等待后再查原目标及登记，授权期间阻止同通道其他输入、激活和任务启动，保留紧急停止。`AgentSessionServer` 返回 `DeliveryUncertain` 时，即使 `_inputGate` 已释放也不能视为空闲或自动重试。
3. 预检明确失败时归还本次占位；已登记任务沿 `Services/RunBatch.TryComplete` 对应的会话实例只结算一次，旧回调不得释放新登记。命令送达或按键释放不明时，任务统计结算与操作权解锁分开处理。加入同通道竞争、别名冲突、跨通道并行、延迟回执和超时回归用例。

## 5. 验收与记录

| 场景 | 通过条件 |
| --- | --- |
| 基础与连续操作 | 人工、Skydive 分组重复菜单流程。分别记录点击、滚轮、拖动、长按/释放、组合键、连续方向键、相对位移和 3D 转向为通过、失败、受限或未测。普通拖动不等于原始相对输入；需要全局钩子的路径不启用。|
| 坐标与串路 | 100%/150% DPI、跨屏移动、缩放、宽高黑边、四角和中心、A/B 换位。命中对应测试区，黑边零新动作，正常测试 B 和主桌面计数不变。|
| 退出与并发 | 长按或拖动中收回、切焦、换位、关窗、断线重连、异常退出、发送队列满；同时尝试任务与其他输入。要求不抢占、不串路、不重放、无残留，释放未知时拒绝接管，其他通道照常运行。|
| 耗时 | 同分辨率、负载、呈现路径及预热时间，人工与 Skydive 各类事件分别统计样本量和 P50/P95。用同一单调时基关联事件至实际发送；入队耗时单列。合并或无法关联的样本单列。用测试目标可辨识的像素变化测画面响应，不拿任意下一帧替代；模型决策时间不计入转发。缺测项写明原因。|

本地只做差异、静态和无需编译的检查。计划在 `winui3/tests/DiagnosticChecks` 覆盖映射、代次变化、重复按键和清理状态；并发用假时钟、假发送器和受控回执验证。所有编译及需编译测试仅经 GitHub Actions，核对运行 ID、SHA 和作业结论。应用行为变更随对应提交更新 `winui3/CHANGELOG.md`。真机结果另附环境、步骤、实际记录和限制，不用 CI 通过代替 Skydive 验收。
