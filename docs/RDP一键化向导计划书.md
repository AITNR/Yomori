# 「本地多用户远程」一键化向导 计划书

> 早期 v1.0 提案，部分做法已被后续方案替代。当前操作查[快速上手](../README.md#快速上手)与[代理预检](../llmdoc/environment/preflight.mdx)。下文不是操作授权，也不作为可直接执行的步骤。

| 项 | 内容 |
|---|---|
| 文档版本 | v1.0 |
| 日期 | 2026-10-25 |
| 目标项目 | Yomori（WinUI 3，`repo/winui3/src/Yomori.App/`） |
| 参照来源 | BetterGI《本地远程多用户后台挂机指南》（2026-08-01） |
| 本文件状态 | 仅规划，未修改任何项目文件 |

---

## 1. 背景与目标

### 1.1 教程的原始流程

BetterGI 教程要求用户手工完成 6 个环节：

1. 临时禁用全部安全软件（含 Defender），否则安装被拦截；
2. 从 GitHub 下载 `RDPW_Installer.exe`，以管理员身份运行，等待控制台窗口自行结束；
3. 检查 `C:\Program Files\RDP Wrapper` 下五个文件是否齐全；
4. 打开 `RDP_CnC.exe`，确认状态全绿（`termsrv ver.` 有值、`[support level]` 为 `Fully Supported`），否则点 `Update INI` 与 `Restart TermService`；
5. 新建 Windows 用户（建议管理员权限并设置密码），切换账户登录一次完成初始设置；未授予管理员权限时还需手动加入 `Remote Desktop Users` 组；
6. 用 `mstsc` 或第三方客户端连接 `127.0.0.2`（不可用 `127.0.0.1`），分辨率 1920×1080。

教程正文之后还有 9 条 Q&A，覆盖版本判定、版本不支持、空密码限制、连接数上限、视角无法转动、最小化失效、组合键、息屏停运、频繁断连提醒。

### 1.2 目标

将上述 6 个环节与 9 条 Q&A 中的可判定项，收敛为**一个向导页 + 一次点击 + 一次必要的人工配合（关闭安全软件）**。全部后续状态由程序自行判定、自行修复、失败时给出确定出路，不要求用户理解 `termsrv.dll`、`rdpwrap.ini`、`Remote Desktop Users` 等概念。

### 1.3 三个设计前提（已确认）

| 决策点 | 结论 |
|---|---|
| 落点 | Yomori 内置向导页（NavigationView 新增一项） |
| 账号密码 | 用户在向导中填写，密码非空强制校验 |
| 载荷来源 | 运行时从 GitHub 下载安装器与最新 `rdpwrap.ini`，不随包分发 |

---

## 2. 现场实测基线（本机，2026-10-25，只读采样）

本节数据用于校准计划，同时说明为何「注册表自动化」是必需的，而非可选项。

| 观测项 | 实测值 | 含义 |
|---|---|---|
| `termsrv.dll` 产品版本 | `10.0.26100.8875` | 当前系统补丁水位 |
| `rdpwrap.ini` 最高精确段 | `[10.0.26100.33438]` | ini 最后修改于 2026-10-03 |
| ini 是否含 `10.0.26100.8875` | **否**（精确段 103 个，无 8875） | 按教程 Q&A 1 的判据，当前处于**不受支持**状态，需重新取 ini 或补偏移 |
| `TermService\Parameters\ServiceDll` | `%ProgramFiles%\RDP Wrapper\rdpwrap.dll` | Wrapper 已接管 TermService |
| `ServiceDllUnloadOnStop` | `1` | 停止服务即卸载 DLL |
| `Terminal Server\fDenyTSConnections` | `0` | 远程桌面已启用 |
| `Terminal Server\fSingleSessionPerUser` | `1` | 每用户单会话 |
| `Policies\...\Terminal Services\fSingleSessionPerUser` | `0` | 策略侧已解除「限制到单独会话」 |
| `RDP-Tcp\UserAuthentication` | `0` | NLA 已关闭 |
| `RDP-Tcp\SecurityLayer` | `1` | 协商安全层 |
| `RDP-Tcp\MaxInstanceCount` | `4294967295`（0xFFFFFFFF） | 已被改写为无上限 |
| `Lsa\LimitBlankPasswordUse` | `1` | 保持默认，未走 Q&A 3 的危险改法 |
| `Remote Desktop Users` 成员 | `AITNR\bh3`、`AITNR\zdh` | 已存在两个挂机账户 |
| Defender 实时保护 | `False` | 当前关闭 |
| 3389 监听连接数 | `2` | 服务在运行 |

**结论**：本机已跨越「安装」阶段，处在「版本漂移导致不受支持」这一最高频的失效场景。因此向导必须把「版本漂移检测与修复」作为一等公民，而不是把安装当作主线。

---

## 3. 范围与非目标

### 3.1 范围内

- RDP Wrapper 安装、INI 更新、支持状态判定与偏移补丁；
- TermService 重启与会话级参数配置（含注册表）；
- 挂机账户创建、分组、可选的登录界面隐藏；
- 一键连接（.rdp 生成 + 凭据预存）；
- 上述全部动作的备份、回读校验与一键回滚。

### 3.2 非目标

- 不接管 BetterGI 自身安装与运行（仅提供「已配置完成，可去安装」的出口）；
- 不处理「息屏后停运」的物理层问题（教程 Q&A 8：需 HDMI 线或显卡欺骗器，程序无法代劳，仅做检测提示）；
- 不实现绝对鼠标模拟以解决游戏视角问题（Q&A 5，属协议固有行为）；
- 不修改 `Lsa\LimitBlankPasswordUse`（见 §5.4 禁止项）；
- 不替代用户关闭安全软件这一人工步骤（Tamper Protection 无法编程关闭）。

---

## 4. 总体方案

### 4.1 结构分层

```
Views/RdpSetupPage.xaml(.cs)     纯展示 + 交互，不含任何判定逻辑
ViewModel/RdpSetupViewModel.cs   状态机驱动、进度与日志聚合
Models/RdpSetup/*.cs             纯 .NET：预检判定、注册表计划、ini 解析、.rdp 生成
Services/RdpSetupActionRunner.cs 外部动作执行（进程/下载/服务），全部返回 ActionResult
```

**硬约束（沿用项目既有教训）**：`Models/` 下不得出现任何 `Microsoft.UI.Xaml` 类型，否则 `_smoke` 无法通过 `Compile Include` 链接；注册表访问经 `IRegistryStore` 接口抽象，生产实现用 `Microsoft.Win32.Registry`，冒烟实现为内存字典，避免测试进程因权限失败。

### 4.2 状态机

六个阶段，每阶段输出 `Skipped / Succeeded / Failed(reason) / NeedUser(action)` 四态。任一阶段 `NeedUser` 时向导暂停但界面可用，用户处理后点「继续」从该阶段重入；`Failed` 不阻断后续只读阶段，但阻断依赖阶段。

```
[0] 预检 ──> [1] 载荷 ──> [2] 安装 ──> [3] 服务与注册表 ──> [4] 账户 ──> [5] 连接
     └──────────── 任一步可单独重入（幂等） ────────────┘
```

---

## 5. 分步细则

### 5.1 步骤 0：预检（只读，进页面自动执行）

采集项：

| 项 | 手段 |
|---|---|
| 是否管理员 | `WindowsIdentity.GetCurrent()` 判 `Administrator` |
| 系统版本与 Build | `Environment.OSVersion` + `RtlGetVersion` |
| `termsrv ver.` | 读 `C:\Windows\System32\termsrv.dll` 的 `FileVersionInfo.ProductVersion`（不要求用户看属性） |
| Wrapper 五文件 | `RDP_CnC.exe`、`RDPWInst.exe`、`rdpwrap.dll`、`rdpwrap.ini`、`update.bat` |
| INI 是否含当前版本 | 逐行精确匹配 `[<ver>]` 段（注意 `-SLInit` 段不算支持） |
| TermService 状态与 3389 监听 | `ServiceController` + `GetExtendedTcpTable` |
| 挂机账户是否存在、组归属 | `NetUserGetInfo` / 组成员枚举 |
| Defender 实时保护 | `MpComputerStatus`（WMI），仅用于提示 |

输出：一张「现状面板」+ 每阶段初始状态。**此阶段不写任何内容。**

### 5.2 步骤 1：载荷

- 下载 `RDPW_Installer.exe`（release v1.8.9.9）与最新 `rdpwrap.ini` 至 `%ProgramData%\Yomori\rdpw\`；
- 记录 SHA256 与下载来源 URL 到日志（便于事后追责与排障）；
- 失败分支：展示目标路径并提示手动放置，向导轮询该路径（每 2 秒，上限 5 分钟），检测到合法文件即继续；
- 支持自定义镜像前缀（GitHub 直连不稳时的逃生口）。

### 5.3 步骤 2：安装

- 前置拦截：检测 Defender 实时保护为开启时，弹出**不可跳过**的说明页（教程要求临时禁用全部安全软件），提供「我已完成」按钮；
- 以管理员身份启动安装器，`WaitForExit`，超时阈值 180 秒；
- 校验五文件齐全（缺任何一个即判失败，提示重跑并附「安装前准备」检查项）；
- 用步骤 1 下载的 ini 覆盖现网 ini（覆盖前备份原文件至 `backup\`），替代教程的 `Update INI` 按钮；
- 若五文件已齐且版本匹配，本步直接 `Skipped`。

### 5.4 步骤 3：服务与注册表（本次新增的核心）

#### 5.4.1 注册表操作清单（必需项）

| # | 键路径 | 值名 | 类型 | 目标值 | 本机现状 | 说明 |
|---|---|---|---|---|---|---|
| R1 | `HKLM\SYSTEM\CurrentControlSet\Control\Terminal Server` | `fDenyTSConnections` | DWORD | `0` | 0 | 启用远程桌面 |
| R2 | `HKLM\SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services` | `fDenyTSConnections` | DWORD | `0` | 0 | 策略侧同值，否则被策略覆盖 |
| R3 | `HKLM\SYSTEM\CurrentControlSet\Control\Terminal Server` | `fSingleSessionPerUser` | DWORD | `1` | 1 | 每用户单会话（多用户并发前提） |
| R4 | `HKLM\SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services` | `fSingleSessionPerUser` | DWORD | `0` | 0 | 解除「限制到单独会话」 |
| R5 | `...\Control\Terminal Server\WinStations\RDP-Tcp` | `UserAuthentication` | DWORD | `0` | 0 | 关闭 NLA，回环地址 + 本地账户场景必需 |
| R6 | `...\WinStations\RDP-Tcp` | `SecurityLayer` | DWORD | `1` | 1 | 协商安全层 |
| R7 | `...\WinStations\RDP-Tcp` | `PortNumber` | DWORD | `3389` | 3389 | 允许自定，改动须同步防火墙与连接串 |
| R8 | `HKLM\SYSTEM\CurrentControlSet\Services\TermService\Parameters` | `ServiceDll` | EXPAND_SZ | `%ProgramFiles%\RDP Wrapper\rdpwrap.dll` | 同值 | 由安装器写入；向导负责**校验**而非写入 |
| R9 | 同上 | `ServiceDllUnloadOnStop` | DWORD | `1` | 1 | 停止服务即卸载 DLL |

#### 5.4.2 注册表操作清单（兼容/优化项，可选勾选）

| # | 键路径 | 值名 | 类型 | 目标值 | 说明 |
|---|---|---|---|---|---|
| O1 | `HKLM\SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services` | `MaxIdleTime` | DWORD(ms) | `0` | 空闲不自动注销（挂机会话必需） |
| O2 | 同上 | `MaxDisconnectionTime` | DWORD(ms) | `0` | 断开不自动注销 |
| O3 | 同上 | `MaxSessionTime` / `MaxLogonTime` 等其余限制值 | — | `0` | 若存在则归零，统一处理 |
| O4 | `HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon\SpecialAccounts\UserList` | `<挂机用户名>` | DWORD | `0` | 隐藏账户，保持宿主登录界面干净；键可能不存在，需创建 |
| O5 | 同上 | `AITNR`（当前账户） | DWORD | 不写 | 明确不隐藏宿主账户 |

#### 5.4.3 禁止修改项（写入「绝不触碰」清单并在 UI 声明）

| 键 | 原因 |
|---|---|
| `HKLM\SYSTEM\CurrentControlSet\Control\Lsa\LimitBlankPasswordUse` | 教程 Q&A 3 的第二种解法，等于允许空密码远程登录，存在重大安全风险。向导改用「密码非空强校验」从根上规避 |
| `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System\LocalAccountTokenFilterPolicy` | 与本流程无关，属远程管理范畴，避免扩大攻击面 |
| `...\WinStations\RDP-Tcp\MaxInstanceCount` | 由 Wrapper 在加载时改写，手工写入会与 Wrapper 行为冲突 |

#### 5.4.4 技术要点

- `MaxInstanceCount` 现网值为 `4294967295`，超出 `int` 范围；写 DWORD 时必须 `unchecked((int)0xFFFFFFFF)`，否则抛 `OverflowException`。这是本项唯一已知的数值陷阱。
- 显式指定 `RegistryView.Registry64`，避免将来 AnyCPU 化后在 32 位视图误读。
- `EXPAND_SZ`（R8）与 `DWORD` 混用，读写必须按 `RegistryValueKind` 分派，不可统一当字符串处理。
- `SpecialAccounts\UserList` 键不存在时须逐级创建，创建后回读确认。

#### 5.4.5 注册表事务层（RdpRegistryTx）

单次「应用」的生命周期固定为五段：

1. **快照**：导出涉及键为 `.reg` 文件至 `%ProgramData%\Yomori\rdpw\backup\<时间戳>.reg`；
2. **比对**：逐项读取当前值，与目标值相同则标记 `NoChange` 并跳过写入（幂等，避免无意义写入）；
3. **写入**：逐项写并立即回读，回读值不等于目标值即判该项失败；
4. **补偿**：任一项失败时，只回滚已写入的项（按快照还原，含「原本不存在则删除值」的语义）；
5. **收敛**：全部成功后**统一**调用一次 `Restart TermService`，不允许每项各重启一次。

约束：

- 全部走 `Microsoft.Win32.Registry`，禁止 `reg.exe` / `regedit` 子进程（前者字符串拼接易被路径特殊字符破坏，后者会弹界面）；
- 每个外部动作记录退出码 / 异常类型名（WinRT 异常 `Message` 可能为空串，日志必须带类型）；
- 快照文件名与 UI 日志双向可追溯：日志中写明备份文件路径。

#### 5.4.6 支持状态判定与修复

判定不依赖 `RDP_CnC` 界面状态（其渲染结果不可编程读取），改为三条合取：

1. `ServiceDll` 指向 Wrapper DLL 且文件存在；
2. `rdpwrap.ini` 含 `[<termsrv ver.>]` 精确段；
3. `TermService` 重启后 `Running` 且 3389（或自定义端口）处于监听。

不满足时的修复阶梯（与教程 Q&A 2 对齐）：

| 阶梯 | 动作 |
|---|---|
| L1 | 重新下载最新 `rdpwrap.ini` 覆盖 |
| L2 | 下载 `RDPWrapOffsetFinder.exe`，执行 `.\RDPWrapOffsetFinder.exe C:\Windows\System32\termsrv.dll`，将其输出追加至 ini 末尾**并补一个换行**（教程明确要求） |
| L3 | 仍不匹配则判「本机版本暂不支持」，给出官方社区入口，不伪造成功 |

Windows 更新会改变 `termsrv ver.`，故本步骤每次进入页面都重跑判定，属于常态而非异常。

### 5.5 步骤 4：账户

- 输入用户名、密码；**密码非空硬校验**（Q&A 3 的根因即空密码）；
- 创建方式二选一：`NetUserAdd`（推荐，可一次带密码与标志位）或 `DirectoryEntry`；
- 组归属：勾选「管理员」则加 `Administrators`；无论是否管理员，一律加 `Remote Desktop Users`（把教程的「可选步骤」直接内联，用户无需知道这个概念）；
- 同名账户已存在：提供「复用现有」与「重置密码」两个分支，均需二次确认；
- 首次登录：教程要求「切换账户登录一次」。自动化方案为**以第 5 步的 RDP 连接当首次登录**，用户无需切账户；
- 可选项：按 O4 隐藏该账户于登录界面。

### 5.6 步骤 5：连接

- 生成 `.rdp` 文件（`%ProgramData%\Yomori\rdpw\<user>.rdp`）：

```
full address:s:127.0.0.2:<port>
desktopwidth:i:1920
desktopheight:i:1080
screen mode id:i:1
authentication level:i:0
prompt for credentials:i:0
```

- 地址必须是 `127.0.0.2` 起（`127.0.0.1` 无效，教程明确）；
- 凭据预存：`CredWrite`（走 Windows 凭据管理器，与项目既有密码纪律一致）或用户勾选「每次输入」；
- 连接方式两档：调 `mstsc` 打开生成的 rdp 文件；或接入 Yomori 现有 FreeRDP 多画面通道连 `127.0.0.2`；
- 成功判据：会话建立（进程存活 + 登录成功事件），失败回到 §5.4.6 阶梯。

---

## 6. 工程纪律（沿用项目既有教训）

| 教训 | 本方案的对应约束 |
|---|---|
| 跨线程改绑定导致 `0x8001010E` 与进程崩溃 | 状态机、注册表、进程调用全部在 `Task.Run` 内完成，回 UI 只在 `RunOnUiThreadAsync` 收口一次 |
| WinRT 异常 `Message` 常为空串 | 所有 catch 记录 `ex.GetType().FullName` + `HResult` |
| `Models` 引用 XAML 导致冒烟编译失败 | `Models/RdpSetup/*` 只引用 BCL；UI 状态用枚举/字符串传递 |
| 一次性 `DispatcherQueueTimer` 被 GC 回收 | 手动放置轮询定时器必须挂字段 |
| 程序运行中 build 必失败 | 本功能验收期间要求用户完全退出主程序 |
| 同族缺陷反复复发、改一处看一处 | 每个里程碑只增一步，改完**实跑 ≥30 分钟**才算通过 |
| 严重操作缺回滚 | 注册表全部走 §5.4.5 事务层，安装器保留 `RDPW_Uninstaller.exe` 并做「卸载回滚」入口 |

---

## 7. 冒烟与验收

### 7.1 纯逻辑冒烟（进 `_smoke`，不触碰注册表与磁盘）

| 断言 | 内容 |
|---|---|
| S1 | `ini` 解析：给定 `[10.0.26100.33438]` 与 `-SLInit` 混排样本，精确匹配只认前者 |
| S2 | 注册表计划生成：给定内存快照，输出 `NoChange` / `Write` 分类正确，幂等重跑产出 0 项写入 |
| S3 | 回滚语义：值为「原本不存在」时回滚动作是删除该值而非写空串 |
| S4 | `.rdp` 生成：端口、分辨率、地址前缀齐备；`127.0.0.1` 输入被拒绝 |
| S5 | 密码校验：空串、纯空格、与用户名相同三类均判失败 |
| S6 | DWORD 边界：`0xFFFFFFFF` 写入不抛 `OverflowException` |

### 7.2 实机验收

1. 干净 Win11 24H2（未装 Wrapper）：从零点到底，人工干预次数 = 1（关闭安全软件），点击次数 ≤ 3；
2. 版本漂移场景（本机当前状态）：点击后自动走 L1→L2 修复至监听恢复；
3. 回滚：点击「卸载回滚」后，`ServiceDll` 还原为 `%SystemRoot%\System32\termsrv.dll`，R1–R7 恢复快照值，`RDP Wrapper` 目录可删除；
4. 稳定性：配置完成后连续 30 分钟会话不掉、无新增崩溃日志（沿用项目铁律）。

---

## 8. 风险与合规

| 风险 | 应对 |
|---|---|
| 第三方补丁工具被安全软件误报 | 运行时不随包分发，按需下载并展示来源 URL 与哈希；页面常驻免责声明（照搬教程原文语义） |
| Windows 更新打破 Wrapper | 每次进入页面重跑 §5.4.6 判定，属常态修复路径 |
| 与 BetterGI「桌面分身」冲突 | 页面明示：桌面分身本身即 RDP 方案，二者择一 |
| 重启 TermService 踢掉现有会话（含 Yomori 自身连接） | 该步前弹确认框，明确列出将被断开的会话数 |
| 许可证 | 项目自 2026-10-25 起为 GPL-3.0；RDP Wrapper 为开源项目，运行时下载不引入随包分发义务；`THIRD-PARTY-NOTICES` 增加一条说明项（来源链接 + 不随包分发声明） |
| 修改系统级注册表 | 全部有快照、有回读、有回滚；UI 在应用前列出**完整变更清单**供用户确认 |

---

## 9. 分期与里程碑

| 里程碑 | 内容 | 交付判据 |
|---|---|---|
| M0 | 本计划书确认 | 用户签字（口头确认即可） |
| M1 | 只读预检页 + 现状面板 | 零写操作，能准确复现 §2 的采样结果 |
| M2 | 注册表事务层 + R1–R7 写入 + 快照/回滚 | 冒烟 S2/S3/S6 绿；实机写入与还原各一轮 |
| M3 | 载荷下载 + 安装 + ini 更新 + 支持判定（L1/L2） | 版本漂移场景（本机）修复成功 |
| M4 | 账户创建 + 分组 + O4 隐藏 + `.rdp` 生成与连接 | 冒烟 S4/S5 绿；实机连入挂机会话 |
| M5 | 卸载回滚入口 + 文档 + 免责 + 干净机验收 | §7.2 全四项通过 |

M1 先行的理由：只读阶段风险为零，却能验证全部判定逻辑是否准确——判定错了，后面所有自动化都是在错的前提上写注册表。

---

## 10. 待确认事项

1. 目标系统范围：仅 Win11 24H2+，还是覆盖 Win10 / Win11 全系（影响 INI 与偏移修复策略的复杂度）。
2. 端口是否开放给用户自定（默认定死 3389 可减少防火墙与连接串的联动改动）。
3. 连接方式：调系统 `mstsc`，还是接入 Yomori 现有 FreeRDP 多画面通道。
4. O1–O4 优化项是否默认勾选，还是全部默认关闭、由用户显式开启。
5. 是否需要一个「仅修复」模式（不重装、只做版本漂移修复）——本机当前即属此类，建议必备。

---

## 附录 A：教程 Q&A 覆盖矩阵

| Q&A | 主题 | 向导覆盖情况 |
|---|---|---|
| 1 | `termsrv ver.` 为空 / 如何判定支持 | 完全覆盖：程序自动读取版本并匹配 ini |
| 2 | Not Support / 更新后失效 | 完全覆盖：L1→L2→L3 阶梯 |
| 3 | 用户帐户限制（空密码） | 完全覆盖：密码非空强校验，且明令不碰 `LimitBlankPasswordUse` |
| 4 | 连接数已达上限 | 覆盖：由 §5.4.6 三判定间接保证 |
| 5 | 游戏中无法转视角 | 不覆盖（协议固有行为），页面说明 |
| 6 | 最小化后异常 | 不覆盖（使用习惯），页面说明 |
| 7 | 组合键（全屏才能用） | 部分覆盖：`.rdp` 默认全屏，说明 |
| 8 | 息屏后不运行 | 不覆盖（物理层），仅检测并提示需 HDMI / 欺骗器 |
| 9 | 频繁断连提醒 | 部分覆盖：说明去脚本仓库取 `1Remote_RDP_Autoreconnection` |

## 附录 B：回滚脚本结构（示意，非最终实现）

```
1. 读取 backup\<ts>.reg 中记录的键值
2. 对每项执行 RestoreValue(path, name, kind, value|absent)
3. ServiceDll 强制还原为 %SystemRoot%\System32\termsrv.dll
4. Restart TermService
5. 回读全部项，与快照逐项比对，输出差异报告
6. 差异为零才允许用户删除 C:\Program Files\RDP Wrapper
```
