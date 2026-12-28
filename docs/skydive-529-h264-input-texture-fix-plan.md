# Skydive dev.529：修复 H.264 首帧输入纹理，区分编码错误与 SKY-403

状态：已确认。仅交付 PR #49 `feat/48-skydive-channel`，基线 `8cf917dcb80176ebaf726e45f58843fa166d238e`（Actions #529，测试合并 `82ab0ca5a2852da60aa0137aeac4fb97ca0faa93`）。

## 现场依据与范围

- 安装目录的主程序、原生组件、收发器及部署代理与 #529 工件一致。顶栏记录 `sky.header-drive 403`。`CodexRpc.cs` 中 403 是本地未分类异常，HTTP 403 另映射为 522。缺少原生返回值，不能据此断言现场只有一种原因。先前空任务建会 `drive=null` 不打开视频槽，因而没有覆盖本次缺陷。
- 用 #529 原版 `YomoriSkydive.dll`、同适配器及 1920×1080 合成 BGRA 纹理离线复现：单独 `D3D11_BIND_SHADER_RESOURCE`（0x08）时，独立的 `CreateVideoProcessorInputView` 和实际 `sky_encode_v2` 均返回 `0x80070057`，编码器未初始化；私有输入绑定为 0 时视图创建成功，合成纹理对照连续输出三帧 1280×720。该对照尚不是修复后生产共享纹理链路的验收。[微软接口约束](https://learn.microsoft.com/windows/win32/api/d3d11/nf-d3d11-id3d11videodevice-createvideoprocessorinputview)。
- 只修本机 GPU 视频编码与脱敏诊断。不改 OpenDive、官方 RTC、登录、协议、语音、代理和键鼠逻辑，不改 #51 发布器、共享 FreeRDP 运行库或其他取帧消费者。保留 10 FPS、最长边 1280、同显卡硬件编码；不回退 CPU 编码、截图或其他显卡。

## 改动与数据流

1. `winui3/src/Yomori.App/Services/DirectFrameSlot.cs` 及 `WindowGpuCapture.cs::OpenVideoSlot/ReadVideoAsync` 保持原样。代理写入共享 BGRA 纹理后交还键控互斥锁；主控确认帧来源、时效和租约后，通过 `WithVideoTexture` 在持锁期间调用原生编码器。共享输入保留原 `ShaderResource`、共享句柄、ACL 和互斥锁，避免改变其他读者的行为。
2. `winui3/src/Yomori.SkydiveNative/encoder.cpp::Encoder::init` 只为内部 `input` 构造独立描述：保留源宽高、格式和兼容的采样布局，要求生产路径的单层、单样本 BGRA；使用 `D3D11_USAGE_DEFAULT`，`BindFlags=0`、`MiscFlags=0`、`CPUAccessFlags=0`。不要更改传入纹理或给共享源追加 RenderTarget。保持 `CopyResource → 可见性检查 → VideoProcessorBlt → NV12 → Media Foundation H.264`。16×16 亮度探针仍用只读 staging，NV12 输出仍需 RenderTarget。首次创建和关键帧请求后的重建走同一逻辑。
3. `encoder.cpp::sky_encode_v2` 保留旧 ABI，与新增带阶段输出的入口共用一份实现。新入口用固定整数区分设备/视频处理器、私有纹理、输入视图、硬编枚举与配置、像素检查、颜色转换、编码输入/输出和结果校验。失败保留原 HRESULT，不发布半初始化句柄；异常和超时仍走现有释放路径。`winui3/src/Yomori.App/Services/SkydiveLive.cs::EncodeTexture` 使用同构建新入口，分别检查返回码、长度和尺寸，失败即停止，禁止提交无效视频帧，不重发任务。
4. `Services/CodexRpc.cs::CodexIssue` 分配未占用的编码错误编号；`SkydiveLive.cs` 用固定事件名和白名单阶段、HRESULT 数值写本地日志。`Views/MainWindow.SkydiveHeader.cs` 复用已有编号及提示显示，区分输入视图失败、硬编不可用和无效输出，不影响其他 `403` 或 HTTP 处理。禁止记录画面、任务、设备标识、凭据、原始异常及服务数据。同步 `winui3/CHANGELOG.md`。

## 验证与验收

- 新增 `winui3/tests/skydive_encoder_smoke.py`：只创建合成纹理、调用同次构建 DLL。按生产参数创建 D3D11 视频设备、1920×1080 BGRA 共享纹理（`BindFlags=0x08`、共享 NT 句柄及 keyed mutex），按写入/消费顺序持锁拷入已知非黑图，再调用生产编码入口。禁止只用无绑定的假源替代。验证连续至少三帧、首帧 IDR、非空 Annex-B、正确输出尺寸、递增时间戳、释放并重新初始化；另测无效输入被拒且阶段可识别。测试不打开桌面、麦克风、网络或实际副会话。
- `.github/workflows/build.yml` 在现有原生组件构建后检查导出、描述约束及离线回归。无可用硬件编码适配器的云端明确报告硬件测试未覆盖，不能把编码失败当作跳过。保留原有沙箱、诊断及打包校验。本地只跑无需编译的检查；所有编译均在 GitHub Actions。
- 仅在隔离树提交、快进推送 PR #49；核对运行 ID、head SHA、作业、工件摘要、安装器版本及主程序集内嵌原生哈希。用同次 CI 原版 DLL 在复现机器上执行严格硬件测试，必须以原 0x08 共享源通过连续编码和重建；若失败，按首个阶段和 HRESULT 继续定位，不宣称已修复。
- 不自动安装、重连、采集真实画面、开麦、输入或在线建会。此前的一次建会授权已使用。真实端到端验收由用户更新后在无敏感内容的独立副会话进行，核对首帧、帧数持续增长、停止后不再发送。离线编码通过不等于服务已收到实际视频。
