# ok-ap 系列归类与日志路径修正计划书

## 现状

[`script-adaptations/projects/okap.json`](../script-adaptations/projects/okap.json) 没有声明 `frontend`。[`TasksPage.ScriptCatalog.cs` 中的 `FrameworkName`](../winui3/src/Yomori.App/Views/TasksPage.ScriptCatalog.cs#L45) 因此显示「独立项目」。同一配置把根目录的 `logs` 列在首位，脚本摘要直接显示第一个候选，本地目录探测也会优先选中已存在的根目录 `logs`。[`LaunchPresetResolver.ResolveLog`](../winui3/src/Yomori.App/Models/LaunchPresetResolver.cs#L355) 目前仅在明确绑定 `ok-ap.cmd` 时优先使用嵌套目录。按用户提供的安装布局，任务日志在 `ok-ap\data\apps\ok-ap\working\logs`。

## 改动与数据流

1. 在 `okap.json` 声明 `"frontend": "oks"`，接入 [`frontends.json`](../script-adaptations/frontends.json#L214) 中与 ok-ww 共用的 ok-script 前端。添加脚本和任务摘要复用现有「ok-script」标签。项目 ID 继续使用 `okap`，保留两个启动入口、项目首选命令 `-t 1 -e`、窗口完成判断和下载信息。接入后，现有候选合并会把公共的 `-t 1` 作为额外的手动选项。同参数的公共 `-t 1 -e` 由项目首选命令去重覆盖。
2. 将项目的 `log.dirs` 改为单项 `data/apps/ok-ap/working/logs`，继续精确匹配 `ok-script.log`。项目日志配置优先于 `oks` 的通用配置。推荐的完整路径以所绑定的 `ok-ap.exe` 或 `ok-ap.cmd` 所在目录为起点。本次从已有在线适配数据入口交付。当前内置快照未收录 `okap`，按现有流程在后续更新离线基线时纳入已发布的数据。
3. [`SetCatalogScriptPath`](../winui3/src/Yomori.App/Views/TasksPage.ScriptCatalog.cs#L522) 调用 `ResolveLog`。本机绑定可探测实际目录，远端绑定和首次启动前使用已知的唯一相对目录生成推荐。`ScriptSetup.Bind` 将推荐写入任务日志字段，供本地和远端任务启动时采集。 [本地采集](../winui3/src/Yomori.App/Services/ScriptRunner.cs#L274) · [通道代理采集](../winui3/agent-rs/src/runner.rs#L576)

## 已有任务与异常处理

- 适配更新后，已有任务若仍保存旧路径，在「任务编排 → 外部脚本实时日志」检查目录，点「套用推荐值」后保存，从下一次运行开始使用。该按钮只应用日志设置，可保留任务已有的启动参数。用户手工配置过的日志路径沿用现有保护，按用户操作决定是否套用推荐。
- 安装根目录只存在旧 `logs`、嵌套目录还未生成或远端目录无法在主控探测时，推荐均指向 `data\apps\ok-ap\working\logs`。如果脚本运行后仍无日志，检查绑定入口所在目录以及目标会话是否实际生成 `ok-script.log`，并查看采集提示中的完整路径。

## 验证与验收

1. 运行 `python -X utf8 script-adaptations/build.py --show okap okww`。检查聚合数据中的 `okap.frontend` 为 `oks`，日志目录只有一项，模式为 `ok-script.log`。ok-ww 日志仍为 `logs\*.log`。适配包的客户端校验由 [GitHub Actions CI](../.github/workflows/ci.yml) 执行。
2. 使用包含修正的适配包，在「添加脚本」或「设置 → 版本更新」检查脚本适配更新。确认 ok-ap 显示为「ok-script」，摘要显示嵌套路径，首选仍为 `-t 1 -e`。分别绑定安装版 EXE 和便携版 CMD，覆盖根目录与嵌套目录同时存在、嵌套目录尚未创建、填写远端路径三种情形。
3. 对保存旧推荐的任务套用日志推荐值，核对参数及绑定入口保留。分别运行一次本地任务和远端通道任务，确认采集提示指向对应会话的 `data\apps\ok-ap\working\logs`，且面板读到本轮的 `ok-script.log`。另检查手工填写路径的任务在更新适配后仍保留原值。

如获发布授权，使用[脚本适配发布工作流](../.github/workflows/script-adaptation-release.yml)交付签名包，按运行 ID、提交 SHA 及实际资产中的版本与字段核对发布结果。
