# Yomori MCP 精简与全面放权改造计划书

> 日期：2026-12-20  
> 目标分支：`main`  
> 核心原则：**全部放权给用户和用户的本机 AI**——以极简、直觉、零阻塞为第一目标，砍掉所有导致频繁打回、二段确认、像素摘要死循环和手工授权卡点的业务层安全闸门，只保留对本机调用完全无感的回环网络底线。

---

## 一、背景与改造范围

当前 MCP 服务端已膨胀至 **26 个工具**、**4 组设置页开关/弹窗**以及多层强事务/防重放校验（5 秒票据 + 整屏 SHA-256 像素比对、二段式 `confirmation` 令牌、64 位 `expected_revision` 乐观锁、任务必须先禁用/通道必须断开、EXE SHA-256 手工授权弹窗、13 动作条件队列 + 主控人工结案等）。实际使用时存在以下痛点：

1. 工具过多且高度重叠（截图/输入/窗口/队列各有 2~4 套并行工具），占用大量上下文并导致 AI 频繁误选重型校验工具。
2. `yomori_fullscreen_input` 前后两次整屏 SHA-256 比对，画面只要变化 1 像素即 `FRAME_STALE` 销毁票据并打回，动态画面下反复卡死。
3. 配置修改、脚本下载/更新、任务创建、导入、代理部署均强制走“先预览拿 `confirmation`，再原样重发”的二段往返，120 秒过期或微调即报 `stale`。
4. 设置页开关过多且默认关闭条件队列、默认开启脚本修改二次确认，并额外要求手动走 SHA-256「脚本授权」；历史条件队列未决记录甚至会在主界面通过 `BlocksManualQueueStart()` 阻断用户手动启动任务。

### 1.1 本次改造范围

- **MCP 工具列表精简（26 → 10 个核心工具，方案 A）**：9 个通用操控/管理工具 + 1 个统一的 GPU 显存帧流工具 `yomori_frames`（合 3 为 1）；`yomori_screenshot` 实现**显存直连优先 + 自动回退代理本地截屏**的真正自适应；去掉全部二段确认、乐观锁强校验、票据摘要锁、租约门槛和人工授权卡点。
- **权限模型极简化**：开启「本机 AI 接入（MCP）」即向本机 AI 全面放权；保留本机回环/无浏览器 `Origin`/匹配 `Host` 校验以及可选 `YOMORI_MCP_TOKEN`（默认免密）。
- **设置页精简**：`设置 → 开发者` 从 4 行 MCP 控件精简为 **1 行**（总开关 + 端口 + 复制地址），移除独立「允许控制」开关、「允许 AI 按通道启动任务」、「AI 修改脚本设置时二次确认」以及「脚本授权」弹窗。
- **清理重型业务闸门代码**：移除全屏票据体系、受管脚本 SHA-256 授权体系、重型条件队列及重启未决恢复体系（保留并增强 `yomori_tasks` 直接按通道/按任务启动）。
- **同步测试、日志覆盖清单、文档与 `winui3/CHANGELOG.md`**，在 GitHub Actions 验证通过后合入/推送 `main`。

### 1.2 非范围（本次不改或保留兼容）

- **不改 Rust 会话代理（`winui3/agent-rs/`）与现有代理协议**：保留主控和现有 Rust 3.1+ / 3.2+ 代理的完全兼容，用户无需被迫重装代理才能享受精简后的 MCP。
- **统一并保留 GPU 显存帧直传能力**：
  - 单帧看图走 **`yomori_screenshot`**：自适应优先走 WGC GPU 显存抓原画并裁剪 PNG（不经过 FreeRDP），若显存源暂不可用则自动无缝回退到代理本地抓屏。
  - 连续零拷贝显存读帧统一收口到 **`yomori_frames`**（对外 1 个工具，同时支持 `d3d11`/`bgra8` 拉帧、指定 `adapter_luid` 独立窗口流及双槽管道流 `pipe_open`/`pipe_status`/`pipe_close`）；同时在 `tools/call` 中保留 `yomori_window_frames_open` / `yomori_frame_stream` 内部兼容路由，确保 C++ `frame-sdk` 与现网测试无缝通过。
