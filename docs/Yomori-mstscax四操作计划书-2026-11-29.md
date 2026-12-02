# Yomori · mstscax 四操作（静音 / 锁定 / 全屏 / 断开）计划书

- 日期：2026-11-29
- 适用版本：`main` @ `ba0e257` 之后
- 相关文件：`winui3/src/Yomori.App/Services/MstscaxSurface.cs`、`Views/RdpChannelPage.xaml(.cs)`、`ViewModels/MainViewModel.cs`
- 前置条件：mstscax 内嵌已可用（`ClientMode = mstscax`，单通道页能出画面、能操作）

---

## 第零章 推进台账

| 批次 | 内容 | 产出 | 自测 | 入库 |
|---|---|---|---|---|
| P0 | 静音可行性结论 | 定案：音频会话按进程归属，单进程内做不到按通道 → **本期搁置**（见第三章） | 资料核实 | 2026-11-29 |
| P1 | 静音（按通道） | **搁置** —— 需「每通道独立宿主进程」，另立计划 | — | — |
| P2 | 锁定 | `MstscaxSurface.SetInputEnabled` + VM + 工具条按钮 | 冒烟通过 | 未提交 |
| P3 | 全屏 | `MstscaxFullScreenCoordinator` + 几何落盘守卫 | 冒烟通过 | 未提交 |
| P4 | 断开 | `CloseSession`（断开 + 释放宿主与控件） | 冒烟通过 | 未提交 |
| P5 | 工具条整合 | `RdpChannelPage` 操作条 + 状态文案 | 冒烟 27 条全绿 | 未提交 |

> 每批完成后先更新本表对应行（时间、产出、自测、入库），再进下一批。

---

## 第一章 目标与边界

### 1.1 目标

在 `ClientMode = mstscax` 下，单通道页（`RdpChannelPage`）提供四个操作，行为与 FreeRDP 内嵌模式一致：

1. **静音**：本机不播放该通道的远端声音，其它通道照常播放 —— **按通道，不按进程**。
   **本期不做**：见第三章，单进程内嵌架构下做不到「立即 + 按通道」，需要每通道独立宿主进程。
2. **锁定**：停止把本机鼠标 / 键盘输入送进该通道画面，防误触；再点一次解锁。
3. **全屏**：该通道画面铺满屏幕，F11 退出。
4. **断开**：断开该通道的 mstscax 会话，画面清空，宿主与控件一起释放。

### 1.2 硬约束

- **静音必须按通道**。整进程静音（`ISimpleAudioVolume::SetMute`）在所有通道共用同一音频会话时会把全部通道一起静掉，明确禁止作为实现手段。
- **不得开第二个窗口承载画面**。mstscax 的 OLE 就地激活要求宿主是主窗口的 `WS_CHILD`，宿主一旦离开主窗口即激活失败（`E_UNEXPECTED`，状态永停连接中）。这一条直接否决了 FreeRDP 全屏所用的「第二个渲染宿主」方案。
- **不得让 XAML 浮层压在画面上**。画面是真实 HWND，XAML 盖不住，操作按钮必须放在画面矩形之外。

### 1.3 边界（本期不做）

- **静音** —— 单进程内嵌架构下无法按通道，见第三章；要做得先做「每通道独立宿主进程」。
- `RdpMultiViewPage`（多画面页）的 mstscax 支持 —— 该页目前只走 FreeRDP 渲染链，本期不接。
- FreeRDP 模式的四操作 —— 已有实现，不动。
- 远端音频设备选择、音量调节（只做开 / 关）。

---

## 第二章 现状（代码事实）

### 2.1 mstscax 现有链路

| 环节 | 位置 | 说明 |
|---|---|---|
| 会话对象 | `MainViewModel._channelMstscax` | 通道 id → `MstscaxSurface`，一路一个控件 |
| 创建 | `GetOrCreateMstscaxSurface` / `StartMstscaxChannel` | 建 ATL 宿主 + 挂控件 + `Configure` + `Connect` |
| 画面定位 | `RdpChannelPage` 的 `MstscaxAnchor` + 150ms 定时器 | 把宿主的屏幕坐标同步到 XAML 锚点 |
| 轮询 | `MstscaxSurface.Poll` | 只判失败（`ExtendedDisconnectReason != 0`），成功靠 `OnConnected` 事件 |
| 断开 | `DisconnectMstscaxSurface` | **只调 `Disconnect()`，不释放宿主与控件** |

