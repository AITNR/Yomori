# Yomori mstscax 通道隔离（一进程一路）实施计划书

日期：2026-11-29
适用代码：`repo/winui3/src/Yomori.App/`（net8.0-windows10.0.19041.0，Windows App SDK 1.8.260921001）

---

## 第零章 推进台账

| 批次 | 内容 | 产出 | 自测 | 入库 |
|---|---|---|---|---|
| S0 | 进程骨架 + IPC 协议 + 单通道画面 | `RdpHostMain.cs`、`MstscaxHostIpc.cs`、`IMstscaxSurface.cs`、`RemoteMstscaxSurface.cs`；`Program.cs` 分流；`MainViewModel` 工厂改接口 | 编译 0 错误；冒烟全部通过；宿主以主控窗口为父窗口（跨进程 `WS_CHILD`）嵌入成功、画面正常；宿主独立运行 264 MB / 97 线程 | `8ce8bb2` |
| S1 | 锁定 / 断开 / 状态 + 弹窗遮挡闸门 | `MstscaxVisibilityGate.cs`；`DialogHelper.ShowAsync` 挂钩；接口加 `SuspendForDialog`/`ResumeFromDialog`；`GetOrCreateMstscaxSurface` 失效实例重建 | 锁定/断开/状态实测通过；对话框遮挡实测通过 | `8ce8bb2` |
| S2 | 全屏 | 退出时同步摆回画面区（120ms 定时器只作兜底）；位置去重同时核对窗口真实矩形 | 进出全屏正常，画面不再铺满 | `8ce8bb2` |
| S3 | 多视图多路并存 | 页面离开时隐藏宿主（两个页面都补）；可见性校验（`IsWindowVisible` 兜住 overlay 搬动）；建窗先挪屏幕外再显示；连接改由指令驱动且延迟到 bounds 之后 | 两路并行画面与定位正常；黑块与重建死循环已断（宿主每通道只启动 1 次） | `8ce8bb2` |
| S4 | 按通道静音 | `ProcessAudioMute.cs`：宿主侧 `GetAudioSessionControl(Guid.Empty)` 控制自己的会话；接口 `SetLocalMuted` 走 IPC 指令；单画面页与格子按钮均补齐 | 实测通过：静一路，另一路照常出声 | `8ce8bb2` |
| S5 | 清理 / 回归 / 长跑 | **长跑验收通过**：两路并行 37 分钟，进程恒为 3、dump 无新增、宿主各启动 1 次/退出 0/Connect 失败 0；40 次内存采样私有 201→220MB、线程 81→79、句柄 1492→1523（波动非爬升）。**待做**：僵尸宿主清理、日志归一、文档定稿 | 原问题最短 1:05 必崩 → 现 37 分钟零崩溃 | — |

规则：每完成一批，先更新本表（时间、产出、自测结论、是否入库），再进入下一批。

---

## 第一章 必要条件

以下条件不满足时本方案不成立，须先行解决或调整方案。

1. **持久的 mstscax 实例只存在于通道宿主进程内。** 主控进程不得再创建 `MSRDPClient*` ActiveX 控件实例。任何残留的进程内实例都会重现本计划要解决的问题。

2. **宿主窗口必须从创建那一刻就以主控窗口为父窗口（跨进程 `WS_CHILD`），不得事后 `SetParent`。**
   实测（2026-11-29）：控件建好并连接之后再 reparent，mstscax 的渲染表面直接作废，画面整块黑屏——
   与它拒绝离开主窗口做 OLE 激活是同一类限制。带父窗口 `CreateWindowEx` 则不经历"搬家"这一步，
   控件从初始化到连接全程在同一父子关系内，与主控内嵌形态一致。
   代价：两进程并入同一输入队列，主控 UI 线程阻塞时宿主窗口的消息处理会受影响；
   **崩溃隔离不受影响**（进程依然分离，一路宿主退出只损失该路画面）。

3. **凭据不经命令行、不经 IPC 报文传递。** 宿主进程以当前登录用户身份运行，直接从凭据管理器读取（`RdpSessionService.TryLoadPassword`）。命令行与管道均可能被其他进程读取。

4. **宿主进程不加载 WinUI / XAML 运行时。** 其职责仅为「创建窗口 + 承载 ActiveX 控件 + 渲染」，与 `--rdp-agent` 同样在 `Application.Start` 之前分流，避免为纯原生工作付出数十 MB 的 XAML 运行时开销。

