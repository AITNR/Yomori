# Skydive dev.557：桌面双击、系统搜索、键盘与开发者开关

状态：已确认。范围：继续在 AITNR/Yomori PR #49（`feat/48-skydive-channel`）修复，验证后合入 `main`。本计划不是已实施或已合并的声明。

## 1. 现场复核与判断

2026-12-29（UTC+8）核对安装目录，主程序、托管程序集、原生编码器、媒体进程和部署的会话代理五个文件均与 Actions #557（52416575116）原包一致。读取主控、代理日志及未决标记元数据，不读取任务正文、声音或桌面内容，不操作副会话。控制和语音设置均允许，已选设备。两轮有模型指令和实际代理报告，不是完全没有收到任务。

| 时间 | 已核实 | 不能推出的结论 |
| --- | --- | --- |
| 08:47:55–08:48:58 | 08:48:08 两次写入在代理预检被拒，分别为 7 → 503（键盘类策略）和 8 → 209（点击类目标/场景失效），均未投递。其后两次执行阶段原因 6、未尝试、零成本。15 组收到、15 组回送；累计投递成本 2、完成证据 2。结束时主日志记录目标会话断开，`stop-origin=14`、`SKY-401`，08:49:01 再次连接。 | 503 不是 HTTP 错误，不能倒推出模型具体按了什么键。断开不是早先拒绝的原因，现有记录也不能确定是谁触发断开。 |
| 08:49:13–08:50:25 | 又有四次原因 6、未尝试、零成本。共 7 份执行报告均持有归零，投递成本 3，只有 2 项完成新帧证据，7 组收到、4 组回送。08:49:40.822 最后一次代理作业返回，约 141 ms 后开始记录目标线程桌面查询错误 5，共 45 个不同请求。32 次无新帧中 31 次与错误 5 的请求 ID 完全相同。08:50:25 本人停止（1 → 305）。 | 不能把 7 份归零报告当成 7 次成功，更不能认定最后一个按键、窗口、双击落点或程序已经打开。错误 5 与无帧同现，不是证明它导致全部无帧。 |

- 旧版 `automation.rs::failure_code` 的 6 是未细分的执行拒绝。六次 `input-outcome=6` 均无尝试，不能把它们都归为快捷方式、UIA 或键盘失败。`agent_sky_job` 的返回成功代表生成报告，不等于完成动作。
- 现场 96 字节标记最后写入 08:49:40.805，按产品算法只核对是否匹配，匹配仍有代理的原副会话。`BoundControlExecutor.Sent` 排除只看帧，`EvidenceAsync` 等待晚于回执的常驻帧，`CanSample` 在未决时禁止复采，`CloseAsync` 不能用停止响应代替新帧。这条链可解释最后阶段等待及未决，不能据此认定输入实际效果。不手删标记，不向该会话继续发输入。仅断开、重连不能恢复；本人先核对画面、保存工作并注销原副会话，完整 WTS 枚举确认原会话消失后由产品恢复。不会为排查自动注销、安装或重连。

## 2. 桌面操作改造

以下代理文件相对 `winui3/agent-rs/src/`，主控文件相对 `winui3/src/Yomori.App/`。只扩展已授权的本机整屏 `sky-monitor-r5`。单窗、普通 MCP、外部委派、探针、RDP/F9 不继承整屏外壳能力。模型决定动作和效果，应用只做必要的归属、转换、真实投递和回执。

