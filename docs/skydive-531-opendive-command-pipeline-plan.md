# Skydive：对齐 MARYCOMPLEX/OpenDive 的完整指令处理流程

状态：已确认。基线为 PR #49 `feat/48-skydive-channel` 的 `79ca9704b0a013ee06afd80d85dc0248b5fdde84`（dev.531，测试合并 `4e8b42690aac6cdbba41eecd795d9bfc68deadaf`）。唯一上游为 [MARYCOMPLEX/OpenDive](https://github.com/MARYCOMPLEX/OpenDive/tree/a5ab2084ee5e2ef029bcac5bb662a683be9431a6)，已直连复核其 main 仍在 `a5ab2084ee5e2ef029bcac5bb662a683be9431a6`。保留 MIT 许可、原版权、来源及适配说明。

## 1. 问题和目标

- 现场顺序为 `sky.bound-command-denied 302 → sky.header-drive 302`。`SkydiveLive.RunAsync` 此处分支在服务创建会话、视频写入收发器、收到普通目标动作之后。它不能证明服务看到了哪一帧，也没有记录是哪条动作被拒。用 dev.531 原包只调用解析器，已复现 `canvas`、`ink`、`box`、`annotations.clear`、浮点坐标、相对坐标、无坐标单击、双击等都可能得到 302；不能断言某个例子就是现场原指令。
- 这次不是给 `Only()` 补几个字段。按上游 `src/input/{protocol,executor,keymap}.rs`、`src/core/session.rs` 的命令类别、状态机、批次、UI 提示、释放和结果语义移植；替换普通目标上 Rust 与 C# 两套不同的命令聚合/解释。上游的账号池、主桌面采集和直接输入、录制、原始日志不进入 Yomori。
- 保持 #531 的官方 RTC、专用登录、H.264 同卡硬编、10 FPS、单击授权、常驻输入栏、点击开麦、暂停/F8、正常结束后继续共享。控制范围仍限明确授权的副会话和目标，协议识别不等于扩大权限。专用测试窗、外部 Agent 的独立权限、普通 MCP、日历和共享 FreeRDP 不改用宽松规则。

## 2. 数据流与职责

1. **唯一聚合器**：在 `winui3/skydive-rs/src/opendive/protocol.rs` 复用上游 `CommandAccumulator::ingest`、`ReadyCommand`、`ExecOutcome`、`CommandResult` 和 `build_command_results_json`。在 `session.rs::Stream::ingest` 记录首次分片接收时刻、会话代次、批号、原始顺序与一次性 ID。按 `command_id` 处理 `begin/delta/ready/cancelled`，兼容单条直接 `ready`、同批跨消息续传、整包多条和就绪时提供完整对象。取消未就绪草稿只撤回该项；若命令已进入队列或执行则立即撤销对应执行并校验释放。倒序、重复 ID、替换已确定动作、重复 JSON 键、越界、缺失关联信息不得悄悄接受。保留容量、时效和消息上限；遇有歧义不得制造一个新 ID 自动重试。
2. **移植执行语义**：`opendive/executor.rs` 不再只是单条布尔回执包装。移植上游 `CommandExecutor::execute`、坐标/路径/键名解析及注记、等待、结果分支，将操作系统调用替换为有类型的受限主控请求。复用上游纯解析代码，不在收发进程调用设备 API。`protocol.rs` 的宽容默认值仅用于有明确语义的输入；区分缺省值和格式错误，禁止将坏坐标变成 (0,0) 或未验证的点击。解析前检查冲突字段，允许已知无副作用的元数据，不默默丢弃未知修饰键或改变动作含义。
3. **批次与管道**：以一次上游 `accumulator.ingest` 产生的非空 ready 列表为一个执行组，不按相同 `batch_seq` 无限等待，也不把列表拆成另一套独立任务。`src/main.rs`、`opendive/session.rs` 与 `Services/SkydiveLive.cs` 同步调整内部 `D/K/B`：有界版本化消息携带组标识、原批号、逐项 ID、相对年龄及规范化语义；保留最初分片到达时间，不能靠重新序列化刷新时效。发送端以同一台机器的单调时间基准还原先后关系，包含管道等待。收发器只接受对应待决组、同序同 ID 的一次结果，核对结果数量、状态、输出和大小。按最坏情形核对当前 `K` 的 16 KiB、`D` 的 64 KiB 和队列上限；超限应在执行前失败，不能执行一半才发现回执塞不下。`I/i`、`V/f/F`、`M/m/x`、`Q/q` 不串用回执。
4. **主控与代理**：`Services/SkydiveCommands.cs` 的普通路径改为校验内部消息与关联性，`ControlAction.cs` 只负责能力、授权、模式和坐标投影，不再重复解释原始服务 JSON；专用探针保留独立严格 `Authorize`、一次性挑战及回执校验。`BoundControlExecutor.cs`、`WindowGpuCapture.Control.cs`、`AgentSessionServer.cs` 负责每步派发前验证及证据。需要新增的真实鼠标位置、按钮或组合动作通过 `AgentProtocol.cs`、`agent-rs/src/{proto,session,sky_scope,sky_action,window_input}.rs` 协商版本化监督扩展，不能复用普通桌面输入绕过检查；旧代理未声明扩展时不得派发新语义，明确提示更新并重新连接。
5. **并发与停止**：对照上游独立执行队列与媒体循环，采用单一有序执行者、单一管道读者和按消息类型/序号匹配的回执。等待、确认和动作间约 55 ms 的节奏不堵塞视频、语音、文字或撤销。UI 只在线程内更新状态；共享 `WindowGpuCapture` 的取帧、确认和输入租约必须串行，动作期间不能让普通视频帧覆盖动作证据。等待不持有输入租约。指令排队期间绑定首个可验证的目标/前台/模式/轮次；同组下一操作必须取得前一步释放后的新帧并重新核验，不能简单沿用旧帧，也不能把换前台前的命令重新标成新窗口命令。暂停、人工接管或断开取消队列和待决回执，媒体停传、关麦，恢复不重放。

