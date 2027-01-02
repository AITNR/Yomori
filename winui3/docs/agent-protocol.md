# Yomori 主控端与会话代理通讯协议 v1

## 原版 WinUI 与配套后台

Host 管道协议 `1.78`，配套 Rust 代理 `3.2.38`。管道版本来自 [Protocol.cs](../src/Yomori.Contracts/Protocol.cs)，代理发布版本来自 [Cargo.toml](../agent-rs/Cargo.toml)。两者分别控制本机工作区通信和代理配套关系。本文标题中的 v1 指主控端与会话代理的通信协议。桌面入口变更不改变会话代理协议。

### 工作区本机管道

- 桌面激活与管道命令分开处理。无参启动 `Yomori.exe` 打开或唤醒[原版 WinUI 主窗口](../../docs/yomori-host-workspace-guide.md)。单独的 `--legacy-ui` 只提示入口已合并，仍走同一主窗口。旧主控不会在接入失败时接管执行。
- 旧托盘和通知可传 `--host-workspace <GUID>`，仅接受非空 N 或 D 格式。末尾可附 `--show-run <32位批次标识>`，要求非空 N 格式。单独传批次、混合其他桌面参数或格式错误时拒绝。`DesktopActivation` 只传定位意图。指定标识时先匹配已有绑定，只接入已运行的后台，再通过 `activity` 核对原批次和代次。过期定位不切换来源、不启动任务。
- 数据检查由配套后台的 `--migration` 专用入口处理，`MigrationRequest` 和 `MigrationResult` 携带构建标识。`inspect` 生成来源预览，`match` 仅核对已有绑定。发现多个来源、未完成的切换或迁移冲突时，按原事务复核，不能借桌面参数创建或覆盖绑定。这个入口不属于业务管道的 `Command`。
- 正常启动在确认绑定后先探测已有后台，持启动锁复查，确认不存在时才以 `--workspace` 和 `--tray` 启动配套进程。接入已有进程不会追加 `--allow-*` 权限。权限变更须在空闲时显式确认重启，再按新快照核对。接入超时或身份不明时保留离线状态。
- 独立运行时，`server/Yomori.Host.exe --workspace <GUID>` 与 `client/Yomori.Control.exe <GUID> snapshot` 不需要启动前端。管道名按当前用户、Windows 会话、后台目录和工作区编号区分。双方在握手前核对对端进程路径、会话、用户及完整性级别。
- 每条消息以四字节小端正整数标记 UTF-8 JSON 的字节数，上限 1 MiB。`Hello` 与 `Welcome` 的工作区、主次版本、构建标识必须一致，且后台必须支持客户端要求的能力。能力不匹配或版本不一致时拒绝业务请求。客户端还核对后台进程和非空代次。`Request` 绑定代次，`Reply` 必须匹配请求编号和后台代次。写入结果未知时按原操作查询，不能自动重发。

#### 本次程序授权与长期计划授权

[设置请求](../src/Yomori.Host/HostState.Settings.cs)核对配套桌面进程、后台代次、配置 `Version` 和日历 `Revision`。以下两个 `Target` 复用设置命令，不能互换票据。

- `programs` 仅用于[本次启动](../src/Yomori.Host/HostState.ProgramApprovals.cs)。`settings-credential-prompt` 生成候选清单，`settings-credential` 确认执行范围和程序索引。确认后生成的单次启动清单有效期为 1 分钟，只有匹配票据的子进程可消费。先消费再复核目录、范围、版本和程序身份。`settings-usage` 返回本次已核实的清单标识。
- `scheduled-plans` 用于[长期计划](../src/Yomori.Host/HostState.PlanApprovals.cs)。`settings-usage` 在 `ObjectId` 中返回 `PlanApprovalStatus`，`Saved` 与 `Active` 分别表示已保存和当前生效。`settings-credential-prompt` 传 `Enabled=true`，返回 `PlanApprovalOffer`。后台核对进程和启动时间。原窗口须在 3 分钟内用 `settings-credential` 提交 `Enabled=true`、一次票据 `Instance` 和 `Name` 中的 `PlanApprovalSelection`。所选时段的执行位置与程序集合须和所选通道标识、程序索引完全一致。`Enabled=false` 不带票据或选择，撤销全部长期授权并使未用的选择失效。丢失响应时重查状态，不自动重发。
- 保存替换旧清单，本次不激活。正常启动仅在无本次票据且除工作区参数和可选 `--tray` 外无其他授权参数时尝试[恢复计划](../src/Yomori.Host/HostState.PlanRuntime.cs)。引导未完成、维护或阻断时不恢复。按实际生效的日历规则复核整组队列、目标及程序，只允许后台自动认领。认领前、持锁后及等待恢复时再次检查。手动或外部 `start` 不能借用此权限，撤销不停止已派发的任务。

#### 首次引导和本机组件操作

- [首次引导](../src/Yomori.App/ViewModels/HostPageModels.Wizard.cs)通过 `profile` 的 `Target=telemetry` 保存变更的隐私选择并读回。`channel-prompt` 申请 `ChannelAction.Kind=wizard-setup`，不带 `Channel`。同一配套桌面在 60 秒内以 `channel-apply` 提交一次票据 `Instance` 和新的 `Operation`。需要补充 INI 时，先核对原操作与系统版本，正文只随确认提交，不写入操作记录。
- 受理后以原 `Operation` 作 `Instance`，通过 `wizard-status` 读 `ChannelDetails.Wizard` 或通过 `wizard-cancel` 请求取消。执行中连续 25 秒没有心跳即请求取消，已经完成的系统修改可能保留。[桌面完成确认](../src/Yomori.Host/HostState.Wizard.cs)要求同一进程、代次和版本，且检查结果为 `ready` 并在 10 分钟内。`complete-wizard` 使用新操作号，`Instance` 指向检查操作，`Enabled=true`，`Name` 必须匹配当前 `manual` 或 `automatic`。回读 `WizardPending=false` 后才算完成。配套 Control 只可用空 `Instance` 明确确认当前日历状态，不能代办系统配置或取得桌面检查回执。
- [本机随包组件卸载](../src/Yomori.Host/HostState.RdpUninstall.cs)也走无通道的 `channel-prompt` 和 `channel-apply`，使用独立的 `rdp-uninstall` 动作。`Generation` 绑定系统远程桌面版本和安装编号。核验来源、空闲状态和一次确认，受理后的 `pending` 用 `operation` 查原操作。部分还原、结果未知和成功分别处理。

#### 历史、异常与通知

- [历史读取](../src/Yomori.App/ViewModels/HostPageModels.HistoryReader.cs)限定同一代次。`history` 按 `Offset`、`More` 读取批次，每页最多 50 条。前端按批次 `Target` 查询 `activity`、`script-lines` 和 `stats-page`，核对返回的 `ObjectId`。活动和日志按新到旧分页，游标变化时停止拼接。只有同批次追加的统计可跨序号续读。`legacy-stats` 单独分页读取迁移统计，`Loading=true` 时等待读取完成，旧统计行不能用于定位现行批次。
- `findings` 仅查询已结束批次，绑定查看进程、批次和非空 `Lease`。分析阶段变化时不能混合分页，结束查看用 `release-findings` 释放。`shots` 和 `shot-part` 另需本次异常截图授权。`history-folder` 只返回经核实的当前工作区日志目录，不接受自选路径。
- `notices` 读取通知。[通知变更](../src/Yomori.Host/HostState.History.cs)用 `read-notice` 和新操作号，单条 `Target` 为通知标识，省略 `Scope` 标已读，`remove` 删除。`read-all` 或 `clear` 以核对过的通知标识列表版本作 `Target`，列表变化须刷新后重选。

#### 脚本适配与图标

- [后台](../src/Yomori.Host/HostState.ScriptAdaptations.cs)负责检查、网络设置和持久缓存。两条命令均要求配套桌面进程身份仍匹配，且距最近一次 `Offset=0` 的 `snapshot` 不超过 45 秒。`adaptation-check` 只带当前配置 `Version`，并发检查复用正在执行的请求。未配置、维护、阻断或有未决操作等情况下不能启动。受理后按 `Snapshot.Adaptations` 核对进度和结果。新桌面接入或距上次自动检查满一天时才尝试自动检查，更新代理配置待核实时暂停同版本自动检查。
- `adaptation-part` 只读取后台已验收的签名内容。`Target` 为 `library` 或 `icons`，`Name` 为载荷摘要，`Index` 为修订，`Offset` 按 [192 KiB](../src/Yomori.Contracts/ScriptAdaptations.cs) 对齐。`Reply.AdaptationPart` 返回对应分片。版本变化先重取快照。[前端](../src/Yomori.App/ViewModels/HostPageModels.ScriptAdaptations.cs)分别检查长度、分片、签名、摘要和修订，再更新内存中的适配库或图标。失败保留原内容，不接受任意文件路径。

#### 自动退出和关机倒计时

- [前端](../src/Yomori.App/ViewModels/HostSession.Countdown.cs)取得新快照且无草稿、未决操作时，才按 `ShutdownBatch` 或 `AutoExitBatch` 发送 `confirm-idle`，只带原批次 `Target`。[后台](../src/Yomori.Host/HostState.Shutdown.cs)逐一核对在线桌面进程、启动时间及批次。确认自该次快照起有效 2.5 秒，新快照使旧确认失效，重发不能续期。Control 和托盘不能替桌面确认。
- 自动退出可在无前端时进行。自动关机另外要求已启用并授权本机执行和关机、本机参与且所有通道完成、配置不变，到期至少有一个在线配套界面且全部确认空闲。延迟 0 按 60 秒计。`cancel-auto-exit` 和 `cancel-shutdown` 分别以原批次 `Target` 取消对应倒计时。目标失效时重读快照。`cancel-shutdown` 不能撤回已提交的系统关机。停止 Host 另用 `shutdown`。关机请求未获确认不自动重试，重启不重放。

### 前端重接和退出

- [HostSession](../src/Yomori.App/ViewModels/HostSession.cs) 按后台代次、快照和游标更新页面。切换代次后丢弃旧回调。可记账的写入按原操作标识查询 `operation`，无响应不能推断未执行。`acknowledge-interruption` 记录人工核实，原结果仍为未知。结束维护另发 `resume`，不得自动重放任务或输入。
- 仅退出界面不发送 `shutdown`。退出全部由 [HostSession.Shutdown](../src/Yomori.App/ViewModels/HostSession.Shutdown.cs) 核对当前代次和批次，先 `prepare-shutdown`，确认进入维护后再 `shutdown` 并核对进程退出。若结果不明，先查原后台和数据占用，不应立即启动其他版本。
- 接入、状态恢复和回退仍需在同一候选包验证。字段和消息以 [Protocol.cs](../src/Yomori.Contracts/Protocol.cs) 为准，桌面激活参数不改变下文 Rust 代理帧格式。

### 工作区脚本下载凭据

`mirror-credential-prompt` 仅由配套 WinUI 前端申请。后台验证进程和启动时间，将一次确认绑定到该进程、配置版本及日历修订，60 秒内使用。`mirror-credential` 使用 `Instance` 提交本次确认。保存须显式开启 `Enabled` 并提供 `MirrorCredential`，清除须显式关闭并省略凭据。禁止在其他命令中携带该字段。凭据只供后台写入或清除当前工作区的 Windows 凭据管理器条目，不能写入操作记录、快照或诊断输出。结果不明时先核实状态，不自动重试。

### 工作区窗口与桌面实时控制

以下约束用于配套开发和测试，实际可用范围以工作区界面和单独验收结果为准。

- 工作区 `yomori_skydive` 外部委派要求 MCP 写入及本机允许外部申请。`targets` 返回的 `channel`、`target`、`scope` 必须配套使用，`window` 与 `desktop` 不可互换。`tools/list` 与 `start` 按同一输入权限限制 `strategy`。未授予输入权限时仅接受 `auto`，本机确认后仅能观察。已获输入权限时，`auto` 由本机选择控制模式，`absolute` 与 `relative` 分别限定为绝对定位和相对移动。三种策略都允许本机选择仅观察或拒绝。外部委派禁止开麦。
- 原 `sky-live-prepare` 和 `sky-live-open` 仅凭观察确认不授予输入。控制另需本机确认绝对或相对模式，对应 `confirm-live-absolute` 和 `confirm-live-relative`。外部委派不能替用户选择模式。窗口、桌面分别校验，不能互相替换。
- `control.live` 每组使用新的 `Operation`，`Target` 为原审核编号的 N 格式。`Version`、`Instance`、`Lease`、`Binding`、`ViewerWindow` 和 `Channel` 应与开流时一致。`LiveControl` 传递命令、网格宽高、相对模式、帧序号和采样时刻。序号和时间仅用于核对新鲜度与顺序。后台从原审核与画面绑定取代理代次、显卡和窗口引用，不能由前端指定。
- 普通选窗引用自签发起 30 秒有效。工作区前台窗口开流要求 Rust 代理 3.2.38 或更高版本。先通过 `window_input_capabilities` 探测 `sky-live-window-v1`，再用仍有效的选窗引用发起 `gpu_video_info` 观察请求。代理为本次获准的管道保留原窗口身份，期限取本次授权剩余时间。本机最长 300 秒，外部委派最长 120 秒。持续取帧或复核身份不会推迟截止时间，也不会续期或重新签发普通选窗引用。
- 开流后通过 `sky_live_window_check_v1` 复核原窗口身份。代理检查采集和视频代次、前台窗口代次、原程序和窗口、显卡、客户区尺寸、期限及撤销状态。普通引用到期后可在授权期内继续核验原窗口。切换前台后再切回、窗口被替换、管道已释放或核验失败时，不能沿用原授权。私有绑定仅供该管道使用，不交给读者，也不授予输入权限。
- 本机另行批准控制后，每组输入还须通过 `window_input_capabilities` 单独核对 `sky-bound-window-v1` 和 `sky-receipt-v2`。`gpu_v2_info` 使用 `sky-bound-window-v1` 和同一管道的原窗口身份证明取得独立输入源。缺少能力或身份不符时拒绝控制，不能退回普通选窗或观察通道。`LiveResult` 分别返回投递状态、已完成数量、释放结果、帧证据与原因码。投递回执不证明目标程序已采纳，未知状态不能据此重发。