- **不暴露 Windows 凭据管理器中的明文账户密码**：配置读取放开任务路径、启动参数、窗口/通道配置，但 RDP 凭据管理器中的密码仍不以明文返回。

---

## 二、精简后工具列表与映射关系（方案 A：10 个核心工具）

### 2.1 `tools/list` 对外暴露的 10 个核心工具

| # | 精简后工具 | 能力摘要 | 合并/替代的原工具 | 主要去卡点改动 |
|---|---|---|---|---|
| 1 | `yomori_status` | 查询全局运行状态、所有通道与代理状态、队列进度、最近日志及运行能力 | `yomori_status`、`yomori_diagnostics`、`yomori_access_capabilities` | 移除 `yomori_diagnostics` 的 Bearer 强门禁；免参数一键查全貌（支持可选 `channel`、`log_lines`、`diagnosticId`、`view`/`limit`/`cursor`） |
| 2 | `yomori_connect` | 连接或断开指定通道（自动等代理就绪） | `yomori_connect` | 保持单通道可省略 `channel`，一次调用直达 |
| 3 | `yomori_screenshot` | **自适应显存直连截图**：`direct_gpu` 下优先走 GPU 显存抓 1:1 原画 PNG（支持 `xywh` / `max_width` / 可选 `process_exe` 窗口截图），显存暂不可用时自动无缝回退到代理本地截屏，不经过 FreeRDP | `yomori_screenshot`、`yomori_fullscreen_observe`、`yomori_window_screenshot` | 取消 `Fail closed` 死报错，实现真正自适应；去掉 5 秒票据、`frame_digest`、`access`/`lease_id` 强绑定；单通道可省略 `channel` |
| 4 | `yomori_frames` | **统一 GPU 显存帧流工具**：合并拉帧订阅（`open`/`acquire`/`release`/`close`，支持可选 `adapter_luid` 与 `d3d11`/`bgra8`）及本机双槽连续显存管道（`pipe_open`/`pipe_status`/`pipe_close`） | `yomori_frames`、`yomori_window_frames_open`、`yomori_frame_stream` | 3 合 1 统一入口，移除 `McpAllowControl` 阻断；`tools/call` 保留旧名兼容路由 |
| 5 | `yomori_input` | 无状态键鼠与文本输入（`click`/`double_click`/`move`/`drag`/`wheel`/`key`/`type`） | `yomori_input`、`yomori_fullscreen_input`、`yomori_window_input` | 彻底移除整屏 SHA-256 前后比对、`confirm_input`、5 秒租约 `lease_id`、`window_binding`；`_inputGate` 改为等待排队，不再秒拒 `WINDOW_BUSY` |
| 6 | `yomori_window` | 窗口枚举与激活（`action`: `list` / `activate` / `restore`） | `yomori_windows_list`、`yomori_window_inspect`、`yomori_window_pick`、`yomori_window_activate` | 移除 `yomori_window_pick` 一次性凭证和 5 秒 `ticket` 限制；传 `channel` + `process_exe`（`list` 时可选）直接列出或激活/恢复窗口 |
| 7 | `yomori_tasks` | 查询、启动、停止、启用/禁用日常任务队列（`action`: `list` / `start` / `stop` / `enable` / `disable`） | `yomori_tasks`、`yomori_conditional_queue` | 移除 13 动作条件队列和 `snapshot`/`revision`/`finish_digest`/`binding_digest`/人工结案；`start` 新增可选 `channel`（按通道启动）和 `tasks`（仅运行指定任务名/ID/序号列表），一次调用直接启动 |
| 8 | `yomori_stop` | 紧急中断键鼠输入、释放全部按键，可选同时停止任务队列 | `yomori_stop` | 保持一键紧急停止 |
| 9 | `yomori_scripts` | 脚本目录查询、下载、更新、取消、本地导入及创建/修改脚本任务（`action`: `catalog`/`installed`/`inspect`/`download`/`update`/`cancel`/`import`/`task_create`/`task_update`） | `yomori_scripts`、`yomori_script_package`、`yomori_script_task` | **全部取消二段 `confirmation` 往返**；官方资产缺少 SHA-256 时允许直接下载；`import` 支持直接传本机 `path`（不传时再弹窗选）；`task_create`/`task_update` 允许直接设 `enabled`、自定义 `args`、直接修改已启用或带子任务任务 |
| 10 | `yomori_config` | 读取/修改设置、布局、外观、通知、通道、任务、子任务，以及通道代理预检/部署（`action`: `get`/`update_settings`/`update_layout`/`update_appearance`/`update_notifications`/`channel_create`/`channel_update`/`channel_remove`/`task_create`/`task_update`/`task_reorder`/`task_remove`/`task_move`/`subtask_create`/`subtask_update`/`subtask_reorder`/`subtask_remove`/`subtask_bind`/`agent_check`/`agent_deploy`） | `yomori_config`、`yomori_config_edit`、`yomori_channel_agent` | **全部取消 `expected_revision` 强制要求与二段 `confirmation` 往返**；去掉“任务必须先禁用/通道必须先断开/仅限受管任务/带子任务须去 UI”等所有限制；`get` 直接返回任务脚本路径与参数；移除「脚本授权」体系；`agent_deploy` 一次调用直接注册/部署 |

