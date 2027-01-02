# 远程 Web 后端与验证入口

[首连证书、扫码和排错](yomori-host-workspace-guide.md) · [分期与验收要求](yomori-remote-web-plan.md)

**配对默认只读，W2 启停和 W3 有限编排已接入独立的任务管道。** WinUI 主窗口默认不开放局域网监听。电脑必须为本次启动和具体设备分别授权。Web 不提供公网访问、原始脚本日志、截图或通用控制命令。W4 单窗口观察和 W5 输入已接入有条件启用的观察连接，普通包默认关闭。编译成功、合成联调、生产注册和真机验收需分别核实。

## 从桌面授权到浏览器首屏

同一套程序应包括 `Yomori.exe`、`Yomori.Lan.dll`、`QRCoder.dll`、`server/Yomori.Host.exe`、`client/Yomori.Control.exe`、`webbridge/Yomori.WebBridge.exe`、`web/Yomori.Web.exe` 和 `web/wwwroot`。不能根据项目可编译推断归档已包含这些文件。

1. **授权并重启后台。** 在「设置 → 开发者 → 管理本次后台授权」打开「本次允许远程 Web 只读访问」（`--allow-web`），才能另选「本次允许为远程 Web 设备授予任务操作」（`--allow-web-tasks`）。[RequestHostPermissionsAsync](../winui3/src/Yomori.App/Views/SettingsPage.Host.cs) 每次通过 [AddLanGrantOptions](../winui3/src/Yomori.App/Views/SettingsPage.Lan.cs) 新建默认关闭的 Web 开关。点「重启并核对授权」后，[AuthorizeAsync](../winui3/src/Yomori.App/ViewModels/HostPageModels.Settings.Network.cs) 在空闲时按需核对可执行程序、停止原后台并启动新后台。未勾选的旧权限不会保留。重启成功后仍需手动开启直连。若只传任务参数，Host 返回 2。
2. **核对启动身份。** [启动端](../winui3/src/Yomori.App/ViewModels/HostSession.Windows.cs)核对新进程仍在运行且 PID 等于快照中的 `HostPid`。[HostSession](../winui3/src/Yomori.App/ViewModels/HostSession.cs) 仅对自己启动的后台记录 `LaunchedEpoch`。确认新 Epoch、权限及必要的程序授权后，[RememberLanGrants](../winui3/src/Yomori.App/ViewModels/HostPageModels.Lan.cs) 才记录本次 Web 授权范围。`LanGrantFor` 每次复核连接、工作区、PID、Epoch 和 `LaunchedEpoch`。接入已有后台不能追加权限。若原 Host 已允许 Web 只读，新接入的窗口仍可请求只读共享，但不能为设备授予任务、观察或输入权限。
3. **配置直连。** 在「设置 → 远程 Web 访问」点「查找专用网络」，选定网卡、IPv4、端口和证书后打开「局域网直连」。[StartLanAsync](../winui3/src/Yomori.App/Views/SettingsPage.Lan.Desktop.cs) 记录启动时的 Epoch，`OpenLanAsync` 以当前工作区和该 Epoch 构造监听选项。[LanEndpoint.ResolveEndpoint](../winui3/src/Yomori.Lan/LanEndpoint.cs) 核对专用网络、网卡、IPv4、前缀与证书。[LanCertificates](../winui3/src/Yomori.Lan/LanCertificates.cs) 从当前用户个人存储检查有效期、证书链、私钥及 IP SAN。显式创建本地证书时，签发密钥仅在签发时使用，非导出的服务器私钥留在电脑。公开签发证书位于 `%LOCALAPPDATA%/Yomori/Web/Certificates`，核对指纹以桌面显示的“签发证书 SHA-256”为准。启动 Bridge 前检查端口并刷新快照，复核工作区和 Epoch。`CanGrantLanTasks` 决定是否向 Bridge 传入允许授予任务权限的标志。
4. [LanDesktop](../winui3/src/Yomori.Lan/LanDesktop.cs) 以 `--lan-control <管道名> --parent <进程号>` 启动 [WebBridge](../winui3/src/Yomori.WebBridge/Program.cs)。双方核对进程和版本，监听参数通过桌面控制管道传递。[LanControl](../winui3/src/Yomori.Lan/LanControl.cs) 监护父进程、网络和控制管道，维护本次配对与授权。桌面和 Bridge 不通过 HTTP 暴露控制管道。
5. [Host 握手](../winui3/src/Yomori.Host/Program.cs) 仅在本次授权下接受固定目录的配套 Bridge 使用 `web-readonly`。[HostState.IsWebReadCommand](../winui3/src/Yomori.Host/HostState.cs) 在凭据和控制等快捷分支前，按完整命令检查 `health`、`snapshot`、`changes`、`history`、`activity` 及各自允许的参数。[握手检查](../winui3/tests/WebBridgeChecks/BridgeHandshakeChecks.cs)核对 Web 只请求 `snapshot`、`changes`、`history`、`activity`、`paired-build` 五项能力，缺一则拒绝。控制端仍使用默认全集。Bridge 先用 `health` 核对 Host 与 Epoch，再经 [WebLauncher](../winui3/src/Yomori.WebBridge/WebLauncher.cs) 启动 Web。Host 与 Bridge 保持相同完整性级别，已提升的 Bridge 只可使用本用户关联的非提升令牌启动 Web。
6. [Web](../winui3/src/Yomori.Web/Program.cs) 通过专用管道连接 [BridgeServer](../winui3/src/Yomori.WebBridge/BridgeServer.cs)，握手核对工作区、[桥接协议版本 2](../winui3/src/Yomori.WebBridge/WebBridgeProtocol.cs)和构建。[两端](../winui3/src/Yomori.Transport/LocalPipe.Web.cs)核对进程身份，Web 启动前检查自身普通权限和配套 Bridge。Web 复核地址与证书，[StaticSite](../winui3/src/Yomori.Web/StaticSite.cs) 读取 `wwwroot/index.html` 及其引用的 JS、CSS。只在选定 IPv4 和端口绑定 HTTPS。[WebLifetime](../winui3/src/Yomori.Web/WebLifetime.cs) 监视 Bridge 和端点。确认只有选定地址在监听后发 `ready`，Bridge 再核对 Host 的 Epoch，桌面收到确认后申请配对码，复核后台身份和媒体权限仍匹配，才展示地址、二维码和配对码。

若组件缺失、进程身份或版本不符、无 Host 授权、证书不可用、端口占用或启动超时，不能报告已就绪。

### 共享何时结束

| 操作或变化 | 桌面和后台行为 |
| --- | --- |
| 在设置页切换分类 | [ShowSection](../winui3/src/Yomori.App/Views/SettingsPage.xaml.cs) 切换面板可见性，设置页仍加载，直连继续。要断开所有设备，请明确关闭「局域网直连」。 |
| 离开设置页 | 主窗口[导航到其他页面](../winui3/src/Yomori.App/Views/MainWindow.xaml.cs)使设置页触发 `Unloaded`。[InitializeLanSettings](../winui3/src/Yomori.App/Views/SettingsPage.Lan.cs) 注册的处理程序调用 `LanSettings.Close`，取消启动或停止共享。返回设置页后需重新开启直连和配对。 |
| 后台断开或换代 | `HostChanged` 在启动中遇到断线或 Epoch 变化会取消启动。已启动时，[MatchesLanHost](../winui3/src/Yomori.App/Views/SettingsPage.Lan.Desktop.cs) 复核连接、工作区、Epoch 以及已启用的任务和媒体资格，失配即停止共享。离线或换代会清除 `LaunchedEpoch`。 |
| 隐藏或退出 | [主窗口退出逻辑](../winui3/src/Yomori.App/Views/MainWindow.Close.cs)区分「最小化到托盘」「仅退出界面」和「退出全部…」。隐藏本身不关闭直连。仅退出界面时主窗口 `Closed` 也会触发 `LanSettings.Close`，后台继续处理已受理任务。退出全部需另行确认后台已停止，有活动批次时可等待结算或请求停止后再退出。 |

[StopLanAsync](../winui3/src/Yomori.App/Views/SettingsPage.Lan.Desktop.cs) 先调用 [LanDesktop.DisposeAsync](../winui3/src/Yomori.Lan/LanDesktop.cs) 关闭控制管道，再重置输入、观察、设备和配对信息。父进程退出、所选网络失效、控制管道断开或管理请求超时也会触发 [LanControl](../winui3/src/Yomori.Lan/LanControl.cs) 停止，撤销本次配对及授权。确认 Bridge 已退出且设置页仍在时，桌面再复查原 TCP 地址和端口。页面已卸载或窗口已关闭时，需另行核对旧会话失效、WSS 断开、Web 和 Bridge 退出及无残留监听。

## 会话和只读接口

服务只接受所选地址及同一专用子网的连接，检查请求 Host，写请求与 WebSocket 还需同源 Origin。响应设置 `Cache-Control: no-store`。配对码通过同源 POST 提交，后续会话凭据由 Cookie 携带，属性为 `Secure`、`HttpOnly`、`SameSite=Strict`。网址、日志和浏览器脚本存储不得包含配对码、会话凭据或私钥。

| 接口 | 当前约定 |
| --- | --- |
| `GET /api/v1/status` | 返回 `ready`、`pending`、`paired`。待审批不能访问工作区。批准后再次查询状态会按批准截止时间更新 Cookie。仅配对有效且有可申请的远程能力时附带 `capabilities`。 |
| `POST /api/v1/pairing/exchange` | 输入六位配对码和设备名。成功后设置 Cookie，响应体只含等待状态、四位确认码和待审批截止时间。桌面核对确认码并选定通道。 |
| `POST /api/v1/session/revoke` | 浏览器退出本设备并清除 Cookie。待审批时退出也应取消申请，验收要检查原申请无法再被批准。桌面另可拒绝申请或撤销设备。 |
| `GET /api/v1/overview`、`GET /api/v1/today` | 总览返回已裁剪的工作区快照。今日接口独立取快照，仅返回 `today` 和 `todayKey`。同屏展示优先取总览内的今日数据，日期按主机计算。 |
| `GET /api/v1/runs`、`GET /api/v1/runs/{batch}/events` | 通过 `offset` 分页读可见批次和结构化活动，响应含 `more`。Host 每页 50 项，先分页再按通道过滤。可见项数可能少于 50，不能据此判定末页或计算下一页偏移。 |
| `GET /api/v1/runs/{batch}/logs` | 保留接口形状。授权后返回空页 `lines=[]`、`more=false`，不向 Host 读取 `script-lines`。空页不代表脚本没有产生日志。 |
| `WSS /api/v1/events` | [WorkspaceEvents](../winui3/src/Yomori.Web/WorkspaceEvents.cs) 为每个工作区共用观察循环。首帧为授权快照，按 Epoch 和 Sequence 查询 `changes`，跨设备只共享刷新信号。有变化或重同步时按会话重新取快照，无变化时仍检查授权。每个订阅只缓存一份待发快照，丢弃旧快照后标记 `resync`。慢客户端和无订阅时的回收需另验。 |

[PairingSessionStore](../winui3/src/Yomori.Lan/PairingSessionStore.cs) 的一次性配对码有效两分钟，兑换成功或累计五次错码后失效。申请另有两分钟确认期，重新发码取消未批准申请。批准后有效八小时，达到 16 台设备上限需先撤销旧设备。`[]` 不授予任何通道，`[""]` 只代表本机队列。

