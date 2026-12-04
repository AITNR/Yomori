# Yomori mstscax 纹理模式移植计划

## 0. 执行台账

| 阶段 | 交付 | 状态 |
| --- | --- | --- |
| P1 | 第四个连接值、配置回读、连接路由和状态文案 | 已实现：`ClientModes.MstscaxCapture` + `UsesMstscax` / `IsCaptureTexture`；连接、批量执行、断开、锁定、静音按「ActiveX 家族」路由，呈现判断仍区分原生/纹理；冒烟 13/13 覆盖归一化与配置往返 |
| P2 | 独立宿主窗口、DWM cloak、捕获句柄和退出回收 | **结构已改，仍未完成（待真机验证）**：2026-12-05 起 `MstscaxSurface` 改为两层窗口 —— 外层普通 `STATIC` 顶层容器（cloak 与 WGC 捕获目标）+ 内部 ATL 子宿主 `WS_CHILD \| WS_VISIBLE`（OLE 就地激活与控件挂载点）；句柄按职责拆为 `CaptureHwnd`（容器）/ `HostHwnd`（ATL 子宿主）/ `ControlHwnd`（控件）/ `RootHwnd`（根窗口）；cloak 在 `ShowWindow` 之前完成，失败即销毁并返回失败，显示后再回读 `DWMWA_CLOAKED` 兜底。用户已确认集成版连接有画面。修订版的连续出帧、重连和跨 DPI 仍待复测。 |
| P3 | WGC GPU 画面、WinUI 布局及视图交接 | 已实现：`MstscaxCaptureSession` 走 `CreateForWindow` + `Direct3D11CaptureFramePool` + 同设备合成交换链，帧只经 `CopyResource`（无 CPU 回读/编码）；`MstscaxCaptureView` 用 `Viewbox(Uniform)+SwapChainPanel`；页面与多画面格各自 Attach/Detach，切页先解绑旧视图 |
| P4 | 主画面输入、锁定、认证和重连流程 | 用户实测初版有画面，键鼠无响应。修订版键盘走 `SendKeys`，鼠标优先投递到 `IHWindowClass`。纹理模式锁定只切换输入闸门。键鼠与锁定体验待真机复测，见 §0.2。 |
| P5 | 编译、冒烟、真实会话回归 | 2026-12-05 修订版的主程序与 .NET 会话代理 x64 Release 构建均为 0 错误。`RunnerMemoryChecks` 13/13、`DiagnosticChecks` 9/9 通过。修订版的远端输入、白闪和显存回归待实测。 |

每阶段完成后更新本表，写明证据及待验项。工作基线 `4cc699c`。执行使用 DeepSeek-v4-Flash 子代理，代码留在本地工作树供审阅。

## 0.1 实现文件（2026-12-04）

新增：

- `winui3/src/Yomori.App/Services/MstscaxCaptureSession.cs`：WGC → D3D11 → SwapChainPanel 的捕获/呈现管道（一路一源一活动视图）。
- `winui3/src/Yomori.App/Views/MstscaxCaptureView.xaml(.cs)`：纹理画面视图 + 指针/键盘转发（锁定与未挂通道时为空操作）。

修改：

- `Models/RdpModels.cs`：`mstscax_capture` 值、下拉项、`Normalize`、`UsesMstscax`、`IsCaptureTexture`、`Label`。
- `Services/MstscaxSurface.cs`：`MstscaxPresentation` 形态、纹理模式「STATIC 外层容器 + ATL 子宿主」两层结构、`CaptureHwnd/RootHwnd/IsCloaked`、纹理模式跳过布局/隐藏/父窗口刷新、定向输入 `SendPointer/SendKey/SendText`。
- `Services/IMstscaxSurface.cs`、`Services/RemoteMstscaxSurface.cs`：捕获句柄、呈现形态、输入指令透传；宿主启动加 `--capture`。
- `Services/MstscaxHostIpc.cs`：`ready` 增加 `captureHwnd/presentation`，`Command` 增加 `pointer/key/text` 字段。
- `Services/RdpHostMain.cs`：`--capture` 分流、隐身宿主创建与失败中止、纹理模式直接连接、定向输入消息投递。
- `ViewModels/MainViewModel.cs`：`IsMstscaxCaptureMode/UsesMstscaxMode`、路由改按家族、捕获会话注册表（`GetOrCreateCaptureSession` / `DisposeCaptureSession`）、承载形态切换重建、捕获模式不参与 `SetMstscaxBounds`。
- `Views/RdpChannelPage.xaml(.cs)`、`Views/RdpSurfaceCell.xaml(.cs)`、`Views/RdpMultiViewPage.xaml.cs`：纹理视图接入、模式互斥、切页/换格解绑、全屏入口在纹理模式下停用。
- `Views/ChannelsPage.xaml.cs`、`Views/SettingsPage.xaml.cs`：文案按家族判断、切换连接方式写日志。
- `winui3/tests/RunnerMemoryChecks/Program.cs`：新增第四值归一化/路由/配置往返断言。