### 2.2 被移除/合并下线的旧工具名（26 → 10，公开减少 16 个）

- **彻底移除/合并（15 个）**：`yomori_access_capabilities`、`yomori_fullscreen_observe`、`yomori_fullscreen_input`、`yomori_window_inspect`、`yomori_windows_list`、`yomori_window_pick`、`yomori_window_activate`、`yomori_window_screenshot`、`yomori_window_input`、`yomori_conditional_queue`、`yomori_diagnostics`、`yomori_script_package`、`yomori_script_task`、`yomori_config_edit`、`yomori_channel_agent`。
- **合并入 `yomori_frames`（2 个，保留 `tools/call` 旧名兼容路由）**：`yomori_window_frames_open`、`yomori_frame_stream`。

---

## 三、现有文件与函数接入点

### 3.1 删除的文件

| 文件路径 | 删除原因 |
|---|---|
| `winui3/src/Yomori.App/Services/YomoriMcpServer.FullAccess.cs` | 5 秒票据全屏观察/窗口检查重型体系，能力并入 `yomori_screenshot` / `yomori_window` |
| `winui3/src/Yomori.App/Services/YomoriMcpServer.FullscreenInput.cs` | 前后整屏 SHA-256 强比对输入体系，能力由 `yomori_input` 承担 |
| `winui3/src/Yomori.App/Services/FullscreenTicket.cs` | 全屏 5 秒票据实体 |
| `winui3/src/Yomori.App/Services/YomoriMcpServer.ManagedScriptSettings.cs` | 受管脚本授权参数校验，随脚本授权移除 |
| `winui3/src/Yomori.App/Services/ManagedScriptSettings.cs` | OKWW-DualPC 硬编码 SHA-256 授权与冲突拦截 |
| `winui3/src/Yomori.App/Services/ManagedScriptSettingsStore.cs` | 仅服务于受管脚本配置文件基线锁 |
| `winui3/src/Yomori.App/Views/SettingsPage.ScriptAccess.cs` | 设置页「脚本授权」弹窗代码 |
| `winui3/src/Yomori.App/ViewModels/MainViewModel.ConditionalQueue.cs` | 13 动作条件队列重型事务规划与账本 |
| `winui3/src/Yomori.App/ViewModels/MainViewModel.QueueRecovery.cs` | 重启未决队列人工结案恢复逻辑 |
| `winui3/src/Yomori.App/Services/ConditionalQueueJournal.cs` | 条件队列持久化账本（通用 `Digest` / `Token` 工具方法迁入 `McpConfiguration.cs`） |
| `winui3/src/Yomori.App/Services/ConditionalQueueScope.cs` | 条件队列作用域辅助 |
| `winui3/tests/RunnerMemoryChecks/ManagedScriptSettingsRpcChecks.cs` | 已删模块的旧测试 |
| `winui3/tests/ConditionalQueueChecks/ConditionalQueueCases.cs`（如无独立工程引用） | 已删条件队列的旧测试（同时移除 `RunnerMemoryChecks.csproj` 的 Compile 引用） |

