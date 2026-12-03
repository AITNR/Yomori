# 首次启动初始化向导计划书（2026-12-03）

> 背景：旧的「首次启动引导」（7 步、只读介绍、可跳过）已按用户决定完全删除（commit `c273b96`）。
> 本计划书设计**替代它的新流程**：首次启动弹出一个**独立窗口**做初始化，**不可跳过**，
> 核心目标是把 RDP 解锁在首次启动时自动跑到位，而不是介绍界面。
>
> 状态：**已实现（2026-12-03）**。分四阶段完成，每阶段单独提交推送，见文末 §9。

---

## 0. 需求复述（逐条对齐）

| # | 需求 | 本计划的落点 |
|---|------|--------------|
| 1 | 第一次启动时弹出窗口，**无法跳过** | 独立 `InitWizardWindow`，首次启动判据见 §2；无「跳过 / 取消」按钮，`Esc` 不生效；关闭键 = 退出程序（§2.3） |
| 1 | 第一页：欢迎 | §4.1 |
| 2 | 第二页：提醒关杀软 / 放行拦截通知，**进入下一步前必须确认** | §4.2，确认勾选才解锁「下一步」（按用户偏好用 `ToggleSwitch` 勾选开关，不是弹窗二次确认） |
| 3 | 第三页：先检测系统 RDP 是否被精简 | §4.3 + §5.2（**新增能力**，现有代码无此检测） |
| 3 | 未精简 → 自动检测 RDP 解锁四项是否全绿 | §4.3，复用 `RdpReadOnlyDetector.Detect()` |
| 3 | 不全绿 → 自动测速选线路 → 自动解锁 | §4.4，复用 `RdpAccelerationProbe` + `RdpUnlockService.UnlockAsync` |
| 3 | 前三项未通过自动重试：**首次 + 重试 3 次 = 最多 4 次解锁**；都失败报原因 | §4.4 重试矩阵 |
| 3 | 全部通过 → 第四步 | §4.4 |
| 3 | **只有第四项未通过** → 第 3.5 步：输入 INI 栏；左上「获取 ini」跳转 issues；右侧显示当前 `termsrv.dll` 版本 | §4.5 |
| 4 | 第四页：完成，提示「通道管理添加通道 / 任务执行编排任务」 | §4.6 |

「四项」固定指现有 `RdpReadOnlyDetector.Detect()` 的 `Items` 顺序：
1. Wrapper（ServiceDll 是否指向 rdpwrap.dll）
2. Service（TermService 是否 RUNNING）
3. Listener（WinStation 里 RDP-Tcp 是否监听）
4. Support（本机 rdpwrap.ini 是否覆盖当前 termsrv.dll 版本）—— 即「第四项」

---

## 1. 总览：状态机

```
首次启动？──否──> 正常进主窗口，向导不出现
   │是
   ▼
[1 欢迎] ──下一步──> [2 杀软提醒] ──勾选确认+下一步──> [3 初始化检测]
                                                        │
                      ┌─────────────────────────────────┼──────────────────┐
                      ▼                                 ▼                  ▼
               RDP 被精简                    四项全绿            有未通过项
               → 原因页（不写完成）          → 直接到 [4]      （自动测速+解锁，首次+3 次重试）
                                                                  │
                                          ┌───────────────────────┼────────────────┐
                                          ▼                       ▼                ▼
                                    前三项有未通过          全绿 → [4]        仅第四项未通过
                                    （重试 <3 次则继续，共 4 次解锁）              → [3.5 输入 INI]
                                          │                                        │
                                    4 次都失败 → 原因页              写入成功且全绿 → [4]
                                    （不写完成）                      写入仍不过 → 留在 3.5 报错
                                                                      （用户可改文本再提交）
                                                                                     │
                                                                               [4 完成]
                                                                             写 init.json completed=true
                                                                             关闭向导，进入主窗口
```

**关键原则**：
- `[4 完成]` 是**唯一**写 `completed=true` 的地方，也只有 RDP 解锁真正成功（或初始就全绿）才能到这一页
- 精简 / 4 次失败 → 原因页**不写完成**，下次启动重来；用户可用关闭键退出程序，但下次仍会弹
- 没有「跳过但记住已完成」这条路径（用户明确选择）

---

## 2. 首次启动判据与窗口行为

### 2.1 判据：独立状态文件，不用 `config.json`

