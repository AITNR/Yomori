# Skydive dev.543 后的 OpenDive 官方通路对齐

状态：用户已确认继续开发并实测。仅交付 PR #49 的 `feat/48-skydive-channel`，不合并、不发布。开发基线 `e6c733649d96f69cee772d205e6402c6332a6caf`。唯一参考 MARYCOMPLEX/OpenDive `ce92d3455ad58a07003ce7226f57e3b81c0dd61d`，沿用现有 MIT 归属。

## 对照事实

- dev.543 真实窗口测试在收到就绪回执前停止，`sky.peer-stage 42`，无 RTC 快照、指令组或投递证据。旧版把参数名包含 `computer` 的多种错误归为同一类，不能确定子字段或原因，更不是已证实的编码、键鼠问题。上游 `src/core/session.rs:738` 在等待创建时收到 `error` 也会结束，不能忽略拒绝继续操作。
- 上游 `src/net/rtc.rs::DllRtcPeer::new` 的 create_v5 实参和 `src/net/signaling.rs:143` 建会函数与本地逐字相同。两次取 offer、中间最长 1500 ms、每 20 ms 检查，`cfg.prompt/model/reasoning`、地址、JSON 类型及认证工作区语义一致。原包 332 文件核验后，使用受限进程、系统注册 DLL、合成空/非空任务和两种语音配置生成四份请求，逐字段与固定提交模板一致。动态 SDP 仅在内存中代入。`SkydiveBackend.ExchangeNativeAsync` 使用原始字节，不重写。未向真实服务提交这些对照请求。
- 已证实的时序差异并不证明能修复阶段 42。上游 Cargo.toml 的 reqwest 开启 http2，`src/net/signaling.rs::build_route_plan/build_http_client/exchange_offer` 首选路由不限制 HTTP/1；本地主控原用默认 1.1。`src/core/session.rs:869` 进入 `CapturePipeline::start` 后先 `configure_video` 再启动编码；本地原在读到首个已编码 V 帧后才配置。后者发生在服务创建会话之后。

## 实施与边界

1. `SkydiveEngine.cs` 只对固定 POST 启用 HTTP/2 优先、兼容协商 1.1。保持专用登录、工作区复查、真实 Yomori 标识、网络设置、禁止重定向与一次发送。记录响应版本数字，不增加切路、重试、账号或首条重放。保留完整 `computer`，不改绘图或预览列表，不加自定义服务的 ready、context、epoch、ROI。
2. `SkydiveLive.cs` 通过私有 P 配置传递已绑定的视频槽尺寸，不进入服务请求。`opendive/session.rs` 按 `encoder.cpp` 同一等比、偶数规则预核对，收到匹配的 `session.created` 后、R 前配置一次；后续每帧复核，失败不发帧。空连接检查无视频配置。保留已有授权、静音、证据和释放屏障，不复用旧图。
3. 参照上游对建会失败和运行期错误的区分，`opendive/session.rs`、收发器入口和 `SkydiveLive` 保持错误即停与原阶段号，增加仅限本地的固定数字分类，区分事件来源、创建前后、明确参数路径和错误原因。只对已知字段、已知枚举作精确分类，未知不猜；不输出正文、会话 ID、任务、账号、令牌、SDP、声音或画面。运行期安全拒绝不跳过。
4. Rust、`DiagnosticChecks/SkydiveChecks.cs`、`skydive_sandbox_smoke.py` 使用固定上游请求夹具和合成输入，覆盖完整 JSON、空任务/非空任务、传输版本、首条唯一、尺寸和错误分类边界。同步测试版日志、协议与验收说明。

## 验收

本地仅静态和非编译检查；编译、编译型测试仅 GitHub Actions。按头提交、运行 ID、测试合并、必要作业与工件校验，核对锁定组件、许可、原包隔离 offer 和清理。云端成功不等于实测成功。

本轮实测授权限一次普通入口、原指定副会话唯一前台空白记事本窗口，使用同构建主控和代理。确认身份、代次、空闲、无未决、停止入口和具体窗口后新建独立一次锁，保留全部旧锁。不得自动安装、重连或注销；若需要设备更新，由本人完成后续接本次授权。不开麦、不选整屏、不保存、不直接注入或补发、不重试。以模型实际产生动作、投递及释放、后续同源新帧和本人确认正文恰好一个 `7` 为验收。若服务拒绝，记录匿名分类后停止；操作效果未知则不计通过。
