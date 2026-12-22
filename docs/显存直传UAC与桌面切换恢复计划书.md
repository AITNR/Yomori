# 显存直传 UAC 与桌面切换恢复计划书

关联 Issue：[AITNR/Yomori#38](https://github.com/AITNR/Yomori/issues/38)（使用显存直通模式出现 UAC 弹窗会导致连接失败）  
基线提交：`origin/main` @ `73388429e7e0666fb93c07828f90c5e997d67433`（方案起草基线 `54ab3851a8e1a855b3a14c00411268b29cd58658`）

## 1. 范围与故障依据

### 1.1 问题根因
在 `direct_gpu`（内嵌显存直传）模式下，副会话在打开需要管理员权限的应用或游戏时触发 Windows UAC 弹窗（或发生锁屏、显示拓扑变化、WGC 瞬态错误重建），代理侧与主控侧的状态契约存在断层：

1. **代理侧预期可自动重建**：[`winui3/agent-rs/src/gpu_direct_capture.rs`](../winui3/agent-rs/src/gpu_direct_capture.rs) 的 `desktop_invalidation`（L253–L286）与 `start_publisher` 工作循环（L1226–L1244、L1443–L1458）检测到离开 `Default` 交互桌面（如 `Winlogon` 安全桌面、`OpenInputDesktop` 返回 `ERROR_ACCESS_DENIED(5)`）、前台出现 `LockApp.exe` / `LogonUI.exe` / `CredentialUIBroker.exe`、主显示器句柄变更（`rebuilding_monitor_changed`）或瞬态采集报错（`rebuilding_after_error`）时，会关闭当前 WGC 实例并将 `FLAG_GPU_SHARED_ACTIVE` 清零，保持控制块心跳并等待返回交互桌面后自动重建 WGC。
2. **主控侧误判为致命离线**：[`winui3/src/Yomori.App/Services/DirectGpuBridge.cs`](../winui3/src/Yomori.App/Services/DirectGpuBridge.cs) 的 `Tick`（L841–L861）在 `_warmupVerified == true` 后，只将「心跳新鲜且 `FLAG_GPU_SHARED_ACTIVE == 1`」视为健康（或 `FlagGpuRebindRequired == 1` 进入写入超时换绑）。一旦代理因 UAC / 桌面切换清零 `FLAG_GPU_SHARED_ACTIVE`，主控在下一拍（约 8 ms）立即执行 `FailFatal(renderer, "publisher-offline", ...)`，释放共享纹理并永久终止显存直传，界面显示「副会话显存代理离线或心跳超时（online=True, gpuActive=False）」。

### 1.2 本次范围与明确非目标
- **本次范围（方案 A）**：
  - 打通代理与主控在「等待交互桌面 / UAC / 锁屏 / 显示器变化 / 瞬态 WGC 重建」期间的状态传递，主控在代理心跳新鲜且处于可恢复等待态时保持 RDP 会话与显存直传桥接不判 `Fatal`，回到 `Default` 交互桌面并重新产出新帧后自动恢复画面并撤除提示覆盖层。
  - 为尚未同步升级到新版代理的存量部署（`3.2.10`–`3.2.20`）提供基于现有 `gpu_direct_status` 字段（`desktopState`）的兼容识别，避免仅升级主控时仍误杀。
  - 保留 `interactive_desktop()` 对 `Winlogon` / `LockApp.exe` / `LogonUI.exe` / `CredentialUIBroker.exe` 的安全隔离边界，不削弱 MCP 窗口抓取和凭据界面防护。
- **非目标**：
  - 不在 `direct_gpu` 中静默回退到 FreeRDP 图形渲染或旧 KeyedMutex 路径。Windows 机制决定 WGC 无法捕获 `Winlogon` 安全桌面本身，安全桌面期间在覆盖层明确说明原因与建议（关闭副会话 UAC 调暗桌面或设为从不通知），处理完成后自动恢复画面。
  - 不改动 `mstscax`、`FreeRDP` 解码补丁、写入超时 150 ms / 12 秒换绑策略以及 MCP 截帧工具协议。

## 2. 现有文件与函数接入点

| 文件 | 现有入口 | 拟改动 |
| --- | --- | --- |
| [`winui3/agent-rs/src/gpu_direct_capture.rs`](../winui3/agent-rs/src/gpu_direct_capture.rs) | 标志常量（L31–L49）、`start_publisher` 工作循环（L1085–L1468）、`tests`（L1668–L1991） | 新增 `FLAG_GPU_DESKTOP_WAITING`（`1 << 8`）与 `FLAG_GPU_SECURE_DESKTOP`（`1 << 9`）；扩展 `publisher_flags(shared, fatal, recovery, waiting)` 与 `waiting_flags_for_state(state)`；在 `desktop_invalidation`、`DesktopReadiness != Ready`、WGC 非终态重试、`rebuilding_after_error`、`GpuCmd::ResetWgc` 和 `should_pause` 路径保持/更新等待标志，在恢复出帧或进入致命错误时清零。 |
| [`winui3/agent-rs/Cargo.toml`](../winui3/agent-rs/Cargo.toml) & [`Cargo.lock`](../winui3/agent-rs/Cargo.lock) | `version = "3.2.20"` | 升级代理版本号至 `3.2.21`，便于主控区分原生控制块等待位与旧代理探测路径。 |
| [`winui3/src/Yomori.App/Services/DirectGpuControlBlock.cs`](../winui3/src/Yomori.App/Services/DirectGpuControlBlock.cs) | `FlagGpu*` 常量（L18–L25）与只读状态属性（L270–L278） | 与 Rust 逐位对齐新增 `FlagGpuDesktopWaiting = 1u << 8`、`FlagGpuSecureDesktop = 1u << 9` 及 `IsDesktopWaiting`、`IsSecureDesktop` 属性；保持 64 字节内存布局与现有偏移不变。 |
| [`winui3/src/Yomori.App/Services/DirectGpuReadiness.cs`](../winui3/src/Yomori.App/Services/DirectGpuReadiness.cs) | `IsLegacyWriteTimeout`（L136–L158） | 新增 `TryClassifyTransientDesktopWait(string control, string? data, out bool secureDesktop)` 纯解析方法，供旧代理（`< 3.2.21`）在心跳新鲜且 `gpuActive == false` 时核验 `active == true && fatal == false` 且 `desktopState` 属于合法等待/重建态（并排除写入超时）。 |
| [`winui3/src/Yomori.App/Services/DirectGpuBridge.cs`](../winui3/src/Yomori.App/Services/DirectGpuBridge.cs) | `ObserveRecoveryOnUi`（L666–L735）、`Tick`（L763–L919）、`EnsureBoundOnUi`（L343–L561）、`Dispose`（L1034–L1064） | 识别新代理控制块 `FlagGpuDesktopWaiting` / `FlagGpuSecureDesktop` 及旧代理 `gpu_direct_status` 等待态；进入等待态时不触发 `FailFatal("publisher-offline")`，更新进度文案并限频记录一次日志；等待返回交互桌面并真正呈现首个新帧后清除等待态并恢复画面；已出过画面的连接在切页换绑遇到桌面等待时不误触 25 秒冷启动超时。 |
| [`winui3/tests/AgentWindowChecks/Program.cs`](../winui3/tests/AgentWindowChecks/Program.cs) & [`AgentWindowChecks.csproj`](../winui3/tests/AgentWindowChecks/AgentWindowChecks.csproj) | Direct GPU 恢复与状态校验段（L294–L390） | 补充新纯状态判定逻辑（可提取小型 `DirectGpuDesktopWait` 状态判定辅助类以便 `AgentWindowChecks` 无 WinUI 依赖直接单测）与 `TryClassifyTransientDesktopWait` 回归用例。 |
| [`winui3/CHANGELOG.md`](../winui3/CHANGELOG.md) | `## 未发布` | 提交推送前按规范写入一条用户可见说明（注明配套更新代理后生效及旧代理兼容情况）。 |

## 3. 关键逻辑与数据流

### 3.1 64 字节控制块标志位协议（Rust ↔ C# 逐位对齐）
继续复用 `Header.Flags` 的低 16 位（`PRODUCER_FLAG_MASK = 0x0000_FFFF`），不改变 64 字节大小和任何既有字段：

- `bit 2`：`FLAG_WGC_ACTIVE`（既有）
- `bit 3`：`FLAG_GPU_SHARED_ACTIVE`（既有）
- `bit 4`：`FLAG_PRODUCER_PAUSED`（既有）
- `bit 5`：`FLAG_GPU_FATAL_ERROR`（既有，终态优先级最高）
- `bit 6`：`FLAG_GPU_RECOVERING`（既有，写入超时恢复中）
- `bit 7`：`FLAG_GPU_REBIND_REQUIRED`（既有，写入超时需换绑新纹理）
- `bit 8`：`FLAG_GPU_DESKTOP_WAITING`（新增：代理在线且正等待交互桌面就绪或重建 WGC，原共享纹理槽仍有效，不需换绑）
- `bit 9`：`FLAG_GPU_SECURE_DESKTOP`（新增：与 `bit 8` 组合置位，表示当前原因为安全桌面/UAC/锁屏/凭据界面）

`publisher_flags(shared, fatal, recovery, waiting)` 优先级：
1. `fatal == true` → `FLAG_GPU_FATAL_ERROR | recovery`（立即清掉 waiting，保持原有致命上报路径）
2. `shared == true && recovery == 0` → `FLAG_WGC_ACTIVE | FLAG_GPU_SHARED_ACTIVE`（已恢复正常推帧，自动清掉 waiting）
3. 其余 → `recovery | waiting`（写入超时恢复优先由 `recovery` 驱动；桌面切换/重建期间保留 `waiting`）

### 3.2 端到端数据流（UAC 弹出 → 处理完成 → 自动恢复）
1. **触发 UAC（或锁屏/显示拓扑变化）**：
   - `start_publisher` 每 400 ms 巡检 `desktop_invalidation`，检测到 `Winlogon` / `OpenInputDesktop` 失败 / `LockApp.exe` / `LogonUI.exe` / `CredentialUIBroker.exe` / 显示器句柄变化。
   - 代理更新 `waiting = waiting_flags_for_state(state)`（`waiting_desktop`/`waiting_unlock` 为 `FLAG_GPU_DESKTOP_WAITING | FLAG_GPU_SECURE_DESKTOP`，其余为 `FLAG_GPU_DESKTOP_WAITING`），调用 `ctrl.set_online(true, publisher_flags(false, false, recovery, waiting))` 刷新标志与心跳，随后关闭旧 WGC 实例并重置 `DesktopReadyGate`。
   - 等待循环（Step 2 `readiness != Ready`）每 ~100 ms 持续评估 `DesktopReadyGate`，同步更新 `waiting` 标志并在每 450 ms 刷新心跳；原有 `DirectGpuPresentation` 的命名共享纹理与事件对象由主控继续持有不释放。
2. **主控处理等待态（`DirectGpuBridge.Tick`）**：
   - 先处理终态错误（`FlagGpuFatalError`）和写入超时恢复（`ObserveRecoveryOnUi`，其中显式跳过纯 `FlagGpuDesktopWaiting` 不误触发换绑）。
   - 计算 `heartbeatFresh = HasFreshProducer(ctrl)`（`ProducerOnline && HeartbeatMs > 0 && nowMs - HeartbeatMs <= 5000`）。
   - 若 `!producerReady` 且 `_warmupVerified == true`：
     - **新代理快速路径**：`heartbeatFresh && desktopWaiting`（且当前代理连接代际仍有效、RDP 仍为 `Connected`）→ 进入/维持 `_desktopWaitActive`，首次进入时写一条日志，更新 `_statusMessage`（安全桌面与普通桌面重建分别提示），返回 `DirectTickOutcome.Starting`。`RdpView.OnPresentTick` 展示进度覆盖层，**不调用 `FailFatal`、不释放 `DirectGpuPresentation`**。
     - **旧代理兼容路径（`< 3.2.21`）**：若 `heartbeatFresh && !desktopWaiting && _readiness is { Current: true }` 且尚未确认离线，发起单次限时（2 s）`gpu_direct_status` 异步探测；在探测在途时短暂返回 `DirectTickOutcome.Starting`；确认匹配 `TryClassifyTransientDesktopWait` 后同样进入等待态并按 1 秒节流复查，直到恢复或确认非等待态；若探测返回不匹配/拒绝/超时，按原路径触发 `FailFatal("publisher-offline", ...)`。
     - **真实离线判定**：`!heartbeatFresh`（心跳超时 > 5 s 或 `ProducerOnline == false`）或代理连接代际更换或 RDP 断开 → 立即按原逻辑触发 `FailFatal("publisher-offline", ...)`，绝不无限挂起。
3. **UAC 关闭，返回交互桌面**：
   - `DesktopReadyGate` 确认回到 `Default` 桌面、无锁屏前景、分辨率与外壳就绪并稳定 800 ms 后，代理重建 `WgcCapturer` 并重新打开原命名共享纹理槽（`attach_shared_texture(&current_tex_name)`），成功后将 `waiting = 0` 并置位 `FLAG_WGC_ACTIVE | FLAG_GPU_SHARED_ACTIVE`。
   - 新建 WGC 启动采集后立即推送首个交互桌面帧并推进 `PublishedSeq`。
   - 主控 `Tick` 看到 `producerReady == true` 后照常执行 `renderer.TryPresentDirect(...)`：
     - 若首帧尚未到达且 `_desktopWaitActive == true`，继续返回 `DirectTickOutcome.Starting`（提示「交互桌面已就绪，正在等待新画面…」），防止覆盖层卡在 `KeepLastFrame` 无法撤除；
     - 首帧成功 `Present` 后清除 `_desktopWaitActive`、记一条恢复日志（含耗时与 `PublishedSeq` 增量）、返回 `DirectTickOutcome.NewDirectFrame`，`RdpView` 立刻收起覆盖层，画面恢复流畅直传。

## 4. 边界与异常处理

1. **代理进程崩溃或假死**：心跳停止后最多 5 秒内 `HasFreshProducer(ctrl)` 转 `false`，即使控制块残留 `FlagGpuDesktopWaiting` 也会立即转入 `FailFatal("publisher-offline")`，避免死等。
2. **等待期间发生真实致命错误**：例如返回桌面后 `attach_shared_texture` 失败或 WGC 冷启超过 `MAX_WGC_COLD_RETRIES(8)` 次，代理置位 `FLAG_GPU_FATAL_ERROR` 并清零 `waiting`；主控优先处理 `FlagGpuFatalError`，如实报错并透出 `lastError`。
3. **等待期间叠加写入超时恢复**：写入超时恢复由 `FlagGpuRebindRequired` / `_recovery` 主导并沿用既有 12 秒总预算；若在写入超时换绑后恰好处于桌面等待，仍受 `DirectGpuRecovery` 12 秒期限约束，不突破原有恢复上限。
4. **等待期间窗口最小化 / 切页 / 全屏（F11）**：
   - 主窗口最小化时，代理 `should_pause` 保留 `waiting` 位与 `FLAG_PRODUCER_PAUSED` 并继续心跳；恢复窗口后若仍处于 UAC，主控无缝继续显示等待提示；若 UAC 已结束，代理自动恢复采集出帧。
   - 已出过画面的通道（`_hasPresented == true`）在 UAC 期间切页或切换全屏重建 `RdpD3DRenderer` 触发 `EnsureBoundOnUi` 换绑时，代理在 `wgc.is_none()` 分支记录新纹理名并维持等待态；主控检测到 `heartbeatFresh && desktopWaiting` 时不让 25 秒冷启动超时误杀，待返回交互桌面后由新纹理直接出帧。
   - 首次建连冷启动阶段（`_hasPresented == false`）仍严格保留 25 秒 `StartupTimeoutMs`，仅在期间优化提示文案以说明处于安全桌面/锁屏等待。
5. **共享双缓冲槽位归还一致性**：桌面切换走 `close_wgc` 仅关闭代理侧句柄，不触发 150 ms 写入超时槽位隔离；一旦恢复 `producerReady == true`，主控第一次 `TryPresentDirect` 会先经 `TakeReadyTexture()` 回收已完成的 `Available` 槽位并消费残留 `Ready` 槽位，确保至少有可写槽位供代理写入新帧，不会死锁。
6. **等待期间主动断开 / 释放**：`Dispose()` 清理等待探测任务、取消 `_readiness`、停止发布器并释放控制块，迟到的旧探测回执按连接代际过滤丢弃。
7. **安全与只读截图约束**：等待期间 `IsGpuActive` 为 `false`，`TryCaptureScreenshotBgra` 返回 `false`，MCP 截帧与窗口采集仍受 `interactive_desktop()` 门控，不泄露安全桌面或旧帧。

## 5. 验证方法与验收标准

### 5.1 云端编译与自动化回归（严格遵守禁止本地编译规则）
全部编译与需编译测试在 GitHub Actions 执行（[`.github/workflows/ci.yml`](../.github/workflows/ci.yml) / [`.github/workflows/build.yml`](../.github/workflows/build.yml)），核对运行 ID、`headSha`、作业结论及构建产物：

1. **Rust 单元测试（`cargo test` in `winui3/agent-rs`）**：
   - 扩展 `gpu_direct_capture::tests`：
     - `publisher_flags` 覆盖正常推帧、桌面等待（普通/安全桌面）、写入超时恢复、暂停叠加、致命错误优先级；
     - `waiting_flags_for_state` 覆盖 `waiting_desktop`、`waiting_unlock`、`rebuilding_monitor_changed`、`rebuilding_after_error`、`settling`、`capturing`；
     - 保留现有 `desktop_invalidation`、`DesktopReadyGate` 与控制块隔离测试全部通过。
2. **C# 单元测试（`AgentWindowChecks`）**：
   - 新增桌面等待状态分类与恢复判定回归：
     - 新代理控制块 `FlagGpuDesktopWaiting` / `FlagGpuSecureDesktop` 在心跳新鲜时进入等待态而非离线，心跳过期（>5 s）或 `ProducerOnline == false` 时仍判离线；
     - `FlagGpuFatalError` 与 `FlagGpuRebindRequired` 优先级高于桌面等待；
     - 旧代理 `TryClassifyTransientDesktopWait` 正确识别各 `desktopState`，拒绝控制块名/纹理名不匹配、`fatal == true`、`active == false` 或 `GPU 共享纹理写入超时`；
     - 从桌面等待返回正常后，需真正呈现新帧才清零等待覆盖层。
3. **CI 打包验证**：核对 `app-package` 与代理载荷版本 `3.2.21` 完整入包。

### 5.2 真机验收标准（由维护者使用 CI 安装包复测）
更新主控安装版后，按常规入口重新部署通道会话代理至 `3.2.21` 并重连 `direct_gpu` 通道，验证以下场景：

| 场景 | 预期结果 |
| --- | --- |
| 副会话开启 UAC（默认调暗桌面），打开提权程序/游戏 | 主控不再报「副会话显存代理离线或心跳超时」致命错误；覆盖层明确提示安全桌面/UAC 等待；处理完 UAC 返回桌面后 2 秒内自动恢复显存直传画面，RDP 会话与任务不中断。 |
| 副会话开启 UAC（不调暗桌面），打开提权程序 | 同上，关闭/确认 UAC 后自动恢复画面，不报错断连。 |
| 副会话手动锁屏（`Win+L`）后再解锁 | 锁屏期间保持连接并提示等待解锁；解锁后自动恢复显存直传。 |
| 副会话游戏切分辨率触发显示器拓扑变化 | 短暂提示重建 WGC 后自动恢复出帧，不误报离线。 |
| 强杀副会话 `Yomori.Agent.exe` 模拟真实代理离线 | 约 5 秒内仍准确触发 `publisher-offline` 报错，不会永久卡在等待提示。 |
| 旧代理兼容回归（升级主控但暂不更新代理） | 触发 UAC 时主控经 `gpu_direct_status` 识别等待态，不再立刻报错断连，返回桌面后自动恢复。 |

## 6. 交付方式（待确认）
- 计划确认后实施代码、补充测试并更新 [`winui3/CHANGELOG.md`](../winui3/CHANGELOG.md)。
- 推荐方式：从最新 `origin/main` 切修复分支（如 `fix/direct-gpu-uac-desktop-wait`），提交并推送到远端创建 PR（正文包含 `Fixes #38` 自动关联到 [Issue #38](https://github.com/AITNR/Yomori/issues/38)），等待 GitHub Actions 全部通过后在 Issue #38 下评论汇报根因、修复内容、CI 运行 ID 与 `app-package` 测试包位置。
