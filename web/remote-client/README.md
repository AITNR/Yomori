# Yomori 远程 Web 前端

Vue 3、TypeScript 和 Vite 实现的局域网客户端。正式页面由同一台 Yomori.Web 提供 HTML、JS、CSS、HTTPS API 和 WSS。页面不依赖外部 CDN，也不接受通过环境变量、网址参数或输入框指定其他 API 主机。

## 配对与查看

1. 在主控电脑的独立工作区开启远程 Web 访问。用系统相机扫描电脑上的二维码，或在浏览器输入电脑显示的完整 HTTPS 地址。二维码仅含地址。若出现证书警告，先回到主控核对地址与证书信任。
2. 在浏览器填写设备名称和主控生成的六位一次性配对码。两端核对四位确认码，再在主控选择可见通道并批准。刷新待批页面可以继续等待，确认码不会在浏览器持久化。未完成核对时请取消并重新配对。
3. 进入总览后可以查看主控地址、同步时间、批次内可见通道的状态、今日安排、运行记录和设备权限。设备名和主机别名没有随已批准的会话返回，页面以当前浏览器和同源地址标识连接。
4. 在「设备与权限」退出此设备。页面立即清空数据，等待主控确认；若无法完成，页面只提供重试退出的入口，也可以在主控撤权。退出不会停止主控任务。

## 数据边界

| 场景 | 契约和显示规则 |
| --- | --- |
| 会话 | 先 GET /api/v1/status。未批准前不请求受保护内容。仅配对兑换和本设备退出会 POST，路由为 /api/v1/pairing/exchange 和 /api/v1/session/revoke。Cookie 由服务端设置，浏览器自动携带，代码不读取 Cookie。 |
| 总览与今日安排 | GET /api/v1/overview 一次返回主机日期、时段、队列、通道及运行信息。时段按主机当地时间显示，事件和同步时间按浏览器所在时区显示。按 queues 保留每条通道的任务顺序、重复项和等待。旧版多通道时段无法分清归属时只列时段汇总。空字符串表示本机队列，空授权不会产生本机通道。 |
| 通道与任务 | 按批次可见通道的明确结果统计完成数。代理在线与批次状态分别展示。任务结果只看结构化事件，不根据日历任务数量、通道终态或上一批次估算。 |
| 历史与事件 | GET /api/v1/runs 和 GET /api/v1/runs/{batch}/events。主机每页 50 项，按授权过滤后可能为空。只要 more 仍为真，仍可按原始页大小推进 offset。通道和异常筛选应用于已加载事件。页面不请求原始脚本日志。 |
| 推送与恢复 | WSS /api/v1/events 投递已授权的完整快照。同一 epoch 下跳过旧序号，接收合并更新。主机代次变化、显式 resync、断线重连和前台恢复会先重新核验授权再加载总览。断线保留带时间的快照，确认授权失效后清空视图、停订并丢弃迟到响应。 |

配对码与确认码仅在当前步骤使用，不写入网址、日志或浏览器持久存储。任务权限、画面查看和输入申请分别核对。

## 画面和单次输入

设备和在线通道均明确开放查看时，才可申请这一路画面。默认仅查看。设备状态和已启用通道还需分别声明 `capabilities.input.enabled` 为布尔值 `true`，且画面已经呈现，页面才提供单次输入申请。主控未实现下列消息时须保持关闭。前端测试使用隔离端点，不能证明真实输入或目标释放已验收。

同一次查看只用一条 `/api/v1/observation` 连接。每条消息都有 `type` 字段，表中列出其余全部字段。

| 方向 | 消息类型 | 字段及要求 |
| --- | --- | --- |
| 页面到主控 | inputRequest | rtpTimestamp、mode、key、shift。mode 为 left、right、key 或 relative。非按键模式 key 为 0，相对移动禁用 Shift。 |
| 主控到页面 | inputApproved 或 inputDenied | 仅批准时带 operation，使用非空、带连字符的 Guid。 |
| 页面到主控 | inputAction | operation、sequence、rtpTimestamp、action、x、y。序号从 1 连续递增。tap、begin、update、end 使用内容归一化坐标，按键坐标均为 0。relative 使用整数增量。 |
| 主控到页面 | inputResult | operation、sequence、ok。一次只等待一个动作回执。 |
| 页面到主控 | inputStop | 无其他字段。适用于取消申请、失焦、手势中断或主动停止。 |
| 主控到页面 | inputStopped | released 为布尔值。每次申请以此消息结束，拒绝或动作结束也要等待该回执。 |

申请和每个动作分别消费本连接上已呈现且已发送 frame 回执的不同 uint32 RTP 时间戳。主控仍须核验帧龄及原目标。审批期间心跳和回执继续，操作不排队。批准后需新画面和新手势。静止拖动仅在原指针仍按下且被捕获、页面聚焦、上一动作已回执时用新帧续报。停止结果不明时本页冻结输入，重新打开抽屉和会话重连均不解除。主控须跨页面强制冻结，直到本机核实释放。

## 开发和验证

推荐使用 Node.js 24 LTS 和 npm。在本目录执行以下命令，生产构建会先做 TypeScript 类型检查。

~~~powershell
npm.cmd ci
npm.cmd audit --omit=dev
npm.cmd audit
npm.cmd test
npm.cmd run build
py -3.13 -B ../../winui3/tests/check_remote_web_browser.py
py -3.13 -X utf8 -B src/observation/check_browser.py
~~~

构建结果位于 dist，正式页面通过 Yomori.Web 加载。浏览器回归使用已安装 Playwright 和 Chromium，在隔离的合成同源 HTTPS/WSS 环境运行，覆盖手机和桌面两种视口。真实网络、证书信任、主控审批和手机休眠唤醒仍需在局域网现场验收。

画面专项另需 Windows、PowerShell 7、Edge 和本机私网地址。默认 Chromium 仅提供 mDNS 地址时应停止查看。同机 IPv4 专项使用合成视频、拦截的信令与合成页面事件，核对解码、帧回执、单次审批、停止和冻结，不连接真实输入端。

本地样例只在显式开启的 Vite 开发服务器中使用。下面两行在当前 PowerShell 进程内生效，停止开发服务器后可以移除该环境变量。

~~~powershell
$env:VITE_REMOTE_DEMO = 'true'
npm.cmd run dev
Remove-Item Env:VITE_REMOTE_DEMO
~~~

正式构建始终排除样例、模拟操作和演示入口，即使环境中保留了该变量。默认的 HTTP 开发地址仅显示 HTTPS 提示，不能用于提交真实配对码。
