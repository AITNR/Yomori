---
title: rdp-avc-direct-present-plan
---

<Heading id="8NeeXJUZTMEoh5twFhh8Ol" level="1">
  RDP AVC 直显接管实施计划书
</Heading>

<Heading id="SNta50ekPfKeg9wIyOAHLx" level="2">
  修订记录
</Heading>

<Paragraph id="iniTIkQ4mWbniYByn6oumr">
  本版保持“与 mstsc 齐平”目标，但推翻上一版关于呈现层的核心判断：
</Paragraph>

<NumberedList id="HNOktxyC6TYy2piMNX7Jdm">
  上一版把“呈现层重构、子 HWND flip-model 直连 DWM”定为 S1 前置动作；本版删除该决定及其实施阶段。
</NumberedList>

<NumberedList id="pnDdlnNPXGMuDdtF38ZbmP">
  <Mark bold>本轮核实</Mark> `C:\Windows\System32\mstscax.dll` 的字符串/导入线索包含 `CreateSwapChainForComposition`、`CreateVisual`、`CreateCompositionSwapChain`、`PinCompositionTargetToWindow`、`DCompositionCreateDevice`/`DCompositionCreateDevice2`、`HWndSurfacePresenter`、`HWndSurfacePresenterDComp`、`RdpWin32SurfacePresenter`、`RdpWin32RemoteAppPresenter`、`CRdpSurfacePresenter` 等符号。它表明二进制包含 HWND 与 DComp presenter 相关实现线索，但不能确定真实会话选择哪条路径或是否同时使用。
</NumberedList>

<NumberedList id="QcPNYkspouiKJthNM9tur0">
  <Mark bold>本轮核实</Mark>同一 DLL 的字符串/导入线索包含 `CLSID_CMSH264DecoderMFT`、`CLSID_VideoProcessorMFT`、`MFTOPOLOGY_HWMODE_USE_HARDWARE`、`MFTOPOLOGY_DXVA_FULL`、`CreateVideoProcessorEnumerator`、`GetVideoProcessorCaps`、`D3D11_CREATE_DEVICE_VIDEO_SUPPORT`、`spDecodeDxgiSurface`、`spPresentDxgiSurface`，并导入 `dxgi.dll`、D3D11、`DCompositionCreateDevice`、`dwmapi.dll`。这提示 Media Foundation H.264 硬件 MFT -> GPU video processor 转 RGB -> GPU surface present 是一个值得对照的候选链路；符号证据不证明真实会话必经此链，也不证明 mstsc 未承担回读、复制或其他呈现成本。
</NumberedList>

<NumberedList id="t2tfQV4UwYxrqDf4W0Gh2P">
  上一版 WinAppSDK 头文件核实保留：`Microsoft.UI.Composition.Interop.h` 的 `ICompositorInterop` 只有 `CreateGraphicsDevice`，`ICompositorInterop2` 只有 `CheckCompositionTextureSupport`/`CreateCompositionTexture`，没有 `CreateCompositionSurfaceForSwapChain`；系统 `Windows.UI.Composition` 同名接口不可跨 namespace/ABI 使用。该事实只能证明 WinUI 3 没有额外 swapchain 直挂捷径，不能推出必须采用子 HWND。
</NumberedList>

<NumberedList id="6paLOpOWOSToT6HkPiFwml">
  “SwapChainPanel 与 mstsc 的 DComp presenter 属于同一原语家族，且不产生额外全帧 CPU 拷贝”是推断，未逐 API/驱动核实，不作为独立决策依据。呈现层对照降级为最终兜底，仅在 S1/S2/S3 后残差可归因于呈现时运行。
</NumberedList>

<NumberedList id="4udhtO9tEzk4OMig1UqNlr">
  本次撤回“mstsc 是 HWND 独立 flip-model、Yomori 必须先改子 HWND”的确定性判断。`mstscax.dll` 的 presenter 字符串/导入线索说明二进制中有 composition/DComp 和 HWND 相关实现，不证明真实会话的 presenter 选择、调用时序或性能；不能用表面容器形式直接归因差距。
</NumberedList>

<NumberedList id="r7Aw9TyyQhrEsjNe7qQYpB">
  本次推翻“必须先做呈现层重构才能进入直显”。依据是本轮 `CLSID_CMSH264DecoderMFT`、`CLSID_VideoProcessorMFT`、`spDecodeDxgiSurface`、`spPresentDxgiSurface`、`D3D11_CREATE_DEVICE_VIDEO_SUPPORT` 证据；首先应对齐 GPU 解码 surface、GPU 转色和 surface present。
</NumberedList>

<NumberedList id="6UWRuFuPHciEBQqNoinaoI">
  阶段由 S0-S4 改为 S0-S3：S0 只读取第一成败条件，S1 单路 AVC420，S2 AVC444/AVC444v2，S3 dirty/缩放/光标/并发收尾；S1-S3 均在当前 SwapChainPanel 路径验收。
</NumberedList>

<NumberedList id="uybCVMCxfqqmhKdFRKqInw">
  本轮把 S0 的后端门槛改为“按实际 surface 类型分支验证”：`AV_PIX_FMT_D3D11` 是直接路径，DXVA2/D3D9 surface 必须另行验证 GPU 互操作；D3D11VA 当前解码失败本身不再作为整个直显目标的否决证据。
</NumberedList>

<NumberedList id="CIzgYyiRlE2Xewd6Gno8Ub">
  本轮把“视频渲染 CPU 接近”与“端到端体验齐平”拆成两层验收；mstsc 的 staging/present 是否承担同样成本改为运行时采样问题，不由 `mstscax.dll` 的字符串或导入表直接推断。
</NumberedList>

<Paragraph id="8lPfYDkKYrdQX17XKG316F">
  本轮核实的复现取证命令：
</Paragraph>

<Code id="ismcpmwXFGFrmRbChpWMqE" language="powershell">
  ```powershell
  & dumpbin /imports C:\Windows\System32\mstscax.dll |
    Select-String -Pattern 'dxgi|d3d11|dwmapi|DCompositionCreateDevice|CreateSwapChain|CreateVideoProcessor|MF|spDecodeDxgiSurface|spPresentDxgiSurface'

  strings.exe -n 4 C:\Windows\System32\mstscax.dll |
    Select-String -Pattern 'CreateSwapChainForComposition|CreateVisual|CreateCompositionSwapChain|PinCompositionTargetToWindow|HWndSurfacePresenter|RdpWin32SurfacePresenter|CRdpSurfacePresenter|CLSID_CMSH264DecoderMFT|CLSID_VideoProcessorMFT|MFTOPOLOGY_HWMODE_USE_HARDWARE|MFTOPOLOGY_DXVA_FULL|spDecodeDxgiSurface|spPresentDxgiSurface'
  ```
</Code>

<Paragraph id="K9cUh64AX9t87JltxxQcfr">
  原始输出必须作为 S0/S1 证据附件保存；字符串名不是完整调用时序证明。
</Paragraph>

<Heading id="ynGwZ7x1F2sDcFDzcWnnDv" level="2">
  1. 必要条件与失败边界
</Heading>

<NumberedList id="3NaWi8BvrcAAPVZMWuo75b">
  本文是实施计划，不代表功能已经实现。当前运行时仍以 FreeRDP GDI 为解码输出端；每阶段独立交付、独立验收。
</NumberedList>