## 3. 逐类对齐清单

| 上游指令（兼容 `computer.` 前缀） | 实施语义及宿主边界 |
|---|---|
| `ink/label/box/rect/line/platter/circle/arc/polyline/fill/canvas/annotations.clear` | 与上游一致作为无输入注记，不等待光标稳定、不申请租约、不计入动作预算。提取有界 `text/title` 作为本轮临时 AI 提示；只在既有顶栏状态区域展示，和发送回执/执行状态分开，不覆盖输入草稿、不执行链接、不记录原文。清除注记及时清 UI。上游仅返回注记的分支不假称已在目标应用绘制。 |
| `canvas.list/inspect` | 分别返回 `canvases: []` 和请求关键帧。与 `computer.inspect.started` 合并关键帧意图；保持 #531 编码器安全重建。 |
| `sleep/wait/confirm/confirm.cancel` | 对齐 `ms/duration_ms`、`wait.timestamp` 的 NTP 毫秒和上下限（等待 20–4000 ms，确认 0–4000 ms）；可取消。`confirm` 按上游提取 `title/message/text`，正常等待完成返回 `review: elapsed`。仅为节奏回执，不能替用户批准支付、提权、系统或其他敏感操作。 |
| `move/click/double_click/right_click/middle_click` | 支持有限数值、浮点四舍五入、`absolute/relative` 对象、按钮、次数及修饰键。无坐标点击或部分相对轴必须依赖同目标代理核实的真实光标；已知光标只在同一寿命、模式、尺寸和会话内复用，未验证则拒绝。先在视频坐标求值，再投影一次到目标物理像素；整屏由代理扣除客户区原点，逐次核对落点。多击每击计步、整组超预算不启动，每次按下及释放复查，禁止移到其他窗口后继续。右键、中键只在已协商且可验证的目标内执行。 |
| `scroll` | 支持 `dx/dy`、`delta_x/delta_y`、`scroll_x/scroll_y`、显式位置和当前位置；对照上游水平/垂直方向与原始滚轮单位，明确旧一格语义与新单位的转换，避免重复乘 120。冲突字段、超界量或不支持的轴必须失败，不能改作其他动作。 |
| `drag/hold/release` | 识别 `points`、`from/to`、字符串点、当前位置到终点、无坐标拖拽及键/按钮保持与释放。显式受限路径逐段验证。状态型按住只在同一可验证租约和既有限时内实现，能在同组安全合并的 `drag → move → release` 等按一个有界手势执行，回执逐项对应；缺少可靠释放边界或跨批无限保持则报告受限，不把保持偷换成点击。`release` 只释放本租约拥有的键钮，绝不释放用户按住的键。 |
| `press/key/keys/hotkey` | 复用上游 `key/character/keys/modifiers` 解析和键名别名，先完整解析再做本地允许列表检查；未知键、重叠修饰、系统快捷键、F8/F9 和危险组合均不注入。对 Enter 等可能提交操作的键按现有安全授权判断，不能因上游支持而默认放开。 |
| `text/type` | 与发给模型的 `input.text.append` 区分。识别目标文本动作，默认不因本次协议对齐扩大输入权限；只有既有授权和代理可验证非敏感控件、文本边界时才允许，不能验证则回明确受限结果。禁止剪贴板代填、自动确认、向主控或未授权焦点发送文字。 |
| 相对镜头 | 上游 `move` 的相对坐标以光标为基准，不等于物理鼠标增量。保留 `move_relative` 扩展、两帧稳定模式、灵敏度、反转、每轴 240/每段 24 限制和同窗口反馈。无可核实映射时拒绝，不猜测转换。 |
| `task.finish/done/stop/hangup` | 正常完成按序收尾、释放和回执，本机继续共享等待下一轮；外部任务按原生命周期结束。`stop/hangup`、F8 和撤销优先于本批第一步、已队列动作和延时，立即停传释放，不为等待回执而推迟急停。 |