`MstscaxSurface` 已具备：`CreateHost` / `Configure` / `Connect` / `Poll` / `Disconnect` / `SetWindowBounds` / `Dispose`、`HostHwnd`、`ControlHwnd`、`State`、`ReadProperty`。

`Configure` 当前下发的参数：`Server`、`UserName`、`Domain`、`ColorDepth`、`DesktopWidth/Height`、`AdvancedSettings.RDPPort`、`SmartSizing`、`EnableCredSspSupport`、`ClearTextPassword`。

### 2.2 四操作在 FreeRDP 模式的现有实现

| 操作 | 界面 | VM | 底层 |
|---|---|---|---|
| 静音 | `RdpSurfaceCell` 顶条 `MuteButton` | `SetSurfaceMuted` | `RdpEmbeddedClient.SetMuted` → 原生 `ycn_rdp_set_muted`（rdpsnd 本会话音量置 0） |
| 锁定 | `LockButton` | `SetSurfaceInputLocked` | 只改运行时标志，`RdpView` 停止转发指针 / 键盘 |
| 全屏 | `FullScreenButton` | `RdpFullScreenCoordinator` | **第二个 `RdpView` 窗口**接管同一 client |
| 断开 | `DisconnectButton` | `DisconnectSurface` | `RdpEmbeddedClient.Disconnect` |

通道模型已有持久化字段：`RdpChannel.LocalMuted`（`local_muted`）、`RdpChannel.InputLocked`（`input_locked`），语义是「断开 / 重启后保留，下次连接时恢复」。mstscax 复用同一组字段，不新增配置键。

### 2.3 为什么按钮不能在画面里

`MstscaxAnchor` 区域里是原生子窗口，WinUI 的 XAML 内容经 DirectComposition 合成，DWM 合成顺序压过 GDI 子窗口的 Z-order —— 任何浮在画面上的 XAML 按钮都会被画面遮住。因此 mstscax 模式的操作条必须**独立占一行**，位于画面区之外。

当前 `RdpChannelPage` 在 mstscax 模式下把 `Cell0`（含整套按钮条）设为 `Collapsed`，所以四个按钮在 mstscax 模式下**全部不可用** —— 这就是本计划要补的缺口。

---

## 第三章 核心难题：静音为什么必须换一条路

> **结论（2026-11-29 定案）：本期不做静音。**
>
> 核实结果：WASAPI 的音频会话默认按**进程**归属，同一个进程里的多路 mstscax 共用一个音频会话，
> `ISimpleAudioVolume::SetMute` 只能整会话生效 —— 一路静音会把所有通道一起静掉。
> 控件级的 `AudioRedirectionMode` 是**连接参数**，音频虚拟通道在建连握手时协商，
> 运行中改变不保证生效（微软文档未承诺），要生效只能重连，与「点击后立即静音」冲突。
>
> 能同时满足「立即 + 按通道」的只有一条路：**每通道一个独立宿主进程**
> （`Yomori.exe --rdp-host` 分流 + 跨进程 `SetParent` 嵌入 + 按进程 PID 静音音频会话）。
> 那是一次架构级改动（跨进程嵌入的焦点 / DPI / 尺寸同步风险 + 每通道一个进程的内存代价），
> 另立计划推进。本章与分析保留，作为决策依据。

### 3.1 进程级静音不可用

mstscax 的音频播放发生在**主控进程内**：远端声音经 RDP 音频虚拟通道（rdpsnd）回传，由 `mstscax.dll` 在进程内解码后用 WASAPI 播放，音频会话归属主控进程。同一进程里的多路控件共用同一个音频会话，`ISimpleAudioVolume::SetMute` 只能整会话生效 —— 一路静音，全部静音。

这与产品要求（按通道静音）直接冲突，因此**不能沿用 FreeRDP 模式的做法**。

### 3.2 唯一可行的机制：`AudioRedirectionMode`