<NumberedList id="0XdYrEJnCESbYLMgdYz2CF">
  不改变默认分辨率、帧率上限、画质、音频、输入或任务顺序；不引入 trimming/NativeAOT，不改 UI 框架，不动 Yomori.Agent。保留 GDI 旧路径和 SwapChainPanel 路径。
</NumberedList>

<NumberedList id="IKHFYdt5Q9ky4F49xIaCGO">
  不提出 EmptyWorkingSet、定期 `GC.Collect` 或单缓冲替换 flip swapchain。所有性能数字必须实测，不预设 CPU 百分比或内存收益。
</NumberedList>

<NumberedList id="JrVrBVC3CcUzSRUHDuzCh0">
  第一成败条件由 S0 只读取证，但按实际硬件帧类型分支：记录硬件设备类型、AVFrame format、`hw_frames_ctx` 的 `sw_format`/surface 描述，并验证输出是否能在 GPU 侧被当前 D3D11 设备安全访问。`AV_PIX_FMT_D3D11` 进入 D3D11 直接采样分支；DXVA2/D3D9 surface 进入独立的 D3D9↔D3D11 互操作/共享句柄探针；不能只因为当前 D3D11VA 解码失败就否决 DXVA2 直显。
</NumberedList>

<NumberedList id="oaxMVjJg4am1gaQ9Abfdm5">
  只有在实际 surface 既不能被 D3D11 直接采样、也不能通过已验证的 GPU 互操作访问，或只能通过 CPU staging/回读访问时，才判定本直显路线不可行；不得用 CPU 回读或另建 ycn libavcodec decoder 掩盖失败。GPU 内部格式转换/跨 API copy 必须单独计时，不能伪装成零成本。
</NumberedList>

<NumberedList id="hxrN3m2DRFFAPbLsg0bYdW">
  以下任一条件成立时，齐平目标不成立：S0 所有实际后端分支均为否或原始打印不完整；S1 无可安全访问且有生命周期管理的 GPU surface；S1-S3 后视频渲染 CPU、GPU 帧时间或丢帧三轮上界超过冻结阈值，且差距不能归属于 mstsc 也承担的共享成本；端到端输入响应、图像、光标、resize、换 codec、设备丢失或默认回退验收失败。
</NumberedList>

<NumberedList id="C2m6eCbn2MK1Lw9BCiW0vt">
  总计划书 C2 `winui3/docs/performance-optimization-plan-2026-10-31.md:152-160` 的未验证项由本专项逐阶段验证，不把计划书当实验结果。
</NumberedList>

<Heading id="702KOXFFmXTIboebTXp9Gl" level="2">
  2. 已确认事实与构建前提
</Heading>

<NumberedList id="04sl0rFMnQbgLxVX8ITMlz">
  `winui3/src/Yomori.RdpNative/ycn_rdp.c:2900` 调用 `gdi_init(instance, PIXEL_FORMAT_BGRA32)`；`ycn_rdp.c:711-765` 的 EndPaint 链更新 GDI primary buffer，解码结果最终落 CPU BGRA 缓冲。
</NumberedList>

<NumberedList id="hUlA1D1QkWsP2eMZY52tJD">
  现役 Release `freerdp3.dll` 导入表含 `av_hwdevice_ctx_create`、`av_hwframe_transfer_data`、`sws_scale`/swscale，不含 `av_hwframe_map`。现有硬解仍回读 CPU、CPU 转 BGRA、写 primary buffer、再上传 GPU。
</NumberedList>

<NumberedList id="dZssBvolyE4UgvL9IjW6jC">
  1080p AVC444v2 双流现有搬运估算约 30 MB/帧：NV12 回读 5.93 MiB、转 BGRA 7.91 MiB、primary buffer 7.91 MiB、dirty 快照 0.5-7.91 MiB、Map staging 上传 0.5-7.91 MiB。该值是估算，不是 CPU 承诺。
</NumberedList>

<NumberedList id="ffK7iqNkk4v34VgeeH88Xc">
  native dirty snapshot、dirty pending、持久 D3D 帧纹理只作用于末端快照/上传，不消除回读和 CPU 色彩转换。
</NumberedList>

<NumberedList id="Ic62jcS4MvJEtiD56DVwtq">
  `ycn_rdp.c:405-406` 默认 AVC444/AVC444v2 为 TRUE，服务器常选 codec 15；`ycn_rdp.c:413-414,460-474` 的 `--embed-avc420-only` 用于 A/B。`RdpD3DRenderer.cs:330-331` 有完整 `_frameTexture` -> backbuffer `CopyResource`。`RdpD3DRenderer.cs:162-175` 使用 `CreateSwapChainForComposition`/SwapChainPanel；其与 mstsc DComp 原语的同族关系是推断，未逐 API/驱动核实。`RdpView.xaml.cs:493-507,769-795,810-879` 和 `RdpD3DRenderer.cs:285-331,396-578` 显示当前 UI 线程 16 ms 调度和同步 D3D 路径。
</NumberedList>

<NumberedList id="fZvcuk2X2bgr84dy7vLqWQ">
  FreeRDP 是本仓库 overlay port 构建：`winui3/native-deps/vcpkg.json:1-22`、`native-deps/ports/freerdp/portfile.cmake:1-45`、`tools/build_native.ps1:299-326,421-464`、`Yomori.RdpNative/CMakeLists.txt:43-44,107-119`。允许补丁，但必须成套构建验证部署。
</NumberedList>

<Heading id="PwrdYxUOYb2NJFK5AeU4km" level="2">
  3. 本轮核实：mstsc presenter、解码与 WinUI API
</Heading>

<Heading id="ASfudvbnA09tmxBCRIVYuI" level="3">
  3.1 presenter 与解码取证
</Heading>

<Paragraph id="hVASc4nyr0VDH2gkICb4x9">
  本轮核实对象为 `C:\Windows\System32\mstscax.dll`，命令见文首。字符串表命中 `CreateSwapChainForComposition`、`CreateVisual`、`CreateCompositionSwapChain`、`PinCompositionTargetToWindow`、`DCompositionCreateDevice`、`DCompositionCreateDevice2`、`HWndSurfacePresenter`、`HWndSurfacePresenterDComp`、`RdpWin32SurfacePresenter`、`RdpWin32RemoteAppPresenter`、`CRdpSurfacePresenter` 及相应 failed 错误串。该证据说明 HWND/DComp presenter 并存，不证明任何单一符号在全部会话必经。
</Paragraph>

<Paragraph id="LT7sMJN4UkWCUsDY1zslAT">
  同一 DLL 命中 `CLSID_CMSH264DecoderMFT`、`CLSID_VideoProcessorMFT`、`MFTOPOLOGY_HWMODE_USE_HARDWARE`、`MFTOPOLOGY_DXVA_FULL`、`CreateVideoProcessorEnumerator`、`GetVideoProcessorCaps`、`D3D11_CREATE_DEVICE_VIDEO_SUPPORT`、`spDecodeDxgiSurface`、`spPresentDxgiSurface`，并导入 dxgi/D3D11/DComposition/dwmapi。结论是 Media Foundation H.264 硬件 MFT -> GPU VideoProcessor 转 RGB -> GPU surface present 的符号级链路归因，不是对私有调用时序的断言。
</Paragraph>

<Heading id="Udpx9DsX7jfautC0U0ypKw" level="3">
  3.2 WinUI 3 Composition API 核实及推论边界
</Heading>

