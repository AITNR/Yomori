# Yomori 自定义安装目录覆盖升级计划书

## 目标与现状

用户把 Yomori 安装到自选目录后，从应用内点击安装更新，或手动打开新版安装包，都应自动在原目录覆盖升级。原来的配置、运行日志、耗时统计和快捷方式继续可用。首次安装仍默认使用 `Program Files\Yomori`，向导可选择其他目录。

当前提交 `08e1bcc75` 的 [`installer.iss`](../winui3/tools/installer.iss#L70) 使用固定 AppId、管理员和 64 位安装模式。Inno Setup 会在本机卸载项中登记实际安装路径，但改名时为绕开旧默认目录 `Program Files\YukinoChan`，全局关闭了 `UsePreviousAppDir`。[构建工作流](../.github/workflows/build.yml#L637)也把固定的 `DefaultDirName` 和关闭目录复用写成了断言。现有[覆盖安装验证](../.github/workflows/build.yml#L719)两次都传 `/DIR`，因此测不到默认选择逻辑。

应用内更新由 [`MainViewModel.StartInstallerAndExit`](../winui3/src/Yomori.App/ViewModels/MainViewModel.cs#L624) 启动下载好的 EXE，启动成功后退出主程序。它没有传安装目录。目录解析放在新版安装器中，已安装的旧客户端下载修复版安装包后即可受益，手动启动安装包也走同一条路径。

## 安装目录决策

1. 在 `installer.iss` 将 `DefaultDirName` 接到 Pascal Script 的目录解析函数。复用 `InstallKey` 对应的同 AppId 本机 64 位卸载项，优先读取 `Inno Setup: App Path`，兼容 `InstallLocation`，并保留 Inno 对显式 `/DIR` 的优先级。保留 `UsePreviousAppDir=no`，由目录解析函数选择性复用记录。
2. 将登记的绝对路径规范化后检查目录和已装程序。有效的 Yomori 安装沿用原目录。改名前的同 AppId 自选目录也可沿用，根据旧版入口 `YukinoChan.exe` 核实。仅对实际装在改名前默认位置 `Program Files\YukinoChan` 的旧版保留现有迁移目标 `Program Files\Yomori`。目录名中带 `YukinoChan` 的自选路径按自选目录处理。首次安装沿用默认位置。
3. 通过 `InitializeWizard` 和现有 `ShouldSkipPage` 接入目录页。识别到有效升级目标时按现有升级体验跳过目录页，并在「准备安装」页显示实际目标。首次安装显示目录页。卸载项存在而路径为空、目录不可访问或找不到已装入口时，显示原因和目录选择页，允许接回原磁盘或手动选择实际目录。静默安装遇到这类记录时，需要有效的显式 `/DIR`，否则在 `PrepareToInstall` 返回错误，避免在默认盘产生第二份安装。
4. 在安装日志记录目录来源、旧记录和最终目标。已有安装的目录在确认后变得不可访问时，把错误留在当前安装向导处理。卸载项缺失时按首次安装处理，用户可在目录页手动选回旧目录。绿色版只解压文件，不产生安装记录，其所在位置不参与安装包的目录解析。

`{app}` 继续作为文件落盘、快捷方式、完成后启动和安装后代理部署的共同目标。沿用 `[Files]` 对 `config.json`、`init-wizard.json`、`logs` 和 `runtime_stats` 等运行数据的排除规则。安装完成后由 Inno 更新同一卸载项，应用重启后从 [AppPaths](../winui3/src/Yomori.App/Services/AppPaths.cs) 对应的程序目录读取原配置。用户取消、拒绝 UAC 或安装前检查失败时，旧安装和数据仍可使用。

## 验证与验收

- 在 [`build.yml`](../.github/workflows/build.yml#L637) 更新目录相关断言，并扩展现有 Windows 安装冒烟验证。在含中文和空格的非默认目录带 `/DIR` 安装一次，写入配置、日志和耗时统计夹具，再用同一安装包不带 `/DIR` 覆盖。核对安装退出码、日志中的实际安装目录、卸载项路径、原目录程序及数据哈希，并检查默认目录没有新增第二份程序。保留随包模型检查。
- 用隔离的 Windows 环境验证首次安装默认路径、原默认目录升级、显式 `/DIR`、改名前的默认与自选目录、失效的自选目录，以及卸载项缺失。有效路径应被复用。失效记录在交互模式应展示原因并允许手选，静默模式应以错误退出，旧程序和数据保持可用。
- 使用同一次 GitHub Actions 构建归档的安装 EXE，从一个已安装到自选目录的旧版分别执行应用内更新和手动安装。两条入口都应在原目录启动新版，并读到原来的通道、任务和设置。检查快捷方式目标、卸载项路径和程序版本。此项需实际运行，可先在隔离环境用旧版还原初始状态再测另一条入口。
