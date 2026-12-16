# Mirror 酱缺项自动化脚本适配计划书

## 范围

2026-12-11 从 [Mirror 酱项目页](https://mirrorchyan.com/zh/projects) 的内嵌目录读取了 107 条资源。用资源 ID、上游仓库和发布入口对照 [`script-adaptations/projects/`](../script-adaptations/projects)，拟补齐 19 个仍缺项目配置、且提供 Windows 入口的游戏自动化脚本。其中 11 个在当前页面出现且未列入仓库的 2026-10-28 目录快照，另有 8 个旧缺项仍在当前页面。日期用于对照快照，不能当作项目的首次发布日。[历史目录](Mirror酱项目分类与文档地址.md)

入选项目须能执行实际游戏任务。用 Windows 上的程序控制安卓模拟器也属于适配范围。仅在安卓端运行的明日方舟速通、星布喵，以及仅做显示、识别、翻译、记录、优化、脚本管理或提供框架的资源不纳入。MAA-PRTS 具备直连 MaaCore 的自动跑图和定时任务，因此纳入；两款卫戍协议侧栏主要识别对局和提示阵容，留在目录外。[MAA-PRTS](https://github.com/OriginiumLab/MAA-PRTS) · [卫戍协议助手](https://github.com/LBEILC/StrongholdAssistant) · [鸿雪·卫戍助手](https://github.com/bingyunhe/hongxue-stronghold-companion)

### 当前目录中新出现的缺项

| 项目 | 游戏 | 已核实的入口或实施要点 |
| --- | --- | --- |
| [OK-AzurPromilia](https://github.com/longer-sausage/OK-AzurPromilia) | 蓝色星原：旅谣 | 上游为 ok-ap，发布国服和国际服的独立包。核对两版入口和区服标识，再验证 ok-script 参数；更新已装脚本时保留区服。 |
| [NIKKEAutoScript](https://github.com/megumiss/NIKKEAutoScript) | 胜利女神：NIKKE | 上游同时发行 `nkas-win-x64.exe`、完整包及变体包。核对独立 EXE 和归档的安装、运行入口及日志；Windows PC 版支持范围以其文档为准。 |
| [MaaNikki](https://github.com/architect9331/MaaNikki) | 无限暖暖 | 上游文档明确 Windows x64 完整 ZIP 和 `MaaNikki.exe`，使用 MXU。拟用 `maa-infinity-nikki` 作为 Yomori ID，现有 `maanikki` 已绑定闪耀暖暖的 MaaShiningNikki。 |
| [Maa Verge](https://github.com/maa-verge/maa-verge) | 明日方舟 | 完整 ZIP 的入口为 `Maa Verge.exe`，也有 Windows x64 安装包。核对它自己的任务启动和日志机制。 |
| [AzurPilot](https://azurpilot.com/) | 碧蓝航线 | Mirror 酱的 Windows 资源为 `AzurPilotLauncher`。核对官方 Windows 启动器、脚本本体和版本信息之间的关系，按实际任务入口配置。 |
| [MaaNOP](https://github.com/ArcherSore/MaaNOP) | 火影忍者 Online | 可用 `MaaNOP-win-x86_64-*.zip`；核对主程序与后台工作进程的边界，验证任务开始和结束如何判定。 |
| [MAK 雪松小助手](https://github.com/Hollow-YK/MaaAssistantKedrgame) | 雪松 | 上游提供 MXU 和 MFAA 两套预览包。与现有 MaaKEDR 来自不同仓库。页面列出的 Windows 资源是 `MAK-MXU` 的 alpha 渠道，已验证能查到版本；现有稳定渠道查询查不到。先接官方预览发布页，核实发行包入口及前端后再配置预设。 |
| [MaaPetit](https://github.com/architect9331/MaaPetit) | 星布谷地 | 上游文档明确 `MaaPetit.exe` 和 Windows x64 完整 ZIP，使用 MXU。资产匹配排除源码包和增量补丁。 |
| [MET](https://github.com/Shaw-W/MET) | 悠久之树 | 上游明确 `MET.exe` 和 `MET-win-x86_64-*.zip`，使用 MXU。支持 Windows 游戏窗口或 ADB，独立于现有 MAATree。 |
| [E7M](https://github.com/Kirep-06/E7M) | 第七史诗 | 选择 Windows 完整便携包，核对 GUI 启动和 ADB 前置条件；资源包与 Android 包用途不同。 |
| [MAA-PRTS](https://github.com/OriginiumLab/MAA-PRTS) | 明日方舟 | 上游提供 `MAA-PRTS.exe` 和 Windows x64 ZIP；首次运行须绑定已有 MAA 目录。核对固定作战流程的启动方式和日志，账号凭据由用户在上游程序里配置。 |

### 当前目录仍在列的旧缺项

| 项目 | 游戏 | 已核实的入口或实施要点 |
| --- | --- | --- |
| [AALC](https://github.com/KIYI671/AhabAssistantLimbusCompany) | 边狱公司 | 上游明确 `AALC.exe` 和 `AALC_V*.7z`；核对自动启动及任务结束提示。 |
| [MaaNTE](https://github.com/Maa-NTE/MaaNTE) | 异环 | 已有 Windows x64 MXU 完整 ZIP，核对该版本入口和自启动实例设置。 |
| [Better HSR-Currency Wars](https://github.com/439awsl-hue/Better-HSR-Currency-Wars) | 崩坏：星穹铁道 | 上游提供 Windows 便携 ZIP 和安装包。核对启动入口，以及从日志区分识别提示、执行状态和实际任务失败。 |
| [MAA_Punish](https://github.com/overflow65537/MAA_Punish) | 战双帕弥什 | 上游提供 `MPA-win-x86_64-*.zip`，核对发行包实际前端和日志目录。 |
| [LALC](https://github.com/HSLix/LixAssistantLimbusCompany) | 边狱公司 | 上游明确 `LALC.exe`，普通工作流用 Windows x64 `without-agent` 完整包。核对工作流的启动方式和前置资源。 |
| [OnmyojiDesktopAssistant](https://github.com/AquamarineCyan/OnmyojiDesktopAssistant) | 阴阳师 | 上游明确 `OnmyojiDesktopAssistant.exe` 和同名 ZIP，核对自动化入口和日志。 |
| [BAAS Tauri](https://github.com/Kiramei/baas-tauri) | 蔚蓝档案 | 目录的 Windows 项指向 `baas-tauri` 子资源。用公开接口查版本时，`BAAS` 返回旧版 `v1.4.3`，`baas-tauri` 返回 `0.0.13`。按当前 Tauri 包核对入口、日志和更新资产。 |
| [ASU 模拟宇宙自动化](https://github.com/CHNZYX/Auto_Simulated_Universe) | 崩坏：星穹铁道 | 上游有独立 Windows GUI 包。现有三月七配置提及 ASU，尚无独立目录项；核对 GUI 的入口和日志，区分上游文档描述的 Python 源码 CLI。 |

## 接入点与数据流

1. 给每个项目建立一个 [`script-adaptations/projects/<id>.json`](../script-adaptations/projects)。依据发行包目录和上游文档填写项目 ID、游戏、`entries`、`source` 和能用于实际查询的 `mirrorChyanRid`。保留既有项目 ID；同一游戏的不同上游项目可各自搜索和安装。
2. 复用 [`frontends.json`](../script-adaptations/frontends.json) 中已经适用于对应发行版本的前端配置。逐项确认启动参数是由已发布的 `.exe` 接收，并记录首次设置、实例选择及日志路径。没有可靠参数时通过已确认的 EXE 启动，由用户在脚本内选择任务。已证明结束自动退出时才使用进程退出作为正常完成信号。
3. 通过 [`ScriptPackageService.ReadRelease` 和 `FindEntries`](../winui3/src/Yomori.App/Services/ScriptPackageService.cs) 匹配官方完整 Windows 资产及解压后的入口。只有能唯一指向适用版本的资产才开启程序内下载。区服、前端或架构无法可靠区分时走上游下载页，由用户选包。用 [`MirrorChyanUpdate.QueryScriptAsync`](../winui3/src/Yomori.App/Services/MirrorChyanUpdate.cs) 的稳定渠道和平台回退验证资源。蓝色星原 ok-ap、AALC、LALC、ASU 已确认可通过无平台参数查询。公开版本查询只证明版本可见，下载及解包另外验证。
4. 在项目 JSON 中填写实际日志目录、文件模式和编码。对具有明确任务开始、结束或异常记录的项目，使用 `logRules` 配合 [`samples/`](../script-adaptations/samples) 的脱敏回放。日志字段、展示规则和脚本任务状态分别验收，复用现有日志管线。[外部日志适配指南](../winui3/docs/external-log-adapter-guide.md)
5. 有明确来源的项目图标按[社区指南](../script-adaptations/README.md#我想提交或更换脚本图标)写入 `icons/<id>.png` 和 `icons/SOURCES.md`。优先使用项目官方资产或 Mirror 酱目录图标。图标独立验签，尚无可用来源时沿用客户端占位图标。
6. [`build.py`](../script-adaptations/build.py) 生成配置与图标载荷。[发布脚本适配包](../.github/workflows/script-adaptation-release.yml) 签名并发布，客户端通过 [`ScriptAdaptationUpdates`](../winui3/src/Yomori.App/Services/ScriptAdaptationUpdates.cs) 验证并启用。优先通过兼容现有客户端的社区适配包交付。用户可从「添加脚本 → 更新适配」刷新目录。

## 验证与验收

- 逐项记录上游版本、Windows 资产、真实启动文件、参数及日志证据。读取压缩包目录核对入口和配套文件。对项目名相似、只提供预览版本或区服分包的情形单独验证。官方不再提供可用 Windows 入口时在验收记录注明依据。
- 跑 [`CI 的校验脚本适配`](../.github/workflows/ci.yml)，验证配置、图标、客户端解码和新增日志样例。需要编译时使用 GitHub Actions。数据合并后，以独立授权运行发布，核对工作流 SHA、版本号和在线资产回读。
- 用支持热更新的客户端检查。19 个项目各自可在「添加脚本」中检索，蓝色星原的两个助手、两款雪松脚本及两款暖暖脚本能明确区分。支持下载的项目匹配正确 Windows 包，已有安装更新后保留任务路径和用户配置。
- 有确切启动预设的项目至少跑一次上游已配置的任务，验证启动、日志和终态。没有已验证自动启动或日志入口的项目，在目录按实际能力显示，并在验收表注明实测范围。

## 本地实现记录

- Windows 入口以发行包目录、发行版文档或官方安装定义为准。MaaNOP `v3.5.0` 用 `Bunshin.exe`，MAA_Punish `v3.14.1` 用 `FOS.exe`，E7M `v1.2.5` 用 `MFAAvalonia.exe`。AzurPilot 采用 Launcher `3.1.4` 的 x64 安装包，安装后的入口是 `AzurPilot.exe`。[AzurPilot Launcher 安装定义](https://github.com/wess09/AzurPilotLauncher/blob/3.1.4/install.iss)
- ok-ap、NIKKEAutoScript、LALC 和 ASU 从官方发布页选包。ok-ap 有地区变体，免安装归档用会分离子进程的 `ok-ap.cmd`。Yomori 的启动预设对应正式安装后的 `ok-ap.exe`。NIKKEAutoScript 的完整归档带 `config/deploy.yaml`，直接覆盖会替换已保存设置。LALC 和 ASU 的上游各自提供包型选择。[ok-ap 发布页](https://github.com/longer-sausage/ok-ap/releases) · [NIKKEAutoScript 发布页](https://github.com/megumiss/NIKKEAutoScript/releases)
- NIKKEAutoScript 的日志回放以 `v1.2.0` 的调度器和文本格式为依据。调度器输出「结束」后仍会检测失败次数，因此该行只表示结束，连续失败另行匹配。[调度器源码](https://github.com/megumiss/NIKKEAutoScript/blob/v1.2.0/main.py) · [回放样例](../script-adaptations/samples/nikkeautoscript-scheduler.json)
- 现有客户端的下载器使用 GitHub 最新正式发行接口和 Mirror 酱稳定渠道。MaaNikki、MaaPetit 可使用已核实的 Mirror 酱稳定资源，也可在各自的 Releases 选完整包。MAK 的 Windows MXU 预览包走上游发布页。LALC、Maa Verge、BAAS Tauri 和 Better HSR-Currency Wars 的默认文件日志接入保留待核对，现阶段使用上游界面查看任务或日志。