<NumberedList id="yrmaZEPQkf8oNW2qBwEVd7">
  Windows SDK `C:\Program Files (x86)\Windows Kits\10\Include\10.0.26100.0\winrt\windows.ui.composition.interop.h:86-103` 有 `Windows.UI.Composition` ABI 的 `CreateCompositionSurfaceForHandle`/`CreateCompositionSurfaceForSwapChain`/`CreateGraphicsDevice`。
</NumberedList>

<NumberedList id="hxRubLkCIYfuhGInS4V12a">
  WinAppSDK 1.8 `C:\Users\AITNR\.nuget\packages\microsoft.windowsappsdk.interactiveexperiences\1.8.260708001\include\Microsoft.UI.Composition.Interop.h:86-109` 的 Microsoft.UI `ICompositorInterop` 只有 `CreateGraphicsDevice`；`ICompositorInterop2` 只有 `CheckCompositionTextureSupport`/`CreateCompositionTexture`。
</NumberedList>

<NumberedList id="Jsr49sNSQrtEpyq57po8I8">
  `Microsoft.UI` `CreateDrawingSurface` 是绘制表面，不等于把任意 DXGI swapchain 直接接入 XAML visual；DXGI `CreateSwapChainForHwnd`/`CreateSwapChainForComposition` 在 `shared\dxgi1_2.h:1693-1705,1761-1769` 存在。
</NumberedList>

<Paragraph id="4nfu42XCHnvSilCsm049ZK">
  \*\*结论：\*\*WinAppSDK 没有已核实的 swapchain 直挂捷径，但这不能推出子 HWND。SwapChainPanel 与 mstsc DComp 机制同族仅为推断、未逐 API 核实；只有后续数据把残差归属于呈现层，才启动第 10 节兜底。
</Paragraph>

<Heading id="fCVsqa7zn3t79n69OVuFmA" level="2">
  4. 与 mstsc 的差距分解表
</Heading>