### 3.2 修改的核心源码与函数接入点

1. **`winui3/src/Yomori.App/Services/LocalMcpAccess.cs`**
   - 保留 `Accept(IPEndPoint?, IPEndPoint?, int, string?, string?)`（本机回环 + 拒绝 `Origin` + 匹配 `Host`）与 `Authorized(string?, string?)`（未设 `YOMORI_MCP_TOKEN` 时直接返回 `true`）。
   - 移除 `ControlError`、`QueueActionAllowed`；简化 `CanOpen`（不再因只读开关阻断）。

2. **`winui3/src/Yomori.App/Services/YomoriMcpServer.cs`**
   - `ToolDefinitions`：精简为上述 10 个核心工具及其简洁 schema；移除 `ConditionalQueueTool` 条件拼接。
   - `DispatchToolAsync`：
     - 统一入口鉴权：仅当配置了 `YOMORI_MCP_TOKEN` 时校验 `Authorization: Bearer`（兼容 `X-Yomori-Mcp-Token` / query `token`），不再拦截 `McpAllowControl` 只读限制。
     - 路由全部 10 个公开工具 + 2 个 `yomori_frames` 旧名兼容入口（`yomori_window_frames_open`/`yomori_frame_stream`）。
     - 移除 `WindowInputAsync`、`ConditionalQueueAsync`、旧 `WindowScreenshotAsync` 的 v2 租约分支；将简洁的窗口截图集成进 `ScreenshotAsync`（当 `process_exe` 非空时调用窗口截帧）。
   - `StatusAsync`：直接输出 `controlAllowed = true`、运行能力摘要及原有状态/通道/日志字段，兼顾原 `yomori_diagnostics` 的常用只读信息（含 `diagnosticId` 查失败详情可选参数）。
   - `TasksAsync`：
     - `start` 支持可选 `channel`（按通道启动）和 `tasks`（任务名/ID/1 基序号列表，仅运行选中任务，不改写其它任务的启用状态），调用 `MainViewModel.StartFromMcpAsync(...)`。
     - `stop` 支持可选 `channel`（停止指定通道）或停止全部队列。
     - `enable` / `disable` 支持按 `task_id`、名称或 1 基序号定位（可结合 `channel` 过滤）。

3. **`winui3/src/Yomori.App/Services/YomoriMcpServer.Activation.cs`**
   - 重构为 `WindowToolAsync(JsonElement args)`，支持 `yomori_window` 的 `action`: `list` / `activate` / `restore`。
   - 取消 `McpAllowControl` 检查、`CanActivateWindow` 过度阻塞及 `ticket`/`pointer` 凭证流程；`_inputGate` 使用 `WaitAsync(TimeSpan.FromSeconds(5))` 排队而非 `Wait(0)` 立即报错 `WINDOW_BUSY`。
   - `list` 支持不传 `process_exe` 时列出通道可见窗口（复用代理的 `fullscreen_inspect` 枚举，传 `process_exe` 时按进程筛选）。