`IMsRdpClientAdvancedSettings5`（本项目用的 MsRdpClient11/10 均满足）提供 `AudioRedirectionMode`，**每控件一份**：

| 值 | 含义 |
|---|---|
| 0 | `AUDIO_MODE_REDIRECT` —— 重定向到本机播放（默认） |
| 1 | `AUDIO_MODE_PLAY_ON_SERVER` —— 在远端播放（本机听不到） |
| 2 | `AUDIO_MODE_NONE` —— 不播放 |

这是**连接参数**：音频虚拟通道在会话握手时协商，属性本身可读写、可回读，但「连接建立之后再改是否即时生效」微软文档没有承诺，需要实测（见第四章）。

### 3.3 由此确定的语义

- **静音 = 该通道的 `AudioRedirectionMode` 设为 2**（不播放），其它通道各自保持 0。天然按通道隔离。
- 运行中切换的代价：若探针证明「连接后设置不生效」，则点静音需要**对该通道做一次快速重连**（`Disconnect` → 设参数 → `Connect`）。远端会话保留（不是注销），画面重连期间该通道短暂无画面。
- 静音状态持久化到 `RdpChannel.LocalMuted`，下次连接时直接按该值设置参数，避免「连上再重连一次」。

### 3.4 明确禁止的做法

- `ISimpleAudioVolume::SetMute`（整进程 / 整音频会话）—— 会导致所有通道一起静音。
- 「多路并存时禁止静音，只允许单路存在时静音」—— 这是回避问题，不是解决问题，不采用。
- 把某一路的音频打到独立音频端点 —— 依赖 `mstscax.dll` 内部行为，不可控。

---

## 第四章 P0 探针（随静音搁置，未执行）

> 本章保留作为「将来做进程隔离方案时」的验证清单。当前结论已由资料核实得出，无需再跑。

### 4.1 目的

用实测回答三个问题，避免把架构押在假设上：

| 编号 | 实验 | 判定 |
|---|---|---|
| A | 连接**前**把 A 控件 `AudioRedirectionMode=2`，B 控件保持 0，两路都连本机不同账户，远端循环播放提示音 | A 无声、B 有声 → 机制成立 |
| B | 两路都连上后，对 A 设 `AudioRedirectionMode=2` | A 立即无声 → 可运行时切换，体验最好 |
| C | B 成立的前提下，再把 A 设回 0 | A 恢复有声 → 可来回切换 |

### 4.2 判定手段（可自动化，不靠人耳）

1. `IMMDeviceEnumerator` 取默认渲染端点 → `IAudioSessionManager2` 枚举会话 → 按进程 PID 过滤出主控进程会话；
2. 对每个会话取 `IAudioMeterInformation::GetPeakValue`，1 秒采 10 次，取 30 秒最大值；
3. 峰值 > 0.01 判定「有声」。

同时记录控件属性回读值（`get_AudioRedirectionMode`），确认设置真的写进去了。日志里两路各自的 hwnd / 通道 id 必须打出来，避免看错通道。

### 4.3 结论分叉

- **A 成立 + B 成立** → P1 直接做属性切换，无需重连（体验最优）。
- **A 成立 + B 不成立** → P1 采用「点静音即该通道重连」，并在按钮 ToolTip 与日志里写明「本通道将重新连接，远端会话不受影响」。
- **A 不成立** → 停止 P1，回到用户确认（此时按通道静音在 mstscax 内嵌下无解，需重新讨论产品形态）。

---

## 第五章 逐项方案

### 5.1 静音（本期搁置）

> 下方是「若将来做进程隔离」的实现草案，本期不落地。要求见第三章结论。

**新增 API（`MstscaxSurface`）**

```csharp
/// 设置本通道音频重定向模式；仅记录意图，真正生效时机见计划书 3.3
public bool ApplyAudioMode(int mode, Action<string>? log);   // 0/1/2
public int AudioMode { get; }                                // 最近一次成功下发的值
```

- `Configure` 里按 `MstscaxConnectOptions.AudioMode` 下发，并回读校验；
- `MstscaxConnectOptions` 增加 `int AudioMode { get; set; } = 0;`。