<Table id="qQ3o1YMBjEtbnicbRakB5A" readonly rowHeader>
  <TableRow id="TOxXNjo7O1A5KxKXnvwXXx">
    <TableCell id="EyePrFkrvDQr82kAnF0NSd">
      <Paragraph id="WCJCWMku5RaCiJow3XpgAA">
        成本来源
      </Paragraph>
    </TableCell>

    <TableCell id="TL1Bcxzco4iPEspf5eJYmT">
      <Paragraph id="HwWGwKLK2HmQQNlOO13bDd">
        本计划是否消除
      </Paragraph>
    </TableCell>

    <TableCell id="enweazRhHpiUsW45zNC2fJ">
      <Paragraph id="TT7vh9AoYGxEtkeLhg3oaq">
        未消除时由谁承担
      </Paragraph>
    </TableCell>

    <TableCell id="yVioBf8IRCRDpQQUPvtWum">
      <Paragraph id="m3BxJAUUxhYTnYTGU6LTK8">
        mstsc 是否也承担
      </Paragraph>
    </TableCell>

    <TableCell id="Q7WHvIIDMejCP1eygffnN5">
      <Paragraph id="7K2KCTAAYOdz94nZdWzRJv">
        取证/验收
      </Paragraph>
    </TableCell>
  </TableRow>

  <TableRow id="SeFHAmDnwAAtmTcSmDCy72">
    <TableCell id="xRRhPXDADe963v21IrLFMv">
      <Paragraph id="MxWxcIdbFHf1jzG5znuk8w">
        网络/TLS/RDP 基础协议
      </Paragraph>
    </TableCell>

    <TableCell id="AN5re7Agb3uj0AMR0QKgxq">
      <Paragraph id="N9cjPhBVAWOHoLYW6ZrOI5">
        不消除
      </Paragraph>
    </TableCell>

    <TableCell id="rGZum83cbWe4xqO99ruecm">
      <Paragraph id="LzQgTwRtQiqTsBpDyXWfVp">
        FreeRDP/native 网络线程
      </Paragraph>
    </TableCell>

    <TableCell id="BzU8F0hAiXHAxhnMN4bqez">
      <Paragraph id="E4K165fehHeQvqwwcrmUXm">
        是
      </Paragraph>
    </TableCell>

    <TableCell id="FkyZqGWRua7EItl5N6vzbQ">
      <Paragraph id="PPIql4iCwfyEkJTurDCBai">
        S0 记录网络与线程 CPU。
      </Paragraph>
    </TableCell>
  </TableRow>

  <TableRow id="S7MWwCmyyvjlW7xSGEGleS">
    <TableCell id="To1Xx9IIkbhuLCUg3gZ9fo">
      <Paragraph id="yLUB7kdZjmJvOwDEjpoaB9">
        RDP/RDPGFX PDU 解析
      </Paragraph>
    </TableCell>

    <TableCell id="rDJG8zoQaXjRlqUPmBrkXD">
      <Paragraph id="F4nWZo6AbV0qiZicFxXQrQ">
        不消除
      </Paragraph>
    </TableCell>

    <TableCell id="CGHvIApeuZcQF4SmShgRMy">
      <Paragraph id="5BnaS4cngzKKhTxmpmyE4w">
        FreeRDP GFX/YCN hook
      </Paragraph>
    </TableCell>

    <TableCell id="q6Xu0GBCEoxgbbj95wrX37">
      <Paragraph id="aVoZT49JOHIv2a2Z9rO7mM">
        是
      </Paragraph>
    </TableCell>

    <TableCell id="tQJaGznUuPMjfxiEnNupIy">
      <Paragraph id="T4dRIeWI9BYIVLyJE3zRcy">
        `ycn_rdp.c:1130-1192,2618-2633` 统计命令、字节、ticks。
      </Paragraph>
    </TableCell>
  </TableRow>

  <TableRow id="b9VMZX359IBybgLjN8EVnI">
    <TableCell id="F2THKKLNjRVSH2OTrlHvaF">
      <Paragraph id="aE1NKIDTnCqFN22LYDMyhM">
        H.264 NAL/SPS/PPS/slice/DPB
      </Paragraph>
    </TableCell>

    <TableCell id="0ZXNO6dulmuXd9hcUk65cF">
      <Paragraph id="Noul7UhV6leBqzz0p2U4Ct">
        不消除
      </Paragraph>
    </TableCell>

    <TableCell id="8mdaG0kOJGlYSSKDSo00Zr">
      <Paragraph id="OLgcX1uEaw1x7hQaP62Y27">
        FreeRDP/FFmpeg decoder
      </Paragraph>
    </TableCell>

    <TableCell id="wksOJeI8iICeHwkoyRBTm2">
      <Paragraph id="NnF3ElVXo9DaXKyzgR83kZ">
        是
      </Paragraph>
    </TableCell>

    <TableCell id="AsOO1zcMoD9MN5GgY3ZnWM">
      <Paragraph id="dOv53ZetcMCmMXbH3PdYnL">
        DXVA 接管边界未核实；不宣称硬解消除比特流解析。
      </Paragraph>
    </TableCell>
  </TableRow>

  <TableRow id="Omnaz75MUDthawy8MWqYWs">
    <TableCell id="uwwLlr4IUYkKPMgZaI6ElS">
      <Paragraph id="lEX8MFLV5rYZiO5x4CuhtQ">
        熵解码/去块滤波
      </Paragraph>
    </TableCell>

    <TableCell id="ycyPnmCxZpY7IjxPBcKzRQ">
      <Paragraph id="35FlSsKjzE16VMzM95c5c6">
        复用现有硬解
      </Paragraph>
    </TableCell>

    <TableCell id="CBP71wF2xOVt6LBDWEe9n6">
      <Paragraph id="MjoXFevR84HZmSa0TWSipt">
        FreeRDP/FFmpeg 实际设备后端
      </Paragraph>
    </TableCell>

    <TableCell id="8R5hZfwGlxI4nfobb5fRLV">
      <Paragraph id="iKtdMcCRPf6Vwv96k4Lvm2">
        是
      </Paragraph>
    </TableCell>

    <TableCell id="WAaMDNgnRogSPFMioFeTU2">
      <Paragraph id="dT5ILXS2xwrYhN0z7XJtgV">
        S0 打印 `av_hwdevice_get_type_name`；`decoder=dxva2` 不足。
      </Paragraph>
    </TableCell>
  </TableRow>

  <TableRow id="gBa3Ew7dBOpzKW5nMd9ZkO">
    <TableCell id="XQhM7U1Skl8iRf1PYgGuLO">
      <Paragraph id="FeMztaFQhhrDTEin7mQvGE">
        mstsc Media Foundation H.264 MFT
      </Paragraph>
    </TableCell>

    <TableCell id="PhXUgQJIDdTAqSWXYjAXhu">
      <Paragraph id="LxLeCv0mcaeVHJakT4j6PV">
        不复制私有实现
      </Paragraph>
    </TableCell>

    <TableCell id="QNm1GlMpVIMohLol2XZ9nx">
      <Paragraph id="nG2g5pqocu6aQ19ivGLGjv">
        Yomori 继续使用 FreeRDP/FFmpeg
      </Paragraph>
    </TableCell>

    <TableCell id="uSX1VdC6LfDiJE489d126Z">
      <Paragraph id="Oy1jm2Hydxtok7CSEbi6oG">
        是
      </Paragraph>
    </TableCell>

    <TableCell id="T0XIBPCJfmRihR0QIjXM9j">
      <Paragraph id="m1OgwQcn5wEOWJDhSGeH2y">
        本轮字符串证据为对照，不当作公开 API。
      </Paragraph>
    </TableCell>
  </TableRow>

  <TableRow id="3GMTzDL5VUzlAmOGG1Frhh">
    <TableCell id="43n6Xq6SAJ4Bm9Vzuegb9p">
      <Paragraph id="GD5HWTsU9TU1Wmwa2Com38">
        GPU surface 回读 CPU
      </Paragraph>
    </TableCell>

    <TableCell id="vcrQMxUjwMTdMpU7ht95zk">
      <Paragraph id="2EtUMtkgHxO7DZOe2BO42Z">
        S1-S3 直显消除
      </Paragraph>
    </TableCell>

    <TableCell id="5lDDOheSUzi9xIyWJiHnnx">
      <Paragraph id="myh4EUYde0kCdZ3fxcG7Hc">
        GDI fallback/strict
      </Paragraph>
    </TableCell>

    <TableCell id="N3l6BLuzbg7HBurzDCW4KJ">
      <Paragraph id="uyEK7Kc8W5QX31IRTPTvLb">
        未知，必须运行时采样
      </Paragraph>
    </TableCell>

    <TableCell id="wYnzmmLX4iu3TwiuMaCs06">
      <Paragraph id="jDURLdKGs4GFv4lwAVdSFk">
        分别记录 `av_hwframe_transfer_data` 与 direct lease 的字节/时间；不能由 DLL 符号推断 mstsc 没有回读。
      </Paragraph>
    </TableCell>
  </TableRow>

  <TableRow id="1Mp3rkoGJLD0YpiQDuxfq2">
    <TableCell id="tHxBUICPu3L1WaouA6iQw4">
      <Paragraph id="kQukDVJAYk8hiuQibmJNP2">
        CPU YUV->BGRA/primary buffer
      </Paragraph>
    </TableCell>

    <TableCell id="XJMHEhqrfwaWYGa29Sgyjg">
      <Paragraph id="Ox7ZS5ix5JtmPkKtr3imPY">
        S1-S3 直显消除
      </Paragraph>
    </TableCell>

    <TableCell id="7IJMgGqDBkbZMB5HVe0rii">
      <Paragraph id="U2XD2LPZPEZDOMLibN1tQX">
        GDI fallback/strict
      </Paragraph>
    </TableCell>

    <TableCell id="FnXOidXjzxNtt2yrQRwxAR">
      <Paragraph id="DhDrlSJMVSvYNl5rJuBz9a">
        未知，必须运行时采样
      </Paragraph>
    </TableCell>

    <TableCell id="q4DSVvQd4tiKTpc8HnwUOO">
      <Paragraph id="nemGmeOjiAzMYsy0T9kQck">
        分别计数 `sws_scale`、primary 写入、GPU 输出，并对 mstsc 做同场景 CPU/GPU 采样。
      </Paragraph>
    </TableCell>
  </TableRow>

  <TableRow id="eXZURgS9eVFlTmAVlj1fCy">
    <TableCell id="RKWqk5PB6RCgWmoVnSZndZ">
      <Paragraph id="Nrssm1TToUfrr6u11LaCaO">
        GPU staging 上传
      </Paragraph>
    </TableCell>

    <TableCell id="WxzbtAcZSIt6DSwZwfHrOa">
      <Paragraph id="rbM7oYkCHu4TSkLokTH3fF">
        S1-S3 直显消除
      </Paragraph>
    </TableCell>

    <TableCell id="SX0pQ75fjosTiNUxubhUHf">
      <Paragraph id="Cb4w6zQxVCQJUQgTfwU4eV">
        当前 panel/GDI fallback
      </Paragraph>
    </TableCell>

    <TableCell id="KW2X6YExfW6GVlaBjJlTL0">
      <Paragraph id="FgZaQ4f2s0SB58QkSdHgCZ">
        未知，必须运行时采样
      </Paragraph>
    </TableCell>

    <TableCell id="vN9xX4jNHA1qctS3sinqI8">
      <Paragraph id="Lf4mIdlI7qdfzVrXqt5mAG">
        Map/Copy/direct acquire/Present 分开统计；`spPresentDxgiSurface` 仅是符号线索，不是路径证明。
      </Paragraph>
    </TableCell>
  </TableRow>

  <TableRow id="pQqN1XGj3YTBOVkgiATFSF">
    <TableCell id="yc4XFJAXrRQyGUCzGIS9QM">
      <Paragraph id="tHL3NGlM6crSABSFxiAbao">
        ID3D11VideoProcessor 转色
      </Paragraph>
    </TableCell>

    <TableCell id="GaIGOjuBOtgVIz9sZCCkNI">
      <Paragraph id="LIlnrweBApbufysBekfilm">
        S1 作为 shader 之外的备选
      </Paragraph>
    </TableCell>

    <TableCell id="09Xfmh8j3XkpHKhNkKTO52">
      <Paragraph id="2nNqf9FIaETEakCold5UDU">
        不支持则 shader，再失败 GDI
      </Paragraph>
    </TableCell>

    <TableCell id="Hjeh7KSGWX1ZSrqAAmD3my">
      <Paragraph id="sqs0clNDh1dSvhHuHahIu2">
        符号证据显示可能存在，实际是否使用未知
      </Paragraph>
    </TableCell>

    <TableCell id="lu8ZpeqkJxaDoR4fEYXscn">
      <Paragraph id="flM12LIuRglBZycaR0LSnW">
        `D3D11_CREATE_DEVICE_VIDEO_SUPPORT`；601/709、limited/full 双实现验收，并记录 Yomori 与 mstsc 的运行时 GPU 时间。
      </Paragraph>
    </TableCell>
  </TableRow>

  <TableRow id="eVeK5LVQrDd93QBzrj8s4Z">
    <TableCell id="0d75hkls87R07WiEEe84ve">
      <Paragraph id="RHyPs0CqDUlv09I8vJixs3">
        每帧 Present/UI 调度
      </Paragraph>
    </TableCell>

    <TableCell id="0yghIDvGn9rmN01ouCotWp">
      <Paragraph id="hWPG7QGXmc6QIfxACvszi6">
        不预先消除
      </Paragraph>
    </TableCell>

    <TableCell id="VAgAdDmZPMnmjukx6AnIzQ">
      <Paragraph id="sHyjQEAaCTCRmIuXo78nX5">
        当前 SwapChainPanel/DispatcherTimer
      </Paragraph>
    </TableCell>

    <TableCell id="WXKiQSyriNG9yH2jeP3OTP">
      <Paragraph id="QgoUSOu0n6htxUlLzdSbWs">
        需按窗口/帧率/可见性实测
      </Paragraph>
    </TableCell>

    <TableCell id="AaBgC00WTV5GATQjNgEkpV">
      <Paragraph id="YE0uwkoKW3DZqNALqQ0IZo">
        `RdpView.xaml.cs:493-507,769-795` 记录 UI wait/Present；不要预先假设双方承担相同调度成本。
      </Paragraph>
    </TableCell>
  </TableRow>

  <TableRow id="W6hdCJxe3FnvXZMNvRNP59">
    <TableCell id="h2yJCvE0lyyyT7Y1A6FTnG">
      <Paragraph id="8XCAW0YhZO9IyCuVx9sJji">
        XAML/DComp 合成层
      </Paragraph>
    </TableCell>

    <TableCell id="wmbG9qYZSXXn6J6QUYIWTt">
      <Paragraph id="AHnvT3vAauJuN8aiPNNCCD">
        不预先判定是否同成本
      </Paragraph>
    </TableCell>

    <TableCell id="4BlBHnka0z0LfS7uiiERmE">
      <Paragraph id="mXIYK8rEpEdJvQFQQQ2oKa">
        Yomori WinUI/SwapChainPanel；mstsc 私有 presenter
      </Paragraph>
    </TableCell>

    <TableCell id="CRIgCilyr2wCdIRvrCYMLc">
      <Paragraph id="DgZBaJdfVkmQWY90X570y5">
        未知，必须运行时采样
      </Paragraph>
    </TableCell>

    <TableCell id="i3bVgfB38nYZ7hzbtGIpCm">
      <Paragraph id="6UBwDiep2cgObKH87X6PUH">
        只有 S1-S3 后残差可归因时，才运行 panel/子 HWND 固定纹理实验；该实验不能证明真实 mstsc 内部调用时序。
      </Paragraph>
    </TableCell>
  </TableRow>

  <TableRow id="ULs6ozX74f4fGX7nKn8evv">
    <TableCell id="kM3MFlPSB6LkLZQKp2bHrM">
      <Paragraph id="aNSuhaTEtK6OYUymH5QQAO">
        光标合成
      </Paragraph>
    </TableCell>

    <TableCell id="KXLtL36titv3TqrC9cNdkW">
      <Paragraph id="xIjDmplt4jy0BvJGKTpPLu">
        S3 独立 POINTER/D3D overlay
      </Paragraph>
    </TableCell>

    <TableCell id="4nuS7f5H074jw2queEFsDY">
      <Paragraph id="bQThMgtTf1WfQ3UDFUBPX8">
        未接管时 GDI
      </Paragraph>
    </TableCell>

    <TableCell id="E8EjOzTSJyVWec3o5yNDEd">
      <Paragraph id="iRyy2tXlpbRHyysvP5yJ4H">
        是
      </Paragraph>
    </TableCell>

    <TableCell id="2VSOb1Wac9vn5pkCdbL6Q8">
      <Paragraph id="4BeUexB2HHNqsvSdFvUcl7">
        shape/cache/position、overlay GPU、坐标误差。
      </Paragraph>
    </TableCell>
  </TableRow>

  <TableRow id="SYXAtRByf1X5kkTsMQ1Vx3">
    <TableCell id="cdzzrtJpJvm1zwiAonb65y">
      <Paragraph id="rFkWUnmanKZaG9sO8LCRQl">
        Yomori TopBar/通知/菜单
      </Paragraph>
    </TableCell>

    <TableCell id="jTb7v5T5iWaTVdHXGmaODL">
      <Paragraph id="PfVJuhn6ERjmWn4cfCQChT">
        不属于 RDP 视频路径
      </Paragraph>
    </TableCell>

    <TableCell id="IDdBPVO8s23dixPWMBSu6y">
      <Paragraph id="CUg8NuDCxRCQzFtNKh6saS">
        WinUI XAML/popup
      </Paragraph>
    </TableCell>

    <TableCell id="s6GjQLRlvK9Tr6cvHdWMXG">
      <Paragraph id="hGcXdHxzYsb5MZ91oZsqTs">
        否
      </Paragraph>
    </TableCell>

    <TableCell id="FEikyxl42QqrbURsf9ViAl">
      <Paragraph id="ue5oWCPx1VhCFyFFgZ1KHb">
        单独列报，不隐藏功能。
      </Paragraph>
    </TableCell>
  </TableRow>
