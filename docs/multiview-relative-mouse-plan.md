# 多画面与全屏相对鼠标模式（3D 视角锁定）技术方案

## 1. 背景与范围

### 问题现状
Yomori 多画面、单通道页、弹出独立窗与全屏窗目前共有三条远程画面控制路径：
- FreeRDP 内嵌 / `direct_gpu` 显存直传：[`RdpView.xaml.cs`](../winui3/src/Yomori.App/Views/RdpView.xaml.cs) → `freerdp_input_send_mouse_event`（绝对桌面坐标）。
- `mstscax` 纹理模式：[`MstscaxCaptureView.xaml.cs`](../winui3/src/Yomori.App/Views/MstscaxCaptureView.xaml.cs) → [`MstscaxSurface.cs`](../winui3/src/Yomori.App/Services/MstscaxSurface.cs) `PostMessageW(WM_MOUSEMOVE, x, y)`（绝对像素坐标）。
- `mstscax` 原生宿主模式：由 Windows ActiveX RDP 控件直接处理绝对坐标。

由于 Windows 原生 RDP 服务端（`termsrv`）对标准桌面会话不原生支持 `FASTPATH_INPUT_EVENT_MOUSEREL`，在人工操作 3D 锁光标或消费原始鼠标增量的游戏时，绝对坐标映射会导致光标撞边无法继续转向、或点击时触发视角跳变。

### 设计思路（借鉴远程桌面 Raw Input 相对鼠标模式，基于 Yomori 会话代理实现）
- **绕开 RDP 协议限制，统一走 Rust 会话代理**：利用已运行在目标副会话交互桌面的 `yomori-agent`（`3.2.20+`），新增极轻量的**单向无回执流帧 `rel_mouse`**，直接通过 Win32 `SendInput(MOUSEEVENTF_MOVE)`（不带 `MOUSEEVENTF_ABSOLUTE`）与无坐标按键/滚轮事件注入，一套机制同时覆盖 FreeRDP、`direct_gpu`、`mstscax_capture` 与原生 `mstscax` 全部模式。
- **不改写 WinUI 主窗口 `WndProc`**：使用独立隐藏的 Win32 消息窗（`HWND_MESSAGE`）注册 `RegisterRawInputDevices(RIDEV_INPUTSINK)` 接收 `WM_INPUT` 硬件原始增量；搭配 `WH_MOUSE_LL` 低级鼠标钩子抑制本机光标移动与点击穿透、抓取按键与滚轮；搭配 `ClipCursor` 与受控计数的 `ShowCursor(false)` 锁定并隐藏本地光标。
- **不与 MCP `mcp_call("move_relative")` 混用**：MCP 侧面向 AI 离散调用（请求-响应、`PendingMcp` 等待回执、分段延时），而多画面人手控制需要 120–250Hz 零 RTT 拖影的连续流，因此使用独立 `rel_mouse` 单向帧 + 主控端微批合并（Coalescer）+ 后台线程发送，绝不阻塞 UI 线程与钩子回调。

### 本次范围
- Rust 会话代理（[`winui3/agent-rs/`](../winui3/agent-rs/)，同属 `3.2.20`）：新增 `rel_mouse` 帧解析、`build_relative_stream_inputs` / `inject_relative_stream` 注入、断线时自动释放未抬起按键，补齐单元测试与协议契约测试。
- C# 协议、合并器与 Win32 采集控制器（[`winui3/src/Yomori.App/Services/`](../winui3/src/Yomori.App/Services/)）：新增 `RelMouseFrame`、`AgentSessionServer.SendRelativeMouse`、`RelativeMouseCoalescer`（纯 BCL，含 Raw Input / `MSLLHOOKSTRUCT` 结构解析与测试）、`RelativeMouseController`（全局单例，管理 Raw Input、`WH_MOUSE_LL`、退出快捷键 `LowLevelKeyboardHook`、`ClipCursor`、后台合并发送与 150ms 安全看门狗）。
- 多画面 / 单通道 / 弹出窗 / 全屏窗 UI 接入（[`winui3/src/Yomori.App/Views/`](../winui3/src/Yomori.App/Views/)）：在 `RdpSurfaceCell` 顶条增加「相对鼠标」按钮（缩略格紧凑顶条自动隐藏）、支持 `F9` 切换及 `Ctrl+Alt` 紧急退出、并在失焦 / 锁定 / 切格 / 离开页面 / 断连 / 弹窗打开时无条件退出并释放远端按键。
- 回归校验与文档：在 `AgentWindowChecks` 补充协议、合并器、Win32 结构体 ABI 与发送门控测试，同步更新 `CHANGELOG.md`。
- 非范围：不修改 FreeRDP 原生桥接 `Yomori.RdpNative`，不在本机执行任何编译或需编译测试（全部交由 GitHub Actions）。

