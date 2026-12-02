# Yomori 内嵌 RDP 画面通路 H.264 硬件解码改造计划书

| 项目 | 内容 |
|---|---|
| 文档版本 | v1.0（2026-10-31） |
| 状态 | 仅规划；未修改构建配置、源码、注册表或系统组件 |
| 目标项目 | `repo/winui3/src/Yomori.RdpNative/`（原生桥接层） |
| 依赖上游 | FreeRDP 3.32.0（vcpkg `freerdp[client]`，当前 `features client;core`） |
| 相关文档 | `repo/winui3/docs/rdp-embed-freerdp-plan.md` §5.1、附录 B |

本计划书针对的问题是「两路内嵌 1080p 会话导致主进程 CPU 达 350–470% 单核」。方案原定为「开 GFX/AVC444 走 H.264」，用户追加要求为「优先 H.265，无硬解时回落 H.264」。本文第 2 节先处理该追加要求，第 5 节给出可执行的替代路线。

## 0. 结论摘要

1. **H.265/HEVC 无法实现，原因是 RDP 协议层不存在该编码，不属于工程取舍。** MS-RDPEGFX 的 codec 枚举里没有 HEVC 条目，最新条目 `RDPGFX_CODECID_AVC444v2 = 0x000F` 仍然是 H.264。客户端声明一个不存在的 codec id，Windows 服务端会静默忽略，不会产生任何编码流。因此「265 优先、无 265 硬解回落 264」这一降级链在协议上无对应分支，不能按原样实现。
2. `RDPGFX_CODECID_AV1 = 0x0001` 确实存在于 FreeRDP，但它是 FreeRDP 私有扩展，仅在两端都是 FreeRDP 且采用 `RDPGFX_CAPVERSION_FRDP_1` 时有效；Windows 服务端不支持，且发行构建默认关闭。它不能替代 H.265。
3. **可实现的等价目标：H.264 硬件解码优先 → H.264 软件解码 → 现有 GDI 全帧。** 这是协议内真实存在的三级降级链，与用户要求的「好的优先、不行再退」语义一致，只是第一级从 H.265 换成 H.264 硬解。
4. 该路线不需要 fork FreeRDP 的解码逻辑。FreeRDP 3.32 已内置 `WITH_FFMPEG_HWACCEL` 开关与 `H264_CONTEXT_OPTION_HW_ACCEL` 通路，客户端侧硬解由 `FreeRDP_SoftwareGdi` 的反值自动开启；改动集中在构建参数、配置文件和第三方声明。
5. 预期收益的上限受一条固有开销约束：FreeRDP 的硬解路径会把解码帧 `av_hwframe_transfer_data` 下载回系统内存，并在客户端做 YUV→RGB 转换。硬解消除的是 H.264 熵解码，不消除颜色转换与整帧拷贝。收益需按第 4 节判据实测确认，不接受推断值。

## 1. 必要条件与适用范围

- 客户端 FreeRDP 必须重新编译。当前 vcpkg 安装的 FreeRDP 未包含任何 H.264 解码后端（见 §3.1），在此前提下 GFX 通道只能退回 GDI 全帧模式，改配置无效。
- 服务端必须是 Windows 远程桌面服务。本机为 Windows 11 专业工作站版 build 26300，`AVC444ModePreferred=1` 已设置。非 Windows 服务端（如 FreeRDP 服务端、xrdp）的 codec 行为不在本文范围。
- 不改协议、不改服务端二进制、不修改 `termsrv.dll`、不注入进程。全部改动位于客户端构建与客户端会话配置。
- 硬解依赖 GPU 驱动解码器。本机可用 RTX 4060 Laptop（NVDEC）与 Intel UHD（QuickSync）。目标机若无可用解码器，必须能在无人工干预下回落到软件解码，不得黑屏、不得断连。
- FFmpeg 相关 DLL 进入安装包后，必须同步更新 `third_party/components.json`、`THIRD-PARTY-NOTICES.txt` 与「关于 → 开源许可」，否则发布检查应失败。
- 本计划书不改变现有会话握手时序、准入闸门、命令下发链路与心跳机制。任何改动不得落在 `RdpAgentRunner` 的会话生命周期代码上。

## 2. 协议层事实：RDP 没有 H.265

### 2.1 客户端头文件实证