5. **每个通道至多一个宿主进程。** 以通道 ID 为键做单实例约束，避免重复连接同一远端账户触发服务端会话互踢。

---

## 第二章 问题定义与证据

### 2.1 现象

安装版与开发版均出现进程无响应后崩溃，四次记录如下：

| 序号 | 启动 | 崩溃 | 存活 | 当时是否全屏 | 存活时通道数 |
|---|---|---|---|---|---|
| 1 | 20:51:32 | 20:57:47 | 6m15s | 全屏中 | 2 |
| 2 | 21:10:19 | 21:15:18 | 4m58s | 已退出全屏 | 2 |
| 3 | 21:20:16 | 21:21:21 | 1m05s | 从未进入 | 2 |
| 4 | 21:31:38 | 21:35:12 | 3m34s | 从未进入 | 2 |
| 5 | 21:44:4x | 21:52:49 | 约 8m | 从未进入 | 2 |

崩溃后 WER（WerFault）挂起全部线程尝试生成转储，在本机三次均未产出文件，进程被冻结直至人工终止。此现象与转储体积无关（`DumpType` 由 2 改为 1 后仍然失败）。

### 2.2 取证方式

WER 与 CLR 内置转储均不可用：

- `WerFault` 在 `DumpType=2`（全量）与 `DumpType=1`（迷你）下均未落盘，仅挂起进程两分钟以上；
- `DOTNET_DbgEnableMiniDump=1` 同样未产出文件，说明崩溃线程不在 CLR 接管范围内。

改用自建调试器捕获（`_tools/DumpWatch`，`DebugActiveProcess` + `MiniDumpWriteDump`），在第 4、5 两次崩溃取得完整转储。

### 2.3 结论

两次转储的异常记录与实际执行流完全一致：

```
异常代码 0xC0000005，异常参数 [8, 0]     （8 = 执行访问，0 = 目标地址）
rip = 0x0    rax = 0x0                   （跳转至地址 0，空函数指针）
出错线程 不在 clrthreads 列表内            （纯原生线程，非托管）
```

栈回溯（`rsp+0x18` 起，由内向外）：

```
mstscax.dll+0x35F8D      ← 该函数自身含空指针检查（mov rcx,[rcx]; test; jz; call）
mstscax.dll+0xC8D0A
mstscax.dll+0x35F8D
mstscax.dll+0x2ADAE
mstscax.dll+0x858918
mstscax.dll+0x6ADEF8
mstscax.dll+0x2873A
gdi32.dll+0x6D30         ← BitBlt 一类的 GDI 拷贝
mstscax.dll+0x27FC4
mstscax.dll+0x27C30
...
kernel32.dll+0x2DDA7 → ntdll.dll+0xC9C6C   ← 线程启动
```

判定依据：

1. 崩溃发生在 mstscax 自身的渲染线程（栈内出现 GDI 拷贝），与主控托管代码无调用关系；
2. 两次崩溃的栈帧偏移逐项相同，属同一确定性代码路径，非随机内存破坏；
3. 第 5 次运行期间抓帧采样已停用、用户无任何操作、四分钟内仅有内存心跳，仍然崩溃——排除抓帧、排除用户操作、排除全屏编排；
4. 单通道运行 17 分钟无崩溃，进程响应正常，而双通道运行最短 1 分 05 秒即崩溃。

结论：**同一进程内并存两个 mstscax 实例是崩溃的必要条件。** 推断其内部存在进程级共享状态（全局单例、共享的合成/渲染资源），两个实例的渲染线程并发访问时进入失效分支。

### 2.4 为何选择进程隔离而非其他修法

可选的替代方案及排除理由：

| 方案 | 结论 |
|---|---|
| 关闭抓帧采样 | 已实施并验证，崩溃依旧 |
| 去掉宿主窗口的 `WS_EX_LAYERED` | 现有实现在该样式下画面才可见（2026-11-29 实测），去除后画面不显示，且不解决共享状态问题 |
| 序列化两个实例的渲染 | 需介入控件内部线程，不可行 |
| 同进程单实例 + 按需切换 | 可行，但牺牲同时查看多路画面的能力，且不解决按通道音频隔离 |
| **一进程一路** | 隔离彻底；每进程单实例符合控件设计预期；同时满足按通道音频隔离需求 |

---

## 第三章 目标与非目标

