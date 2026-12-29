# Skydive dev.544：单独验证 OpenDive 的预览声明

状态：用户已确认只恢复旧版 `previews`，其余沿用 dev.544。仅交付 PR #49 `feat/48-skydive-channel`，基线 `8af143c072fc86c18d1cdb8eab0ec9fe02ca5db4`。

## 证据与范围

dev.544 普通记事本窗口实测协商 HTTP/2 后，在等待 `session.created` 时收到 `error`；`sky.peer-stage 42`、`sky.peer-rejection 100 count=500` 对应 `computer.previews`，未指定数组项或已知原因。没有收到操作组或投递键鼠。不能证明是 `ink` 单项不受支持，也不能把 dev.542 建会成功视为任务成功。

唯一参考 MARYCOMPLEX/OpenDive 的 `src/net/signaling.rs::build_bootstrap_payload`。以 `ce92d3455ad58a07003ce7226f57e3b81c0dd61d` 为基准，仅 `session.computer.previews` 采用 `a5ab2084ee5e2ef029bcac5bb662a683be9431a6` 的 `["label_text"]`，不回退整个文件。同步注明 MIT 来源。

## 实施与边界

- `winui3/skydive-rs/src/opendive/signaling.rs` 只改一行。主控 `SkydiveLive` → P → `session.rs::run` → O → `SkydiveBackend.ExchangeNativeAsync` 仍原样提交一次。首条文字、空任务、后续追加、模型、认证、HTTP、RTC 和控制授权不变；`drawing.supported` 的 `ink`、11 项绘图、`annotations.clear`、预览解析与拒绝诊断均保留。没有开关、重试或第二套请求。
- 同步 `winui3/tests/skydive_bootstrap.json`，补 Rust 回归区分预览与绘图。更新 `third_party/opendive/NOTICE`、协议及测试版更新日志。拒绝、断线、目标变化或未确认释放按既有规则停止，不更换账号或目标，不输出请求、SDP、服务原文等敏感内容。

## 验证与验收

1. 逐行核对两个固定提交与 dev.544；请求样本除预览数组外深度相等。只做本地非编译检查，编译与编译型回归由 GitHub Actions 完成；核实 PR SHA、运行、必要作业、安装器版本和摘要。
2. 核验新旧包后使用受限进程生成空/非空合成任务 × 两种语音设置的离线请求；除动态 SDP 外逐项比对，唯一变化必须是 `session.computer.previews`。不联网提交测试样本，不采集设备。
3. 本人安装同构建主控和代理、重新连接并准备原副会话唯一前台空白记事本后，复核身份、代次、无未决、停止入口，使用新的一次性锁，仅测试一次普通窗口任务。不开麦、不选整屏、不保存、不补发。区分建会、首帧、模型动作、实际投递和释放、同来源后续新帧与本人确认的应用效果。正文恰好一个 `7` 且上述证据齐全才通过；服务仍拒绝则保留数字分类，不再次建会。
