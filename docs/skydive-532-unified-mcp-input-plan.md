# Yomori 统一自动化输入：MCP 仅保留新版，Skydive 共用状态型执行器

状态：已确认。基线为 PR #49 `feat/48-skydive-channel` 的 `5af750845ae54ccec76522fc4250c884e8756bdd`（dev.532）。唯一同类参考为 [MARYCOMPLEX/OpenDive 固定版本](https://github.com/MARYCOMPLEX/OpenDive/tree/a5ab2084ee5e2ef029bcac5bb662a683be9431a6)。本计划取代此前保留旧 MCP 平铺键鼠调用和 Skydive 每步独立租约的建议。只改自动化输入、控制仲裁及对应指南、验证，不合入 main，不正式发布。

## 1. 用户与 Agent 只学一种键鼠调用

保留工具名 `yomori_input`，**只接受 `channel_id + target + request_id + commands`**。只有一种命令数组，一步也用数组。去掉原顶层 `action/x/y/key/...`、`channel` 自动匹配和默认选通道；不提供 `action: execute`、`input_v2`、单项简写或旧格式的隐藏执行入口。请求不匹配只返回固定 `INPUT_SCHEMA_CHANGED`、新字段清单和只读示例，不转发、不重试、不自动转换。这是有意的不兼容变更；旧客户端要刷新工具列表并更新调用。工具清单与服务端解析使用同一组命令定义与限制。

示例是 `tools/call` 的 `arguments`，不是新工具；每次新操作生成独立请求 ID。下例为文档样例，不会自动执行：

```json
{
  "channel_id": "channel-id-from-status",
  "target": {"scope":"window", "window_ref":"ref-from-window-list"},
  "request_id": "15aab416a26f493c85237204c92ff635",
  "commands": [
    {"type":"hold", "keys":["w","d"]},
    {"type":"wait", "ms":500},
    {"type":"release"}
  ]
}
```

- `yomori_status` 取得稳定通道 ID；`yomori_window` 的 `list` 返回同代次、短期 `window_ref`。指定窗口只接受该通道的有效引用；`target:{"scope":"desktop"}` 显式选择副会话整屏，禁止缺失时默认桌面。只有类型为 `window` 才允许且必须提供引用，避免两个同名进程选错。引用过期、前台或身份不明时拒绝，不自动激活、不扩大范围。窗口管理仍由 `yomori_window` 负责，执行期间其他控制者的激活、恢复、关闭也需过控制锁。
- `yomori_input` 只做调用者已明确指定的动作，不创建 RTC、不发云端任务、不开麦。`yomori_skydive` 仍是可选的自然语言委派与生命周期工具，不接受第二套低层动作；它保留独立请求头、令牌、本人授权及目标票据。`yomori_stop` 保持独立急停，不依赖正常输入队列、请求 ID 或窗口引用。读状态、画面、配置、脚本、连接等不是键鼠输入，不强制改为 `commands` 或删除既有功能。工具说明只教一条直接输入路径，区分“指定动作”和“委派目标”。
- MCP 公开每种动作只保留一个规范写法：`move`、`click`（`button/count` 表示左右中及多击）、`scroll`（`dx/dy` 为原始滚轮单位，120 为一格）、`drag`（`points`）、`press`/`hold`（`keys` 数组，`ms` 为时长）、`release`、`wait`、`text`，以及显式的 `move_relative` 视角增量。允许按轴绝对数字或 `{relative:数字}`，不得把相对光标位移当原始视角。MCP 窗口坐标按客户区物理像素，桌面按副会话物理像素；若使用缩放观察图，随观察结果提供尺寸及转换说明。不把 OpenDive 服务端的别名、控制事件、标注、`batch_seq`、`command_id`、心跳暴露成多种 MCP 写法。旧 `key/chord` 统一为 `press.keys`，`double_click` 为 `click.count=2`，`wheel.delta` 转原始单位，`type` 为 `text`；明确记录扫描码、旧参数等不能等价迁移的能力。不可默默改变或吞掉请求。

## 2. 现状与技术接入

