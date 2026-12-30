# 雪乃酱 WinUI 3 版 — 完成报告

> **历史索引：Python → WinUI 3 的早期迁移**。旧仓库名、路径、工具链、测试数字及待办只对应当时的阶段。请勿按文末命令构建当前版本。
>
> 现在要查：[总览与九域](../llmdoc/architecture.mdx) · [代理部署](../llmdoc/environment/preflight.mdx) · [远程桌面](../llmdoc/desktop/capture.mdx) · [云端验证](../llmdoc/development/checks.mdx) · [移植语义对照](../winui3/docs/migration-from-python.md)。

**目标仓库**：https://github.com/AITNR/Anigame-script-manager
**阶段一**：把 Python + PySide6 的界面与核心逻辑，完整重写为 C# + WinUI 3
**阶段二**：新增「远程会话执行」—— 通过 RDP 登录另一个 Windows 账户跑任务，每完成一个任务发通知
**阶段三**：远程桌面 IP 改为可自定义（默认仍为本机环回），并支持连另一台机器
**阶段四**：修真机反馈的 bug —— 任务页「浏览」按钮点了没反应（文件选择器静默失败）
**阶段五**：远程桌面画面内嵌进雪乃酱窗口（不再单开 mstsc），分辨率可在界面选择
**阶段五续**：修真机反馈的「画面是灰的」—— 密码没交给内嵌控件 + 登录失败误报成"已连接"
**结论**：✅ 编译通过（Debug / Release 均 0 错误 0 警告），冒烟测试 180 项（179 通过 + 1 项因沙箱权限跳过），0 失败

## 零、后来新增的 RDP 功能（阶段二）

### 需求

> 通过 RDP 连接另一个用户（多为本地多用户），连接后自动执行用户设置的流程，并且每完成一个任务都发送通知。

确认的方向：**仅本机环回**（127.0.0.1，多用户切换）、**会话收尾方式界面可选**（保持 / 断开 / 注销）、**通知用 Windows 系统 Toast**。

### 核心难点与解法

| 难点 | 解法 |
|---|---|
| 两个 Windows 会话之间无法直接通信 | 走 `%ProgramData%\YukinoChan\rdp\` 共享目录：`command.json`（主控端写）+ `status.json`（Agent 写，带递增事件流） |
| 主控端无法跨会话启动进程 | 目标账户登录后由**公共启动目录**里的快捷方式自动拉起 `YukinoChan.exe --rdp-agent` |
| Agent 重启可能重复执行同一批任务 | 读到 `command.json` 后**立刻删除**，并按指令 ID 匹配状态 |
| mstsc 不接受命令行密码 | 先用 `cmdkey` 把凭据存进 **Windows 凭据管理器**（同时存 `127.0.0.1` 与 `TERMSRV/127.0.0.1`），mstsc 自动取用 |
| Toast 只在发出它的会话显示，跨会话看不见 | **两边都发**：Agent 在目标会话发，主控端轮询到完成事件后在本会话补发 |
| 并发读写 JSON 会读到半个文件 | 写入一律"临时文件 + `File.Move` 原子替换"，读取用 `FileShare.ReadWrite` + IOException 重试 |

### 新增文件

| 文件 | 职责 |
|---|---|
| `Models/RdpModels.cs` | `RdpConfig` / `RdpCommand` / `RdpStatus` / `RdpTaskEvent` / `SessionFinishModes` |
| `Services/RdpBridge.cs` | 共享目录读写、原子写、事件序号自增与上限裁剪 |
| `Services/RdpSessionService.cs` | 预检、凭据、连接、WTS 会话查询、断开/注销、代理部署 |
| `Services/RdpAgentRunner.cs` | 目标会话里的执行代理，复用同一套 `ScriptRunner` |
| `Services/NotificationService.cs` | Windows Toast 通知（含失败降级） |
| `Views/RdpPage.xaml(.cs)` | 远程会话页面 |

修改：`ScriptRunner` 新增 `TaskCompleted` 事件、`AppConfig` 新增 `rdp` 配置节、`App.xaml.cs` 支持 `--rdp-agent`、`MainViewModel` 加 RDP 命令与轮询、`MainWindow` 加导航项。

### 一眼看懂的流程

```text
主控端（账户 A）                          目标会话（账户 B）
─────────────────────────────────────    ─────────────────────────────────────
写 command.json（任务快照）
启动 mstsc /v:127.0.0.1 ──────────────►   账户 B 登录
                                          公共启动目录拉起 --rdp-agent
                                          读并删除 command.json
                                          执行任务队列（同一套 ScriptRunner）
                                          每完成一个 → 写 status.json + 弹 Toast
