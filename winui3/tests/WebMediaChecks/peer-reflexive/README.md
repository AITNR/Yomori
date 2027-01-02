# 默认 Chromium 隐私设置下的单视频隔离验证

同机验证通过。浏览器收集到两个 mDNS UDP host 端口时，发送端可从本次 ICE 的入站检查中确认一个实际端点，双方再用选中对和 DTLS 证书交叉核验。**生产默认路径继续关闭这项兼容能力**。本目录没有注册业务路由、启动 Bridge、修改打包或提供输入权限。

## 复现与范围

在允许本地专项编译的环境，从仓库根执行 `py -3.13 -X utf8 -B winui3/tests/WebMediaChecks/peer-reflexive/check.py`。需要 Windows、PowerShell 7、一个已启用且有唯一首选私网 IPv4 的物理网卡、已缓存生产模块的 Go 1.26、现有前端依赖、Python Playwright 和完整 Chromium。测试仅枚举本机接口，不访问网关或枚举其他设备。条件不满足时关闭，不轮询其他接口寻找可用目标。

- [build.py](build.py) 每次创建独立的 `obj/<时间戳>/`。只在副本上接入收包过滤器、追加无候选答复校验、限定远端类型。生产 Go 模块版本、H.264 分片与真实 RTP 回执逻辑保持原样。Go 禁用依赖下载，结果在 `tests.log`。
- [check.py](check.py) 对测试版接收器执行 TypeScript 严格检查，用 Vite 加载原有 [Vue 组件](../../../../web/remote-client/src/observation/ObservationVideo.vue)和 [W4 入口](../../../../web/remote-client/src/observation/browser.ts)。仅在测试构建中替换 [receiver.ts](../../../../web/remote-client/src/observation/receiver.ts) 的协商与选中对检查，保留播放、回执、超时和清屏。使用生产 CSP、临时浏览器上下文和默认 WebRTC 隐私设置，禁止摄像头与输入。所有 HTTPS 和 WSS 请求在 Playwright 终止，结果在 `result.log`。
- [main.go](main.go) 仅经匿名管道接收本机夹具选定的私网 IP、答复、确认和控制指令。两端地址相同，只读上级目录的黑色与亮色合成 H.264 样本。网页不能提供目标 IP。测试用夹具注入的 IP 代替已认证 HTTPS 对端，尚未验证真实登录、TLS、桌面审批、跨设备网络、真实窗口和生产组合。

## 首帧之前如何排除歧义

1. 一次审批只对应一个发送进程、一个绑定到选定私网 IPv4 的 UDP4 套接字、一个 PeerConnection 和一组新 ICE 凭据。严格校验原始 offer 的单一 host 地址。页面取 `createAnswer()` 的原始无候选内容，等待收集结束，再检查与本地描述的 ICE 凭据、指纹一致。仅在页面内对掩码类型与端口作比较，不查询名称、不发送主机名或候选列表。无 STUN 服务器、TURN 或候选追加。
2. [gate.go](gate.go) 在 Pion UDP mux 之前检查来源。只接受 HTTPS 同一 IP 的 Binding Request，要求当前双方 ufrag、受控角色、优先级、完整性和末尾 FINGERPRINT。用 Pion STUN 库按本次本地密码验证，正确前不回复。首个有效端点仅可进行握手。相同端点重试允许，另一已认证端口会永久撤权，包括开始播放以后。其他 IP 和未通过认证的探测不产生回包，也不能建立绑定。
3. 保留 Pion 自身的认证、反向连通性检查、提名和证书验证。服务端选中对必须为绑定的本地 host 和刚认证的远端 prflx，均为 UDP、组件 1、精确 IP 与端口。重新读取两侧的实际 ICE 参数、DTLS 状态、证书 SHA-256 和接口归属。Pion ICE v4.4.11 的 `Agent.handleInboundRequest` 在验证后建立 prflx，而 `controllingSelector.HandleBindingRequest` 会先发送成功响应再调用自定义处理。因此不能仅靠回调完成首包过滤。
4. [proof.ts](proof.ts) 等待服务端 `verify`。浏览器须独立看见唯一 recvonly 视频、无发送轨和数据通道、本机 host 端口只对应一条掩码 UDP 候选、远端 host 等于 offer 地址和端口、实际服务器证书指纹匹配。只回传浏览器**已选中**的本地端口，供服务端与已认证源端口比对。此值绝不作为发送目的地。完成比对后方可 `ready` 和发帧。
5. 发送端每帧前后、空闲时每 100 毫秒及选中对变化时复核，套接字逐包核验目标和撤权。页面在选中对事件、定时器和每次显示回调中复查。停止、管道 EOF 或第二端点令授权不可恢复。测试等待进程退出、页面清屏且无迟到回执。