取自本机 vcpkg 安装的 FreeRDP 3.32.0 头文件 `include/freerdp3/freerdp/channels/rdpgfx.h`：

```c
RDPGFX_CODECID_UNCOMPRESSED   = 0x0000u,
#if defined(WITH_GFX_AV1)
RDPGFX_CODECID_AV1            = 0x0001u,  /* Custom Extension: Only valid if RDPGFX_CAPVERSION_FRDP_1 */
#endif
RDPGFX_CODECID_CAVIDEO        = 0x0003u,
RDPGFX_CODECID_CLEARCODEC     = 0x0008u,
RDPGFX_CODECID_CAPROGRESSIVE  = 0x0009u,
RDPGFX_CODECID_PLANAR         = 0x000Au,
RDPGFX_CODECID_AVC420         = 0x000Bu,
RDPGFX_CODECID_ALPHA          = 0x000Cu,
RDPGFX_CODECID_CAPROGRESSIVE_V2 = 0x000Du,
RDPGFX_CODECID_AVC444         = 0x000Eu,
RDPGFX_CODECID_AVC444v2       = 0x000Fu,
RDPGFX_CODECID_MAX            = 0x0010u
```

该枚举中不存在 HEVC 条目。同一目录树下对 `HEVC`、`H265` 的大小写不敏感检索无任何命中。

`AVC420`、`AVC444`、`AVC444v2` 三者的编码格式均为 MPEG-4 AVC/H.264，区别只在色度处理方式：

| Codec | 编码格式 | 色度 | 流数量 |
|---|---|---|---|
| AVC420 | H.264 | 4:2:0 | 1 |
| AVC444 | H.264 | 4:4:4（主视图 + 辅助色度流） | 2 |
| AVC444v2 | H.264 | 4:4:4（辅助流可省略未变色度） | 2（辅助流可空） |

### 2.2 服务端侧依据

微软 MS-RDPEGFX 规范中 `RDPGFX_CAPS_FLAG_AVC_DISABLED` 的定义只描述 MPEG-4 AVC/H.264 的 YUV444 与 YUV420 两种模式，未出现其他编码。该标志的语义是「客户端是否能够处理 H.264」，不含 HEVC 分支。

由此可推定：即使客户端在 caps 中额外声明一个 HEVC codec id，服务端也没有对应的编码器与 PDU 格式，结果只会被忽略。

### 2.3 为什么容易误判为「RDP 用 H.265」

- **AVC444 与 H.265 混淆**。任务管理器的 GPU「视频编码」曲线在 AVC444 下同样点亮，观感上像是「用了新编码」。
- **多媒体重定向**。远端播放的视频可能经独立通道以 HEVC 传输，但桌面画面本身仍是 H.264。二者不在同一条通路上。
- **非 RDP 串流产品**。Parsec、Sunshine/Moonlight 等确实使用 HEVC/AV1，它们不是 RDP。

### 2.4 本节结论

H.265 优先策略不具备实现条件。第 5 节的全部设计围绕 H.264 硬解展开；第 6 节给出协议内可实现的降级链。

## 3. 现状盘点（2026-10-31 实测）

### 3.1 客户端能力现状

| 项 | 实测值 | 判读 |
|---|---|---|
| FreeRDP 版本 | 3.32.0 | — |
| vcpkg features | `client;core` | 未启用 `ffmpeg`，**无任何 H.264 后端** |
| 安装目录内 FFmpeg 库 | 无 `avcodec` / `avutil` / `swscale` | 同上 |
| `WITH_GFX_H264` | 推导为 OFF | 见 CMakeLists 的推导条件 |
| `WITH_MEDIA_FOUNDATION` | 默认 OFF，且 vcpkg port 不传 | 未编入 |
| GPU | RTX 4060 Laptop + Intel UHD | 硬解可用 |

`WITH_GFX_H264` 的推导条件（FreeRDP `CMakeLists.txt`）：

```cmake
if(WITH_OPENH264 OR WITH_MEDIA_FOUNDATION OR WITH_VIDEO_FFMPEG OR WITH_MEDIACODEC OR WITH_APPLE_VIDEOTOOLBOX OR WITH_H264_WEBCODECS)
  set(WITH_GFX_H264 ON)
else()
  set(WITH_GFX_H264 OFF)
endif()
```