### 3.1 目标

1. 消除同进程多实例：每个 RDP 通道的 mstscax 实例独占一个宿主进程。
2. 任一宿主进程崩溃只影响该通道画面，主控与其他通道不受影响；主控提供显式重连入口。
3. 实现按通道音频静音（`RdpChannel.LocalMuted` 由配置项转为生效功能）。
4. 保持现有用户可见行为：内嵌显示、等比适配、输入锁定、全屏、多视图并排、断开重连。

### 3.2 非目标

1. 不改动 FreeRDP（`RdpEmbeddedClient` / `RdpD3DRenderer`）路径。该路径为独立渲染实现，不在本次问题范围。
2. 不改动通道任务执行链路（`RdpSessionService` / `RdpBridge` / 目标会话代理）。画面承载方式变化不影响任务下发与执行。
3. 不引入新的第三方运行库；IPC 使用系统命名管道。

---

## 第四章 现状架构

### 4.1 关键类型

| 类型 | 职责 |
|---|---|
| `MstscaxSurface` | 单通道画面：建宿主窗口、挂 ATL 控件、下发连接参数、状态轮询、输入锁定、销毁 |
| `MstscaxInterop` | 对 `MSRDPClient*` 的 IDispatch 晚绑定调用（含 `put_ClearTextPassword`） |
| `MstscaxOverlayWindow` | 全屏：独立顶层窗口，把宿主 reparent 进去并等比放大 |
| `MstscaxFullScreenCoordinator` | 全屏编排：全局唯一全屏者、`WH_KEYBOARD_LL` 接管 F11 |
| `MstscaxFrameProbe` | 画面判据：`PrintWindow + PW_RENDERFULLCONTENT` 抓帧判断是否有内容 |
| `MainViewModel._channelMstscax` | `Dictionary<channelId, MstscaxSurface>`，按通道缓存实例 |

### 4.2 现有调用面

页面通过 `MainViewModel` 的以下成员与画面交互，构成稳定的抽象边界：

```
GetMstscaxSurface(channelId) / DisposeMstscaxSurface(channelId) / DisposeAllMstscaxSurfaces()
SetMstscaxBounds(channelId, parentHwnd, x, y, w, h, visible)
MstscaxState(channelId) / HasMstscaxSession(channelId) / IsMstscaxInputLocked(channelId)
DisconnectMstscaxSurface(channelId)
```

`MstscaxSurface` 对外成员（需进入新接口）：

```
HostHwnd / ControlHwnd / State / LastError / ClsidUsed / ExtendedDisconnectReason
InputEnabled / DesktopWidth / DesktopHeight
event Connected / event Disconnected
CreateHost / Configure / Connect / Poll / Disconnect / CloseSession
SetInputEnabled / TryUpdateSessionDisplay / SetWindowBounds / InvalidateBoundsCache
SampleFrame / ReadProperty / Dispose
```

### 4.3 现有嵌入方式

宿主窗口为 `WS_CHILD | WS_VISIBLE` 且带 `WS_EX_LAYERED`，父窗口为主控窗口；页面布局变化时经 `SetMstscaxBounds` 下发像素矩形，`MstscaxSurface.SetWindowBounds` 调用 `SetWindowPos` 定位。由于宿主是子窗口，z 序与裁剪由系统按父子关系处理，XAML 层无法覆盖（airspace）。

---

## 第五章 目标架构

### 5.1 进程模型

```
Yomori.exe（主控）
├── Yomori.exe --rdp-host <channelId> --ipc <pipeName>   ← 通道 A 宿主
├── Yomori.exe --rdp-host <channelId> --ipc <pipeName>   ← 通道 B 宿主
└── （目标会话内）Yomori.exe --rdp-agent                  ← 不变
```

宿主进程与 `--rdp-agent` 一致，在 `Program.Main` 中于 `Application.Start` 之前分流，不进入 WinUI。其内部结构：

```
HostMain
├── 消息泵（自跑 PeekMessageW/GetMessage，不用 XAML）
├── 顶层窗口（WS_POPUP，owner = 主控窗口句柄）
├── mstscax 控件（ATL 宿主 + AtlAxGetControl，逻辑沿用 MstscaxSurface）
├── 管道读取线程（接收指令）
└── 管道写入（上报状态、日志、事件）
```