1. **先区分失败阶段。** 在 `session.rs`、`automation.rs::prepare_automation/Job::run/failure_code`、`shell_surface.rs::Gesture/Navigation` 和 `shell_metadata.rs` 细分预检、落点、控件解析、快捷方式类别、焦点、前台换代、桌面归属、系统发送和释放。通过请求 ID 对齐 `Services/UnifiedInputSession.cs`、`BoundControlExecutor.cs` 和 `SkydiveLive.cs`。增量日志只用固定事件名、阶段、数字原因、计数及必要关联号，不记按键、搜索词、标题、路径、坐标、账户、设备或媒体。不将新原因误当既有零投递证明；保持旧回执与未知结果保护。
2. **桌面双击。** `Gesture::prepare/inspect/check` 和 `metadata::destination/desktop_item` 目前要求命中特定 UIA ListItem，并从个人/公共桌面唯一匹配名称，普通 `.lnk` 只接受无参数、可解析的目标，直接程序、部分包装应用和常见带参快捷方式可能被拒。先验证真实 Explorer 桌面、图标视图、可见范围及实际落点，允许图标、文字等子元素沿真实父链归一到同一项目；结合只读 Shell 项目标识区分普通程序、文件夹、应用快捷方式和危险启动目标。对能正向核验的普通程序及非命令式启动参数放行，路径或参数语义不明、重名未消歧、命令解释、提权或敏感确认仍拒当前动作。不得按最近图标吸附、调用 UIA Invoke、ShellExecute 或脚本代打。按模型明确的点击次数进行，首击后仅选中或焦点变化时确认仍是原项目再投第二击；已打开新窗口、目标改变或手动接管时只释放，绝不把第二击发给新窗。按系统双击时间和范围验收，不合并两个独立 ID 或补点。
3. **键盘、开始菜单及搜索。** `shell_surface.rs::nav_action` 目前只接受 1–250 ms 的单键，桌面/任务栏仅 Win；`Scene::navigation` 对搜索词仍有字符限制；`shell_metadata.rs::focus` 要求文本焦点为 Edit、回车焦点已在可识别结果，不能覆盖搜索框持有焦点而结果列表已有当前项的情况。把本机外壳与兼容规则分开，支持桌面图标方向键、首字母定位、回车打开、Win、Win+S、常规编辑与搜索导航，按实际控件支持中文、空格和普通标点。对开始菜单输入转搜索、搜索框及列表焦点分离、真实当前选中项、桌面/任务栏和普通资源管理器导航分别处理。若跨窗发生在输入中间，保留已完成前缀，释放并等新画面及新指令，不把剩余字符盲发给新窗口。保留密码、凭据、运行命令、系统授权和敏感确认保护。复查 `shared/input_commands.rs`、`SkyCommandGroup.Actions`、`automation.rs::names/keyboard_only`、`window_diagnostics.rs`，确保同一合法操作不再被后层旧白名单拦截。普通键盘不依赖鼠标可用性。
4. **切窗后持续观察。** `window_activation.rs::interactive` 中 `GetThreadDesktop` 返回 5 会让 `window_selection.rs::BoundWindow::identity` 失败，进而使 `Surface::verify`、`Desk::start/confirm` 无法确认新场景。先在授权测试副会话只读对照目标进程寿命、真实前台根、焦点、WTS、输入桌面及系统外壳身份。仅对已正向验证的本机系统外壳，研究通过当前输入桌面实际枚举出的顶层 HWND、同 PID/TID/会话/账户及系统映像等交叉证明归属，投递前后重验。不能仅凭错误 5、进程名或类名放行；证据不足只看并提示具体原因，不停健康视频，不向旧窗口发送。
5. **投递、释放和后续画面分别结算。** `sky_frames.rs`、`sky_monitor.rs`、`Services/WindowGpuCapture.Control.cs`、`SkySampleGate.cs`、`BoundControlExecutor.cs` 分开记录无帧、同一常驻来源的有效新帧、切换混合帧和当前输入目标。核实能否在原显示器、原连接和授权、QPC 严格晚于投递及释放、捕获期间前台代次稳定时，独立证明画面已更新，即使该帧当前不能授权下一步输入。必要时协商独立的本机证据位，旧代理一律不推断。不能直接将 `monitor-only`、旧帧、复采帧、混合帧或空闲回包改判成功；未核实前仍等真实证据。已释放无新帧时显示等待原因，停止、断线和不明结果不自动重放。原会话注销后及新连接可用时复查 `FreeRdpChannelInput.CheckRecovery` / `SkyPendingMarker.CanRecover`，仅原会话确定消失且标记仍为同一对象才回收。保持正常后台运行、开麦选择和其他通道独立。

## 3. 开发者开关与默认行为

