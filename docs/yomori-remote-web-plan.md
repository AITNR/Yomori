# Yomori 远程 Web 界面计划书

**W1a 至 W5 已有实现和分项检查。r5 固定副本的普通版 `local.9` 和专项版 `w45.5` 已通过逐包核验、双包静态比对和离线浏览器回归。普通包关闭 W4、W5。** 固定 r5 的隔离联验全集在 NTFS 上通过两轮。当前工作树的 WinUI 入口仍待同构建整包和真机验收。　[WinUI 与配套后台使用指南](yomori-host-workspace-guide.md) · [后端与测试入口](yomori-remote-web-backend.md) · [离线原型](yomori-remote-web-preview.html) · [前后端分离范围](yomori-frontend-backend-separation-plan.md)

**手机配对后默认只读。** 主控电脑可以为一台设备临时开放指定队列的启停，以及已有任务的顺序和排期状态调整。电脑可接网线，手机可连 Wi-Fi，双方须在同一可互访的专用 IPv4 子网。网页显示当前 WinUI 主窗口所接入工作区的授权数据。共享期间保持主控账户登录、后台在线，主窗口留在设置页。

| 阶段 | 当前源码状态 | 仍需验证 |
| --- | --- | --- |
| W1a 局域网直连 | 选择网络和证书、HTTPS 地址与二维码、一次性配对、桌面审批与撤权 | 两种包各自实启、Web 普通权限、进程互认、真实 TLS 与手机信任、换网与退出回收 |
| W1b 只读查看 | 同源页面、工作区快照、今日安排、可见批次、结构化事件、WSS 快照 | 跨设备隔离、慢连接、锁屏恢复、真机跨日及更新延迟 |
| W2 任务控制 | 启动时双开关、逐设备逐队列授权、启停预检与确认、按原操作回查 | 无害任务真实派发与收尾、并发、断线、换代和撤权时序 |
| W3 有限编排与 PWA | 同一队列内移动、启停排期项、撤销本设备操作、安装清单与图标 | 桌面与网页交替编辑、20 步边界、各平台安装与重新打开 |
| W4 单路观察 | 专项构建可由桌面授权启动。目标会话选窗、Host 核验、逐次审批、独立采集编码、WebRTC 发送与浏览器回执已接入 | 同构建跨账户实帧、默认隐私设置下的手机解码、时延资源、撤权与释放 |
| W5 远程输入 | 观察连接内的输入申请、原单路画面审批、Host 独占、目标窗口消息、停止与本机核验已有源码 | 用无害自建窗口逐项比对真实落点、消息顺序、其他窗口零输入、断线释放和失败冻结 |

**当前限制**　仅限局域网。网页不提供原始脚本日志、截图、归档下载、程序路径修改或代理修复。离线原型使用样例数据。任务、观察和输入分别授权。即使已批准观察，也必须单独申请每次输入。定向 Windows 消息不能模拟系统键鼠，不保证游戏接收。

## 1. 局域网首次连接

1. 打开 `Yomori.exe`，确认已接入目标后台。保存草稿，结束画面和远程 Web 访问，等任务及下载结束。在「设置 → 开发者 → 管理本次后台授权」打开「本次允许远程 Web 只读访问」。需要启停或编排时，再打开「本次允许为远程 Web 设备授予任务操作」。按需勾选本机执行、通道代理和第 6、7 节的专项许可，点「重启并核对授权」。若提示核对可执行程序，勾选所需程序，点「确认选中项并重启」。未勾选的旧权限不会保留。仅接入已有后台不能追加权限，授权本身不会开放 HTTPS 端口。
2. 专项包如需观察，先在通道页把目标通道的单路显存直传画面弹出为独立窗口，确认代理在线并等到出帧，保留该窗口。然后在主窗口打开「设置 → 远程 Web 访问」，点「查找专用网络」，选择网卡、IPv4、端口和匹配该 IP 的 HTTPS 证书。自行创建时只通过可信渠道传送公开签发证书，核对电脑显示的**签发证书 SHA-256** 后再决定是否信任。私钥留在电脑。遇到证书警告时停止配对。
3. 开启「局域网直连」，等监听确认后扫码或输入完整 HTTPS 地址。二维码仅含地址。浏览器输入设备名和六位配对码，在电脑核对两端四位确认码和设备名，勾选可见通道并点「确认只读配对」。不勾选通道只可查看主机状态，本机队列须显式选择。
4. 需操作任务时，在启动本次后台的主窗口中，找到已获准查看目标通道的设备，点「授予任务权限…」。选择 15 分钟、30 分钟或 1 小时，最长到配对截止。按时段和通道选择动作，编排另选任务编号。核对生效规则、范围和有效期后点「确认授权」。网页在「设备与权限」显示可用类别和到期时间。

## 2. 界面与操作目标

| 入口 | 操作与核对要点 |
| --- | --- |
| 总览 | 按可见批次和通道查看进度，区分代理在线和任务运行。打开活动通道详情可预检停止，核对批次与通道再确认。以通道终态判断结果。专项包在符合条件的通道详情中提供「打开只读画面」，有新帧和输入许可后才可申请单次输入。 |
| 今日安排 | 按主机日期展开队列。启动前列出实际任务、等待顺序和保留会话的收尾方式。编排按钮直接提交排期改动，核对保存结果与撤销归属。 |
| 运行记录 | 按批次翻页，按通道和异常筛选已加载的结构化事件。部分可见时不推断整批结果。 |
| 设备与权限 | 核对所连地址、权限和最后同步时间，退出当前设备。批准、重新授权及撤销其他设备只在主控电脑操作。 |

**前台与离线**　任务操作要求页面处于前台、连接有效、权限与快照一致。切到后台或断线时收起操作并取消待确认请求。断线期间只展示已加载的带时间快照，确认配对失效后清屏。恢复时重新核对会话和快照，不排队或重放写操作。

**主屏幕入口**　[StaticSite](../winui3/src/Yomori.Web/StaticSite.cs) 在同源首页注入安装清单，提供独立窗口模式和 192、512 像素图标。浏览器决定是否提供安装。未注册 Service Worker，不支持离线启动。使用图标仍需原 HTTPS 地址、可信证书和有效授权。移除图标不撤销配对。