## 0.2 真实会话反馈与复测（2026-12-05）

用户确认集成版已有远程画面，反馈键鼠无响应、连接和解锁时偶发白闪、显存约翻倍。

1. 键盘改用 ActiveX `SendKeys`，鼠标优先送至本会话控件内的 `IHWindowClass`。复测单画面及多画面主格的键盘、左右键、拖动、滚轮、失焦松键，验证缩略格保持只读。鼠标投递成功只表示消息进入窗口队列。IME 和文本仍待测。
2. 源控件使用黑色背景刷，连接后才启动捕获，合成交换链在首帧呈现后挂到面板。锁定只切换输入闸门，纹理模式解锁跳过原生焦点预热。复测初连、重连及连续锁定/解锁时的画面。
3. 切页、换源和断开时释放待呈现帧、WGC 与 D3D 资源。保留两个 WGC 池缓冲和两个交换链缓冲，1080p 每路的四张 BGRA 表面约 31.6 MiB，另有 ActiveX、DWM 与驱动开销。用同一分辨率比较单路和四路，连续切页后观察显存是否回落及是否累积。实际降幅待测。
4. 认证交互、最小化恢复、跨 DPI 和不同设备上的 cloak 兼容性仍待复测。

## 0.3 纹理模式窗口结构（2026-12-05 修正）

参考 demo 的有效结构是「普通顶层容器 + 内部 ATL 子窗口」，不是把 `AtlAxWin` 直接做成顶层窗口。
现在的职责划分：

| 层 | 类 / 样式 | 职责 | 对应属性 |
| --- | --- | --- | --- |
| 外层容器 | `STATIC`，`WS_POPUP \| WS_CLIPCHILDREN`，`WS_EX_TOOLWINDOW \| WS_EX_NOACTIVATE`，建时不带 `WS_VISIBLE` | 摆到有效显示器区域、DWM cloak、`ShowWindow`、WGC `CreateForWindow` 的捕获目标 | `CaptureHwnd` / `RootHwnd` |
| ATL 子宿主 | `AtlAxWin`，`WS_CHILD \| WS_VISIBLE` | OLE 就地激活、`AtlAxGetControl` / `AtlAxCreateControlEx` / `AtlAxAttachControl`、`EnableWindow` 兜底 | `HostHwnd` |
| 控件 | `ATL:...` | 画面与定向输入（`PostMessage`） | `ControlHwnd` |

创建顺序：容器隐藏创建 → 摆位 → 建 ATL 子宿主并完成控件激活 → `DWMWA_CLOAK` 并回读 →
`ShowWindow(SW_SHOWNOACTIVATE)` → 显示后再回读 `DWMWA_CLOAKED` 兜底。任何一次 cloak 校验失败都
在窗口可见之前（或立即）销毁整层并返回失败，绝不让源窗口出现在桌面上。
`Dispose` 销毁根窗口（纹理模式即容器，ATL 子宿主随父销毁）。
原生 `ChildWindow` 形态完全没走这条路径：仍是「建窗即 `WS_CHILD` + `WS_EX_LAYERED`」的原有行为。

## 1. 目标及用户验证

新增第四种模式「内嵌远程桌面控件（mstscax 纹理）」；配置建议使用 `mstscax_capture`。源宿主无边框，从连接开始保持稳定的父子关系，不占任务栏，正常显示期间由 DWM cloak 保持不可见。WinUI 以纹理显示远端画面，可在其上放置原有 XAML 控件。

用户已在真实 RDP 会话播放视频，确认源窗口在 `DWMWA_CLOAK` 后消失，预览里的视频继续播放。独立探针在本机还验证到 cloak 下 WGC 连续捕获。这是单机验证，集成后的凭据交互、输入、跨屏、换主和多路稳定性分别验收。