主控侧新增 `RemoteMstscaxSurface : IMstscaxSurface`，职责为「维护管道连接 + 转发指令 + 缓存上报状态」，不持有任何窗口句柄用于父子关系。

### 5.2 画面嵌入方式（关键决策）

候选与取舍：

| 方式 | z 序/裁剪 | 输入队列 | 实现复杂度 | 结论 |
|---|---|---|---|---|
| **创建时指定跨进程父窗口（`WS_CHILD`）** | 系统维护，零延迟 | 与主控合并 | 低 | **采用** |
| 事后跨进程 `SetParent` | 系统维护 | 与主控合并 | 低 | 否决（实测连接后 reparent 直接黑屏，控件表面作废） |
| 独立顶层窗口 + owner + 坐标跟随 | 靠 owner 抢，需自行隐藏与跟随 | 独立 | 中 | 否决（z 序、拖动跟随、最小化同步、弹窗遮挡四项成本叠加，高于输入队列耦合） |
| `ContentIsland` / `DesktopChildSiteBridge` | 原生合成，无 airspace | 独立 | 高（跨进程共享无现成 API） | 暂不采用 |

采用方案要点：

1. 宿主窗口为 `WS_POPUP`，`SetWindowLongPtrW(hwnd, GWLP_HWNDPARENT, mainHwnd)` 建立 owner 关系：owner 最小化时随同隐藏，z 序始终在 owner 之上。
2. 主控在每次布局变化时经 IPC 下发 `{x, y, cx, cy, visible}`，宿主自行 `SetWindowPos`。
3. `visible=false` 时宿主调用 `ShowWindow(SW_HIDE)`。切页、全屏、遮挡弹窗时统一走该通道。
4. 坐标使用主控窗口客户区坐标换算为屏幕坐标后下发，宿主不再持有父窗口句柄，避免跨进程句柄失效。
5. 已知代价：宿主窗口是顶层窗口，无法被系统按父窗口裁剪。当 XAML 内容需要覆盖画面区（对话框、下拉、导航切换）时，必须显式下发 `visible=false`。现有实现已按 airspace 约束设计（操作条位于画面区之外），该约束保持不变。

### 5.3 IPC 协议

传输：Windows 命名管道（`\\.\pipe\yomori-rdp-host-<channelId>-<pid>`），消息为「4 字节长度 + UTF-8 JSON」，单连接、双向。

主控 → 宿主：

| 指令 | 载荷 | 说明 |
|---|---|---|
| `configure` | server / port / user / domain / desktopW / desktopH / colorDepth / smartSizing | 连接参数；不含密码 |
| `connect` | — | 发起连接 |
| `disconnect` | — | 主动断开，保留控件 |
| `bounds` | x / y / cx / cy / visible | 屏幕坐标矩形 |
| `input` | enabled | 锁定/解锁本机输入 |
| `fullscreen` | enabled / x / y / cx / cy | 进入或退出全屏及其目标矩形 |
| `dpi` | scale | 显示缩放变化 |
| `updateDisplay` | w / h | 动态分辨率 |
| `mute` | muted | 按通道静音 |
| `shutdown` | — | 退出宿主 |

宿主 → 主控：

| 事件 | 载荷 | 说明 |
|---|---|---|
| `ready` | controlHwnd / clsid | 控件已就绪 |
| `state` | connecting / connected / disconnected / failed + reason | 状态跃迁 |
| `log` | level / text | 汇入主控运行日志 |
| `firstFrame` | — | 首帧可见（替代 `MstscaxFrameProbe` 的判据职责） |

约束：

1. 主控侧所有写管道操作在**后台线程**执行，UI 线程不阻塞（沿用既有纪律：UI 线程不得等待自己排的队）。
2. 状态上报频率限制为状态实际跃迁，不做心跳轮询；管道断开即视为宿主死亡。
3. 协议版本号置于 `configure` 首字段，版本不匹配时主控拒绝连接并提示重装。

### 5.4 生命周期

