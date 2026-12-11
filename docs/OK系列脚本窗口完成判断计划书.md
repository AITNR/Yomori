# OK 系列脚本窗口完成判断计划书

## 范围与现状

将 Yomori 目录中 OK 系列的推荐完成判断改为「等目标窗口出现，再关闭 15 秒后完成」。覆盖共用 `oks` 前端的 `okww`、`okgf2`、`okgi`、`okef`、`okkes`、`oknte`、`oketheria`、`okonmyoji`，以及有独立预设的 `okap` 安装版和便携版。各条启动命令沿用各自的参数和超时配置。「跑完不退出」预设需要用户关闭目标窗口后才会结算。

[`frontends.json`](../script-adaptations/frontends.json#L215) 的推荐命令默认等待直接启动的进程退出，[`okap.json`](../script-adaptations/projects/okap.json#L9) 定义了独立的一次性任务命令。`ok-ap.cmd` 还有专用的工作进程接管逻辑，只在直接等待模式生效。切换为窗口模式后，由窗口决定结算时机。

## 窗口匹配和任务配置

1. 将 `ok` 作为目标窗口**所属进程名**的匹配条件，忽略大小写，允许 `ok` 本身及已登记的 `ok` 系列入口名。在实际执行会话中检查窗口 PID 和进程路径，确认窗口属于选中的 OK 项目和安装目录。采样时分别记录更新器界面和脚本主窗口的标题、PID、路径及窗口类。若同一个可执行文件同时承载这两个界面，进一步使用实测的主窗口标题或窗口类区分。`ok-ap.cmd` 的 `pythonw.exe` 宿主使用已有便携包相对路径和 `main.py` 工作入口识别。
2. 复用窗口型预设，给 [`LaunchMonitor`](../winui3/src/Yomori.App/Models/LaunchPreset.cs#L321) 增加可选的窗口所属进程条件，在 [`build.py`](../script-adaptations/build.py#L128) 和 [`ScriptAdaptationPackage`](../winui3/src/Yomori.App/Services/ScriptAdaptationPackage.cs#L86) 同步校验。更新 OK 系列在线适配数据和客户端内嵌 [`launch_presets.json`](../winui3/src/Yomori.App/Presets/launch_presets.json#L219) 中已有的对应预设。独立的 ok-ap 项目按现有在线适配方式提供。
3. 在 [`LaunchPresetResolver.Apply`](../winui3/src/Yomori.App/Models/LaunchPresetResolver.cs#L579) 应用推荐配置时显式写入 `WaitModes.WindowTitle`，让界面的完成判断和实际运行一致。窗口所属进程条件随 [`TaskConfig`](../winui3/src/Yomori.App/Models/TaskConfig.cs#L424) 保存，并传给 Rust [`TaskSpec`](../winui3/agent-rs/src/task.rs#L211)。字段缺省时按原有配置执行。新任务和重新套用推荐设置的任务使用新预设，已有手动配置保留。旧任务可重新选择当前启动参数预设来更新完成判断，无需重新绑定脚本目录。
4. 窗口监控条件存为专用字段，清理继续使用原有进程登记及任务关联 PID。现有的 `window_keywords` 和 `wait_process_name` 也参与清理，直接把 `ok` 写进这些字段会放大匹配范围。日志记录目标关键词、匹配后的 PID 和窗口标题，便于区分更新器与脚本主体。

## 执行和异常处理

- 本地从 [`ScriptRunner.BuildMonitorSpec`](../winui3/src/Yomori.App/Services/ScriptRunner.cs#L2624) 和 [`ProcessHelper`](../winui3/src/Yomori.App/Services/ProcessHelper.cs#L534) 接入，远程从 [`monitor::build`](../winui3/agent-rs/src/monitor.rs#L82) 接入。两端在现有可见顶层窗口枚举中应用相同的窗口归属条件。用户显式切换到其他完成模式时按所选模式执行。
- 更新器先退出时，窗口型 OK 任务继续等待主窗口。复用现有 180 秒探测时长，从更新器退出开始计时，并受已有最大运行时间约束。避免启动器秒退时先被 [`ConfirmLaunchSuccess`](../winui3/src/Yomori.App/Services/ScriptRunner.cs#L1545) 或远端对应分支按 10 秒的启动接力时限判失败。探测期限内一直没有确认目标窗口时，记录启动失败并走已有异常收尾。停止和超时沿用任务既有处理。
- 目标窗口首次出现后进入完成等待。窗口持续消失满 15 秒，只结算一次。窗口在 15 秒内重现则重置倒计时。任务界面和日志保留启动等待、窗口出现和最终结算的状态反馈。
- 「脚本退出后关闭游戏」目前只在直接退出模式生效。窗口模式沿用这一语义，保存的开关值保留，切回直接退出模式后恢复该行为。远程执行需更新到具备同一窗口归属判定的 Rust 会话代理。

## 验证与验收

- 通过 [GitHub Actions CI](../.github/workflows/ci.yml) 校验适配包和 WinUI，随本次提交执行 Rust 会话代理的云端构建与相关验证。核对各 OK 项目的推荐配置、模式序列化往返、旧任务手动配置及非 OK 项目的原有执行行为。
- 本地执行组与远程通道各验证有更新、无更新、更新器立即退出且主窗口迟到、主窗口未出现、窗口短暂消失后恢复、停止和超时。分别覆盖 OK 的 EXE 入口及 ok-ap 便携版。打开标题含 `ok` 的浏览器窗口，同时启动另一个 OK 项目，确认两者都不会影响本轮完成判定或被本轮清理。
- 验收以实际队列和日志为准。更新器退出时队列持续等待。仅本轮脚本主窗口被记录为目标，窗口连续关闭 15 秒后推进一次。未出现目标窗口时产生启动失败记录。各发行包的主窗口识别条件以真机记录核实。