刚删掉的旧引导用 `ConfigManager.WasCreated`（config.json 不存在 = 全新安装）。本计划**不复用**它：
- 安装器/部署路径可能在向导之前生成 config.json，会吞掉弹窗；
- 向导中途强退时 config.json 已落盘，下次不再弹 —— 与「不可跳过」冲突。

新判据：`BaseDir/init-wizard.json`（`AppPaths.BaseDir`）

```json
{ "version": 1, "completed": true, "finishedAt": "2026-12-03T..." }
```

- 文件不存在 / `version` 不匹配 / `completed != true` → 弹向导
- **只有 `[4 完成]` 点「完成」时才写 `completed=true`**；精简 / 解锁失败的原因页不写，下次启动仍弹
- 服务：`Services/InitWizardState.cs`（纯 .NET，冒烟可直接链，不引用 WinUI），提供 `IsPending()` / `MarkCompleted()` / 读回校验
- 写入失败不能阻塞：记日志、提示用户，但**不写 completed** → 下次还会弹（宁可多弹一次也不放过初始化）

### 2.2 触发时机

`App.OnLaunched`：`MainWindow.Activate()` 之后、`ViewModel.Initialize()` 之后，用 `DispatcherQueue.TryEnqueue(Low)` 延后一拍检查并弹窗（与旧引导同一时序理由：等布局完成）。排除条件：
- `Program.EmbedVmArgs is not null`（M5/M6 自检、代理路径）
- 代理模式（`AppPaths.AgentMode`）
- `--rdp-diagnose` 等 CLI 分支（在 `Program.Main` 里已分流，走不到 OnLaunched）

### 2.3 窗口形态与「无法跳过」的边界【已确认】

形态：独立 `Window`（`Views/InitWizardWindow.xaml(.cs)`），主窗口照常建好但向导显示期间**不 Activate / 禁用输入**。

- 无「跳过」「取消」按钮；`Esc` 不生效
- **窗口关闭键 = 退出程序**（用户确认）：`AppWindow.Closing` 里不 Cancel，直接 `Application.Current.Exit()` 关闭整个应用 —— 不写 `completed`，下次启动仍弹
  - 文案上要在关闭键附近（或原因页）说清：「关闭窗口将退出程序，下次启动会重新初始化」，避免用户以为关掉就等于完成
  - 不做额外的「退出程序」按钮（用户选的是「关闭键=退出」，不是加按钮）
- 失败页（精简 / 4 次失败）**没有「完成」按钮**（用户确认），只有「重试初始化」；想离开只能用关闭键退出程序，下次仍弹

### 2.4 多窗口纪律（复用既有踩坑）

- 向导自己的 `ContentDialog`/弹窗必须挂它的 `XamlRoot`，不走 `DialogHelper` 全局闸门（那是主窗口的）
- 向导里所有 UI 更新在向导自己的 `DispatcherQueue` 上；探测/下载/解锁丢 `Task.Run`，进度经 `DispatcherProgress<T>` 或 `RunOnUi` 回线程 —— 跨线程改绑定 = `0x8001010E` → 原生 AV（最高频复发）
- `ContentFrame.Navigate` 后不要立刻测坐标（旧引导的两段式定时器经验）；本向导页面按 XAML 布局直接切换，尽量不做坐标测量

---

## 3. 代码组织

| 层 | 文件 | 职责 | 冒烟可链 |
|----|------|------|----------|
| Models | `Models/InitWizardPlan.cs` | 纯数据：步骤 id、文案常量、重试次数、状态枚举。**不引用任何 Microsoft.UI.Xaml** | 是 |
| Services | `Services/InitWizardState.cs` | init-wizard.json 读写（纯 .NET） | 是 |
| Services | `Services/RdpSystemIntegrity.cs`（**新**） | 「RDP 是否被精简」只读检测 + 缺失项清单（纯 .NET） | 是 |
| Views | `Views/InitWizardWindow.xaml(.cs)` | 独立窗口，承载四个步骤页，步骤切换 / 按钮状态 | 否 |
| Views | `Views/InitWizardController.cs`（可选） | 步骤状态机、异步编排、重试计数；控制器不碰布局细节 | 否 |
| App | `App.xaml.cs` | 首次启动判据 + 弹窗触发 + 完成后回主窗口 | 否 |
| 冒烟 | `_smoke/InitWizardCheck.cs` | 步骤表形状、状态文件往返、精简判据、重试计数、文案锚点、XAML 接线形状 | — |
| 文档 | `winui3/docs/init-wizard-plan-2026-12-03.md` | 本文件 | — |

