# FreeRDP 停图与共享显存连接模式计划书

2026-12-12 · 待确认 · Yomori 源码基线 `bfc35dc83ac87c44ca40eb32d25fd5a27b2f7cb6`

## 1. 范围和交付目标

候选连接方式为「内嵌显存直传（RDP 停图）」，配置值暂定 `direct_gpu_no_rdp_video`。FreeRDP 全程负责认证、建立 Windows 交互会话、持续收发连接事件、转发键鼠和按现有配置接收音频。桌面画面沿用当前显存直传，由目标会话的 Rust 代理采集，经同机跨会话 D3D11 共享纹理交给主控显示。独立入口的价值取决于完整停图策略相对现有裁剪策略的实测差异。

新模式在 FreeRDP 会话具备发送条件后立即请求停止服务端图形更新，第一张可见画面来自共享纹理。协议握手至停图生效之间可能有已经发出的图形数据，原生端要在解码及像素提交前拦住，并单独计数。停图后持续收到可观测的桌面更新即判定该环境不满足新模式，即使本地成功跳过解码。

首版范围为同一台 Windows 机器、明确的目标交互会话、单个 RDP 虚拟显示器、SDR 与相同 GPU 适配器。新模式由用户显式选择，旧配置沿用已有模式。跨主机目标应在连接前提示选择普通内嵌 RDP。共享纹理的句柄只在本机有效，集成范围限于现有应用、代理及原生桥。

## 2. Moonlight 和 Sunshine 的实际链路

本节以 Sunshine `aa1510907ffddef57a7675cb51d6d2d24e1151a9`、Moonlight Qt `c8b3e89113a08457ca3ec0d17a8dbc822f3d581e` 及后者实际引用的 `moonlight-common-c` 子模块 `91a754bf76db35a04438ccb68c340eaa76553528` 为准。

```text
Sunshine 主机
  显示器合成画面 → DXGI Desktop Duplication 或 WGC → D3D11 纹理
  → 转为编码器所需格式 → H.264 / HEVC / AV1 压缩码流
  → GameStream 视频头 + RTP 分片 + Reed–Solomon FEC → UDP

Moonlight 客户端
  UDP → RTP 排序和 FEC 恢复 → 完整编码帧 → 解码 → GPU 渲染 / Present

连接参数经 RTSP 协商，输入及流控制走独立控制通道，音频有独立流。
```

### 2.1 捕获发生在 Sunshine 主机