**切换路径（按探针结论二选一）**

- 快路径（B 成立）：`ApplyAudioMode(2)`，属性回读校验，1 秒后采样峰值确认已静。
- 慢路径（B 不成立）：`RestartMstscaxChannel(channelId)` —— `DisposeMstscaxSurface` → 以 `LocalMuted` 为准重建（沿用 `StartMstscaxChannel`）。**不采用只 `Disconnect`+`Connect`**：控件内部音频通道状态不可控，重建最干净。

**VM 接口**

```csharp
public bool SetMstscaxMuted(string? channelId, bool muted);  // 返回设置后的实际状态
public bool IsMstscaxMuted(string? channelId);               // 运行时标志 || 配置值
```

- 写 `RdpChannel.LocalMuted`（复用 `PersistSurfaceToggle`，不新增配置键）；
- 无会话时只写配置并提示「下次连接生效」；
- 静音期间状态栏图标显示静音态，与 FreeRDP 模式一致。

**多通道一致性**：状态互不影响；冒烟里必须有一条「A 静音后 B 的 `AudioMode` 仍为 0」的断言（这是本功能的验收核心）。

### 5.2 锁定

**语义**：停用本机向该通道画面的输入（鼠标 + 键盘），画面保持显示。与 FreeRDP 模式的「锁定」一致，不发送 `Ctrl+Alt+Del`。

> 若后续需要「锁定远端桌面」（Win+L），走 `IMsRdpClientNonScriptable::SendKeys` 单独做，与本操作区分，不在本期。

**实现**

```csharp
public bool SetInputEnabled(bool enabled, Action<string>? log);
```

- 首选 `put_Enabled(VARIANT_FALSE)`（控件自身属性，语义最正）；
- 探针确认视觉表现：若画面变灰 → 是期望的锁定反馈，保留；若变黑或丢失画面 → 退到 `EnableWindow(HostHwnd, FALSE)`；两者都不行再退到宿主子类化拦截 `WM_MOUSE* / WM_KEY*`。
- 解锁必须保证「点解锁按钮仍然有效」：按钮在画面之外，不受影响。

**持久化**：写 `RdpChannel.InputLocked`，重连后按该值恢复（现有语义要求「跨重连保留」）。

**坑位**：`EnableWindow(FALSE)` 后宿主不再接收 `WM_MOUSEMOVE`，XAML 侧的鼠标悬停提示会停在最后一帧，需要在解锁时主动触发一次重绘（`InvalidateRect`）。

### 5.3 全屏

**结论：只能主窗口全屏，不能开第二窗口。**

> **2026-11-29 追加：不做「抓帧放大铺满」。**
>
> mstscax 只会缩小画面（`SmartSizing` 回读为 True 也不放大），显示区域大于远端分辨率时
> 按原像素居中。试过「全屏子窗口 + 每 50ms 抓帧 + 全屏 GDI 拉伸」这条路，三次事故：
> ① `PrintWindow` 在 UI 线程自等自 → 卡死；② 后台线程抓帧仍卡（控件是 STA）；
> ③ `BeginPaint/EndPaint` 不配对 → 那个全屏子窗口永久「正在绘制」→ DWM 每次合成都要等它
> → **整个桌面停止刷新**（图标刷不出、开始菜单点了没反应、关机按钮也没反应）。
>
> 结论：这类系统级操作不该由一个内部工具承担，代码已全部撤除（`MstscaxZoomWindow` 删除、
> 页面接线移除）。**全屏 = 窗口全屏 + 画面居中**。要真正铺满只有一条路：改远端会话分辨率
> （mstsc 自己的做法），需另行确认。

**实现要点**

1. `AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen)` 进入，记录进入前的 presenter 与窗口位置，退出时还原；
2. 页面进入全屏态：隐藏通道头与运行信息栏、`Padding=0`、分隔条隐藏 —— 画面区因此铺满；
3. 键盘接管：装 `LowLevelKeyboardHook`（项目已有，`RdpFullScreenCoordinator` 同款），`F11` / `Esc` 退出，其余按键放行给原生控件（不要拦截，画面本身就在接收输入）；
4. **生命周期纪律**（沿用现有约定）：
   - 失焦 / 断开 / 页面卸载 → 立即 `Remove()` 钩子并退全屏；
   - 全屏期间**不落盘窗口几何**（窗口尺寸被 presenter 改写，写进配置会把下次启动的窗口尺寸污染）；
   - 退出全屏后重建 `PreferredMinimum*`，否则 WinUI 的最小尺寸约束可能残留。