**不复用、不恢复**已删除的 `OnboardingPlan.cs` / `OnboardingController.cs` / `OnboardingOverlay.xaml(.cs)` —— 那是只读介绍层，与本次「自动跑解锁」的初始化窗口定位不同；只借鉴其时序纪律（见 §2.4）。

---

## 4. 各步骤详细设计

### 4.1 第一页：欢迎

- 标题「欢迎使用 Yomori」+ 一句话定位（不提供游戏内自动化，只编排已有脚本）
- 按钮：「下一步」→ 第二页
- 无「跳过」，无返回（第一步不需要）

### 4.2 第二页：杀软提醒

文案要点（直白、不吓唬）：
- 「接下来程序会自动检测并解锁远程桌面，需要下载组件并修改系统服务」
- 「**在进入下一步之前，请关闭 Windows 安全中心或其他杀毒软件的实时防护；如果弹出拦截通知，请选择放行**」
- 「放行后勾选下面的确认，再点下一步」

交互（按用户明确偏好）：
- 用 `ToggleSwitch`：`我已关闭或已设置为放行杀毒软件` —— 勾选即确认、取消即还原，**不用「按钮 + 二次确认」**
- 「下一步」按钮 `IsEnabled` 绑定该开关的 `IsOn`；未勾选时按钮禁用，并在这行开关下方用 `TextBlock` 写明影响（不堆弹窗）
- 勾选状态不写配置（纯一次性交互）

**与解锁请求的对接**：用户点「下一步」= 人工确认门禁，对应 `RdpUnlockRequest.AntivirusConfirmed = true`（这是现有服务层强制的凭据，见 `Models/RdpReleaseModels.cs`）。第二页不保存这个标记，只在第三步构造 request 时传入；进程内有效，不落盘。

### 4.3 第三页：检测（自动，无用户操作）

进入页面后显示「正在检测…」+ `ProgressRing`，后台线程依次做：

1. **精简检测**（`RdpSystemIntegrity.Check()`）—— 新能力，见 §5.2
   - 精简 → 显示原因页（列缺失项 + 建议，**不写完成**），不继续；出口只有「重试初始化」和关闭键退出程序（§2.3）
   - 未精简 → 继续
2. **四项检测**：`RdpReadOnlyDetector.Detect()`
   - 判定：`snapshot.AllPass`（Wrapper=Installed && Service=Running && Listener=Listening && Support=FullySupported）
   - 全绿 → 直接进第四页
   - 不全绿 → 进 §4.4 自动解锁流程

页面文案要求：检测过程中显示当前在做什么；失败时显示可读原因（复用 `RdpProbeItem.Advice`）。

### 4.4 第三页（续）：自动测速 + 自动解锁 + 重试

**测速选线路**（复用现有能力，不弹 `RdpNodePickerDialog`）：
```csharp
var network = UpdateNetworkSettings.FromConfig(VM.Config);
var nodes = RdpAccelerationProbe.Nodes(VM.Config.RdpAccelerationPrefix);
var ranked = await Task.Run(() => RdpAccelerationProbe.ProbeAsync(nodes, network, ...));
var best = ranked.FirstOrDefault(r => r.Ok) ?? ranked[0];
var acceleration = RdpAccelerationProbe.ToSettings(best);
```
- 页面显示选中节点和延迟（「已选线路：xxx —— 23 ms」）
- 全部不可达也继续：`Disabled` 兜底直连，不阻塞流程（避免「没网就卡死」）

**自动解锁**：构造 request 并调用现有服务：
```csharp
var request = new RdpUnlockRequest {
    AntivirusConfirmed = true,          // 第二页确认
    Acceleration = acceleration,
    // ManualIniText 留空 —— 第四项单独走 3.5 步
};
var result = await Task.Run(() => RdpUnlockService.UnlockAsync(request, network, progress, ct));
```
- `RdpOperationLock` 会挡住并发修改；如果报「已有另一个解锁操作正在进行」，显示原因并停止重试（不是网络问题，重试无意义）
- 进度：`IProgress<RdpProgressInfo>` → `DispatcherProgress<T>` 回向导 UI 线程，显示「第 n/10 步」

