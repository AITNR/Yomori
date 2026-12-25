# Issue #50：指定窗口激活时保持同一窗口的连续视频

状态：已确认。仅在 PR #51 的 `feat/50-continuous-window-stream` 工作树实施，基线 `c506545`（dev.487 / 3.2.24）。文件路径以下相对 `winui3/`。不合并 #49，不修改录制器项目或当前安装环境。

## 现象与边界

用户提供的 dev.486 / 3.2.23 实测：通道前台输入时连续视频约 29.97 FPS，指定进程时仅等待也断流。主控日志有两次 `frame-pipe.borrow-frame-stopped`；日志没有完整 SML 调用链，不单独用来证明因果。dev.487 没有修改激活路径。

`Services/YomoriMcpServer.Activation.cs::WindowToolAsync` 将 `Retire` 交给 `Services/WindowActivation.cs::ActivateWindowAsync`。能力探测通过后主控先推进 `WindowInputStopEpoch` 并关闭旧管道，随后才发激活。`Services/YomoriMcpServer.Frames.cs::FrameStream.Invalid` 也比较该代次。代理 `agent-rs/src/window_activation.rs::activate` 先重置窗口缓存，随后 `attempt` 才可能返回 `already_foreground`；`window_action_v2.rs::action_v2` 的 foreground 分支即使已在前台也会 `state.stop()`。`session.rs` 的视频存活检查又依赖输入代次。不能仅删除 `pipe.Stop()` 或凭 exe 名豁免。

目标仅限已开启连续视频的 `yomori_frames(pipe_open)` / `yomori_frame_stream(open)`。支持普通按进程激活和带 `window_ref` 的前台激活。未启用连续模式、单槽、控制帧、PNG、普通管道及其他通道保持原行为。不开新外部接口，不向录像提供输入授权，不修改帧率默认值、票据或双槽协议。

## 实施方案

1. **区分输入撤销和视频停止。** `AgentSessionServer.cs` 在连接内新增独立视频停止代次；`CaptureGpuAsync` 的开流探测仍受输入门控和停止保护，在门内取得对应视频代次。`YomoriMcpServer.Frames.cs` 的连续组及 `StartWindowVideoAsync`、`WindowPublisher` 使用新代次验证，普通源保持原判断。`LocalFramePipe.cs` 明确标记连续源，不以设置当前值或状态对象推断。授权、连接和输入代次不从视频代次恢复。`RevokeCaptures`、显式停止、换代及断线同步撤销两类来源；关开设置继续用原取消令牌。开流与激活交错时不得把上一轮绑定移到新连接。
2. **只对可核验的 foreground 请求放行。** 在 `WindowActivation.cs` 原有输入门、采集门、会话和能力检查内，保留控制代次递增、旧普通流及控制帧撤销。`YomoriMcpServer.Activation.cs` 对同一连接已登记的连续组取有界快照（至多 8 个源），按照内部只读绑定区分，不按进程名盲留。新增版本化的代理内部激活校验，沿用现有认证和请求关联，不允许外部传入内部绑定。仅新主控和支持该校验的代理走保流路径，旧代理按原有安全路径处理并提示升级。公开激活返回结构、禁止重试和原超时规则不变。
3. **代理核验与激活。** `session.rs`、`window_video.rs::Sources`、`window_selection.rs` 复用原窗口选择及生命周期跟踪。由代理在同一次串行激活请求内解析唯一目标或明确引用，核对绑定、会话、HWND、PID/TID、进程创建时间、窗口存活、DPI、客户区、访问模式与显卡。先排除无关来源；对匹配源，激活前后复核同一目标和最终前台。`window_activation.rs` 与 `window_action_v2.rs` 保留旧控制缓存清理、租约和前台检查；不因重置缓存而拆掉仍在用的销毁跟踪。已在前台不重复切焦点；确需切回时只允许原本合法的 observe 流保持，前台限定流不能越过失焦限制。不得重定向到同名新窗口或恢复已关闭来源。
4. **成功与失败路径。** `window_input.rs::InputState` 将仅用于 foreground 的控制清理与真正停止区分，所有真正停止路径仍推进视频停止代次。原有 WGC 线程逐帧复核、心跳、停止回执、读者时限和预算不变，不在激活期间等待 GPU 或客户端。主控依据代理确认的匹配绑定保留原 `stream`、读者和共享纹理，未确认的旧组停止。代理选择失败、目标改变、权限不足、异常或不确定回执均不得假报保留；超时不重放激活。急停优先，迟到回执不复活。`restore`、`close`、其他破坏性操作不享受豁免；`list` 保持只读。仅写阶段、原因和诊断编号，不记录密钥、内部绑定、图像或票据。
5. **交付。** 同步代理版本、能力判断、`docs/agent-protocol.md`、`docs/shared-frames.md`、`CHANGELOG.md`。仅更新 #51。在交付消息附简短可复制的录制 Adapter 提示词，按实际目标 FPS 自适应预热，不降低断流检测标准。

## 验证与验收

- `tests/AgentWindowChecks`：模拟能力协商、同目标激活、旧普通流及控制帧失效、多个读者、只预约未借帧、超时、迟到回执、旧代理、并发急停/换代。Rust 单测覆盖已在前台、带引用和真实切焦、同名不同 HWND、进程重建、销毁、租约、关闭及撤销。工作流检查实际执行数。本地仅语法与差异检查；编译、需编译的测试和打包只在 GitHub Actions 执行，核对 PR SHA、作业和工件。
- 真机仅用已确认的专用 `WindowInputProbe motion` 与独立像素读者，不向游戏输入。固定 1080p、30 FPS，先连续读帧，再重复普通激活及带引用激活，仅等待不按键；另测长按、组合键、拖动及合法 observe 切回。每项至少三轮。原 stream 和管道不断、不重开；确认数与源时间递增，绘制号持续变化；动态画面有效帧率至少为同负载基线的 80%，最大空档不超过 max(250 ms, 基线 P99 × 3)。验证旧控制凭证不可用，错误目标、窗口重建、关闭、断线、急停不能继续交付错误或已撤销画面。安装、重连及设备操作须单独满足授权和安全条件；未实测时明确标注。