三项均为假时，客户端在 GFX caps 中不声明任何 AVC codec，服务端只能使用 GDI / ClearCodec / Planar 路径。**这是当前 CPU 偏高的直接原因。**

> 判据勘误（2026-10-31）：本文早期把日志里的 `gfx_state=2` 读作「GDI 全帧模式」，并据此判断 AVC 是否生效。**该读法是错的。** `gfx_state` 在 `ycn_rdp.c` 中的赋值是 `InterlockedExchange(&s->gfx_state, ok ? 2 : 4)`，其中 `ok` 只表示 `gdi_graphics_pipeline_init` 成功 —— 它描述的是「GFX 通道挂上了没有」，与通道内部用哪种编码无关。AVC 生效之后 `gfx_state` 依然是 2。判断 AVC/硬解是否生效只能用实测指标（CPU、GPU 视频解码引擎），不能用这个状态位。

### 3.2 运行时现状

| 项 | 实测值 |
|---|---|
| 内嵌会话数 | 2（通道 zdh、bh3） |
| 分辨率 | 均为 1920×1080 |
| 渲染路径 | D3D11 / SwapChainPanel，`soft_states=0`（未走软渲染回退） |
| GFX 状态 | `gfx_state=2` = 通道已接入（该值**不能**区分 AVC / GDI） |
| 帧到达 / 呈现 | 22–30 次/秒 / 20–25 帧/秒 |
| 主进程 CPU | 289–470% 单核（32 核机器整机约 10–15%） |
| 线程数 | 163–177，稳定无泄漏 |
| 私有内存 | 625 → 713 MB（45 分钟） |

### 3.3 每帧开销链路（当前）

1. 服务端以 GDI 全帧位图下发（无编码）。
2. 原生 `ycn_end_paint` 整帧 `memcpy` 进 `s->frame`，持全局 `g_lock`。
3. 托管 `TryCopyFrame` 整帧 `memcpy` 到 `byte[]`，持同一把 `g_lock`，且由 UI 线程调用。
4. `PresentLocked` 对 staging 纹理逐行 `MemoryCopy`，再 `CopyResource` 与 `Present(0,0)`。

1080p 单帧 8.3 MB，每帧三次拷贝，双路 25 fps 合计约 1.2 GB/s。这是内存带宽与串行化的主要来源。

## 4. 目标与验收判据

### 4.1 目标

在不降低画面可用性、不引入黑屏/断连风险的前提下，把两路 1080p 内嵌会话的 CPU 占用从当前 289–470% 单核降到可接受区间，并使解码通路具备三级降级能力。

### 4.2 验收判据

| 编号 | 判据 | 采集方式 |
|---|---|---|
| V1 | 同一负载（两路 1080p 动态画面）下，主进程 CPU 单核占比明显低于 350% 基线 | `Get-Process` 累计时间差，连续 5 次取中位数 |
| V2 | 日志出现 `Using <d3d11va> for accelerated H264 decoding` | FreeRDP WLOG |
| V3 | GPU 视频解码引擎出现占用；或同等帧率下 CPU 明显下降 | `GPU Engine(*)\Utilization Percentage`（`engtype_videodecode`）与 `Get-Process` 累计时间差 |
| V4 | 呈现帧率不低于改前基线（≥ 20 帧/秒） | 现有「帧到达节奏」日志 |
| V5 | 拔掉/禁用 GPU 解码器后仍能连接并出画，日志出现 `falling back to software` | 人工构造 |
| V6 | 会话握手、任务下发、心跳、停止链路行为与改前一致 | `_smoke` 冒烟 + 真机跑一轮任务 |
| V7 | 安装包内 FFmpeg DLL 均出现在 NOTICES 与关于页 | 发布检查脚本 |

判据 V1 的绝对下降比例在动手前不定，先测基线再定阈值；若实测降幅低于 30%，按 §9.2 重新评估是否继续。

## 5. 方案设计

### 5.1 编译层：启用 FFmpeg 后端与硬解

vcpkg 的 `freerdp` port 映射关系（`ports/freerdp/portfile.cmake`）：

```cmake
ffmpeg      WITH_DSP_FFMPEG
ffmpeg      WITH_FFMPEG
ffmpeg      WITH_SWSCALE
```

它**不传** `WITH_FFMPEG_HWACCEL`，而该选项默认 OFF（`cmake/ConfigOptions.cmake`）：

