# #48 · SkyDrive：优先诊断原生 Skydive，保留 OpenDive 订阅兼容模式

状态：**方案 1 已确认，双模式及分阶段诊断已在开发分支工作区接入，待云端编译和真机验证。** [Issue #48](https://github.com/AITNR/Yomori/issues/48) 由[正式 PR #49](https://github.com/AITNR/Yomori/pull/49) 跟踪，分支 `feat/48-skydive-channel`，代码基线 `d918834`（dev.485）。本计划取代纯订阅替换和旧组件退役安排。[485 实时连接记录](skydive-live-connection-plan.md)仅说明既有代码，不作为新增功能的外部参考。

## 证据与目标

用户已用同一订阅账号在官方 Windows 客户端实际操作电脑。这是官方客户端可用的对照，不证明第三方授权方式、自定义视频源或远端输入可用。2026-12-26 的两次 `codex.settings-operation` 只记了 `0x80131500`。第二次提示来自 `SkydiveBackend.Denied()`，既可能在请求前生成，也可能在 HTTP 200 后生成；401、403、429 原有独立提示。不能据此认定请求已发出、服务拒绝或订阅无权限。

先交付可复现的查询诊断，确认首个失败步骤后只修有证据的兼容问题。保留两种模式，但每轮只用用户选定的一种。不能确认支持的授权方式或服务不允许接入时，明确停止，不绕过限制。查询成功不等于实时会话、视频送达或游戏控制已通过。

## 唯一同类项目参考

唯一来源：[elreco/opendive 1.11.6，固定提交 d7f420d](https://github.com/elreco/opendive/tree/d7f420d75bf1b73687406d8bf7558ca70d29a88b)。`README.md:21,43,45,125` 将项目定位为 Skydive 的替代产品。以下是该提交的实现，不代表已验证线上服务、费用或账号权限。

| 入口 | 授权及画面 | 动作与限制 |
| --- | --- | --- |
| ChatGPT 订阅 | `app/main.js:143` 的 `account()` 启动 Codex app-server，先 `account/read`，必要时由用户触发 `account/login/start`，按登录 ID 等待完成。`app/codex.js:145,225,242,367` 和 `app/providers.js:334` 使用 `model/list` 的可见视觉模型、临时线程、按回合图片和文字。 | `item/tool/call` 经校验后再请求动作，结果配合新画面复核。无需 CPA，也没有专用引擎列表。`app/login.js` 是系统登录自启。 |
| 可选 GPT-Live 1.2 | `app/providers.js:262`、`app/main.js:2919,3005` 要求选 ChatGPT、另配单独计费的 OpenAI API Key、手动启动，并拒绝窗口模式。`app/live-offer.js::answerOffer` 调用 `api.live.create`，模型 `gpt-live-1.2`，WebRTC/H.264。`app/bar.js:468`、`app/live-video.js::liveVideo` 接入主屏视频和麦克风。 | `session.started` 后按语音转录关联 `session.delegation.created` 客户端委派；`liveTask → submit → ask/askWithReference` 可交给 Codex 规划。不是直接下发键鼠。未见只靠 ChatGPT 登录、无麦克风用文字驱动指定窗口视频的实现。 |
| 独立 Realtime | `app/agent.js::clientFor` 的 `api` 分支与 `chatgpt` 分支不同。`app/realtime.js:83,256,301` 使用 API Key、WebSocket、`input_image`，有独立语音和工具事件。 | 不是上述 Live 视频轨，不作为任何模式的失败回退。 |

交叉核对同仓库 `ghost@92597628fa79aaa246a3e901ce3610330eba16e9` 的 `src-tauri/src/{chat,live}.rs`：Codex 和 API Key 分开，Live 要求音轨，示例禁用桌面动作。`codex/macos-helper-foreground@610bbea36fcfa86fbbc86b38e4d781a10fc1613c` 也有 Codex 视觉回合。三个分支的 `app`、`bin`、`src`、`src-tauri/src` 和测试目录中未找到 `tbo/primary`、`realtime/sd`、`computer.commands`、`getAuthStatus`、`CLIProxyAPI` 或独立 CPA 登录路径。该结论只限所查提交，不推断账号权限或其他服务能力。

## 第一阶段：恢复工程与查询诊断

1. 工作区包含尚未提交的订阅改动和部分删除，不能整分支回退。对照 `d918834` 逐项恢复 `Services/SkydiveEngine.cs`、`SkydiveLive.cs`、`winui3/skydive-rs`（含锁文件）、`src/Yomori.SkydiveNative`、`tools/skydive_notices.py` 和 `tests/DiagnosticChecks/SkydiveChecks.cs`。补回 `Yomori.App.csproj` 两项哈希元数据、`DiagnosticChecks.csproj` 引用和 `Program.cs` 注册。保留已有订阅服务、界面、共享资源与本地键鼠保护。仅恢复仓库内已有组件及其许可，不再从其他同类项目引入实现。
2. `Views/SettingsPage.xaml` 和 `SettingsPage.SkyDrive.cs::ReadSkyAccountAsync` 将恢复登录、主动登录、注销与查询分开。进入页面只恢复 Yomori 专用账号；登录才打开浏览器。用户主动点「查询 Skydive 引擎」时才做引擎检查，不要求连接游戏通道。沿用固定 CLI、独立 `CODEX_HOME`、账号前后复核、受支持的授权方式、固定 HTTPS 目标及禁止重定向约束。不读取官方客户端、其他工具或系统凭据，不模拟客户端身份。查不到受支持的授权时本地停止。
3. `CodexRpc.cs::CodexIssue/CodexFailure` 增加互不冲突的固定分类。`SkydiveBackend.OpenAsync`、构造校验、`DiscoverAsync → SendAsync → Parse` 按下表返回首个失败原因，不再共用 `Denied()`。单次查询不自动刷新重试，不创建实时连接、线程或回合，不取窗口帧、不启动编码器或收发器。用户取消与内部超时分别判断。

| 建议短码 | 触发点与证据 | 处理 |
| --- | --- | --- |
| `SKY-101/102/103` | 已有账号缺失、变化、隔离检查失败 | 清除失效身份与目录；未通过时禁止查询 |
| `SKY-501…506` | 授权方式不支持、授权材料缺失、格式异常、有效期不足、工作区缺失或不一致、身份无法匹配 | 分别标记，提示核对专用登录；不放宽任一校验 |
| `SKY-510…513` | 调用 HTTP 发送入口、未收到可用响应、超时、取消 | 调用入口仅表示尝试，不能称为服务已收到；区分取消和网络失败 |
| `SKY-521…525` | 收到 401、403、429、重定向、其他非成功状态 | 分别提示重新登录、拒绝、限额、地址异常或服务异常；不跟随、不重试 |
| `SKY-530…536` | 200 后内容无法读取或 JSON 无效、结构或字段类型错误、显式拒绝、缺少分配、目标不符、模型冲突、速度选项异常 | 按首个可证实原因分类；未知结构不推断为无权限 |
| `SKY-540` | 目录有效且账号、操作代次仍一致 | 仅显示「引擎列表已取得，未建立实时会话」 |

4. `SettingsPage.SkyDriveSession.cs::BeginSky/UpdateSky` 保留可复制的固定短码、阶段和下一步。`FailureLog.Write` 只写固定事件名与数字分类，不能写 `ex.Message`、原始异常、请求或响应正文、头、授权、账号、工作区、任务、窗口标识、图像、SDP 或模型回复。`SendAsync` 分清接收响应头与读取内容失败，保持大小和时间上限；显式拒绝优先于缺少分配。取消、切换和迟到结果不能覆盖下一轮状态。
5. 由用户在对应 #49 构建主动查询一次，只需报告短码和界面阶段。若为本地兼容错误，先用合成数据复现并补回归，再做最小修复；若为权限或接口不支持，保留明确提示，不猜测地址、不使用其他服务补位。无需用户提交登录文件或截图。

## 第二阶段：两种模式共用一个窗口生命周期

- 「设置 → SkyDrive」显式选择模式，默认展示「Skydive 实时观察（实验）」；另一项是「OpenDive 兼容 · ChatGPT 订阅图片问答」。切换不自动发请求。多画面仍只跳转到该设置页。`BindSkyChoices` 只绑定当前模式的目录；`ChangeSkyDefault/SaveSkyProfile` 用 `SkyDriveConfig.Copy()` 和 `with` 只改当前模式的 `DefaultEngine/EngineOverride` 或 `DefaultModel/ModelOverride`。`SaveSkyConfig` 失败恢复两组偏好。已选项失效时要求重选，不能静默降级。配置不保存授权、临时任务、账号、句柄、画面或识别结果。
- `CodexSessionCoordinator.ExecuteAsync/PreviewAsync/StopAsync/Settled` 共用一个活动目标。开始时固定模式、账号、所选项、配置、窗口、通道和连接代次；校验真实窗口身份、预览时效及 `CodexObservationGuard`。换模式、换号、换窗或离页先撤销，等待完成清理，再清空旧目录、临时任务、画面、建议和授权；不排队、不自动重启。恢复 `SkydiveLive.CleanupUnconfirmed` 与采集未确认双重阻断，保留 `Blocked`、`Testing`、`InputUncertain` 及未决输入重启保护。人工接管、任务竞争、几何变化或连接换代立即停止。未确认清理时两条路径都不得启动。
- **原生分支**：单独的运行入口接收 `SkydiveEngine`。仅在受支持的授权和目标均已核实、本地预览后用户同意本轮连续客户区视频时，才能复核分配并进入 `SkydiveLive.RunAsync`。保持 `WindowGpuCapture.OpenVideoSlot/ReadVideoAsync`、`DirectFrameSlot.WithVideoTexture`、`sky-video-v1` 与受限进程；不访问麦克风，不采整屏，不回退截图。无可靠帧与动作关联时收到动作只停止并交还用户。禁止调用 `model/list`、`thread/start`、`turn/start`。
- **兼容分支**：显式刷新时 `CodexAppServerClient.ReadCatalogAsync` 获取有图像输入能力的模型；用户另行同意本轮任务与图片后，`CodexChannelSession.RunAsync → OpenThreadAsync` 重新核对账号和模型，只发目标客户区的新鲜图片。`observe_channel` 可按需重取，`act_on_channel` 只在对应帧标记建议，`handoff` 交还用户。拒绝过期帧、并行或重复工具、未授权工具、模型改派及身份变化。不调用专用引擎发现或媒体组件。不接 CPA、GPT-Live、独立 Realtime 或额外 API Key。
- [本地配套键鼠测试](skydrive-automatic-input-plan.md)仍走独立 `TestAsync`，只用同构建的可信测试窗口和固定步骤，不向模型开放 FreeRDP。不得使用系统注入、全局钩子、剪贴板、代理代发、自动激活或桌面回退。不改共享运行库。普通游戏实控仍须另行解决实际发送、撤销及远端释放证据。

## 验证与交付门槛

1. `DiagnosticChecks/SkydiveChecks.cs` 用合成账号与假 HTTP 服务逐项触发短码，覆盖请求前零发送、正常单次查询、异常响应、内容中断、超时、主动取消及迟到结果。对账号、凭据、服务正文和任务放置敏感哨兵，断言诊断与日志无原文。单次查询不得有媒体、图文回合或键鼠调用。
2. `CodexChannelChecks.cs` 覆盖恢复、模型目录异常、换号、失效模型、早到通知、错误工具、帧过期、停止和模式切换；两方向都断言未选服务调用为零、同意前零上传、撤销后零新增提交。`SkyDriveConfigChecks.cs` 验证旧配置、两组偏好独立保存及回滚；保留 `SkyTestChecks`、靶窗和配套管道回归。
3. 本地只做语法解析、配置、打包脚本和差异检查。提交推送前同步 `winui3/CHANGELOG.md`，仅在获授权后通过 #49 的 GitHub Actions 编译与回归。核对 `.github/workflows/build.yml` 中收发器、原生组件、许可、哈希、绿色包、安装包及配套窗口的一致性。不执行退役删除；随包依赖保留许可。若移植 OpenDive 源码，附 MIT 全文、`Copyright (c) 2026 Saad Kamal and Opensky contributors`、来源和修改说明。
4. 分别记录：查询短码、引擎目录、协商、媒体写入、实际观察、兼容模式答复、测试窗输入回执。任一成功不能代替其他证据。安装、真实登录、上传及实控分别授权；真机只在隔离副会话以不同标记的 A/B 窗口验证，仅 A 获授权，切换、停止、断线后不得继续提交。旧版 CI 和官方客户端成功均不算本版验收。

## 复测说明

- 在包含本轮改动的 #49 测试包中，进入「设置 → SkyDrive」，核对专用账号，主动点击「查询 Skydive 引擎」。无需连接副会话或点击共享按钮。`SKY-510` 只代表尝试发送，`SKY-540` 只代表目录通过校验；报告最终短码和阶段即可。
- `CodexAccount` 仅在内存中绑定身份与 `workspaceRouting.chatgptAccountId`。注销前复查，目录读取和图片提交时比对，实时观察每帧提交前通过专用 app-server 复核。工作区未确认时不允许共享；如遇 `SKY-505`，先核对登录和工作区再主动查询。检查依据是 CLI 返回的状态，不保证即时检测外部变化。
- 兼容模式停止时若 `turn/start` 已写出但尚无回合 ID，最多用 1.5 秒等待对应回复或匹配线程的 `turn/started` 并尝试中断。无法确认时只记录固定警告；已发送的内容不可撤回，不能据此断言远端已停止或未计费。
- 本地非编译检查覆盖语法、控件与工程引用、模式分流、诊断码、配置页面和打包脚本。新增 C# 模拟用例仍需 GitHub Actions 运行。真实查询、指定窗口媒体送达及副会话键鼠回执须分别验收。