**重试矩阵**（关键逻辑，务必按此实现）：

每轮 = 一次 `UnlockAsync` + 一次检测（用 `result.Final` 更好，避免重跑读中间态）。**首次 + 3 次重试 = 最多 4 次解锁**（用户确认）。按结果分派：

| 结果 | 动作 |
|------|------|
| `snapshot.AllPass` | → 第四页 |
| 前三项（Wrapper/Service/Listener）有未通过，且已解锁次数 < 4 | 显示「未完成，正在重试（第 n/3 次）」+ 失败项原因，`Task.Delay(1500)` 后**重新测速并重跑解锁** |
| 前三项有未通过，且已解锁 4 次（首次 + 3 重试） | → 原因页（**不写完成**）：列出 4 次各自的失败项、`RdpStepRecord` 失败原因、`snapshot.Errors`；只有「重试初始化」按钮，无「完成」 |
| **仅第四项未通过**（前三项全绿，Support ≠ FullySupported） | → 第 3.5 步输入 INI |
| 解锁返回 `Success=false` 且失败步骤属于「预检 / 权限 / 互斥锁 / 备份」等**非网络可恢复**原因 | 直接原因页（不写完成），不重试；报告明确原因 |

- 「前三项未通过」按 `Items[0..2].Level != Pass` 判定（Unknown 也算未通过，但要单独提示「读不出来」而非「确定不行」）
- 重试计数在控制器字段里，**不写盘**；向导关闭重来则从 0 计。计数含义：已调用 `UnlockAsync` 的次数，`< 4` 才继续重试（首次 + 3 重试）
- 每轮都重新测速（线路可能抖动），但同一轮内测速结果复用给该轮解锁
- 原因页的「重试初始化」：重置计数为 0、回到第三页重新走完整检测 + 解锁链（不是只重试解锁）

### 4.5 第 3.5 步：输入 INI

触发条件严格限定：**前三项全绿 + 只有第四项（Support）没过**。此时 Wrapper / Service / Listener 都 OK，只是 INI 里缺当前 `termsrv.dll` 构建号的补丁段 —— 正是「指定 INI」的场景。

页面布局（按用户指定）：
```
┌──────────────────────────────────────────────┐
│  第 3.5 步 · 补充 INI 配置                    │
│                                              │
│  获取 ini  ←[HyperlinkButton]   termsrv.dll 版本：10.0.26100.9549 │
│  （左对齐，超链接）              （紧跟在「获取 ini」右侧）        │
│                                              │
│  说明：本机 rdpwrap.ini 没有覆盖上面的版本。   │
│  点「获取 ini」打开 issues，找到与你系统版本   │
│  对应的 [版本号] 补丁段，整段复制到下面。       │
│                                              │
│  ┌────────────────────────────────────────┐  │
│  │ TextBox（多行、可滚动）                  │  │
│  │ 粘贴 [10.0.xxxx.xxxx] 段及其键值行       │  │
│  └────────────────────────────────────────┘  │
│                                              │
│  [提交并继续]                                 │
└──────────────────────────────────────────────┘
```

- 「获取 ini」：`HyperlinkButton` → `https://github.com/stascorp/rdpwrap/issues`（用 `Windows.System.Launcher.LaunchUriAsync`）
- `termsrv.dll` 版本：取检测快照的 `snapshot.TermsrvVersion`（若 `TermsrvVersionText` 非空，并列显示，标注「版本字符串」）—— 现有 `RdpUnlockSnapshot` 已有这些字段
- 提交：
  1. 前台先 `RdpIniMerge.ValidateSubmitted(text, snapshot.TermsrvVersion)` 做版本校验（版本不匹配直接拒绝，**不写盘、不重启服务**，复用既有门槛）
  2. 通过后 `Task.Run(() => RdpUnlockService.ApplyManualIniAsync(text, progress, ct))`
  3. 用 `result.Final` 判定：全绿 → 第四页；仍只有第四项没过 → 页面原地显示错误原因，用户可改文本再提交；前三项变了（不该发生，但要防）→ 回第三页重走解锁
- 不重新测速（这一步只写本地文本，不下载）
- 输入栏要支持 Ctrl+C / 拖动选择（用 `TextBox`，不用 `TextBlock` —— 既有踩坑）

### 4.6 第四页：完成