</Table>

<Heading id="fsPv6EyyIIDqXDi2nzA9Gr" level="2">
  5. 齐平的可测量定义
</Heading>

<Heading id="O2LQW3qX7wd53gru1IPK6Q" level="3">
  5.1 视频渲染层接近
</Heading>

<Paragraph id="TQxwwCSNIG2rGLfGzfnseD">
  S0 先冻结同机/GPU/驱动/电源模式、远端内容、分辨率、窗口、DPI、音频/输入和采样时长。Yomori 与 mstsc 必须在可确认的<Mark bold>相同 codec、相同分辨率、相同帧率上限和相同动态画面</Mark>下比较；如果服务器分别协商出不同 codec，结果只能作为不同路径的资料，不能作为“齐平”证据。每种路径连续 3 轮，排除连接和首帧 warm-up，记录 codec/backend/fallback、进程 CPU 时间、实际呈现帧数、GPU 引擎时间、Present、帧时间、丢帧和 DWM 增量。
</Paragraph>

<Paragraph id="0LSFzj4sgk5YMEaRbDQsGt">
  `U_yomori = CPU_yomori_delta / frames_yomori`，`U_mstsc = CPU_mstsc_delta / frames_mstsc`，单位为每帧 CPU 微秒；主比值 `R_i = U_yomori_i / U_mstsc_i`。`dwm.exe` 增量单独列报，不进入分母。S0 由重复性、CPU/GPU 计时误差、帧计数误差和噪声冻结 `epsilon` 及帧时间/丢帧阈值，不预设数值。视频渲染层只能在三轮 CPU、GPU 帧时间和可见丢帧均未超过冻结阈值，且图像逐帧/抽样比对通过时宣称“渲染层接近”；任一指标缺失、帧负载不等价或超界，均不得升级结论。
</Paragraph>

<Heading id="dzwx56VRYu7Ucd7QRIs4Op" level="3">
  5.2 端到端体验齐平