5. 多通道同时全屏：全局只允许一个（`MstscaxFullScreenCoordinator` 里加静态守卫，同 `RdpFullScreenCoordinator.s_active` 的做法）。

**新增类**：`Views/MstscaxFullScreenCoordinator.cs`（约 150 行）。

**注意**：mstscax 宿主是主窗口的 `WS_CHILD`，主窗口进全屏后宿主仍在其内，坐标同步逻辑（150ms 定时器）会自动跟上，无需改。

### 5.4 断开

**现状问题**：`Disconnect()` 只让控件内部断链，画面留在最后一帧或变黑；宿主与控件仍占着句柄。

**方案**

```csharp
public void CloseSession(Action<string>? log);   // Disconnect → 销毁宿主 → 释放 RCW
```

- VM 的 `DisconnectMstscaxSurface` 改为调用 `DisposeMstscaxSurface`（完整释放），并从 `_channelMstscax` 移除；
- 按钮回到「连接」态，点击走 `StartMstscaxChannel` 重建（含密码从凭据管理器取）；
- 断开前若处于全屏 / 锁定，先复位这两项状态；
- 断开必须写运行日志（沿用 `AppendLog`）。

---

## 第六章 界面

### 6.1 操作条位置

`RdpChannelPage` 画面区（`Grid.Column=0` 的 `Border`）改为两行：

```
Row 0 (Auto)  ← MstscaxToolbar（仅 mstscax 模式可见）
Row 1 (*)     ← 画面（Cell0 / MstscaxAnchor 叠放）
```

FreeRDP 模式下工具条 `Collapsed`（`Cell0` 自带顶条按钮），mstscax 模式反过来。切换逻辑放进现有的 `ApplySurfaceMode()`（已有 `showMstscax` 分支）。

### 6.2 按钮与状态

| 按钮 | 图标（Segoe Fluent Icons） | 状态 |
|---|---|---|
| 静音 | `E74F` 有声 / `E74F` 加斜线或 `E74F`→`EA39`（音量 0） | 两态，ToolTip 随状态改 |
| 锁定 | `E72E` 解锁 / `E785` 锁定 | 两态 |
| 全屏 | `E740` 全屏 / `E73F` 退出全屏 | 两态 |
| 断开 | `E8BB`（电源 / 断开） | 单态，破坏性操作沉在最右 |

> 图标码位必须在实机上核对图形语义（项目既有纪律：`SymbolIcon` 无 `FontSize`、无 `Chevron*` → 用 `FontIcon` 并渲染核对）。本表码位为**待核对**，P5 阶段逐个截图确认。

禁用规则：
- 未连接 → 四个按钮全禁用（只留「连接」）；
- 连接中 → 静音 / 锁定禁用，断开可用；
- 已连接 → 全可用。

### 6.3 与 FreeRDP 模式的一致性

按钮顺序、ToolTip 文案、两态图标风格与 `RdpSurfaceCell` 保持一致，避免同一个功能在两种模式下长得不一样。

---

## 第七章 改动清单

| 文件 | 改动 |
|---|---|
| `Services/MstscaxSurface.cs` | `AudioMode` / `ApplyAudioMode` / `SetInputEnabled` / `CloseSession`；`Configure` 下发并回读 `AudioRedirectionMode`、`Enabled` |
| `MstscaxConnectOptions` | 增加 `AudioMode`（int，默认 0） |
| `ViewModels/MainViewModel.cs` | `SetMstscaxMuted` / `IsMstscaxMuted` / `SetMstscaxInputLocked` / `IsMstscaxInputLocked` / `RestartMstscaxChannel` / 改 `DisconnectMstscaxSurface` |
| `Views/RdpChannelPage.xaml` | `MstscaxToolbar` 一行 + 四个按钮 + 四个 Click |
| `Views/RdpChannelPage.xaml.cs` | 工具条显隐、按钮状态刷新、全屏协调器接线、断开后重建 |
| `Views/MstscaxFullScreenCoordinator.cs` | **新增**，主窗口全屏 + 钩子 + 几何守卫 |
| `Models/RdpChannel.cs` | 无新增键（复用 `LocalMuted` / `InputLocked`）；补注释说明 mstscax 也使用 |
| `_smoke/*` | 新增断言（见第八章） |