```cmake
option(WITH_FFMPEG "Enable FFMPEG for audio/video encoding/decoding" ON)
cmake_dependent_option(WITH_VIDEO_FFMPEG "Use FFMPEG for video encoding/decoding" ON "WITH_FFMPEG" OFF)
cmake_dependent_option(WITH_FFMPEG_HWACCEL "[experimental] Use FFMPEG hardware acceleration" OFF "WITH_VIDEO_FFMPEG" OFF)
```

因此需要在 vcpkg 侧建 overlay port，在原 port 基础上追加 `-DWITH_FFMPEG_HWACCEL=ON`，并把 triplet 依赖改为 `freerdp[client,ffmpeg]`。

FFmpeg 侧的硬解能力已具备。vcpkg 的 `ffmpeg` port 在 Windows 上默认追加：

```
--enable-d3d11va --enable-d3d12va --enable-dxva2 --enable-mediafoundation
```

且 `freerdp` port 对 ffmpeg 依赖声明为 `default-features: false` + `features: [avcodec, swresample, swscale]`，不会引入 x264/x265/aom/dav1d 等无关编码器。

overlay port 目录建议放在 `repo/winui3/third_party/vcpkg-ports/freerdp/`，随仓库版本化；CI 与本地构建脚本显式传 `--overlay-ports`。

### 5.2 硬解的启用条件

客户端硬解不需要新开关。FreeRDP 的 GDI/GFX 客户端在首次创建 H.264 上下文时按设置决定（`libfreerdp/gdi/gfx.c` 的 `gdi_SurfaceCommand_AVC420`）：

```c
surface->h264 = h264_context_new(FALSE);
if (!h264_context_set_option(surface->h264, H264_CONTEXT_OPTION_HW_ACCEL,
        (UINT32)freerdp_settings_get_bool(gdi->context->settings, FreeRDP_SoftwareGdi)))
```

**注意：3.32.0 把 `FreeRDP_SoftwareGdi` 的值本身当作 `HW_ACCEL` 传入，没有取反。** 因此 `hwAccel = 1` 的条件是 `FreeRDP_SoftwareGdi == TRUE`，与其它版本（写作 `== 0`）相反。这一点由实测确认：置 `FALSE` 时 `h264_ffmpeg.c` 的 `load_config(sys, h264->hwAccel > 0, ...)` 收到 `useHwDecoder=0`，硬解分支整段跳过且不留任何日志。

`ycn_rdp.c` 因此显式置 `FreeRDP_SoftwareGdi = TRUE`，并在 `gdi_init` 之后复核一次（上游 `freerdp_settings_set_defaults` 会把该键重置为真）。该键只影响 GDI 后端选择，不要接到界面开关上。

`H264_CONTEXT_OPTION_HW_ACCEL` 切换时会 `Uninit` 再 `Init` 子系统，属于受支持路径，不是野路子。

### 5.3 解码设备类型与运行时配置

Windows 上 FFmpeg 后端的默认设备类型是 **DXVA2**，不是 D3D11VA：

```c
#elif defined(_WIN32)
	sys->type = AV_HWDEVICE_TYPE_DXVA2;
```

新版 FFmpeg 对 DXVA2 的支持在收敛，实践中应显式指定 D3D11VA。FreeRDP 提供两条覆盖途径，优先级为「系统级 ffmpeg.json → 用户级 ffmpeg.json → 环境变量 → 编译默认」。

**实施结论（2026-10-31 实测后修订）：采用环境变量，不用 ffmpeg.json。**

原计划的 ffmpeg.json 方案被实际路径解析逻辑否掉了。`freerdp_GetJSONConfigFile` 最终走 `freerdp_GetConfigFilePath`，路径由 vendor / product / version 三段拼接，并受 `FREERDP_USE_VENDOR_PRODUCT_CONFIG_DIR`、`WITH_RESOURCE_VERSIONING`、`XDG_CONFIG_HOME`、`FREERDP_USE_LEGACY_RESOURCE_DIR` 多个编译期与运行期开关共同影响，具体落点随构建方式变化。本进程无法在不复刻这套逻辑的前提下可靠推断目录，写错位置就是静默不生效（`load_config_json` 恒定返回 TRUE，文件不存在也不报错）。环境变量是确定的。

实现位置：`ycn_rdp.c` 的 `init_once_cb`（已有的进程级一次性初始化），新增 `setup_h264_hwaccel_env()`：

