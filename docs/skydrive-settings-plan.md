# #48 · 设置 → SkyDrive：共享一个账号，按窗口保存配置

状态：已确认实施。基线 `feat/48-skydive-channel@248013e`（PR #49，测试版 `2.6.6-dev.479`）。本方案替代 [原方案](skydive-channel-control-plan.md) 中的日常弹窗入口；页面按用户称呼显示「SkyDrive」，内部仍用现有 Codex / Skydive 命名。下文应用路径相对 `winui3/src/Yomori.App/`。

## 1. 用户怎么用

1. 在「设置 → SkyDrive」管理一个 Yomori 专用的 ChatGPT 账号。即使没有连接游戏，也能登录、刷新状态、注销、选默认视觉模型和编辑配置。打开设置的其他分类不启动 Codex。
2. 添加多份有名称的窗口配置，每份选择所属通道、游戏进程提示和模型（跟随默认或单独指定）。允许同一通道保存多份。可选保存一条常用指令，默认空；只有明确点「保存为常用指令」才写入本机配置，旁边提示不要填写密码等敏感信息。临时输入不覆盖模板。
3. 选中一份配置后，在同一页刷新该通道的窗口、选具体窗口、查看本地预览、编辑本轮任务，确认账号、模型和画面后点「同意共享并开始本轮」。结果和落点显示在预览区，运行时顶部固定显示目标和「立即停止」。不再弹出原配置框。多画面至多保留一个直达该设置页的快捷入口，不保留第二份表单。
4. 例如「窗口 1 · 日常」「窗口 2 · 活动」「窗口 3 · 菜单」分别记住不同模型或指令，共用一次登录。窗口 1 运行中选择窗口 2 时提示「停止窗口 1 并切换」或「取消」；确认后先停止并清理旧目标，再切换。窗口 2 不自动启动，窗口 3 不排队。该限制只约束 Yomori 的 AI 会话，不占用其他通道的正常任务。

本次迁移覆盖账号、配置、选窗、预览、任务、开始、停止和结果。仍是看图与单步动作预览，不开放自动键鼠；真正执行输入仍按原方案另行核验坐标、命中、输入互斥与释放。本次不新增外部客户端、账号池、自动登录浏览器、自动重连、全桌面截图或后台无人值守。

## 2. 账号与窗口配置分开保存

- **账号**：`Services/CodexAppServerClient.cs` 的 `Launch/StartAsync` 已指定独立且固定的 `%LOCALAPPDATA%\Yomori\Codex\home` 和 `cli_auth_credentials_store="file"`。`LoginAsync` 会先 `AccountAsync`，但现有 `Views/RdpMultiViewPage.Codex.cs` 的 `Opened` 只调用 `RefreshAsync` 枚举窗口，弹窗实例的 `_account` 和模型列表初始为空。因此按钮文案不能证明登录已过期。沿用同一目录和已验证 CLI，不搬运凭据，不要求已登录用户重新授权浏览器；不读通用 Codex 配置或其他 Windows 用户的凭据。
- **恢复流程**：首次进入该分类或手动刷新 → `StartAsync → AccountAsync`；有账号则显示脱敏标识，加载 `ModelsAsync` 并恢复选择。仅用户主动登录才允许打开浏览器。区分无账号、检查失败、登录失效、CLI 缺失或不匹配、模型列表为空；网络失败不清凭据，不误报已注销。已保存模型不可用时明确标记，不静默换模型。注销先停止本轮、调用 `LogoutAsync` 并回读确认；失败时显示待核实。保留普通配置，清空内存账号、模型清单、临时任务和画面。账号变化后不能沿用预览或授权。
- **配置**：`Models/AppConfig.cs` 增加 `skydrive` 节，包含 `default_model` 和 `profiles[]`。每份仅保存独立 `id`、`name`、`channel_id`、可空 `process_exe`、可空 `model_override` 和用户明确保存的 `instruction_template`。空模型覆盖表示继承。通道靠稳定 ID，不用显示名、画面序号或 Windows 用户名作键；同进程也能建立不同配置。通道删除、失效或改绑时不凭同名自动迁移，要求重新确认目标。配置不等于可操作窗口清单或永久授权。
- **写入与兼容**：补齐 `AppConfig.Sanitize`、`CloneWithTasks` 深拷贝、`VM.SaveConfig()` 和 `Services/ConfigManager.cs` 的读写回归。旧配置缺节与新配置都默认空，不改变用户原有设置。检查重复 ID、名称、有效 exe 文件名、模型 ID 长度和指令上限（1000 字符）。保存失败恢复原值并保留可重试的编辑草稿。明确保存的模板作为普通配置可随配置文件复制，界面提前说明。不得把登录令牌、邮箱、授权地址、截图、模型原文、临时任务、窗口引用、句柄、线程或同意状态写入配置和日志。不新增 MCP 读写或启动入口。

## 3. 页面和运行期接入