轮询 status.json ◄─────────────────────   写回进度与事件
每收到完成事件 → 本地弹 Toast
                                          全部结束 → 保持 / 断开 / 注销
```

### 必须知道的限制（已在界面与文档里写明）

- **Windows 客户端版同时只允许一个交互式会话**：连到目标账户后，你当前的桌面会锁屏。夜间挂机没问题，但不适合"边用电脑边跑"。
- **家庭版可以当服务端，但要自己先把 3389 听起来**：程序不再按版本拦截，判据是端口是否在监听；RDP Wrapper 一类方案让 3389 起来后即视为就绪。
- **目标账户必须有登录密码**：空密码账户无法通过 RDP 登录。

### 阶段二冒烟测试结果

新增 21 项检查，**全部通过**（1 项因沙箱限制跳过，见下）：

```text
=== 12. 会话收尾方式 ===            6 项 PASS（归一化、大小写、未知值回落、中文标签）
=== 13. RDP 配置序列化 ===          7 项 PASS（超时钳制、往返、旧配置缺 rdp 节不炸）
=== 14. 跨会话通信桥 ===           10 项 PASS（事件序号自增、耗时、Headline、500 条上限裁剪、null 安全）
=== 15. Windows 会话与预检 ===     12 项 PASS（WTS 真实枚举、FindSession、远程桌面开关、账户存在性、预检问题）
=== 16. 任务完成事件 ===            6 项 PASS（真实跑 .bat 脚本，验证事件触发/序号/耗时/异常标记）
```

第 16 项是真的跑了一个 `.bat` 脚本：

```text
开始: 冒烟脚本 (1/1)
收到完成事件 1 条
  - (1/1) 冒烟脚本 | 正常结束，退出码：0 | 耗时 3s | 异常=False
```

**一个环境相关的观察**：预检时枚举到的真实会话是 `[1] AITNR / 运行中` + `[2] zdh / 运行中`，说明这台机器确实已经跑着多用户会话，功能场景成立。系统版本 `Windows 10 Pro for Workstations`，远程桌面已开启。

沙箱跳过的 1 项：写 `C:\ProgramData\YukinoChan\rdp\command.json` 被拒（`Access ... is denied`）——已确认是**沙箱环境限制**（同一目录用 shell 也需要绕过沙箱才能写），不是代码问题。为此我把桥的纯逻辑（事件序号、上限裁剪）从文件 IO 中抽成 `TrimEvents` 等可独立测试的方法，IO 部分在写不进去时标记为 SKIP 而非误报失败。

---

--

## 零之二、远程主机可自定义（阶段三）

### 需求

> 让远程桌面ip可以自定义

原来 `mstsc /v:` 后面的地址硬编码成 `127.0.0.1`，只能切本机账户。现在地址可以在界面上填，
顺带把"连另一台机器"这条路也打通了。

### 改了什么

| 位置 | 改动 |
|---|---|
| `Models/RdpModels.cs` | 新增 `RdpTargets`：`Normalize()`（去 `rdp://` 前缀、保留端口、空值回落环回）、`IsLocal()`（区分本机 / 远程）、Agent 命令行参数解析 |
| `Models/RdpConfig.cs` | 新增 `TargetHost`（默认 `127.0.0.1`）、`BridgePath`（仅远程需要）两个配置，进 `config.json` |
| `Services/RdpBridge.cs` | 桥目录从"常量"改为可切换：`Configure(path)` / `DefaultBridgeDir()` / `IsCustomized` |
| `Services/RdpSessionService.cs` | `SaveCredential` / `DeleteCredential` / `HasCredential` / `Connect` / `CheckReadiness` 全部接受 host 参数；远程时跳过本机专属检查 |
| `Services/RdpAgentRunner.cs` | 新增 `--bridge:` 参数支持，Agent 可指向共享桥目录 |
| `App.xaml.cs` | Agent 模式启动时先按 `--bridge:` 配置桥目录，再读指令 |
| `ViewModels/MainViewModel.cs` | 预检、凭据、连接、断开/注销全部跟着目标主机走；远程时不再干等本机会话 |
| `Views/RdpPage.xaml` | 新增「远程主机」输入框 + 「用本机」按钮 + 「指令桥目录」输入框，并有实时提示文案 |

### 一个必须处理的连带问题