[Bridge](../winui3/src/Yomori.WebBridge/BridgeMediaProjection.cs) 分别核对观察与输入的组件就绪状态、本机开关和同一设备的配对范围。[Web](../winui3/src/Yomori.Web/WebMediaProjection.cs) 还需独立握手成功，才会在状态、总览和总览内已启用且在线的授权远程通道上投影 `capabilities.observation.enabled` 和可选的 `capabilities.input.enabled`。输入依赖观察，缺失即关闭。这些字段只允许发起申请，每次仍须本机分别确认。桌面开关变化时，即使 Host 游标不变，事件流也会按设备重新读取快照。[网页](../web/remote-client/src/services/useSession.ts) 立即收回失效能力，新增能力先复查设备状态，恢复后不会自动重开画面。[隔离检查](../winui3/tests/WebApiChecks/MediaCapabilityChecks.cs) 使用内存服务器和替代组件，不打开窗口或采集画面。

[HostReadBridge](../winui3/src/Yomori.WebBridge/HostReadBridge.cs) 先由 [HostClient.ReadSnapshotAsync](../winui3/src/Yomori.Client/HostClient.cs) 合并分页，再用 [WebProjection](../winui3/src/Yomori.WebBridge/WebProjection.cs) 按队列归属和设备授权裁剪通道、任务、时段和批次。核对混合队列时，部分授权不得暴露其他队列的任务、整批结果、原始原因、账号、命令或路径。未获授权的读取返回 `401`，来源不符返回 `403`，暂时无法读取工作区时检查 `503` 及 Host 连接。

## 在本机核对配对审计

已核验的桌面进程可在服务运行期间调用 [LanDesktop.ReadAuditAsync](../winui3/src/Yomori.Lan/LanDesktop.cs)。[Bridge 内存队列](../winui3/src/Yomori.Lan/PairingAudit.cs)按时间顺序保留最近 256 条发码、兑换、审批、拒绝、撤权、退出、过期及任务授权变更记录，进程退出后清空。每条仅含 UTC 时间、随机设备代号、已授权的去重通道数、随机操作编号和结果码。未识别设备时不填代号。普通状态轮询、网页接口和推送均不返回审计，也没有持久化或桌面查看页面。该队列不记录每次任务执行的结果。

[Web](../winui3/src/Yomori.Web/Program.cs) 固定使用生产环境并关闭框架默认日志。[异常处理](../winui3/src/Yomori.Web/WebPrivacy.cs)只输出固定错误码，避免记录网址、查询串、请求头、凭据和异常原文。用 [PairingAuditChecks](../winui3/tests/LanChecks/PairingAuditChecks.cs) 验证容量、过期、撤销和管道隔离，用 [WebPrivacyChecks](../winui3/tests/WebApiChecks/WebPrivacyChecks.cs) 验证拒绝及异常路径的实际输出。

## W2 / W3 授权与撤销

1. 仅在本次直连已启用任务授权、设备已配对且至少获准查看一个通道时，才显示「授予任务权限…」或「重新授权…」。[ChooseLanTasksAsync](../winui3/src/Yomori.App/Views/SettingsPage.Lan.Desktop.cs) 复核本次后台的任务授权资格，只列出今日安排中该设备可见且仍属于当前工作区的队列。按时段、通道选择「预检并启动」或「停止本通道」。编排还须选具体任务编号以及「移动」或「启用或停用」，可另选「撤销本设备操作」。同一队列内同编号的排期项共用授权。队列启动权限独立于编排项选择。
2. 桌面提交前重取快照，复核 Host 进程号、Epoch、今天的日期和生效规则、日历修订及配置版本。有效期可选 15 分钟、30 分钟、1 小时，上限为配对截止时间。通过 [LanDesktop.GrantTasksAsync](../winui3/src/Yomori.Lan/LanDesktop.cs) 交给[本机管理管道](../winui3/src/Yomori.Lan/LanControl.cs)，网页没有授权管理接口。
3. [PairingSessionStore.GrantTasksAsync](../winui3/src/Yomori.Lan/PairingTaskAccess.cs) 对照配对和本次许可检查整份授权。替换成功时撤销旧令牌并生成新 `GrantId`。[BridgeTaskDispatcher](../winui3/src/Yomori.WebBridge/BridgeTaskDispatcher.cs) 每次校验会话、工作区、设备、可见通道、Epoch、截止时间和两层撤权状态。每代授权独立保存启停与编排记录，网页只得到该代的 `generation`，拿不到本机授权对象、撤权令牌或计划摘要。
4. [LocalWebTaskHost](../winui3/src/Yomori.WebBridge/LocalWebTaskHost.cs) 与 [WebTaskPipe](../winui3/src/Yomori.Host/WebTaskPipe.cs) 通过 [web-tasks-v1](../winui3/src/Yomori.Transport/WebTaskWire.cs) 独立握手，核对配套映像、进程身份、工作区、构建和 Epoch。Host 监视 Bridge 进程、请求期限和撤权信号，在[任务处理](../winui3/src/Yomori.Host/HostState.WebTasks.cs)中重新核实授权。此入口未开启时没有操作权限，原 `web-readonly` 五个读取方法不变。

[WebTaskAccess](../winui3/src/Yomori.Contracts/WebTaskAccess.cs) 在可信本机端点使用 `ToUtf8` / `TryRead` 交换版本 1 的投影。显式提供每个动作位，未启用的阶段传空数组。两组都空时拒绝授权，撤销走 `RevokeTasksAsync`。重复、未知、歧义、过期或越界行整份拒绝。时段和编排任务编号限 1 至 160 个字母、数字、下划线或连字符。远程通道编号限 1 至 64 个 ASCII 字母、数字、下划线或连字符，禁用保留名 `local`。编号按实际大小写匹配。授权行和停止目标都不接受 `null`，`""` 只表示本机。

**撤销层级**　「重新授权…」替换整份权限，旧确认、启停回查和编排撤销归属不能继承。「撤销任务权限」或任务权限到期后，设备仍可按原配对读取，观察和输入另行管理。「撤销访问」、设备退出或配对到期会终止配对和任务授权，并停止关联的输入与观察。失联时页面可能仍显示之前的快照，重新在线先核实会话。已受理的任务由 Host 继续结算，已保存的编排不会自动还原。

## 七条任务路由

[TaskRoutes](../winui3/src/Yomori.Web/TaskRoutes.cs) 与[客户端](../web/remote-client/src/services/remoteApi.ts)使用以下接口。七条均需会话 Cookie，拒绝查询串。五条 POST 要求同源 Origin、`X-Yomori-CSRF: 1`、JSON 对象，`Sec-Fetch-Site` 只能为空或 `same-origin`。拒绝未知或重复字段。不得提交 Host 命令、路径、参数或授权行。

| 方法与路径 | 请求及返回 |
| --- | --- |
| `GET /api/v1/permissions` | 返回 `epoch`、`generation`、`expiresAt`、`control`、`arrangement`、`todayKey`、`revision`、`profileVersion`。仅配对时 `generation` 为空，两组权限为空数组。 |
| `POST /api/v1/preflight` | 发送 `generation`、新 `intent`、`epoch`、`todayKey`、`revision`、`profileVersion`、`slot` 和必填的 `channel`。仅此处显式 `null` 表示整时段。返回含 `confirmation`、`operation`、截止时间、时段及实际队列步骤的确认单。 |
| `POST /api/v1/starts` | 仅发送原 `generation`、`intent`、`epoch`、`confirmation`，不能替换队列或任务。 |
| `POST /api/v1/runs/{batch}/channels/{key}/stop/preflight` | 发送 `generation`、新 `intent`、`epoch`。确认单绑定原批次、时段和通道，`queues` 为空数组。 |
| `POST /api/v1/runs/{batch}/channels/{key}/stop` | 沿用停止预检的路径目标和确认单，字段同启动确认。`stopRequested` 表示已请求，须等原通道终态。 |
| `GET /api/v1/operations/{operation}` | 同设备、同代授权下回查已确认的启停操作。使用确认单的 `operation`，不接受未确认、其他设备或编排的操作编号。 |
| `POST /api/v1/arrangement` | 与启动预检共用版本、时段和单通道字段，另传 `scope` 和 `action`。`move` 带 `taskId/index/destination`，`toggle` 带 `taskId/index/enabled`，`undo` 只另带原编排的 `original`。不经过启停确认。 |

停止路径中的 `batch` 是 32 位小写无连字符的非零 GUID。`key` 为 `local`（本机）或 `id-` 加远端通道编号。操作查询使用带连字符的 D 格式非零 GUID。启停确认和编排每次都有自己的操作编号，不能混用 `intent`、`confirmation`、`operation` 和批次编号。

**脱敏样例**　按[路由测试数据](../winui3/tests/WebApiChecks/TaskHostFixture.cs)演示单队列启动预检的 JSON 形状。两个请求中的编号均为合成值。实际 `generation`、`epoch` 和版本字段来自同一份当前权限，在预检时新建 `intent`。确认只沿用原意图并回填服务端签发的 `confirmation`。示例不能直接用于真实工作区。

~~~json
{
  "generation": "10000000-1111-4111-8111-111111111111",
  "intent": "20000000-2222-4222-8222-222222222222",
  "epoch": "30000000-3333-4333-8333-333333333333",
  "todayKey": "2027-01-02",
  "revision": 7,
  "profileVersion": "profile-1",
  "slot": "slot-a",
  "channel": "channel-a"
}
~~~

对应的启动确认请求体如下。

~~~json
{
  "generation": "10000000-1111-4111-8111-111111111111",
  "intent": "20000000-2222-4222-8222-222222222222",
  "epoch": "30000000-3333-4333-8333-333333333333",
  "confirmation": "40000000-4444-4444-8444-444444444444"
}
~~~

[WebLifetime](../winui3/src/Yomori.Web/WebLifetime.cs)限制请求体为 4096 字节，按来源 IP 分别限制每分钟配对 8 次、其他 API 240 次，超限返回 `429`，不排队。任务路由中，格式错误为 `400`，会话无效为 `401`，来源、权限或预检未通过可返回 `403`，冲突或代次变化可返回 `409`，请求体过大为 `413`，暂时不可用为 `503`。HTTP 成功仍要核对结果字段。写请求超时、断线或回执不明时禁止自动重发。

### W2 预检、确认与结果回查

- [Host 预检](../winui3/src/Yomori.Host/HostState.WebPreflight.cs)在锁内核对主机当天、日历修订、配置版本、授权及完整生效时段。整段请求逐一检查所有启用队列，不能根据网页可见子集启动。维护、活动批次、自动退出、未完成向导、修复、安装或交互占用等会阻止启动。实际任务还须通过桌面既有执行许可与路径检查。
- 每队列至少一个启用、未归档、非旧版 MAS 的普通脚本。限直接等待进程退出、超时为零且超时动作为 `KillAndContinue`、任务及队列均保留会话。拒绝通道路径绑定、参数、已启用子任务、回放、看门狗、画面卡顿检查或强停、外部日志、关闭游戏和额外清理。允许 1 至 3600 秒等待，连接前等待只能在首个启用位置。代理通道还要有就绪的代理代次、无待连接等待且未开启代理异常截图。
- [WebTaskOperations](../winui3/src/Yomori.WebBridge/WebTaskOperations.cs)将确认单绑定设备、授权、代次、意图和目标，最长 60 秒，受会话及授权截止时间限制。确认时先占用原操作，再核对计划与摘要。Host 在真正派发前复核实际队列、步骤、代次与撤销状态。并发重复确认沿用同一操作，不能导致重复派发。
- 停止必须命中本次 Host 记录的 Web 启动绑定、当前活动批次、原时段和唯一运行中的目标通道，另需该队列的停止权限。桌面、日历启动的批次和已结束批次均不适用。不会退化为整批停止。
- [WebTaskResults](../winui3/src/Yomori.WebBridge/WebTaskResults.cs)按原启动操作查询，缺失时最多查 20 页历史。停止只核对原批次与该通道。结果可能是 `checking`、`unknown`、`rejected`、`running`、`stopRequested`、`completed`、`stopped`、`failed` 或 `timeout`。网页在结果待核实或停止待结束时提供「回查原操作」。Bridge 索引仅在内存中，页面重载、授权变更或进程退出后可能需回电脑核对原记录。