4. **`winui3/src/Yomori.App/Services/YomoriMcpServer.Configuration.cs` & `Services/McpConfiguration.cs`**
   - 合并读写入口为 `ConfigToolAsync(JsonElement args)` 对应 `yomori_config` 工具（`action = "get"` 读配置，其它 action 直接改配置或操作通道代理）。
   - **移除 `_configConfirmations` 及 `ConfirmConfigChange` 全部二段确认逻辑**。
   - **移除 `expected_revision` 与 `target_revision` 强制校验**（字段变为可选，省略即直接以最新状态应用）。
   - **移除以下硬拦**：
     - `MCP_CONFIG_CONTROL_DISABLED`
     - `MCP_CONFIG_TASK_MUST_BE_DISABLED_MANAGED`（允许直接编辑/删除/移动任意已启用或非目录任务）
     - `MCP_CONFIG_CHANNEL_ACTIVE` / `MCP_CONFIG_GRAPHICS_CHANNEL_ACTIVE`（允许配置写入，改图形/连接参数时在返回中提示“重连后生效”即可）
     - `MCP_CONFIG_TASK_WITH_SUBTASKS_REQUIRES_UI`、`MCP_CONFIG_CHANNEL_REMOVE_REQUIRES_UI`、`MCP_CONFIG_TASK_MOVE_REQUIRES_UI`、`MCP_CONFIG_SUBTASK_ACTIVATION_REQUIRES_UI`、`MCP_CONFIG_DISABLE_SUBTASK_FIRST`
   - `McpConfiguration.cs`：
     - 任务读取直接返回 `script_path`、`args`、`use_args`、`preset_id`、`timeout_minutes`、`enabled`、`subtasks`（不再隐瞒脚本路径和启动参数）。
     - `task_create` / `task_update` 允许直接设置 `name`、`enabled`、`script_path`、`args`、`use_args`、`timeout_minutes`、`post_task_action`、`wait_mode` 等常用字段。
     - `subtask_create` / `subtask_update` / `subtask_bind` 允许直接设 `enabled`、`script_path`、`args`、`delay_seconds`、`profile_path`、`locator`。

5. **`winui3/src/Yomori.App/Services/YomoriMcpServer.ChannelAgent.cs`**
   - 接入 `yomori_config` 的 `action = "agent_check"` 和 `action = "agent_deploy"`。
   - 移除 `expected_revision` 校验、二段 `confirmation`、`McpAllowControl` 门禁和 `MCP_AGENT_CHANNEL_ACTIVE` 限制；`agent_deploy` 一次调用直接检查并注册/更新登录自启任务。

6. **`winui3/src/Yomori.App/Services/YomoriMcpServer.Scripts.cs` & `YomoriMcpServer.Import.cs` & `Services/ScriptSetup.cs`**
   - 统一归口到 `yomori_scripts` 工具，涵盖 `catalog`、`installed`、`inspect`、`download`、`update`、`cancel`、`import`、`task_create`、`task_update`。
   - **移除 `_scriptConfirmations` 和 `_localChoices` 二段确认缓存**：`download` / `update` / `import` / `task_create` / `task_update` 一次调用直接执行。
   - **放开官方包无 SHA-256 限制**：`YomoriMcpServer.Scripts.cs` 第 248 行（`checksum_unavailable`）改为：有 SHA-256 时照常校验，上游未提供 SHA-256 时直接允许下载（在返回结果中注明 `checksumVerified: false`）。
   - **放开 `import` 路径参数**：支持调用方直接传 `path`（本机 EXE/目录/ZIP 路径，不强制弹窗）；未传 `path` 时才调用 `PickLocalScriptAsync` 弹窗选择。保留 `ExtractLocalZip` 的路径穿越防护（防止恶意 zip 写到目标目录外）。
   - **放开 `task_create` / `task_update`**：支持传入 `enabled`（默认 `true` 或按入参，不再强制 `false`）、自定义 `args`、直接覆盖更新已启用或带子任务的任务；支持不限 `Managed` 入口的普通更新提示。

7. **`winui3/src/Yomori.App/Services/YomoriMcpServer.Frames.cs` & `Services/YomoriMcpServer.DesktopSnapshot.cs`**
   - 移除 `YomoriMcpServer.Frames.cs` 中对 `McpAllowControl` 的阻断检查（第 100、187、330 行），直接放行已开启 MCP 时的显存帧请求。
   - `DesktopSnapshot.cs` 保持 Direct GPU 后台截帧主路径，`_frameLimit` 改为 `WaitAsync(TimeSpan.FromSeconds(2))` 短等待而非立即失败。