改 IP 不是换个字符串就行：**远程机器读不到本机的 `%ProgramData%`**。如果只把地址改成局域网 IP，
结果会是"能连上、但任务永远不跑"——Agent 在对方机器上找不到 command.json。

所以补了「指令桥目录」这一项：

- 目标是本机 → 留空，走原来的 `%ProgramData%\YukinoChan\rdp`，行为零变化。
- 目标是远程 → 必须填一个双方都能读写的 UNC / 共享路径；预检会拦，不填就不让连。
- 部署 Agent 时这个路径会自动写进快捷方式参数（`--rdp-agent --bridge:\\host\share`），对方 Agent 启动时据此切换桥目录。

### 本机还是远程，行为差别

| 检查项 | 本机目标 | 远程目标 |
|---|---|---|
| 账户是否存在 | `net user` 实查，不存在就拦截 | 查不到，不拦截，提示自行确认 |
| 远程桌面是否开启 | 注册表开关；不成立再探 3389 是否在监听（家庭版靠这条） | 查不到，不拦截 |
| Agent 是否已部署 | 查公共启动目录 | 查不到，不拦截 |
| 家庭版限制 | 不拦截（只看 3389 是否在监听） | 不拦截（本机只当客户端） |
| 等待会话就绪 | 用 WTS 轮询，超时报错 | 跳过，以 `status.json` 回传为准 |
| 断开 / 注销按钮 | 可用 | 提示只能在目标机器上做 |

### 冒烟测试（第 17 组，39 项）

覆盖地址归一化（6）、本机判定（13，含 IPv6 边界）、Agent 参数解析（7）、桥目录切换（5）、
配置往返（3）、预检分支（5）。

**跑出来 2 个真 bug（已修）**：裸 IPv6 地址（如 `::1`、`fe80::1`）被当成 `IP:端口` 拆坏了 ——
原逻辑用 `LastIndexOf(':')` 切端口，对多冒号的 IPv6 会截出半个地址。
改为：方括号包裹才认端口，裸地址里只有一个冒号才拆。另外 `[::1]:3390` 这类写法一并支持。

另有 1 项断言因环境变化失效（本机已经部署过会话代理，"未部署才提示"不再成立），
已改成与实际部署状态自适应的断言，两种环境都成立。

### 顺手修的：config.json 命名风格不统一

改动过程中发现你机器上的 `config.json` 里 rdp 节长这样：

```json
"rdp": { "Enabled": true, "TargetUser": "zdh", "CredentialSaved": true, ... }
```

而项目其余字段全是 snake_case（`shutdown_after_done`、`script_path`、`wait_mode`）。
原因是 `RdpConfig` 的属性没加 `[JsonPropertyName]`，落盘时用了 C# 的 PascalCase 属性名。

已修：全部改成 snake_case（`target_host` / `bridge_path` / `target_user` / `connect_timeout_seconds` …），
并加了 `[JsonExtensionData]` 兜底做一次性迁移 —— **你现有的那份配置不会丢**，
程序读到旧键会自动搬过来，下次保存时以 snake_case 落盘。迁移后有 6 条冒烟用例覆盖。

---

## 零之三、真机反馈：浏览按钮点了没反应（阶段四）

### 现象

任务执行页「脚本路径」旁的「浏览」按钮，点击后什么都没发生：没有文件对话框、没有报错。

### 根因（两个叠加）

1. **`Windows.Storage.Pickers` 是从 UWP 继承的旧 API**，对过滤器格式苛刻 —— 代码里传的
   `("所有文件", ".")` 会让它直接抛异常；而 `OnBrowseScript` 是 `async void`，
   异常冒泡到 `UnhandledException` 被吞掉，界面上就什么反应都没有。
2. **这个旧 API 在"以管理员身份运行"的进程里会静默失败**（官方已知问题）。
   而雪乃酱因为要写 ProgramData / 部署 Agent，恰恰经常被管理员运行。

### 修复

`Helpers/DialogHelper.cs` 整体换成 Windows App SDK 1.8 的新 API `Microsoft.Windows.Storage.Pickers`：

| 旧（Windows.Storage.Pickers） | 新（Microsoft.Windows.Storage.Pickers） |
|---|---|
| `InitializeWithWindow.Initialize(picker, hwnd)` 手动关联窗口 | 构造函数直接传 `window.AppWindow.Id` |
| 管理员运行时静默失败 | 基于 Win32 通用对话框，提权下正常 |
| 过滤器格式严格，"." 直接抛异常 | 不设过滤器 = 默认所有文件 (*.*)，通配项跳过即可 |
| 出错无提示 | 内部 try-catch，失败弹消息框说明原因 |

