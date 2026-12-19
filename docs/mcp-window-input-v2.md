# Yomori 窗口输入 v2：租约内点击、落点反馈和输入后取帧

## 基线与范围

基线 `5da811c`。仅改 Yomori 主控、Rust 会话代理、测试与协议文档。调用方负责定位、移动后复核和业务结果判断。回执不代表目标程序已响应。不改通道级 `yomori_input`、激活窗口的指针点击、用户现有权限或旧按放语义。

## 对外接口与数据流

1. 在 `yomori_window_input` 增加 `action: capabilities`，按 `channel_id`、`session_generation` 查询当前连接，免租约且不发送输入。返回 `window_input_version`、`atomic_click`、`pointer_feedback`、`input_frame_sync`、`max_hold_ms` 和支持的取帧路径。旧代理缺扩展时仅声明实际能力，不支持的动作在派发前拒绝。不能在响应丢失后降级重试。
2. `acquire → move → 复核新帧 → click → 输入后取帧 → close`。新点击只合并按下、计时、松开，不自动获取或关闭租约。示例使用复核得到的最新控制帧：

```json
{"channel_id":"<id>","session_generation":"<generation>","action":"click","button":"left","x":305,"y":503,"hold_ms":60,"lease_id":"<lease>","window_binding":"<binding>","frame_seq":123}
```

3. `hold_ms` 仅用于 click，整数 1–1000，省略为 60；左、右、中键。拒绝无关字段、重复字段、错误类型、越界坐标、过期观察、只读帧、代次不符、忙碌、已有按住输入和租约余量不足。沿用 5 秒租约，不自动续租。反馈 `requested_position`、`actual_position` 为客户区物理像素 `[x,y]`；`position_verified` 仅表示采样时匹配。读不到返回 null 和 false，不猜测游戏锁鼠或人为移动的原因。move 报告派发后实测点；click 在按下前复核，偏移时拒绝且不自动移动；松开后另报采样，不因采样失败重复点击。
4. 输入回执包含当前连接内单调的 `input_sequence`，以及适用的 `pressed_at_us`、`released_at_us`、`hold_us`。记录代理本地注入调用返回时刻，非主控网络时间或游戏处理时间。另给出精确的 `released_at_100ns` 和时钟标识，避免微秒截断引入边界误判。
5. 窗口控制流 `yomori_frames` 的 `acquire` 和直连窗口控制 PNG 请求增加可选 `after_input_sequence`，由主控按当前连接、租约、窗口和源流关联最近成功释放的输入，转为精确时间下界。流请求保留现有 `after_seq` 游标。只交付 `source_100ns > released_at_100ns` 的帧；无新帧按原请求预算超时，不回退缓存。释放后连续取两帧可复用同一输入号，每次另检查源序号递增。未携带约束保持原行为；旧 CPU 截图、只读生产者、桌面帧、不具备同一时钟的路径明确拒绝该参数，不宣传已同步。采集时间晚于释放不证明应用已处理输入。

## 源码接入与并发