### W3 有限编排和撤销

[网页](../web/remote-client/src/services/useTaskActions.ts)只显示与当前快照匹配的[操作权限](../web/remote-client/src/services/taskPolicy.ts)。规则 `scope` 为 `daily`、`week-0` 至 `week-6` 或主机当天的 ISO 日期。权限中的 `entries` 使用原队列的零基位置，包含停用项的位置，等待或未授权项可能留下空隙。网页只交换相邻获准项。启停排期项不修改任务库。操作立即写入当前生效规则，对后续沿用该规则的日期也有效。

[HostState.ApplyWebArrangementAsync](../winui3/src/Yomori.Host/HostState.WebArrangement.cs)在写入锁内核对工作区、代次、日期、规则、修订、配置、队列和任务位置。只允许同一队列中的既有任务，移动覆盖的每一项都须获准且未归档。不能越过等待或未授权项。撤销要求仍持有原动作和撤销权限，原操作必须在本机共用的最近 20 步栈顶，并归属同设备同代授权。其他设备或桌面的新编辑不能被网页跳过。页面历史在内存中，断线、刷新或修订变化后可能不再提供撤销。

Bridge 在写入前登记意图，相同意图和内容复用结果。只有 `state=applied` 且修订号递增才视为已更新。冲突先刷新，结果不明时核对电脑和最新安排。编排不走启停回查，也不离线排队。

## PWA 与回退

[StaticSite](../winui3/src/Yomori.Web/StaticSite.cs)只提供 `GET` / `HEAD` 的首页、首页引用的本地 JS / CSS、`/manifest.webmanifest`、`/icon-192.png` 和 `/icon-512.png`。清单链接由服务端注入。图标分别来自[192 像素资源](../winui3/src/Yomori.Web/icon-192.png)和[512 像素资源](../assets/logo.png)，由[Web 项目](../winui3/src/Yomori.Web/Yomori.Web.csproj)嵌入。不要在 `wwwroot` 额外放一份清单或手改 `index.html`。清单的 `id`、`start_url`、`scope` 均为 `/`，`display` 为 `standalone`。站点不注册 Service Worker，不缓存离线业务数据，不支持离线启动或恢复后补发。安装入口由浏览器决定，重新打开仍需原站点可信且授权有效。

要收回某台设备的任务操作，在桌面撤销其任务权限。观察和输入另行关闭。停用网络则关闭「局域网直连」，核实订阅和监听已结束。若要关闭 Host 任务管道，先结束画面和直连，待空闲后重新进入「管理本次后台授权」，保持 Web 任务操作关闭，重选所需权限并点「重启并核对授权」。降级整包前先退出同套件程序，按[工作区指南](yomori-host-workspace-guide.md)核对可信新旧包、备份、差异和用户数据。绿色版切换独立目录。安装版仅隔离已核验的新版独有 Web 文件，未识别项或哈希不符即停止。旧安装器开始替换文件后不要直接合并备份。

## W4 和 W5 的构建与启动条件

**普通包默认关闭。** [桌面工程](../winui3/src/Yomori.App/Yomori.App.csproj)与 [Bridge 工程](../winui3/src/Yomori.WebBridge/Yomori.WebBridge.csproj)都读取下列构建属性。属性名中的 `Verified` 仅控制该构建是否包含验证入口。构建成功或生成验证包不代表完成实帧、跨账户或输入验收。

| 构建范围 | 实际条件 | 能进入的流程 |
| --- | --- | --- |
| 普通包 | `YomoriWebObservationVerified`、`YomoriWebInputVerified` 默认均为 `false` | 桌面不提供对应启动选项，Bridge 不创建观察组合。已有任务授权仍只控制任务 |
| 观察专项 | App 和 Bridge 同时设置 `YomoriWebObservationVerified=true`，Bridge 另需 `YomoriBuildWebMedia=true`。Host 需配套 Windows 采集组件和原生编码库 | 可授权 W4 并申请单窗口观察。单独生成 Pion 程序不会显示入口 |
| 输入专项 | 包含上述全部条件，App 和 Bridge 再设置 `YomoriWebInputVerified=true` | W4 内可另行申请 W5。输入单独开启而观察关闭时构建检查拒绝 |

1. **Host 启动许可。** [HostSession.LaunchInfo](../winui3/src/Yomori.App/ViewModels/HostSession.Launch.cs) 校验并传入[本次所选权限](../winui3/src/Yomori.App/Views/SettingsPage.Lan.cs)。`--allow-web-observation` 要求 `--allow-web` 和 `--allow-graphics`。缺 `--allow-agent` 时虽可监听 [web-observation-host-v1](../winui3/src/Yomori.Transport/WebObservationHostWire.cs)，但没有选择来源，握手返回 `Available=false`。`--allow-web-input` 依赖观察和代理，缺必要前置许可时 [Host](../winui3/src/Yomori.Host/Program.cs) 返回 2。两项均独立于任务 `--allow-web-tasks` 和本机手动 `--allow-input`。[LanLaunchGrant.Capture](../winui3/src/Yomori.App/Services/LanMediaHost.cs) 按构建和本次启动选项记录媒体权限。[CurrentLanMedia](../winui3/src/Yomori.App/Views/SettingsPage.Lan.Desktop.cs) 还要求快照同时确认图形和代理已启用。
2. **Bridge 组合。** [入口](../winui3/src/Yomori.WebBridge/Program.cs)按构建常量向 [ObservationComposition](../winui3/src/Yomori.WebBridge/ObservationComposition.cs)传入 `realFramesVerified` 和 `inputVerified`。W4 核对[独立帧源与可信媒体发送端](../winui3/src/Yomori.WebBridge/ObservationPlatform.cs)、Host 观察能力及本机审批绑定。W5 另接专用 Host 管道，核对工作区、Epoch 和连接存活，绑定输入会话、停止和本机核验。仅 W4 就绪时不提供输入。组件就绪不证明目标已选定。
3. **Web 条件注册。** 组合成功后 Bridge 传 `--observation`。[ObservationStartup](../winui3/src/Yomori.Web/ObservationStartup.cs)把它当作探测提示。只有[独立握手](../winui3/src/Yomori.Web/ObservationPipeClient.cs)成功，[Web 入口](../winui3/src/Yomori.Web/Program.cs)才注册 `IObservationService` 并映射 [WSS /api/v1/observation](../winui3/src/Yomori.Web/ObservationRoutes.cs)。缺提示或探测失败时保留普通网页，`/api/v1/events` 仍只推送快照。
4. **允许申请和逐次确认。** [LanDesktop](../winui3/src/Yomori.Lan/LanDesktop.cs) 将本次媒体许可与 Bridge 返回的可用能力取交集。直连就绪后，[观察](../winui3/src/Yomori.App/Views/SettingsPage.Lan.Observation.cs)与[输入](../winui3/src/Yomori.App/Views/SettingsPage.Lan.Input.cs)申请开关均默认关闭。先允许申请观察，才能允许申请输入。设备须仍有配对且能看到对应远程通道。页面同时检查全局和通道能力，活跃审批限制到原设备和通道。每次仍由主控单独决定。关闭观察申请时桌面一并关闭输入申请，单独关闭输入不撤销观察和任务授权。

### 选窗、观察控制与帧管道

**先弹出画面，再开直连。** 授权重启后，先在通道页弹出[单路独立窗口](../winui3/src/Yomori.App/Views/RdpChannelWindow.cs)，等代理在线且显存直传画面已出帧，再进入设置页开启直连。展开「如何在目标账户选择窗口」，在「本机单路画面」选择对应通道。[SelectionArguments](../winui3/src/Yomori.App/Services/LanMediaHost.cs) 核对本次启动身份、在线代理和所选通道的唯一画面。该画面须为已连接、已挂载且仅有一个查看者的 `direct_gpu` 实例。[LocalDisplay](../winui3/src/Yomori.App/Views/SettingsPage.Lan.Input.cs) 核对可见的原弹窗、通道、画面实例、Epoch 和有效绑定。检查通过才可点「复制选窗参数」。回到通道页重新开窗会卸载设置页，需重新开启直连和配对。

| 双端 | 身份和数据 | 失效处理 |
| --- | --- | --- |
| [目标会话选窗进程](../winui3/src/Yomori.Host/WebWindowSelector.cs) ↔ [主控 Host](../winui3/src/Yomori.Host/WebWindowSelections.cs) | `--select-web-window <工作区编号> <通道> <主控 Host 进程号>` 是目标会话内的独立进程入口。[进程核验](../winui3/src/Yomori.Host/SelectionProcess.cs)要求同路径的 Host 程序、双方高完整性、不同本机账户与不同会话，并核对配套构建和真实管道进程。仅使用主控展示的参数。目标会话通过[选窗界面](../winui3/src/Yomori.Host/TargetWindowPicker.cs)拖选并确认单个应用，不接受命令行指定 HWND | 两分钟内选择，确认后最多维持十分钟，选窗本身不授予观看权限。关闭选择窗口、切换会话、原窗口失效或断管即撤销。重选须重新核验和审批 |
| [Host](../winui3/src/Yomori.Host/WebObservationHostPipe.cs) ↔ [Bridge](../winui3/src/Yomori.WebBridge/LocalObservationHost.cs) | 同完整性级别，核对配套映像、进程号、工作区、Epoch、角色和构建。Bridge 按通道查询，Host 只向可信本机端投影一个目标及其代次。复查不能改选窗口 | 监视原进程、选择和显示绑定，空闲也复查。断管、代次或身份改变即撤销原证明，不能自动重连到替代窗口 |
| [Bridge](../winui3/src/Yomori.WebBridge/ObservationPipeServer.cs) ↔ [Web](../winui3/src/Yomori.Web/ObservationPipeClient.cs) | [ObservationWire v1](../winui3/src/Yomori.Transport/ObservationWire.cs) 单独核对双方进程号、工作区、Epoch、版本和构建。每条 WSS 另建连接，绑定当前配对、连接编号和实际对端地址，逐条校验绑定与序号 | 探测不代替会话绑定。错地址、错序、审批中断管或撤权均停止该次观察。此管道传信令、回执及可选的受限 W5 消息，不传纹理、视频、Host 命令或本机审批材料 |
| [目标端](../winui3/src/Yomori.Host/TargetFramePipe.cs) ↔ [主控 Host](../winui3/src/Yomori.Host/ControllerFramePermit.cs) ↔ [Bridge 帧源](../winui3/src/Yomori.WebBridge/TargetFrameSource.cs) | [web-window-frames-v1](../winui3/src/Yomori.Transport/TargetFrameWire.cs) 另验原进程、工作区、Epoch、窗口代次和本次审批。按需逐帧传递元数据和有长度上限的 H.264 访问单元，纹理及指针留在目标会话 | 目标丢失、审批不符、时钟或序号异常时停止。释放结果须单独确认，不能用管道断开推定已释放 |