- 双写 `_wputenv_s` 与 `SetEnvironmentVariableW`。与同处的 `OPENSSL_MODULES` 同理，FFmpeg / winpr 走 `getenv` 读 UCRT 的 `_environ`，只调 `SetEnvironmentVariableW` 读不到。
- 已存在 `FREERDP_HWCTX_TYPE` 时不覆盖，保留一个诊断口子（排查软解回落时可临时设 `none`）。
- 必须在首次建连前完成；`init_once_cb` 由 `process_init()` 在连接入口调用，满足该时序。

代价：进程级全局，无法按会话区分硬解与否。当前产品形态下所有会话用同一策略，可接受。

#### 5.3.1 D3D11VA 的两处上游缺陷（2026-10-31 实测）

设备建成不等于硬解可用。`av_hwdevice_ctx_create` 返回 0 之后，FreeRDP 3.32.0 仍有两处会让整条链路断掉，且都不产生日志：

**缺陷一：像素格式用了已废弃的 `AV_PIX_FMT_D3D11VA_VLD`。**

```c
case AV_HWDEVICE_TYPE_D3D11VA:
    return AV_PIX_FMT_D3D11VA_VLD;      /* 值 116 */
```

现代 FFmpeg 的 d3d11va 硬解只产出 `AV_PIX_FMT_D3D11`（值 171），没有任何 hwaccel 能产出 `*_VLD`。按旧格式建 frames 上下文必然失败，`hw_frames_ctx` 恒为 NULL。定位过程中一度把 116 误读成 D3D11，导致三轮修错方向；正确做法是用 `av_get_pix_fmt_name()` 打印名字，不要靠枚举序号推算。

**缺陷二：`get_format` 回调里不建 `hw_frames_ctx`，且 FFmpeg 也不会代建。**

`ff_get_format()`（`libavcodec/decode.c`）在调用完用户回调后只做校验、不创建 frames 上下文；而 3.32.0 回调里真正的创建代码整段被 `#if LIBAVCODEC_VERSION_INT < AV_VERSION_INT(57, 80, 100)` 排除。回调若返回一个建不出帧的硬件格式，`ff_get_format()` 会把它从候选里剔除后**再次**调用回调，形成重试循环 —— 表现为 `get_format` 被反复调用、`avcodec_receive_frame` 一次都没执行、解码器始终打不开、画面黑屏。

修法：在回调里自建 `hw_frames_ctx`（尺寸优先取 `coded_width/height`，取不到退回 `H264_CONTEXT` 的 `width/height`）；建不出来则返回 `AV_PIX_FMT_YUV420P`，让整条链干净退回软解。解码路径的收帧与下载分支同步改为以 `hw_frames_ctx` 是否存在为准，否则软解回落时帧会落进 `hwVideoFrame` 而无人搬走。

上述修复以补丁形式挂在 overlay port（`fix-hwaccel-d3d11-framesctx.patch`），不改动 FreeRDP 的解码结构。

### 5.4 codec 选择：AVC420 与 AVC444 的取舍

这是本方案中影响 CPU 最大的单项决策，必须先定。

| 选择 | 解码负载 | 带宽 | 画质 | 适配场景 |
|---|---|---|---|---|
| AVC420 | 1 路 1080p H.264 | 最低 | 4:2:0，细文字有色边 | 游戏/视频动态画面 |
| AVC444 | 2 路 1080p H.264 + 色度合成 | 高 | 近无损失，文字锐利 | 文档、代码、UI |
| AVC444v2 | 2 路（辅助流可空）+ 合成 | 中 | 同 AVC444 | 静态内容占比高时 |

当前目标是降 CPU，两路会话内容是自动化任务的游戏画面，按此定：

- **第一版采用 AVC420**，注册表侧把 `AVC444ModePreferred` 置 0，客户端只声明 `FreeRDP_GfxH264`（AVC420），不声明 `GfxAVC444` / `GfxAVC444v2`。
- 若实测画质不可接受（文字发虚影响操作判断），再切 AVC444v2。AVC444（v1）不进入候选，因为它是三者中唯一没有省略优化、且 FreeRDP 侧存在历史色度位置缺陷（上游发布说明中有 `sse41_ChromaV1ToYUV444` 的修复条目）的分支。