---

## 2. 现有文件与函数接入点

| 模块 | 文件 | 接入点 | 改动说明 |
| --- | --- | --- | --- |
| Rust 协议 | `winui3/agent-rs/src/proto.rs` | `Frame::RelMouse`、`Frame::id`、`window_mcp_wire_contract` | 新增 `rel_mouse` 紧凑单向帧与往返测试 |
| Rust 桌面注入 | `winui3/agent-rs/src/desktop.rs` | `build_relative_stream_inputs`、`inject_relative_stream`、`desktop::tests` | 纯相对位移 + 左右中/侧键 + 滚轮 + `releaseAll` 批量 `SendInput` 及单元测试 |
| Rust 会话读循环 | `winui3/agent-rs/src/session.rs` | `read_loop` | 读线程直接分发 `Frame::RelMouse`（遵守 `blocks_legacy()`），追踪 `rel_buttons_held` 并在断线退出时自动释放 |
| C# 协议与发送 | `winui3/src/Yomori.App/Services/AgentProtocol.cs`、`AgentSessionServer.cs` | `RelMouseFrame`、`SendRelativeMouse` | 序列化/反序列化 `rel_mouse`，门控 Rust `>= 3.2.20` 并夹紧位移/滚轮幅值 |
| 纯 BCL 合并与结构体解析 | `winui3/src/Yomori.App/Services/RelativeMouseCoalescer.cs` | `RelativeMouseCoalescer`、`RelativeMouseNativeLayout` | 合并高频移动/滚轮并保持移动先于点击顺序；提供 x64 精确 `RAWINPUTHEADER`/`RAWMOUSE`/`MSLLHOOKSTRUCT` 解析 |
| Win32 采集控制器 | `winui3/src/Yomori.App/Services/RelativeMouseController.cs` | `RelativeMouseController.Instance` | 管理 `HWND_MESSAGE` `WM_INPUT`、`WH_MOUSE_LL`、`ClipCursor`、`ShowCursor`、退出键盘钩子、4ms 后台发送与 150ms 安全看门狗 |
| ViewModel 辅助 | `winui3/src/Yomori.App/ViewModels/MainViewModel.cs` | `TryGetAgentServer`、`IsChannelConnectedForSurface` | 无副作用按 `channelId` 查询现有在线代理与画面连接状态 |
| 画面格顶条与视图 | `RdpSurfaceCell.xaml(.cs)`、`RdpView.xaml.cs`、`MstscaxCaptureView.xaml.cs` | `RelativeMouseButton`、`F9` 热键、锁定/解绑清理 | 顶条显式开关按钮、状态强调与 `F9` 切换，缩略格自动隐藏，锁输入/解绑自动退出 |
| 全屏 / 独立窗 / 主窗 | `RdpFullScreenCoordinator.cs`、`MstscaxFullScreenCoordinator.cs`、`MstscaxCaptureWindow.cs`、`RdpChannelWindow.cs`、`RdpMultiViewPage.xaml.cs`、`RdpChannelPage.xaml.cs`、`MainWindow.xaml.cs` | `F9` 切换与离场/失焦/关闭收口 | 全屏和独立窗内可直接 `F9` 切换，离开页面、切全屏或关窗自动解锁光标 |
| 回归测试与日志 | `AgentWindowChecks.csproj`、`AgentWindowChecks/Program.cs`、`winui3/CHANGELOG.md` | 新增断言与 `### 远程画面与显存直传` 条目 | 覆盖帧往返、版本门控、合并器、Win32 结构体 ABI 及测试版更新说明 |