## 证据与反例

以工作树基线 `8db3a985` 加当时未提交的 WebMedia 与 Vue 源码验证。Chromium 141.0.7390.37 收集两个掩码端口。下列两次独立构建均通过五个浏览器场景，每次正向试验都有五个已认证检查，只对应一个端点，跨过至少一次 WSS 心跳。每个显示回执都匹配实际发送时间戳，黑、亮两种 1280×720 像素均已采样。帧数与回执数受播放调度影响，验收要求至少六个可匹配回执。这些数据不能用于推断性能。

| 本机归档 | SRTP 包 | 解码帧 | 匹配回执 | 浏览器选中对核验次数 |
| --- | ---: | ---: | ---: | ---: |
| `obj/1798842722184362700/` | 1620 | 24 | 23 | 84 |
| `obj/1798842758955263400/` | 1491 | 23 | 22 | 83 |

早期复跑曾出现一次 `late activity`，当时的合并断言无法区分迟到回执、重连和残留画面。现测试停发后仍逐条核对在途回执，连续 400 毫秒无新回执才撤权。随后独立检查进程退出、页面清空、300 毫秒内无新消息和无重连。两轮均通过。这一浏览器场景验证停发后的撤权，活跃发送期间的第二端点和撤权另以 Go 内存测试覆盖。

| 反例 | 验证结果 |
| --- | --- |
| 真实浏览器答复中的 ICE ufrag 与本次实际检查不符 | 没有认证端点，零媒体 |
| 真实浏览器答复中的 SHA-256 指纹与实际证书不符 | 已有有效 ICE 检查，实际证书不符且 DTLS 失败或关闭，零媒体 |
| 确认端口与已认证源端口不符、确认前页面撤权 | 两组均零媒体，发送进程退出，页面清空 |
| 另一次试验选用虚拟网卡，浏览器本地实际类型为 prflx | 页面拒绝，服务端已收到一个已认证检查，零媒体。保留本地 host 限制 |
| [内存测试](gate_test.go)中出现第二个已认证源端口 | 确认前及确认后均撤权，原端口也不能恢复。没有向其他套接字注入网络包 |
| 未认证包、过期凭据、地址或组件切换、额外媒体及伪造候选 | Go 四组测试含 27 个子用例，均通过。原生产校验继续拒绝无候选答复 |

## 生产接入建议，尚未实施

- 在 [ObservationRoutes](../../../src/Yomori.Web/ObservationRoutes.cs) 验证同源、配对、连接和授权，以服务端实际 LocalIpAddress、RemoteIpAddress 及已选择的 LAN 接口为唯一地址依据。显式协商新能力，保留旧版单一 host 的 [ObservationSdp.VideoOnly](../../../src/Yomori.Transport/ObservationWire.cs)。为无候选答复另立封闭形状，未知版本、普通 answer 缺候选、额外字段、重复消息和越序均拒绝。Web、Bridge 和 Go 分别做验证。
- [ObservationProtocol](../../../src/Yomori.Web/ObservationProtocol.cs)、[ObservationPipeClient](../../../src/Yomori.Web/ObservationPipeClient.cs)、[ObservationPipeServer](../../../src/Yomori.WebBridge/ObservationPipeServer.cs) 和 ObservationWire 同步新增确认阶段。将无候选答复、核验请求、端口确认和就绪绑定到同一次 WSS、Binding、Sequence 和观察实例。等待过程中保持独立读取消，沿用总计 10 秒应答期限。任何阶段失联都取消，不能因握手完成提前接受帧回执或输入。
- [WebObservationSession.Connection.RunAsync](../../../src/Yomori.Lan/WebObservationSession.Connection.cs) 当前在 AcceptAnswerAsync 返回后立即 CompleteOpen、置位就绪并 PumpAsync。需把传输协商和允许发帧拆开，确认完成并重查 Current、租约、通道、目标代次后才能 CompleteOpen。同步调整发送契约、[ObservationAdapters](../../../src/Yomori.WebBridge/ObservationAdapters.cs)、[WebMediaSender](../../../src/Yomori.WebMedia/WebMediaSender.cs) 和 Go 管道，保留原有进程哈希校验、取消及释放确认。
- 接入前须验证同构建 Web 到 Bridge 到 Go 的实际授权链、不同设备、接口变化、并发撤权、进程阻塞、旧版兼容、释放失败与同机多网卡。确认失败直接结束本次观察，关闭新能力后只保留原严格路径。生产 W4、W5 和打包默认值保持不变。
