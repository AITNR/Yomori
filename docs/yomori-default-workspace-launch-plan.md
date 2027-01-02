# 历史方案 · 双击 Yomori 默认进入独立工作区

> **历史方案，已由[原版 WinUI 前端计划](yomori-original-winui-host-frontend-plan.md#实施记录)取代。** 当前候选只打开或唤醒原版 `MainWindow`。正常启动 `Yomori.exe` 先核对绑定、接入已有 Host，确认未运行后才启动配套后台。`--legacy-ui` 只提示入口已合并。旧通知只定位已有数据。下文的独立窗口、首开空库、手动启动后台及旧主控入口仅用于追溯升级来源。当前操作见[使用指南](yomori-host-workspace-guide.md)，S9 仍待验。

PR #58 · 基线 `8db3a985b` · 当时已确认的入口设计。用户明确要求默认进入前后端分离模式，无需命令行。本次只调整 Windows 桌面入口，不涉及并行 Web 改动。参见[使用指南](yomori-host-workspace-guide.md)和[分离计划](yomori-frontend-backend-separation-plan.md)第 11.173 节。

原方案规定，双击 `Yomori.exe`、桌面或开始菜单快捷方式，或安装完成后点启动，直接打开前后端分离界面。首次打开使用新的空工作区，以后记住同一编号。已有后台就尝试接入，离线时显示「启动独立后端」。打开界面不会自动启动后台、勾选权限或执行任务。

## 1. 启动分流

以下源码路径相对 `winui3/src/`。基线的 `Yomori.App/Program.cs` 中，`Program.Run` 仅为显式工作区参数提前启动 XAML，无参会进入旧主控。

- 在 `FailureLog.Configure(AppPaths.LogDir)` 前处理 `args.Length == 0`。无参时由 `StartupRouting.TryResolveDefault` 调用 `WorkspaceLaunchStore.GetOrCreate`，显式指定时由 `StartupRouting.TryParseWorkspace` 校验。两者共用工作区启动分支，先赋 `HostWorkspace` 和 `WorkspaceRun`，再创建 `App` 并返回。复用 `Yomori.App/App.xaml.cs` 的构造器短路和 `App.OnLaunched` 首分支，只激活 `WorkspaceWindow`，跳过旧单实例、初始化向导、`MainViewModel` 和调度器。
- 保留 `--host-workspace <GUID> [--show-run <32位运行编号>]`，供托盘和通知定位，本次指定不改默认值。空 GUID、错误格式或多余参数仍返回 2。`--task-log-model-worker`、`--rdp-agent`、`--install-mcp-defaults`、`--deploy-agent`、`--rdp-host`、`--rdp-diagnose`、内嵌自检及已支持的图形调试参数保持原分流、提权及退出行为。未知或残缺调用报错退出，禁止借此启动旧任务。
- 解析编号前标记工作区启动阶段。`Program.Main` 捕获该阶段异常时跳过旧 `CrashLog.MarkStartupFailure()`，用现有 `MessageBoxW` 显示脱敏原因并非零退出，避免写入旧启动标记。
- `Yomori.App/Views/WorkspaceWindow.cs` 构造后仍由 `RefreshAsync` 读取同编号快照。仅用户点击才由 `LaunchAsync` 启动配套 Host，沿用本次手动授权。组件缺失、版本不符或连接失败时提示修复或重试，保留编号，禁止回落旧主控。

## 2. 编号、选择与升级

- `Yomori.App/WorkspaceLaunchStore.cs` 管理默认编号。按当前 Windows 用户和规范化程序目录隔离，在 `%LOCALAPPDATA%/Yomori/WorkspaceLaunch/<目录摘要>/default.id` 只存非空 GUID 的 N 格式。目录取自 `AppContext.BaseDirectory`，忽略快捷方式工作目录和版本号。数据仍归 `Yomori.Infrastructure.Windows/Workspace.cs` 管理，位于 `%LOCALAPPDATA%/Yomori/HostWorkspaces/<编号>/`。
- 首次启动在父目录按目录摘要取得跨进程独占文件锁，锁内重读。仅首次无绑定时生成随机 GUID，同目录临时文件写完刷盘后原子发布，竞争者限时等待并复读。Host 的 `.host.lock` 只保护后端。锁超时、记录损坏、路径重定向或读写失败时，由 `Program.AskWorkspaceRecovery` 提示重试、手选已有工作区或退出。能列出合法目录时，手选结果仅供本次启动，不调用 `SetDefault`，不覆盖损坏记录。无法恢复就退出，不继续旧启动链。
- 正常启动后，`Yomori.App/Views/WorkspaceWindow.Launch.cs` 的 `ChooseWorkspaceAsync` 通过 `List()` 列出当前用户已有的合法、非重解析点工作区。用户在「选择工作区」核对编号，点「设为默认」后由 `SetDefault(Guid)` 复核目录并保存，下次从该程序目录无参打开生效。取消不写入，保存不切换当前窗口或运行中的后台。同目录覆盖升级沿用原绑定，换目录或旧试用包没有绑定时新建空工作区，可手选原编号。原后台仍忙时提示先在原套件收尾，退出后台后再接入。
- 不扫描、解析或执行旧 `Open-Workspace.cmd`，不按最近使用时间认领数据。保留原 `config.json`、向导标记、任务和日历，不自动导入。旧主控只通过单独的 `--legacy-ui` 兼容入口供用户打开。先警告原日历计划可能执行，默认选「否」，只有明确确认才进入旧主控。

## 3. 打包与验收

- `winui3/tools/installer.iss` 三处普通启动均已无参，保持不变。`.github/workflows/build.yml` 和 `winui3/tools/package_release.py` 对安装版、绿色版都强制包含同构建的前端依赖、`server/Yomori.Host.exe` 和 `client/Yomori.Control.exe`，缺件或混版拒绝出包。`winui3/tests/check_host_local.ps1` 移除生成及校验启动脚本的依赖，直接校验 EXE。启动方式和兼容参数见[工作区指南](yomori-host-workspace-guide.md)与[代理协议](../winui3/docs/agent-protocol.md)。
- 在 `winui3/tests/` 更新 `test_modular_host_delivery.py`、`test_modular_workspace_frontend.py` 的入口顺序断言，在 `test_modular_package.py` 保留混版测试并补缺件用例。扩展 `check_workspace_ui.py`，保留显式编号、通知定位与多窗口用例。本轮按用户明确授权，在本机隔离目录编译并运行短测。用 `StartupRoutingChecks`、`WorkspaceLaunchStoreChecks` 分别核对参数与恢复、默认编号与写入保护。本机结果单独记录。云端 CI、独立后端验证和整包 UI 验证分别通过 [ci.yml](../.github/workflows/ci.yml)、[verify-host-split.yml](../.github/workflows/verify-host-split.yml) 和 [verify-host-package.yml](../.github/workflows/verify-host-package.yml) 另行执行。
- 通过条件为两种包无参均进入工作区，首次并发只产生一个默认编号，重启与原地升级保持编号，异目录隔离，正常手选从下一次无参启动起生效，损坏记录下的临时选择和显式打开均不改默认。用隔离目录验证坏记录、拒写、缺件和混版均不启动旧主控。核对旧配置内容不变、旧任务触发数为零、未授权时后台未被拉起，并回归各专用参数的退出码与界面行为。单独检查 `--legacy-ui` 取消时不初始化旧主控，确认后才进入原启动流程。

**验收边界。** 本轮验证与旧包证据分开记录。更改无参入口不授权迁移生产数据或删除旧主控。分离计划第 15 节六项仍待验，真机、长测、安装升级及回退结果待单独核实。S9 清理仍须按原门槛逐项复核。