客户端控制点（已在本机头文件确认存在）：

```c
FreeRDP_GfxH264      = 3844
FreeRDP_GfxAVC444    = 3845
FreeRDP_GfxAVC444v2  = 3847
FreeRDP_SoftwareGdi  = 1601
```

在 `ycn_rdp.c` 的会话 settings 段（现 `SupportGraphicsPipeline = TRUE` 附近）显式写入三项 Gfx 布尔值，避免依赖服务端与默认值的隐式协商。

### 5.5 会话 settings 改动

位置：`ycn_rdp.c` 约 1850–1960 行的 settings 初始化段。

| 键 | 现值 | 计划值 | 说明 |
|---|---|---|---|
| `FreeRDP_SupportGraphicsPipeline` | TRUE | 不变 | GFX 通道已通 |
| `FreeRDP_GfxH264` | 未设置 | TRUE | 声明支持 AVC420 |
| `FreeRDP_GfxAVC444` | 未设置 | FALSE | 第一版不声明 |
| `FreeRDP_GfxAVC444v2` | 未设置 | FALSE | 第一版不声明 |
| `FreeRDP_GfxPlanar` | 未设置 | TRUE | 保留，静态内容回退用 |
| `FreeRDP_GfxProgressive` / `V2` | 未设置 | 不变 | 不主动改 |
| `FreeRDP_SoftwareGdi` | 未设置（默认 FALSE） | 保持不设置 | 它是硬解开关的输入，**不得拿来当界面开关** |

### 5.6 渲染层

改造后 GFX 通道产出的是已转换好的 BGRA surface，`TryCopyFrame` 的接口与语义不变，`RdpD3DRenderer` 不需要改动。这使得本方案与现有渲染代码解耦。

§3.3 的三次整帧拷贝在 AVC 路径下依然存在（AVC 解码结果同样写入 surface 再由 `TryCopyFrame` 拷出），属于另一条独立的优化线，不在本计划书范围内，但应在 V1 达标后单独评估。

### 5.7 界面暴露

第一版不改界面，用 `ffmpeg.json` 的 `enabled` 字段作为总开关，日志打印实际解码器与设备类型。

若 V1 达标并稳定一轮，再在设置页加入勾选开关「画面硬件解码」，语义为「勾选 = 硬解优先，取消 = 软件解码」。实现方式为改写 ffmpeg.json 的 `enabled` 字段后重连，**不复用 `SoftwareGdi`**。

## 6. 降级链设计

协议内可实现的三级降级，替换原要求的「H.265 → H.264」两级：

```
① D3D11VA 硬解（H.264）
      ↓ 设备创建失败 / 分辨率超限 / 格式不支持
② libavcodec 软解（H.264）
      ↓ 编译期无 H.264 后端 / caps 协商未达成
③ GDI 全帧（当前路径）
```

### 6.1 各跳转的触发点与日志

| 跳转 | 触发条件 | FreeRDP 日志 |
|---|---|---|
| ①→② | `av_hwdevice_ctx_create` 失败 | `Could not initialize hardware decoder for %s, falling back to software` |
| ①→② | 运行期分辨率超出硬件能力 | `Hardware decoder does not support %dx%d, falling back to software` |
| ②→③ | 客户端未声明 AVC caps | 无单行日志；`gfx_state` 也看不出来，只能靠 CPU / GPU 实测 |
| 任意→断连 | 解码连续失败 | 需新增计数与告警 |

### 6.2 需要补的观测

现有日志只输出 `gfx_state`，不足以区分「AVC420 / AVC444 / GDI」。实施时补一行：实际解码器名、设备类型、协商到的 codec id。判据 V2、V3 依赖该行。

### 6.3 不做的降级

不做「硬解失败后自动断开重连以换软解」。硬解失败在 FreeRDP 内部已完成软解回落，重连会打断正在执行的任务，收益为负。

## 7. 改动清单