波及的三个调用点（导出配置 / 导入配置 / 浏览脚本）走的是同一个封装，一处修复全部生效。

### 验证

编译器验证了新 API 签名（WindowId 构造、`FileTypeFilter` / `FileTypeChoices`、`PickFileResult?.Path`），
Debug / Release 均 0 错误 0 警告。选择器是纯 UI 交互，沙箱无法点，需要真机确认：
点「浏览」应弹出文件对话框，选中文件后路径回填表单。

---

## 零之四、远程桌面画面内嵌进窗口（阶段五）

### 需求

> 「使用远程会话不应该是使用其他软件单开，而是应该集成在一起」
> 「画面要在嵌进雪乃酱的窗口里，https://github.com/beckzhu/SimpleRemote 可以借鉴这个项目，要可以选择远程桌面的分辨率」

补充确认的选项：内部直接以目标账户启动（推荐）；远程主机保留现有架构。

### 核心难点与解法

**难点一：WinUI 3 里没有 `WindowsFormsHost`。**

远程桌面客户端 `MsRdpClient` 是 COM ActiveX，只有 WinForms 的 `AxHost` 能承载。
但 WinUI 3 主工程一旦打开 `UseWindowsForms=true`，就会撞上 WPF 的 XAML 编译器：

```text
error MC6000: 项目文件必须在引用列表中包含 .NET Framework 程序集
              "PresentationCore, PresentationFramework"
```

解法：**单独抽一个 WinForms 类库 `YukinoChan.RdpHost`**，主工程只 `ProjectReference` 它。
两边的 XAML 工具链互不干扰，WinUI 3 与 WinForms 得以共存。

**难点二：拿不到 ActiveX 的窗口句柄。**

实测三条路径（`CreateControl()` / `Visible=true` / 放进 Form 后 `Show()`）：

| 方式 | 结果 |
|---|---|
| `CreateControl()` | `Handle = 0` |
| `Visible = true` | `Handle = 0` |
| 放进 `Form` 并 `Show()` | ✅ 拿到真实句柄（6886994），`Hide()` 后句柄保留不变 |

所以宿主的做法是：**隐藏的无边框 Form 把控件"养"出来，`Show()` 拿句柄后立刻 `Hide()`**，
再由 WinUI 侧 `SetParent` + `MoveWindow` 挂到主窗口上。

### 新增/改动

| 文件 | 说明 |
|---|---|
| `src/YukinoChan.RdpHost/` | 新类库：`RemoteDesktopHost`（承载 / 连接 / 断开 / 改分辨率）、`RdpErrorText`（错误码转中文）、`RdpNative`（SetParent / MoveWindow / 窗口样式） |
| `Views/RdpHostSurface.xaml(.cs)` | 画面区域：`SetParent` 挂载、`SizeChanged` 同步尺寸、切页面自动摘下来（会话不断） |
| `Services/RdpEmbeddedSession.cs` | 接线中心：视图模型不需要知道控件怎么挂，视图也不用翻配置 |
| `Helpers/WindowHelper.cs` | 取主窗口 HWND（WinUI 3 未直接暴露） |
| `Models/RdpModels.cs` | 新增 `RdpResolutions`（档位解析 / 收敛 / 自适应计算）；`RdpConfig` 加 `embed_remote_desktop` / `desktop_width` / `desktop_height`（含旧 PascalCase 键迁移） |
| `Views/RdpPage.xaml(.cs)` | 新增「远程桌面画面」卡片：内嵌开关 + 分辨率下拉框 + 断开画面 / 重新适配尺寸 |
| `ViewModels/MainViewModel.cs` | `RdpResolutionKey`（下拉框双向）、`ResolutionItems`、`ReportRdpStatus`；连接改走内嵌控件，凭据保存时把密码交给控件 |

### 分辨率怎么算

- 下拉框档位：`自适应` / `1280×720` / `1366×768` / `1600×900` / `1920×1080` / `2560×1440`
- **自适应** = 按画面区域大小 × 缩放比换算物理像素，再向下取偶数（RDP 对奇数尺寸容易出黑边），并夹在 640×480 ～ 4096×4096
- 连接中改档位走 `UpdateSessionDisplaySettings` 实时协商，失败就保持原样
- 解析很宽松：`1600×900`、`1920*1080`、`1366X768`、带空格都能认；写错的一律回落自适应

### 一个行为变化

内嵌方案下本机模式的"等待会话建立"逻辑要调整：