### 真实取窗、编码和发送的契约

- **窗口来源。** [Host 核验](../winui3/src/Yomori.Host/HostState.WebObservation.cs)要求唯一的 `direct_gpu` 显示、单一查看者、有效 GPU 绑定和已出帧的直传画面，结合[独立代理身份](../winui3/src/Yomori.Infrastructure.Windows/WorkspaceAgent.cs)核对配置、会话和代次。这些信息只能证明正在查看。目标 Windows 会话内的可信组件还须检查显式选择、窗口属主、进程创建时间、窗口生命周期、单应用内容和物理尺寸，改变即取消原凭据。禁止在主控会话按远端编号打开 HWND，禁止借用已有显示纹理或回退到整桌面。
- **真实采集。** [选窗进程](../winui3/src/Yomori.Host/WebWindowSelector.cs)要求 Windows 10 版本 2004（内部版本 19041）或更高版本，从 [Host 构建元数据](../winui3/src/Yomori.Host/Yomori.Host.csproj)读取 `WebCaptureWindowsHash` 和 `SkydiveNativeHash`，核对配套采集组件及原生编码库。构建时分别核对 `YOMORI_WEB_CAPTURE_WINDOWS_DIR`、`YOMORI_WEB_CAPTURE_WINDOWS_SHA256` 和 `YOMORI_SKY_NATIVE_SHA256`，检查 `server/Yomori.WebCapture.Windows.dll` 与 `server/webcapture/` 内固定依赖的逐文件哈希。[TargetSessionFrames](../winui3/src/Yomori.WebCapture/TargetSessionFrames.cs)要求当前进程处于目标会话。[Windows 采集源](../winui3/src/Yomori.WebCapture.Windows/DedicatedWindowD3D11TextureSource.cs)用 WGC 从已验证的 HWND 取帧，复制到同一设备的独立 D3D11 纹理。[专用帧源](../winui3/src/Yomori.WebCapture/WebCaptureContracts.cs)在选窗进程内组合纹理和编码器。缺配套组件、窗口变化或尺寸不符时不能继续。
- **停读时只保留最新帧。** 旧版由读端取帧，停读时容量为 2 的 WGC 帧池可能留住旧画面。现由 `OnFrameArrived` 在读端暂停时继续取帧，`DrainLatest` 只用时间递增的帧覆盖待取纹理，随即归还池帧。`ReadLatestAsync` 在同一把锁内再检查帧池，按原始 `SystemRelativeTime` 映射的采集时间限定相邻输出至少相隔 33,333 微秒，再交换待取和编码两张私有纹理。[帧源](../winui3/src/Yomori.WebCapture/WebCaptureContracts.cs)串行执行读取、同步编码和释放，回调不会改写编码中的画面。撤权或目标失效时拒绝待取帧，释放时取消等待、退订回调并等待在途复制结束。
- **采集时钟。** [帧校验](../winui3/src/Yomori.WebCapture/WebCaptureValidation.cs)和[Bridge 适配](../winui3/src/Yomori.WebBridge/ObservationAdapters.cs)核对原窗口、目标代次、尺寸、帧序号和时间。目标端编码保留采集时的单调计数、频率及相对微秒值。跨进程传原始计数和频率，Bridge 用自己的 `WebCaptureClock.OriginTicks` 换算相对微秒。不能改用进程创建时间、到达时间或编码完成时间。采集层不生成 SDP、RTP 时间戳或浏览器回执。
- **编码。** [WebCaptureH264Encoder](../winui3/src/Yomori.WebCapture/WebCaptureH264Encoder.cs)核对配套原生库 SHA-256，调用 [sky_encode_window_v1](../winui3/src/Yomori.SkydiveNative/encoder.cpp) 保留原尺寸。[H.264 访问单元](../winui3/src/Yomori.WebCapture/WindowAccessUnit.cs)使用 Annex B，首帧要求 IDR，参数集限定在当前编码器。Bridge 还按协商的 Level 3.1 检查尺寸，单帧最多 3600 个宏块，任一方向最多 169 个。1280 × 720 满足此尺寸限制，1920 × 1080 即使单独编码成功也超限，不自动缩小。
- **媒体发送。** [WebMediaSender](../winui3/src/Yomori.WebMedia/WebMediaSender.cs)按观察实例管理独立的 Pion 进程，经匿名管道传递协商数据、H.264 和回执。[媒体项目](../winui3/src/Yomori.WebMedia/Yomori.WebMedia.csproj)仅在 `YomoriBuildWebMedia=true` 时使用 [Go 模块](../winui3/src/Yomori.WebMedia/pion/go.mod)构建 [Yomori.WebMedia.Pion.exe](../winui3/src/Yomori.WebMedia/pion/main.go)、生成许可清单并将程序 SHA-256 嵌入托管程序集。默认构建不生成该程序，单独复制 EXE 也不能通过启动校验。专项构建不改变 Bridge 的组合条件。
- **帧回执的时序。** [发送端](../winui3/src/Yomori.Lan/WebObservationSession.Contracts.cs)核对私网 ICE 地址对，只发一路 H.264。[Pion](../winui3/src/Yomori.WebMedia/pion/video.go)写完本帧最后一个 RTP 包后记录 Windows 单调时钟计数，连同实际 RTP 时间戳返回。[Web](../winui3/src/Yomori.Web/ObservationProtocol.cs)读到回执的第一个分片时记录同机接收时刻，经[本机管道](../winui3/src/Yomori.Transport/ObservationWire.cs)原样传递。不能用浏览器自报时间或出队时间替代。
- **早到回执。** [观察会话](../winui3/src/Yomori.Lan/WebObservationSession.Connection.cs)保留最多 64 条发送关联。发送尚未返回时，每次最多暂存一个候选，不覆盖、不重放。发送成功并登记后，须匹配本次 RTP 时间戳，写完末包的时刻须在本次发送调用内，且严格早于 Web 接收时刻。缺少可信发包时刻时只接受登记后收到的回执。
- **帧龄和释放。** [观察租约](../winui3/src/Yomori.Lan/WebObservationLease.cs)核对原目标和帧龄，W4 回执要求从采集起不足 1 秒。W5 只能消费最新已确认帧一次，帧龄仍须小于 350 毫秒。解码像素另验。撤权后清除关联并核实媒体进程、编码器及专用帧源释放，结果不明保持关闭。

### 网页端口和视频端口

[Web 进程](../winui3/src/Yomori.Web/Program.cs)在选定 IPv4 和配置的 TCP 端口提供 HTTPS 与同源 WSS，默认端口为 `8443`。观察获批后，`Yomori.WebMedia.Pion.exe` 的 [transport.go](../winui3/src/Yomori.WebMedia/pion/transport.go) 以所选 IPv4 和端口 `0` 调用 `net.ListenUDP`，由系统分配本次 UDP 端口，用于 WebRTC 连接及视频。扫码、配对或 WSS 成功只能证明网页链路可用。排查时分别核对两个进程的实际端点、网络隔离、现有防火墙记录及停止后的回收，不开放全端口或公网映射。

### 浏览器地址核验

[浏览器](../web/remote-client/src/observation/receiver.ts)要求可信 HTTPS、单路 H.264、帧回调和可核对的 ICE 地址对。常规路径只接受与本次私网端点相符的 UDP 候选。默认隐私设置可能只给出 mDNS 名称，不能把 `.local` 当作已核实的 IPv4。另一路径使用 peer-reflexive（对端反射）候选。

1. [接收端](../web/remote-client/src/observation/masked.ts)保留隐藏地址的候选信息，发出不带候选的原始应答。[Web](../winui3/src/Yomori.Web/ObservationRoutes.cs)、[Bridge](../winui3/src/Yomori.WebBridge/ObservationPipeServer.cs)和[观察会话](../winui3/src/Yomori.Lan/WebObservationSession.Connection.cs)按同一次协商传递准备与确认，二者共用原有 10 秒应答时限。
2. [Pion](../winui3/src/Yomori.WebMedia/pion/masked.go)从配对连接预期的私网对端核实实际 UDP 来源，检查网卡、ICE 身份、所选地址对及 DTLS 证书。收到 `verify` 后浏览器复核单向视频轨道、连接、指纹和所选端口，通过 `confirm` 回传端口。发送端独立比对端口，确认前不发媒体。核对失败、连接异常或撤权时停止视频，不能要求用户关闭隐私保护。

上述分支已有生产源码。下表中的独立试验使用单独构建的测试副本。需另核对当前源码的完整联编、同构建整包和真实手机连接。

## W5 输入审批、执行与核验

| 环节 | 当前实现和拒绝条件 |
| --- | --- |
| 观察 WSS | [Web](../winui3/src/Yomori.Web/ObservationRoutes.cs)仅在流传输阶段处理 `inputRequest`、`inputAction`、`inputStop`。[ObservationWire](../winui3/src/Yomori.Transport/ObservationWire.cs)检查消息与序号，[Bridge](../winui3/src/Yomori.WebBridge/ObservationInputFlow.cs)关联原观察连接。没有通用输入 HTTP 接口。`inputApproved`、`inputDenied`、`inputResult` 和 `inputStopped` 分别表示批准、拒绝、动作回执和停止结果，不能用动作回执代替释放确认 |
| 申请与独占 | [WebInputSession](../winui3/src/Yomori.Lan/WebInputSession.cs)检查原审批、设备、通道、目标代次和已回执的 RTP 时间戳。[LocalWebInputHost](../winui3/src/Yomori.WebBridge/LocalWebInputHost.cs)经 [InputHostPipe](../winui3/src/Yomori.WebBridge/InputHostPipe.cs) 和 [web-input-host-v1](../winui3/src/Yomori.Transport/WebInputHostWire.cs)向 [Host](../winui3/src/Yomori.Host/HostState.WebInput.Pipe.cs)申请原目标。[Host 状态](../winui3/src/Yomori.Host/HostState.WebInput.cs)复核显示实例、焦点、租约、配置、未锁输入的通道、独立会话、代理代次和别名冲突。先独占再审批，拒绝与任务、本机手动、实时控制、回放或导航等操作并用 |
| 逐次确认 | [桌面审批](../winui3/src/Yomori.Lan/LanInputApproval.cs)只接受原操作。观察获批后，先把主控原单路直传窗口放回前台，再从网页点「申请本次输入」。核对画面内的设备、通道、窗口、动作类型和倒计时，点「仅允许本次输入」。[ApproveInputAsync](../winui3/src/Yomori.App/Views/SettingsPage.Lan.Input.cs) 刷新快照并复核原显示与焦点。失焦、关窗或审批层卸载均触发停止。一次授权限一个动作或同一连续手势，从申请起最多 60 秒。重连或更换操作需重新申请。已打开的只读画面须先停止并重新打开，能力变化不自动升级连接 |
| 帧与坐标 | [页面](../web/remote-client/src/observation/ObservationVideo.vue)提供左右键点按或拖动、限定单键、可选 Shift 和不带 Shift 的相对移动。[归一化](../web/remote-client/src/observation/gesture.ts)排除留黑。[租约](../winui3/src/Yomori.Lan/WebInputLease.cs)核对原操作、连续序号和新帧，按实际窗口帧尺寸换算物理像素。Host 扣除客户区偏移，拒绝非客户区。帧龄须小于 350 毫秒，持续按下须在 400 毫秒内续报且最长 6 秒，播放新帧不能代替手势续报 |
| 目标端执行 | [主控端点](../winui3/src/Yomori.Host/ControllerInputEndpoint.cs)与[目标端](../winui3/src/Yomori.Host/TargetInputPipe.cs)通过 [web-window-input-v1](../winui3/src/Yomori.Transport/TargetInputWire.cs)绑定原选窗、观察和控制进程。[目标执行器](../winui3/src/Yomori.Host/TargetInputExecutor.cs)核对本次发布的帧。[SelectedInputPort](../winui3/src/Yomori.Host/SelectedInputPort.cs)检查会话解锁、前台焦点、窗口身份、显示器、DPI、客户区与命中结果。`SendMessageTimeoutW` 只向原窗口发定向消息。相对移动依赖指针原本位于目标客户区，不移动系统指针。消息回执无法证明游戏接收或操作生效 |