| 场景 | 行为 |
|---|---|
| 用户打开通道画面 | 主控启动宿主（若不存在）→ 等 `ready` → 下发 `configure` → `connect` → 下发 `bounds` |
| 切页 / 隐藏 | 下发 `bounds {visible=false}`，宿主 `SW_HIDE`，保留连接 |
| 断开 | 下发 `disconnect`；用户再次连接时复用同一宿主 |
| 关闭会话 | 下发 `shutdown`，宿主自行销毁控件与窗口后退出；主控等待退出并回收 |
| 主控退出 | `DisposeAllMstscaxSurfaces` → 逐个 `shutdown`；超时未退出则 `TerminateProcess` |
| 宿主崩溃 | 管道断开 → 主控将该通道画面标记 `Failed`，页面显示重连入口；**不自动重启**（避免崩溃循环） |
| 主控异常退出 | 宿主检测到管道断开（读返回 `ERROR_BROKEN_PIPE`）后自行退出，防止残留 |
| 主控启动 | 枚举命令行含 `--rdp-host` 且父进程已不存在的实例并终止（僵尸清理） |

### 5.5 凭据传递

1. 宿主不接收密码参数。启动后读取配置取得 `host` / `user`，调用 `RdpSessionService.TryLoadPassword` 从凭据管理器取值。
2. 取值失败时上报 `state {failed, reason="凭据缺失"}`，主控提示用户前往设置页保存。
3. 主控内存中不再持有明文密码用于画面连接（任务下发链路维持现状，不在本次范围）。

### 5.6 音频隔离

1. 宿主进程内完成音频重定向播放。WASAPI 音频会话按进程归属，因此每通道可独立控制。
2. 主控通过 `IMMDeviceEnumerator` → `IAudioSessionManager2` → 按 PID 查找会话 → `ISimpleAudioVolume::SetMute` 实现 `RdpChannel.LocalMuted`。
3. 宿主退出后会话随之消失，配置项保留，重连后重新应用。
4. 前置验证：确认在当前 mstscax 配置下音频确实在宿主进程内播放（`AudioRedirectionMode` 生效），否则本项不成立。该验证放在 S4 开工前。

---

## 第六章 接口抽象与改动面

### 6.1 新增接口

`Services/IMstscaxSurface.cs`：以 4.2 节列出的公开成员为准定义接口。主控内所有对 `MstscaxSurface` 的引用改为 `IMstscaxSurface`。

### 6.2 实现类

| 类 | 说明 |
|---|---|
| `InProcMstscaxSurface` | 现有 `MstscaxSurface` 改名为内部实现，保留用于诊断开关（`--mstscax-inproc`），默认不启用 |
| `RemoteMstscaxSurface` | 新实现：管道客户端 + 状态缓存 + 指令转发 |

### 6.3 应改动位置

| 文件 | 改动 |
|---|---|
| `Program.cs` | 新增 `--rdp-host` 分流分支（位置比照 `--rdp-agent`） |
| `Services/RdpHostMain.cs`（新） | 宿主入口：消息泵、窗口、控件、管道循环 |
| `Services/MstscaxHostIpc.cs`（新） | 协议定义与编解码 |
| `Services/RemoteMstscaxSurface.cs`（新） | 主控侧代理实现 |
| `ViewModels/MainViewModel.cs` | `_channelMstscax` 值类型改接口；创建处改走工厂；`SetMstscaxBounds` 语义改为下发坐标 |
| `Views/MstscaxFullScreenCoordinator.cs` | 全屏改为下发指令；F11 钩子维持在宿主侧安装 |
| `Views/RdpChannelPage.xaml.cs` / `RdpMultiViewPage.xaml.cs` / `RdpSurfaceCell.xaml.cs` | 仅调整类型引用与可见性下发时机 |

### 6.4 保持不变

- `MstscaxInterop`：晚绑定调用逻辑整体搬入宿主进程复用，不重写。
- 宿主窗口样式、背景刷、`EnableZoom`、等比适配算法（`FitMstscaxAspect`）均沿用现有实现。
- 任务执行、会话代理、更新、通知等链路不受影响。

---

## 第七章 风险与对策