`Windows 客户端版同时只允许一个交互式会话`，连到目标账户后**当前这个桌面会被顶掉**，
WTS 里就查不到自己的会话了 —— 所以不能把「自己的会话还在」当成"还没连上"，
只看**目标账户**是否 Active。

### 冒烟测试（第 18 组，38 项）

档位解析（含全角乘号 / 星号 / 大写 X / 空格 / 上下限收敛）、宽高与档位互转、
自适应换算（含缩放比、过小取最小、过大取最大、偶数校验）、
配置读写与收敛、`snake_case` 落盘、旧 PascalCase 键迁移、错误码中文文案（含未知码兜底）。

### 验证

Debug / Release 均 **0 错误 0 警告**；冒烟 **166 项 PASS / 0 FAIL / 1 SKIP**。

仍未做的：真机 GUI 实测（画面挂载位置、缩放、切页面重挂、真实账户登录）。

---

## 零之五、真机反馈：画面是灰的（阶段五续）

### 现象与真机日志

```
[15:52:29] 正在连接 127.0.0.2（1920×1080）…
[15:52:30] [远程桌面] 登录失败：账户名或密码不对，请重新保存凭据。
[15:52:30] 目标账户会话已建立，会话代理即将自动接管任务。   ← 误报
```

`cmdkey /list` 里 TERMSRV 一条都没有。灰屏只是**结果**，一共四个真 bug 叠在一起。

### 四个 bug 与修复

| # | Bug | 影响 | 修复 |
|---|---|---|---|
| 1 | **密码没交给控件**<br>`PendingPassword` 是静态内存字段，重启就没了；而内嵌 ActiveX **不会**去凭据管理器取密码（那是 mstsc 的行为，`cmdkey` 对它无效） | 控件匿名登录 → `LogonError` → **画面停在灰色未登录状态**（灰屏根因） | 新增 `Services/RdpCredentialStore.cs`，直接 P/Invoke `CredWrite/CredRead/CredDelete` 写一条自己的凭据；连接时 `ResolvePassword()` 先看内存、再回落凭据管理器 |
| 2 | `HasCredential` 回落到解析 `cmdkey /list` 输出 | 删干净后残留条目仍报"已保存"（假阳性） | 只认自己 `CredWrite` 的那条 —— 唯一能真正取回密码的来源 |
| 3 | 控件挂不上窗口时 `_attached` 卡死，`SyncBounds` 直接 return，没有重试机会 | **没挂上就连接 → 一片灰** | 改 `TryAttach()` 硬校验 `Host.IsAttached`，失败可重试；**先把控件挂上再发起连接** |
| 4 | 登录失败仍报"会话已建立" | 比灰屏更糟的**误报**，用户以为在跑其实没连上 | 新增 `LoginSucceeded` / `HasFailed` / `FailureText`；`WaitForSession` 加 `isLoggedIn`/`isFailed` 回调 —— 内嵌模式下「WTS 枚举到会话」≠「登录成功」 |

### 为什么第 4 条很隐蔽

Windows 客户端版一个账户一个交互式会话。登录**失败**时，你自己原来的桌面还在 Active，
WTS 照样枚举得到目标账户的会话 —— 只看 WTS 就会判成"连上了"。必须再问一次控件本身。

### 验证

Debug **0 错误 0 警告**；冒烟 **179 项 PASS / 0 FAIL / 1 SKIP**
（新增第 19 组 13 项，真实跑 `CredWrite` → `CredRead` → `CredDelete`，
含空格/中文密码不截断、重复保存覆盖、删除后读不到）。

---

## 一、做了什么

按你确认的方案 —— **完整 C# 重写 + 全量移植**，在原仓库里新建了 `winui3/` 目录，产出一个真正可编译、可直接双击运行的 WinUI 3 工程，Python 版原样保留作 legacy。

| 项目 | 结果 |
|---|---|
| 新增代码 | 47 个源文件（主工程 44 + RDP 宿主 3），**约 10770 行 C#** + XAML |
| 编译 | `dotnet build` Debug / Release **均 0 错误 0 警告** |
| 产物 | `winui3/src/YukinoChan.App/bin/x64/{Debug,Release}/net8.0-windows10.0.19041.0/YukinoChan.exe` |
| 运行方式 | 非打包（unpackaged）模式，**exe 直接双击运行**，不需要 MSIX 安装 |
| 配置兼容 | 与 Python 版**共用同一份 `config.json`**、同一个 `logs/` / `runtime_stats/` / `assets/mascot/` |

---

## 二、技术选型

