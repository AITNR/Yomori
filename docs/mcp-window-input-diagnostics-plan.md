# Yomori 窗口输入 v2：投递与帧时序诊断计划

基线：主控 2.6.6-dev.367，提交 `6570f51`，代理 3.2.15。本文是审查与实施提案，新增字段尚未上线。

## 证据与范围

- 现场反馈两次点击分别保持 62.234、61.211 ms，按下前及松开后坐标匹配。一次未观测到目标变化，另一次前两张新帧内容未变，随后发生变化。现场日志能核实代理版本、连接和采集启动，缺少这两次操作的逐事件记录、源时间和目标窗口消息。不能从结果反推输入丢失、采集缓存或目标程序处理耗时。
- `winui3/agent-rs/src/window_capture.rs` 的 `PhysicalPixels`、`hit`、`pointer_position` 使用物理客户区、根窗口命中、前台和系统光标采样。`desktop.rs::window_pointer` 扣除虚拟桌面原点后归一化。以 floor(n × 边长 / 65536) 逆映射，1920×1080、3840×1080、6400×3600、1366×768、2560×1440 逐轴 24054 个样本（含负原点）无差异，仅是算术核查。保留坐标算法，真机另验。
- `desktop.rs::submit_native_inputs` 要求 SendInput 返回数与请求数一致；`window_click.rs::begin_click/release_due` 分别单发 down/up。成功仅表示进入系统输入流。GetCursorPos 不是窗口消息回执；前台、捕获对象或位置在两次采样间可变化。现有 release_position 以原绑定矩形换算，不能排除窗口在释放附近移动。`window_input.rs::tick_with/stop_at` 在租约锁内检查并清理，失败保留持键重试。`session.rs` 中全局 abort/release_all 还会调用 `desktop::release_all` 无条件发三键 up，与定向 stop/正常 close 不同；没有证据表明现场走此路径。单独测试，未经验证不删全局安全清理。
- `AgentSessionServer.cs::ValidateClick/WindowInputAsync` 和代理只为成功点击记录释放序号，move 只回读一次位置。`window_gpu.rs::gpu_frame`、`window_gpu_v2.rs::gpu_v2` 取 max(请求采样 QPC, 输入下界)，`frame_clock.rs::Candidate::new` 拒绝小于或等于下界的源时间。`frame_export.rs::next_until` 从同一 WGC 帧取时间和纹理。时间递增不代表内容变化。串行调用时请求采样通常已经更晚；移动序号的价值主要在可追踪、同源校验与拒绝误关联，不是承诺加速。

## 建议实施顺序

### P0 受控窗口建立独立证据

先在隔离副会话使用自有测试窗口，记录窗口线程收到 WM_MOUSEMOVE、按钮按放、焦点/捕获变化、客户区坐标及绘制序号的 QPC；窗口按测试事件改变可见标记。以测试运行号和事件顺序对齐代理与源帧。设「立即绘制」「收到按放但延后多次绘制再更新标记」「收到但不改内容」三组对照。测试窗口不拦截其他窗口、不注入其他进程，不把业务判断放入主控。若无法独占输入，停止实机阶段。测试前明确会话、窗口及租约所有者；不隐藏查看器，不回退主桌面，不改权限。

### P1 显式协商与输入证据

