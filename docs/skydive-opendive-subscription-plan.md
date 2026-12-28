# #48 · Skydive 默认使用 OpenDive 式 ChatGPT 订阅流程

状态：已确认实施。基线为 [PR #49](https://github.com/AITNR/Yomori/pull/49) `47df44e`、[构建 #498](https://github.com/AITNR/Yomori/actions/runs/51942328602)。本文只取代此前“原生模式优先”的入口选择，保留[原生诊断](skydive-discovery-and-naming-plan.md)、[窗口偏好](skydive-settings-plan.md)和[独立键鼠实测](skydive-automatic-input-plan.md)的隔离要求。应用文件均相对 `winui3/src/Yomori.App/`。

## 目标与实测依据

2026-12-26 使用本机 #498 已核验程序集和同一 Yomori 专用登录做后端对照：订阅 `ReadCatalogAsync` 返回 9 个可见视觉模型，账号复查通过；原生 `DiscoverAsync` 返回 `533/05`，诊断标志 `640`。前者只证明当时目录可读，数量不可硬编码，未证明图文推理或视频送达。后者表示其他容器及深层结构，没有可核实的分配，不能据此判断订阅权限。

唯一同类项目参考为 [elreco/opendive 1.11.6](https://github.com/elreco/opendive/tree/d7f420d75bf1b73687406d8bf7558ca70d29a88b)。其 `app/main.js:143`、`app/providers.js:328`、`app/codex.js:225,242,335,367,447,497,553,572` 分别处理账号、视觉目录、临时线程、任务与首图、工具、重取画面、完成和中断。借鉴协议与状态处理，不运行或安装 OpenDive，不引入 Electron、桌面控制驱动、其他提供商、GPT-Live、麦克风、CPA 或额外 API Key。仅复用既有固定版 Codex CLI；若直接移植源码，随附 MIT 许可、原版权、固定提交与修改说明。

## 1. 先打通默认订阅入口，不等待实时引擎

- `Views/SettingsPage.xaml`、`SettingsPage.Skydive.cs` 当前有四处模式假设：`SelectedIndex=0`、`_skyNative=true`、`EnterSkydive → SelectSkyMode(true)`、索引双向映射。改成明确模式值，首项为「ChatGPT 订阅 · 指定窗口图片观察（OpenDive 兼容）」，另一项为「原生 Skydive 实时观察（实验）」。设置侧栏和多画面快捷入口使用同一逻辑。首次进入以及缺少模式字段的旧配置默认订阅，不以已有引擎名推断用户意图。用户主动选择的模式用独立 `preferred_mode` 保存到 `Models/SkydiveConfig.cs`，覆盖 `Sanitize/Copy`、保存失败回滚及导入测试；不清空另一模式的默认项和窗口覆盖项。非法偏好要求重选而非代替用户换服务。
- `ReadSkyAccountAsync` 进入时只恢复专用账号，登录才开浏览器；明确点击「刷新账号和视觉模型」才读取目录，不连接游戏、不传画面、不创建回合。订阅目录与订阅运行均不调用 `SkydiveBackend`、`getAuthStatus`、`DiscoverAsync`、实时信令、编码器或收发器。启动回合前允许复核同一目录。原生 533 只在用户选择实验模式的本轮显示，切换须先停止并清理，严禁失败自动切换。
- `Services/CodexAppServerClient.cs::ReadCatalogAsync/ModelsAsync` 保留账号和工作区双重复核、分页上限、去重、可见与图像输入条件；对照 OpenDive 排除 `-batch`、`:batch`、`/batch` 后缀和不合规标识，兼顾 Yomori 已存 ID 长度限制。优先默认模型，不按音频能力排序，不设置付费加速层。指定模型失效必须提示重选；空目录、账号变化、授权或版本错误明确停止。`CodexSessionCoordinator.RunAsync` 继续严格二选一，订阅不以 `SKY-540` 作为就绪条件。

## 2. 图文回合、重复观察和动作建议

数据流：明确选通道和实际窗口 → 本地预览 → 用户同意本轮文字及图片 → 复核账号、模型、通道与窗口 → `thread/start` → 新取首图 → `turn/start` → 零到多次工具观察 → 最终文字、单步建议或交还用户 → 清理。每轮新建临时线程，不跨轮继承共享权限。

- `Services/CodexChannelSession.cs::RunAsync/Tools` 已有首图、`observe_channel`、`act_on_channel`、`handoff`。复用而不重写：首图必须在同意后新取；按固定版 app-server 协议提交文字和 `image`；工具补图只用 `inputImage`。更新指令区分“立即回答”“短时观察变化”“建议下一步”。模型可在一个已授权回合内多次请求新图，不主动创建额外计费回合，不无条件自循环。90 秒和 20 次工具上限保留。未变化的有效新帧不重复传图；连续无进展则明确交还。静止超时不冒充新图。
- `CodexRpc.Route/RequestAsync/ReplyAsync` 与会话事件循环保持线程、回合、请求 ID 和调用 ID 绑定；处理早到通知、最后一条有效回复、工具前的中间消息、取消和迟到结果。只接受已注册工具，拒绝未知、重复、并发、越界、模型改派和过期动作。不把中间说明误报为完成；收到建议时只在它依据的图片上标注，明确显示“未执行键鼠”。停止时优先禁止新提交，再按原有界等待尝试 `turn/interrupt`；已发内容不能撤回。
- `Views/SettingsPage.SkydiveSession.cs` 分开显示本地预览、等候新帧、已提交的图片数、模型回复、动作建议与停止原因。图片计数依据实际成功写出，不声称服务端已看见。先验证单次图文回合，再接入连续本地帧源，方便区分登录、取帧、RPC 和模型拒绝。

## 3. 复用 #51 的只读发布器，不向模型推送整段视频

- `WindowGpuCapture` 当前只调用 `gpu_v2_info(observe)` 与 `gpu_v2_png`。现有[连续视频](../winui3/docs/shared-frames.md)只接 MCP 双槽接口；不把“开关已开”当作订阅会话已接入。将 `YomoriMcpServer.WindowPublisher.cs` 的控制块、双槽、等待、取最新、释放、停止抽成进程内共享组件，保持 MCP 生命周期和共享读者独立。Skydive 不启用 MCP 监听、不连接自身命名管道、不改变授权或现有 MCP 设置。
- 订阅页面增加本轮「本地连续观察」开关，默认关闭、不保存授权，说明额外显存开销、按需传图与额度。关闭用当前单帧方式，开启时采用 #51 同一发布协议，使用已配置的 1–60 FPS 上限作为本地限速，不改 MCP 开关。改变帧源先停旧预览，重新选窗并预览，不能静默回退。连续模式不开放键鼠测试；专用测试窗口继续用原单帧预览和独立授权。
- `WindowGpuCapture.OpenAsync` 按明确模式选择绑定。连续路径从用户选定的同一 `window_ref` 通过 `gpu_video_info`、`Button=observe`、指定 EXE 和 LUID 获取只读绑定。预览与授权后取图始终共享本次绑定，不把 `gpu_v2_info` 令牌交给视频接口。只有预览请求才允许开始本地取帧；不预先上传，预览空闲 30 秒清理。视频源的保留与释放遵守 `winui3/agent-rs/src/window_video.rs::Sources::probe/release`；同源已有 MCP 读者时复用已验证的本地源或明确报忙，不强停其他读者，不通过 EXE 重新挑窗。
- `AgentSessionServer.CaptureGpuAsync` 区分 `CaptureEpoch` 与 `VideoEpoch`，严审新增的只读 probe 和撤销回包路径。`StartWindowVideoAsync` → `WindowVideoControlBlock.TakeLatest` → `DirectFrameSlot.BufferedPair.Consume`；独立工作线程及时归还双槽，无待取图请求时丢弃旧帧，不积攒图片。仅在本地预览、首图和补图请求时复制请求之后的新纹理至独立资源，释放槽后再按现有 PNG 路径读回缩放，最长边 1280，不在槽内等待 UI、网络或模型。`DirectFrameSlot.Deliver` 不能直接用于 buffered 纹理，抽取受控读回逻辑；沿用 8 路名额和 256 MiB 资源预算。不是连续视频上传，也不是零拷贝推理。
- 以同一通道、会话、代理代次、两个 epoch、窗口生命周期、分辨率和显卡验证帧来源；源时间与序号严格递增，图龄 `[0,5000)` 毫秒。无新帧、全黑、遮挡导致无法核实、窗口重建、连接换代、撤销、账号变化或抢占时按现有守卫停止。捕获前后、RPC 提交前重新确认，不用桌面截图、旧帧、其他通道或自动激活兜底。PNG、任务和模型正文只在本轮内存中，日志限固定阶段及数字。
- `CodexSessionCoordinator.StopAsync/ExecuteAsync/Release` 增加可等待的释放屏障。先撤销上传，取消读者，等待工作线程归还资源，再对本轮启动实例 `StopWindowVideoAsync`，每份 probe 预约只 `ReleaseWindowVideoAsync` 一次。处理中途取消、启动回复丢失、代理退出、代次变化；旧代次直接返回不算收到停止回执，清理无法确认时阻断新目标，不能把停止发给新代理。并发关闭必须幂等，UI 等清理后才允许切换。

## 4. 受限操作界限

本次线上动作闭环限于“观察 → 复查 → 给出单步建议或交还”，不向模型注册真实输入工具。`FreeRdpChannelInput/SkyTestRun` 保持独立，只允许配套靶窗、明确授权、固定向右或五步及回执检查。普通游戏不发键鼠、不新增主桌面注入、代理代发或剪贴板路径。固定运行库只能证明入队；普通游戏自动执行要另行满足可撤销、发送与远端释放确认等条件，不能通过更换 AI 路径解决。

## 5. 验证与验收

1. `RunnerMemoryChecks/SkydiveConfigChecks.cs` 覆盖缺省、旧别名、显式模式、无效值、克隆、导入与失败保存。导航验证默认订阅、原生手选、两种偏好互不覆盖，打开页面和切换不访问目录。`DiagnosticChecks/CodexChannelChecks.cs` 用合成帧及模拟 app-server 验证目录、单图回答、多次变化和同图、未确认零上传、过期及换号、回合取消、拒绝工具、单步建议零输入。原生 533 后手动选订阅可独立完成，双方失败均零自动降级。
2. `AgentWindowChecks`、窗口发布器回归和配套 `WindowInputProbe.exe motion` 交叉验证同名 A/B、源代次、读者争用、慢消费、槽归还、启动即取消、断线和清理失败。验证仅 A 的像素标记出现，首图确实晚于同意，停止以后无新上传或旧目标回调，切换后必须重新预览。检查 MCP 开关两种状态、#51 外部读者和独立键鼠实测不回退。统计本地发布、取得、图片提交分别计数，不以 FPS 替代送达证据。
3. 本地仅非编译检查；编译及需编译测试仅用 GitHub Actions。交付前核实 `main` 与 #49、保护无关工作区、更新 `winui3/CHANGELOG.md`。提交推送、安装分别按授权执行，核对同次 `app-package`、代理和探针哈希，不合并主线。实际移植时同步许可。
4. 真实验收另行授权：先使用本人隔离副会话内不含账号信息的标记窗口，明确同意发送文字和图片后问“窗口内标记是什么”，再请求观察标记变化。以真实回复和时间为准，目录成功、模拟通过或预览显示均不能替代。未授权前不代登录、上传、消耗推理额度或控制设备。