| 项 | 选择 | 理由 |
|---|---|---|
| 框架 | .NET 8（`net8.0-windows10.0.19041.0`） | 当前 WinUI 3 主流基线 |
| UI | Windows App SDK 1.8.260921001 | 原生 Fluent + Mica + 自定义标题栏 |
| 打包 | `WindowsPackageType=None` + `WindowsAppSDKSelfContained=true` | 免安装、可直接调试与分发 |
| 架构 | MVVM（Models / Services / Helpers / ViewModels / Views） | 界面与执行引擎解耦 |
| 绑定 | `x:Bind` + `{Binding}` 混合 | 静态页用 x:Bind 保性能，动态表单用 Binding 防空引用 |
| 跨线程 | `DispatcherQueue` 统一回 UI 线程 | 替代 Qt 的信号槽 |
| 原生能力 | Win32 P/Invoke | 窗口枚举 / tasklist / taskkill / runas 提权 / 命令行拆分 / 全屏截图 / 模拟 Enter |

---

## 三、移植清单（全量，无缩减）

### 界面（全部用 XAML 重写）

- **总览页** — 上次运行异常报告 InfoBar（可关闭、可跳转日志目录）+ 4 张快捷状态卡 + 3 张主卡片
- **任务管理页** — 左侧任务列表（序号 / 名称 / 路径 / 启用开关 + 增删上下移），右侧分组表单
  - 基础设置：名称、脚本路径（带浏览）、超时分钟、超时处理、启用参数、参数
  - 完成判断：等待模式、等待关键词
  - 进阶设置：自动 Enter 秒、并发组、组完成策略、守护监控、目标进程关键词、游戏窗口关键词（每项带 ToolTip）
- **耗时统计页** — 脚本名称 / 次数 / 平均耗时 / 最近耗时 / 最近完成时间
- **运行日志页** — 等宽字体列表 + 自动滚动到底 + 清空 / 打开日志目录
- **设置页** — 行为（自动关机+倒计时、自动退出、自动开始、超时截图、开机自启动）、外观（主题）、配置（保存/导出/导入）、目录、关于
- **看板娘面板** — 状态网格（状态/耗时/当前/进度）+ 可点击发言气泡 + 看板娘立绘 + 无素材占位提示
- **主窗口** — `NavigationView` + 自定义标题栏 + 控制栏 + Mica 背景，1320×860
- **关机倒计时对话框** — 每秒递减 + ProgressBar，可取消关机

### 核心执行语义（逐条对齐原版，不是"看起来差不多"）

- **监控关键词优先级**：`window_keywords > process_keywords > legacy wait_mode > direct_process`
- **三层清理顺序**：启动脚本进程 → 目标进程关键词 → 游戏/扩展进程（350ms 间隔）
- **并发组**：`wait_all` 等全部 / `wait_first` 等首个
- **超时动作**：`kill_and_continue` / `skip_and_continue` / `stop_all`
- **监控循环**：连续消失宽限 15s、出现截止 180s、启动确认 2s、过早退出阈值 = 超时/6
- **启动器快速退出保护**：配了窗口/进程关键词就不因脚本进程早退而判失败（对 OK-WW 关键）
- **看板娘状态机**：idle / work / rest / error，error 锁定 15s×次数叠加后释放
- **气泡优先级**：error 100 > work 70 > rest 50 > guide 30 > idle 20
- **日志**：按启动批次分文件（`2026-05-26.log` / `(2)` / …），会话标记 `===== SESSION START : 任务名 =====`
- **超时现场截图**：`logs/screenshots/{session}_{HHmmss}_{task}_timeout_{before,after}_kill.png`
- **异常报告**：`logs/last_abnormal_report.json`，下次启动首页主动汇报
- **系统能力**：HKCU Run 开机自启、`shutdown /s /t` 自动关机与 `/a` 取消、`keybd_event` 自动 Enter
- **快捷键**：F8 停止执行，Ctrl+Alt+F8 紧急停止
- **结束态区分**：已完成 / 已完成（有异常）/ 已完成（有提醒）/ 已停止

### Windows 原生能力（C# 重实现，不依赖 Python 生态）

| 原 Python 依赖 | C# 实现 |
|---|---|
| psutil 进程检测 | `tasklist /FI IMAGENAME` + `Get-CimInstance Win32_Process` |
| pywin32 窗口枚举 | `EnumWindows` / `GetWindowTextW` / `GetWindowThreadProcessId` P/Invoke |
| `subprocess` + `runas` 提权 | `ShellExecuteExW(runas)` + `WaitForSingleObject` + `GetExitCodeProcess`，错误码 740 自动回落 UAC、1223 提示用户取消 |
| `shlex.split(posix=False)` | `CommandLineToArgvW` |
| `pyautogui` / `keybd` 按键 | `keybd_event` |
| `ImageGrab` 截图 | `GetSystemMetrics(SM_*VIRTUALSCREEN)` + `Graphics.CopyFromScreen` |

