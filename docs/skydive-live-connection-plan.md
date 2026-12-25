# #48 · Skydive 专用实时连接（替换普通 Codex 推理）

状态：新增连接方案，待确认。与[已确认的自动键鼠](skydrive-automatic-input-plan.md)分开交付。设置页名称沿用 SkyDrive，服务名为 Skydive。不得让 Codex 普通模型代替 Skydive 控制窗口。

## 原因与参考

`winui3/src/Yomori.App/Services/CodexAppServerClient.cs::ModelsAsync/OpenThreadAsync` 调用 `model/list` 和 `thread/start`，`CodexChannelSession.RunAsync` 走 `turn/start`。这就是普通视觉模型出现的原因，并非账号一定没有 Skydive 权限。`elreco/opendive@085b5f22dc96d67f51d094c4ba2211859b2b8ef4` 的 `app/codex.js` 也这么做。继续复制这条路径解决不了问题。

[官方说明](https://openai.com/index/meet-skydive/)描述连续实时视频。专用连接实现参考 [OttoOps/opendyv 固定版本](https://github.com/OttoOps/opendyv/tree/a196242a360f39ad1f83852f32fdfa8f34313915)，其 `docs/protocol.md` 明示协议来自第三方逆向整理，不能当作官方公共 SDK 或可用性承诺。只复用协议、信令和收发模块；引用或移植时保留 Apache-2.0、NOTICE、版权信息和改动说明，审查传递依赖。不运行其默认桌面客户端，不引入其系统输入、全屏采集、麦克风、浏览器、历史记录、MCP 或自更新。

## 接入与数据流

1. `SettingsPage.SkyDrive.cs::ReadSkyAccountAsync` 仅保留专用账户登录、刷新、注销。新增 `SkydiveEngine`，参考 `crates/opendyv-auth/src/backend.rs::BackendClient` 的引擎发现及地址校验。使用本应用专用登录的受支持授权接口；不扫描用户通用凭据、不把令牌放入配置、参数或日志。只连接允许的官方 HTTPS 主机，禁止重定向、自定义地址和账户混用。需要额外授权、无权限、额度不足、服务拒绝、协议变更均明确停下，绝不伪造权限或降级。
2. `SettingsPage.xaml`、`SettingsPage.SkyDriveSession.cs::BeginSky/UpdateSky` 改为显示实际引擎、速度和可用性，而非普通 `model/list`。仅显示服务实际允许的选项。旧模型字段保留但不传给新服务；保存的任务、通道、窗口偏好不丢失。切换账号、目标或授权后重新发现。无通道也能查账号；查账号不代表同意传画面。
3. 建议独立、低权限 Rust 收发进程，固定 `opendyv-transceiver/src/session.rs`、`peer.rs` 和 `opendyv-protocol/src/{events,commands}.rs`，CI 生成依赖锁和校验清单。主控用私有管道传本轮短期授权和所选窗口的帧，不向进程提供原生输入句柄。`CodexSessionCoordinator` 提取共享的窗口生命周期；新会话不启动 `OpenThreadAsync`。按真实 Windows 能力协商 Skydive WebRTC，会话类型、SDP 应答、已协商有序数据通道和 `session.created` ID 均吻合才显示在线。协商若需要音轨只允许静音占位，不访问麦克风；不兼容即失败。
4. `WindowGpuCapture` / `DirectFrameSlot` 复用现有严格窗口 WGC 源，增加按用途隔离的 GPU 视频编码输入，对同一适配器上的已裁客户区纹理做等比例 H.264 编码，验证时间戳、源代次和内容。首轮授权说明由按需截图变为连续视频，确认前媒体发送数必须为 0。队列有界，积压丢旧帧；窗口丢失、黑帧、几何改变、编码不可用均停流，不能回退到主控屏幕、通道桌面或静态截图冒充实时流。视频帧号、采样时间、原图尺寸、编码尺寸和布局只在本轮关联。
5. 解析 `computer.commands` 批次与完整 `ready` 动作。只认当前会话、单调批号、未消费命令、可匹配的新鲜视频帧和显式授权；拒绝半条指令、过期动作、并行输入、外部工具及超出白名单的操作。安全检查未允许、确认请求、停止或切换时禁止提交。映射到 `FreeRdpChannelInput` 的同一受限动作与回执路径，不由收发进程直接控制桌面。若动作与画面无法可靠关联只看不动。服务收到指令不等于目标收到按键。
6. 本地立即停止先关闭媒体和动作入口，再终止当前会话并释放管道、编码器和采集槽；不自动重连或重试。清理结果不明保留阻断。只记录非敏感的阶段、计数和失败分类，不落地任务、画面、令牌、SDP、模型原文或窗口标识。

## 验证与验收

本地静态核验，编译与需编译回归仅 GitHub Actions。模拟发现拒绝、异域跳转、错误会话、断网、音轨限制、命令分片/重复/撤销及过时动作，断言专用模式普通模型请求为零。隔离双窗口对照：未授权零上传；授权后仅 A 的随机标识进入实际视频，目标外区域不出现；停止后无新媒体、新输入或自动接续。按真实登录、引擎发现、信令、首个视频包、数据通道就绪、目标事件分别取证。由用户自行实测账号和额度，未验证前不宣称可用。普通游戏的输入限制仍以自动键鼠方案为准。