### 工作区未决输入核实

`control.live` 的操作意图仅保留方法、操作编号、通道与画面实例。执行命令和帧内容不能进入恢复记录。投递或释放未确认时，按原操作编号查询。`manual-input`、`sky-navigation` 和 `control.live` 的未决记录均返回 `uncertain` 且阶段为 `input-recovery`。须独立核实远端键鼠释放和实际效果，不能用脚本进程退出作为证据，也不自动重放。

先断开原工作区画面。输入仍在执行、原画面仍在，或实时控制的流及相关画面资源尚未释放时，后台拒绝确认。本机人工核实后复核后台代次和原未决操作编号，再用原 `Operation`、`Enabled=true` 调用 `acknowledge-interruption`。`acknowledged` 只记录人工核实，原结果仍未知。未决项处理结束后须另行 `resume` 才能退出维护。

## 远程单项交接（配套代理 3.2.31）

验收预约与已冻结的交接分别判断。尚未生效的预约在断线或到期后丢弃；已受理的即时交接与停止并发时，仍须执行一次定向清理，不能仅凭存在票据跳过。每项离开监控时在发送门内撤销延迟回车，只有所有启动器已确认退出，工作进程才能独立满足交接条件。释放回执不明时，决策入口在申请写权前先按原连接、代次和原隔离记录核实空闲。

`task_handoff_v1` 使用现有认证连接。`key` 绑定正在执行的命令，`x` 与 `delta` 分别是执行位置和本次 `task_started` 序号，`text` 是仅留在主控与代理之间的随机票据。`button=handoff|review|restart|skip|continue`。仅在监控等待点接受申请，`review` 只等本次直接进程退出。票据不续期，120 秒到期；任务变更、断线、总锁或所有权失效后不得转移。`accepted` 不是交接完成，等待匹配的 `handoff` 事件。

交接不清除执行器的 busy。仅 `handoff_input_v1` 能以原连接、原票据和前台窗口短引用创建受限输入所有者，之后按原统一输入批次及释放协议执行。每批和每次派发重新检查授权，原代理通过输入空闲检查后才接收下一步决定。`handoff_end` 明确记录决定，重启时同一队列位置以新开始序号重新登记。交接异常不放行后续派发，不切换成整树清理或正常退出关游戏。

## 任务执行证据（代理 3.2.29）

`events` 增量包含 `task_started`、`task_done`、`finished`。可选 `ObservedAtMs` 为事件观察时的 Unix 毫秒；`ScriptExited`、`GameAlive` 和 `ExitCode` 分别反映登记进程退出、保护对象存活和实际退出码。按原指令、序号和执行列表中的位置关联，非零退出码不能解释为业务结论。旧代理缺失证据时保持未知。

常规 `stopScriptOnly=true` 按原命令 ID 传递，不能隐式升级为正常停止。只停止持有进程对象且同一会话的登记脚本；不对同名、未证实后代或受保护目标整树清理。`finished` 不作为释放输入的依据。仅停模式保留会话；独立的显式紧急停止仍可中断该模式。

## 窗口身份与普通输入证据（代理 3.2.28）

- `window_v2_action` 的内部 `button=verify_foreground_v1` 只核验指定引用，返回 `current` 或 `switch`。仅后者允许进入原激活事务，派发前仍核验同一目标。成功切前台只保留同一窗口生命周期内尚未到期的引用，不复制旧控制权、帧绑定或输入栅栏。断线、停止、销毁、授权失效仍清退引用。
- 普通输入协商 `window_input_capabilities(text=mcp-receipt-v1)`，应答精确匹配后沿用 `input_open_v1`，在 `input_batch_v1.button` 标记同一能力。只允许未创建作业的预检拒绝返回 `mcp_zero_v1:<serial>:<枚举原因>`。主控核对调用 ID、批次、写出、代次和负载，不认识的原因或不确定交付均不能证明未派发。旧版不发标记。
- 执行报告增加 `reason` 和 `attempted`（中断项是否尝试有副作用的 API）；7 表示在已成功的调用之间中断，8 表示尚未尝试当前项时引用到期。`dispatched` 是完整成功项累计动作数，不是失败项中已执行的系统调用次数。释放由 `input_end_v1` 或同代次 `input_idle_v1` 另证，不能由停止请求推导。

## 连续只读窗口视频（代理 3.2.25）

仅用于连续模式及其关闭清理，沿用 `mcp_call` / `mcp_reply` 的 ID 关联和本机 `window_pipe_v1`，不改变旧操作。以下操作均须指定 `processExe`，不接受 `windowInput`、`afterInputSequence`、诊断或输入租约。开流探测失败不自动降级。

- `gpu_video_info`：`key` 是硬件 LUID，`button` 为 `foreground`（唯一前台且无窗口租约）或 `observe`（按 v2 选择，`text` 可传 `window_ref`）。在桌面线程解析并核验，返回只读 `windowBinding`、客户区尺寸及 `data` 中的 LUID；不启动 WGC。绑定限当前连接及停止代次，最多 8 个，空闲 45 秒失效，覆盖正常握手、管道空闲和首次借帧期限。
- `gpu_video_start_v1`：首次借帧时发送一次，`key` 为只读绑定，`text` 为两张不同的独占写槽名，以 `|` 分隔；`width/height` 对应探测结果。主控验证代理版本和 `data=window_publisher_v1` 回执。回执只确认映射已打开，不代表首帧成功。此后不逐帧调用代理。每轮重新命名，停流时以首槽标识本轮。
- 共享控制块：192 字节，24 个对齐的 64 位小端原子字。0–6 依次为 `0x31564d59`、版本 1、字节数、代次、宽、高、LUID；7–13 为目标 FPS、停止位、主控和代理的开机毫秒心跳、发布数、双槽忙计数、终态（0 运行，1 结束，-1 出错）。14–15 保留。两个槽从字节 128、160 开始，各有状态、发布序号、WGC 源时间（100 ns）、采集时间（Unix ms）。控制块及自动复位事件由主控按通道账户 ACL 创建，代理仅打开。事件允许合并，不用事件次数计算帧数。
- 代理只占空闲槽，写纹理后将互斥键 0 交到 1，填完元数据再发布就绪；主控认领最新槽，旧槽也要取还互斥键。键 1 交回 0 后才能标空闲。状态依次为 0 空闲、1 写入、2 就绪、3 读取。两槽忙时跳过，静止时不造帧。新读者不收加入前的源帧。双向心跳超时阈值为 6 秒，与是否有新帧无关。
- `gpu_video_read`（仅兼容旧主控）：`key` 为只读绑定，`text` 为主控分组独占的命名写槽，`width/height` 与探测一致。首次请求在独立线程创建本窗口的 WGC 采集器，后续每次请求返回一张更晚的真实源帧。`frameSeq` 与 `data` 为 WGC 的 100 ns 源时间，`capturedAtMs` 按帧龄换算；不生成待确认控制帧。约 1.2 秒无新帧时只返回 `data=window_video_idle`，不写槽、不生成票据，读者原有借还超时不变。每组一个在途请求，代理非阻塞有界投递，单个读者的输出互斥忙时跳过该读者。
- `gpu_video_stop`：传相同绑定及首写槽，停止对应采集，不排入桌面或视频读取队列。`data=stopped` 表示该槽已无活动采集或采集线程已释放所持资源，不表示驱动已回收物理显存。急停或断线取消相关工作，急停后的停止请求和重复停止请求仍须等工作线程释放资源；新发布器还会检查共享停止位和主控心跳；旧逐帧模式空闲约 3 秒退出。不得记录写槽、绑定、票据或图像内容。
- `gpu_video_release`：每个成功的探测对应一次按绑定 `key` 归还，包括开流后尚未借帧就退出的情况。最后一个读者退出即删除绑定，不影响同窗口的其他读者。

### 激活同一窗口时保留只读视频

- 主控仍先做原有 v1 / v2 能力检查，串行撤销旧输入凭证及普通管道。仅在同连接有候选连续组且代理支持 3.2.25 时，用一次 `window_video_activate_v1` 代替通常的前台激活。`processExe` 为目标，`key` 可传有效窗口引用，`text` 是主控快照中的 1–8 个不同只读绑定，逗号分隔。外部调用不能指定绑定。不得附带租约、控制帧、输入序号或诊断参数。
- 代理在同一桌面操作中检查原目标、前台、存活、客户区和设备；切焦前仅 observe 可跨失焦，切焦后再次验证。内部成功回执 `already_foreground:mask` 或 `activated:mask`，十进制 8 位掩码按请求顺序从低位标记保留的绑定，0 表示无可保留来源。对外仍返回原激活结果，不暴露掩码和绑定。错误、掩码越界、超时、急停、迟到回执不得恢复视频或重放激活。
- 视频停止代次独立于输入代次。仅经核验的前台激活允许不推进视频代次；真正停止及连接换代仍撤销视频。旧控制帧、输入时序凭证和旧窗口引用不随视频保留。恢复、关闭等动作仍按原路径撤销旧流。没有相符绑定时不改用其他窗口。

## 窗口扩展 v2（本地试装）

`window_v2_capabilities` 必须在同连接返回 `window_v2`。`windows_list` 传 `processExe`，结果在 `data` 中编码 JSON。`window_v2_action` 用 `button` 指明 foreground、restore、pick 或 pointer，`key` 传选择引用，点击用 `text` 传凭证，`x/y` 为客户区像素。仅 pick 签发预览，不能申请租约。

`gpu_v2_info` 用 `key` 传硬件 LUID，`button` 传 observe/control，`text` 传可选引用。`gpu_v2_read` 和 `gpu_v2_png` 使用返回的来源绑定作 key，text 为槽，PNG 的 button 可传当前租约。只有控制帧可用 `gpu_v2_confirm` 确认同槽、时间、设备、租约和停止代次。帧管道与旧握手不变。下述单次激活为 v1。