| 序号 | 文件/位置 | 改动 | 类型 |
|---|---|---|---|
| 1 | `third_party/vcpkg-ports/freerdp/portfile.cmake` | 基于上游 port 追加 `-DWITH_FFMPEG_HWACCEL=ON` | 新增 |
| 2 | `third_party/vcpkg-ports/freerdp/vcpkg.json` | 保持上游特性声明 | 新增 |
| 3 | 构建脚本 / CI | `--overlay-ports` 指向 1、2；依赖改 `freerdp[client,ffmpeg]` | 修改 |
| 4 | `src/Yomori.RdpNative/CMakeLists.txt` | 运行期 DLL 清单加入 `avcodec/avutil/swscale/swresample`，缺失即构建失败 | 修改 |
| 5 | `src/Yomori.RdpNative/ycn_rdp.c` | settings 增加 `GfxH264/GfxAVC444/GfxAVC444v2` | 修改 |
| 6 | 同上 | 新增解码器诊断日志（设备类型、codec id、回落事件） | 修改 |
| 7 | 安装包配置资源 | 新增 `ffmpeg.json`（`hwDeviceType=d3d11va`） | 新增 |
| 8 | `third_party/components.json` | 新增 FFmpeg 条目（license/purpose/mustContain/files） | 修改 |
| 9 | 注册表（安装期可选） | `AVC444ModePreferred` 置 0（走 AVC420） | 待定 |
| 10 | `docs/rdp-embed-freerdp-plan.md` §5.1、附录 B | 更新「首期关闭 GFX/AVC」的结论 | 修改 |

清单第 4 项的必要性与当初 `freerdp3/winpr3` 缺 DLL 导致的 `DllNotFoundException` 同源：FFmpeg 的 `avcodec.dll` 还依赖 zlib、bz2、lzma、iconv 等，必须把整套依赖纳入校验，缺一个就让构建失败。

## 8. 验证方案

### 8.1 分阶段

| 阶段 | 内容 | 通过条件 |
|---|---|---|
| P0 | 只改编译参数，不动源码，用 `xfreerdp3` 等价探针单会话连接 | 日志出现 AVC 解码与硬解成功，画面正常 |
| P1 | 双会话真机跑一轮现有自动化任务 | V1–V4、V6 |
| P2 | 禁用 GPU 解码器构造回落 | V5 |
| P3 | 打包、NOTICES、关于页 | V7 |

### 8.2 对照方法

沿用项目既有做法：保留改前产物，按同一时段、同一任务、同一分辨率各采 5 次 `Get-Process` 累计时间差，取中位数比较。不得用单次采样下结论。

同时记录 GPU 侧的「视频解码」引擎占用来佐证硬解确实生效；该计数器在非管理员权限下可能读取失败，失败时以 FreeRDP 日志为准，不以 GPU 计数器缺失作为失败判据。

### 8.3 冒烟

`_smoke` 现有断言全部保持通过。新增断言只针对可观测事实（settings 键值、诊断日志格式），不针对「CPU 一定下降」这类环境相关量。

## 9. 风险与代价

### 9.1 安装包体积

原预估 70–120 MB，**实测仅 15.0 MB**（2026-10-31 构建后实测）：

| DLL | 体积 |
|---|---|
| avcodec-63.dll | 13.0 MB |
| swscale-10.dll | 1.1 MB |
| avutil-61.dll | 0.8 MB |
| swresample-7.dll | 0.1 MB |

预估偏高的原因：担心 vcpkg 的 ffmpeg 默认特性集会带进 x264 / x265 / aom / dav1d 与整套编码器。实际 `freerdp` port 对 ffmpeg 的依赖声明是 `default-features: false` + `features: [avcodec, swresample, swscale]`，构建出来只有解码用的 H.264 解码器，没有任何编码器。`avcodec-63.dll` 13 MB 即为全部。

结论：体积代价可接受，不需要再做裁剪。若后续仍要压缩，可考虑只保留 H.264 解码器的 avcodec 精简构建，但收益有限、维护成本高，不建议。

### 9.2 上游实验性状态

`WITH_FFMPEG_HWACCEL` 标注 `[experimental]`，上游代码存在已知瑕疵（例如 `vaapi_vendor()` 引用了未声明的 `hwctx`，Linux 分支可能编译不过；Windows 分支不走该函数）。实施方案中须：只用 Windows 代码路径、固定 FreeRDP 版本号、不打 `master`。

### 9.3 收益不确定性

硬解后仍有两次数据搬运与一次颜色转换留在 CPU：

- 硬解帧从 GPU 下载到系统内存（1080p NV12/YUV420 ≈ 3.1 MB/帧）
- FreeRDP 内部 YUV→RGB 转成 surface（SSE 优化，仍在 CPU）
- §3.3 的整帧拷贝链路