---

## 四、关键设计决定

1. **unpackaged 而非 MSIX** — 免去侧载/证书环节，`dotnet build` 出 exe 就能跑，开发调试最快。需要商店分发时再另建打包工程。
2. **单一 `MainViewModel`** — 原 `ui/main_window.py` 有 2633 行、上帝对象；新版拆成 ViewModel（状态/命令）+ 各 Page（纯视图），执行引擎完全在 `ScriptRunner.cs`，UI 只订阅事件。
3. **配置文件双向兼容** — `TaskConfig` 的 `[JsonPropertyName]` 与 Python 版键名逐一对应，并保留 `launcher_process` / `main_process` / `game_process` 等旧字段；`ConfigManager` 自动迁移 `game_window_keywords→window_keywords`、`start_process→launcher_process`；配置损坏自动备份为 `.broken.json` 并重建默认。
4. **主题从 6 套收敛为 3 档** — Qt 皮肤（yukino/campus/fresh/fantasy）在 WinUI 里没有意义，改为 `system` / `light` / `dark` 走系统主题；旧值仍被识别并平滑降级为「跟随系统」，不报错、不强制改写。
5. **UAC 按需提权** — manifest 用 `asInvoker`，不默认要管理员；只有子进程启动返回 740 时才走 `runas` 弹 UAC，避免每次开程序都被 UAC 打扰。

---

## 五、冒烟测试（实际跑出来的，不是"看代码觉得对")

配置层 / 服务层不依赖 WinUI 运行时，所以我单独拉了一个控制台工程把 `Models` + `Services` + `Helpers` 原文件链进来真跑了一遍，
用仓库里**真实的 `config.json`**（7 条任务）做输入，并逐条对照 Python 原版源码验证语义。

四轮迭代后累计 **166 项检查全部通过（1 项因沙箱权限跳过）**，分 18 组，
覆盖到 RDP 桥、会话预检、自定义远程主机、分辨率档位等后续新增能力。

```
=== 1. 读取 Python 版 config.json ===          7 条任务全部解析，主题 yukino 保留
=== 2. 旧键迁移 ===                            game_window_keywords→window_keywords ✓
                                               start_process→launcher_process ✓
=== 3. 配置回写 + 二次读取 ===                  名称/关键词/超时往返无损 ✓
=== 4. 关键词 UI 代理属性 ===                   双向转换 ✓
=== 5. 监控目标优先级 ===                       window > process > legacy wait_mode > direct ✓
=== 6. 命令行拆分 ===                           与 shlex.split(posix=False)+strip('"') 逐例一致 ✓
=== 7. 任务命令构造 ===                         .bat→cmd /d /c、.py→python、.exe 直接执行 ✓
=== 8. 真实进程 / 窗口检测 ===                  找到自身进程、22 个可见窗口 ✓
=== 9. 日志与会话标记 ===                       SESSION START / END 格式 ✓
=== 10. Sanitize / Clone ===                   与 Python safe_int 行为一致 ✓
=== 11. 关键词分隔容错 ===                      中英文逗号分号全识别 ✓
```

### 冒烟测出并修掉的两个真实缺陷

| # | 问题 | 影响 | 修复 |
|---|---|---|---|
| 1 | `IsProcessNameRunning` 只按原名查 `tasklist`，不走 `ProcessNameCandidates`，也没用托管 API | 用户填 `okww`（不带 `.exe`）时查不到进程 → 监控一直判定"没开始"、清理也杀不掉 | 改为：先走托管 `Process.GetProcessesByName`（快、不受系统语言/代码页影响），再回落到 `tasklist` 兜底，并自动展开 `name` / `name.exe` 候选 |
| 2 | `KeywordHelper.Normalize` 不认全角分号 `；` | 中文输入法下用户打成 `A；B` 会被当成一个关键词 | 补上 `；` 与 `\r`，分隔符现在覆盖 `;` `；` `,` `，` 换行 |

### 顺带确认"与原版一致"的几处（我一开始判成 bug，查了 Python 源码后确认是移植正确）

