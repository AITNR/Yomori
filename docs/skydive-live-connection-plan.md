# #48 · Skydive 专用实时连接（替换普通 Codex 推理）

状态：**历史记录，仅描述 dev.485，不再作为后续实施依据。** 后续只参考 `elreco/opendive`，见[连接路线与能力核对](skydive-engine-diagnostics-plan.md)。下文保留旧版来源、交付和验收边界，不表示旧引擎查询已修复。[本地自动键鼠](skydrive-automatic-input-plan.md)独立于在线模式。

## 原因与参考

`winui3/src/Yomori.App/Services/CodexAppServerClient.cs::ModelsAsync/OpenThreadAsync` 调用 `model/list` 和 `thread/start`，`CodexChannelSession.RunAsync` 走 `turn/start`。这就是普通视觉模型出现的原因，并非账号一定没有 Skydive 权限。`elreco/opendive@085b5f22dc96d67f51d094c4ba2211859b2b8ef4` 的 `app/codex.js` 也这么做。继续复制这条路径解决不了问题。

[官方说明](https://openai.com/index/meet-skydive/)描述连续实时视频。专用连接实现参考 [OttoOps/opendyv 固定版本](https://github.com/OttoOps/opendyv/tree/a196242a360f39ad1f83852f32fdfa8f34313915)，其 `docs/protocol.md` 明示协议来自第三方逆向整理，不能当作官方公共 SDK 或可用性承诺。只复用协议、信令和收发模块；引用或移植时保留 Apache-2.0、NOTICE、版权信息和改动说明，审查传递依赖。不运行其默认桌面客户端，不引入其系统输入、全屏采集、麦克风、浏览器、历史记录、MCP 或自更新。
实施约束：主控保留账号、固定 HTTPS 目标、引擎复核和信令交换。只复用固定版收发库的 `TransceiverPeer` 与协议类型，不启动上游客户端，不让子进程接触令牌。CLI 0.173.0 在隔离空账号下识别 `getAuthStatus`，不等于服务已接受该账号；不读通用凭据文件。当前第三方协议没有逐条输入和本地原始画面的可靠绑定时，按第 5 条只观察并交还用户。

## 接入与数据流

1. `SettingsPage.SkyDrive.cs::ReadSkyAccountAsync` 仅保留专用账户登录、刷新、注销。新增 `SkydiveEngine`，参考 `crates/opendyv-auth/src/backend.rs::BackendClient` 的引擎发现及地址校验。使用本应用专用登录的受支持授权接口；不扫描用户通用凭据、不把令牌放入配置、参数或日志。只连接允许的官方 HTTPS 主机，禁止重定向、自定义地址和账户混用。需要额外授权、无权限、额度不足、服务拒绝、协议变更均明确停下，绝不伪造权限或降级。
2. `SettingsPage.xaml`、`SettingsPage.SkyDriveSession.cs::BeginSky/UpdateSky` 改为显示实际引擎、速度和可用性，而非普通 `model/list`。仅显示服务实际允许的选项。旧模型字段保留但不传给新服务；保存的任务、通道、窗口偏好不丢失。切换账号、目标或授权后重新发现。无通道也能查账号；查账号不代表同意传画面。
3. 建议独立、低权限 Rust 收发进程，固定 `opendyv-transceiver/src/session.rs`、`peer.rs` 和 `opendyv-protocol/src/{events,commands}.rs`，CI 生成依赖锁和校验清单。主控用私有管道传本轮短期授权和所选窗口的帧，不向进程提供原生输入句柄。`CodexSessionCoordinator` 提取共享的窗口生命周期；新会话不启动 `OpenThreadAsync`。按真实 Windows 能力协商 Skydive WebRTC，会话类型、SDP 应答、已协商有序数据通道和 `session.created` ID 均吻合才显示在线。协商若需要音轨只允许静音占位，不访问麦克风；不兼容即失败。
4. `WindowGpuCapture` / `DirectFrameSlot` 复用现有严格窗口 WGC 源，增加按用途隔离的 GPU 视频编码输入，对同一适配器上的已裁客户区纹理做等比例 H.264 编码，验证时间戳、源代次和内容。首轮授权说明由按需截图变为连续视频，确认前媒体发送数必须为 0。队列有界，积压丢旧帧；窗口丢失、黑帧、几何改变、编码不可用均停流，不能回退到主控屏幕、通道桌面或静态截图冒充实时流。视频帧号、采样时间、原图尺寸、编码尺寸和布局只在本轮关联。
5. 解析 `computer.commands` 批次与完整 `ready` 动作。只认当前会话、单调批号、未消费命令、可匹配的新鲜视频帧和显式授权；拒绝半条指令、过期动作、并行输入、外部工具及超出白名单的操作。安全检查未允许、确认请求、停止或切换时禁止提交。映射到 `FreeRdpChannelInput` 的同一受限动作与回执路径，不由收发进程直接控制桌面。若动作与画面无法可靠关联只看不动。服务收到指令不等于目标收到按键。
6. 本地立即停止先关闭媒体和动作入口，再终止当前会话并释放管道、编码器和采集槽；不自动重连或重试。清理结果不明保留阻断。只记录非敏感的阶段、计数和失败分类，不落地任务、画面、令牌、SDP、模型原文或窗口标识。

## 验证与验收

本地静态核验，编译与需编译回归仅 GitHub Actions。模拟发现拒绝、异域跳转、错误会话、断网、音轨限制、命令分片/重复/撤销及过时动作，断言专用模式普通模型请求为零。隔离双窗口对照：未授权零上传；授权后仅 A 的随机标识进入实际视频，目标外区域不出现；停止后无新媒体、新输入或自动接续。按真实登录、引擎发现、信令、首个视频包、数据通道就绪、目标事件分别取证。由用户自行实测账号和额度，未验证前不宣称可用。普通游戏的输入限制仍以自动键鼠方案为准。

## 首期实现与验收边界

- 登录恢复不查询引擎。主动查询才通过独立 CLI 的 `getAuthStatus` 在主控取授权；启动时重新核对账号、工作区与服务分配。仅接受 `chatgpt.com/realtime/sd`，其他地址、缺少分配、引擎变化、音轨或异常应答均拒绝。旧模型字段只保留兼容。授权后最长 5 分钟，停止、离页、换窗均需重新预览。
- `SkydiveLive` 使用随构建嵌入的 SHA-256 校验 `YomoriSkydive.dll` 和 `yomori-skydive.exe`。原生启动器使用 AppContainer、单进程 Job、仅两个匿名管道句柄和最小环境，禁止普通进程回退。Rust 只接收 SDP 应答、任务和带时间戳的 H.264；上游 `opendyv-auth` 为传递依赖，不调用它的凭据接口。组件许可与改写说明见 `Skydive-NOTICES.txt`。
- `gpu_v2_png` 是现有代理复制 WGC 客户区纹理的操作名。`sky-video-v1` 限定只读及几何一致；视频走单独 D3D11 纹理槽，不经过 `Deliver`、PNG 或桌面截取。硬件视频处理器等比缩放到长边最多 1280，按 NV12 偶数对齐；16×16 稀疏像素只用于拒绝黑帧。Media Foundation 按显卡 LUID 枚举硬件 H.264 MFT，要求低延迟单帧输出、时间戳一致及 Annex-B。最多每秒 10 帧，逐帧等待写入，不积压或补发。硬件不满足时停止。
- WebRTC 有序协商通道 0 和同 ID 的 `session.created` 后才提交媒体。视频轨写入数不表示模型看到或理解。`input_video_capture_ntp_ms` 为可选项，现有 RTP 写入接口没有可核验的原始窗口帧映射。`ready`、工具和安全检查均交还用户，不发执行成功回执，不自动确认。未接入普通游戏输入。
- 真机验收由用户在隔离副会话执行：先核验查询、预览阶段没有收发器或视频写入；再单独同意低敏感度双窗口测试，检查只有目标标识出现。对照停止、关闭、移动、最小化、切换目标、断线和退出主控时的进程退出及媒体停止。记录引擎发现、协商、视频写入和服务端实际观察四个独立结果，不记录凭据、任务、SDP 或画面。