- `Views/SettingsPage.xaml` 的 `SectionNav` 增加同级「SkyDrive」和 `Section_skydrive`；`SettingsPage.xaml.cs` 的 `SectionKeys`、`SectionTitleOf`、`SectionSubtitleOf`、`ShowSection`、`Unloaded` 接入分类切换、动画与退出清理。新增 `SettingsPage.SkyDrive.cs` 管理账号卡、配置列表与编辑区、当前窗口和预览区。未连接时允许配置，只禁用需要实时窗口的操作并显示原因。未预览时折叠空图区；正在运行时停止按钮不随内容滚出。
- **快捷入口**：`Views/RdpSurfaceCell.Toolbar.cs` 的 `CodexRequested` 改为「在 SkyDrive 中打开」。`OnCodexRequested` 只带通道 ID 和分类键，经 `VM.Navigate`、`MainWindow.NavigateToCore` 进入 `SettingsPage`，沿用 `PendingInitialSection` / `ShowSection` 的分类选择逻辑。通道提示由本次导航参数传递，用后清除；若跳转取消不得影响下次打开。多份配置同属一个通道时让用户选择。删除 `DeactivateSurfaces` 对旧弹窗的关闭引用，快捷入口不预先申请授权。
- **切页后的连接**：`RdpMultiViewPage.OnNavigatedFrom → DeactivateSurfaces → RdpView.DetachClient` 解挂视图而不主动断开 client；`DirectGpuBridge.RemovePreviewConsumer → SyncConsumerControl` 在无可见消费者时令桌面预览休眠。连接存活不代表可取新帧。不要为设置页保活隐藏的桌面渲染器；沿用 `IsGpuActive`、`PreferredAdapterLuid` 和目标代次检查，按需向代理申请单窗口采集。未就绪时不采集，明确提示用户回到多画面核对连接。真机必须在桌面预览休眠后验证选窗和连续两次画面变化，再返回多画面验证原连接恢复显示；若休眠导致取帧失败，不得跳过校验或算验收通过。
- 将 `RdpMultiViewPage.Codex.cs` 里的 `LoginAsync/RefreshAsync/PreviewAsync/CaptureAsync/RunAsync` 和清理职责拆离 `ContentDialog`；由主控持有单一 `CodexSessionCoordinator`，页面只绑定状态和触发命令。替代页面静态 `_codexActive`，不把页面对象、画面格或主副位置作为授权条件。账号操作串行，异步结果带操作代次，迟到的窗口列表、位图、模型和结果不得更新新目标；WinUI 更新在 UI 线程执行。
- **选窗**：在 UI 线程通过 `ViewModels/MainViewModel.Codex.cs:CodexTargetFor(channelId)` 核对已连接本机 `direct_gpu`、在线代理、同一会话、显卡与任务冲突。`WindowGpuCapture.ListAsync` 只读窗口元数据。保存的 exe 仅用于优先展示，绝不按名称、列表位置或前台自动授权；同名窗口逐个选择并本地预览。重连、游戏重启或引用过期均重新枚举，禁止回退到其他窗口或桌面。
- **单窗口**：空闲 → 本地预览中 → 待本轮同意 → 运行中 → 停止中 → 空闲。配置和读取账户不占窗口；开始预览前原子申请现有 `CodexObservationGuard.TryObserve(SharingTarget(...))`，复用其进程内唯一 `_reading` 和同目标写入撤销，不另设互相独立的每页锁。预览用 `WindowGpuCapture.OpenAsync/ReadAsync`，确认时锁定账号、模型、任务、通道与实际窗口快照，复核目标并用 `CodexChannelSession.RunAsync` 建立新临时线程。`OpenThreadAsync` 再验账号及模型，授权后才获取和发送该窗口的新帧。切换配置不复用对话上下文；每轮结束释放登记，下轮重新预览。
- **退出与竞争**：保留 `InputStarting`、`BeginWrite` 和目标有效性检查。切换窗口、改动目标/模型、注销、离开分类、页面卸载、断线、代理换代、任务或手动输入接管时先撤销本轮、使旧回调失效，`CodexRpc.SharingRevoked` 阻止后续图片和工具写出；取消在途操作，尽力 `turn/interrupt`，等待读帧结束，解除订阅、释放采集槽和旧客户端，最后归还观察登记。停止中拒绝新启动，不自动重放。无法确认本地资源释放时保持阻断并提示。停止不能撤回已发出的内容，不把本地取消当作远端已确认。离开页面不注销账号。

## 4. 验证与验收

1. 本地做 XAML 解析、设置键和事件一致性、差异和无编译静态检查。新增配置往返、深拷贝、旧配置缺字段及保存失败回滚用例，确认日志与配置无凭据、临时任务或画面。用户可见行为同步 `winui3/CHANGELOG.md`。
2. 扩展 `winui3/tests/DiagnosticChecks/CodexChannelChecks.cs` 及对应工程引用，模拟已有登录无需浏览器、登录取消、注销失败、换号、无可用模型、两个入口同时点击、快速切窗、旧回调迟到和写入撤销。以假帧记录窗口来源：任一时刻活动窗口最多 1，未同意时出站图文为 0，B 不接收 A 的图、临时任务或上下文。所有编译及需编译测试只走 GitHub Actions，按实际 SHA、运行 ID 和作业日志验收。
3. 真机由用户授权：无通道时完成一次登录，关闭重开 Yomori 后仍能识别有效登录，三份配置各自恢复。再依次测试三个已连接窗口及同通道同名双窗，核对本地预览、切换取消、确认切换、人工接管、断线和离页。确认不会因设置页导航误断连接，无共享残留，其他通道任务不受影响。真实账号、推理和画面识别不以模拟通过代替。