8. **`winui3/src/Yomori.App/Models/AppConfig.cs` & `Services/ConfigManager.cs`**
   - `AppConfig.cs`：
     - 移除 `McpAllowControl` 门禁限制（或将属性标记为已弃用/恒等放行，避免旧代码/旧 JSON 报错，建议保留 `McpEnabled`、`McpPort`；`McpAllowControl` 可保留 `[JsonIgnore]` 兼容只读或干脆默认 `true` 且不再阻断任何操作）。
     - 移除 `McpConditionalQueue`、`McpConfirmScriptEdits`、`ConditionalQueueEnabled`、`QueueEnvironmentOverride`、`ManagedScriptProfiles`（`System.Text.Json` 默认忽略旧 `config.json` 中残留字段，升级零报错）。
   - `ConfigManager.cs`：`TryInstallMcpDefaults()` 仅设置 `config.McpEnabled = true`。

9. **`winui3/src/Yomori.App/ViewModels/MainViewModel.cs` & `ViewModels/MainViewModel.McpConfiguration.cs`**
   - `MainViewModel.cs`：
     - 清理所有 `_boundQueues`、`BoundQueueFor`、`BlocksManualQueueStart()`、`BindConditionalCommand`、`NoteConditionalSend`、`NoteConditionalNoWrite`、`ObserveConditionalAck`、`UpdateConditionalReceipt`、`EndConditionalBatch` 钩子（行号 2646、2697、2789、2818-2836、2886、3057、3215、3395-3405、8102、8116、8450-8451、8667-8725、9122、9464、9523、9632-9633），恢复主队列清晰主线。
     - `MainViewModel.cs` 第 191 行 `ScriptTaskIdentity.Migrate` 改为传空集合 `[]`（不再引用 `ManagedScriptProfiles`），仍继续为脚本任务生成稳定的 `McpTaskId`。
     - 新增 `StartFromMcpAsync(string? channelId, IReadOnlyList<string>? selectedTaskIds)`：复用 `RdpChannelPlanner.Plan` 与 `StartWithChannelAgentsAsync` / `StartScopeCoreAsync`，支持无 UI 阻断弹窗地启动整队、单通道或指定任务子集，并返回清晰结构化结果 `(bool Started, string Message, string[] Channels)`。
   - `MainViewModel.McpConfiguration.cs`：
     - 移除 `ReadManagedScriptSettingsBaseline`、`SaveManagedScriptSettings`。
     - 简化 `CanEditMcpConfiguration`（不再受 `BlocksManualQueueStart()` 和非传输态阻塞，仅在配置保存时保证原子写入与回滚）。

10. **`winui3/src/Yomori.App/Views/SettingsPage.xaml` & `SettingsPage.xaml.cs`**
    - `SettingsPage.xaml`（第 992-1039 行）：
      - 精简为单行 `McpSettingRow`：标题「本机 AI 接入（MCP）」+ 简洁 HelpTip（「开启后，本机 AI 客户端可查看画面、发送键鼠输入、管理脚本、修改配置并运行任务。默认免令牌直连本机回环；如需校验，设置环境变量 YOMORI_MCP_TOKEN 后重启。」）+ `复制地址`按钮 + `McpPortBox` + `McpEnabledSwitch`。
      - 移除 `McpAllowControlBox`、`McpQueueSwitch`（整行）、`McpConfirmSwitch`（整行）、`脚本授权`（整行）。
    - `SettingsPage.xaml.cs`：清理 `SyncMcpControlsUnsafe` 和事件处理中对已删控件的引用。

11. **测试、覆盖脚本与文档**
    - `winui3/tests/RunnerMemoryChecks/RunnerMemoryChecks.csproj` & `Program.cs` & `ScriptMcpChecks.cs` & `McpConfigurationChecks.cs` & `McpConfigurationRpcChecks.cs` & `McpChannelAgentRpcChecks.cs`：移除已删的受管脚本授权和条件队列测试，更新 RPC 回归测试覆盖精简后的 9 工具契约（无 confirmation 直达、无 revision 强卡点、已启用任务直接编辑、直接传路径导入、`yomori_tasks` 按通道/选中任务启动）。
    - `winui3/tests/AgentWindowChecks/AgentWindowChecks.csproj` & `Program.cs`：移除 `FullscreenTicket` 单元测试，更新 `LocalMcpAccess` 断言（保留回环/Origin/Host 与可选 Bearer 校验测试）。
    - `winui3/tests/Yomori.LogChecks/Yomori.LogChecks.csproj`：移除 `<Compile Include="../../src/Yomori.App/Services/ManagedScriptSettings.cs" />`。
    - `winui3/tests/WindowInputProbe/check_http.py`：若依赖旧工具名，同步对齐。
    - `winui3/tools/winui-catch-review.json`：移除已删文件/已删 catch 对应的旧条目，补充或核对新 catch 块，确保 `./winui3/tools/Test-WinUiLogCoverage.ps1 -Check` 零报错。
    - `winui3/CHANGELOG.md`：在「未发布 → MCP」下补充本次精简与放权的用户可见说明。
    - `winui3/docs/mcp-scripts.md`、`winui3/docs/window-mcp.md`、`docs/mcp-agent-integration.md`：同步更新工具清单与调用示例。