文案：
- 「初始化完成」
- 「你可以到**通道管理**添加通道，到**任务执行**编排任务」
- 只有 RDP 解锁真正成功才能进这一页，不显示「部分完成」之类的模糊结论

按钮：「完成」
- 写 `init-wizard.json` `completed=true`（这是唯一写入点）
- 关闭向导窗口，Activate 主窗口，导航到首页

---

## 5. 新增能力：RDP 是否被精简的检测

### 5.1 为什么要新增

用户要求「先检测系统的 RDP 是否被精简」。现有代码只有四项检测（`RdpReadOnlyDetector`），
它能在精简系统上给出 Unknown/Fail，但**无法区分「没解锁」和「系统被精简了根本解不了」** ——
后者继续自动解锁是白费 4 次、下载几十 MB 还改注册表。所以需要一个前置只读判据。

### 5.2 判据（`Services/RdpSystemIntegrity.cs`）

纯 .NET 只读检测，返回 `{ IsStripped, Reasons[] }`。候选信号（全部只读，不修改系统）：

| 信号 | 位置 | 精简表现 |
|------|------|----------|
| TermService 注册表键 | `HKLM\SYSTEM\CurrentControlSet\Services\TermService` | 键不存在 |
| `termsrv.dll` 文件 | `%SystemRoot%\System32\termsrv.dll` | 文件不存在 |
| TermService 服务项 | `QueryService`（SCM） | `ERROR_SERVICE_DOES_NOT_EXIST` |
| RDP-Tcp WinStation 支撑 | 现有 `EnumerateSessions` 的报错 | 「系统不支持」类错误 |
| 系统版本 | `Environment.OSVersion` / 注册表 UBR | 预览版/特殊 SKU（只作提示，不单独判精简） |

- **判精简**：前 3 条里任一「不存在」→ `IsStripped=true`，列出具体缺失项
- **不判精简**：文件/键都在，只是状态不对（服务停止、Listener 没起来）→ 交给四项检测和解锁流程
- 读不到（权限不足 / 异常）→ `Unknown`，**按未精简处理**继续四项检测，但把原因带上（宁可多试一次，不要误判精简放过真问题）
- 这个函数要能在冒烟里链入跑纯逻辑（把系统查询封在可注入的 delegate 后，冒烟喂假数据断言判据）

### 5.3 与四项的关系

精简检测**只在第三页入口跑一次**，不在解锁重试里跑。解锁过程中若出现「服务项消失」这类系统级变化，由 `RdpUnlockService` 自己的步骤失败原因报出。

---

## 6. 测试计划

### 6.1 冒烟（新增 `InitWizardCheck.cs`，链入 `Smoke.csproj` / `Program.cs`）

纯逻辑断言：
- 步骤表 5 个 id（welcome / antivirus / detect / ini / done）顺序与文案锚点
- `InitWizardState`：无文件 = pending；`completed=true` = 不弹；版本不匹配 = 弹；往返一致
- `RdpSystemIntegrity`：注入假信号 → 精简 / 未精简 / Unknown 三种判据
- 重试矩阵：给定模拟 `snapshot` 序列 → 正确分派（全绿 / 重试直到第 4 次 / 4 次失败 / 仅第四项）
- 文案锚点：「获取 ini」链接、`https://github.com/stascorp/rdpwrap/issues`、termsrv 版本占位、完成页两处提示

源码形状断言：
- `App.xaml.cs` 有首次启动触发且排除 `EmbedVmArgs`
- `Views/InitWizardWindow.xaml` 存在、含四个步骤页容器
- 第二页 `ToggleSwitch` 的 `IsOn` 与「下一步」`IsEnabled` 绑定
- 「获取 ini」用 `HyperlinkButton`，不带「跳过 / 取消」按钮；失败页没有「完成」按钮
- 窗口关闭键接 `AppWindow.Closing` → 退出程序，不写 completed
- 所有解锁调用走 `Task.Run` + `DispatcherProgress`（防止复刻 `Progress<T>` 掀进程）

### 6.2 编译 + 真机

- `dotnet build Yomori.sln -p:Platform=x64` 0 错误（先确认 Yomori 进程已退出，避免 pri 锁）
- 真机验证（用户侧）：首次启动自动弹窗；勾选开关前后「下一步」状态；精简系统原因页且下次仍弹；正常系统自动解锁 4 次内完成；仅第四项不过时 3.5 步粘贴 ini 成功；完成页文案；关闭键退出程序后下次仍弹
- 注意：解锁会重启 TermService、断开当前远程会话 —— 真机验证要在允许中断的环境做