因此本方案的降幅不保证达到「数量级」。若 P1 实测降幅低于 30%，应按优先级改判，转做 §3.3 的拷贝优化（改动更小、收益确定），而不是继续在编解码上投入。

### 9.4 许可与合规

- 项目自 2026-10-25 起为 GPL-3.0。FFmpeg（LGPL-2.1-or-later，未启用 GPL 组件）可以链接。
- 必须更新 `third_party/components.json`，否则 NOTICES 与关于页与实际分发内容不一致。
- 不得启用 ffmpeg 的 GPL 组件特性（x264、x265 等）——本方案只用解码，不需要编码器，无需引入。

### 9.5 与现有文档的冲突

`docs/rdp-embed-freerdp-plan.md` §5.1 与附录 B 明确记录「首期关闭 GFX/AVC444，规避 OpenH264/FFmpeg 的构建与许可复杂度」。本计划书推翻该结论，理由是场景已从「环回、低帧率、可接受全帧」变为「两路 1080p 持续动态、CPU 已到不可接受水平」。实施时必须同步更新该文档，避免两份结论并存。

## 10. 里程碑

| 阶段 | 交付物 | 依赖 |
|---|---|---|
| M1 | overlay port + 单会话验证（P0） | 本计划书批准 |
| M2 | 双会话真机 + 基线对照（P1） | M1 |
| M3 | 回落验证 + 诊断日志（P2） | M2 |
| M4 | 打包、声明、文档同步（P3） | M3 |
| M5（条件） | 若达标，补界面开关与 AVC444v2 选项 | M4 且 V1 达标 |

M1 结束即可判断方案是否继续，其余阶段不预先承诺。

## 附录 A：证据来源

| 编号 | 来源 | 用途 |
|---|---|---|
| A1 | 本机 `vcpkg/installed/x64-windows/include/freerdp3/freerdp/channels/rdpgfx.h` | codec 枚举无 HEVC |
| A2 | 本机 `.../freerdp/settings_keys.h` | `GfxH264/GfxAVC444/SoftwareGdi` 键存在 |
| A3 | 本机 `vcpkg/share/freerdp/vcpkg_abi_info.txt` | 当前 features = `client;core` |
| A4 | 本机 `vcpkg/ports/freerdp/portfile.cmake` | feature 到 CMake 的映射 |
| A5 | 本机 `vcpkg/ports/ffmpeg/portfile.cmake` | Windows 默认 `--enable-d3d11va/dxva2/mediafoundation` |
| A6 | FreeRDP `CMakeLists.txt` | `WITH_GFX_H264` 推导条件 |
| A7 | FreeRDP `cmake/ConfigOptions.cmake` | `WITH_FFMPEG_HWACCEL` 默认 OFF；`WITH_MEDIA_FOUNDATION` 默认 OFF |
| A8 | FreeRDP `libfreerdp/codec/h264_ffmpeg.c` | Windows 默认 DXVA2、回落软解、hwframe 下载 |
| A9 | FreeRDP `libfreerdp/codec/h264_mf.c` | MF 后端为纯软解、不支持 AVC444 |
| A10 | FreeRDP `client/common/gdi/gfx.c` | `HW_ACCEL = !SoftwareGdi` |
| A11 | Microsoft MS-RDPEGFX `RDPGFX_CAPSET_VERSION104` | 服务端只定义 H.264 |
| A12 | 本机 `C:\Program Files\Yomori\logs\2026-10-31.log` | 现状 CPU/帧率/GFX 状态实测 |

## 附录 B：术语与易混点

| 名称 | 说明 |
|---|---|
| AVC420 | H.264 4:2:0 单流，最省 CPU |
| AVC444 | H.264 4:4:4，双流 + 客户端色度合成，解码量翻倍 |
| AVC444v2 | AVC444 的辅助流省略优化版本 |
| CAVIDEO (0x0003) | 早期 H.264 codec id，与 AVC420 并存于枚举 |
| AV1 (0x0001) | FreeRDP 私有扩展，Windows 不支持，不能替代 H.265 |
| `SoftwareGdi` | GDI 渲染后端选择键，被复用作硬解开关的输入，不可当界面开关 |
| `FREERDP_HWCTX_TYPE` | 覆盖 FFmpeg 硬解设备类型的运行期变量 |