---

## 四、关键数据流与交互变化

### 4.1 典型 AI 交互对比（精简前 vs 精简后）

| 场景 | 精简前（卡顿路径） | 精简后（放权直达） |
|---|---|---|
| 看屏并点击按钮 | `access_capabilities` → `fullscreen_observe`（拿 5 秒票据+SHA-256）→ `fullscreen_input`（前/后重截算 SHA-256，动 1 像素即 `FRAME_STALE` 打回重试） | `yomori_screenshot` → `yomori_input(action="click", x, y)`，无票据、无像素摘要锁 |
| 下载脚本并建启用任务 | `yomori_scripts(catalog)` → `yomori_script_package(download)` 拿预览 → 等 `confirmation` 重发 → `yomori_scripts(installed)` → `yomori_script_task(create)` 拿预览 → 等 `confirmation` 重发（建完还是禁用的）→ `yomori_tasks(enable)` | `yomori_scripts(action="download", projectId=...)`（直接开始）→ `yomori_scripts(action="task_create", ..., enabled=true)`（一步到位直接启用） |
| 修改任务配置/参数 | `yomori_config(tasks)` 拿 64 位 revision → 先禁用任务 → 断开通道 → `yomori_config_edit` 带 revision → 删/移还要二次 confirmation | `yomori_config(action="task_update", ...)` 一步直达，不强制停用/断连/revision |
| 只运行某通道指定任务 | 先去设置页开「允许 AI 按通道启动任务」→ `snapshot_selected` 拿多套 digest → `start_selected` 带全套 digest → 重启异常还要人工弹窗结案 | `yomori_tasks(action="start", channel=..., tasks=[...])` 一步启动 |
| 通道代理部署 | `channel_agent(check)` 拿 revision → 断开通道 → `channel_agent(deploy)` 拿 confirmation → 重发 | `yomori_config(action="agent_deploy", channel_id=...)` 一步部署 |

### 4.2 统一鉴权数据流

```text
HTTP POST http://127.0.0.1:<port>/mcp/
  └─ LocalMcpAccess.Accept(local, remote, port, Host, Origin)
       ├─ 非回环 / 含 Origin 头 / Host 端口不匹配 → 403（防网页 CSRF）
       └─ 通过 → 检查环境变量 YOMORI_MCP_TOKEN
            ├─ 未配置（默认）→ 全部工具直接放行
            └─ 已配置 → 校验 Authorization: Bearer / X-Yomori-Mcp-Token / ?token=
                 └─ 通过 → 分发至 10 个公开工具（含统一显存流工具 `yomori_frames` 及旧名兼容路由）
```

---

## 五、边界与异常处理