- 在 `Views/SettingsPage.xaml::Section_developer` 加独立 `ToggleSwitch` **启用 Skydive（实验性）**，下方说明「打开后显示 Skydive 设置和操作入口。关闭将停止共享、麦克风和控制，不删除已保存的偏好。」不依赖也不修改现有开发者诊断模式。开启不自动登录、开麦、采集、授权或联网。
- `Models/SkydiveConfig.cs` 增加 `Enabled`（`skydive.enabled`），新建、旧版缺字段、缺段、旧 `skydrive` 段缺字段均默认 false；即使旧 `control_enabled` 为 true 也不推断总开关开启。`Copy()`、`AppConfig.cs`、`ConfigManager.cs` 保留显式总开关值及已有普通控制、语音设备、外部许可和模型偏好。总开关只决定功能是否可用，原各项许可仍分别生效，重新启用不恢复共享或旧外部票据。
- `SettingsPage.xaml.cs::ShowSection`、`SettingsPage.Skydive.cs::OnNavigatedTo/EnterSkydive` 同时控制左栏、面板、直达路由、初始分类和主题重载。关闭时 `settings:skydive:`、旧别名 `settings:skydrive:` 与上次选中项都回到开发者分类，不启动账号查询或设备扫描。开关生效即时刷新，保留设置切换动画。
- `MainWindow.SkydiveHeader.cs::AddSkydiveChoice/SetDriveHeader/StartDriveAsync/DriveCurrent`、`MainWindow.xaml.cs::NavigateToCore`、`RdpSurfaceCell.Toolbar.cs::OnToolbarMenuOpening` 和 `RdpMultiViewPage.Codex.cs` 统一判断总开关，关闭时隐藏顶栏选项及「在 Skydive 中打开」，旧菜单回调不启动。恢复已有日历入口与选中范围，不改变普通通道执行。`YomoriMcpServer.Skydive.cs::DiscoverSkyToolsAsync/SkyAgentAsync` 及 `MainWindow.SkyAgent.cs::ExternalAllowed` 同时检查总开关、普通控制和外部许可，关闭后不暴露工具、不接受历史票据或在途新请求。
- 运行中关闭：先阻止新请求、撤销当前代次，走现有停止与反序释放，停止采音/视频、清除预览和外部请求，保留停止入口直到清理完成，注销临时 F8、更新托盘；不误停其他通道。按 `TrySaveToggle`/配置保存路径处理失败和取消，UI 回滚到已保存状态，但绝不自动恢复已撤销的会话。遇未决仍保留原保护，不能靠切开关清除。同步 `winui3/CHANGELOG.md`、隐私说明、代理协议及使用和验收说明。

## 4. 验收及合入 main

1. 先用不注入输入的定向回放和只读探测定位桌面/搜索分支；补 `agent-rs` 外壳、键盘、归属与接收者测试，`AgentWindowChecks`、`DiagnosticChecks` 的零投递、部分回执和等待/停止测试，以及 `RunnerMemoryChecks/SkydiveConfigChecks.cs`、`SkyAgentLoopbackChecks.cs`、`verify_tasks_script_settings.py` 的默认、迁移、开关、直达与 MCP 隔离。核验 `winui3/tools/ci_agent.ps1` 实际命中用例。负例包括未知命中、跨目标第二击、权限错误、密码/UAC、总锁、重复 ID、断线及持有未清。不得放宽旧版测试来迁就新行为。
2. 本地仅运行语法、XAML、差异、无需编译的脚本及已构建原包回放。编译、打包与编译型测试仅走 GitHub Actions。检查 PR 真实 SHA、运行、作业、用例及同包组件；真机需原未决按产品机制正常恢复，重新锁定授权副会话和连接。普通顶栏验证：默认隐藏 → 开发者打开 → 桌面双击普通程序 → Win+S 输入中文并浏览结果 → 键盘选择打开 → 普通编辑框输入 → 关闭总开关。分别核对代理尝试、投递、持有归零、新帧、一次回送和实际效果。不得使用脚本代打或重放旧动作。未覆盖真机项单列，不把 CI 当实机结论。
3. 远端核验时 `origin/main=6d5a2f8e567779518347ba2132ea25da3d21c420` 是 `origin/feat/48-skydive-channel=848e7290107245d81fa45fca4f3f4600eb808d3e` 的祖先，左右差 0/69；PR #49 当前 206 个文件，唯一关联 #48。合并范围是整个现有 PR，不只是开关。实施期间只用隔离树，显式暂存本次文件和更新日志，不带入主工作区并行改动。合入前重新拉取、检查完整历史与差异、PR 状态和分支保护；如基线前进，先整合并复验实际待合并版本，禁止强推。
4. 确认本计划后按用户要求在 PR #49 交付并合入 `main`。以关键功能回归通过、无已知误投、默认关闭和入口隔离通过、对应最终 SHA 必要作业通过为门槛；若真机受旧未决阻塞，明确告知未覆盖范围，不为验收擅自注销或清标记。优先按仓库允许的 PR 合并流程保留历史，直推仅限仓库允许的快进，不绕过保护。回读 `main`、PR 合并状态、#48 关联及合并后的 Actions。合入不等于正式发布、安装或注销，均不自动执行。