---

## 第八章 验收

### 8.1 冒烟断言（必须可自动判定）

1. `MstscaxConnectOptions` 默认 `AudioMode == 0`；
2. `Configure` 源码必须对 `AdvancedSettings` 设置 `AudioRedirectionMode` 且做回读校验（源码形状断言）；
3. `SetMstscaxMuted(a, true)` 后：`a` 的静音态为真、`b` 的 `AudioMode` 仍为 0（**按通道隔离的核心断言**）；
4. 静音 / 锁定写回 `RdpChannel.LocalMuted` / `InputLocked` 并落盘，重启后仍保留；
5. 断开路径必须调用 `Dispose`（源码形状 + 句柄回落：断开前后 `GetGuiResources` 的 GDI/User 对象数不增长）；
6. 全屏：`SetPresenter(FullScreen)` 与还原成对出现；全屏期间不调用窗口几何落盘（源码形状断言）；
7. `Models` 层不引用 `Microsoft.UI.Xaml`（既有纪律，回归）。

### 8.2 手工验收（双通道环境）

1. 两个通道同时连上（本机两个账户），远端 A 播放音乐、B 播放另一段音频；
2. 点 A 的静音 → **只有 A 无声，B 仍有声**；A 的按钮变静音态；
3. 取消 A 的静音 → A 恢复有声；
4. 点 A 的锁定 → A 画面点不动、敲键盘无反应；B 正常；解锁后 A 恢复；
5. 点 A 的全屏 → 主窗口全屏、A 画面铺满、F11 退出后窗口尺寸与进全屏前一致；
6. 点 A 的断开 → A 画面清空、按钮回「连接」、句柄数回落；再点连接能重新连上（密码不用重输）；
7. 全程主控进程的音频会话静音标志保持 `false`（证明没有走整进程静音）。

---

## 第九章 风险与待确认事项

### 9.1 风险

| 风险 | 影响 | 应对 |
|---|---|---|
| 探针证明连接后改 `AudioRedirectionMode` 不生效 | 静音需要重连，体验下降 | 已在按钮 ToolTip 与日志里写明；重连只影响该通道画面，远端会话保留 |
| `put_Enabled(FALSE)` 导致画面黑屏而非变灰 | 锁定不可用 | 退 `EnableWindow`，再退消息子类化 |
| 主窗口全屏后 WinUI 布局抖动、锚点错位 | 画面与锚点不同步 | 全屏后主动触发一次 `SyncMstscaxBounds`；150ms 定时器已覆盖 |
| 重建控件时密码丢失 | 重连要求重输密码 | 重建走 `StartMstscaxChannel` 原有取密码路径（凭据管理器），冒烟断言覆盖 |

### 9.2 已定事项（2026-11-29）

1. **静音**：本期不做。要求是「点击后立即生效、只影响一路」，单进程内嵌架构做不到（见第三章）；将来做「每通道独立宿主进程」时再启用。
2. **「锁定」的语义**：停本机输入（与 FreeRDP 模式一致），不发 `Ctrl+Alt+Del`。已按此实现。
3. **全屏范围**：主窗口整体全屏（技术上唯一可行）。已按此实现，F11 或工具条上的「退出全屏」退出。

---

## 附：与旧结论的关系

2026-11-28 那版 mstscax 四操作实现曾整体回退，当时的结论（静音必须落在音频会话、锁定用 `EnableWindow`、全屏必须主窗口 presenter、断开要释放宿主）已记入项目长期笔记。本计划在「静音」一项上做了修正：**不再使用音频会话静音**（无法按通道），改为控件级 `AudioRedirectionMode`，其余三项沿用旧结论。