---

## 7. 风险与纪律（复用既有教训）

1. **跨线程改绑定** → `COMException 0x8001010E` → 原生 AV：进度用 `DispatcherProgress<T>`，UI 赋值用 `RunOnUi`；`await` 续体不保证回 UI 线程
2. **`Progress<T>` 不能用**：WinUI 3 的 UI 线程 `SynchronizationContext.Current` 是 null，回调落线程池直接写 TextBlock 掀进程（既有真机事故）
3. **不要在 UI 线程跑探测/解锁**：`RdpUnlockService.UnlockAsync` 里有注册表写入和 SCM 停启，必须 `Task.Run` 起步
4. **DialogHelper 全局闸门**：向导窗口用自己的 XamlRoot，别用主窗口那套单例对话框逻辑
5. **`RdpOperationLock`**：4 次重试期间若别的进程在解锁，直接报原因，不重试
6. **`config.json` 不能提前生成**：向导完成前别让部署路径写默认配置（虽然本计划已改用独立 init-wizard.json，但 `AgentAutoDeploy` 的只读原则继续保持）
7. **失败不给「完成」出口**：精简 / 4 次失败只能「重试初始化」或用关闭键退出程序（下次仍弹）—— 这是用户明确选择，不要擅自加完成按钮把人放过去
8. **文案与判据分离**：冒烟按文字锚点断言，改文案要同步换锚点、不删判据

---

## 8. 确认结果（2026-12-03 用户拍板）

| # | 问题 | 结论 | 落点 |
|---|------|------|------|
| 1 | 用户想退出初始化怎么办？ | **关闭键 = 退出程序**（不写 completed，下次仍弹） | §2.3 |
| 2 | 精简 / 4 次失败时，能点「完成」吗？ | **不能**，只有「重试初始化」；下一次启动仍弹 | §2.3、§4.4 |
| 3 | 精简检测判据按 §5.2 可以吗？ | 按建议：前三条（注册表键 / termsrv.dll / SCM 服务）任一缺失即判精简；读不到当未精简 | §5.2 |
| 4 | 重试 3 次含首次吗？ | **不含**：首次 + 3 次重试 = 最多 4 次 `UnlockAsync` 调用 | §4.4 |
| 5 | 测速全部不可达怎么办？ | 按建议：`Disabled` 直连兜底继续，不阻塞 | §4.4 |
| 6 | 向导用独立 Window 吗？ | **是**，独立窗口 | §2.3、§2.4 |

顺序实现：Models/Services（可冒烟）→ 窗口与页面 → App 接线 → 冒烟断言 → 编译 + 冒烟自测 → 等用户指示提交。

---

## 9. 实现记录（2026-12-03，用户指示「每完成一项就提交推送」）

| 阶段 | commit | 内容 |
|------|--------|------|
| 1 | `ef866fc` | `Models/InitWizardPlan.cs`、`Services/InitWizardState.cs`、`Services/RdpSystemIntegrity.cs` + 本计划书 |
| 2 | `70ca92d` | `Views/InitWizardWindow.xaml(.cs)`、`Views/InitWizardController.cs` |
| 3 | `bddecbd` | `App.xaml.cs` 首次启动触发 + 完成回调接线 |
| 4 | 本文档 | 冒烟断言补齐 + 全量自测；`_smoke` 不在 git 仓库，断言留在本地 |

**自测结果**：
- 冒烟新增 36 条 `[向导]` 断言全 PASS（步骤表 / 状态文件往返 / 精简判据 / 文案锚点 / XAML 与接线形状）；总失败 17 项全是既有问题（部署、`ndjson` 往返、执行器时序、沙箱拦 `schtasks.exe`），无新增失败
- `dotnet build Yomori.sln -p:Platform=x64` 仍被本机安全策略拦截（XamlCompiler 未运行 → 全仓 XAML 生成字段 CS0103，非本次代码问题）；已用「非 CS0103 错误 = 0」确认本次新增的纯 C# 代码无语法/引用错误。**真机编译与 UI 流程仍需用户放行杀软后验证**
- 本地未提交文件：`_smoke/InitWizardCheck.cs`、`_smoke/Program.cs`、`_smoke/Smoke.csproj`（`_smoke` 不是 git 仓库）