- `winui3/src/Yomori.App/Services/YomoriMcpServer.cs` 的工具提示、`ToolDefinitions`、`DispatchToolAsync`、`InputAsync(ToolArgs)` 仍采用旧平铺输入，`_inputGate` 串行并直发 `McpCallFrame.Op`。新增 `YomoriMcpServer.Input.cs`，在通用 `ToolArgs` 反序列化前严格解析 `JsonElement`，重复键、顶层多余字段、不完整手势、非有限坐标和越界均在派发前拒绝。删除只供旧输入使用的字段、重复校验和旧分发；其他工具公用字段按实际引用保留。`YomoriMcpServer.Activation.cs::WindowToolAsync`、`WindowActivation`、`window_selection.rs` 复用现有窗口寿命、引用及进程核验，避免按进程名重新查找。核对 `tools/list`、initialize 提示、HTTP 示例、测试、客户端错误帮助及缓存刷新口径。
- `winui3/skydive-rs/src/opendive/{session,protocol,executor}.rs` 保留上游事件收取、分片聚合、服务别名、注记和结果构造。把动作公共表示与校验下沉为可由 Rust 收发器和 `winui3/agent-rs` 共同引用的纯模块，不新开第二个进程。MCP 端只验证一种外部结构并送入同一规范动作模型；Skydive 端只把上游事件翻译为该模型。两边共用同一套按住、移动、时间、释放与顺序执行实现，不复制两份手势逻辑。服务凭据留在主控，Agent 不持有模型账号。
- `Services/{ControlAction,SkyCommandGroup,BoundControlExecutor,SkydiveLive,WindowGpuCapture.Control}.cs` 改为来源授权、目标绑定、坐标转换、组调度及回执适配。`AgentProtocol.cs`、`AgentSessionServer.cs` 与 `agent-rs/src/{proto,session,window_input,sky_action,sky_scope,desktop}.rs` 新增版本化控制会话能力。主控验证新代理支持后才执行；禁止降级为旧无约束桌面动作。当前 `sky_control_v3` 的逐步 `acquire → sky_step → ReadAsync → sky_end` 不再是普通输入的必经路径。外部 HTTP 只有一种 API；内部能力协商不等同于保留旧 MCP 写法。专用配套测试窗仍保留独立挑战和 FreeRDP 验证，不走普通执行器。

## 3. 一把控制锁、一个执行者、两种生命周期

- `ChannelControlCoordinator`、`CodexObservationGuard` 按真实 Windows 会话归并通道别名，绑定控制者、目标、连接代次和停止代次；主控与代理双端校验。状态为 `空闲 → 独占 → 释放中 → 空闲/未确认`。不同副会话不共用全局操作队列；同会话只有一个自动化写入者。已有任务、F9、人工按键未松开等冲突时先拒绝，不抢占旧所有权。保持既有脚本运行时人工解锁行为，不修改用户保存的画面锁；全部输入锁优先。
- 人工 RDP 与 F9 保留原生低延迟传输，共用仲裁。自动化独占期间只拦截发往该目标的人工键鼠，用户仍能观看、输入 AI 文字、使用麦克风和点击停止；调整 `RdpEmbeddedClient.InputStarting` 在拦截前撤销会话的旧行为，不因普通误触终止 AI。显式“人工接管”、F8、总锁、断开先取消后续动作并切断授权，代理立刻释放自有按键，收到清空证据后才交还输入；释放不明继续阻断，禁止手工删未决标记。不能用界面遮罩代替代理端互斥。
- 普通 MCP **一次调用一个有界批次**，自动取得及归还独占权，不跨 HTTP 调用遗留按键，不让 Agent 学习第二套 acquire/release API。无时限 hold 必须在同一数组内配对释放；不完整时整组派发前拒绝。Skydive 在已授权的持续连接中允许跨模型消息保持到 `release`，依靠独立心跳、最大保持时限与失联清理。两者的动作状态机相同，但控制者、授权边界和持有期不同。原有 MCP 鉴权和外部委派鉴权不可混用，不得继承其他调用方的控制权。
- 为试验版设置明确边界：每组 1–64 项；普通 MCP 单次调用总计划时长至多 15 秒，单次按住及拖拽最长 6 秒；Skydive 初始普通动作预算改为每轮最多 60 次实际动作、90 秒，连续 3 组同类拒绝停止本轮自动派发并提示人工检查，不自动重发。暂停/停止/失联优先释放，不以预算耗尽为由拒绝释放；会话许可由主控续期，超过 5 秒无有效续期即由代理独立清理；显式请求的长动作仍受续期和绝对上限双重约束。预算为本次试行值，不是上游固定常量；上线前用回放验证。文本、组合键和窗口操作按来源授权；不开放 AI 系统快捷键、剪贴板代填、提权或敏感操作，不因共用执行器把 MCP 权限自动授给 AI。