- `winui3/src/Yomori.App/Services/YomoriMcpServer.cs`：同步工具 schema、`WindowInputArgs`、`WindowInputAsync` 和结构化成功/错误响应，保留 `leaseId`、`sessionGeneration`、`delivery` 和 `cleanupConfirmed`。`AgentProtocol.cs` 中 `McpCallFrame.HoldMs` 已序列化为 `holdMs`，复用它；扩展 `McpReplyFrame`、编解码及 Rust `winui3/agent-rs/src/proto.rs` 的可选字段，无扩展不发新字段。`AgentSessionServer.WindowInputAsync` 复用连接门、停止代次和现有不确定投递清理；能力、输入号和时间下界随连接失效。旧主控严格比较 `window_input_v1`，保留探测的 `data` 字符串，用独立可选字段传能力，不直接替换为 v2 字符串。旧端交叉测试若拒绝扩展，改用独立 v2 探测操作。
- `window_capture.rs` 的 `pointer/check_point/hit` 延用物理 DPI、前台、客户区、遮挡、窗口身份校验；在同一 DPI 上下文用 `GetCursorPos` 回读，屏幕坐标减已复核的客户区原点，处理负屏幕原点和溢出。`desktop.rs::window_pointer` 的旧 Down 会附带移动；新 click 在验证指针后单发按下，不复用窗口激活的 `click_once`。操作系统焦点无法绝对锁定，按下后失焦仍必须尝试松开。
- `window_input.rs::InputState` / `HeldInputs` 维护唯一在途点击，按下成功即登记持键、操作号和截止时间。`session.rs` 在按下前准备可唤醒的本地计时机制，计时失败不得先按下。计时不持输入锁、不阻塞桌面线程/收包/心跳，不依赖主控再发请求或 100 ms 看门狗轮询。计时到、stop、close、租约到期、断线、失焦、任务接管竞争时在同一锁内按租约及操作号核验释放所有权；旧定时器不得松开新租约。只在释放确认后返回完整成功，提前中断标明实际时长和中断；失败进入既有清理重试并阻止新输入。下发后超时、回复丢失、异常释放未确认均标记结果不确定，禁止重放。核算排队、保持、回执总预算，避免现有 2 秒排队 + 1 秒保持撞上主控 3 秒超时。代理进程被强制结束不承诺定时释放。
- `frame_export.rs::ticks` 与 `frame_clock.rs::Candidate::new` 已使用统一 100 ns QPC/WGC 时间；`window_gpu.rs`、`window_gpu_v2.rs` 在复制前按请求开始与释放时间较大者过滤。`YomoriMcpServer.Frames.cs` 的 `CaptureSourceAsync`、`ReadFrameAsync`、`ConfirmAsync` 及 `FrameReplyValidation.cs` 在交付、确认时复查源时间和代次，错误时归还资源，不推进有效输入观察。`WindowFrameOpen.cs`、相关工具 schema 和帧管道入口同步核对参数。严格区分 `sourceSeq`、输入观察 `frameSeq`、`input_sequence` 和 Unix `capturedAtMs`，不改变现有共享纹理/槽 ABI。

本地只做静态检查、协议样例解析、差异检查和无需编译的验证。WinUI、Rust 及所有需要编译的测试统一走 GitHub Actions。直接推送 main 后按提交 SHA 核对编译与测试结论，不将推送成功视为验证通过。

## 验收与交付

1. Rust 可控时钟和模拟输入测试：1/60/1000 ms、越界、锁鼠偏移、按下失败、松开失败重试、持有中 stop/close/断线、客户端退出、重连后旧定时器、释放边界前/等于/后的源帧。断言不重复按下、无重复成功释放、无跨租约误松。记录实际时长和调度偏差，不承诺硬实时。
2. `winui3/tests/AgentWindowChecks` 验证新旧主控与代理协商、严格参数、代次更新、回执缺失及超时不重发；MCP HTTP 验证工具发现、授权和错误结构；WinUI x64、Rust 代理编译及关联回归，核实 CI 编译的实际代理版本。
3. 隔离测试窗口验证不同 DPI、窗口移动、双屏原点、遮挡、失焦、静止画面超时、新帧时间和实际按放事件。实机验证需配套新版主控和代理，重连后重查能力、重新取帧和申请租约。未经另行授权不覆盖安装、不重连现有通道、不操作游戏；不能实测的项目明确标注。
4. 同步 `winui3/docs/window-mcp.md`、`shared-frames.md`、`agent-protocol.md` 及 `winui3/CHANGELOG.md`。完成后直连拉取核对最新 `origin/main`，检查暂存范围、祖先关系及差异，仅快进推送本次改动到 `AITNR/Yomori:main`，不开 PR、不强推、不发布。核对远端 SHA 和对应 Actions 运行。