**原型走查**　切换手机布局，筛选异常，查看通道详情，再模拟只读、断线、确认与回执。生产页面的按钮、字段和权限以[实际客户端](../web/remote-client/src/components/Workspace.vue)与[任务操作](../web/remote-client/src/services/useTaskActions.ts)为准。

## 3. 已接入的进程与授权边界

Host [协议](../winui3/src/Yomori.Contracts/Protocol.cs) 为 `1.78`，本机控制消息上限 1 MiB，每页 50 项。网页通过同源 HTTPS 和 WSS 访问接口。W4 另用选定私网内的 WebRTC 连接传输单向视频。

| 入口 | 职责与约束 |
| --- | --- |
| [管理本次后台授权](../winui3/src/Yomori.App/Views/SettingsPage.Host.cs)与[远程 Web 设置](../winui3/src/Yomori.App/Views/SettingsPage.Lan.cs) | `--allow-web` 允许只读接入。`--allow-web-tasks` 必须与前者同时启用，才开放本机任务管道。[桌面授权记录](../winui3/src/Yomori.App/ViewModels/HostPageModels.Lan.cs)按工作区、Host 进程号和本次启动的 Epoch 复核授予任务、观察和输入的资格。开启局域网直连和逐台审批仍需单独操作。 |
| [Yomori.Lan](../winui3/src/Yomori.Lan/LanEndpoint.cs) | 核实专用网络、网卡、IPv4、前缀与证书。[LanControl](../winui3/src/Yomori.Lan/LanControl.cs) 监视父进程、网络和桌面控制管道，管理配对及任务授权。 |
| [Yomori.Web](../winui3/src/Yomori.Web/Program.cs) | 以普通权限在指定地址提供页面与 API，检查子网、Host、Origin、会话和请求限制。[任务路由](../winui3/src/Yomori.Web/TaskRoutes.cs)只接收固定字段。 |
| [Yomori.WebBridge](../winui3/src/Yomori.WebBridge/BridgeServer.cs) | 与 Host 同完整性级别，核实 Web 身份，按设备裁剪[可见数据](../winui3/src/Yomori.WebBridge/WebProjection.cs)。[任务分发](../winui3/src/Yomori.WebBridge/BridgeTaskDispatcher.cs)重验桌面授予范围、配对、授权代次与 Host 能力。 |
| [Host 入口](../winui3/src/Yomori.Host/Program.cs) | 原 `web-readonly` 角色仍只允许五种[读命令](../winui3/src/Yomori.Host/HostState.cs)。任务通过双端核验的 [web-tasks-v1 管道](../winui3/src/Yomori.Host/WebTaskPipe.cs)处理。Host 在写入锁内核对实际对象，沿用本机任务执行、编排存储和最终结算。网页不能转发通用控制命令或 [MCP](../winui3/src/Yomori.Host/WorkspaceMcp.cs)。 |

## 4. 数据流与失败处理

### W1a / W1b 配对与只读

配对码两分钟内一次有效，错五次失效。待批准申请另有两分钟确认期，重新发码取消待审申请。批准后最长八小时。待审批及未配对设备不能读取工作区。浏览器只能退出当前会话。

[HostClient](../winui3/src/Yomori.Client/HostClient.cs) 合并快照分页，Bridge 再按设备投影。总览直接使用同一快照的今日安排和主机日期。历史与事件先分页再过滤，按原始页大小和 `more` 前进。保留的日志路由只返回空页。[WSS](../winui3/src/Yomori.Web/WorkspaceEvents.cs) 共享工作区变化信号，按授权分别重取快照，慢订阅只保留最新待发快照。重同步、跨日和恢复前台后需重新核对数据。同机双端复验同时要求慢端重同步、Host 日期顺次跨日后两端重放旧帧仍保持新日期，以及单端撤权三条成功标记。Action 只接受各一条匹配结果，日期和序号按输出解析。

### W2 启动、停止与回查

| 步骤 | 实际接口与校验 |
| --- | --- |
| 获取权限 | `GET /api/v1/permissions` 只返回当前会话获准范围。只有配对时没有任务操作。重新授权会替换整份范围，旧确认和回查编号不能转用。 |
| 启动 | `POST /api/v1/preflight` → `POST /api/v1/starts`。必填 `channel`，显式 `null` 表示整个时段，`""` 表示本机。Host 按当天完整时段检查全部实际启用队列，少一项许可即拒绝整次启动。确认前重验日期、修订、配置版本、Epoch、计划摘要和任务顺序，派发前核实实际工作与授权仍一致。 |
| 停止 | `POST /api/v1/runs/{batch}/channels/{key}/stop/preflight` → `POST /api/v1/runs/{batch}/channels/{key}/stop`。限本次 Host 经 Web 启动、仍有原绑定的活动批次，且指定通道仍在运行。检查原批次、时段、启动操作和通道。无整批停止或回退到最新批次。 |
| 回查 | `GET /api/v1/operations/{operation}` 仅在同设备、同代授权下回查已确认的启停操作。启动按原操作和历史核实，停止只查原批次的原通道。`stopRequested` 仅表示已请求，`unknown` 不代表未执行。结果不明时点「回查原操作」，无法回查时核对电脑上的记录，不重发。 |

[Host 预检](../winui3/src/Yomori.Host/HostState.WebPreflight.cs)仅允许已授权、直接等待进程退出的普通脚本及有限等待。每队列至少一个有效脚本，结束保留会话。拒绝额外收尾、回放、带参启动、路径覆盖、启用的子任务、外部日志、卡顿检查和超时处理等。代理队列还须就绪且未开启异常截图。自动退出、维护或占用可能阻止操作。具体条件及请求样例见[后端说明](yomori-remote-web-backend.md)。

[确认记录](../winui3/src/Yomori.WebBridge/WebTaskOperations.cs)最长有效 60 秒，且不超过授权和会话截止。先记录操作编号再派发，相同意图的并发确认最多派发一次。确认和回查索引保存在 Bridge 内存中，不能作为持久的任务历史。

### W3 编排与撤销

