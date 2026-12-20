# Yomori 全屏观察与绑定输入实施计划

## 范围

仅修改 Yomori，新增面向外部 Agent 的安全 MCP 能力：完整副会话画面观察、窗口结构检查、绑定到全屏帧凭据的原子输入，以及条件队列任务级语义和运行诊断补全。不引入外部业务规则，不自动判断未知弹窗，不绕过现有权限、输入租约、会话身份或执行审批。

不实现业务按钮猜测、登录/验证码自动处理、游戏完成判断或奖励判断；这些仍属于调用方和脚本自身回执。

## 现有接入点

- MCP 工具注册与分发：`winui3/src/Yomori.App/Services/YomoriMcpServer.cs`
- 窗口截图与帧控制：`YomoriMcpServer.Frames.cs`、`WindowFrameOpen.cs`、`AgentSessionServer.cs`
- 窗口输入 v2：`YomoriMcpServer.cs`、`AgentProtocol.cs`、`agent-rs/src/window_click.rs`、`window_input.rs`
- 当前能力协商与控制帧：`agent-rs/src/proto.rs`、`window_gpu*.rs`、`YomoriMcpServer.Frames.cs`
- 通道和代理状态：`YomoriMcpServer.ChannelAgent.cs`、`RdpChannelSession.cs`
- 条件队列和任务回执：`MainViewModel.ConditionalQueue.cs`、`ConditionalQueueJournal.cs`
- 现有协议回归：`winui3/tests/AgentWindowChecks`、`winui3/tests/RunnerMemoryChecks`

## 一、能力发现

新增只读 `yomori_access_capabilities`，返回主控版本、每个通道的连接状态、代理版本、MCP 就绪状态、全屏观察/控制、窗口检查、窗口输入和输入协议版本，以及明确限制列表。

能力字段只依据当前连接和已协商能力生成，不读取调用方文件，不暴露令牌、密码、路径或显卡内部标识。未可靠确认的能力返回 `false` 或 `unknown`，不根据版本字符串臆测。

旧 `yomori_status` 和旧窗口工具保持兼容。

## 二、全屏观察

新增 `yomori_fullscreen_observe`：

- 只接受唯一 `channel_id`，要求本机通道、代理在线、当前 generation 有效；
- 返回完整屏幕 PNG、宽高、`frame_id`、帧摘要、generation、采集时间；
- 允许 `region` 裁剪，但凭据仍绑定完整帧的 generation、来源、区域和摘要；
- 返回前台窗口和可见窗口的脱敏结构：进程名、标题、窗口引用、边界、可见/模态/可输入状态；
- 文本和按钮信息只有在 Win32/UIA 可靠读取时返回，否则为 `unknown`，不伪造；
- 默认不返回账号、令牌、命令行、文件路径和无关窗口内容；
- 一次观察生成短期帧凭据，过期、generation 变化、通道重连或来源变化后失效。

优先复用现有 GPU 控制帧/PNG 导出和 frame timing，禁止为新接口创建第二套无界缓存或绕过现有帧访问权限。观察失败返回稳定的 `CHANNEL_NOT_READY`、`FRAME_UNAVAILABLE`、`FRAME_SOURCE_UNSUPPORTED` 等错误。

## 三、绑定全屏输入

新增 `yomori_fullscreen_input`，只接受：`channel_id`、`frame_id`、`frame_digest`、`session_generation`、动作、屏幕坐标、按键参数和明确的 `confirm_input=true`。

执行流程：

1. 在 UI 线程核对通道、generation、帧凭据、摘要、有效期和屏幕边界；
2. 获取现有窗口输入租约，不移动到调用方未指定的位置；
3. 通过已有 `window_input_v2` 原子点击/按键状态机执行；
4. 回执包含 `dispatched`、`input_sequence`、实际位置校验、按下/释放时间、generation、帧 ID 和可用的 post-frame；
5. RPC 超时不自动重试，调用方通过 operation/input sequence 查询状态。

必须拒绝：裸坐标、过期帧、摘要不匹配、generation 变化、坐标越界、代理离线、租约失败、`confirm_input` 非 true、按下/释放状态不确定。错误至少包括 `FRAME_STALE`、`FRAME_DIGEST_MISMATCH`、`SESSION_GENERATION_CHANGED`、`POSITION_OUT_OF_BOUNDS`、`INPUT_CONFIRM_REQUIRED`、`INPUT_UNCERTAIN`，并返回 retryable 和建议重新观察，不重放旧坐标。

保留既有独立按下/释放接口、通道级权限、输入租约和安全清理。

## 四、窗口结构检查

新增 `yomori_window_inspect`，按 `channel_id` 加可选 `process_exe` 或 `window_ref` 查询当前可见窗口。

返回标题、类名、进程名、可见/模态/客户区边界、可输入状态和可靠可访问文本/按钮。窗口引用由 Yomori 生成，不接受裸 HWND 作为跨会话身份。无法可靠读取时返回 `unknown`，不基于窗口标题自动点击。

## 五、条件队列和回执补全

在现有 `conditional-queue-v1` 上保持兼容，继续返回 `blocker`、`blockers[]`、`task_details`、`selection_mode` 和 `skipped_task_ids`。补充任务级当前阶段、前台窗口摘要和脚本窗口摘要，但不把 `dispatched`、`accepted`、画面变化等同于业务完成。

任务级窗口信息只在当前 channel/generation 和任务事件能可靠关联时返回；否则为 `unknown`。回执继续区分未派发、已派发、未知、代理接收、脚本结束和异常结束。

## 六、权限与隐私

- 新工具沿用 MCP 只读/控制权限；全屏输入需要控制权限和显式确认；
- 不修改用户全局设置，不自动关闭 UU 修正，不自动切回主控，不自动处理未知弹窗；
- 不返回令牌、密码、命令行、完整文件路径或无关个人信息；
- 日志仅记录诊断编号、通道、操作阶段和稳定错误码；
- 旧客户端不认识新工具时继续使用现有窗口 MCP 和条件队列接口。

## 七、测试与验收

本地只做静态检查、协议 schema 解析、JSON 样例解析和差异检查；所有编译与需要编译的测试只走 GitHub Actions。

新增/补充回归：

1. 能力发现覆盖在线、离线、旧代理、未协商扩展和权限关闭；
2. 全屏帧摘要、generation、区域、过期、重连、来源变化和隐私字段；
3. 绑定输入成功、越界、旧帧、摘要错误、代次变化、租约失败、确认缺失、按压不确定和超时不重放；
4. 窗口检查能区分可靠值与 unknown，不伪造控件；
5. 条件队列旧完整模式、选中模式、任务窗口摘要、重复提交和未知回执；
6. 不启动真实游戏的受控代理协议样例；
7. `git diff --check`、MCP schema、项目独立性扫描和同 SHA GitHub Actions 构建。

实机验收仅在用户授权范围内进行：优先对已连接副会话做只读能力、完整画面、窗口检查和拒绝性输入验证；不自动点击未知弹窗，不执行游戏业务任务。

## 交付

完成后更新 MCP 文档、窗口协议说明、接入指南和 `winui3/CHANGELOG.md`，快进推送 `origin/main`，核对对应 SHA 的成功 Actions，提取并核验安装包后覆盖安装。安装前复核运行中的任务、会话和配置哈希，安装后复核版本、代理、MCP、配置哈希和实机只读结果。