> 可选窗口激活扩展：不变更 v1 握手。每次先以 `mcp_call` 的 `window_activate_capabilities` 查询同一连接，须收到 `window_activate_v1`，再以 `window_activate` 携带 `processExe`。不携带输入租约或帧。成功 `mcp_reply.data` 仅为 `activated` 或 `already_foreground`，失败不得重放。见[调用条件及旧帧撤销](window-mcp.md#显式激活窗口)。

- 适用对象：`Yomori.exe` 主控与 `Yomori.Agent.exe` 会话代理。当前随包交付 Rust 代理；.NET 2.x 仅作旧版兼容说明。
- v1 是基础信封，扩展按实际连接协商。下表列常用消息，不是公开 MCP 工具清单。
- 对照入口：[主控协议类型](../src/Yomori.App/Services/AgentProtocol.cs) · [Rust 协议类型](../agent-rs/src/proto.rs) · [预检与兼容](../../llmdoc/environment/preflight.mdx)。下方迁移记录中的版本和验证进度只对应当时阶段。
- 样本目录：`tests/fixtures/agent/`

---

## 1 范围与前提

1.1 本协议只覆盖主控端与目标会话代理之间的控制通道。代理启动方式、文件落盘归属、任务语义不属于本协议范围。

1.2 传输基于本机回环 TCP。两端均为单机进程，不跨机器；绑定地址固定为 `127.0.0.1`。

1.3 主控端监听，代理端主动连接。代理端不监听任何端口，因此本机进程无法向代理下发命令。

1.4 认证采用挑战应答。协议中传输的是 HMAC 结果，不传输密码原文。

1.5 状态、日志和运行事件由代理主动推送。`command` 有 `ack`，`mcp_call` 按调用 ID 匹配 `mcp_reply`。主控未及时取得 ACK 时继续观察原命令，不据此重发。受理、实际执行和终态是不同证据。

---

## 2 拓扑与端口

```
主控端（管理员）                                  代理（目标会话）
  监听 127.0.0.1:<port>  ◄─── 主动连接、失败重试 ───  Yomori.Agent.exe
  accept → 认证 → 建会话
```

| 项 | 规定 |
|---|---|
| 绑定地址 | 仅 `127.0.0.1`。禁止 `0.0.0.0` 与 `::` |
| 端口分配 | 使用通道字段 `agent_port`。配置规整先处理默认目标，再按顺序保留合法且未重复的端口；缺失、越界或重复时尝试重新分配 |
| 端口取值 | `23200`–`23999`，从低到高查找配置未占用的端口。实际监听另行验证。`23100` 是可选本机 MCP 的默认端口 |
| 端口传入代理 | 写进计划任务命令行：`--agent --connect:127.0.0.1:<port>` |
| 端口冲突 | 监听失败必须报错并指出被占用的端口，不得静默降级 |
| 单账户并发 | 一条连接对应一个账户。同一账户同时只允许一个通道处于执行中 |

端口不得由通道列表序号推导。删除一个通道会使序号漂移，已部署代理的参数仍指向旧端口，表现为代理进程存在但无法连接。

---

## 3 帧格式

3.1 帧为 NDJSON：一行一条完整 JSON 消息，UTF-8 编码，以 `\n` 分隔。行尾必须有换行。

3.2 JSON 采用紧凑格式（无缩进）。中文不转义，与现有 `JavaScriptEncoder.UnsafeRelaxedJsonEscaping` 行为一致。

3.3 主控按字节限制单行：一般为 1 MiB，`shot` 与 `mcp_reply` 为 12 MiB。不能把大帧限额用于普通命令或日志。

3.4 接收方按换行分帧。允许粘包（一次读取含多行）与拆包（一条消息分多次到达）；只处理以换行结尾的完整行，残余字节缓存到下一次读取。

3.5 所有消息带 `type`。握手阶段 `id` 为空串；任务消息使用命令 ID，`mcp_call` 与 `mcp_reply` 使用调用 ID。心跳和连接控制消息不代表任务。

3.6 基础信封从 `type`、`id` 开始。下表用于查字段含义，序列化顺序与可选字段省略条件按对应方向核对 `AgentProtocol.cs` 的显式写入、Rust `proto.rs` 的序列化声明及黄金样本，不按表格自行重排。

---

## 4 认证

### 4.1 流程

```
主控 → challenge  { "nonce": "<32 字节 base64>" }
代理 → auth       { "mac": "<base64>", "agentNonce": "<16 字节 base64>" }
代理 → hello      { 版本、实现、账户、会话、完整性级别、上次指令终态 }
主控 校验通过 → hello_ok
     校验失败 → hello_reject{ "reason": "认证失败" } 后断开
```

顺序为 `challenge → auth → hello → hello_ok`，与 P0 黄金样本一致。代理在 `auth` 之后立即发送 `hello`，不等待认证结果，少一次往返。主控在收到 `hello` 后统一校验 `mac` 与合理性检查，决定回 `hello_ok` 还是 `hello_reject`。

### 4.2 密钥派生

```
salt = "yomori-agent-v1" + slug
key  = HMAC-SHA256(UTF8(password), UTF8(salt))
mac  = HMAC-SHA256(key, rawBytes(nonce) || rawBytes(agentNonce))
```

`slug` 为账户名派生值：取 `域\账户` 的账户段，仅保留字母、数字、`-`、`_`，转小写，超过 32 字符截断，空值兜底 `default`。

参与 HMAC 的必须是 base64 解码后的**原始字节**，不是 base64 文本。拼接顺序固定为 `nonce` 在前。比较必须使用定时安全实现（C# `CryptographicOperations.FixedTimeEquals`，Rust `subtle::ConstantTimeEq`）。

### 4.3 密钥来源与下发

1. 密码固定复用目标通道已保存的 RDP 密码，不设独立代理密码入口。
2. 主控端调用 `RdpSessionService.ResolvePassword(host, targetUser)` 读取密码。该方法处理了未落盘密码、环回别名与历史凭据键回退。
3. 主控端派生 key，写入 `%ProgramData%\Yomori\rdp\<slug>\agent.key`，内容为 base64 的 32 字节，不写密码原文。
4. `agent.key` 的 ACL 必须切断继承且不复制父目录 ACE，仅保留 `Administrators` 完全控制与目标账户读取。**不得**使用 `BUILTIN\Users` 显式拒绝：通道账户本身属于 Users 组，Deny 优先于 Allow，会连目标账户一起挡住。写完回读 ACL 断言：`Administrators` 与目标账户必须有 Allow，`BUILTIN\Users` 不得有 Allow；不通过即中止部署。
5. 代理启动时读取 `agent.key`。读不到或为空时写日志"未配置代理连接密码"，且不尝试连接。不得退化为无密码直连。
6. 保存通道密码成功后自动重算并覆盖 `agent.key`。覆盖使用临时文件加 `MoveFileEx(REPLACE_EXISTING)`，不得先删后写。已建立的会话不受影响，下次重连使用新 key。

### 4.4 失败处置

| 场景 | 处置 |
|---|---|
| 认证失败 | 发送 `hello_reject` 并断开，代理侧写明确日志 |
| 连续失败 3 次 | 该端口冷却 30 秒 |
| 握手总时限 | 建立连接后 5 秒内完成 `challenge` → `auth` → `hello` |
| 校验失败 | 不重试、不降级 |

保留一项零成本合理性检查：`hello.pid` 应与 `GetExtendedTcpTable` 查到的对端 PID 一致，映像名应为 `Yomori.Agent.exe`。该检查不用于认证，仅用于排除连错端口等事故。

---

## 5 消息表

### 5.1 握手

| 消息 | 方向 | 字段 |
|---|---|---|
| `challenge` | 主控 → 代理 | `type`、`id`、`nonce` |
| `auth` | 代理 → 主控 | `type`、`id`、`mac`、`agentNonce` |
| `hello` | 代理 → 主控 | `type`、`id`、`agentVersion`、`impl`、`user`、`sessionId`、`integrity`、`pid`、`lastCommandId`、`lastPhase`；按版本另有 `activeCommandId`、`supportsPause`、`conditionalQueueTerminal`、`rawLogV1` |
| `hello_ok` | 主控 → 代理 | `type`、`id`、`serverVersion`、`heartbeatSeconds` |
| `hello_reject` | 主控 → 代理 | `type`、`id`、`reason` |

`lastCommandId` / `lastPhase` 描述代理记住的最近终态；当前活动命令另看 `activeCommandId`。握手字段不是持久去重凭据，代理能力也不代表主控公开同名工具。

### 5.2 指令与执行

| 消息 | 方向 | 字段 |
|---|---|---|
| `command` | 主控 → 代理 | `type`、`id`、`createdAt`、`controllerUser`、`tasks[]`、`shutdownAfterDone`、`shutdownDelaySeconds`、`enableTimeoutScreenshot`、`preWaitDoneForOrder`、`notifyOnTaskDone`、`notifyOnAllDone`；可选 `rawLogV1`、`enableLogErrorScreenshot`、`enableModelLogErrorScreenshot`、`includeStatsRuns`、`stallGuards` |
| `ack` | 代理 → 主控 | `type`、`id`、`ok` |
| `stop` | 主控 → 代理 | `type`、`id`、`emergency`、可选 `stopScriptOnly` |
| `set_paused` | 主控 → 代理 | `type`、`id`、`paused`，先核对 `supportsPause` |
| `status` | 代理 → 主控 | `type`、`id`、`agentUser`、`agentVersion`、`phase`、`statusText`、`currentTask`、`progress`、`total`、`elapsedSeconds`、`updatedAt`、`machine`、`events[]`、`liveLogProtocol`、`liveLogError`、`candidateProcesses[]`、可选 `terminalOutcome` |
| `log` | 代理 → 主控 | `type`、`id`、`seq`、`time`、`taskName`、`message`、`level`、`isAbnormal`、`compact`、`kind`、`captureTail` 和 `rawCaptureId`（可选） |
| `capture_log_error` | 主控 → 代理 | `type`、`id`、`taskName`、`captureId`、`tailToken` |
| `stats` | 代理 → 主控 | `type`、`id`、`records[]`，按命令和实际记录可附 `runs[]` |
| `shot` | 代理 → 主控 | `type`、`id`、`taskName`、`stage`（`before_kill` / `after_kill` / `log_error`）、可选 `captureId`、`mime`（`image/png`）、`width`、`height`、`data`（base64） |
| `ping` / `pong` | 双向 | `type`、`id`、`t` |
| `bye` | 双向 | `type`、`id`、`reason` |
| `mcp_call` | 主控 → 代理 | `type`、`id`、`op`、`x`、`y`、`endX`、`endY`、`width`、`height`、`maxWidth`、`delta`、`scancode`、`extended`、`holdMs`、`button`、`key`、`text`（Rust 3.1.0+） |
| `mcp_reply` | 代理 → 主控 | `type`、`id`、`ok`、`error`、`width`、`height`、`sourceWidth`、`sourceHeight`、`frameSeq`、`capturedAtMs`、`data` |

按操作及能力，`mcp_call` 还可带 `processExe`、`windowInput`、`afterInputSequence`、`diagnostics`、`frameTiming`、`excludeCursor`，`mcp_reply` 可附 `windowBinding`、`frameTimingUs`。这些是主控和代理间的字段，不能直接作为外部工具参数。

**独立窗口只读。** `gpu_window_info` 必须带 `processExe`，`key` 是显式硬件 LUID 的规范有符号十进制字符串，成功返回 `data`（同一 LUID）、原生客户区尺寸和独立绑定。`gpu_window_read` 的 `key` 改为该绑定，`text` 为目标写槽，尺寸与进程名必须匹配。不依赖显示器生产者，不接受租约，不生成 `gpu_confirm` 所需的待确认帧。旧代理拒绝时终止，不改发其他操作。采样启用时该读取与 `gpu_read` 同属只读窗口身份统计。

**直接显存模式。** 主控在同一连接发送 `gpu_info`（可带 `processExe`）。成功时 `data` 是十进制 LUID，`frameSeq` 为 0，返回原生尺寸和可选的内部窗口绑定。代理不支持、连接代次或停止代次改变时拒绝，不改发 `observe` 或 `observe_window`。

`gpu_read`（只读）、`gpu_control`（窗口控制观察）、`gpu_png`（兼容 PNG）复用 `text` 传主控生成的内部槽名、`key` 传内部绑定，`width/height` 指定原生尺寸。直连 PNG 可用 `button` 传原租约 ID。回包 `data` 和 `frameSeq` 均为 WGC 源时间刻度，`capturedAtMs` 为换算后的 Unix 毫秒。像素经独立共享纹理交付，不在这个回包内。待确认帧不含 `windowBinding`；仅在窗口 PNG 编码或应用消费成功后，主控用 `gpu_confirm` 的 `text` 和 `key` 传原槽名和源刻度，代理复核身份、代次和帧龄，返回输入观察的绑定和序号。普通只读流不发送确认。不要记录内部槽名、绑定或租约 ID。见[本机共享帧](shared-frames.md)。

**普通模式。**

窗口取帧扩展不更改握手或旧消息形状。主控在当前连接发 `mcp_call`（`op: "window_capabilities"`）；仅在收到 `ok: true` 且 `data: "window_capture_v1"` 后，才在同一连接发 `op: "observe_window"` 与 `processExe`。成功的 `mcp_reply` 额外携带 `windowBinding`，`data` 是原生客户区 PNG 的 base64，源尺寸与输出尺寸相同；`capturedAtMs` 是代理读到 WGC 帧时的 Unix 毫秒数。其他请求和回包省略扩展字段。主控的等待者及能力缓存属于具体 TCP 连接，重连后重新协商，旧连接回包不得作为当前连接结果。公开工具参见 [MCP 窗口取帧](window-mcp.md)。

输入扩展在同一连接另行探测 `op: "window_input_capabilities"`，要求 `ok: true` 且 `data: "window_input_v1"`。合并上游后的测试包使用 Rust 3.2.9；版本号不能代替能力探测。探测通过后才发送 `op: "window_input"` 及 `windowInput` 对象：`action`、`binding`（可选）、`frameSeq`（可选）、`leaseId`（可选）。键、坐标、鼠标键、滚轮量复用原有 `mcp_call` 字段。`acquire` 成功时 `data` 为租约 ID；其他操作成功时为空。`op: "window_input_stop"` 不携带扩展字段，在目标连接的读取路径上使排队的旧输入失效并清理该租约，不停止任务队列。代理在连接关闭时也尝试清理；释放失败则保留待清理状态，拒绝新输入并继续尝试。主控不会在新连接重发回执不确定的动作。公开参数参见 [MCP 窗口取帧与输入](window-mcp.md)。

### 5.3 嵌套结构

`command.tasks[]` 按 `TaskConfig` 的序列化名称和 Rust 任务读取逻辑核对。`task_kind` 区分 `script` / `wait` / `finish`。`tests/fixtures/agent/command-minimal.ndjson` 是兼容样本，不是完整字段清单；可选字段不能按固定键数判定。

`enableLogErrorScreenshot` 授权代理只按原始日志错误规则截图，命中的日志可附带 `rawCaptureId`。`enableModelLogErrorScreenshot` 仅为兼容既有协议字段保留，不再授权模型触发或决定截图。新版 Rust 代理将这两个字段任一为 `true` 视为原始规则截图授权：仅在本轮新增、关联活动任务进程且命中原始规则的日志上生成 `rawCaptureId`，沿用截图限频并直接抓图；`captureTail` 固定为 `0`。为兼容仍发送 `captureTail` 的旧代理，主控收到 `log` 后也只在原始消息命中规则时发送 `capture_log_error`，代理核对任务仍在执行后以 `shot` 帧回传 `stage: "log_error"` 和对应 `captureId`。主控遇到不支持模型截图协议（Rust 3.2.8 之前或非会话代理）的通道时，回退为下发 `enableLogErrorScreenshot` 的原始规则截图；低于 3.2.1 的代理不启用日志报错截图。模型只用于日志摘要、异常点和详情展示，不参与截图授权、请求或判定，也不改变任务状态或通知。

`status.events[]` 使用 PascalCase：`Seq`、`Kind`、`Time`、`TaskName`、`Message`、`Index`、`Total`、`ElapsedSeconds`、`IsAbnormal`。常见 `Kind` 有 `task_started`、`task_done`、`finished`。可选 `ScriptExited`、`GameAlive`、`ExitCode`、`ObservedAtMs` 缺失时不得推断退出成功。

`stats.records[]` 元素字段：`Name`、`Count`、`TotalSeconds`、`AverageSeconds`、`AverageText`、`LastSeconds`、`LastText`、`LastTime`。`Name` 为脚本名（空任务名由发送方兜底为 `未命名`）；P5 之前没有这一栏，整批记录压进数组后脚本名会丢，主控落盘只能并成一条。`LastTime` 的口径是 `yyyy-MM-dd HH:mm:ss`（本地时间），不是 ISO 8601。

`stats` 在本轮收尾时汇总发送。`shot` 每张图一帧，超时前后截图与日志错误截图分别判断，不保证一定收到两张图。

### 5.4 键名风格

| 范围 | 风格 |
|---|---|
| 协议信封（顶层字段） | camelCase |
| `command.tasks[]` 内层 | snake_case，沿用现有 `TaskConfig` 的 `[JsonPropertyName]` |
| `status.events[]` / `stats.records[]` 内层 | 按现有模型成员名原样序列化 |

主控制器读取时开启 `PropertyNameCaseInsensitive`，因此键名大小写写错**不会立即报错**。协议一致性必须逐字节比对，不得以"能反序列化"作为通过判据。

### 5.5 语义约束

1. `phase` 取值集合为 `idle` / `running` / `done` / `stopped` / `error`。"正在执行"只认 `running`，不把 `idle` 算作在跑。
2. `agentVersion` 为空串表示版本未知，不得当作正常版本。
3. `events[]` 上限 500 条，超出由发送方丢弃最旧。
4. 迟到的消息按 `id` 丢弃，不按到达顺序推断。
5. 连接中断不等于脚本终止。重连后仅在已有缓存时补发最近 `status`，不补发历史 `log`。输入清理、交接及未决状态另按对应扩展处理。
6. **心跳由代理发起**：按 `hello_ok.heartbeatSeconds` 发 `ping`，主控回 `pong`。主控按最近收到消息的时间判断连接是否新鲜，不以任务事件更新频率判断。

---

### 共享帧的可选分段计时

主控启用[分段诊断](shared-frames.md)时，在内部 `mcp_call` 的 `gpu_read`、`gpu_control` 和 `gpu_confirm` 请求中发送 `frameTiming: true`。沿用请求与回执的 `id` 配对，不记录 ID。关闭时省略字段，缺省为 `false`。不改变 `direct_gpu_v1` 或任何控制授权。

进入代理工作线程的请求可在 `mcp_reply` 返回 `frameTimingUs: [queue, work, wait, clock, export]`。每项为本地单调时钟测得的非负微秒数，未进入的阶段为 `null`。排队截至工作开始，含采集器过期检查；工作总时长包含子阶段，不含回执发送。窗口等待不含冷启动建池；显示器等待从接收候选开始，已含生产线程复制。确认只返回前两项。旧代理或提前拒绝可以省略整组，不能用缺测代替零值，不得依据耗时字段接受帧。

## 6 时间常数

| 项 | 值 |
|---|---|
| 建连后握手时限 | 5 秒总时长 |
| 认证失败冷却 | 3 次 / 30 秒 |
| `ping` 间隔 | 主控下发 10 秒；Rust 对正值限制为 3–60 秒，非正值按 10 秒处理 |
| 判失联 | 20 秒无任何消息 |
| 代理重连退避 | 3 秒起，逐次翻倍，最多 10 秒。正常会话结束时重置退避；失败走代理诊断日志 |
| 任务脉搏事件 | 60 秒 |
| 主控初次等待命令 ACK | 支持时观察 1500 毫秒，约每 100 毫秒复查；不是执行超时 |

---

## 7 状态机与幂等

7.1 代理状态：`启动 → 读 agent.key → 连接（重试） → auth → hello → 待命 ⇄ 执行中 → bye / 断开 → 回到连接重试`。

7.2 主控状态：`监听 → accept → challenge → 验 auth → 等 hello → 会话建立 ⇄ 收发 → 断开 → 标离线`。

7.3 每个 `AgentSessionServer` 在对应端口只保留一个当前连接。新连接接管后异步关闭旧连接并尝试发送 `bye`。这与同一目标能否并行执行是两项检查。

7.4 Rust 代理在进程内记录最近结束的命令和阶段，不提供跨进程的历史去重表。主控不自动重发 `command`。结果未知时查原批次、命令和运行实例，不能假设重复提交必然被拒绝。

7.5 离线投递不在协议内。代理未连接时主控阻止开跑并提示原因。

---

## 8 落盘归属

| 数据 | 写入方 |
|---|---|
| `stats.json`（桥目录）、`stats-<id>.ndjson` 归档、日志归档、会话报告 | 主控端 |
| 超时截图（桥目录 `screenshots\`） | 主控端（收到 `shot` 帧后解码落盘） |
| 代理自身运行日志、截图本地副本、`runtime_stats\<账户>` | 代理端，仅用于崩溃与断线排查 / 自算平均值 |

代理不写任何桥文件。例外只有 `agent.key`（主控端下发的只读密钥文件）、
代理侧自己的运行日志与本地统计历史 —— 后者只服务于"同一台机器多次跑同一脚本要算平均"，
主控端读的一律是它自己那份 `stats.json`。

---

## 9 Rust 3.0.0 迁移兼容记录（历史）

下表的“现状”和计划仅对应迁移阶段，不是当前能力表。例如当前同一通道顺序执行，并发组字段只为兼容旧配置保留。登录自启按第 11 节区分部署入口。

| # | 行为 | C# 现状 | Rust 现状 | 用户可见差异 | 计划 |
|---|---|---|---|---|---|
| 1 | `stats.records` 带脚本名 | 已实现（`StatsRecord`，`SendStats` 传字典而非 `Values`） | **已实现**（P5：`stats.rs` 的 `to_value`，字段顺序与 C# 逐字段一致） | — | 已随 P5 落地；黄金样本 `stats-sample.ndjson` 同步重生成 |
| 2 | 任务执行 | 已实现（`RdpAgentRunner`） | **已实现**（P4：`runner.rs`，script / wait / finish + 并发组 + 超时 + 停止清树） | — | 已随 `2af63d5` 起的 P4 批次落地 |
| 3 | 完整性级别探测 | 已实现（令牌查询） | **已实现**（P6：`integrity.rs`，`OpenProcessToken` + `GetTokenInformation(TokenElevation)`，与 C# 的 `Environment.IsPrivilegedProcess` 同语义） | — | 已随 P6 落地；探测失败按 `medium` 上报 —— 宁可显示"未提权"，也不谎报后让用户去撞 UAC |
| 4 | 运行日志本地时间 | 已实现（本地时间） | **已实现**（`time.rs`：本地时区 + ISO 8601 七位小数） | — | P4 顺带对齐，`log.rs` 与 `updatedAt` 共用同一实现 |
| 5 | 外部日志投影与逐脚本精简 | 已实现（`ExternalLogProjector` + 4 个 adapter，约 2000 行） | **已实现**（P7：投影仍在主控侧，`AgentLogProjector` 在收到 `log` 帧时投一次；代理继续只发原始行 + 级别） | — | P7 落地：投影流水线从 `ExternalLogTail` 抽成 `ExternalLogPipeline`，文件采集与 TCP 通道共用同一份，不会分叉 |
| 6 | 日志心跳与中断提示 | 已实现（`ExternalLogTail.Tick`） | **已实现**（P7：`AgentSessionGateway.TryReadLiveLogs` 这条 1 Hz 读路径上调 `AgentLogProjector.Tick`，心跳帧接着最大 `seq` 往后编） | — | 与 #5 同处落地；代理侧仍然不做心跳（它不知道面板多久没刷新） |
| 7 | 超长行截断点落在代理对中间 | C# 会留下孤立高位代理（再编码为替换字符） | Rust 退一个码元保住完整字符 | 只在含 emoji 且恰好超 300 码元的行上差一个字符 | 不修（C# 侧行为本身是缺陷，Rust 侧保持正确） |
| 8 | 超时截图 | 已实现（`CaptureTimeoutScreenshot` → PNG） | **已实现**（P5：`shot.rs`，GDI 抓全屏 + GDI+ 编码 PNG，超时前后各一张） | — | 已随 P5 落地；冒烟 `CheckTimeoutScreenshot` 端到端验过 |
| 9 | 收尾动作真执行（断开 / 注销） | 已实现（`WTSDisconnectSession` / `WTSLogoffSession`） | **已实现**（P5：`wts.rs`，会话号取本进程所在会话，`bWait=FALSE`） | — | 已随 P5 落地；见 #14 的验证方式 |
| 10 | 自动关机 | 已实现（`ShutdownService`，带可取消倒计时） | 已实现（`shutdown /s /t <n>`） | 无「主界面倒计时确认」这一层，取消要用 `shutdown /a` | 不修（代理没有交互界面，C# 代理侧也是直接排定） |
| 11 | 按关键词清理（launcher / main / game / process_keywords / window_keywords） | 已实现（`CleanupProcessesForTasks` 三层清理 + 逐任务复查） | **已实现**（同序：直接进程 → 后代 → 监控命中镜像名 → 启动脚本/目标/游戏三段名单 → 窗口标题兜底 → 复查） | 复查日志比 C# 简略（不按任务分组、不给"下一步怎么办"的提示），只给残留名单 | 差异仅在日志措辞，行为一致；不修 |
| 12 | 同一时刻收到第二条 `command` | 串行排队（读到就跑，前一条跑完才处理下一条） | 立即回 `ack{ok:false}` 并写日志拒绝 | 主控若在一轮未结束时再下发，Rust 侧会拒收而不是排队 | 不修（主控有开跑闸门）。P8 起主控**等 ack**：收到 `ok=false` 会明确提示"上一批还在执行"，不再把界面切到运行中 —— 矩阵 8.4 的「ack 丢失后重复开跑」就是靠这条兜住的 |
| 13 | 超时分支的端到端验证 | — | **已覆盖**（P5：冒烟 `CheckTimeoutScreenshot`，1 分钟超时 + 前后截图 + 强制结束 + 复查进程） | — | 已随 P5 落地；单条用例约耗 65 秒，挂在冒烟末尾 |
| 14 | 断开 / 注销的真调用无自动化用例 | — | 代码与 C# 逐参数一致，但用例不敢真跑：`WTSDisconnectSession` 成功即锁屏、`WTSLogoffSession` 直接结束会话，跑一次就把冒烟自己杀掉 | 无（行为按 C# 复刻） | **仍待人工验**：P8 矩阵已把这条列为人工项（开发机跑不了），验法写在计划书 0.13 —— 先 `keep` 跑通，再改 `disconnect` 看是否回锁屏、`logoff` 看是否回登录页 |
| 15 | 统计存两份 | C# 只写 `<exe 目录>\runtime_stats\<账户>` | Rust 额外写 `%ProgramData%\Yomori\runtime_stats\<账户>`（主控读的仍是它自己那份 `stats.json`） | 无界面差异；两份口径若哪天分叉，代理这份只影响"本机自算平均" | 不修（Program Files 下未提权时 C# 那处静默写不进去，本来就该换位置） |
| 16 | 登录自启的落地方式 | 公共启动目录 `.lnk`（**不提权**） | 计划任务 `YomoriAgent_<账户>`，`HighestAvailable` + `InteractiveToken`（**提权**） | 通道内脚本、子进程、游戏客户端一律继承管理员令牌；部分游戏对管理员运行有异常行为（存档目录、反作弊、拖放） | 已随 P6 落地（用户已确认"全部用管理员权限"）；部署时会核对账户是否在 Administrators 组，不满足则退回 `.lnk` 并在结果里**明说降级**，不静默 |

> 第 16 条是**有意差异**，不是缺口：它的目的就是让代理拿到高完整性，从而既起得来
> requireAdministrator 的目标程序。提权还会影响子进程、拖放和凭据上下文，不能保证输入生效。部署与实际登录需分别[核验目标及权限](../../llmdoc/environment/preflight.mdx)。
> 三条降级路径（没分配端口 / 账户非管理员 / `schtasks` 注册失败或被策略拦）**都必须**在
> 部署结果里说出口 —— 静默降级会变成"部署看起来成功、目标程序照样弹 UAC"这种最难查的形态。

---

## 10 黄金样本与验证

### 10.1 样本清单

| 文件 | 内容 |
|---|---|
| `auth-vectors.json` | 固定密码、盐、nonce 与期望 key / mac，用于跨语言交叉验证 |
| `hello-high-dotnet.ndjson` 等四份 | 提权 / 未提权 × dotnet / rust 的完整握手序列 |
| `command-minimal.ndjson` | 单脚本任务 |
| `command-wait.ndjson` | 等待任务加脚本任务 |
| `command-concurrent.ndjson` | 并发组与收尾任务 |
| `command-finish.ndjson` | 断开收尾 |
| `command-legacy.ndjson` | 老配置形状（唯一手写 payload，因其不由当前模型产出） |
| `status-idle.ndjson` / `-running.ndjson` / `-done.ndjson` | 一轮完整状态序列 |
| `log-sample.ndjson` | 三条外部日志，含 Unknown 级别 |
| `stats-sample.ndjson` | 统计快照 |
| `shot-sample.ndjson` | 超时截图 |

### 10.2 生成与验证

以下路径相对 `winui3/`。生成样本涉及编译和写入，只在 GitHub Actions 的隔离环境执行；仅校验已有样本可单独运行 Python 命令。

```
dotnet run --project tools/agent-fixtures/AgentFixtures.csproj -- tests/fixtures/agent
python tools/agent-fixtures/verify_fixtures.py tests/fixtures/agent
```

生成器以 C# 模型序列化常规载荷，信封和旧配置样本保留指定形状。先核对固定样本，再对照两端当前实现和 `agent-rs/tests/golden.rs`。样本通过不证明所有扩展可用，不把真实会话数据写入夹具。

接近 12 MB 上限的截图样本由 `tools/agent-fixtures/gen_large_shot.py` 生成到临时目录，不入库。

### 10.3 已知历史问题

2026-11-30 冻结协议时发现 `TaskConfig.ExternalLogKeywordsText` 的 `[JsonIgnore]` 特性被写在 XML 文档注释的同一行，因而未生效。该派生属性（UI 两向绑定用）被序列化进了 `config.json` 与 `command.json`。已在 P0 修复为独立行的 `[JsonIgnore]`。修复后样本中不再出现该键；主控端忽略未知字段，历史配置文件不受影响。

---

## 11 Rust 代理部署

`agent-rs` 是目标会话代理的实现。CI 将 `yomori-agent.exe` 重命名为 `Yomori.Agent.exe` 并放进随包的 `agent-rust/`。部署将载荷复制到 `%ProgramData%\Yomori\agent` 或备用槽 `agent_b`，用可执行文件内容判断是否复用副本。副本目录的 `agent_impl.txt` 标记用于识别需要重建的旧部署。

### 11.1 进程外形：窗口子系统（2026-12-01）

`main.rs` 顶上有一行 `#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]`。
**Release 必须是窗口子系统**，否则目标账户的桌面上会一直挂着一个全黑的终端窗口，
标题是 `C:/ProgramData/Yomori/agent/Yomori.Agent.exe` —— 计划任务或启动项用交互令牌拉起
控制台程序时，Windows 会替它开一个控制台；代理不往 stdout 写任何东西，于是那个窗口是空的，
从登录挂到注销，目标用户看得见、关掉等于杀掉代理。.NET 那份是 WinExe，所以这个缺陷只在
换成 Rust 之后才出现。

只对 Release 生效（debug 保留控制台，本地调试直接看得到日志）。因此**运行期诊断一律落文件**
（`%ProgramData%\Yomori\logs\agent-<user>-<date>.log`），不许依赖 `stderr`：窗口子系统下
stderr 是无效句柄，`eprintln!` 写进去等于丢掉。写线程里的两处失败诊断已经改成写日志文件 ——
原来那两处 `eprintln!` 在 Release 下静默消失，现象是"代理还在跑但一个帧都不发了，日志里没有解释"。

判据在冒烟里分两处：源码含 `cfg_attr(windows_subsystem)`（改回去就红）、
`target/release/yomori-agent.exe` 的 PE `Subsystem == 2`（只断言源码不够 —— release profile
是独立的，编译选项写错一样退化成控制台）。

### 11.2 登录自启：每条通道一条任务（2026-12-01）

一条计划任务的命令行里只有一个 `--connect:host:port`，而每条通道各有自己的
`agent_port`，所以「多通道」必然对应「多条任务」。任务名：

```
YomoriAgent_<账户名>_<通道 id>
```

账户名仍按 §11 的规则归一（去域前缀 / 只留 ASCII / 非 ASCII 追加稳定短哈希），
通道 id 是配置里的 `RdpChannel.Id`（8 位十六进制），**不用通道显示名** ——
名字里带空格或中文会让 `schtasks /tn` 的引号与 `schtasks /query /fo csv` 的解析都变脆。

三条配套纪律：

1. **注册范围**：`RegisterAutoStartForAllChannels` 按入口选出的目标注册。安装时只选择符合条件的本机目标，没有目标就不创建任务。注册后可尝试立即拉起已登录会话的代理；未登录账户等待下次登录。
2. **兼容入口**：旧式手动部署或补自启在一条任务也没建成时可能走 `.lnk` 兼容分支。不能由此推断安装器、定向修复或 MCP 会自动降级；快捷方式不能证明已提权。
3. **就绪检查**：`IsAgentAutoStartReady()` 的摘要判断有 5 秒缓存。连接和派发前还要复核目标账户、端口、实际载荷、任务 XML、登录触发器及在线连接。读取失败保留未知，不能当作未注册。

### 11.3 实时日志与代理采集

`runner.rs` 按任务配置建立 `logtail.rs` 跟踪器，用 `tail_token` 区分来源。`run()` 启动本轮日志线程，约每 250 毫秒检查一次，结束时通知线程做最后一次展示日志处理并等待退出。该节拍不代表每行都能在 250 毫秒内显示。

代理发出 `log` 帧，主控通过 `AgentSessionGateway`、`AgentLogProjector` 处理适配和展示。TRACE / DEBUG 默认过滤。文本投影与 `rawLogV1` 字节采集各有生命周期，展示行的收尾读取不适用于原始字节。参见[实时日志](live-script-logs.md)与[适配指南](external-log-adapter-guide.md)。

### 11.4 GUI 操作录制 / 回放（`tools/GuiRecord.ps1` / `tools/GuiReplay.ps1`）

有些第三方 GUI 程序（典型：按键精灵编译出来的脚本，如 TRRAS.exe）启动后不会自动执行，
必须在界面里选脚本、点“运行”。这种“手动操控”没法用命令行参数代替，也不能由主控端代劳 ——
主控和目标会话是两个会话，注入键鼠到不了那边。**做这件事的必须是目标会话里的代理**。

所以提供一对在代理侧以脚本任务运行的 PowerShell：

- `GuiRecord.ps1`：轮询鼠标/按键，按下时用 UI Automation 解析光标下的控件，
  记录**从顶层窗口到该控件的路径**（`ControlType + Name + AutomationId + 同名序号`）、
  相对窗口的百分比坐标兜底、以及相对上一步的毫秒间隔。`Ctrl+Shift+F12` 结束录制并写 JSON。
- `GuiReplay.ps1`：读 JSON，按路径逐层重新找控件，优先 `Invoke / Select / Toggle / ExpandCollapse`；
  找不到才退回百分比坐标点击（日志里打 `[fallback]`）。按键用 `keybd_event` 原样重放。

为什么不用绝对坐标：分辨率、DPI 缩放、窗口位置一变就全点错；控件身份与这些无关。
为什么还要留百分比兜底：自绘控件 UIA 看不到，只能按窗口内相对位置点。

这两个脚本随安装器放到 `%ProgramData%\Yomori\gui\`（见 `installer.iss` 的 [Files] 段）。

**G1 扩展：JSON v2 标注截图定位**（2026-12-02）

- `GuiProfile-Sample.json` 是 v2 夹具：`version: 2` + `window{titleContains,process}` +
  `imageSize{w,h}` + `steps[]`；step 的 `kind: "annotated"` 带 `xRel/yRel`（窗口内比例，0~1）。
- `GuiReplay.ps1 -Mode annotated -Profile <json>`：找窗口 → 取 `BoundingRectangle` →
  用 `tools\GuiLocatorMath.cs` 的 `TryResolveAnnotated` 换算 → 点击。
- 那份 `.cs` 同时被主控工程链接（`<Compile Include>`）和冒烟工程链接，
  PowerShell 侧 `Add-Type -Path` 加载——**三处共用一份实现**，换算改错会在冒烟里当场红。
- 比例坐标不需要再乘 `imageSize`；它本身就是相对值。越界比例被夹到窗口内，NaN/Infinity/零尺寸直接放弃点击。

**G2 扩展：模板小图匹配**（2026-12-02）

- `tools/GuiTemplateMatch.cs`：纯托管归一化互相关 + 多尺度（默认 0.8~1.2，步进 0.1）+ 可限定搜索矩形。
  `ToGray` 把 32bpp BGRA 转灰度（权重 0.114B+0.587G+0.299R）。
- `GuiReplay.ps1 -Mode template -Profile <json>`：每一步重新截图，仅在目标窗口可见范围内搜索。
  命中（NCC ≥ 0.85）后按实际缩放后的命中框中心定位，点击前再核对前台窗口与点归属。
- 匹配失败、存在多个相近候选、超出计算预算或点不属于目标窗口时，不点击。
  模板须有可辨识纹理；纯色模板直接拒绝。
- 夹具 `GuiProfile-Template-Sample.json` 演示 `imageFile` / `scaleMin` / `scaleMax` 写法。

### 11.5 GUI 子任务调度（Rust 3.0.4 起）

- 子任务作为 `command.tasks[].subtasks[]` 下发。旧配置缺少该字段时默认为空；收尾任务不携带子任务。对于启用了子任务的指令，主控拒绝向低于 3.0.4 的 Rust 代理或旧 .NET 代理下发，避免父任务跑了、子任务被静默跳过。
- 延迟以父进程成功创建为起点；等待任务则从进入等待算。子任务按 `delay_seconds` 升序排队，同延迟按列表顺序执行。父任务提前退出不取消子任务；若进程没有创建成功，则不安排子任务。停止会取消等待并尝试结束正在运行的子任务。含已启用子任务的并发组等待组内全部任务及其子任务完成后再继续。
- 远程子任务通过状态帧中的 `subtask` 事件回传，`taskName` 为“父任务 / 子任务”，`elapsedSeconds` 表示从父任务起点经过的秒数，失败标记为 `isAbnormal`，但不改写父任务结果。
- 自动回放只从主控或代理自身目录的 `gui` 子目录加载随包代码。定位 JSON 和模板图是用户数据，需由执行账户读取；路径不会通过任务指令自动传输。

## 窗口输入扩展 v2（代理 3.2.15）

主控发送 `window_input_capabilities`，用 `text=window_input_v2` 显式探测。新版代理仅对该标记返回 `data=window_input_v2`，无标记仍返回 `window_input_v1`。旧代理返回 v1 时主控不派发 click。协商结果仅在当前连接有效。

`window_input` 的 `windowInput.action=click` 使用 `x/y/button/holdMs`。代理本地计时并松开，确认后才回复。v2 的 move 和 click 使用 `data` 内的 JSON 对象传落点；成功点击附带 `input_sequence`、`pressed_at_us`、`released_at_us`、`hold_us`、`released_at_100ns`、`clock=qpc_100ns`。偏移或中断时 `ok=false`，可附实测数据。不得重放。

窗口控制 GPU 读取与确认都可携带 `afterInputSequence`。代理按当前租约解析精确时间下界；WGC 源时间与 QPC 同域，不用 UTC `capturedAtMs` 比较。省略字段保持原协议，纹理槽布局不变。

### v2 可选诊断（3.2.16）

仅在初次 v2 协商成功且调用方查询 capabilities 后，主控用 `window_input_capabilities` 和 `text=window_input_extensions_v1` 只读探测。`data` 为 `version:1` 的 JSON 对象及三个独立布尔值 `input_diagnostics`、`move_frame_sync`、`frame_diagnostics`。旧代理的 v1 字符串不启用扩展。缓存只对当前连接有效。

支持移动同步时 `move` 使用相同扩展标记，成功移动记录新 QPC 时间和递增输入号；无有效 GPU 源或时钟则 `move_sync_available:false`。`afterInputSequence` 既能标识点击释放也能标识移动完成。`diagnostics:true` 仅按请求发送。输入 `data` 可附 `diagnostics`；控制读取的诊断 `data` 使用 JSON 封装 `source` 字符串及源时间差，主控核实后还原原始数字字符串再走原确认流程。未请求诊断时仍是原始数字字符串。保留 `frameTimingUs` 五项顺序和槽 ABI。

### 全屏观察与绑定（代理 3.2.17）

`fullscreen_capabilities` 仅在返回 `fullscreen_v1` 时可用。`fullscreen_inspect` 以 `text` 和 `key` 分别传可选进程文件名和窗口引用，返回 `windows` 与 `partial`。引用不授予控制。`fullscreen_bind` 在无租约、无任务时核对引用、前台、几何及桌面物理像素命中，返回内部窗口绑定、序号和客户区坐标，不发送输入。

主控只在最新一次观察后 5 秒内使用该绑定，按原 `window_input` 协议申请独占租约。`fullscreen_key` 是租约内单键定时按放，复用点击的释放定时器和清理路径，不把键盘动作当作鼠标命中。超时、回执不全或清理未确认时不得重放。旧代理不降级派发。

### 条件队列重启核查（Rust 3.2.18）

在同一认证连接代次用 `mcp_call` 的 `queue_capabilities` 探测 `queue_recovery_v1`。`queue_inspect` 的 `text` 是原命令号，未绑定为空。桌面串行工作线程在先前输入退出后采样，返回 `session / command / idle / released / epoch / phase / sample / guarded`。`phase` 仅在最近结束的命令号相符时返回；`sample` 是 `[存在关联进程, [[PID, 父PID, 映像名], ...]]`，不完整返回 null。进程数据只供主控本地核查，不透传外部 MCP。

本地确认后 `queue_guard` 携带随机 `key` 再采样，短时阻止新指令和桌面请求。主控复核证据与行版本后原子写入，最后用相同 `key` 发送 `queue_release`；保护最多 10 秒，释放的是核查保护而非按键或租约。失败保持未决。`task_done` 沿用严格旧帧：主控仅按异常标记、固定状态及对应耗时后缀映射脱敏原因，不解析自由日志。

### 任务画面卡死（Rust 3.2.26，可选扩展）

在当前已认证 TCP 会话代次中先以 `mcp_call.op=task_stall_capabilities` 探测精确值 `task_stall_v1`。未知版本不发送新字段/新帧。主控仅在同一代次的 command 附带 `"stallGuards":[{"index":2,"seconds":180}]`，序号是已启用及排序后的队列，从 1 起，不按名称定位。主控设置不进入普通任务 JSON。

`task_stall_target` 查询指令 ID 和序号对应的当前尝试及状态；`task_stall_confirm` 带回相同尝试，返回有效期三秒的单次票据。确认后重新检查预览帧、连接、用户、任务、暂停及代次。传输只接受当前任务的证据，不提供 PID/进程名或通用停止入口：
以下为两条独立消息的结构示例。`command` 和 `opaque` 仅作占位，命令、尝试标识及票据必须取自同一执行实例。

```jsonl
{"type":"task_stall_fail","id":"command","requestId":"0123456789abcdef0123456789abcdef","index":2,"attemptId":"opaque","ticket":"opaque","observedMs":180000,"stableTiles":13}
{"type":"task_stall_reply","id":"command","requestId":"0123456789abcdef0123456789abcdef","index":2,"attemptId":"opaque","result":"pending"}
```
`pending` 不是退出确认；代理执行线程在自然完成/停止等检查之后独立核验并裁决。写出后回执丢失仅查询、不盲重发；最终结果只取该序号的 `task_done`。只提醒的旧主控/旧代理继续使用原有协议。


## 原始外部日志归档扩展 rawLogV1（独立于展示 log）

该功能只适用于已启用外部实时日志且已配置日志路径的任务。现有 `log` 帧、状态、通知、截图及模型分析链路原样保留。原字节帧只能进入本机 external_logs 原始归档队列，禁止进入展示投影、错误识别、模型输入、MCP 或远程排障上传。原始文件保留条件与外部日志目录相同；它可能包含脚本写入的敏感信息。

握手 hello 可选布尔字段 `rawLogV1`。新主控只在对端已认证、声明支持并为启用外部日志的命令写入 `command.rawLogV1=true` 后接收此扩展。旧主控不发该字段，所以新代理不发送扩展帧。新主控遇到旧代理在原字节归档写入 `unavailable_old_agent`，决不把既有展示行补作原文。重连不会续接原字节归档：旧命令的发送端被固定在原连接 epoch，主控按真实连接代次和命令归档，断线默认不完整。

`raw_log_v1` 独立 NDJSON 帧：

| 字段 | 含义 |
|---|---|
| id | 原 command.id |
| tail / seq | 本命令中的采集令牌、每 tail 从 1 开始连续递增；缺帧、重复、乱序不可标完整 |
| kind | tail_begin、file_begin、data、file_end、tail_end；另有 command_end（tail/seq/file/offset 均为 0） |
| file | 捕获内独立数字文件代号，轮转/截断后新代号，不取远端路径作为本机文件名 |
| offset | 原文件绝对字节偏移；file_begin 是 baseline，data 按字节推进，file_end 为最终偏移 |
| name | file_begin 的文件名提示（最多 256 UTF-16 码元）；仅供识别，不作路径 |
| data | data 帧标准 Base64，解码后至多 16KiB；其余帧为空 |
| complete | file_end / tail_end 对所属观察范围的完成声明；command_end 上为本命令未观测到原始发送失败；其他帧 false |

采集原字节保持 BOM、NUL、CR、CRLF、非 UTF-8、长行等原样，不通过逐行解码及筛选。follow-tail 只保存启动 baseline 之后的字节；没有配置跟尾时才自零读取现有匹配文件。文件句柄身份用 Windows volume+file-index 去重；轮转时保留旧句柄进行有界排空，已观察的缺失、短读、截断、重写和超限皆不能标作完整；未观察到的瞬时创建删除、采集启动前字节以及文件系统无法提供的历史不是可证范围。每次读取至多 64KiB、最多 32 打开文件/500 代、16MiB 原始字节/采集。停止后的原字节捕获不再读取。代理同一连接最多 64 个尚未写出的原始帧，主控每次归档有界队列最多 64 帧；达到限额停止扩展采集或标不完整，绝不等待原字节归档而改变任务成败。

归档格式 `external_logs/<channel>/raw-v1-<guid>.rawlog`，每行 JSON，版本头、原始数据块、独立 per-tail 收尾、可选 command 末尾。接收端重新检查序号、绝对偏移、合法 Base64 和限额。仅归档头/无完整尾标、`archive_partial`、非 capture_ended 结尾或任一 tail 未完成均非完整；`allObservedRangesComplete` 仅证明当前实际观察范围的首尾与连续性，不声明所有计划任务均启动。归档没有模型读取路由。与外部日志设置共用本机目录的访问权限和占用/清理入口，原字节保留份数与每日展示日志分组计数；32MiB/归档、512MiB/根（为活动归档预留）和 2048 份上限；活动文件原句柄独占写入，清理不得移走活动文件。


### 生命周期补充

原字节读源、观察范围封存以及归档落盘均由独立的有界采集/归档 worker 执行。Rust 和本机路径分别限制同时最多 8 个采集 worker；启动只转交既有展示读取器已建立的文件位置、创建时间及锚点，不把迟到的文件末尾当作原 baseline。不能证明该 baseline 时标记不完整。任务停止仅同步置停止标志并发消息，不等待原字节 I/O 或磁盘写入。原字节 worker 不在 stop 后做迟到的 64 轮排空：下一任务可能已写入同一文件，不能把迟到字节归旧任务。因为真实任务路径没有可证明的停止水位，只封存停止前已完成的读取，跨停止完成的读取不提交 offset；正常停止的 tail 标记为部分观察范围，不宣称完整任务全窗口。终态、显式结束分析或本机取消之后给原 pump 5 秒接收尾标宽限；原 pump 已正常收尾则不变；宽限耗尽按不完整关闭，不查询新会话或新的命令。真实命令发送失败及拒收 ACK 关闭相应 pump。存储/序号/限额失败立即退役 pump 并释放其文件配额。

原归档保留文件名 `raw-v1-<32位十六进制GUID>.rawlog` 在本机与代理的原显示及原字节文件发现中均专门排除；直接指向该保留名（含文件链接指向它）的配置不作为脚本日志源，不能造成自馈或将 Base64 存档送入既有模型投影。普通文件名的日志不因该扩展被排除。单次系统文件 I/O 可能因故障设备或网络路径阻塞而无法立即取消，但与真实任务关键路径隔离；worker 上限和独立接收退役限制其资源影响。旧显示读取路径的既有磁盘延迟不在此次原字节改动的保证范围内。

## 自动化输入 `unified_input_v1`

新主控仅在 `window_input_capabilities` 原样回显 `unified_input_v1` 后使用新执行器。直连 MCP 和 Skydive 普通目标共享 `winui3/shared/input_commands.rs` 的规范化动作以及副会话内的计划与派发。公开 MCP 参数见 [window-mcp.md](window-mcp.md)，不向调用方暴露控制令牌。

- `input_open_v1` 以主控随机生成的控制者标识 `key`、来源和范围 `button`、短期窗口引用或私有 GPU 来源 `text` 绑定当前代理。普通 MCP 的 `desktop` 不传窗口引用。仅由 `move`、`click`、`drag`、`scroll` 和 `wait` 组成的组走 `desktop_pointer_batch`，核实单屏桌面和坐标，不要求应用客户区。其他桌面组仍核验前台目标。此规则不扩大 Skydive 授权。
- `input_pulse_v1` 每秒续期，5 秒无有效续期、断线、目标失效、超过保持时限或收到 `input_end_v1` 都释放自有输入。停止和续期不进入普通取帧队列。旧控制者不能结束新控制会话。结束回执丢失时只允许 `input_idle_v1` 在原连接复核无持有状态；不重放动作。F9 鼠标尚未松开时不接受自动化申请。
- `input_batch_v1` 的 `delta` 为从 1 开始的组序号，`text` 为有序命令数组。Skydive 另带已发布的 `button` 窗口绑定、视频宽高、原图宽高 `endX/endY`、模式及剩余预算。按组预检后在独立工作线程投递；同一时刻只接受一组。只有已授权的 Skydive 控制者可跨组持键，最长 6 秒，MCP 要求组内配平。`release` 只作用于本控制者，按反序清理。按住超时不靠下一次模型消息触发。
- 回执含 `serial/statuses/dispatched/held/ticks/first_us/elapsed_us`。`ticks` 单位为 QPC 100ns，后续视频必须是同源、严格更晚的帧；持键期间不冒充最终释放。本人顶栏交互不累计限制操作次数或任务时长，`y` 传当前提交成本；单批执行和持键仍有失联保护。外部委派保留原有预算。专用挑战窗仍为原五步，保持独立测试边界。普通 MCP 指令结果不等于目标应用已采纳。

### 普通实时段的任务、媒体和执行证据

普通目标（窗口、整屏和经本人确认的外部委派）以空 `session.input` 建会。开始前的非空文字仅登记在主控本段队列，空白启动不提交任务。首条和待命后新一轮文字走 `input.text.append`：等待同段 4 张递增的真实画面回执，相邻间隔不超过 550ms，最新画面与回执均不足 500ms，且当前连接和数据通道已就绪、已有 RTC 发送帧统计。等待时保持任务期采样；间断则重新积累，等待上限 8 秒。视频未就绪不发送；本机保留草稿，不回退建会重发。执行中的纠偏沿用原队列，不重复预热。写出前复核原目标、登录、代次和本机草稿，收到对应 `i` 后才清除未变的草稿。语音仅由本人单独开麦；纯文字不要求麦克风。暂停、撤销、改稿、过期或结果不明时不自动补发。只有配套挑战窗保留首次挑战文字随建会提交，设置页连接检查无任务也无画面。`i` 的 8 字节小端值为收发器写出时的启动毫秒数，主控在读泵按原时钟换算并保留当时批号，而不是用稍后 UI 处理时间拒绝快速返回的动作。`i` 仅是本地 RTC 写入，`input.accepted` 和 `telemetry.frame` 只做会话级计数，不能归属于某条指令或证明模型看见了画面。外部委派暂停后只恢复待命，需新的 `instruct`，不重发原任务。视频回执 `J` 表示送入 IDR，`F` 提示尚需关键帧，`f` 仅表示送入普通帧；旧请求的 IDR 不会清除更新的请求。

普通实时段在私有 P 包中启用 `metrics`。仅在 R 后由单读泵接收独立的 `T` 包，长度 80 字节、20 个非负小端 32 位数：版本 1、快照序号、位标志（初始输入/数据通道/连接/统计重置）、统计回调代次和样本年龄、RTC 报告的帧/包/KiB、交给 DLL 的帧/IDR/关键帧请求、inspect、文字追加、采纳事件、帧遥测、命令事件、更新项、就绪组、结果组、服务错误事件。统计回调代次为零表示尚无样本，不能当作零发送。回调字段沿用固定上游 v4 布局，计数变化不等于服务端解码成功。发送统计仅作文字启动的必要条件之一，不能授予输入权限，也不代替媒体或命令回执。

按段记录 `sky.rtc-*` 汇总。`sky.host-groups` 的 code/count 为主控收到/回送组数，`sky.host-text` 为本次追加/拒绝计数，`sky.host-input` 为输入写出/有效报告数，`sky.host-actions` 为代理投递数/持有归零报告数，`sky.host-evidence` 为已取得后续帧的批次/指令数。`agent_sky_job` 仅记录执行线程开始、结束及回包状态。`sky.command-fence` 1–13：有新指令、批号已作废、指令时间已作废、早于首帧、媒体未就绪、轮次未获授权、绑定变化、仅观察、模式变化、组内授权失效、模式未稳定或场景过期、检查被中断、检查超时。所有数据不包含用户文字、画面、服务消息、按键或目标名称。

### 本机持续控制 `sky-shell-v3`

仅限本人顶栏确认的普通目标。选择单窗时 `sky_select_v1` 的 `choose` 用列表引用换取本连接唯一的选择凭据，`clear` 只清理匹配项。它不采集、不授权输入，不延长公开引用。开始时 `gpu_v2_info` 的 `sky-window-v2` 复查原窗口寿命并生成 `win3:` 来源；真实预览确认后才可打开 `sky-r3`。单屏整屏使用 `sky-monitor-v3`、`sky3:live:` 和 `sky-monitor-r5`。本机来源和控制者必须配套；外部、探针及普通 MCP 不继承权限。

- 整屏绑定原副会话、连接、显示器和 GPU，不绑定某个前台应用。`desk3:` 仅在已核实时允许当前场景输入。`monitor-only` 仅传画面。自然切换作废旧组后缀及排队动作，释放持有；不预报目的地，r5 的 `handoff` 为 false。实际落点、焦点和修饰键仍复核，不读剪贴板或网页正文。单窗口不会跟随其他应用。`window-only` 仅在绑定原窗口的本机无租约取帧时有效，切出只传原窗，切回重新确认绑定。只看及过渡帧不授予输入、不结清操作后画面证据。
- 本机直播用 `sky_encode_live_v1`，合法黑帧照常编码。迟帧丢弃并请求关键帧；健康空闲时私有 `H`（单字节 1）只保活，不是新帧。已投递仍等同一常驻来源、严格晚于投递或释放 QPC 的新画面，不以复采补证据。明确未尝试的中断回成功前缀、interrupted、skipped，保留任务；投递不明不补发。非致命 `computer.task.incomplete` 回 `U`（8 字节小端接收时刻），只结清当前任务。身份、安全和关闭事件不降级。
- 本机模式用单次有效光标状态，不以居中或两次相同为前提。相对增量只应用一次灵敏度和反转，分段保留总和。可长按、同时持有和带修饰键操作；代理分别检查原控制者续期和实际执行进度。停止和失联反序释放。文字可为多行 Unicode，普通系统编辑框复查样式，网页等需由只读可访问性确认焦点、可写且不是密码框。输入回执不证明应用采纳。

本机 `input_pulse_v1` 用 `Delta` 标识在途批号；仅同一控制者和序号的活动执行线程回 `working`，`Button=cut` 请求中止该批。`renewed` 仅证明控制者续期，不能替代执行进度或最终回执。连续五次无对应执行线程且原批次仍未结算时停止，不重发。仅本机 `reason=7` 表示系统调用之间发生中止，需 `attempted=true`、真实首事件时间、`held=0`、状态顺序和成功成本全部匹配，再等待操作后画面；系统调用本身失败或结果不明仍保留保护。

### Skydive 兼容输入限制与共用执行报告 `sky-receipt-v2`

- 旧版及外部目标把模型 `computer.type` / `computer.text` 的单行 `text` 按原字符发送。长度为 1–2000 个 UTF-16 单元，不截断、不去重、不解析控制字符，不读取或改写剪贴板。一次完整文字算一项，独立于相邻点击与按键；派发前取当前焦点，逐字符复查同一可写、非密码 Edit 或支持的 RichEdit。焦点、目标、所有权或授权变化即停止。普通 MCP 的文本准入仍只允许原 Edit。
- 键盘和文字不要求鼠标模式稳定；同一目标、前台、焦点、有效画面和修饰键归属仍须核对。指针动作保持绝对/相对判定与命中校验。支持 Enter、导航键、Ctrl+A/F/Z/Y 等编辑组合、Alt+方向键以及带 Shift、Ctrl 或 Alt 的点击。Ctrl/Alt 不作为跨消息持键；F8、F9、系统切换和剪贴板快捷键不属于本次扩展。两个不同动作 ID 的相同按键是两次短按，单个组合键中的重复键仍为无效参数。
- r2 原有 `serial/statuses/dispatched/held/ticks/first_us/elapsed_us` 外增加 `reason` 和 `attempted`。只有完整成功行计入 `dispatched`；首个 `interrupted` 后只能跟 `skipped`，此时代理应已清空持有。`attempted` 表示中断行是否已经尝试产生输入，不能据此推断具体已输入多少字符。仅在报告、成本与绑定匹配，中断行明确未投递，且已有动作取得释放后同源新帧时，按顺序回送成功前缀、中止项和跳过后缀，并结束本轮；如果中断项已尝试且完整报告和绑定仍可核验，则只回传已知成功前缀、中断和跳过，随后停止并保留未决标记，不据此宣称取得了后续画面。回执冲突、失联或释放不明仍停止并保留保护。第一行尚未尝试、没有先前持有、没有任何派发且 `first_us=null` 的新批次可按零投递清理，不制造新帧证据。
- `sky.input-batch` 的 code/count 是批大小和预期成本，`sky.input-completed` 为完成成本和持有数，`sky.input-outcome` 为原因和首个中断项的一基序号（未定位为 0）。原因 1–6 为鼠标模式/光标、焦点/修饰键、中止/撤销、时限、系统投递、其他执行错误，7 为回执结构或成本不匹配，8 为绑定变化；中断行已尝试时加 10。`sky.marker-retire`、`sky.marker-io` 的 1–7 为格式、独占打开、长度、读取、内容比对、删除和删除后仍存在。仅记录分类与计数，不含文字内容或键名。


新主控在预检时要求 `window_input_capabilities` 原样回显 `sky-receipt-v2`，缺失即提示更新、重连。r2 延用 r1 的 `sky_zero_v1` 零投递预检回执；旧主控使用旧格式。输入准备期间，普通读与临时复采都等待，完整输入请求刷新到同一连接后即可开始常驻读，不必等动作完成。写出不代表执行；中途断线、半写、超过预算不重放。

`sky_zero_v1:<serial>:<reason>` 只能由当前所有者的下一批在代理预检拒绝且没有在途作业或遗留按键时返回。外层 `ok=true` 表示收到了结构化结果，绝不表示操作成功。按请求 ID、连接代次、序号和单个原因数字核对；1 是同目标画面过期，2 是来源失效，3–7 为模式、光标、位置、时长、策略，8 为前台或其他目标校验失败，9 为同一有效控制者的未执行批次排队超时（消耗该序号）。只有证明未写出或证明零投递，才能在没有后续画面的情况下清理此批新建的标记；来源或目标失效仍要停止。`agent_input_reject` 另用 9/10/11 区分排队超时、授权或未分类拒绝、运行中断。`sky.input-preflight`、`sky.input-failure` 只记关联编号及数值。SKY-551 至 555 依次为目标失效、授权失效、投递未确认、释放未确认、未写出。

## 旧主控监督输入扩展 `sky_control_v3`（仅内部兼容）

在同一连接用 `window_input_capabilities` 指定 `text=sky_control_v3`，必须原样返回能力名。旧主控查询 v2 时仍按原格式回复；该版本主控不将 v3 动作降级为 v2。`gpu_v2_info` 使用 `sky-window-v1` 或 `sky-desktop-v1` 与显式窗口引用，和只读观察、配套窗、普通控制流分开。`gpu_v2_png` 在这里表示复制 GPU 纹理，`gpu_v2_confirm` 才发放最新帧的窗口绑定。`windowInput.controlSource` 仅监督请求附带，必须匹配原 GPU 源；`binding`、`frameSeq`、`leaseId` 各自独立。旧客户端省略此字段。

`sky_scene` 的 `text=sky_control_v3` 返回 `{mode,client,cursor}`，不派发。模式为 `absolute`、`relative` 或 `unknown`。客户区四边界相对于已确认的图像源，右、下为开区间；光标只有在绝对模式且命中该客户区时才返回物理像素位置，其他情况为 null。v2 仍只返回模式。单步依次 `acquire` → `sky_step` → 带租约和 `afterInputSequence` 取帧、确认 → `sky_end`。`button` 为 move/click/wheel/key/drag/relative，`text` 为已确认模式。v3 指针动作在 `windowInput.skyGesture` 指定 `button`（left/right/middle）、`count`（1–5，逐击计预算）、`shift`、`wheelX`、`cursor` 和 `path`。仅在需要真实光标时携带 `cursor`，代理派发前再次核对。拖拽 2–12 个点含起止，逐段复查；横纵滚轮分别使用 `wheelX`、`delta` 原始单位（每轴绝对值至多 2880，不再乘 120），不影响 v2 的整格语义。可用白名单按键或 Shift 组合，按住 1–300 ms；相对每轴最多 240，分段上限 24。代理分段复核并本地释放。`sky_end` 只归还已清空且具有释放证据的租约，不作通用续租。监督输入异常清理使用 `sky_abort_v2`，不调用连接级 `window_input_stop`。主控在原连接代次和停止代次下发送原申请 ID（`key`）、显存来源（`text`）及已取得的租约 ID（`button`）。有租约时代理直接核对并释放；若申请回包丢失，清理与申请走同一串行队列，不能越过申请。只接受 `released` 回执，旧请求不得关闭替代租约或独立视频。已尝试的动作仍需后续帧证明，单有清理回执不会解除未决保护。

仅当新文字在申请租约期间取代旧指令，或申请后动作已过期且未尝试派发时，`sky_drop_empty` 可按原申请 ID、来源、窗口绑定、观察代次和租约归还空租约。代理须核对未持键、无释放记录、观察仍有效并回复 `unused`。尝试过 `sky_step` 后不得使用此路径替代释放和后续帧回执。

监督租约内的采集与确认必须同时携带正确的 `afterInputSequence`；`sky_end` 还须核对确认帧、来源、租约、释放序号、释放时间及严格晚于释放的采集时间。按住外部 Shift 时停止，只有租约自己跟踪的左 Shift 可参与组合。接收端在发布该批首个动作前处理 `stop` / `hangup`，立即取消本段；`task.finish` / `done` 正常顺序结算。旧代理缺少新能力时更新并重连，不降级。

释放回包须 `dispatched=true`、`held=0`、单调 `input_sequence`、`clock=qpc_100ns` 和正 `released_at_100ns`。后续同来源帧必须严格晚于释放。不确定时保留 `.sky-test-pending`；人工检查并注销原副会话后重新预览，不手工删标记。独立配套窗仍使用原 FreeRDP 实测及窗口事件验证，不自动切换路径。

### OpenDive 实时会话与整屏来源

选择整屏前，`window_input_capabilities` 带 `text=sky_monitor_v1`，仅在副会话处于交互桌面、单屏映射明确且无任务或输入冲突时原样返回。此查询不打开 WGC、不生成凭据、不连接云端。点击开始后再次校验同一目标和连接代次。

旧版顶栏普通整屏在开始后另核对 `sky-shell-v2`，使用 `gpu_v2_info` 的 `sky-monitor-v2` 和 `input_open_v1` 的 `sky-monitor-r4`。旧版 r3 不获得新增键盘导航权限。只在当前有效的独立单屏连接使用；不能凭桌面名称、旧版屏幕来源、普通 MCP 或外部任务打开。配套能力缺失时提示更新，不重试旧输入模式。代理签发一次性的整屏来源，暂停或停止撤销，需重新从顶栏开始。以下都是主控和代理的内部约定，不发送到 RTC 服务。

- `desk3:` 加 24 字节随机数的 Base64 仅表示已确认场景，不能作为普通窗口 `V2Binding`。`monitor-only`、切换中的 `desk3:wait` 和跨代帧 `desk3:change` 不授权任何输入。帧序号、显示器、连接、GPU 来源及前台寿命分开核验。鼠标按整屏物理像素和实际命中判断。外壳入口只读核验控件、身份和目标，不根据显示名称执行命令。普通窗口按原规则复核键盘焦点，外壳不接收任意按键、粘贴或文字。
- r3/r4 的 `input_batch_v1` 报告在 v2 字段外必带布尔 `handoff`。只有已成功、持有归零、单项且需要切换的点击或受支持的导航短按才可以为真。原来源常驻帧必须严格晚于释放屏障，限时 3 秒；临时复采、旧帧及跨代帧不作释放证据。确认释放及新帧后先回送本次动作结果。另等候预期目标，限时 5 秒；新场景要有两张递增的已发布画面。旧批次剩余命令跳过，须等新决策，不重复发送原任务。`sky.shell-switch` 的 1 为切换已核实，2 为主控等待超时；不记录控件、标题、路径、动作位置或正文。
- Windows 外壳在不同版本上的控件结构可能不同。只有能确认身份和用途的入口才操作，不能把所有 Explorer、开始菜单宿主或无前台状态视为已获控制。只允许经过核验的常规应用入口；不启动解释器，不自动提权。服务停止与错误独立处理，本地拒绝不等于服务拒绝。

- r4 只对本人授权整屏的可信表面单独校验导航。桌面或任务栏可请求一次配对的开始键短按，不接受组合、持有或裸释放；菜单及搜索按当前焦点核验有限导航，只有识别出普通应用身份的结果才接受确认。搜索只接受经验证的搜索框和受支持的应用名，不允许命令、路径、参数、剪贴板代填。目标不匹配时拒绝，窗口及 MCP 不扩权。旧场景同组后缀不带到新应用。
- 整屏请求完整写出而尚未确认时，常驻读携带在途 `delta`。代理仅对同来源、当前序号、无遗留持有且预检明确零投递（3–7）的批次，一次性返回 `sky_unwritten_v1:<serial>`。这个回包没有纹理、没有画面时间戳，也不能单独清除未决。主控仍要核对输入回执及标记回收，随后用同一采集管线取得新帧，不以空读续期或重放。`sky.zero-read` 记录未写入分支；`sky.zero-refresh` 的 1/2 表示后续常驻帧/静态复采，耗时从确认零投递开始计算。
- 本机顶栏普通目标不设总时长、操作计数或连续拒绝终止线。每条新 ID 独立处理，整条连接保留已用 ID 防重放。正常终态释放已持有输入，保留同一连接、文字草稿和开麦选择；关麦停止采音，不等于撤销已接受的任务。下一条语音须有上次收尾后本代新音频的真实送达回执；旧音频包、迟到回执不能跨任务授权。外部控制不能开麦。
- 本机默认静音。用户开启后持续发送所选输入，后台、失焦、最小化、托盘和短暂断帧均不关麦。音频不依赖音量、视频频率或任务状态。过载丢弃积压，不跨代重放。设备丢失、暂停、撤销和断线后不自动重开。托盘可单独停止 Skydive；F8 仅在这次本机共享期间注册，冲突时提示。
- 本机 `P.interactive=true` 仅标识本人顶栏普通会话，不进入上游请求。建会后顶层普通错误可回 `W`（9 字节：1 字节分类，1 表示可恢复，2 表示未分类；8 字节小端接收时间）。交互模式的 `N` 携带 8 字节接收时间，只有能确认指向旧文字的拒绝才忽略。停止当前操作、清理旧队列并提示，保留媒体通道等新指令，不重放。`E` 仍是致命错误。会话关闭、安全事件、身份异常、真实断线与未决输入不自动续接。
- 本机媒体进程启动包 `P.audio_receipts=2` 请求音频失败分类，不进入服务请求。`M` 仍为 20 ms 单声道 PCM16；`m` 只表示 RTC 本机接收。启用分类后 `m/x` 均回显开麦代次和包序号（各 8 字节小端），`x` 另附一字节：1 作废、2 过期、3 RTC 未就绪、4 推送失败；旧请求仍为空载荷。本机异步核对代次、已提交上界与递增序号；迟到的旧回执丢弃，不因某个回执迟到关麦。`sky.mic-start` 记录开麦请求/准备通过数，`sky.mic-data` 为有效采样块/成功回执，`sky.mic-gate` 为达到非静音条件的段数/画面不足暂停或关闭数，`sky.mic-drop` 记录分类及数量。无录音、转写或设备标识；不能以音频回执说明模型已理解或已播放回复。

`gpu_v2_info` 的 `sky-monitor-v1` 模式使用专用 `Yomori.SessionDesktop` 标识，不需要应用窗口引用。只在可交互的单屏副会话中创建 WGC 显示器来源，绑定显卡、显示器和尺寸。每张帧在采集与确认时核验前台对象；桌面壳层或无前台只提供观察画面，`monitor-only` 不能作为输入凭据。换前台后丢弃旧输入证据、复核新场景；租约中换前台则阻断。窗口模式与外部 Agent 的固定目标范围不因整屏入口扩大。

实时进程移植 `MARYCOMPLEX/OpenDive` 固定版本的 RTC 封装、启动请求、命令聚合和结果构造，使用系统注册的 x64 Codex 桌面版内的 `SkydiveRTC.dll`。`P/O` 提交配置并返回上游启动请求；认证由主控独立处理，`A/R` 应用应答并等待匹配的 `session.created`。`I/i` 追加文字，`V/f` 发送带宽高的 H.264 帧，`F` 表示请求新关键帧，`M/m/x` 携带已授权的 960 样本 PCM 和写入/丢弃状态。测试模式不发送媒体，`Q/q` 销毁 RTC。只返回数字错误分类。

- 对照 `MARYCOMPLEX/OpenDive@ce92d345` 官方 DLL 分支。固定信令 POST 优先协商 HTTP/2，仍可协商 1.1；`sky.signal-version` 为收到的响应版本（20、11、未知 0），不是请求成功标志。保留 Yomori 标识、专用登录及一次提交。建会声明采用 OpenDive `a5ab2084` 的 `command_extensions=["confirm"]` 和 `previews=["label_text"]`，保留 `ce92d345` 的 11 项绘图类型和其余字段；仍能处理服务发来的 `annotations.clear`。不按拒绝结果自动切换声明或重试。`skydive_bootstrap.json` 是上述请求的合成测试样本（MIT，见 `third_party/opendive`），不作为运行时配置。P 的 `source` 只在本地传递原视频槽宽高；按编码器等比缩至长边最多 1280、取最近偶数。收到匹配的 `session.created` 后、返回 R 前配置视频一次；实际 V 帧尺寸不符不发送。纯连接检查不配置视频。
- E 通常为一个阶段字节。服务拒绝可传五字节 `[阶段, 来源, 字段, 项号, 原因]`。本地 `sky.peer-rejection` 的 code 为来源 × 100 + 原因，count 为字段 × 100 + 项号。来源 1/2 为 `error`/`session.error`，3/4 为 created/updated 的嵌套错误，5/6 为二者的顶层错误，7 为命令组错误；已创建后加 10。字段 1–14 依次为 computer、platform、inspect、command_extensions、previews、keyboard、keyboard.keys、drawing、drawing.supported、timing、sleep_mode、client_monotonic、client_action_freshness、reasoning_effort。项号按固定数组从 1 起算，0 表示未定位。原因 1–10 为未知参数、不支持、无效值、无效类型、缺少参数、无效请求、权限、限额、认证、服务内部错误。字段或原因 0 表示未知，不推测原文。旧阶段号保留，拒绝不重发。

普通命令不需要 `label` 画面码；配套测试窗保留独立挑战。按 `command_id` 匹配结果，等待和 inspect 不产生键鼠，`confirm` 是协议节奏回执而非替用户确认操作。窗口前台、租约、边界、动作时效和释放验证保留；投递不代表应用采纳。开始即共享，单轮收尾不停止本机实时传输；未收到有效文字或已授权语音证据时不派发控制。暂停停传，恢复保持静音，不自动重发。

### 独立桌面拉帧与显存诊断（Rust 3.2.27）

同一已连接的本机 `direct_gpu` 副会话内，`gpu_desktop_snapshot_info` 仅探测硬件 LUID 和尺寸；窗口使用原 `gpu_v2_info` 绑定。默认通道流以 `gpu_desktop_stream_info_v1` 协商，探测无帧、无窗口绑定。`gpu_desktop_stream_read_v1` 传 `text=私有槽名`、`key=规范十进制 LUID`、原宽高和 `excludeCursor`。只在读取时启用 WGC，同显示器、显卡和光标策略共用源。仅候选等待超时且未写槽可尝试独立新采样。`gpu_desktop_stream_close_v1` 只传槽名，按槽幂等移除；最后一个槽关闭、空闲 3 秒、换代或断线释放采集源。无输入租约或确认权限，不改变 MCP 客户端协议。

按通道与纹理 `generation` 对齐 `gpu_cadence`（回调、空池、取出、丢旧、双槽忙、发布、补绘、休眠拍数）和 `ui_cadence`（请求/生效上限、无就绪、两槽待归还、提交）。`gpu_us` 为 GPU 复制提交至完成检查结束，`gap_us` 为发布间隔，`tick_us`、`submit_us`、`return_us` 分别为 UI 拍间隔、提交间隔、单槽提交至 UI 观察到可归还并归还的耗时，均按 `数量/P50/P95/最大值/超过250ms次数/超过500ms次数/超过1000ms次数` 汇总，时间值为微秒。静止无新帧、补绘、显示器扫描和 RTC 接收不可混算。

### Skydive 取帧空闲与静态复采 `sky-sample-v1`

普通监督目标在原连接用 `window_input_capabilities` 查询 `sky-sample-v1`，必须原样返回，旧代理需更新并重连。`gpu_v2_png` 的 `button=sky-frame-v1` 读取原来源，`sky-reopen-v1` 只在已收到空闲且无输入未决时重建该来源的 WGC 对象。常驻源帧确认时 `button` 为空。`sky_idle_v1` 携带 `button=sky-frame-v1` 只复核目标、前台与连接，不销毁采集源，不发放输入许可。专用测试窗和其他 MCP 客户端不使用此分支。`x=1` 为预检，`x=2` 为已建立控制会话的实时读取，后者持续核对控制会话来源。`sky_close_v1` 在同一串行工作线程按来源令牌回收该源，不清除其他订阅。

普通实时段允许 `gpu_v2_png` 使用 `button=sky-sample-v1,x=2`，`y=0` 常规、`y=1` 首帧或交互加速。先读常驻源，未写槽才可从同目标临时 WGC 源取得真帧。只有临时帧返回 `data=sky_sample_v1:<frameSeq>`；主控核对请求与字段后以纯数字 `key`、原槽 `text`、`button=sky-sample-v1` 确认。代理核对所有权、临时源、适配器、前台代次，确认后释放临时源。临时帧不能结算动作。两路均空闲时，发现过旧候选返回 `sky_frame_stale_v1`，按无写入空闲处理，不能作为真帧。

3.2.27 起，活跃期同代次已稳定的 `x=2,y=1,button=sky-sample-v1,delta=0` 可用 `endX=1` 请求短等待。仅在未写槽、无过旧候选且重新核实原前台与权限后返回 `sky_poll_unwritten_v1`，无尺寸、序号或绑定。它只结束本次读取，不推进帧、证据、空闲次数或截止时间。强制刷新、首帧、输入未决和重建不使用该回执。主控在同一实时段只合并 RPC 发出前的账号核验，不缓存已发出或已完成的结果。`sky.*-p50us` / `-p95us` 的 code 为微秒，count 为样本数，elapsed_ms 为最大耗时。`rtc-local-ack` 仅代表本地回执。

只有等待候选帧超时且未写入纹理、再次核实同一目标后才可返回 `ok=true,data=sky_frame_idle_v1`。尺寸与序号为 0，无绑定、无输入屏障。此状态不消费显存槽、不推进时钟、不允许输入。复制前后、时钟、确认、源失效或连接换代不可改判空闲。`agent_sky_capture` 按请求标识记录普通/重建及数字原因；主控 `sky.frame-idle`、`sky.frame-reopened`、`sky.frame-source`、`sky.frame-confirm` 仅使用关联编号、阶段和耗时。

`agent_sky_capture` 操作 1/2/3 为常驻、重建、允许复采；结果 1/8/9 为无候选、候选过旧、读取已撤销。`sky.frame-count` 的 code/count/elapsed_ms 为常驻帧数、临时帧数、最近写入距今毫秒，`sky.frame-misses` 为无帧次数。`sky.stop-origin` 只记录首因，1–15 顺序为本人停止、急停/接管、探针人工锁、通道总锁、失焦、切页、目标、外部撤销、服务撤回、超时、人工输入、应用退出、未归类、连接、配置。与顶栏事件共用本轮随机编号。

诊断：544 预检，545 信令前复核，546 视频首帧，547 运行中持续无帧，548 来源，549 复制或确认，550 动作后新帧证据。543 仍专指编码错误。超时不重发任务或信令。

### OpenDive 指令批次和状态

RTC 回调记录本机单调时间。Rust 仅一次聚合 `begin/delta/ready/cancelled/cancel`，按每次收到的就绪列表发送 `D`：`{v:1,group,seq,items:[{id,at,cmd}]}`。`group` 是该连接从 1 开始的递增序号，`seq` 是可续传的原 `batch_seq`，`at` 是首片的 Windows 启动毫秒数，不能用最终 ready 覆盖。未就绪草稿可撤回；执行中撤销或停止优先终止。普通目标收到规范化语义，专用测试窗只走原始挑战校验。每组不超过 64 条，D、K 各限 64 KiB，至多 16 组未决，按序执行。动作等待不持有输入租约。

普通入口兼容 `begin.command/preview/command_type`、有界文本及数组 `delta`。不对草稿执行预测鼠标操作，只有 `ready` 可以派发。`replace_queued` 发送私有 `X`（8 字节小端旧组号上界），已完成部分保留，旧组尚未派发的项按序 skipped。`Z` 携带任务结束事件接收时刻，只用于收尾，不能证明应用效果。`session.closed`、不完整任务和安全拦截按明确原因停止。未协商的自定义服务器协议不参与本路径。

新文字、下一轮语音和正常收尾记录已收到的批号上界与单调时刻，旧等待立即结算为中断，组合拖拽按所有组成项中最早的时间验证。超过 5 秒的草稿释放容量，但原 ID 不可复用。上游不保证独立 ready 带用户轮次标识；以全新 ID、更高批号在新轮抵达且无来源的命令无法仅凭到达时间证明其生成轮次。必须隔离任务时停止并重新开始，不将接收时间当作模型见帧证明。

主控每组只写一次 `K`：`{v:1,group,seq,results:[{id,s,t}]}`。`s` 是 succeeded、failed、interrupted 或 skipped；`t` 为每项成功时的 NTP 毫秒，未成功填 0。Rust 核对同组、顺序、数量和身份，按上游输出 `computer.command.results`，仅成功附时间戳，`confirm` 返回 `review: elapsed`，`canvas.list` 返回空列表。普通 `inspect` 要求在检查开始至少 88 ms 后采得且已交给收发器的新画面，最长等待 1500 ms；只允许该项附 `frame` 六元数值，传出时标记 `decode_verified=false`，不能用于结算输入。`B` 仅证明结果交给 RTC。未知普通命令 skipped；参数错误、明确受限或被修正打断后，剩余项 skipped。未确认释放、会话换代、完整性异常、敏感焦点、急停不能作为可恢复跳过处理。

本机 `sky.command-refused` 数值为类别 × 100 + 原因，类别 0–11 依次为未知、移动、点击、滚动、拖拽、键钮、目标文字、注记、等待、检查、完成、无效参数。原因 1–12 依次为不支持、格式、授权、光标、模式、落点、预算、时效、被新指令替代、保持边界、冲突、语音。只记录数字，不记录原始命令、文字或位置。

## 本机桌面操作与开发者开关

`yomori_skydive` 的发现、目标票据、待确认请求和进度查询均绑定接收请求的原 MCP 监听器。`start` 仅进入本机待确认状态，不发送任务或媒体；监听器换代后，旧请求不能借用新监听器继续执行。普通 `yomori_input` 批量输入、窗口操作、截图和帧订阅不继承 AI 授权。终止或重连不是输入已释放的证明，不得重放未确认指令。

`yomori_stop` 在原监听器上解析目标，按原代理连接及采集代次撤权。`release_all` 只能投递到该连接撤权后的对应代次，不向替代连接重发。释放期间保留同目标占用。普通输入的空闲回执仅能解除开始核验时的那一次隔离，不能解除后续隔离或 Skydive 未决标记。受控 `gpu_v2_info` 成功后若取消或本地槽创建失败，主控按原连接与原绑定发出 `sky_close_v1`；清理未确认时阻止继续共享。

`yomori_tasks` 的 `stop` 返回 `stopped` 表示宿主受理请求，不表示进程已经退出。首次队列预检时，按通道停止仅移除该次计划中的对应目标，不建立会话、不补派。未找到待启动或运行中的指定目标时返回 `stopped=false`；整轮停止仍使旧预检失效。

脚本、日历、普通 MCP 和 AI 按同一目标协调占用。只读预览可以让位；已获控制或输入释放未确认时，同一目标及其本机账户、WTS 或代理别名不能借另一通道继续写入。脚本命令已写出但仍在等待回执时，停止请求不提前释放该目标。以上为主控内的准入与清理规则，不新增代理消息。

`skydive.enabled` 缺省为 false，旧 `skydrive` 段同样处理。本人开启后仍须按入口分别核验许可。关闭时撤销旧配置对象、目标票据和会话代次；不把关闭或重开视作未决输入证明。MCP 发现及调用同时检查总开关、普通控制和外部许可。

仅 `sky-monitor-r5` 对真实整屏来源增加本机外壳导航。Win 与 Win+S 使用独立成对提交，部分提交按已发送前缀反序释放。UIA 仅检查真实命中、控件祖先和焦点，桌面项目在两次按下之间复核；搜索框持焦时只接受同窗唯一可识别的选中目标。禁止未验证命令、运行框、提权和密码输入。前台系统外壳的线程桌面查询若被拒，须额外在当前输入桌面实际枚举到同一顶层窗口，并复核会话、所有者、进程寿命和系统映像。普通应用、旧授权和手选单窗不使用这条替代证明。

`agent_sky_shell` 的阶段 1 为预检、2/3 为尝试前/后、4 为释放、5 为命中解析、6 为桌面项解析、7 为焦点。阶段 2/3 的原因 11–15 分别表示落点、目标、策略、窗口失效和修饰键，其他沿用原分类。诊断不改变 `sky_zero_v1` 或执行报告的含义；不记录具体操作内容。

本机整屏额外协商 `sky-monitor-proof-v1`，只在原常驻视频（非复采、非重开、非预览、非租赁）确认时把它作为 `gpu_v2_confirm.button`。原来源、活动输入所有者、槽位、显示器、适配器、连接代次和采集时间均须匹配。捕获至确认前台代次及 HWND 稳定但不能授权下一步时，代理可回 `desk3:observed`。主控先核对回包，立即将其降为 `monitor-only`，仅保留该帧独立的观察证明。视频实际发布且采集 QPC 严格晚于投递或释放屏障后，才可用于结算对应已知结果。该标记不进入输入绑定，不代表应用效果；普通只看、过渡、旧帧、无帧和复采不能代替。无证明时可停止，不自动补发。新连接只触发旧未决复查，不是原会话已注销的证明。