| 风险 | 影响 | 对策 |
|---|---|---|
| 顶层窗口无法被 XAML 裁剪，遮挡弹窗 | 交互异常 | 建立统一的「画面可见性」闸门：对话框/导航切换前统一 `visible=false`，恢复后回填；验收用例覆盖 |
| 坐标跟随存在一帧延迟 | 拖动窗口时画面抖动 | 主控在 `SizeChanged` / `PositionChanged` 中同步下发，宿主 `SetWindowPos` 使用 `SWP_NOACTIVATE`；必要时在宿主侧做短时插值 |
| 进程数增加 | 句柄与内存总量上升 | 宿主不加载 XAML，单实例开销低于现进程内新增一路；验收时记录两路合计内存，不高于当前基线（约 640 MB private）110% |
| 管道阻塞导致 UI 卡顿 | 界面无响应 | 所有管道写操作在后台线程；写超时 500 ms，超时即判定宿主异常 |
| 宿主崩溃后残留窗口 | 桌面残留黑框 | 宿主进程结束即窗口销毁；主控在管道断开时同步把该通道标记失败 |
| 多视图并排时进程数等于格子数 | 资源压力 | 多视图默认按需创建，仅当格子可见且已连接时启动宿主 |
| 全屏键盘接管失效 | F11 无响应 | 钩子安装在宿主侧（焦点所在进程）；退出全屏路径同时接受主控下发的 `fullscreen(false)` |
| 凭据管理器条目按目标名区分 | 宿主读不到密码 | 沿用 `RdpSessionService.TryLoadPassword` 的既有键规则，不新增命名空间 |

---

## 第八章 分阶段实施

### S0 进程骨架与 IPC（前置验证）

产出：`--rdp-host` 可启动、建窗口、建控件、连上并显示画面；主控经管道下发 `bounds` 后窗口定位正确。

验收：
1. 单通道画面可显示、可操作；
2. 主控日志出现宿主上报的 `ready` / `state`；
3. 宿主进程已加载 CLR（复用 C# 的 `MstscaxInterop`），但**不得**加载 `Microsoft.UI.Xaml` 与 Windows App SDK 运行时——以模块列表核对。

### S1 锁定 / 断开 / 状态

产出：输入锁定、主动断开、状态上报与页面按钮联动。

验收：锁定后画面仍刷新但鼠标键盘不进入远端；断开后按钮变为可重连。

### S2 全屏

产出：全屏进入/退出、F11 接管、退出后坐标回填。

验收：全屏放大比例正确、退出后画面回原位、主控配置中的窗口尺寸不被污染（`SuppressPlacementPersist` 守卫仍生效）。

### S3 多视图多路并存

产出：多视图每格一个宿主，坐标独立驱动；任一宿主崩溃不影响其他格。

验收：并排显示两路，人为终止其中一个宿主，另一路画面与操作不受影响，崩溃格显示重连入口。

### S4 按通道静音

产出：`LocalMuted` 生效，按 PID 控制音频会话。

验收：两路同时播放音频，静音其中一路，另一路不受影响。

### S5 清理与回归

产出：僵尸清理、退出时序、日志归一、文档更新。

验收：完整冒烟通过；连续运行 60 分钟无崩溃；进程数、内存、句柄三项对比基线。

---

## 第九章 验收与回归

1. **崩溃隔离**：`taskkill /f` 杀掉一个宿主，主控与其他通道不受影响，无卡死、无 WER 挂起。
2. **长时间稳定**：双通道并行 60 分钟，任务连续执行，无 second-chance 异常。
3. **既有功能回归**：内嵌显示、等比 letterbox、锁定、全屏、断开重连、多视图、通道任务下发、通知、更新检查。
4. **资源基线**：记录两路并行时的进程数、private 内存、句柄数，与当前约 640 MB / 3500 句柄的基线对比，偏差不超过 10%。
5. **冒烟**：`_smoke` 全部通过；新增宿主相关断言（管道握手、僵尸清理、可见性闸门）。

---

## 第十章 回滚

1. 保留 `--mstscax-inproc` 开关：启动时强制走 `InProcMstscaxSurface`，回到当前行为，用于线上应急。
2. 本次改动集中在新增文件与 `MainViewModel` 的创建处；产品代码的逻辑主体（`MstscaxInterop`、窗口样式、适配算法）不重写，回滚风险可控。
3. 数据库/配置无 schema 变更；`LocalMuted` 字段当前已存在，仅从「仅存配置」变为「实际生效」，无迁移需求。

---

## 附：本次排查产出的工具

| 工具 | 用途 |
|---|---|
| `_tools/DumpWatch/` | 调试器式崩溃捕获：`DebugActiveProcess` + `MiniDumpWriteDump`，绕开不可用的 WER。**纪律：first-chance 必须回 `DBG_EXCEPTION_NOT_HANDLED`** |
| `_tools/minidump_walk.py` | 无 WinDbg 时解析 minidump：线程 CONTEXT、RBP 链、栈上返回地址 |
| `_tools/mstscax_probe.py` | RVA → 文件偏移，定位崩溃地址附近指令与间接调用 |
