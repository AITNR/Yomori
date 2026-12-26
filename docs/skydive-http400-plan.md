# #48 / #49 · 修复 Skydive 实时握手 HTTP 400

状态：已确认。基线为 PR #49 `ed0b4c3251096a0b0ddc8ff2725337f7a5a92f24`，Actions #512 测试合并 `04b7b8a810ec82d4f2df226a4916d138e4a6200d`。延续 [实时接入方案](skydive-marycomplex-opendive-plan.md)，不改变悬浮岛、收费路径、账号、通道和控制权限。

## 已核实的失败点

2026-12-27 01:53:53 本机安装版 `dev.512` 的「设置 → Skydive → 测试实时连接」在 `sd-fast / low` 返回 `sky.signal-http 400`、`codex.settings-operation 525`。`SettingsPage.Skydive.cs::ReadSkyAccountAsync` 调用 `SkydiveLive.RunAsync(null, …)`；本机已生成 offer 并通过登录预检，`SkydiveBackend.SendAsync` 在非成功分支只读状态码，未解析响应错误。没有进入应答应用或数据通道打开阶段。历史日志无法还原具体拒绝原因；断开的副会话和旧测试窗不参与该路径。

唯一同类参考 [MARYCOMPLEX/OpenDive 固定提交](https://github.com/MARYCOMPLEX/OpenDive/blob/a5ab2084ee5e2ef029bcac5bb662a683be9431a6/src/net/signaling.rs#L144)。参考实现也允许 `input: []`。双方的 `computer` 能力声明、RTC 实现及 SDP 有差异，尚不能据此认定哪个字段错误，亦不能断言账号无权限。

## 修复步骤与数据流

1. **在不更改请求的情况下定位。** `winui3/src/Yomori.App/Services/SkydiveEngine.cs::SendAsync` 保留 HTTP 状态和原有 `SKY-525`，仅在 400/422 分支尝试读取受限错误体。使用原取消令牌、20 秒总时限和额外短读取预算，最多 16 KiB、JSON 深度 8。只在内存对 `error.code/type/param`、`error.message`、`error_description` 以及结构化参数错误做白名单匹配，输出固定的原因与字段枚举（模型、推理强度、输入、计算机能力、传输、SDP、未知）。不接受服务器提供的地址、指令或配置。未知、冲突、重复键、截断、超限、非 JSON、读取超时都退回原 HTTP 数字和未知类别；用户主动取消则立即退出。禁止输出正文、服务端自由文本、请求头、令牌、工作区、SDP、候选地址、图片和任务。
2. **以实际拒绝证据修正请求。** 通过现有设置页无任务测试，或等效的同构建已核验程序集，以同一专用账号、`sd-fast / low` 发起一次诊断握手。`SkydiveEngine.cs::ExchangeAsync` 分离请求构造和应答校验，逐项比对字段名、类型、嵌套、空值与支持的能力。若证据指向 SDP，检查 `winui3/skydive-rs/src/main.rs::offer` 与 `SkydiveEngine.cs::VideoOnly` 的媒体方向、H.264、数据通道协商和实际候选是否可用；只调整证据指向且能真实支持的字段。不要伪造官方身份、虚报键盘/绘图能力、恢复旧目录依赖、启用麦克风、跟随重定向、自动重试、轮换账号或切换模型。若服务明确拒绝资格，或没有可归因证据，停止并报告，不批量试参。
3. **保留安全与成功判定。** `SkydiveLive.cs::RunAsync` 仍需确认会话、工作区、模型、无音轨 SDP、沙箱收发器应用应答及有序数据通道打开。`CodexRpc.cs::CodexFailure` 及 `SettingsPage.SkydiveSession.cs::BeginSky` 只承接本地固定提示和数字码。无任务连接不获取窗口、不传图、不产生输入，结束必须回收作业。若问题只涉及信令，不改 GPU、FreeRDP、MCP、控制白名单或系统代理。

## 验证与交付

- `winui3/tests/DiagnosticChecks/SkydiveChecks.cs`：模拟上述参数拒绝、未知错误、畸形与超限、超时取消、包含敏感哨兵的响应，检查 UI 及日志不含原文；保留 401/403/429 和重定向分流、拒绝音轨、模型改派、换号、一次调用仅一次 POST。对确认的根因新增修复前失败、修复后通过的定向用例。
- 仅在隔离工作树修改 #49，同步 `winui3/CHANGELOG.md`，本地只做非编译检查；编译和回环通过 GitHub Actions，核对运行 ID、head SHA、测试合并 SHA、包摘要、沙箱启动和清理。未经另行授权不覆盖本机安装、不重新连接 gamer2、不启动实际控制。
- 确认后最多一次诊断握手；仅在确认并修正具体请求差异后，使用修复构建再做一次无任务验证。均可能占用订阅额度，均不上传画面、不开麦、不发键鼠，不自动重试。**只有真实应答通过校验、数据通道打开并清理成功，才算修复握手**；错误细分、HTTP 2xx 或离线回环单独通过均不算。后续视频和窗口操作需另行预览授权。

## 诊断 173 · 音频协商兼容性验证

#514 的未改请求实测为 HTTP 400 / 173（音频相关、无效或不符），不是服务端要求开启麦克风的证据。#513 的分类器会将 SDP 父字段和音频子项互相抵消。仅调整协商：以没有发送轨的 transceiver 在生成 offer 前切换到 `inactive`，音频仅保留 Opus 描述；不创建音频源、采集、播放、音频 IPC 或可发送轨。主控和收发器均拒绝音频被启用，主控同时验证视频发送方向、回包接收方向和数据通道。验证配置、身份、授权、HTTP 地址及任务字段不变。若服务仍拒绝，不打开麦克风或伪造可用能力。真实数据通道及清理通过才认定握手修复。