**停止与冻结。** 失焦、撤权、断线、超时、目标变化或本机接管时，先停止新动作。目标执行器有独立计时和按下记录，只向仍能核实的原目标逆序释放。重复回执不能触发二次松键。[Host 协调器](../winui3/src/Yomori.Host/HostState.WebInput.Coordinator.cs)在第一次投递前写入工作区 `web-input-hold.json`，仅记录操作编号。释放未确认时保留占用，网页冻结后续输入，桌面显示待核实。Host 的新任务启动、自动运行和其他输入也会受限。

**本机核验。** 先人工检查原窗口、键态及实际结果，仅在原连接仍可核验且出现「核实原目标已释放…」时点开，确认「已检查，开始核验」。[VerifyReleasedLocallyAsync](../winui3/src/Yomori.Lan/WebInputSession.cs) 通过原连接查原目标的释放记录，核验与撤销占用都成功后才解除对应冻结。不会重发按下或松开，也不会自动恢复授权。验证中、失败、原目标丢失或重启继承标记时保持冻结。普通任务中断确认无法清除标记。若观察本身也未确认释放，输入核验成功仍不能证明媒体已释放。

## 验证入口与证据边界

以下结果来自不同隔离归档，不能合并为同一构建的整包验收。`s10` 的授权浏览器和媒体检查通过时，Host 仍因缺少 `WebWindowSelector` 编译失败。`s12` 的采集检查曾因缺少 Vortice 引用编译失败。现有[选窗实现](../winui3/src/Yomori.Host/WebWindowSelector.cs)和[独立 Windows 采集工程](../winui3/src/Yomori.WebCapture.Windows/Yomori.WebCapture.Windows.csproj)须以同一份源码重新构建并验证，不能用早期快照代替。

