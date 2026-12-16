# Issue #26 三月七小助手收尾预设修复计划书

## 问题与范围

三月七小助手的「完整运行」预设 `m7a:main` 按 `main --non-interactive --after-finish None` 启动。三月七小助手会用命令行覆盖自己的「任务完成后」配置。报告者在 v2026.12.10 实测，传入 `None` 时 `StarRail.exe` 留在会话里；改用 `Exit` 后，脚本记录「游戏终止：StarRail」，进程退出。[Issue #26](https://github.com/AITNR/Yomori/issues/26)

本次采用 issue 建议的默认动作 `Exit`。三月七小助手在完整运行结束后关闭游戏，Windows 会话继续运行。变更限于 `m7a:main`，其他三月七子命令各有自己的用途。界面应明确说明预设的收尾动作会覆盖三月七小助手界面里的对应设置。

## 接入点与数据流

1. 同步更新 `script-adaptations/projects/m7a.json` 与 `winui3/src/Yomori.App/Presets/launch_presets.json` 的 `main` 命令。新参数为 `main --non-interactive --after-finish Exit`。在该命令的说明中补充「完成后退出游戏，Windows 会话继续运行」。`script-adaptations/build.py` 用项目文件生成在线数据包，`LaunchPresetStore.Load` 读取应用的内置基线。
2. 在 `LaunchPresetResolver.AppendCommandList` 生成候选时兼容旧适配包。仅当项目为 `m7a`、命令为 `main`、参数等于已知旧默认值时，生成带 `Exit` 及对应说明的候选。候选去重使用转换后的参数。线上已有适配包 v5，高于当前内置 v3，用户断网时也可能载入缓存。兼容逻辑作用于候选，签名校验、缓存内容和在线适配包中的其他项目沿用原有流程。[脚本适配 v5](https://github.com/AITNR/Yomori/releases/tag/script-adaptations-v1)
3. 新建任务仍由 `TasksPage.ScriptCatalog.cs` 的默认应用路径调用 `LaunchPresetResolver.Apply`。任务页仍可从启动参数下拉选择「完整运行」。`Apply` 将候选存入任务的 `UseArgs`、`Args`、`LaunchPresetId` 和 `LaunchPresetRev`，本地执行和通道下发随后使用同一份已保存参数。
4. 旧任务的参数单独保存在 `TaskConfig.Args`。手动编辑参数也可能保留原预设 ID，原样的 `None` 有可能是用户刻意保存的。`TasksPage.RefreshArgsHint` 在识别到三月七且参数是这条旧命令时，显示「`None` 会保留游戏；要在完成后退出游戏，请重新选择『完整运行』」。保留用户保存的参数，由用户明确更新。只想更新参数的用户可取消「同时套用推荐设置」后重新选预设，或直接把 `None` 改为 `Exit`。
5. 本地 `ScriptRunner.RunOneTaskCore` 和 Rust 代理 `run_one_task_core` 已分别输出「脚本路径」和「启动参数」，验收时从这些日志核对实际使用的参数。`game_process` 继续通过现有进程登记及脚本退出清理机制生效。本次由三月七小助手执行正常退出，保留用户的进程清理设置和 `post_task_action`。

## 边界与异常处理

- 保留手动填写的 `Exit`、`None`、其他动作和带额外选项的命令。启动参数关闭时，保留现有的禁用提示与无参数启动行为。
- 内置数据、修正后的在线数据、仍带旧默认值的已验证缓存，都应为「完整运行」提供同一个 `Exit` 候选。旧包中的其他命令以及未来包显式发布的其他参数值按原有规则生成候选。
- 在预设说明中区分 `Exit`（退出游戏）、`None`（保留游戏）和 `Shutdown`（关机）。默认命令只发送 `Exit`。脚本路径无效、版本不支持该参数或脚本执行失败时，按现有启动和任务错误流程处理。

## 验证与验收

1. 本地解析两份 JSON，核对 `m7a:main` 参数与说明一致，并检查差异范围。运行现有 Python 适配数据检查，核对生成的在线数据能提供 `Exit`。
2. 在 `RunnerMemoryChecks` 的 `ScriptAdaptationChecks` 中覆盖旧缓存的 `m7a:main` 候选、已经修正的候选、其他命令与非旧默认命令。确认只对已知旧候选做兼容，应用候选时写入的参数为 `Exit`。通过 GitHub Actions 的 `ci.yml`、`build.yml` 执行需要编译的校验和冒烟验证。
3. 真机升级并重新打开 Yomori。加载 issue 中的旧任务，确认参数仍为 `None`，编辑区说明会保留游戏。重新选择「完整运行」后，确认参数显示为 `Exit`；新建的三月七任务应直接使用 `Exit`。
4. 使用三月七小助手 v2026.12.10，在同一通道且 `post_task_action=keep` 时运行一轮。Yomori 日志应显示实际路径和 `main --non-interactive --after-finish Exit`，脚本日志应出现「游戏终止：StarRail」，在目标会话中确认 `StarRail.exe` 已退出、会话仍在线。旧任务主动保留 `None` 时，启动参数日志照实显示 `None`。

有提交和推送授权时，将用户可见的默认收尾变化以及旧任务更新方式写入 `winui3/CHANGELOG.md`。应用构建、在线适配包发布和真机验证按各自授权执行。