</Heading>

<Paragraph id="MmZorRBlLT13E2pElEnjP5">
  “与 mstsc 齐平”是更强的结论，除 5.1 外还必须在同一远端内容和相同功能配置下验证：首帧时间、稳态帧时间/丢帧、键盘/鼠标输入到远端画面反馈的延迟、光标形状与位置、缩放/DPI、resize、重连、设备丢失恢复、音频（若启用）和持续运行稳定性。输入延迟应使用可重复的事件到画面反馈测量；若当前工具无法得到该测量，必须明确标为未验证，不能用主观“无明显延迟”替代。
</Paragraph>

<Paragraph id="XNXwiUqqobVv5BjiEUDNzN">
  端到端结论需要预先冻结每项允许差异、最小有效样本数和重复轮次，并满足：功能无回归；图像/色彩/光标验收通过；输入/首帧/稳态帧时间处于阈值内；长时运行没有未解释的帧率下降、资源增长、串图、死锁或回退失效。Yomori 的 TopBar、通知和菜单不计入 RDP 视频视口指标，但必须单独报告其对整体交互的影响。
</Paragraph>

<Heading id="FlTP55evCS7wRTXurjAVtk" level="3">
  5.3 不可比情况
</Heading>

<Paragraph id="nIjvjpjY6rdRkv0zFo5QYG">
  mstsc 的实际 presenter、解码器、GPU surface 访问和 staging/present 方式不能由 `mstscax.dll` 字符串/导入表单独确定。若无法让两边使用同一 codec/帧负载，或无法观测关键运行时指标，则只能报告“Yomori 的某条路径在某场景下达到某个性能结果”，不得报告“与 mstsc 齐平”。
</Paragraph>

<Heading id="zmCm2TotziIQ3PPPN45S5W" level="2">
  6. 解码、色彩及双流设计
</Heading>

<Heading id="byNkHF5ieUZYJta4x98trO" level="3">
  6.1 解码 surface 路线
</Heading>

<Paragraph id="6Of4gutnuu5cvHgSmyr6DL">
  保留 FreeRDP AVC/RDPGFX 解码，由 overlay patch 输出有生命周期 lease 的 decoder surface；不在 ycn 另建 libavcodec decoder。入口 `ycn_gfx_surface_command` 在 `ycn_rdp.c:1130-1192`，原实现保存/替换在 `:2618-2633`，当前调用 `orig` 在 `:1169-1170`。bridge 必须携带真实 texture/plane/尺寸/format/surface/codec/frame/generation/dirty/full/色彩元数据，并持有 AVFrame/hardware frame/COM 引用至 GPU 使用完成。当前诊断 patch `native-deps/patches/freerdp-3.32.0-ycn-h264-diagnostics.patch:37-97` 未确认这些导出，均为 S1 门槛。
</Paragraph>

<Heading id="ZXyuqrjCUUQDLmldHR5z6U" level="3">
  6.2 YUV->RGB：pixel shader 与 ID3D11VideoProcessor
</Heading>

<Paragraph id="McrEjE2tU8Qbp3N5Do5oP9">
  pixel shader 为第一实现；`ID3D11VideoProcessor` 为与 mstsc 硬件转色块对应的第二实现，按驱动能力二选一。呈现用 D3D11 device 必须带 `D3D11_CREATE_DEVICE_VIDEO_SUPPORT`，Windows SDK `um\d3d11.h:15011` 已核实；具体 Vortice 映射未核实，不编造 C# 成员名。两种实现分别验 BT.601/709、limited/full、黑白端点、RGB 色条；格式、range、matrix、transfer/primaries 缺失则回 GDI，不能按分辨率猜色域。
</Paragraph>

<Heading id="CXUoElSWH9Hq29ySs7PAU2" level="3">
  6.3 AVC444/AVC444v2
</Heading>

<Paragraph id="d65ggioiD4CgryHGhVEbSX">
  codec 14/15 主辅流按同一 frame/surface generation 和协议 op 配对；按 FreeRDP 3.32.0 实际语义合成，不把两个 NV12 直接相加。两条 lease 独立引用，GPU 使用完才 release；错序/缺流/尺寸或 generation 不一致不输出半帧。复用 `avc444_decode_probe.py --full` 并新增 GPU op0/op1、边缘、丢流、错序和真实服务器样本测试。
</Paragraph>

<Heading id="MMKGlIUSU7IQNGLP0acvzE" level="2">
  7. 帧信号、双路径与回退
</Heading>

<Heading id="BbhLNGecznaqsB4RzaUN0f" level="3">
  7.1 帧信号
</Heading>

<Paragraph id="ELji2rhJCJoynbbFMgODed">
  现有 `_frameSeq` 在 `RdpView.xaml.cs:674-679` 由 EndPaint 关联回调递增，`OnPresentTick` 在 `:785-795` 判重。直显由 bridge 在完整 GFX frame direct surface 可用时发布 `{session,surfaceId,codecId,generation,frameSeq,dimensions,flags}`；`ycn_gfx_end_frame` 在 `ycn_rdp.c:1331-1357` 只有确认所有 SurfaceCommand 完成才可作边界。native 只发布序号，Present 继续遵守当前 UI/D3D 线程契约和 16 ms 上限。
</Paragraph>

<Heading id="4fjP3R1CI434Zu7dabdv3S" level="3">
  7.2 双路径边界
</Heading>

<Paragraph id="2aMnfLAN4LyWJDE8Fs0KS7">
  按 `session+surfaceId+generation` 管理 `GDI -> DIRECT_PENDING -> DIRECT_ACTIVE -> GDI_PENDING -> GDI`。首版 codec 11；codec 14/15 在 S2 验收前 GDI。non-AVC 调原 GDI。codec/尺寸/reset/delete/device 建新 generation；只在完整帧边界切换，同一 frame 禁止 GDI 与 shader/VideoProcessor 混用。
</Paragraph>

<Heading id="X6aAmFryw5QMQAJjbnzhMO" level="3">
  7.3 默认宽松回退及 strict
</Heading>

<Paragraph id="TooMTCSBaL7py0bUyfe6nK">
  默认：关闭 direct admission、释放未被 GPU 使用的 lease、保持上一完整帧、请求 full refresh/IDR。当前失败 frame 可丢弃一次，下一可显示 frame 必须恢复；故障瞬间旧画面或一帧丢失是用户可见规格，不清屏、不出花屏。`orig` 未调用会使 GDI decoder 丢参考链；恢复序列是 full-refresh、服务器完整刷新/IDR、必要时 `ResetGraphics` 重建 DPB，收到匹配完整 GDI 帧后整帧切回。full-refresh/IDR/delete 具体 API 未核实，不编造；下一可显示 frame 未恢复则该环境失败并按现有重连处理。
</Paragraph>

<Paragraph id="T0UPSBfd5DU6CWjyk1FAUq">
  `--embed-avc-direct-strict-fallback` 默认关闭；启用后该 surface 始终走 GDI，保证连续性但承担回读、`sws_scale`、primary buffer 和 staging 成本。不是 shadow transaction，不能作为齐平路径。
</Paragraph>

<Heading id="0jfqg73UmBTBypqIJ0xfL4" level="3">
  7.4 生命周期矩阵
</Heading>