1. 在 `AgentSessionServer.WindowInputAsync` 保留现有 v1/v2 探测和字符串；仅已协商 v2 时按需查询独立只读扩展能力，代理 `session.rs` 返回版本化能力对象。旧代理不支持时只禁用扩展，探测超时不派发扩展输入，不把失败当成已支持。按连接代次缓存，重连清空。`YomoriMcpServer.cs` 的 capabilities 拟新增 `input_diagnostics`、`move_frame_sync`、`frame_diagnostics`。不改变 `input_frame_sync` 现有点击语义。
2. `WindowInputArgs`、工具 schema、`AgentProtocol.cs` 手动序列化和 Rust `proto.rs` 同步增加可选 `diagnostics: true`（仅 move/click 及受支持的控制帧 acquire）。拒绝重复、无关或未协商字段。默认不增加额外采样。通过现有 data JSON 和主控白名单透传 `diagnostics` 子对象；不改变旧成功校验与错误 delivery、cleanupConfirmed。
3. `BoundWindow` 在同一 DPI 上下文复核身份与客户区，按下前及松开后独立记录 `foreground_verified_before/after`、`position_verified_before/after`、`window_geometry_changed`、`pointer_drift_px`（相对请求坐标欧氏距离）、`down_dispatched`、`up_dispatched`、`interrupted`。用目标 GUI 线程的 GetGUIThreadInfo 将捕获状态归类为本窗口树、其他、该线程无捕获或未知；不推断全系统捕获归属。读取失败、坐标基准改变或无法辨识则 null；不输出 HWND、PID、令牌、窗口名或像素。用 OS 调用结果而非坐标推断投递。中断、拒绝、失败均区分未尝试、失败和未知。释放优先，绝不为补采样推迟 up、重发 down 或吞掉失败。
4. `window_input.rs::execute` 在 move 的 SendInput 成功返回后、通知和回读之前采 QPC。用已有输入锁分配递增序号；主控和代理分别保留最近一次 move 与最近一次成功 click，避免新 move 覆盖旧客户端可用的点击记录。move 拟返回 `input_sequence`、`moved_at_100ns`、`moved_at_us`、`clock`。时钟失败不得补发，明确同步不可用。可在后续确认控制帧、按下前再次采样，与 move 样本比较并报告采样时间与偏差；仅证明这些时点，不声称持续稳定。无固定 sleep。
5. `session.rs`、`WindowFrames`、`AgentSessionServer.CaptureGpuAsync`、`YomoriMcpServer.Frames.cs` 将输入记录按动作、代次、租约、窗口、GPU 源令牌和控制槽所有者关联。复用 `after_input_sequence`，move 下界为移动投递完成，click 下界仍为释放。旧 move 序号遇下一次移动或点击失效，关闭、停止、断线、过期、失焦清理均撤销。读取、交付和确认均复核；保留 `after_seq`、单槽归还和确认，拒绝只读、CPU、桌面及跨流请求。无合格帧按预算超时，不退缓存。

### P2 计时与低延迟评估

- 复用 `FrameTimings.cs` / `YOMORI_FRAME_TIMING`，先补 `session.rs` v2 分支和 `window_gpu_v2.rs` 向 `WindowSource::next` 传 CaptureTimes，保留旧五项数组。独立协商的扩展对象记录 `queue_us`、`dispatch_us`、`capture_wait_us`、`source_to_dequeue_us`、`copy_submit_us`、`frame_delivery_us`、`input_to_source_us`。以 100 ns 整数差再换算微秒；首张实际交付的合格帧不等于系统产生的第一帧。PNG 无计时项返回未知。主控 Stopwatch 记录取帧与确认 RPC、槽锁等待、复制提交；客户端自行量 acquire/release 端到端往返。RPC 包含代理工作，不能相加；主控与代理不直接混减不同单位时钟。Copy/Flush 调用耗时不称 GPU 执行时间，真 GPU 耗时另用受控跟踪。
- `DirectFrameSlot.cs` 的 D3D11 路径两端有 keyed mutex 和提交，常驻同槽复用；WGC 失败或空闲可重建，PNG 独立建槽。不要把 CPU 读回路径归因给 D3D11。当前同一代理单线程等待新帧，控制槽还需归还确认。先分冷启动和预热，固定尺寸、适配器、负载与可见条件，每组至少 100 个成功样本，报告 P50/P95/P99、超时和重建数。若 RPC 占比显著，另评估合并归还与下一次请求，保留先确认后授权及失败分离；有输入决策间隔时不预取旧帧。暂不采用只读双槽替换控制槽、不移除锁或 Flush。

## 验收与交付

- `window_input::tests`、`proto::tests`、帧时钟测试覆盖按放失败与重试、停止竞争、旧计时器、时间相等/前后、移动与点击序号共存、无效源和断线。`winui3/tests/AgentWindowChecks` 覆盖新旧交叉、未协商拒绝、空字段、超时不重放、失败不推进观察。MCP HTTP 验证 schema、权限和错误结构。新增用例纳入 Actions，所有编译均在云端执行。
- 受控窗口另验多 DPI、负原点、四边、遮挡、窗口移动、捕获转移、短暂失焦、停止/断线和稳定画面。能记录系统接受、窗口收件、首次绘制与首张可见帧四类独立证据；不以两帧未变判失败。未获独占授权时不操作现场。
- 确认后实施，按授权提交，更新窗口 MCP、共享帧、代理协议和测试版更新日志。未验证性能收益不作承诺；不增加应用专属逻辑或自动重试。