1. **DXGI Desktop Duplication。** Windows 自动选择先尝试 `ddx`，再尝试 `wgc`。DDX 枚举适配器和输出，优先用 `IDXGIOutput5::DuplicateOutput1` 指定可接受格式，适用时走 `DuplicateOutput`。捕获线程用 `AcquireNextFrame` 取得 `IDXGIResource` 和帧元数据，从资源查询 `ID3D11Texture2D`，使用后归还帧。VRAM 路径将桌面纹理复制到 GPU 图像池，也处理只更新指针位置或形状的情况。DXGI 还提供移动、脏矩形元数据，Sunshine 这条流传输的是编码帧。 [捕获后端与 DXGI 调用](https://github.com/LizardByte/Sunshine/blob/aa1510907ffddef57a7675cb51d6d2d24e1151a9/src/platform/windows/display_base.cpp#L67-L179) · [后端选择](https://github.com/LizardByte/Sunshine/blob/aa1510907ffddef57a7675cb51d6d2d24e1151a9/src/platform/windows/display_base.cpp#L1025-L1060) · [GPU 帧与鼠标合成](https://github.com/LizardByte/Sunshine/blob/aa1510907ffddef57a7675cb51d6d2d24e1151a9/src/platform/windows/display_vram.cpp#L1360-L1735) · [微软 Desktop Duplication 文档](https://learn.microsoft.com/en-us/windows/win32/direct3ddxgi/desktop-dup-api)
2. **Windows Graphics Capture。** Sunshine 根据目标输出的 `HMONITOR` 调用 `IGraphicsCaptureItemInterop::CreateForMonitor`，将 D3D11 设备包装为 WinRT 设备，使用 `CreateFreeThreaded` 建双缓冲帧池并订阅 `FrameArrived`。回调从帧池取帧，保留最新帧并唤醒消费方。消费线程从 `Direct3D11CaptureFrame.Surface` 取得 D3D11 纹理，从 `SystemRelativeTime` 取得捕获时间。GPU 路径再复制到其图像池，供后续转换、编码。Sunshine 同时有 RAM 路径，具体开销取决于捕获和编码器组合。 [WGC 初始化、回调及取帧](https://github.com/LizardByte/Sunshine/blob/aa1510907ffddef57a7675cb51d6d2d24e1151a9/src/platform/windows/display_wgc.cpp#L103-L239) · [WGC GPU 路径](https://github.com/LizardByte/Sunshine/blob/aa1510907ffddef57a7675cb51d6d2d24e1151a9/src/platform/windows/display_vram.cpp#L1860-L1916)

这两条路径捕获所选显示输出的合成结果。Yomori 要在被控用户的 RDP 交互会话中选择虚拟显示器，主控会话的同名显示器、会话 0 和锁屏都需要单独处理。Sunshine 的源码能说明捕获和缓冲方式，停图以后虚拟显示器是否仍然产出有效帧要在 Yomori 的实际会话里测量。

### 2.2 压缩帧怎样到达 Moonlight

1. **协商。** Moonlight Qt 通过 `LiStartConnection` 将 `SERVER_INFORMATION`、串流配置和解码回调交给 `moonlight-common-c`。RTSP `DESCRIBE`、`SETUP`、`ANNOUNCE` 等步骤建立媒体及控制方向，传递编码能力、分辨率、帧率、包长等参数。Sunshine 依据协商值和编码器探测结果建立会话。 [Moonlight Qt 发起连接](https://github.com/moonlight-stream/moonlight-qt/blob/c8b3e89113a08457ca3ec0d17a8dbc822f3d581e/app/streaming/session.cpp#L1716-L1746) · [客户端 RTSP](https://github.com/moonlight-stream/moonlight-common-c/blob/91a754bf76db35a04438ccb68c340eaa76553528/src/RtspConnection.c) · [Sunshine RTSP](https://github.com/LizardByte/Sunshine/blob/aa1510907ffddef57a7675cb51d6d2d24e1151a9/src/rtsp.cpp#L878-L1170)
2. **编码和发送。** 例如 Windows 上的 NVIDIA 路径，捕获纹理经过 GPU 缩放和颜色转换后交给 NVENC，编码器产出压缩帧。Sunshine 的 `videoBroadcastThread` 写入帧头，依协商的包长拆分，填入 RTP 序号、时间戳及 GameStream 视频帧/分片字段，按配置生成 Reed–Solomon 冗余分片。随后按批次控制节奏发送至视频 UDP 端口。视频加密按会话能力和配置启用。 [编码会话](https://github.com/LizardByte/Sunshine/blob/aa1510907ffddef57a7675cb51d6d2d24e1151a9/src/video.cpp#L554-L624) · [视频分片、纠错与发送](https://github.com/LizardByte/Sunshine/blob/aa1510907ffddef57a7675cb51d6d2d24e1151a9/src/stream.cpp#L1681-L1966)
3. **接收、恢复和显示。** `VideoStream.c` 收 UDP 包，协商启用时先解密，再交 `RtpVideoQueue.c` 排序、检查丢包和进行 FEC 恢复。`VideoDepacketizer.c` 将分片聚成供解码器消费的 `DECODE_UNIT`。恢复不了的缺帧可经控制流请求 IDR 或按能力进行参考帧失效处理。Moonlight Qt 的 FFmpeg 路径提交编码包并取解码帧，Windows 可用 D3D11VA，并将解码纹理采样、转换后提交给交换链。 [UDP 接收](https://github.com/moonlight-stream/moonlight-common-c/blob/91a754bf76db35a04438ccb68c340eaa76553528/src/VideoStream.c#L126-L256) · [FEC 与排序](https://github.com/moonlight-stream/moonlight-common-c/blob/91a754bf76db35a04438ccb68c340eaa76553528/src/RtpVideoQueue.c) · [解包和恢复请求](https://github.com/moonlight-stream/moonlight-common-c/blob/91a754bf76db35a04438ccb68c340eaa76553528/src/VideoDepacketizer.c) · [FFmpeg 帧提交](https://github.com/moonlight-stream/moonlight-qt/blob/c8b3e89113a08457ca3ec0d17a8dbc822f3d581e/app/streaming/video/ffmpeg.cpp#L2117-L2226) · [D3D11VA 呈现](https://github.com/moonlight-stream/moonlight-qt/blob/c8b3e89113a08457ca3ec0d17a8dbc822f3d581e/app/streaming/video/ffmpeg-renderers/d3d11va.cpp#L765-L845)

Yomori 采用同样的控制与画面分离、目标会话采集、事件驱动和有限帧池。像素在同机 GPU 上，经共享纹理直接交接，传输链路可以省去视频编码器、网络分片、FEC 和视频解码器。完整 BGRA 帧之间独立，缓冲忙时可以丢弃过时帧并取最新可呈现帧。

## 3. Yomori 当前实现与接入点

当前 `direct_gpu` 已有 WGC 跨会话直呈。`DirectGpuBridge.Tick` 先等已连接、代理在线、共享表面就绪和通过非黑首帧检查，再调用 `RdpEmbeddedClient.SetSuppressOutput(true)`。这个布尔入口映射成 `CLIP`，原生端发 `SuppressOutput(1, 1×1)` 并跳过相应的解码。桥释放时会请求 `FULL`，暂时解除裁剪的方法在当前源码中没有界面调用方。原生已有 `YCN_RDP_OUTPUT_STOP = 2`，可在 RDP 事件线程发 `SuppressOutput(0, NULL)`。旧计划记载过 DD 加 CPU 共享内存的验证，当前交付基线以 Rust WGC 直呈源码为准。 [现有直传桥](../winui3/src/Yomori.App/Services/DirectGpuBridge.cs) · [托管裁剪入口](../winui3/src/Yomori.App/Services/RdpEmbeddedClient.cs) · [原生停图常量](../winui3/src/Yomori.RdpNative/ycn_rdp.h) · [旧抓帧计划](RDP抓帧推送架构判断与计划书-2026-11-12.md)

现有模式的可见画面已经完全来自共享纹理。`CLIP` 请求证明客户端允许一个很小的更新区域，实际入站图形更新可能为零。以按类型统计的入站更新确认实际行为。总 `rx_bytes` 含其他 RDP 数据，`sent_acks`、解码帧和共享纹理帧各自只能说明对应阶段的活动。

| 层 | 当前入口 | 新模式需要的改动 |
| --- | --- | --- |
| 配置与设置 | `ClientModes.Items`、`Normalize`、`UsesEmbeddedSurface`，`SettingsPage.xaml.cs` 的连接模式选择与渲染设置 | 注册新值和显示文案。沿用 FreeRDP 内嵌路由，只允许本机目标和 D3D11，隐藏只影响 RDP 视频解码的选项。保存后在目标通道下次连接时生效。 [模式定义](../winui3/src/Yomori.App/Models/RdpModels.cs) · [设置入口](../winui3/src/Yomori.App/Views/SettingsPage.xaml.cs) |
| 连接编排 | `MainViewModel.TryStartEmbeddedConnect`、`RdpConnectInfo`、`RdpEmbeddedClient.Connect` | 基于通道的模式快照下发原生停图选项，复用代理监听、预检、唤起和连接事件。新模式先验证目标再连接，覆盖通道页、设置连接和自动重连。 [连接编排](../winui3/src/Yomori.App/ViewModels/MainViewModel.cs) · [内嵌客户端](../winui3/src/Yomori.App/Services/RdpEmbeddedClient.cs) |
| FreeRDP 线程 | `ycn_rdp_connect_ex2`、`ycn_pre_connect`、`ycn_post_connect`、`event_loop` | 建连前锁定每会话选项，协议激活后尽早发 STOP。复用现有选项位时增加可探测能力，否则增加版本化入口。旧 DLL 装配时返回可读错误。 [原生桥](../winui3/src/Yomori.RdpNative/ycn_rdp.c) |
| 代理控制和采集 | `AgentSessionServer`、`desktop.rs` 的 `gpu_direct_*`、`gpu_direct_capture.rs`、`wgc_capture.rs` | 复用 WGC 与现有认证连接。通过能力或版本确认会话绑定、世代和捕获状态，再允许打开共享对象。 [代理服务](../winui3/src/Yomori.App/Services/AgentSessionServer.cs) · [代理操作](../winui3/agent-rs/src/desktop.rs) · [采集循环](../winui3/agent-rs/src/gpu_direct_capture.rs) · [WGC 后端](../winui3/agent-rs/src/wgc_capture.rs) |
| 呈现 | `RdpView.OnPresentTick`、`DirectGpuBridge.EnsureBoundOnUi` / `Tick`、`RdpD3DRenderer.TryPresentDirect`、`DirectGpuPresentation` | 复用现行跨进程纹理和 Composition Swapchain。桥接器按模式选择输出策略，停图模式从连接事件和代理状态启动，呈现分支排在 RDP 帧序判断之前。 [视图](../winui3/src/Yomori.App/Views/RdpView.xaml.cs) · [渲染器](../winui3/src/Yomori.App/Services/RdpD3DRenderer.cs) · [共享表面](../winui3/src/Yomori.App/Services/DirectGpuPresentation.cs) |

## 4. 停图和首帧时序

```text
本机通道预检 → FreeRDP 认证与协议激活 → 原生线程发送 STOP
                     │                              │
                     └→ 被控交互会话及代理上线       └→ 保持 RDP 事件循环、键鼠、音频
                            ↓
                      验证会话身份与桌面状态 → WGC 打开目标 HMONITOR
                            ↓
                   代理写共享槽 → 主控提交首帧 → 显示画面就绪
                            ↓
                   动态画面验收时同时观察 RDP 图形计数与共享帧进度
```

1. **连接前限制视频协商。** 先在隔离样机上验证关闭 RDPGFX、AVC444/AVC420 和原生直解，同时保留动态虚拟通道供已启用的功能使用。这样没有 `rdpgfx` 的独立画面流和帧回执负担，传统 RDP 图形仍须由停图 PDU 请求停止。首个原型保留 FreeRDP 初始化和解析所需的回调，核清 bitmap/order/Surface 的入口后，把新模式的图形操作挡在解码、GDI 像素更新及 `FrameArrived` 前。等停图验证通过，再按依赖裁减 GDI 帧缓冲，避免误删缓存、尺寸或指针初始化所需的协议结构。
2. **用实际发送结果和流量证明停图。** 必须先读取协商后的 `FreeRDP_SuppressOutput`。FreeRDP 3.32.0 在该设置为 false 时，`update_send_suppress_output` 可直接返回 `TRUE`。用原生事件线程在协议激活后最早可合法发送的位置发 `SuppressOutput(0, NULL)`，优先验证 `freerdp_connect` 成功后进入常规收包循环的位置。如果发现提前处理了大量显示数据，再查可用的激活回调。按 [MS-RDPBCGR] §2.2.11.3.1，`allowDisplayUpdates=0x00` 时省略 `desktopRect`。记录“已请求、协商支持、已写入传输、持续观察停图”四类证据。托管函数返回成功只代表指令已入队，服务端行为以连续动态桌面下的实际图形计数为准。 [微软停图 PDU](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpbcgr/0be71491-0b01-402c-947d-080706ccf91b) · [FreeRDP 发送函数](https://github.com/FreeRDP/FreeRDP/blob/3.32.0/libfreerdp/core/update.c#L1456-L1479) · [能力位](https://github.com/FreeRDP/FreeRDP/blob/3.32.0/libfreerdp/core/capabilities.c#L225-L251)
3. **让停图成为连接策略。** 同一路屏幕隐藏、F11、画面大小切换、预览暂停、截图、保活或任务开始/结束都沿用 STOP；在新模式下阻断临时 `FULL`、`CLIP`、`RefreshRect`、请求 IDR 和无首个 RDP 帧的看门狗逻辑。服务端重新激活或实际重连时重新验证上一步并重发 STOP，清空上一代计数和呈现引用。保留连接事件循环、输入队列、任务回执以及启用音频时的 `rdpsnd`。若对比试验发现关闭 RDPGFX 会导致目标虚拟显示器停止合成，可单独测保留 GFX 协商的配置，但它也必须达到稳态无图形更新的同一验收标准。
4. **基于代理状态启动采集。** 用 `Connected` 通知会话已建立，借已认证的代理会话确认通道、目标账户 SID 和 Windows session ID，首版可用 WTS 信息交叉核验。同一账户存在多个候选会话时暂停画面启动并提示核查。代理确认交互桌面及目标显示器存在后才启动采集。推荐初次等待沿用现有约 25 秒启动预算，区分“等代理”“等桌面可捕获”和“等首帧”；锁屏或未登录阶段显示对应原因，解锁后重新验证并开始有界重试。无需等待任何 RDP `FrameArrived`，也无需固定休眠来判定 Windows 已完成登录。

FreeRDP 维护者在 #9477 确认可在 `freerdp_connect` 之后请求停图，并指出行为取决于服务端支持。该工单的 Windows Server 2022 使用者报告过持续发送画面以及窗口最小化后录屏变黑。它提供了要复测的两种具体现象，方案以目标机的协议计数和像素为准。 [FreeRDP #9477](https://github.com/FreeRDP/FreeRDP/issues/9477)

## 5. 共享纹理、同步与输入

### 5.1 捕获和运行资格

- **WGC 为首版后端。** 用目标会话内的 `HMONITOR` 创建捕获项，使用现有 `CreateFreeThreaded` 和 `FrameArrived` 唤醒工作线程，处理帧池最新有效帧。采集真实 `ContentSize`、像素格式、输出原点及适配器 LUID。首版只接受与 RDP 输入逻辑桌面可明确对齐的单显示器画面，尺寸或桌面代际有变化就重建。
- **DDX 作为原型对照。** 在同一个被控会话、同一个输出上试 `DuplicateOutput1` 或 `DuplicateOutput`，验证 STOP 后是否返回有效、可变化的纹理。同一进程为 DDX 保证 Acquire / Release 配对，记录 `DXGI_ERROR_ACCESS_LOST`、会话断开、超时和首帧像素。根据实测决定是否值得增加 DDX 后端。两种 API 都失败时，记录 Windows 版本、虚拟显示器、驱动及状态，并保留该模式的失败提示。
- **主控与代理选同一 LUID。** 在目标会话探测可用适配器，再为主控建同 LUID 的 D3D11 设备，检查共享资源能打开和 `CreatePresentationFactory` 能用。核显、独显、混合显卡或驱动变化后以实测打开结果为准。适配器不兼容时提示原因，保持任务通道独立运行。

### 5.2 纹理所有权与帧发布

复用主控创建两张 `B8G8R8A8_UNorm`、`D3D11_USAGE_DEFAULT`、无 CPU 访问标志的共享纹理，并加入 Composition Swapchain presentation manager。主控用 `IDXGIResource1::CreateSharedHandle` 创建命名 NT 句柄，代理 `ID3D11Device1::OpenSharedResourceByName` 在同一 LUID 打开。纹理名、事件、控制块使用每连接随机标识及世代。复用按目标 SID 授权的 DACL，限制纹理、事件和映射的访问权限，任何创建/open 失败都释放部分资源。代理 RPC 只传控制信息和句柄名，控制块只传状态及帧元数据。 [共享句柄 API](https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_2/nf-dxgi1_2-idxgiresource1-createsharedhandle) · [按名打开共享资源](https://learn.microsoft.com/en-us/windows/win32/api/d3d11_1/nf-d3d11_1-id3d11device1-opensharedresourcebyname) · [Composition Swapchain 编程指南](https://learn.microsoft.com/en-us/windows/win32/comp_swapchain/comp-swapchain)

| 槽状态 | 所有者与交接条件 |
| --- | --- |
| 可写 | 主控初始化或回收槽后发 `writable`。代理无等待地尝试认领槽。满槽时丢弃过时捕获帧并统计，待槽释放后取最新有效帧或重发最近的缓存帧。 |
| 正在写入 | 代理用 GPU `CopyResource` 或合法尺寸的复制操作写共享纹理。复用采集工作线程上的 D3D11 event query、`Flush` 和有界完成检查。只有 GPU 写入完成后才发布 `{generation, slot, seq, width, height, captureQpc, publishQpc}` 并发 `ready`。 |
| 待呈现 | 主控通过 `ready` 消费对应槽元数据，验证尺寸和世代，挑最新可用完整帧并归还已认领的过时槽。主控 UI 线程保持非阻塞，提交 `SetBuffer` 和 `Present`。实现时复用现有节拍或由单个后台等待合并 UI 通知，以测量结果决定。 |
| 已提交 | 系统持有该表面，主控等该槽的 `GetAvailableEvent` 可用再发 `writable`。重建时先撤销旧世代并停止写入，让旧槽按展示生命周期退役。 |

状态头沿用既有控制块的版本化思路。若要新增逐槽序号和 QPC 时间戳，增加新版本并提供托管/Rust 布局断言，保留旧模式使用的 64 字节协议。跨进程读取元数据须与 `ready` 信号同步，并验证连接实例和世代。代理心跳、捕获帧、发布帧、已提交呈现帧分别计数。静止桌面无新帧时保留上一帧。

`1920×1080×4` 每张纹理约 7.91 MiB，两槽约 15.82 MiB。60 FPS 时一条满幅 GPU 拷贝每秒搬运约 474.6 MiB 的像素，另计读写各侧、缓存纹理、WGC 帧池、驱动对齐和桌面合成开销。现有路径可选的最近帧缓存会增加一张纹理和一次 GPU 复制。热路径验收以无逐帧 CPU 回读和主控无再次全帧复制为准。启动有效性抽样或显式截图可以用现有受限读回，单独记账。

### 5.3 桌面交互与多画面

- 主控复用 RDP 键鼠发送和键盘锁定状态。屏幕坐标按图像实际内容区域扣除黑边，再从捕获像素映射到该次激活的 RDP 桌面坐标。窗口缩放、DPI、全屏和画面换主时使用同一份世代数据。目标会话或坐标几何不确定时暂缓鼠标输入并释放已按下状态，校准后恢复。鼠标光标沿用 WGC 或现有指针显示中可正确对齐的一条路径，验收双光标和光标消失两种情形。
- 按当前视图订阅状态分配预览帧率，主画面目标 60 FPS，小画面沿用预览上限，后台无订阅时暂停或降低帧发布。窗口重新附着时请求重发共享帧。切换主画面、F11、重新绑定显示资源都沿用当前 FreeRDP 会话。
- 用户显式截图、异常截图和截图标注从最新有效共享帧取图。接入前逐一核对依赖 RDP 缓存和临时解除裁剪的截图入口。静态缩略图、截图回读和任务预检分别测量。共享帧临时不可用时给出截图失败原因，后续任务状态按原有执行流程处理。

## 6. 故障处理

| 情形 | 处理 |
| --- | --- |
| 协商不支持停图，原生发包失败，或停图后在动态桌面上仍收到持续图形更新 | 记录协商值、发包结果、图形 PDU 计数及字节趋势。界面提示「此会话无法停止 RDP 画面」，提供用户确认后切到现有内嵌模式的动作。需要改协商能力时明确提示重新连接。 |
| 代理未在线、代理过旧、SID 或 session ID 不一致 | 沿用已授权的预检、登录代理启动路径和超时提示。修复后复查同一目标。若 RDP 仍在线可在同连接重试画面，遇到旧代理先按现有入口升级、重启代理。 |
| 锁屏、UAC 安全桌面、RDP 虚拟输出暂未就绪 | 进入等待或画面不可用状态，清除可能误导的交互画面或标明缓存状态。解锁后确认桌面和输出身份，按退避重建帧池。初次用低频非黑抽样帮助判断，但后续全黑内容结合锁屏状态和采集错误判定。动态探针用于验收，正常游戏的黑场不触发自动重连。 |
| 尺寸、设备或绑定世代变化，发生 `DXGI_ERROR_DEVICE_REMOVED` 等错误 | 阻断旧帧和旧输入坐标，保留目标会话。取消旧 RPC/工作线程，重新选择 LUID、创建帧池/共享表面，收到新世代有效帧后恢复。超时则显示明确错误及重试动作。 |
| 发布暂停、代理离线或主控关闭 | 静止桌面和工作线程失联分别判定。失联时标明最后一帧已过期，重连代理后重建共享资源。主控断开时撤销该世代，代理收到停止或连接丢失后释放 WGC、纹理和句柄。及时停止等待任务和 UI 回调，避免旧连接晚到的 ACK 清理新连接。 |

## 7. 实施顺序和验收

### S0 · 先比较当前裁剪与完全停图

先检查实际使用的 `direct_gpu` 版本、目标通道和日志。用普通内嵌 RDP 作对照，以带帧号和色块的持续动态画面测 `direct_gpu`，将 RDP 激活到 `CLIP` 生效的启动段与接管后的稳态分开统计。分别记录入站 `rdpgfx` 表面命令及传统 bitmap/order 等显示更新的次数和字节、实际解码帧、共享纹理帧。现有构建的计数不足时，后续在 GitHub Actions 构建的最小原型补统计。在同一双账户环境、分辨率、驱动和负载下比较 `CLIP` 与 `STOP`，分别观察 WGC、可用时的 DDX，并核验呈现的实际帧号。

**功能门槛**是 `STOP` 后连续动态观察至少 10 分钟，同一个 RDP 会话保持在线、键鼠及已启用音频可用。剔除有时间戳的初始在途更新后，原生桌面图形更新 PDU 和解码帧增量为 0，停图请求有实际发送证据，目标会话共享纹理可连续反映色块及帧号。若 WGC、DDX 都冻结或持续黑屏，或者 Windows 持续下发桌面像素，则暂缓设置入口。

**独立模式的判断依据**是当前 `CLIP` 在实际环境中还有多少图形开销，以及提前发 `STOP` 能否降低这部分开销。若现有稳态图形更新已归零，稳态没有可消除的图形流量，只比较启动期的图形字节、解码开销、首帧时延和成功率。启动差异也可忽略时，将 `STOP` 留作协议行为对照，独立入口待复核。

### S1 · 接通新模式

完成模式路由、版本化连接选项、原生停图策略、代理就绪和共享纹理生命周期。现有 `RunnerMemoryChecks.TestClientModes` 增加新枚举、旧值及配置往返覆盖，原生检查验证标志到对应连接策略、启动及重连路径的映射。Rust/C# 检查控制块版本、错世代、非法尺寸、超时、重复停图和断开清理。通过 GitHub Actions 编译 WinUI、原生桥和 Rust 代理，核对运行 ID、`headSha`、作业结论及独立归档。 [模式检查入口](../winui3/tests/RunnerMemoryChecks/Program.cs) · [CI](../.github/workflows/ci.yml) · [打包工作流](../.github/workflows/build.yml)

### S2 · 安装包和真机会话验收

验证时用同一构建中的主控、原生 DLL 和被控代理。记录实际执行文件路径、包版本、代理版本及 Windows 会话 ID。安装后重新启动主控，确认目标代理已更新并上线。连接测试通道时选择新模式并建立新连接，观察“RDP 已连接 → 等待画面 → 共享显存已就绪”，再测试用户动作。

| 验收项 | 通过条件 |
| --- | --- |
| 画面与时延 | 在能产出 60 FPS 的 60 Hz 目标桌面，以 1080p 单路连续动态场景测 10 分钟，目标约 60 FPS，记录捕获、发布、提交、实际显示的帧率和丢帧。用 QPC 测从捕获到提交的 P50/P95，建议 P95 不超过两帧周期（约 33 ms），再用图像帧号或呈现 ETW 核验真实变化及是否出现撕裂。 |
| RDP 与任务 | 动态画面下通过 S0 停图口径，键鼠、音频、自动重连、任务下发/回执/完成事件工作正常。锁屏/解锁、分辨率切换、F11、缩放截图、画面隐藏再显示各运行一轮，同连接内有条件恢复共享画面。 |
| 多会话和边界 | 双通道切换主画面时画面无串线。覆盖高 DPI、自定义分辨率、选错 SID/会话、代理崩溃、主控崩溃、混合 GPU 不匹配、旧代理和长时间静态画面。资源重建后旧代帧数停止增长，关闭、重复连接后纹理与句柄数回到可解释的基线。 |
| 资源成本 | 以普通 `embedded` 与现有 `direct_gpu` 为基线，在相同分辨率、画面数量、动态负载和预热阶段记录主控、代理、DWM CPU，进程工作集、专用显存、共享 GPU 内存，GPU Copy/3D/视频解码引擎，以及 RDP 图形类型和字节。只有采样能说明节省多少资源，纹理容量估算仅用于预算。 |

本次交付为源码和协议核查后的计划书。先测当前显存直传的启动与稳态图形计数，再验证完全停图下的持续合成及真实画面。