<Table id="jYHnJf1DmV91ZdP8kOn5av" readonly rowHeader>
  <TableRow id="xJzFo97UnCUm5L341gvDao">
    <TableCell id="U4c4T5j1MUTtLe8HU7HJvl">
      <Paragraph id="1ty7ocXmRIsQXjaQsqvuUV">
        事件
      </Paragraph>
    </TableCell>

    <TableCell id="G1J54ELGE5cvEMnXR55wI4">
      <Paragraph id="hw4TwexWRqGkgsZwf484FH">
        处理
      </Paragraph>
    </TableCell>
  </TableRow>

  <TableRow id="uY9LwPKSwlGySb5CM5VzQ3">
    <TableCell id="i9ZmaLMQQgDNZjEGOEJPUE">
      <Paragraph id="c4OMQxtGxMBrEkBvddy9nn">
        多 surface/部分更新
      </Paragraph>
    </TableCell>

    <TableCell id="u5Ix3d6JQayZtYDno7ufaz">
      <Paragraph id="Uo1IPYtOt70yTviWFJFnx6">
        每 surface 独立 lease/dirty/generation/mode；S1/S2 前只收 full-frame AVC420，S3 复用 `ycn_dirty_pending.h:10-59` 扩展 surface/generation；非法区域 full-refresh/GDI。
      </Paragraph>
    </TableCell>
  </TableRow>

  <TableRow id="f78hsQLrIGjQeDw91GdS0Z">
    <TableCell id="0TaXHEcqh0uWlAQJ5e0Qr8">
      <Paragraph id="tn3Zcg0jU360yV83CdfAEG">
        resize/尺寸突变
      </Paragraph>
    </TableCell>

    <TableCell id="gpVXmMryzQBMBausJtFr5X">
      <Paragraph id="xXiyggKDizEIIvU3K9OIhE">
        停止旧 generation，保持上一帧，当前 SwapChainPanel UI 线程建新资源并原子换源；失败回 GDI。
      </Paragraph>
    </TableCell>
  </TableRow>

  <TableRow id="C1pQkqt6mutwvc2gUfAVHo">
    <TableCell id="vlzMduaPEnbLbLZDL33eGV">
      <Paragraph id="Jhe5v9xWCQkUk3xOraXe7p">
        delete/reset/disconnect
      </Paragraph>
    </TableCell>

    <TableCell id="G14V3fe8nmJU6xF81N5pD5">
      <Paragraph id="fPopSKCy1vNue9rEr8wVlk">
        delete API 未核实；撤销发布、GPU 完成后 release；reset 清 generation；断开递增 session generation，遵守 `ycn_rdp.h:79-83`。
      </Paragraph>
    </TableCell>
  </TableRow>

  <TableRow id="IfG1DqhP8jvQbFUamq9J6R">
    <TableCell id="gnXJZq07UoLRSR1aRQPD7T">
      <Paragraph id="L9PCdzAR28i8OGE4Fklw0D">
        设备丢失/codec 切换/资源世代失配
      </Paragraph>
    </TableCell>

    <TableCell id="H6JmGWt35DUgTnNDWfW65R">
      <Paragraph id="fVtFnTyXr6JQEW3AcnzIaO">
        停止 Present、关闭 admission、保持上一帧；AVC\<->PROGRESSIVE/CLEAR 在完整帧边界切换；重建当前 SwapChainPanel，失败回 GDI。
      </Paragraph>
    </TableCell>
  </TableRow>
</Table>

<Heading id="58NNABuRgkyrylILgpR6g0" level="2">
  8. Native ABI 与成套部署
</Heading>

<Paragraph id="3xdzzpwuav3eSvuMHJUMGg">
  沿用 `ycn_rdp.h:1-17,88-106,124-156,231-289` 的冻结 ABI、version/capability/size 门控和 `ycn_graphics_settings_probe` size 约定。新增独立 `ycn_rdp_direct_api_version`、能力位、固定宽度 `YcnDirectSurfaceInfo`、lease acquire/release 和 frame-ready 序号；不改既有 params/callback/结构布局。输入 `size` 不足返回 unsupported，C/C# size/offset 用 static assert、`Marshal.SizeOf`、ABI probe 锁定。FreeRDP patch、native、托管、FFmpeg 必须成套部署；`verify_native_runtime.py` 增加导出、依赖闭包、ABI、D3D11 video-support 和能力检查。
</Paragraph>

<Heading id="xno2ogyt91aVVFIIZNs9RU" level="2">
  9. 分阶段交付
</Heading>

<Heading id="3ueI7s0Cm4v1lnVRocyT0B" level="3">
  S0：基数与第一成败条件只读取证
</Heading>

<BulletedList id="buhzP77FSUSzUdDAta8U2E">
  \*\*范围：\*\*只加诊断，不写渲染代码。`--embed-avc420-only` off/on 记录 codec、CPU、GPU、DWM、帧、dirty、Map/Copy/Present；危险 AVC bypass 仅冻结对照，不进入默认。
</BulletedList>

<BulletedList id="9h52Vl34ew3U5LhYWfIDnS">
  <Mark bold>后端分支清单：</Mark>(1) 打印 `av_hwdevice_get_type_name(device_ctx->type)` 和实际 backend；(2) 打印 AVFrame format；`AV_PIX_FMT_D3D11` 进入 D3D11 直接分支，DXVA2/D3D9 format 进入独立互操作分支；(3) 打印 `AVHWFramesContext->sw_format` 或等价的 surface 描述；(4) 对实际 surface 验证 device/adapter、尺寸/pitch、生命周期、D3D11 SRV/采样；DXVA2 另验证 D3D9↔D3D11 共享句柄/互操作是否成立且不发生 CPU 回读；(5) 记录 D3D11VA 当前失败与 DXVA2 探针结果，不能把二者混为一体。现有 `decoder=dxva2` 不足以证明任何一项。
</BulletedList>

<BulletedList id="WoXVJbtTtAdi7AEaLPL9vp">
  \*\*验收：\*\*半天内完成，附原始打印、DLL/build identity、会话记录和逐项 PASS/FAIL。结果明确标为 `D3D11_DIRECT_PASS`、`DXVA2_GPU_INTEROP_PASS`、`CPU_READBACK_ONLY` 或 `UNSUPPORTED`；只有前两者之一可进入 S1，后两者终止本直显路线。关闭诊断行为不变。
</BulletedList>

<BulletedList id="HwL3Zp8NvmBvPnZLANCo53">
  \*\*回退/风险：\*\*关闭诊断恢复原行为；私有结构读取点必须从固定源码确认，读不到即失败，不跳过门槛。
</BulletedList>

<Heading id="hrL0yEYI08mhqRdmR0Z9k0" level="3">
  S1：单路 AVC420 直显最小闭环
</Heading>

<BulletedList id="yC1O1cl5PoQrBUfOXT5lNA">
  \*\*范围：\*\*S0 通过后实现 FreeRDP overlay surface bridge、D3D11 lease、色彩元数据、pixel shader/VideoProcessor 和 frame-ready；只支持 codec 11 full-frame AVC420，继续当前 SwapChainPanel。
</BulletedList>

<BulletedList id="5GMYEpPgJLmrgri53ZW0vR">
  \*\*验收：\*\*probe 验证 format/plane/device/adapter/尺寸/lease；D3D11 直接面或 DXVA2 GPU 互操作面均不得发生 CPU 回读；两种转色分别验 601/709、limited/full；复用 `h264_decode_probe.py`、`DecodeChecks`、`native_decode_checks.py`、`verify_native_runtime.py`，并做真实 RDP、确认相同 codec/帧负载的 mstsc 对照、resize、重连、设备丢失及当前 SwapChainPanel 的视频渲染层与端到端指标。