## 4. 执行、观察与异常

- 代理在副会话中用独立串行队列、单调时间和可中断等待执行动作。复用 `HeldInputs` 的状态跟踪、组合键逆序释放和失败重试，状态型按住跨动作维护；受控结束必须清空。普通失焦、窗口销毁、DPI 或绑定代次变化时中断，不把旧命令投给新前台。整屏可观察前台变化，但已在队列或持有状态中的旧动作必须撤销。释放仅针对本控制者实际持有的键钮，绝不按模型任意指定释放人工输入。
- `SkydiveLive.RunAsync` 的视频、命令、停止回执分别调度；取消按 10 FPS 循环每次只取一条动作的限制。视频继续 H.264 GPU 直连，不为普通按键/移动逐步额外生成 PNG。控制流按有序组下发，持续验证原目标和命中，输入投递回执与后续帧证据分离；释放、依赖画面结果的下一组、模式/目标变化时使用同源且严格晚于相应输入的连续帧，必要时暂停等待，不把“已投递”当“应用采纳”。`yomori_input` 不依赖 Skydive 登录或实时视频开启，不能为无视频 MCP 操作伪造画面确认。
- MCP 使用 `request_id` 和请求内容、调用者/监听器代次、目标绑定做去重；同请求原样复用只查询已知结果，冲突、旧代次或未知投递不再派发。返回同一结构的有序逐项结果 `succeeded/failed/interrupted/skipped`、已投递数量、持有/释放状态及是否有后续帧证据。预检失败零派发；运行中失败取消余项并释放；未知结果不重放。上游普通可恢复错误与致命身份、权限、安全、连接及完整性错误分开处理，未知原因不能盲目继续。不承诺解决 dev.532 未分类的 `peer-stage 24`；增加脱敏错误分支及动作阶段计数，不记录原文、按键、位置、输入文本、模型回复或凭据。

## 5. 验证与交付

1. MCP 实际回环验证 `tools/list` 只暴露一个键鼠入口和一种 schema；单击与组合序列共用数组；旧 `action`、旧整格滚轮、混合格式、重复字段、伪造窗口引用和超预算全部零执行。刷新后示例能直接通过同一解析器。验证重复请求、丢失回复、断开与监听器重启不重放，普通输入不触发云端、语音及 Skydive 专用授权。
2. 同一批固定动作由 MCP 和 OpenDive 适配器分别送入共享 Rust 模拟输入端，对比顺序、时间、持键集合、取消和结果。覆盖无时长 `hold → wait 500ms → release`、W+D、Shift+W、2 秒长按、滚轮单位、按住拖拽、跨组保持与超时释放。测试 F8、接管、断线、已有人工按键、总锁、同会话别名、跨通道并发、失焦、重连和未决释放；普通 RDP/F9/脚本和独立测试窗不回退。
3. 性能用同一动作序列、分辨率及视频帧率对比调度等待、RPC 数量、额外 PNG 次数、首动作与停止延迟；验证动作可在视频帧之间调度，普通连续动作额外 PNG 为零。合成测试与真实游戏体验分开报告。
4. 更新 `winui3/docs/{window-mcp,agent-protocol,shared-frames}.md`、`winui3/tests/WindowInputProbe/{check_http.py,Skydive.md}`、工具提示、`winui3/CHANGELOG.md` 和必要的 MIT 说明。只在隔离树实施，全部编译走 GitHub Actions。核对 PR SHA、作业、同次工件、安装包版本与摘要。用户更新主控和副会话代理、重新连接，并让 MCP 客户端重新发现工具；不自动安装、重连、开麦、在线建会或操作真实副会话。真实验收由本人在独立无敏感信息的通道执行。