| 归档与检查 | 已核对的结果 | 尚未覆盖 |
| --- | --- | --- |
| `Yomori-WebVerify-1798835642072/s6` 构建与浏览器 | Host、Web 和生产前端构建成功。前端 131/131、WebApiChecks 290/290 通过。合成浏览器、只读联调和模拟回环的 PWA 可安装性通过 | 实际桌面启动、Kestrel 与局域网证书、手机安装和重开 |
| 同一归档 `s6`、`s10` 的 `Authorized.log` 与 `results.txt` | 授权联调均通过。真实 Chromium 页面经内存 TestServer 完成配对，复验启用和停用排期项、撤销、启停、重复确认、丢回执、冲突、仅撤任务权限和设备撤权。此前失败的撤权断言已通过 | 任务 Host 为计数替身，未派发真实任务或核对收尾 |
| `s6` 观察与采集、`s11` 组合 | `s6` 的 Host 观察 243 项、独立管道、观察会话 251 项、信令 486 项、采集 38 项和托管编码 22 项通过。`s11` 组合 159 项通过 | 使用本机管道、合成窗口或替代组件。未证明真实窗口采集和生产注册 |
| `s10` 媒体专项 | WebMediaChecks 102 项通过，在同一台机器上核对了 135 个 SRTP 包、两个完整 H.264 访问单元、实际时间戳和载荷 | 媒体输入使用合成色块。未证明跨设备解码、实际窗口像素、延迟或资源回收 |
| `Yomori-W5-Approval-5ca430f3` 与 `Yomori-W5-InputSession-70ace6b5` | 本机审批专项 `--input-only` 98 项、输入租约 295 项通过。输入会话归档 `a2` 128 项、扩充后的 `a4` 143 项分别复验通过 | 使用模拟目标，未向真实窗口投递输入，也未验证完整的 W5 管道 |
| [peer-reflexive 独立试验](../winui3/tests/WebMediaChecks/peer-reflexive/check.py)归档 `1798842758955263400` | Chromium 141.0.7390.37 保留默认 WebRTC 隐私设置。同机 H.264 720p 合成黑白画面解码 23 帧、匹配回执 22 条，撤权后清屏。错指纹、错端口、确认前撤权、错 ICE 代次均为零媒体 | [隔离构建](../winui3/tests/WebMediaChecks/peer-reflexive/build.py)使用测试副本，HTTPS/WSS 由测试拦截。未经过生产整套链路、实际取窗、跨账户或手机网络 |
| [WebMediaChecks 浏览器专项](../winui3/tests/WebMediaChecks/check_browser.py) `browser-1798843437867903100` | 同机 Chromium 141.0.7390.37 默认隐私设置下，合成 720p 黑白画面解码 22 帧、确认 21 个 RTP 时间戳。旧服务、错端口、确认前撤销、错指纹及错 ICE 代次场景均停止发送进程并清屏 | 使用媒体发送器和浏览器接收端，信令由脚本转送。不能替代 Web、Bridge、Host 与桌面连通验证 |
| [同机停读回归](#w4-停读回归与性能) | 旧采集源可复现恢复首帧滞后。修复后，采集时间、解码像素和两种 Chromium 连接的恢复首帧均通过 | 仅暂停读端，未模拟限速、丢包或跨设备连接 |
| [WebTargetFrameChecks](../winui3/tests/WebTargetFrameChecks/Program.cs) `web-target-frames-1798840591964` 和 [WebInputHostChecks](../winui3/tests/WebInputHostChecks/Program.cs) `web-input-host-1798842476457` | 前者 232 项、后者 252 项隔离检查通过 | 同一 Windows 会话中的合成帧和隔离 Host，不证明跨账户取窗、真实窗口消息或手机操作 |

### W2 和 W3 同页任务联调

[授权任务脚本](../winui3/tests/check_remote_web_tasks_integration.py)用真实无头 Chromium 打开生产页面并完成 Cookie 配对。页面保持在线状态以允许写入，Playwright 将同源 HTTP 和 WebSocket 转交内存 TestServer。任务请求经过生产 [TaskRoutes](../winui3/src/Yomori.Web/TaskRoutes.cs) 和 [BridgeTaskDispatcher](../winui3/src/Yomori.WebBridge/BridgeTaskDispatcher.cs)。[TaskBrowserRelay](../winui3/tests/WebApiChecks/TaskBrowserRelay.cs) 代替桌面审批，通过配对存储签发授权。[TaskHostFixture](../winui3/tests/WebApiChecks/TaskHostFixture.cs) 模拟任务和编排，在执行后按需丢弃一次回执。未启动真实 Host 或网络监听，未验证 TLS、原生网络握手、手机及真实任务。

- **同页操作。** `exercise_controls` 通过页面控件操作并核对请求。只读时无任务按钮，Host 探测和写入均为零。仅编排时下移、停用、连续撤销两次，间隙两侧不显示越界移动按钮。停用回执丢失后页面刷新状态，再手动启用。仅启动时预检并确认，换成仅停止后在原批次的通道详情确认停止并回查终态。
- **确认与回查。** 启动待确认时，分别测试 9 秒短期授权自然到期和主动撤权。两次弹窗都关闭，保留读取，未提交旧确认。重新授权后，启动和停止各丢一次回执，页面显示结果待核实。点击「回查原操作」，核对启动结果为 `running`，原批次原通道的停止结果为 `stopped`，两次操作均只执行一次。
- **直接 HTTP 检查。** `task_scenario` 随后在同页直接请求接口，重交上述两张旧确认均返回 `403`，未增加预检或启动次数。另查重复启停确认和编排提交不重复执行、丢回执、编排冲突 `409` 和预检后撤权。结合页面核对仅撤任务权限仍可读，撤销设备后清屏并返回配对页。

**已核对的归档。** `release01` 和复用同一程序集的 `repeat01` 均通过。每轮同页操作有 16 次任务 POST（编排 6、启动预检 4、启动确认 2、停止预检和确认各 2）和 3 次原操作 GET。模拟 Host 启动 2 次、停止 2 次、编排 6 次。计数不含配对和后续直接请求，权限与概览轮询次数可变。另一次 `routes01` 只跑到 `TaskRouteChecks`，223/223 通过，未覆盖完整 `WebApiChecks`。

**复跑。** [共享检查](../.github/actions/remote-web-checks/action.yml)在 Windows GitHub Actions 准备同次生产前端、Release 版 `WebApiChecks`、Playwright 1.56.0 和 Chromium。从仓库根目录运行 `python -X utf8 -B winui3/tests/check_remote_web_tasks_integration.py --dist web/remote-client/dist`。`--dist` 可改为生产网页归档目录，程序集仍从 [联调脚本](../winui3/tests/check_remote_web_integration.py)指定的 `winui3/tests/WebApiChecks/bin/Release/net8.0-windows/WebApiChecks.dll` 加载。核对退出码 0、`PASS same-page HTTP`、两张旧确认的 `HTTP 403 x2` 及末尾的 `PASS Chromium + TestServer authorized task routes` 和 `PASS HTTP duplicates, lost replies, conflict, task and device revocation`。

### 同机浏览器联调

三项检查各用独立归档。下表是已核对的同机结果，未验证云端作业、真实 TLS、同构建整包或手机。脚本含编译步骤，只在获准的 Windows GitHub Actions 环境从仓库根目录运行。需 PowerShell 7、.NET 8 SDK、Node.js 24、已安装依赖的 `web/remote-client`，以及可由 `py.exe -3.13` 调用的 Playwright 1.56.0 和配套 Chromium。

三项脚本都支持可选参数 `-BuildRoot`。[共用脚本](../winui3/tests/Invoke-WebBrowserCheck.ps1)要求指定运行器上已存在的本地目录，每次在其下新建 `<检查项目名>-<GUID>`，把日志和产物写入其中，并将 `TEMP`、`TMP`、`TMPDIR` 指向其 `temp` 子目录。退出时恢复环境，失败也保留归档。下方配对示例使用运行器已有的 `$env:RUNNER_TEMP`，省略 `-BuildRoot` 则沿用各项默认目录。双端检查的三条成功标记分别为 `PASS slow send <序号> -> <序号> with resync, peer updated three times`、`PASS Host <YYYY-MM-DD> -> <YYYY-MM-DD>, isolated schedules, both stale frames ignored through <序号>` 和 `PASS isolated projections, pagination, cleared revoked device and continued peer push`。最后一个 Action 步骤逐条匹配它们，Host 日期必须顺次相差一天、序号必须为正数，并拒绝缺项、重复 PASS、失败行或非零退出。

| 入口和归档 | 已核对的结果 | 验收边界 |
| --- | --- | --- |
| [WebDualBrowserChecks](../winui3/tests/WebDualBrowserChecks/run.ps1) · `dual-1798857762023` 的 `results.log` 和 `replay/results.log` | [两个前台上下文](../winui3/tests/WebDualBrowserChecks/check_browser.py)每轮各测 20 次，从模拟事件产生到可见 DOM 更新，iris / pine 的 P95 首轮为 749 / 751 毫秒，复测为 747 / 751 毫秒。两轮均通过分页和通道隔离、慢端重新同步和单端撤权清屏，另一端持续更新。W1b 交接复验又核对 Host 日期顺次跨日、两端旧帧忽略和单端继续推送 | 同机 Chromium 共用 TestServer。[慢端](../winui3/tests/WebDualBrowserChecks/SendGate.cs)由暂停一路服务端发送模拟。每端 P95 ≤ 3 秒的检查不含这一停顿，手机双端网络另测 |
| [WebPairedBrowserChecks](../winui3/tests/WebPairedBrowserChecks/run.ps1) · 默认只读 | 生产网页配对，首次拒绝零媒体，新连接获批后以默认隐私设置完成 `verify` / `confirm` 和心跳。35 帧的像素、回执和 Lan 确认全部匹配，撤权后清屏 | [浏览器](../winui3/tests/WebPairedBrowserChecks/check_browser.py)经 TestServer、本机管道和模拟桌面审批连接真实 Pion。[合成帧源](../winui3/tests/WebPairedBrowserChecks/SyntheticHost.cs)提供预编码 720p 明暗画面，不加载输入测试宿主 |
| [WebPairedBrowserChecks](../winui3/tests/WebPairedBrowserChecks/README.md) · `-WithInput` | 同一页面从配对和观察进入独立输入审批。39 帧的像素、回执和 Lan 确认全部匹配。申请引用第 37 帧，批准后用第 39 帧及新手势按下，撤销配对后松开一次并清屏 | 使用[虚拟记录端](../winui3/tests/WebInputEndToEndChecks/PairedHost.cs)，不采集真实窗口，不向系统或应用投递输入 |
| [WebInputBrowserChecks](../winui3/tests/WebInputBrowserChecks/run.ps1) · `1798857217372/test.log` | [浏览器](../winui3/tests/WebInputBrowserChecks/check_browser.py)验证无 RTP 时间戳不能申请、审批前手势无效、拒绝零投递、RTP 回绕后凭新帧点击、拖动序号与坐标。`clean` 停止后可再申请，`unknown` 释放不明时新帧也不能解冻，两者都只松开一次 | 预置配对，[画布](../winui3/tests/WebInputBrowserChecks/mount.mjs)提供视频并附合成 RTP 时间戳。Vue 组件经内存 WSS、本机管道和逐次审批到[虚拟记录端](../winui3/tests/WebInputBrowserChecks/BrowserHost.cs)，未验证真实媒体传输或窗口实收 |

**配对专项单独运行。** 另需 Go 1.26.x、普通权限进程、默认路由网卡上的可用私网 IPv4 和同机 UDP。若本机前缀为 `/32`，[夹具](../winui3/tests/WebPairedBrowserChecks/Program.cs)仅在测试内使用 `/24`。默认模式只检查配对与观察。仅加 `-WithInput` 时，[测试工程](../winui3/tests/WebPairedBrowserChecks/WebPairedBrowserChecks.csproj)才引用 `WebInputEndToEndChecks`，脚本同时传入 `PairedInput=true` 和浏览器参数 `--with-input`。两种模式均构建 Pion，产品观察和输入验收开关保持关闭。共享检查未调用这两个模式。

~~~powershell
pwsh -NoProfile -NonInteractive -File winui3/tests/WebPairedBrowserChecks/run.ps1 -BuildRoot $env:RUNNER_TEMP
if ($LASTEXITCODE) { throw '配对只读联调失败' }
pwsh -NoProfile -NonInteractive -File winui3/tests/WebPairedBrowserChecks/run.ps1 -BuildRoot $env:RUNNER_TEMP -WithInput
if ($LASTEXITCODE) { throw '配对与虚拟输入联调失败' }
~~~

每次检查退出码须为 0。使用已有的运行器临时目录时，分别核对输出的 `WebPairedBrowserChecks-<GUID>/result-*.json`。省略 `-BuildRoot` 时归档在 `%LOCALAPPDATA%/Yomori/tests/paired-web-<时间戳>`。要求 `result=PASS`、`withInput` 与模式相符、至少 6 条 Lan 确认，且已撤权清屏。表中 35 帧和 39 帧是两次独立实测值。两次使用的首页、脚本、样式、Pion 和许可清单与 `2.6.6-dev.w45.4` 专项 ZIP 的文件哈希一致，未运行该成品整包。

**虚拟输入判据。** [输入检查](../winui3/tests/WebPairedBrowserChecks/InputProbe.cs)要求 `observationBinding` 和 `inputBinding` 一致，审批编号各自独立。借用观察审批、重复批准和旧手势均无效。申请帧采集至审批、动作帧采集至虚拟按下分别为 50.71 和 57.42 毫秒。按住时撤销配对，5.41 毫秒后记录松开，距动作帧采集仍小于 350 毫秒。`virtualDown` 和 `virtualUp` 各为 1，`preApprovalDeliveries`、`armedDeliveries` 和 `replayed` 均为 0。另行运行的 [WebInputEndToEndChecks](../winui3/tests/WebInputEndToEndChecks/Program.cs) 已通过断线、撤权和释放不明三项，不计入浏览器样本。

**早到回执另查旧样本。** [时序诊断](../winui3/tests/WebPairedBrowserChecks/DesktopChecks.cs)的 75 毫秒查询预算包含等待发送返回的时间，耗尽时仍查一次。旧只读样本 `paired-web-1798858597227` 有 16 次管道回执先于发送返回，查询时帧龄为 137 至 238 毫秒。表中两次新检查的 `pipeCompletedBeforeReturn` 均为 0。`w5FreshAtQuery` 仅统计查询时帧龄，不能代替输入投递证据。[观察会话回归](../winui3/tests/WebObservationSessionChecks/Program.cs)另查排队、提前猜测、无效时刻、发送失败和撤权。

### W4 停读回归与性能

**采集端对照。** `winui3/tests/build/` 下的 `wgc-control-1798852999109` 使用旧采集源。合成和独立纹理检查虽通过，[停读测试](../winui3/tests/WebCaptureChecks/RealWindowChecks.cs)在恢复首帧的 WGC 时间断言失败。`wgc-latest-1798853146326` 合成检查 55 项通过，独立纹理检查 5 次各 64 项通过，含静止窗口等帧时释放。完整编码检查 2 次各 196 项通过。测试保留图案 1 的纹理，依次绘制 9 至 12 和 2，再编码保留帧与恢复首帧。[解码](../winui3/tests/WebCaptureChecks/PatternDecoder.cs)依次得到 1 和 2，恢复帧保留了绘制 2 时的 WGC 时间。另核对撤权后拒读、重复释放、改尺寸和关窗。

**浏览器对照。** [自建窗口](../winui3/tests/WebWindowBrowserChecks/Program.cs)停读期间绘制 69 至 73。旧版 `window-browser-1798843695098` 两组恢复首帧均为 70，报 `STALE_AFTER_STALL`。修复版 `window-browser-1798852826082` 的 `results.log` 和 `window-browser-run-1798852863907635600/{default,explicit-ipv4}.json` 均通过。按 RTP 时间戳对齐发送记录、[浏览器像素](../winui3/tests/WebWindowBrowserChecks/observe.js)与回执，两组恢复首帧均为 73，随后为 74、75、76、77，无积压回放。取消后采集、发送均被拒绝，编码库卸载、Pion 退出，浏览器无晚到帧或回执并清屏。

同机 Chromium 141.0.7390.37，1280 × 720，WGC → 硬件 H.264 → Pion → Vue 观察组件。前 8 帧预热，随后的 60 帧统计稳态延迟与有效帧率。[测试](../winui3/tests/WebWindowBrowserChecks/check_browser.py)在常规重画后主动等 80 毫秒，另有浏览器事件处理和串行往返。下表仅反映这一测试节奏，不能推算最高帧率或手机性能。

| 实测指标 | 默认隐私（mDNS，端口已确认） | 显式 IPv4 |
| --- | ---: | ---: |
| 从组件挂载前 / 发出 `open` 前到首次视频回调（毫秒） | 4118.62 / 1031.78 | 2355.85 / 850.78 |
| 绘制到回调 P50 / P95（毫秒） | 182.25 / 206.95 | 175.75 / 193.08 |
| WGC 采集到回调 P50 / P95（毫秒） | 150.86 / 183.78 | 142.75 / 158.74 |
| 同步编码调用 P50 / P95（毫秒） | 12.16 / 17.27 | 10.05 / 17.17 |
| 恢复首帧从采集到发送完成（毫秒） | 175.06 | 119.32 |
| 稳态有效 FPS | 4.68 | 5.07 |
| 全程入站 RTP 载荷估算（kbps） | 1487.85 | 1608.57 |
| 发送 / 解码 / 呈现回调 / 回执（帧或条） | 73 / 73 / 72 / 72 | 73 / 73 / 73 / 73 |
| 采集进程 VideoEncode 引擎占用 | 0.405% | 0.446% |
| 专用显存 / 共享 GPU 内存采样峰值（MiB） | 38.75 / 11.23 | 38.75 / 11.23 |
| 进程私有内存 / 工作集采样峰值（MiB） | 189.50 / 153.00 | 190.69 / 153.39 |

默认隐私模式的**预热第 1 帧**缺呈现回调和回执。两组稳态各 60 帧均有回调，浏览器报告丢帧、RTP 丢包均为 0。码率不含网络协议开销。[资源采样](../winui3/tests/WebWindowBrowserChecks/sample_gpu.ps1)只跟踪采集进程。两组释放后仍采到专用显存 34.34 MiB、共享 GPU 内存 7.76 MiB，进程退出后该 PID 的 GPU 内存实例才归零，未验证整机资源回到基线。

**复验。** 这两项实窗检查未纳入常规 CI。在获准的交互式 Windows Actions 环境从仓库根执行，需 WGC、硬件编码器和[浏览器专项依赖](../winui3/tests/WebWindowBrowserChecks/README.md)。下例用已构建的采集检查归档，换构建时替换 `$capture` 路径。将配套 `YomoriSkydive.dll` 放在测试程序旁，从可信构建记录设置 `YOMORI_SKY_NATIVE_SHA256`，确保 PATH 中可找到 `ffmpeg.exe`。浏览器脚本单独构建并归档，按 `results.log` 首行定位两份逐帧 JSON，分别核对 `stall.latest=true`、`stall.noReplay=true`、`steadyNotPresented=0` 和释放记录。

~~~powershell
$capture = 'winui3/tests/build/wgc-latest-1798853146326/artifacts/bin/WebCaptureChecks/release/WebCaptureChecks.exe'
& $capture
if ($LASTEXITCODE) { throw '合成采集检查失败' }
& $capture --real-window
if ($LASTEXITCODE) { throw '独立纹理检查失败' }
$decoder = (Get-Command ffmpeg.exe -CommandType Application -ErrorAction Stop).Source
& $capture --real-window --native-sha256 $env:YOMORI_SKY_NATIVE_SHA256 --decoder $decoder
if ($LASTEXITCODE) { throw '停读与解码检查失败' }
pwsh.exe -NoProfile -File winui3/tests/WebWindowBrowserChecks/run.ps1
if ($LASTEXITCODE) { throw '同机图案窗浏览器检查失败' }
~~~

图案窗专项由测试转送信令，禁用输入。与[同机配对联调](#同机浏览器联调)分开验收。跨账户选窗、真实桌面审批、手机实帧与 W5 原窗口实收消息及释放仍需分别验证。

### 构建与隔离检查

[分离验证](../.github/workflows/verify-host-split.yml)和[构建](../.github/workflows/build.yml)引用[远程 Web 检查](../.github/actions/remote-web-checks/action.yml)，含前端、启动契约、打包、.NET 和 Chromium 检查。[整包验证](../.github/workflows/verify-host-package.yml)复用构建流程。[打包脚本](../winui3/tools/package_release.py)配套接收 `--backend-dir` 和 `--web-dist`。[资源暂存](../winui3/tools/stage_remote_web.py)只复制首页及其引用的 JS 和 CSS。[交付核验](../winui3/tools/verify_modular_artifacts.ps1)与[载荷检查](../winui3/tests/verify_skydive_payloads.ps1)检查配套目录和资源清单。另用[回退验证](../winui3/tests/check_workspace_rollback.py)区分旧安装器直接覆盖与[可逆辅助降级](../winui3/tools/workspace_rollback.py)。不能从安装返回码推断新增文件已经清除。

[打包时读取的构建记录](../winui3/tools/read_workspace_media.ps1)包括桌面与 Bridge 的观察和输入选项、Host 采集组件与原生库、Pion 辅助程序及许可文件校验值。[打包](../winui3/tools/package_release.py)与[整包检查](../winui3/tools/verify_modular_artifacts.ps1)核对两侧选项一致、输入依赖观察、媒体构建与观察匹配。专项包还核对 `server/Yomori.WebCapture.Windows.dll`、`server/webcapture/` 固定依赖、根目录 `YomoriSkydive.dll`、`webbridge/Yomori.WebMedia.Pion.exe` 和 `webbridge/Yomori.WebMedia.NOTICES.txt`。普通包不能混入专项载荷。[离线打包测试](../winui3/tests/test_modular_package.py)使用测试清单检查构建组合、缺件、改动和单文件内嵌的采集组件。

| 检查入口 | 覆盖范围 |
| --- | --- |
| [test_original_lan_settings.py](../winui3/tests/test_original_lan_settings.py) | 运行 `py -3.13 -B winui3/tests/test_original_lan_settings.py`。离线核对设置页加载与卸载、启动身份、配对和授权复查、单路观察与输入审批。页面导航、窗口焦点和监听回收仍需实测。 |
| [test_remote_web_startup.py](../winui3/tests/test_remote_web_startup.py) | 运行 `py -3.13 -B winui3/tests/test_remote_web_startup.py`。核对启动参数、只读检查顺序、完整快照和就绪顺序，仅检查源码。 |
| [LanChecks](../winui3/tests/LanChecks/Program.cs) | 专用子网、证书地址匹配、二维码解码、配对时限与并发、控制管道、任务授权替换与到期、审计、父进程退出和模拟换网。无需安装证书或开放局域网端口。 |
| [WebTaskAccessChecks](../winui3/tests/WebTaskAccessChecks/Program.cs) | 核对授权契约、只读隔离、显式本机、混合范围、过期和撤销。 |
| [WebTaskOperationChecks](../winui3/tests/WebTaskOperationChecks/Program.cs) | 使用模拟 Host 核对重复确认、并发、失联、原批次回查与结果不明时不重发。 |
| [WebArrangementChecks](../winui3/tests/WebArrangementChecks/Program.cs) | 检查实际 Host 的授权范围、位置、版本、撤销归属和 20 步边界。 |
| [WebObservationChecks](../winui3/tests/WebObservationChecks/Program.cs)、[WebObservationSessionChecks](../winui3/tests/WebObservationSessionChecks/Program.cs)、[WebSignalingChecks](../winui3/tests/WebSignalingChecks/Program.cs) | 分别验证[观察租约](../winui3/src/Yomori.Lan/WebObservationLease.cs)、[观察会话](../winui3/src/Yomori.Lan/WebObservationSession.cs)和内存 TestServer 的 WSS 信令。覆盖本机审批、撤权、帧新鲜度、SDP 与地址、回执和释放。 |
| [WebObservationHostChecks](../winui3/tests/WebObservationHostChecks/Program.cs) | 使用隔离进程和[合成选择](../winui3/tests/WebObservationHostChecks/SyntheticWindow.cs)，检查 Host 参数依赖、无来源时不可用、窗口代次和原目标复查。不采集真实窗口。 |
| [WebObservationPipeChecks](../winui3/tests/WebObservationPipeChecks/Program.cs) | 测试进程以真实本机管道连接 Web 和 Bridge，内存 WSS 使用合成媒体。检查探测、错进程和 Epoch、绑定串用、错误候选、审批中断管、回执及撤权。[输入分支](../winui3/tests/WebObservationPipeChecks/InputChecks.cs)检查输入消息、帧引用、取消、停止回执和释放不明。 |
| [WebObservationCompositionChecks](../winui3/tests/WebObservationCompositionChecks/Program.cs) | 用[替代组件](../winui3/tests/WebObservationCompositionChecks/SyntheticObservation.cs)检查组合条件、启动提示、审批前不采集、时间换算及释放。测试成功不能用来设置生产的实帧验收标志。 |
| [WebCaptureChecks](../winui3/tests/WebCaptureChecks/Program.cs) | 无参使用合成纹理和编码器检查目标、时钟、顺序、取消及释放。显式传 `--real-window` 时，[实窗检查](../winui3/tests/WebCaptureChecks/RealWindowChecks.cs)只打开本进程的[自建图案窗](../winui3/tests/WebCaptureChecks/HarmlessCaptureWindow.cs)，验证 WGC 独立纹理和拒绝错误身份。另附 `--native-sha256 <可信原生库摘要> --decoder <ffmpeg 绝对路径>` 才检查相邻编码库、原始时钟、改尺寸、关闭、解码像素和释放。需要支持 WGC 的交互会话，未经过跨账户选择、WebRTC 或输入 |
| [WebCaptureEncoderChecks](../winui3/tests/WebCaptureEncoderChecks/Program.cs) | 无参仅做托管检查。[构建流程](../.github/workflows/build.yml)另传 `--native` 和配套 DLL 路径检查合成 D3D11 纹理。`--allow-missing-hardware` 允许缺少硬件时报告 `SKIP`，只有 `PASS native` 证明实际运行了硬件编码。附加 `--decoder` 与解码器路径可检查解码像素，仍未覆盖真实取窗。 |
| [WebTargetFrameChecks](../winui3/tests/WebTargetFrameChecks/Program.cs) | 使用三个测试子进程和合成帧检查目标端、Host 转发和 Bridge 之间的身份、取帧、截断、超限和释放。不接真实窗口、编码器或网络发送端。 |
| [媒体诊断离线回归](../winui3/tests/WebMediaChecks/test_check_browser_diagnostics.py) | 共享检查安装 Playwright 1.56.0 后、安装 Chromium 前运行。模拟网卡列表和子进程，检查恰有一个可用物理私网 IPv4 才继续，失败时返回非零且 `result.log` 不含原始异常文本。CI 将 `YOMORI_BUILD_TEST_ROOT` 指向运行器临时目录，未设置或为空时使用系统临时目录。该项不启动浏览器、Pion 或网络监听。 |
| [WebMediaChecks](../winui3/tests/WebMediaChecks/Program.cs) | [分离验证](../.github/workflows/verify-host-split.yml)的 `web-media` 作业用 Go 1.26.x 和 .NET 8 运行 `dotnet run --project winui3/tests/WebMediaChecks -c Release`。[专项工程](../winui3/tests/WebMediaChecks/WebMediaChecks.csproj)显式构建 Pion 进程和接收器，以合成色块在本机私网 IPv4 上收发。[Chromium 解码检查](../winui3/tests/WebMediaChecks/check_browser.py)另行运行，默认隐私配置、`--explicit-ipv4` 和 `--probe-bound-host` 分开记录。后两项分别指定显式地址测试配置和单独探测。均不采集用户窗口。 |
| [WebMediaMaskedChecks](../winui3/tests/WebMediaMaskedChecks/Program.cs) | 在具备 Go 和本机私网的 Windows Actions 环境单独运行 `dotnet run --project winui3/tests/WebMediaMaskedChecks -c Release`。使用同机接收进程、Pion 与合成视频帧，检查无候选应答、确认前零媒体、错端口、证书或 ICE 身份不符、撤销、重复确认及已解密 RTP 时间戳。未经过浏览器或目标窗口。 |
| [WebWindowBrowserChecks](../winui3/tests/WebWindowBrowserChecks/Program.cs) | [专项脚本](../winui3/tests/WebWindowBrowserChecks/run.ps1)含编译步骤，只在获准的交互式 Windows Actions 环境运行。[浏览器检查](../winui3/tests/WebWindowBrowserChecks/check_browser.py)用同机自建 1280 × 720 图案窗、WGC、原生编码、Pion 和 Chromium 核对实际像素、原始时间戳、帧回执、停顿后最新帧、撤销与清屏。默认隐私和显式 IPv4 分别判定。信令由测试提供，未覆盖实际选窗、桌面审批、跨账户、手机或输入。 |
| [LanChecks 的审批专项](../winui3/tests/LanChecks/Program.cs) | 默认包含观察和输入审批，可分别传 `--observation-only`、`--input-only` 单跑。[测试工程](../winui3/tests/LanChecks/LanChecks.csproj)链接[合成输入夹具](../winui3/tests/WebInputChecks/Fixture.cs)，[输入审批测试](../winui3/tests/LanChecks/InputApprovalChecks.cs)检查默认拒绝、原目标、撤销和释放核验。 |
| [WebInputSessionChecks](../winui3/tests/WebInputSessionChecks/Program.cs) 与 [WebInputChecks](../winui3/tests/WebInputChecks/Program.cs) | 前者用真实观察会话和[模拟目标](../winui3/tests/WebInputSessionChecks/Fixture.cs)检查帧回执、审批竞态、重连、断线、中断和恢复。后者检查[输入租约](../winui3/src/Yomori.Lan/WebInputLease.cs)的独占、目标重验、坐标和释放失败。均不投递真实键鼠。 |
| [WebInputCompositionChecks](../winui3/tests/WebInputCompositionChecks/Program.cs) | 用[模拟组件](../winui3/tests/WebInputCompositionChecks/Fixture.cs)核对输入与观察绑定、占用先于批准、拒绝、异步竞态、仅核验原操作以及输入和媒体释放分别失败的情况。 |
| [WebInputHostChecks](../winui3/tests/WebInputHostChecks/Program.cs) | 测试 Host 的原目标、独占、时序、消息序号、坐标转换、释放与竞态。隔离工作区重建 Host 后检查未清标记、只读可用和回放等操作仍被阻止。 |
| [WebTargetInputChecks](../winui3/tests/WebTargetInputChecks/Program.cs) | [管道检查](../winui3/tests/WebTargetInputChecks/PipeChecks.cs)和[虚拟窗口](../winui3/tests/WebTargetInputChecks/Fixture.cs)检查帧与原目标绑定、手势时限、命中拒绝、失焦和逆序释放。虚拟投递不能证明实际窗口收到消息。 |
| [WebInputWindowChecks](../winui3/tests/WebInputWindowChecks/check.ps1) | 共享检查在已有的运行器临时目录下独立构建，仅运行 `--self-test`。用两份独立计数器核对九点命中、边界、拖动、逆序释放与误收。退出码须为零，并且 96、120、144、192 DPI 和 `W4 geometry` 五项均有 PASS。自检不创建窗口、不投递输入。[双窗口真机步骤](../winui3/tests/WebInputWindowChecks/README.md)另行验收。 |
| [WebInputEndToEndChecks](../winui3/tests/WebInputEndToEndChecks/Program.cs) | 测试进程以内存 WSS、本机管道和[记录投递的替身](../winui3/tests/WebInputEndToEndChecks/Host.cs)串联[帧回执、焦点、审批、标题栏拒绝、点击与拖动](../winui3/tests/WebInputEndToEndChecks/Web.cs)，另检查断线、撤权和释放不明。使用合成目标、帧和时钟，不调用真实窗口输入。 |
| [WebBridgeChecks](../winui3/tests/WebBridgeChecks/Program.cs) | 核对只读请求限制、精简握手能力、空授权、本机队列、独立代理通道、混合队列、部分批次结果以及未命名通道的账号回退屏蔽。另含[媒体边界](../winui3/tests/WebBridgeChecks/MediaBoundaryChecks.cs)、[真实 Host 预检](../winui3/tests/WebBridgeChecks/HostWebPreflightChecks.cs)和[本机任务管道](../winui3/tests/WebBridgeChecks/LocalWebTaskChecks.cs)隔离检查。 |
| [WebIdentityChecks](../winui3/tests/WebIdentityChecks/Program.cs) | 使用与交付目录同布局的测试进程和实际启动器，检查映像路径、进程号、普通权限、管道互认、错误 Epoch 与重接。完整桌面启动和 HTTPS 监听仍需另验。 |
| [WebApiChecks](../winui3/tests/WebApiChecks/RouteChecks.cs) | ASP.NET Core TestServer 运行真实路由，使用替代 Bridge 和合成数据，待审批撤销调用生产 `DispatchSessionAsync` 并复核无法再批准。检查 Cookie、配对、来源限制、分页、WSS 和[静态资源](../winui3/tests/WebApiChecks/StaticSiteChecks.cs)。[任务路由检查](../winui3/tests/WebApiChecks/TaskRouteChecks.cs)使用生产任务分发与模拟任务 Host，覆盖七条路由。[媒体能力](../winui3/tests/WebApiChecks/MediaCapabilityChecks.cs)检查设备与通道范围、开关变化和旧能力收回。默认使用样例站点，可将 `YOMORI_WEB_DIST` 指向已构建 `dist` 或包内 `wwwroot` 的绝对路径，复核实际首页、脚本和样式。 |
| [Vue 客户端](../web/remote-client/package.json) | 在 `web/remote-client` 使用锁文件安装依赖，运行 `npm test`、`npm run check` 和 `npm run build`。[任务界面检查](../web/remote-client/src/TaskActions.test.ts)使用模拟请求核对确认、超时回查、启停和编排。[接收端](../web/remote-client/src/observation/receiver.test.ts)和[手势](../web/remote-client/src/observation/gesture.test.ts)检查协商、输入回执和坐标。 |
| [浏览器同机观察专项](../web/remote-client/src/observation/check_browser.py) | 检查默认隐私与显式地址测试配置下的行为，使用同机浏览器和合成画面。`--probe-prflx` 仅探测握手。与 [WebMediaChecks 的浏览器专项](../winui3/tests/WebMediaChecks/check_browser.py)及上述独立试验分别记录，不能把关闭地址隐藏后的结果当成默认配置。 |
| [浏览器检查](../winui3/tests/check_remote_web_browser.py) | 生产页面配合合成 HTTPS / WSS，核对桌面、手机视口与会话行为。 |
| [浏览器联调](../winui3/tests/check_remote_web_integration.py) | Chromium 经 [BrowserRelay](../winui3/tests/WebApiChecks/BrowserRelay.cs) 接入内存 TestServer，检查真实页面、配对、Cookie、WSS、分页和撤权。`--check-installability` 另用完整 Chromium 和临时配置检查模拟回环地址上的可安装性。无真实 TLS、Kestrel 监听、设备安装或桌面任务派发。 |
| [授权浏览器联调](../winui3/tests/check_remote_web_tasks_integration.py) | 见 [W2 和 W3 同页任务联调](#w2-和-w3-同页任务联调)。分别核对页面操作、直接 HTTP 请求和模拟 Host 的执行计数。 |

[本机隔离归档脚本](../winui3/tests/check_host_local.ps1)说明了独立目录的文件布局。它会复制前端和测试样本，核对同构建版本，并把 `server`、`client`、`webbridge` 和 `web` 放到 `ui` 下。此脚本包含编译步骤，不属于本地只读检查。

[媒体回退测试](../winui3/tests/test_workspace_media_rollback.py)随共享检查运行，[普通回退测试](../winui3/tests/test_workspace_rollback.py)在整包验证的 `rollback` 作业运行。两者都需要 Windows NTFS 临时目录。用 `-v` 核对 `test_media_hardlink_and_junction_rejected_without_modifying_targets` 和 `test_lock_tamper_missing_and_hardlink_abort_before_move` 均为 `ok`。必须成功创建硬链接，再验证回退拒绝操作且原文件不变。创建失败会使对应步骤失败，不能记为通过。

以下是 GitHub Actions 的 Windows 复核步骤，工作目录为仓库根目录。需编译的步骤由工作流运行。使用 Node.js 24、带 Windows Desktop 引用包的 .NET 8 SDK 和工作流选定的 Python 环境，浏览器检查需在同一环境预装 Playwright 1.56.0 和完整 Chromium。下列复核清单也列出回退和输入分项。是否已纳入默认运行须对照 [Action](../.github/actions/remote-web-checks/action.yml) 及实际作业日志。下面的循环不运行自建窗口、同机 WebRTC、原生硬件或真实输入专项。

~~~powershell
python -X utf8 -B winui3/tests/test_remote_web_startup.py
if ($LASTEXITCODE) { throw '远程 Web 启动契约检查失败' }
python -X utf8 -B winui3/tests/test_modular_package.py
if ($LASTEXITCODE) { throw '工作区打包回归失败' }
python -X utf8 -B winui3/tests/test_workspace_media_rollback.py -v
if ($LASTEXITCODE) { throw '安装版媒体文件清单与回退隔离检查失败' }
python -X utf8 -B winui3/tests/test_workspace_rollback.py -v
if ($LASTEXITCODE) { throw '工作区回退回归失败' }
Push-Location web/remote-client
try {
    npm.cmd ci --no-audit --no-fund
    if ($LASTEXITCODE) { throw '依赖安装失败' }
    npm.cmd test
    if ($LASTEXITCODE) { throw '前端测试失败' }
    npm.cmd run build
    if ($LASTEXITCODE) { throw '前端构建失败' }
} finally {
    Pop-Location
}
$env:YOMORI_WEB_DIST = (Resolve-Path -LiteralPath 'web/remote-client/dist').Path
$projects = @(
    'LanChecks', 'WebTaskAccessChecks', 'WebTaskOperationChecks', 'WebArrangementChecks',
    'WebObservationChecks', 'WebObservationSessionChecks', 'WebSignalingChecks',
    'WebObservationPipeChecks', 'WebObservationHostChecks', 'WebObservationCompositionChecks',
    'WebTargetFrameChecks', 'WebCaptureChecks', 'WebCaptureEncoderChecks', 'WebInputChecks',
    'WebInputSessionChecks', 'WebInputCompositionChecks', 'WebInputHostChecks', 'WebTargetInputChecks',
    'WebInputEndToEndChecks',
    'WebBridgeChecks', 'WebIdentityChecks', 'WebApiChecks'
)
foreach ($project in $projects) {
    dotnet run --project "winui3/tests/$project" -c Release
    if ($LASTEXITCODE) { throw "$project 失败" }
    if ($project -eq 'LanChecks') {
        dotnet run --project winui3/tests/LanChecks -c Release --no-build -- --observation-only
        if ($LASTEXITCODE) { throw '局域网单路观察审批专项失败' }
        dotnet run --project winui3/tests/LanChecks -c Release --no-build -- --input-only
        if ($LASTEXITCODE) { throw '局域网输入审批专项失败' }
    }
}
pwsh -NoProfile -NonInteractive -File winui3/tests/WebInputWindowChecks/check.ps1 -BuildRoot "$env:RUNNER_TEMP"
if ($LASTEXITCODE) { throw '窗口输入离线自检失败' }
$env:YOMORI_BUILD_TEST_ROOT = $env:RUNNER_TEMP
python -X utf8 -B winui3/tests/WebMediaChecks/test_check_browser_diagnostics.py -v
if ($LASTEXITCODE) { throw '媒体浏览器离线诊断检查失败' }
python -X utf8 -B winui3/tests/check_remote_web_browser.py
if ($LASTEXITCODE) { throw '合成浏览器检查失败' }
python -X utf8 -B winui3/tests/check_remote_web_integration.py
if ($LASTEXITCODE) { throw '只读浏览器联调失败' }
python -X utf8 -B winui3/tests/check_remote_web_integration.py --check-installability
if ($LASTEXITCODE) { throw 'PWA 可安装性检查失败' }
python -X utf8 -B winui3/tests/check_remote_web_tasks_integration.py --dist "$env:YOMORI_WEB_DIST"
if ($LASTEXITCODE) { throw '授权浏览器联调失败' }
py.exe -3.13 -m pip install --disable-pip-version-check playwright==1.56.0
if ($LASTEXITCODE) { throw 'Python 3.13 浏览器驱动准备失败' }
pwsh -NoProfile -NonInteractive -File winui3/tests/WebInputBrowserChecks/run.ps1 -BuildRoot "D:/Program Files/codex/Yomori-builds"
if ($LASTEXITCODE) { throw '浏览器输入联调失败' }
pwsh -NoProfile -NonInteractive -File winui3/tests/WebDualBrowserChecks/run.ps1 -BuildRoot "D:/Program Files/codex/Yomori-builds"
if ($LASTEXITCODE) { throw '双端浏览器联调失败' }
~~~

[共享检查](../.github/actions/remote-web-checks/action.yml)为最后两项另备 Python 3.13，复用前面安装的 Chromium。两项分别复用 `WebInputEndToEndChecks` 和 `WebApiChecks` 程序集名，须由各自脚本隔离构建。两项均须以零退出。按示例运行时，分别查看 `WebInputBrowserChecks-<GUID>/test.log` 和 `WebDualBrowserChecks-<GUID>/results.log`。共享检查仍省略 `-BuildRoot`，核对 `%TEMP%/Yomori-WebInputBrowserChecks/<时间戳>/test.log` 的 `PASS WebInputBrowserChecks clean`、`PASS WebInputBrowserChecks unknown`，以及 `%LOCALAPPDATA%/Yomori-LocalChecks/dual-<时间戳>/results.log` 的 `PASS slow send` 和 `PASS isolated projections`。

**仍待整包和真机验收**　按[计划第 5 节](yomori-remote-web-plan.md)在授权的测试环境分项记录。使用同构建桌面与完整包，先核对进程身份和无默认监听，再完成手机证书信任、扫码、手输地址及两台设备的权限隔离。用无害任务对照主控记录确认实际派发、停止、撤销及断线回查。分别核对 Windows、Android、iOS 添加主屏幕与重开，最后撤销、换网、关闭共享并检查无残留监听。W4、W5 按计划第 6、7 节用两个本机账户、两台设备和无害自建窗口交叉核对选窗、实帧、命中、另一窗口零输入、断线释放及失败冻结。记录实际使用的隐私设置和选中连接类型。单机自建窗口、模拟回环或安装器退出码均不能替代现场证据。