</BulletedList>

<BulletedList id="rrK5wnsdOoE4zoKWTuIm9n">
  \*\*回退：\*\*宽松关闭 admission、保持上一帧、请求 full refresh/IDR，失败 frame 丢弃后下一可显示 frame 恢复；strict 始终 GDI。
</BulletedList>

<BulletedList id="6nZKdwkVCkBhwEbU68g2AX">
  \*\*风险：\*\*不可采样 surface、元数据缺失、VideoProcessor 不兼容、lease/fence 或 GDI 参考链恢复失败；任一失败则齐平目标不成立。
</BulletedList>

<Heading id="u50auvOggYPTgKA2skVFQ1" level="3">
  S2：AVC444 / AVC444v2 双流合成
</Heading>

<BulletedList id="BKYdiiMTIMPfKw7WZO7aaz">
  \*\*范围：\*\*codec 14/15 关联、协议 op、frame/generation、双 lease、整帧发布；当前 SwapChainPanel，non-AVC GDI。
</BulletedList>

<BulletedList id="gUGXYGkaie4lq3Ux3HbYG6">
  \*\*验收：\*\*复用 `avc444_decode_probe.py --full`，新增 GPU op0/op1、丢流/错序/尺寸不匹配、lease/reset、真实色度和多帧测试；图像/CPU 基于当前 SwapChainPanel，DWM 单独列报。
</BulletedList>

<BulletedList id="GWE58hK67rCOS96tgzNijR">
  \*\*回退：\*\*任一流失败不提交合成帧，整 surface 回 GDI；不只显示主流。
</BulletedList>

<BulletedList id="rsjWIoyMCoUWAv7rruwesv">
  \*\*风险：\*\*操作码、色度、lease/Present 配对或采样精度导致串色/半帧；阈值未过则 14/15 GDI。
</BulletedList>

<Heading id="b73eHLvTiWao9MlRdxoIZn" level="3">
  S3：dirty 增量、缩放、光标、多画面/多会话收尾
</Heading>

<BulletedList id="6ZEEAvxdkCd1KTL3tseIFh">
  \*\*范围：\*\*当前 SwapChainPanel 下 dirty canonical texture、缩放/裁剪、POINTER、1/2/4/8 画面、多会话及 reset/delete/resize/disconnect/device lost/换 codec。
</BulletedList>

<BulletedList id="BKWSuzbwowZZ3CEEhrCOQb">
  \*\*验收：\*\*复用全部 dirty tests、`DecodeChecks`；增加 dirty 丢失 full、lease/reset、设备重建、pointer、DPI/Viewbox、overlap、串图和并发测试。所有图像/CPU基于当前 SwapChainPanel，附三轮每帧 CPU 微秒、epsilon、DWM 旁证、帧时间和可见丢帧。
</BulletedList>

<BulletedList id="JW2JVtdeuGIt7zB2UpO4TM">
  \*\*回退：\*\*dirty 不确定 full-refresh/GDI；pointer 失败留 GDI；所有权不清整组 GDI；资源/世代失配、设备丢失、尺寸突变关闭 admission 并保持上一帧。
</BulletedList>

<BulletedList id="RUubvqLpVts8XuH9bBCmlR">
  \*\*风险：\*\*dirty/双流不同步、光标坐标、多画面压力、lease 泄漏；全阶段通过前不默认启用、不宣称齐平。
</BulletedList>

<Heading id="ONeEiPx87udot5khHGcgql" level="2">
  10. 兜底：呈现层差异的最终排除
</Heading>

<Paragraph id="KNesGJcKPGPt82l4GSH6jw">
  仅在 S1-S3 全部完成，当前 SwapChainPanel 在冻结的 CPU、GPU 帧时间或可见丢帧阈值上仍未达标，且残差已归因于合成/呈现时启动。独立工具用同机同 1080p 固定纹理、同帧率运行 60 秒，对比当前 SwapChainPanel + `CreateSwapChainForComposition` 与子 HWND + `CreateSwapChainForHwnd`，记录 CPU/GPU/DWM/Present/frame-time/丢帧。差距在噪声内则排除该 presenter 对照路径的显著影响；显著则另立评审。此实验不能证明 mstsc 的真实 presenter 调用时序。工具不进生产包，不改变当前 SwapChainPanel。
</Paragraph>

<Heading id="kCDeSBdMgRxTNn25EgAUXF" level="2">
  11. 最终复核清单
</Heading>

<NumberedList id="ULAVKjmkDkpNMSCWydSiKK">
  子 HWND 不再是前置决定；S0 主线为只读取证，呈现对照仅在 S1-S3 后可归因时运行。
</NumberedList>

<NumberedList id="oNHp6ddB65XzjEkYlwLBx6">
  mstsc 新证据标注本轮核实，给出文件路径、字符串/导入名和复现命令；不夸大为完整调用时序。
</NumberedList>

<NumberedList id="SaKd3MwTwH7sdnOHqP68BB">
  WinAppSDK API 核实保留；DComp/SwapChainPanel 同族关系标为推断、未逐 API 核实。
</NumberedList>

<NumberedList id="tKpbkY02D1oe7R3dQmYvVK">
  S0 按实际 surface 类型附原始打印：D3D11 直接路径和 DXVA2/D3D9 GPU 互操作路径分别判定；`decoder=dxva2` 不作为设备/帧格式或可直显证明，D3D11VA 当前失败也不单独否决 DXVA2 路线。
</NumberedList>

<NumberedList id="2G0ZTH5YFVYExsv8esQxJ4">
  S1-S3 全部基于当前 SwapChainPanel，阶段编号为 S0-S3。
</NumberedList>

<NumberedList id="qn8nhTJu5hbE1Ib0BTgy1S">
  shader 和 VideoProcessor 均验 601/709、limited/full；VideoProcessor 要求 `D3D11_CREATE_DEVICE_VIDEO_SUPPORT`。
</NumberedList>

<NumberedList id="jhwEG3ilfYRIcOCB4i386X">
  默认宽松回退保持上一帧、请求 full-refresh/IDR、最多丢一帧；strict 默认关闭、始终 GDI，不用 shadow transaction。
</NumberedList>

<NumberedList id="qupY9v2XileLtQINigg00d">
  AVC444 按 op 合成，双 lease frame/generation 一致；按 surface 整帧原子切换，禁止半帧混合；GDI 旧路径保留。
</NumberedList>

<NumberedList id="ncSAyBoa2GBLCUdMYxn4xM">
  视频渲染层主判据是同 codec/同帧负载下的每帧 CPU、GPU 帧时间和丢帧三轮上界；DWM 单列。端到端“齐平”还必须通过首帧、输入延迟、图像/光标、resize、设备恢复和长稳测试；epsilon/阈值未冻结或任一关键指标缺失、超界，不得宣称齐平。
</NumberedList>

<NumberedList id="FZbsOCSw8zRbryZSpbfv3T">
  解码失败、设备丢失、尺寸突变、中途换 codec、surface 世代失配均有处理；未核实 API 不编造。
</NumberedList>
KS_DOC_REVIEWS	cozSOuKwkuTTXJzWYAb94i	43995	https://www.workbuddy.cn/space/d/cozSOuKwkuTTXJzWYAb94i