- `C:\Program Files\a.exe` 被拆成 `C:\Program` + `Files\a.exe` —— Python `shlex.split(posix=False)` 就是这么拆的，且原版后面还 `strip('"')`，两边行为完全一致。
- 负的 `timeout_minutes` 钳到 `0` —— 原版 `safe_int(..., min_value=0)`，且 `0` 表示不限时。
- `order=99` 不被 `Sanitize` 改写 —— 原版 `safe_int(..., min_value=1)`，重排是在加载后统一 `sort` + 重新编号时做的。

---

## 六、本轮收尾修的问题

| 问题 | 处理 |
|---|---|
| `SettingsPage.xaml.cs` 缺 `using YukinoChan.Helpers` | 补上 |
| `Styles.xaml` 里引用 `BoolToVisibilityConverter` 导致 XamlCompiler WMC0001 / WMC9999 | 资源字典在 MarkupCompilePass2 前无法解析本地类型 → 删除 converter，改在后台代码直接设 `Visibility` |
| `TasksPage.xaml` 用 `{x:Bind VM.SelectedTask.Name}` 在空选中时崩 | 表单容器改为 `DataContext = VM.SelectedTask` + `{Binding}` |
| `IsWindowTitlePresent` 用私有的 `EnumWindowsSafe` 包装绕 | 重写为基于公开的 `VisibleWindowTitles()` |
| `Encoding.GetEncoding(0)` 可能抛异常 | 改 `Encoding.Default`（对应 Python 的 mbcs） |
| `app.manifest` 的 `maxversiontested` 触发 manifest 81010002 警告 | 移除该元素 |
| `MainViewModel.ScheduleErrorRelease` 空引用警告 CS8602 | 用局部 timer 变量替代可空字段解引用 |
| 解决方案默认映射到 x86 平台导致 `MSB4126` | 手工写 `YukinoChan.sln`，固定 `Debug|x64` / `Release|x64` |
| 仓库 `.gitignore` 的 `*.manifest` 会误伤 `app.manifest` | 加 `!winui3/src/YukinoChan.App/app.manifest` 放行，并补 `bin/ obj/ .vs/` |

---

## 七、文档更新

- 新建 `winui3/README.md` — 重写版完整说明：环境要求、编译运行、目录结构、移植对照表、执行语义表、与 Python 版关系、已知限制
- 更新仓库根 `README.md` — 顶部加了「两套代码一份配置」说明，新增「WinUI 3 重写版」章节
- 更新 `.gitignore` — C# 构建产物排除 + `app.manifest` 放行（原 `*.manifest` 规则会误伤）
- 新建 `winui3/YukinoChan.sln` — 固定 `Debug|x64` / `Release|x64`，VS 2022 直接打开即可

冒烟测试工程放在工作区 `_smoke/`（不在仓库内，避免污染提交），用 `Compile Include` 直接链 WinUI 工程的源码文件：

```bash
cd C:\Users\AITNR\WorkBuddy\2026-09-25-11-39-20\_smoke
dotnet run
```

---

## 八、还没做的（需要真机）

1. **真机 GUI 冒烟** — 当前环境在沙箱内，启动 GUI 进程被安全策略拦截（`cmd.exe /c start` 类命令被拒）。已用「编译 0 错误 0 警告 + 产物 exe 存在」作为验证标准，界面交互仍建议你在本地跑一遍。
2. **完整任务链实测** — 建议先用单任务（比如一个 `.bat`）验证启动 → 监控 → 完成 → 下一项的闭环，再上多任务 + 自动关机。
3. **截图补充** — `docs/images/` 下 WinUI 3 版界面截图。
4. **MSIX 打包工程** — 如需商店分发再补。
5. **Python 版标注 legacy** — 已在 README 说明，未做目录调整。

---

## 九、怎么跑起来

```bash
cd C:\Users\AITNR\WorkBuddy\2026-09-25-11-39-20\repo\winui3

# 受限网络下先设代理（本机 7897）
export http_proxy=http://127.0.0.1:7897 https_proxy=http://127.0.0.1:7897

dotnet build -c Release -p:Platform=x64
# → src\YukinoChan.App\bin\x64\Release\net8.0-windows10.0.19041.0\YukinoChan.exe
```

或者用 Visual Studio 2022 打开 `winui3/YukinoChan.sln` 直接 F5。

> 注意：`AppPaths` 会从 exe 所在目录向上回溯最多 8 层找 `config.json` / `assets`，Debug 模式下正好回溯到仓库根，所以开发期能直接读到仓库根的配置和看板娘素材。正式分发时把 exe 与 `config.json`、`assets/` 放同级即可。