`POST /api/v1/arrangement` 只允许 `move`、`toggle`、`undo`。桌面按今日生效规则、时段、通道和任务编号单独批准。启动授权针对队列，编排授权针对该队列中获准编号的所有排期项。网页只交换相邻项，Host 检查整个移动区间，禁止跨等待、未获准项或通道。切换启用状态只改对应排期项。变更直接写入当前规则，可能影响以后同一规则的日期。

[编排检查](../winui3/src/Yomori.Host/HostState.WebArrangement.cs)在锁内重验日期、规则、修订、配置、位置和归属。网页只能撤销同设备同代授权在共用 20 步记录栈顶的原操作，且仍须有原动作和撤销权限。刷新或断线可能丢失页面内的撤销入口。冲突时重新读取安排，回执不明时对照电脑核实，不能用启停回查接口查询编排。

### 撤权、关闭与回退

撤销任务权限或等它到期，保留有效配对，单独管理观察和输入。撤销访问或网页退出会使该设备的配对和任务授权一起失效，并触发关联输入停止及观察释放。页面离线时无法及时得知撤权，恢复后应先复查会话。已受理任务由 Host 继续结算，已保存的编排保留。

**[结束整次共享](yomori-remote-web-backend.md#共享何时结束)。** 在设置页内切换分类不会关闭直连。关闭「局域网直连」、离开设置页使其卸载，或选择「仅退出界面」，都会断开所有设备。后台断开或换代、所选网络失效、桌面控制管道失联也会结束共享。核对原监听、订阅和 Web、Bridge 进程已回收。再次开启后须重新配对和授权。最小化到托盘不能用来确认共享已停止。

需关闭 Host 任务管道时，先结束画面并关闭直连，等后台空闲后重新进入「管理本次后台授权」，按需重选其余权限，保持 Web 任务操作关闭，点「重启并核对授权」。要同时停止后台和界面，从「后台状态与退出选项」选择「退出全部…」并核对后台已退出。若需回退整包，按[工作区指南](yomori-host-workspace-guide.md)区分绿色版整目录切回和安装版辅助降级，核对前后版本、文件清单和最新用户数据，不合并两版目录。

## 5. 分期验收

**r5 离线核验仅覆盖两份固定副本。** 两版独立构建，构建后复核确认 源文件清单的 1,942 项全部一致，依赖记录也一致。封存时现场工作树与快照相差 30 项（新增 10 项、修改 20 项），现场一致性检查未通过。以下结果不覆盖最新工作树、云端构建、安装、升级、回退或发布。

**逐包核验通过。** 四个文件的版本、大小和 SHA-256 均与各自归档相符。绿色包逐文件对照清单，安装程序仅离线解压固实流，对照同版绿色包和 6 个额外界面工具文件，未运行安装程序。

| 版本 | 产物 | 字节数 | 核验文件数 | SHA-256 |
| --- | --- | ---: | ---: | --- |
| 普通版 `2.6.6-dev.local.9` | ZIP | 225,461,793 | 488 | `df182a9f7b70e904131cb731528ca97550753c1ae7a418f9e31c024824baeedf` |
| 普通版 `2.6.6-dev.local.9` | 安装 EXE | 71,453,858 | 494 | `7686abee11ac830e08476e46481e5b0e3b80de3739f7ac5dfb2b04be3402b0bd` |
| 专项版 `2.6.6-dev.w45.5` | ZIP | 246,673,460 | 499 | `9e73091352a361a8b77f619b8e01254e8c1bcbaf24b140e35b27d66d6dedb26e` |
| 专项版 `2.6.6-dev.w45.5` | 安装 EXE | 77,954,457 | 505 | `8f68b83ccc3af40c7602d1499cac8ce173a0fa7fb53fedd0caffaa342ec3b377` |

**双包静态交叉比对通过。** 488 个共有文件中，459 个逐字节一致，另 29 个通过版本和构建差异检查。两份 `Yomori.pri` 均为 1,547,800 字节，原始字节完全一致。普通版没有独有文件或专项媒体载荷，专项版多 11 个文件，含采集依赖和 Pion。选窗、观察与输入仍需显式授权。

**r5 离线浏览器回归通过。** 两版 ZIP 的首页、脚本、样式以及 Web 程序内嵌的 PWA 清单和图标逐字节一致。Chromium 141 对每包各通过 2 个只读场景（手机和桌面视口）、5 个生命周期场景及 PWA 清单解析和图标解码。每包均拦截 5 个反例（外部摘要不符、缺样式、脚本损坏、缺清单、图标损坏），意外写入均为 0 次。

两版已授权页后退时均从历史记录**重新加载文档**，仅首次访问离线的两种返回场景命中前进后退缓存（BFCache）。返回后先清除旧工作区并复查会话，仍获授权才恢复数据，已撤权则回到配对页。后退和 WSS 重连均未重发编排、预检或启动请求。清单链接按归档源码在内存中插入，HTTPS、WSS、授权和任务响应由 Playwright 模拟。未启动生产服务，真实 TLS、手机、系统安装与任务派发仍待验证。

**固定 r5 的跨日检查、启动探针和 NTFS 隔离联验全集均通过。** 原始 Host 与 WebBridge 两轮各通过 141 项基础检查和 21 项跨日检查，启动探针的 5 次观测均通过。此前在 exFAT 上的两次联验都在首轮启动只读 Host 时中止，第二次诊断确认 `MigrationConflict`。迁移检查需要 NTFS 才能核验目录归属。改用 NTFS 后，`WebBridgeChecks` 全集连续两轮各通过 469 项（含 159 项预检）。每轮均确认一次性批准已消费，退出后活动子进程和残留工作区均为 0。独立 `Verify` 复核通过。结果仅适用于固定副本的隔离合成环境，未做真机验收，未签发 `live READY`。

**历史记录。** `REJECT` 仅指旧版 `2.6.6-dev.local.8` 与 `2.6.6-dev.w45.4` 的原始字节交叉比对。两版基于相同的 1,659 个源文件和依赖记录，未含并行的桌面迁移改动。当时与工作树相差 128 个文件，其中 119 个为生产文件。逐包核验及离线网页回归通过，但打包前 `Yomori.pri` 已有 689,583 个字节不同。310 个路径下的 18,068 个候选值及其限定符、优先级、默认分值和顺序一致，225 个资源和 14 个子树的数字索引以及架构校验值不同。不得跨版沿用数字索引或混用组件。更早的 `local.7`、`w45.3` 也检查过缺样式和脚本损坏，这两项在 r5 已重新验证。

**既有联调记录不计入 r5。** [内存 TestServer 联调](yomori-remote-web-backend.md#验证入口与证据边界)用模拟 Host 检查授权启停、编排和 PWA 可安装性。[W2 和 W3 同页联调](yomori-remote-web-backend.md#w2-和-w3-同页任务联调)已通过两轮。真实 Chromium 页面在不刷新时切换权限，完成相邻移动、停用、连续两次撤销及单队列启动、原通道停止。确认中授权到期或被撤回，弹窗关闭并保留只读。启停回执丢失后回查原操作，编排回执丢失后核对刷新结果，均无自动重发。真实任务派发与结算仍待验收。

**仍待验收。** 按[同版本局域网真机验收](yomori-host-workspace-guide.md#同版本局域网真机验收)逐包记录下表结果。注明包类型、版本、来源与哈希、对应提交和可核实的 Actions 运行、设备及浏览器版本、实际现象和未测项。记录中不含真实地址、账户、配对材料或任务参数。

| 阶段 | 操作和通过条件 |
| --- | --- |
| W0 · 离线原型 | 走查手机、桌面、详情、权限、断线与确认。没有真实请求、任务和存储写入。 |
| W1a · 局域网直连 | 默认无监听。断开外网，保留有线电脑和 Wi-Fi 手机的局域网。测试扫码、手输地址、证书信任、拒绝、错码、到期和浏览器退出。非选定子网、证书不符、组件版本不符不能访问。在设置页内切换分类应保留共享。分别测试关闭直连、离开设置页、换网、后台断开或换代、仅退出界面，核对原监听、进程和旧会话。 |
| W1b · 只读 | [WebDualBrowserChecks](yomori-remote-web-backend.md#同机浏览器联调) 已通过通道和分页隔离、慢端重新同步、Host 跨日后两端旧帧忽略、单端撤权后另一端继续更新。W1b 交接复验的三轮同机前台 P95 分别为 iris / pine 718 / 721、737 / 739、841 / 844 毫秒。仍须用两台设备分别授权不同通道，核对总览、今日安排、超过 50 项的批次与事件，复测真机跨日、重启、锁屏恢复和慢连接。真机前台更新目标仍为 P95 ≤ 3 秒。 |
| W1c · 可选异地访问 | 尚未接入。以后单独评审私有组网和网络范围，不影响局域网验收。当前手机切到蜂窝网络应断开，不转到公网。 |
| W2 · 任务控制 | 使用无害任务。依次验证仅配对、只给停止、部分队列和全授权。检查整段被拒时零派发，重复确认仅启动一次，过期、撤权、跨日和旧批次不能复用确认。核对单通道停止、其他通道继续、超时回查与最终记录。 |
| W3 · 有限编排 | 只改授权队列中的目标排期项，核对桌面同步及重新加载。测试重复编号、禁用项、等待、越界、桌面并发改动和第 21 步淘汰。另一设备、旧授权和已不在栈顶的操作不能撤销。 |
| W3 · PWA | Windows 浏览器、Android Chrome 和 iOS Safari 分别记录是否提供安装或添加入口。核对图标、启动地址、配对状态、锁屏与断网恢复、撤权后重开，确认离线无写入、恢复无重发。 |
| W4 · 单路观察 | 按第 6 节单独评审实帧、时延、资源与撤权。现有设备和任务权限不提供像素。 |
| W5 · 远程输入 | 按第 7 节分别验证目标代次、独占、断线抬键和 DPI 落点。普通包保持关闭，专项测试仍须逐次批准。 |

[后端说明](yomori-remote-web-backend.md)列出[远程 Web 检查](../.github/actions/remote-web-checks/action.yml)和隔离测试命令。交付时另核实[分离验证](../.github/workflows/verify-host-split.yml)、[HostSplitChecks](../winui3/tests/HostSplitChecks/) 与[整包验证](../.github/workflows/verify-host-package.yml)的实际覆盖。隔离检查不替代以上设备验收。

**S9 仍受阻。** [交付前检查](yomori-host-workspace-guide.md#交付前检查与旧入口保留条件)中，普通版独立后端通过默认检查。专项版须显式指定外部构建清单和独立可信的固定摘要，本版通过并报告 `picker=verified`。两版加 `--require-acceptance` 均返回 2，分离计划第 15 节六项仍待验。保留旧入口，实际部署的外置载荷和真实运行另验。

## 6. W4 单路观察的实现与验收

**普通包默认关闭。** 电脑上有人看画面或后台已开启静止提醒，均不授权向浏览器发送像素。专项包的构建选项只让对应功能进入验证流程。验收还需覆盖同一套件中的启动、目标选择、传帧、浏览器实际像素及资源回收。

### 6.1 现有租约分别保护什么

| 本机入口 | 已核实的约束 | 对 Web 的影响 |
| --- | --- | --- |
| [SurfaceControl、GpuForViewer](../winui3/src/Yomori.Host/HostState.Graphics.cs) 与 [GraphicsSession.Mount、Owns、Expire](../winui3/src/Yomori.Infrastructure.Windows/GraphicsSession.cs) | 用通道和图形实例定位，同一实例的查看窗口归属同一客户端进程。主窗口和观察窗口各自续租，满 6 秒未续即过期。只有主窗口的有效租约能通过 `Owns`。额外的 `observer` 只适用于 `embedded`、`mstscax_capture`。直传另核对 GPU 订阅租约、绑定和适配器，旧发布器退出未确认时限制重新订阅 | 不能拿网页连接充当本机查看窗口，也不能代续租、抢占、关闭或借用现有 GPU 订阅 |
| [surface-observe、TickSurfaces](../winui3/src/Yomori.Host/HostState.Graphics.cs) 与 [BackgroundPictureMonitor](../winui3/src/Yomori.Shared.Windows/BackgroundPictureMonitor.cs) | 内嵌画面另发观察编号，Host 按配置版本、连接状态和当前任务续期，用于静止提醒和已配置的任务检查 | 观察编号、静止证据和任务进度均不得兑换媒体权限。撤销网页访问不改变本机提醒 |
| [InspectSkyAsync、ExpireSkyReview](../winui3/src/Yomori.Host/HostState.Sky.cs) → [OpenLocalLiveAsync、VideoStatusAsync](../winui3/src/Yomori.Host/HostState.VideoPipe.cs) | 本机实时预览要求前台直传窗口、独立代理会话、目标代次、查看租约和 GPU 绑定。确认前有效 30 秒，本机批准后最长 5 分钟，[联络](../winui3/src/Yomori.Host/HostState.LiveControl.cs)中断达 15 秒即失效。打开期间会释放 Host 锁，回来后重验原审批和目标。关闭后须等待释放完成，结果不明不能重开 | 本机确认、预览、视频和控制模式均绑定原调用方，不能把网页设备加为第二个读端。更不能把这些时限直接用作远程按键的失联保护 |
| [VideoPipe.LocalReader、Status](../winui3/src/Yomori.Infrastructure.Windows/WorkspaceAgent.VideoPipe.cs) 与 [LocalFramePipe](../winui3/src/Yomori.App/Services/LocalFramePipe.cs) | 本机管道复核读进程、创建时间、Windows 用户与会话。`LocalReader()` 返回本机连接材料，`Status()` 在读端接入前也包含管道密钥 | 禁止透传状态、`Reply` 或 `SkyLivePipe`。管道名、密钥、纹理句柄、窗口引用及本机授权编号不得进入网页响应、信令、网址、缓存或日志 |

**现行隔离位置**　[只读角色](../winui3/src/Yomori.Host/HostState.cs)在快捷分支前按完整命令放行 `health`、`snapshot`、`changes`、`history`、`activity`。Host 原始快照仍含本机画面及权限标志。[Bridge](../winui3/src/Yomori.WebBridge/HostReadBridge.cs)用[网页投影](../winui3/src/Yomori.WebBridge/WebProjection.cs)按设备裁剪，变化只通知刷新。[网页推送](../winui3/src/Yomori.Web/WorkspaceEvents.cs)只发文本快照，收到客户端数据帧即关闭。配对 Cookie 仅用于设备会话。

### 6.2 单窗口观察如何启用

| 环节 | 当前实现 | 未满足时的行为 |
| --- | --- | --- |
| 构建与桌面启动 | [App](../winui3/src/Yomori.App/Yomori.App.csproj)与 [Bridge](../winui3/src/Yomori.WebBridge/Yomori.WebBridge.csproj) 的 `YomoriWebObservationVerified`、`YomoriWebInputVerified` 均默认关闭。W4 另需 `YomoriBuildWebMedia=true` 和配套的采集、编码组件。W5 依赖 W4。[LanLaunchGrant.Capture](../winui3/src/Yomori.App/Services/LanMediaHost.cs)按本次启动的工作区、Host PID、Epoch 和所选权限记录授权范围 | 普通包隐藏观察和输入选项。接入已有后台不能追加许可。仅有文件或参数不能打开页面入口 |
| Host 权限 | 在授权对话框中打开 Web 只读、「连接并查看画面」和「本次允许 Web 单窗口观察」。[启动参数](../winui3/src/Yomori.App/ViewModels/HostSession.Launch.cs)为 `--allow-web`、`--allow-graphics`、`--allow-web-observation`。实际观察另选「启用通道代理」（`--allow-agent`）以核对[独立会话身份](../winui3/src/Yomori.Host/HostState.WebObservation.cs) | [Host](../winui3/src/Yomori.Host/Program.cs)拒绝缺少只读或图形许可的组合。缺代理时即使有观察管道，桌面也不提供观察申请 |
| 组件与设备 | [Bridge](../winui3/src/Yomori.WebBridge/ObservationComposition.cs)检查构建条件、目标帧源、发送端和 Host，绑定本机审批。[Web](../winui3/src/Yomori.Web/Program.cs)收到 `--observation` 提示后还需独立握手，才映射 `WSS /api/v1/observation`。[网页](../web/remote-client/src/components/Workspace.vue)同时核对设备、全局和通道能力 | 未就绪、关闭申请、设备未配对、通道不可见、未启用或离线时不提供相应申请。空通道和本机队列不提供画面。按钮只表示可申请 |
| 目标会话 | 直连就绪后，在「如何在目标账户选择窗口」的「本机单路画面」选中已弹出的 `direct_gpu` 通道，核对后台进程，点[「复制选窗参数」](../winui3/src/Yomori.App/Views/SettingsPage.Lan.Observation.cs)。在同机另一账户的独立会话使用这些参数运行同路径的 [Host 选窗器](../winui3/src/Yomori.Host/WebWindowSelector.cs)，双方核对高完整性级别。拖选并确认单个窗口，保持选窗器打开 | 不能用网页参数、同名窗口、其他会话或现有 GPU 纹理代替。目标身份、几何、画面绑定或代理代次改变后重新选择 |
| 逐次审批 | 主控打开「本次允许已配对设备申请观察一个窗口」。网页点「打开只读画面」，主控在「网页单窗口观察」窗口核对设备、通道、目标窗口和倒计时，点「仅允许这一次」 | 关闭审批窗拒绝申请或停止当前观察。只读、任务和输入权限不能替代观察审批 |

浏览器需支持 H.264 接收、已选 ICE 地址对核对和视频帧回调。仅有 mDNS 名称时，不能把 `.local` 当作私网地址。生产源码另有[浏览器确认](../web/remote-client/src/observation/masked.ts)、[同一观察连接](../winui3/src/Yomori.Web/ObservationRoutes.cs)及 [Pion](../winui3/src/Yomori.WebMedia/pion/masked.go)的 peer-reflexive（对端反射候选）核验流程。双方核对本次连接和实际 UDP 端口后才可发送媒体，失败时停止画面。

**物理接口独立试验未通过。** 仓库的[对端反射候选试验入口](../winui3/tests/WebMediaChecks/peer-reflexive/check.py)调用[地址筛选函数](../winui3/tests/WebMediaChecks/check_browser.py)，要求所有已启用的物理网卡合计恰好有一个合格的首选私网 IPv4。若有两个合格地址，脚本会在五个场景开始前退出，不会自动择优。本次使用仓库外的独立试验副本，按默认路由跃点数与接口跃点数之和，选取唯一最优的活动物理接口。同机 Chromium 141 保留默认隐私设置，测试拦截 HTTPS/WSS。默认连接、错误指纹、错误端口、确认前撤权四项均在 `prflx/host` 地址核验时因无法核实本地地址而提前结束，媒体为零，四项均记失败。只有错误 ICE 代次一项通过，确认无媒体、发送进程停止且页面清空。其他接口或夹具的成功结果不能替代本次检查，见[后端证据范围](yomori-remote-web-backend.md)。

### 6.3 观察会话和实帧验收

[后端说明](yomori-remote-web-backend.md)列出选窗、控制和帧管道、采集时钟、编码及发送的接口与验证入口。以下约束需要在同一套程序和真实目标上一起验证。

1. **逐次确认**　[观察租约](../winui3/src/Yomori.Lan/WebObservationLease.cs)和[观察会话](../winui3/src/Yomori.Lan/WebObservationSession.cs)将一路观察绑定到工作区、Epoch、配对设备、连接、可见通道和目标代次。申请至生成 offer 最长 30 秒，应答及连接确认最长 10 秒，观察最长 5 分钟。拒绝、超时、撤权、换窗或代次变化后不得沿用审批。
2. **单独传输**　目标会话内的可信组件核验原窗口归属和生命周期，提供独立纹理。禁止从主控桌面打开远端窗口句柄或借用已有 GPU 订阅。`Yomori.Web.exe` 在选定 TCP 端口提供 HTTPS 和同源 WSS 信令。`Yomori.WebMedia.Pion.exe` 另在所选 IPv4 绑定动态 UDP 端口，通过 WebRTC 单向发送 H.264 视频，不开放音频、数据通道、外部中继或原始帧下载。分别核对网页连接和媒体收发。无独立帧源、目标不唯一或协商失败时回到状态页。
3. **撤销和回退**　打开前后、发帧前及续期时复核授权。桌面停止、设备退出、断线、换网、过期、目标变化或任一服务退出即停止出帧，丢弃缓冲、关闭连接并核对 UDP 端点回收，释放编码器及专用帧源。关闭观察申请时也关闭输入申请。若有关联输入，按第 7 节停止并核实释放。迟到的打开结果只能释放。释放未确认时禁止新订阅，显示待核实，保留原本机画面和任务。
4. **验收证据**　用同分辨率、负载和预热时间的无害动态测试窗口，对照源帧序号、实时时钟与浏览器实际解码像素。记录首帧耗时、端到端延迟 P50/P95、有效帧率、丢帧、网络带宽、编码负载和进程专用显存、共享 GPU 内存。验证慢连接不积压，撤权后无新帧，退出后资源回到基线。另测打开中撤权、切换窗口、重连及第二台设备竞争。没有这些实测记录时保持关闭。

**同机配对联调已通过。** [WebPairedBrowserChecks](yomori-remote-web-backend.md#同机浏览器联调) 从生产网页配对，首次拒绝后无媒体，再次申请获批后完成端口确认。Chromium 呈现的 16 帧合成画面均匹配像素和回执，撤权后清屏。早到回执须核对本次实际发包和网页服务收到回执的先后顺序。该检查使用内存 TestServer 和模拟目标，不覆盖真实 HTTPS 证书、桌面选窗或手机。

**同机合成帧龄对照。** 另用 [WebPairedBrowserChecks](../winui3/tests/WebPairedBrowserChecks/DesktopChecks.cs) 对基线和候选各完成一次有效运行。只统计已确认回执对应的合成帧，从采集时间戳算到测试端查询确认帧的时刻（`captureToQueryMs`），P95 按最近秩计算。

| 组别 | 像素匹配且回执已确认 | P50 | P95 | 最大帧龄 |
| --- | --- | --- | --- | --- |
| 基线 | 15 帧 | 201 毫秒 | 264 毫秒 | 264 毫秒 |
| 候选 | 33 帧 | 31 毫秒 | 46 毫秒 | 67 毫秒 |

两组的首页、脚本、样式均与 `2.6.6-dev.w45.4` 绿色 ZIP 的文件哈希相符，只有候选组实际使用的 `Yomori.WebMedia.Pion.exe` 与该包一致。两组查询时帧龄均小于 350 毫秒。样本只覆盖同机合成画面，未运行完整套件或执行 W5 输入，不能据此推断手机端到端时延、跨账户实帧性能或稳定收益。

**同机停读回归已通过。** WGC 在读端暂停时持续更新待取帧。自建图案窗复测中，默认隐私和显式 IPv4 的 Chromium 恢复首帧均从旧版的图案 70 变为最新的 73，随后依次显示 74 至 77。默认隐私模式预热时少一次呈现回调和回执，两组稳态各 60 帧齐全。测试每次常规重画后主动等待 80 毫秒。详见[停读回归与性能](yomori-remote-web-backend.md#w4-停读回归与性能)。跨账户选窗、手机、受限网络和整包撤权仍须另验。

## 7. W5 远程输入的实现与验收

**依赖正在观察的原窗口。** 专项包通过同一条观察 WSS 接收受限输入消息。网页不能提供 HWND、进程、账户、代理地址或任意本机命令。输入申请和每步操作均须引用这条连接已确认的近期视频帧。

### 7.1 对照本机输入链路

- 本机手动输入需另授「允许申请手动输入」。点击[单路画面的锁按钮](../winui3/src/Yomori.App/Views/RdpSurfaceCell.xaml.cs)后，[MstscaxCaptureView.ToggleControlAsync](../winui3/src/Yomori.App/Views/MstscaxCaptureView.xaml.cs)核对前台焦点、画面归属和首帧，再经 [WorkspaceTile.ClaimAsync](../winui3/src/Yomori.App/Views/WorkspaceTile.cs) 申请控制。多画面点锁只弹出单路窗口，须在单路窗口另行申请。[ManualAsync](../winui3/src/Yomori.Host/HostState.Input.cs) 在 Host 锁内核对 Epoch、操作编号、输入开关、进程、通道、实例、主查看租约、配置版本及目标输入锁。[ManualInput.Current](../winui3/src/Yomori.Infrastructure.Windows/ManualInput.cs) 要求窗口属于该进程且当前在前台，手势签发时间距本机单调时钟不超过 350 毫秒。网页焦点或客户端时间戳无法证明这些条件。
- `InputSurfaceReady` 对 ActiveX 采集要求已登录、已连接且有采集窗口，对内嵌画面要求正在呈现且有采集窗口，对直传要求相同租约和绑定、未退订且流有有效帧。[ManualGrant](../winui3/src/Yomori.Host/ManualGrant.cs) 最长 60 秒，相对移动另验[代理代次](../winui3/src/Yomori.Infrastructure.Windows/WorkspaceAgent.cs)及连续序号。W5 另核对原选窗进程、窗口和代理代次。
- 本机只允许一个手动授权，任务运行、维护、修复、安装占用等会阻止新申请。长按后续消息必须匹配原操作和递增序号。`release-manual` 只清理授权，实际松开由 [GraphicsWorker](../winui3/src/Yomori.Infrastructure.Windows/GraphicsWorker.cs) 和 [HeldGesture](../winui3/src/Yomori.Infrastructure.Windows/HeldGesture.cs) 负责。失焦、续报间隔达 400 毫秒或长按达 6 秒触发收尾，组合键逆序释放。`queued` 仅表示已投递，结果不明时 Host 阻止继续操作。

### 7.2 当前授权和执行顺序

1. **允许申请。** 在同一次后台授权中另开「本次允许 Web 远程输入」。对应的 [Host 启动参数](../winui3/src/Yomori.Host/Program.cs)为 `--allow-web-input`，依赖 W4 和独立会话代理。它与本机 `--allow-input`、任务 `--allow-web-tasks` 分开。Bridge 与 Host 建立独立输入管道后，在就绪前绑定[输入审批](../winui3/src/Yomori.Lan/LanInputApproval.cs)、停止和核验。主控先开放观察申请，再打开「本次允许已配对设备申请远程输入」。已开的只读观察仍须停止并重新打开，不能直接升级。
2. **锁定原目标并确认。** 观察获批后，先把主控的[原单路直传窗口](../winui3/src/Yomori.App/Views/SettingsPage.Lan.Input.cs)放回前台，保持目标会话解锁且原窗口有焦点，再在网页点「申请本次输入」。[输入会话](../winui3/src/Yomori.Lan/WebInputSession.cs)检查原设备、工作区、Epoch、通道、观察编号、连接及帧回执。[Host](../winui3/src/Yomori.Host/HostState.WebInput.cs)重验代理就绪、通道未锁输入、账户和会话无别名冲突，检查原单路显示、查看租约、GPU 绑定、配置版本和前台焦点。Host 先独占操作。主控在原画面内核对设备、通道、窗口和动作，点「仅允许本次输入」。失焦或关闭原画面会取消申请或停止输入。远程输入与任务、回放、本机手动、实时控制、导航等占用互斥。本机接管也须等原输入释放。
3. **只执行本次动作。** [网页](../web/remote-client/src/observation/ObservationVideo.vue)提供左键或右键点击、拖动、限定单键和单次相对移动。鼠标和单键可选 Shift。申请起最多 60 秒，批准前不缓存动作。每步检查原操作、连续序号和已确认的新帧，采集距当前须小于 350 毫秒。拖动续报须在 400 毫秒内，持续时间最长 6 秒，单纯播放新帧不能续按。
4. **核对坐标。** [浏览器](../web/remote-client/src/observation/gesture.ts)按视频实际显示矩形去掉留黑并归一化。[输入租约](../winui3/src/Yomori.Lan/WebInputLease.cs)按完整窗口帧计算物理像素，例如横向为 `round(u × (width − 1))`。[Host](../winui3/src/Yomori.Transport/WebInputHostWire.cs)再减一次客户区偏移。拒绝黑边、非客户区、越界或命中其他窗口的点，不重复乘 DPI。目标端的相对移动只向原客户区发一条移动消息。
5. **投递与停止。** [目标执行器](../winui3/src/Yomori.Host/TargetInputExecutor.cs)复核已发布帧和原目标。[窗口消息](../winui3/src/Yomori.Host/SelectedInputPort.cs)定向送达所选 HWND，不改变系统指针，消息回执不保证游戏接收或业务生效。撤权、失焦、锁屏、超时、失联或目标改变时停止新动作，按尝试按下的逆序只向原目标释放。不对替代窗口补发，不离线重放。
6. **未确认释放。** [Host 协调器](../winui3/src/Yomori.Host/HostState.WebInput.Coordinator.cs)在首次投递前记录操作编号。原操作未确认释放时保留占用，冻结后续输入。操作者先在本机检查原窗口，再从主控发起原目标核验。核验只查释放记录，不能补发松键，也不能证明应用效果。原目标或连接已丢失、核验失败或重启继承未清标记时继续冻结，普通中断确认不能清除。

### 7.3 当前回归和后续验收

| 范围 | 检查方法和通过条件 |
| --- | --- |
| 当前可执行的拒绝测试 | 运行 [WebBridgeChecks](../winui3/tests/WebBridgeChecks/MediaBoundaryChecks.cs)。已批准的模拟设备调用观察、挂载、视频和输入命令时，Bridge 不进入读取回调，Host 在 Web 分支拒绝。五类合法读取各自夹带租约、窗口、手势等字段也须被拒绝。向同一可见通道的合成快照和回执加入观察编号、输入权限、纹理、管道连接材料等，网页投影保持不变 |
| 当前网页接口 | 运行 [WebApiChecks](../winui3/tests/WebApiChecks/RouteChecks.cs) 核对实际 API 路由及方法。[事件检查](../winui3/tests/WebApiChecks/EventsChecks.cs)用已审批设备在内存服务器中接收快照，再发文本或二进制消息，均应以 `InvalidMessageType` 关闭。任务七路由和 WSS 只读接口仍按当前生产注册检查。两组命令见[后端测试入口](yomori-remote-web-backend.md) |
| W4 目标与组合 | [WebObservationHostChecks](../winui3/tests/WebObservationHostChecks/Program.cs)检查 Host 授权与[窗口选择](../winui3/tests/WebObservationHostChecks/SelectionChecks.cs)。[WebObservationPipeChecks](../winui3/tests/WebObservationPipeChecks/Program.cs)和[WebTargetFrameChecks](../winui3/tests/WebTargetFrameChecks/Program.cs)分别核对观察控制和目标会话帧管道。[组合测试](../winui3/tests/WebObservationCompositionChecks/Program.cs)使用替代组件。[LanChecks](../winui3/tests/LanChecks/Program.cs) 的 `--observation-only` 专项只检查本机观察审批 |
| W4 会话、采集与发送 | [WebObservationChecks](../winui3/tests/WebObservationChecks/Program.cs)和[WebObservationSessionChecks](../winui3/tests/WebObservationSessionChecks/Program.cs)检查租约、代次、帧新鲜度和释放。[WebSignalingChecks](../winui3/tests/WebSignalingChecks/Program.cs)检查 WSS、SDP、地址和回执。[WebCaptureChecks](../winui3/tests/WebCaptureChecks/Program.cs)默认使用合成纹理。显式 `--real-window` 使用[自建图案窗](../winui3/tests/WebCaptureChecks/RealWindowChecks.cs)，额外指定可信原生库摘要和解码器才检查真实编码及解码像素。[原生编码](../winui3/tests/WebCaptureEncoderChecks/Program.cs)、[WebMedia 本机发送](../winui3/tests/WebMediaChecks/Program.cs)与[浏览器解码](../winui3/tests/WebMediaChecks/check_browser.py)另验 |
| W5 输入隔离 | [LanChecks 的输入审批专项](../winui3/tests/LanChecks/InputApprovalChecks.cs)可用 `--input-only` 单跑。[WebInputSessionChecks](../winui3/tests/WebInputSessionChecks/Program.cs)检查帧回执、逐次审批、重连与恢复，[WebInputChecks](../winui3/tests/WebInputChecks/Program.cs)检查目标重验、单一占用、序号、坐标、逆序释放和释放失败。均不向真实窗口投递键鼠 |
| W5 跨层隔离 | [WebObservationPipeChecks](../winui3/tests/WebObservationPipeChecks/InputChecks.cs)覆盖观察 WSS 输入消息和回执。[WebInputCompositionChecks](../winui3/tests/WebInputCompositionChecks/Program.cs)覆盖审批、占用及核验。[WebInputHostChecks](../winui3/tests/WebInputHostChecks/Program.cs)覆盖独占、竞态、坐标与重启冻结。[WebTargetInputChecks](../winui3/tests/WebTargetInputChecks/Program.cs)使用虚拟投递端检查原帧、窗口身份和逆序释放。[WebInputEndToEndChecks](../winui3/tests/WebInputEndToEndChecks/Program.cs)用内存 WSS、本机管道和记录替身串联，未获授权或错代次时应零投递 |
| W5 浏览器输入 | [WebInputBrowserChecks](../winui3/tests/WebInputBrowserChecks/check_browser.py) 使用预置配对、画布和虚拟投递端。独立复测常规 4 轮、批准后首帧前插入心跳 2 轮，`clean` 和 `unknown` 均通过。核对快速呈现时的回执节流、审批前手势无效、批准后须有新帧和新手势、点击与拖动、帧过期先停止且迟到帧不触发投递。停止只松开一次，释放不明时保持冻结。该复测未运行候选整包，W5 帧龄仍须小于 350 毫秒 |
| W5 配对后虚拟输入 | [WebPairedBrowserChecks/run.ps1](../winui3/tests/WebPairedBrowserChecks/run.ps1) 默认只读，不加载输入测试宿主。加 `-WithInput` 后，同一 Chromium 页面完成配对、合成视频观察和独立输入审批。批准后须有新帧回执和新手势，虚拟端按下一次，撤销配对后只松开一次，旧事件无重放。两种模式分别确认 35 和 39 帧，详见[同机浏览器联调](yomori-remote-web-backend.md#同机浏览器联调)。这些样本未验证实际选窗、窗口实收消息或手机输入 |
| W5 双窗口检查 | [共享检查](../.github/actions/remote-web-checks/action.yml)仅运行 [WebInputWindowChecks](../winui3/tests/WebInputWindowChecks/check.ps1) 的 `--self-test`，用合成数据检查 96、120、144、192 DPI 和 W4 几何尺寸。未创建窗口或投递输入。[双窗口实测](../winui3/tests/WebInputWindowChecks/README.md)须另验九点落点、逆序释放和另一窗口零误收 |
| 同机专项 | [WebMediaMaskedChecks](../winui3/tests/WebMediaMaskedChecks/Program.cs)用独立接收进程检查隐藏地址和合成媒体。[WebWindowBrowserChecks](../winui3/tests/WebWindowBrowserChecks/check_browser.py)用自建图案窗检查同机采集到浏览器像素、帧回执及停止。另用自建消息记录窗核对实际输入。分别记录是否使用替身、是否确实解码和接收消息。单项通过不代表跨账户整包已验收 |
| 后续真机验收 | 另获授权后仅用自建无害窗口，双设备和两个独立会话分别显示可辨识标记。交叉验证浏览器缩放、横竖屏、黑边、多屏及 Windows 100% / 125% / 150% / 200% DPI。比对客户区四角、中心和边缘的实际像素与收到的窗口消息，另测拒绝标题栏和黑边，检查另一窗口零输入。拖动中关闭浏览器、停止服务、断网、切换前台及重登，现场核对原目标键态、释放回执和恢复后的只读状态 |

W4 配对联调核对设备授权与观察连接，自建图案窗专项核对采集到浏览器的像素。W5 执行验收另查原窗口实收消息、落点、抬键和其他窗口零输入。任一关键条件无法证明时关闭相应能力。