## 2. 配置与连接路由

- 在 `Models/RdpModels.cs` 的 `ClientModes` 中定义新值，校验 `Normalize`、配置序列化和设置选择完整往返。现有 `mstsc`、`embedded`、`mstscax` 保留原有值和行为。
- 对照 `SettingsPage`、`MainViewModel`、`ChannelsPage`、`RdpChannelPage`、`RdpMultiViewPage`、`RdpSurfaceCell` 的分支，明确区分使用 ActiveX 协议栈、使用原生子窗口呈现和使用纹理呈现。核对连接、状态、批量连接、断开、重连、模式切换及无通道入口。
- 捕获模式创建失败时显示该通道的原因和重试入口。避免隐式启动其他客户端或把源宿主露出来。

## 3. ActiveX 独立宿主

- 从 `RemoteMstscaxSurface` 经现有每通道宿主参数和控制管道显式传入呈现类型；干净启动创建无边框顶层宿主并让原 ATL 控件铺满客户区。捕获模式跳过主窗口子窗口挂载、原生 HWND 跟随布局、常规显隐和全屏重设父窗口。
- 在宿主内对顶层 HWND 设 `DWMWA_CLOAK`，检查返回值，可用 `DWMWA_CLOAKED` 验证。保持宿主可供合成且位于有效显示器区域，禁止用 `SW_HIDE`、最小化或移屏外模拟正常状态。创建过程须避免在桌面闪出源窗口。
- `ready` 上报用于捕获的顶层 HWND，保留控件 HWND 和原有语义。用会话实例校验句柄及消息归属。保留一进程一路和原来的故障隔离。断开、取消、宿主异常及主控退出一并释放窗口、控制管道和捕获资源。

## 4. WGC 画面接入

- 主控用 `CreateForWindow` 捕获专用顶层 HWND，使用 D3D11 帧池及同设备 GPU 交换链。评估复用 `RdpD3DRenderer` 的设备、交换链绑定及尺寸处理，也可用小型独立渲染器隔离 FreeRDP 路径。正常出帧不得经 CPU 像素回读、图片编码或管道传图。
- 按物理像素计算客户区边界，尺寸变化时释放当前帧再重建缓冲，夹取有效区域后保持等比显示。考虑 WGC 可用性、设备丢失、源关闭和授权限制。捕获边框选项按 SDK 投影和系统授权探测，避免抬高其他模式的最低运行版本。
- 每路一个源及一个活动视图。切页、弹出和收回先解除旧视图，再绑定新视图，重复绑定短路，离开视图后停止捕获或呈现并保留连接。所有 XAML 和面板绑定均回 DispatcherQueue，退出时解除订阅和交换链。检查四路、主画面切换、动画、弹出、缩放和跨 DPI。

## 5. 输入与连接体验

- 先沿用现有连接参数及凭据流程。针对需要认证界面的情况验证受支持的显式认证入口，确认凭据对话框看得见、能取消，连接参数不进入日志。
- Hidden HWND 不接受用户直接操作。验证宿主端可定向使用的鼠标和键盘路径，以已有管道承载控件指令，使用当前有效内容矩形映射坐标。避免把全局 `SendInput` 当作隐藏宿主的定向输入。验证焦点、鼠标抓取、松键、车轮、组合键和断线重连；IME 需按实测记录覆盖情况。
- 复用主画面、用户输入锁及布局锁的语义，缩略格只读。未验证的输入能力必须如实注明，不能把只能看的构建报成完整连接方式。

## 6. 验收

- 配置可选、可持久化，旧三模式完成回归。自动化覆盖归一化、连接路由、宿主模式与生命周期等有区分度的行为。
- 真机实测远端播放连续变化的视频。源窗口连接后不可见、无任务栏项、无启动闪现，WinUI 画面持续变化。以远端内容变化验证，帧数只作辅助。再测键鼠、认证、遮挡、最小化与恢复、跨 DPI、四路布局、断线重连及退出。
- 编译优先走可用的 GitHub Actions；若验证本地未提交改动必须发布分支，则先在本机按 `Platform=x64` 编译并跑已有冒烟，将云端验证据实记为待执行。下载使用本机 7897 代理。报告构建、冒烟和真机验证各自覆盖的范围。