1. **旧版 `config.json` 升级兼容**：旧用户配置里可能含有 `mcp_allow_control`、`mcp_conditional_queue`、`mcp_confirm_script_edits`、`managed_script_profiles` 字段。`System.Text.Json` 默认忽略未知属性，升级加载不报错；下次保存配置时自动输出干净结构。保留用户原有的 `mcp_enabled` 与 `mcp_port`。
2. **输入与截帧并发不再秒拒**：`_inputGate` 与 `_frameLimit` 改为带有限超时（如 5 秒 / 2 秒）的 `WaitAsync`，避免 AI 连续发指令或并行看屏+操作时莫名报 `WINDOW_BUSY`；超时仍干净返回明确错误。
3. **无阻塞 UI 弹窗**：MCP 触发 `yomori_tasks(action="start")` 时不弹 `DialogHelper.ShowMessageAsync` 阻断主控窗口，所有校验结果（如“通道未配置”“该通道无启用任务”）以结构化 JSON 直接返回给 AI。
4. **本地导入与解压基础防护**：`yomori_scripts(action="import", path=...)` 仍保留 `ExtractLocalZip` 的路径穿越校验（阻止 `..`、符号链接和 2 GiB/20,000 文件炸弹），避免损坏用户系统盘目录。
5. **通道/代理不在线或模式不支持**：返回直白中文错误与下一步建议（例如提示调用 `yomori_connect` 或部署代理），不伪造成功结果。
6. **主控退出与关停清理**：关闭 MCP 开关或退出应用时仍通过 `StopListenerUnsafe()` 释放监听套接字与活跃显存流，不留僵尸句柄。

---

## 六、验证方法与验收标准

按仓库规则：**禁止本地编译**，本地仅做源码/语法/日志覆盖检查，所有编译与测试在 GitHub Actions 云端执行。

### 6.1 本地无编译预检
1. 运行 `./winui3/tools/Test-WinUiLogCoverage.ps1 -Check` 与 `./winui3/tools/Test-WinUiLogCoverageFixtures.ps1`（纯 Roslyn 语法检查），确保 `winui-catch-review.json` 零报错。
2. 静态检查 `git diff`、`csproj` 文件引用、XAML 控件名与 `SettingsPage.xaml.cs` 对应关系，确保无遗留死引用。
3. 核对 `winui3/CHANGELOG.md` 已在「未发布 → MCP」写入用户可见变更。
4. 推送 `main` 前执行 `git fetch origin` 核对最新远端基线与快进关系。

### 6.2 GitHub Actions 云端验证（`.github/workflows/ci.yml` → `build.yml`）
推送后追踪对应 run ID 与 `headSha`，核实全部作业通过：
1. `adaptations`（脚本适配校验与 `RunnerMemoryChecks --adaptations`）
2. `build / package` 内全部编译与自动化测试：
   - `Test-WinUiLogCoverage.ps1 -Check`
   - `RunnerMemoryChecks`（更新后的精简 MCP 测试全通过）
   - `DiagnosticChecks`、`Yomori.LogChecks`、`DecodeChecks`、`ProcessHelperChecks`、`NotificationChecks`、`DailyOrchestrationChecks`
   - `Yomori.App` Release x64 编译与自包含发布打包
   - `AgentWindowChecks`、`WindowInputProbe`、Rust `agent-rs` 全部单测及 C++ `window_pipe_checks.cpp`
3. `archive` 与 `rolling`（`test-build` 标签）成功产包，交付对应运行 ID、SHA 及构建产物信息。

### 6.3 验收标准
- `tools/list` 返回且仅返回精简后的 **10 个核心工具**（9 个通用操控工具 + 1 个统一的 GPU 显存帧流工具 `yomori_frames`）。
- 设置页「设置 → 开发者」仅保留 **1 行** MCP 设置（开关 + 端口 + 复制地址），不再出现「允许控制」「允许 AI 按通道启动任务」「AI 修改脚本设置时二次确认」「脚本授权」。
- 开启 MCP 后（不设环境变量令牌），以下动作均可 **一次调用直接成功**，无 `confirmation_required`、`MCP_CONFIG_STALE`、`FRAME_STALE`、`CONTROL_DISABLED`、`NOT_ENROLLED` 拦阻：
  - 截图 + 桌面点击/按键/输入文本
  - 枚举并激活窗口
  - 修改设置/通道/任务（含已启用任务与参数）/子任务
  - 预检并部署通道代理
  - 下载/更新/按路径导入脚本并一步创建已启用任务
  - 按全队、单通道或选中任务直接启动/停止任务队列
- GitHub Actions CI 全绿，远端 `main` SHA 与本地提交一致。