---

## 3. 关键逻辑与数据流

### 3.1 实时数据流
```text
物理鼠标移动 / 按键 / 滚轮（仅当前台窗口 == targetWindowHwnd）
  ├─ WM_INPUT (HWND_MESSAGE + RIDEV_INPUTSINK) ──▶ RelativeMouseNativeLayout.TryParseRawMouse
  │     └─ RelativeMouseCoalescer.AddMove(dx, dy)（高频增量合并，零分配）
  ├─ WH_MOUSE_LL ──▶ 吞掉本机 WM_MOUSEMOVE / 按键 / 滚轮（防止光标飘移和点击穿透）
  │     └─ RelativeMouseCoalescer.RecordButton / AddWheel（移动先于点击保序）
  └─ 后台发送线程（4ms 合并拍 / 按键事件立即唤醒）
        └─ AgentSessionServer.SendRelativeMouse (RelMouseFrame，无回执，省略 0 字段)
              └─ TCP NDJSON -> Rust agent session.rs read_loop
                    ├─ 检查 window_input.blocks_legacy()（不与窗口输入租约冲突）
                    ├─ 更新 rel_buttons_held 位图
                    └─ desktop::inject_relative_stream -> SendInput(MOUSE_MOVE / 按键 / 滚轮) + notify_input_activity()
```

### 3.2 `rel_mouse` 帧格式与幅值边界
```json
{"type":"rel_mouse","id":"","dx":18,"dy":-7,"down":1,"up":0,"wheel":0,"releaseAll":false}
```
（值为 0 / false 的字段在发送时省略，纯移动帧仅约 40 字节）
- `dx` / `dy`：有符号整数，主控和代理双端夹紧至 `[-10000, 10000]`，防止恶意或异常高回报率数据阻塞输入线程。
- `wheel`：有符号整数（Win32 滚轮单位，1 格 = 120），双端夹紧至 `[-2880, 2880]`（`±24` 格）。
- `down` / `up`：5 位按键位图（`1=Left`, `2=Right`, `4=Middle`, `8=X1`, `16=X2`）；代理侧按位发送不带 `MOUSE_ABS_DESK` 的纯按键事件，绝不触发绝对坐标光标回跳。
- `releaseAll`：`true` 时代理侧无条件释放全部 5 个鼠标键并清零 `rel_buttons_held`。

### 3.3 退出机制与防卡死状态机
进入相对鼠标模式前：先释放当前画面旧绝对路径残留的按下键（`ReleaseStuckButtons` / `ReleaseRemoteInput`），将光标定位至目标画面中心，再依次安装 `WM_INPUT` 注册、`WH_MOUSE_LL`、退出检测 `LowLevelKeyboardHook`、`ClipCursor`、`ShowCursor(false)` 与 150ms 看门狗。

以下**任意事件**均会立即无条件执行完整退出（先摘全部钩子 → 注销 Raw Input → `ClipCursor(NULL)` → 按精确计数恢复 `ShowCursor(true)` → 投递 `releaseAll: true` 释放远端鼠标键 → 刷新 UI 按钮与状态）：
1. 按 **`F9`**（单键切换退出，同时吞掉本次 `F9` 不传给游戏）；
2. 同时按下 **`Ctrl + Alt`**（经典虚拟机/远程桌面紧急释放组合键）；
3. 按 **`F11`**（退出相对鼠标并放行 `F11` 让全屏切换正常生效）；
4. 目标窗口失去前台焦点（`Alt+Tab`、`Win` 键、UAC 弹窗等，由事件路径 + 150ms 看门狗双保险检测）；
5. 通道断开、代理掉线、启用手动输入锁或缩略格布局锁、打开应用内模态弹窗（`MstscaxVisibilityGate.IsSuspended`）、切换页面或关闭窗口；
6. 若主控异常崩溃断连，Rust 代理在 `read_loop` 结束时检测到 `rel_buttons_held != 0` 自动补发 `MOUSE_*_UP` 释放远端残留按键。