## 4. 批次结果、异常与诊断

- `succeeded/failed/interrupted/skipped` 不再压成 bool。按上游在每项完成时生成成功 NTP 时间戳，失败代码及 `output` 只按对应分支出现；未知但结构合法的普通指令 `skipped`，该项不输入；`failed/interrupted` 后清理本租约按住状态，并把该执行组剩余项标为 `skipped`。按顺序仅发送一次 `computer.command.results`，不对未知投递重发。能继续的条件是目标、连接、现场及释放均仍可信。标注后接点击、失败后接点击、下一批恢复必须分别回放。
- **可恢复**：语义不支持、参数错误、策略不允许、尚无有效光标或本批预算不足且确定未注入，返回准确结果，维持正常连接；禁止绕过保护、假报成功或自动替换成其他操作。**立即中止**：身份或连接代次变化、真实目标/前台在操作中失效、总锁、敏感焦点、释放不明、停机信号、消息完整性或回执关联失效。保留 `.sky-test-pending`、`sky_abort_v2`、严格晚于释放的同源帧、5 秒单步租约、按住 1–300 ms、5 步/90 秒、不确定不重放。本地安全中止优先于发送结果。
- `SkydiveLive.cs`、`SkydiveCommands.cs`、`SkydiveVoice.cs` 和 `Views/MainWindow.SkydiveHeader.cs` 分离临时提示、动作进度、可恢复拒绝和终止状态。提示不写入任务、历史、外部 MCP 或日志；只记录固定事件名、命令类别编号、拒绝原因编号、阶段及计数。区分坐标形状、字段冲突、未授权能力、时效、模式、目标、释放、回执，不记录原文、坐标、按键、任务、账号、ID、网络地址、图像和声音。不得靠吞掉 302 获得“通过”。

## 5. 回归、验收与交付

1. 建立逐指令差分夹具，按锁定上游真实分支列出输入形状、状态、顺序、时间戳及输出。Rust 测试覆盖分片/取消/去重、多 ready、无害注记、未知命令、失败截断、严格回执关联与有界长度；使用模拟执行端，禁止调用主控键鼠。专门覆盖 #531 已复现的解析失败，并标明哪些按安全策略有意拒绝。
2. `winui3/tests/DiagnosticChecks`、`AgentWindowChecks`、`RunnerMemoryChecks`、代理 `sky_scope/sky_action/window_input` 和 CI 筛选验证真实生产路径。目标尺寸、DPI、边缘、焦点变化、真实指针与记忆位置不符、预算、超时、撤销、收尾、人工修正、语音交替、动作后帧及跨轮迟到均有反例。回放整条 `computer.commands → 执行组 → 模拟代理/零输入 → computer.command.results`，不是只测辅助函数。核实非输入提示不触发代理，切换后零新增输入，等待时媒体仍推进，失败不污染下一组，专用探针仍需挑战。
3. 更新 `winui3/third_party/opendive/NOTICE`、`winui3/docs/agent-protocol.md`、`winui3/docs/window-mcp.md`、`winui3/tests/WindowInputProbe/Skydive.md`、`winui3/CHANGELOG.md`，必要时同步隐私说明。只在 PR 隔离树改动；本地仅静态、无需编译的检查及已核验云端组件的无设备离线回放。全部编译经 GitHub Actions，核对运行、SHA、工件版本和哈希，提供同构建安装器及测试窗。保持 PR #49 开放，不合入主线、不正式发布。
4. 不自动安装、重连、开麦、采集真实副会话、发送实际指令/键鼠或再次在线建会。真实验收由本人更新后在独立无敏感内容副会话进行，核对可见提示、连续两次问答/操作、普通拒绝后可继续、F8 后无新增输入。离线回放不等于模型真实表现，也不能还原未记录的现场命令。