---

## 4. 边界与异常处理

1. **所有 WinUI `catch` 路由合规**：`winui3/src/Yomori.App/` 中新增的每一个 `catch` 块均直接调用 `FailureLog.Write(...)`，满足 `Test-WinUiLogCoverage.ps1 -Check` 的直接覆盖检查，不引入未审阅 `catch`。
2. **钩子防重入与防 GC 回收**：`WH_MOUSE_LL` 回调委托及 `HWND_MESSAGE` `WndProc` 委托均固定在静态或持久字段中；若 `UnhookWindowsHookEx` 失败，采用与 `LowLevelKeyboardHook.cs` 相同的 `GCHandle.Alloc` 保活降级策略。
3. **过滤注入与绝对事件**：`WM_INPUT` 仅接受 `RIM_TYPEMOUSE` 且 `(usFlags & MOUSE_MOVE_ABSOLUTE) == 0` 的真实相对硬件增量；`WH_MOUSE_LL` 跳过带 `LLMHF_INJECTED | LLMHF_LOWER_IL_INJECTED` 标志的合成事件。
4. **旧代理友好提示**：若通道代理离线或版本 `< 3.2.20`，点击「相对鼠标」按钮或按 `F9` 不会锁定本机光标，而是记录明确的中文日志提示部署 `3.2.20+` 代理并重连。
5. **与窗口输入租约互斥**：代理侧收到 `Frame::RelMouse` 时先检查 `window_input.blocks_legacy()`，若存在活动窗口租约则忽略人工相对流，不破坏自动化租约隔离。

---

## 5. 验证方法与验收标准

### 本地非编译校验（遵守 `AGENTS.md` 禁止本地编译规定）
- 通过 Python 校验所有修改文件编码/语法基础一致性、`Cargo.toml`/`Cargo.lock`/`AgentSessionServer.cs` 版本一致、以及新增 C# 文件中所有 `catch` 块均直接调用 `FailureLog.Write`。
- 逐行审查完整 `git diff`，核对 Rust 借用/类型/测试、C# 结构体偏移/P/Invoke 签名/空安全与 XAML 命名一致。

### GitHub Actions 云端验证（提交并推送后）
- `./winui3/tools/Test-WinUiLogCoverageFixtures.ps1` 与 `./winui3/tools/Test-WinUiLogCoverage.ps1 -Check` 通过。
- `dotnet run --project winui3/tests/AgentWindowChecks/AgentWindowChecks.csproj --configuration Release` 通过（覆盖 `RelMouseFrame` 往返、`SendRelativeMouse` 版本门控、`RelativeMouseCoalescer` 保序合并与 `RelativeMouseNativeLayout` x64 ABI 校验）。
- `cargo test --locked --manifest-path winui3/agent-rs/Cargo.toml --lib desktop::tests::`、`proto::tests::window_mcp_wire_contract`、`session::tests::` 全部通过。
- WinUI 主程序与 Rust Release 代理构建打包成功。

### 验收标准
- 多画面主画面 / 单通道页顶栏显示「相对鼠标」开关按钮，缩略格自动隐藏该按钮。
- 通道代理升级至 `3.2.20` 重连后，点击按钮或按 `F9` 进入相对鼠标模式：本地光标锁定隐藏、拖动鼠标可连续无边界旋转 3D 游戏视角、左右键点击与滚轮不导致视角跳变；键盘 `WASD` 等按键正常送达远端；按 `F9`、`Ctrl+Alt` 或 `Alt+Tab` 失焦后光标立即恢复、远端无卡键。
