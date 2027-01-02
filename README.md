<!-- markdownlint-disable MD033 MD041 -->
<div align="center">

<img alt="Yomori" src="assets/logo.png" width="150" />

# Yomori

_✨ 二游脚本统合管理器 ✨_

[![C#](https://img.shields.io/badge/C%23-512BD4?logo=dotnet&logoColor=%23FFFFFF)](https://github.com/AITNR/Yomori/tree/main/winui3)
[![WinUI 3](https://img.shields.io/badge/WinUI%203-0067C0)](https://github.com/AITNR/Yomori/tree/main/winui3)
[![C](https://img.shields.io/badge/C-A8B9CC?logo=c&logoColor=%23000000)](https://github.com/AITNR/Yomori/tree/main/winui3/src/Yomori.RdpNative)
[![Python](https://img.shields.io/badge/Python-3776AB?logo=python&logoColor=%23FFFFFF)](https://github.com/AITNR/Yomori/tree/main/winui3/tools)
[![license](https://img.shields.io/github/license/AITNR/Yomori)](https://github.com/AITNR/Yomori/blob/main/LICENSE)
[![platform](https://img.shields.io/badge/platform-Windows-blueviolet)](#安装与运行)
[![release](https://img.shields.io/github/v/release/AITNR/Yomori?label=release)](https://github.com/AITNR/Yomori/releases)
[![downloads](https://img.shields.io/github/downloads/AITNR/Yomori/latest/total)](https://github.com/AITNR/Yomori/releases/latest)
[![stars](https://img.shields.io/github/stars/AITNR/Yomori?style=flat)](https://github.com/AITNR/Yomori/stargazers)
[![commit activity](https://img.shields.io/github/commit-activity/m/AITNR/Yomori)](https://github.com/AITNR/Yomori/commits/main)
[![QQ 群](https://img.shields.io/badge/QQ%20%E7%BE%A4-1070749681-12B7F5)](https://qm.qq.com/q/Zm2aC5L10u)

**会话隔离 · 多路并行 · 远程桌面内嵌**

[官网](https://aitnr.github.io/Yomori/) | [Mirror 酱下载](https://mirrorchyan.com/zh/projects?rid=Yomori&source=maaend-release) | [下载最新版](https://github.com/AITNR/Yomori/releases/latest) | [快速上手](#快速上手) | [构建说明](winui3/README.md) | [隐私政策](PRIVACY.md)

</div>

Yomori 是面向 Windows 的二游脚本统合管理器。它把任务库、日历编排、远程桌面和执行记录集中到同一个 WinUI 3 应用里。可以在当前桌面运行任务，也可以把任务分配给其他 Windows 账户或电脑。每条会话通道使用独立的桌面和输入焦点，多个通道可以并行执行。

下方固定下载链接和[发布说明](https://github.com/AITNR/Yomori/releases/tag/v2.6.0)对应 **v2.6.0**。当前分支的功能可能与该发行版不同，请按所用版本核对[更新日志](winui3/CHANGELOG.md)。

> **前后端分离候选版**沿用原版 WinUI 主窗口。双击 `Yomori.exe` 后，主窗口会接入或启动配套后台。升级时先核对原数据和计划，选择「仅退出界面」后后台仍可执行任务。请先读[候选版使用指南](docs/yomori-host-workspace-guide.md)。下方下载链接和快速上手说明适用于已发布版本，候选版的安装、迁移和运行仍待验收。

![画面页：主画面与侧栏缩略画面](docs/images/screenshot-multiview.png)

### 任务库和编排
在「任务设置」维护脚本定义；在「编排」把脚本、等待和收尾安排到每日、每周或指定日期的通道与时段。选择执行来源不会跳页或启动；点击「今日安排」才执行。日历自动开关只控制定时派发。

升级不会运行旧任务。首次启动先备份原设置、旧日历和现有 V2 编排，再把每个旧通道的队列并入每日循环下的同一个**手动时段**。不会覆盖已有时段或账号绑定。若提示 ID、通道或收尾冲突，原文件会保留，未核对前不会清理。其他机器的历史备份可以在任务设置中另选导入。

## 安装与运行

正式发布包面向 **Windows 10 / 11 x64**，最低系统版本为 Windows 10 1809（build 17763）。v2.6.0 的安装版和绿色版均自带 .NET 8 与 Windows App SDK 运行时。启动主程序时，Windows 会请求管理员权限。

| 发布包 | 使用方式 |
|---|---|
| 安装版 | 运行安装程序。安装器会更新 Rust 会话代理，为本机通道配置登录自启。[下载安装版](https://github.com/AITNR/Yomori/releases/download/v2.6.0/Yomori-2.6.0-setup.exe) |
| 绿色版 | 完整解压到独立目录，再运行 `Yomori.exe`。使用本机会话通道时，按预检提示部署代理。[下载绿色版](https://github.com/AITNR/Yomori/releases/download/v2.6.0/Yomori-winui3-2.6.0-x64.zip) |

已有 Mirror 酱 CDK？[通过 Mirror 酱下载](https://mirrorchyan.com/zh/projects?rid=Yomori&source=maaend-release)。

从旧版升级后，若目标账户仍在登录，可注销该账户并重新连接，让新版 Rust 代理接管任务。连接通道或开始执行时，Yomori 会检查代理部署及登录自启状态，并在需要时提供修复入口。

新配置从空任务列表开始，默认使用 **mstscax 纹理模式**、**正式版**更新渠道和**系统网络代理**。UU 远控会话修正、FreeRDP 的 AVC444 低色度加速和脚本的 Mirror 酱下载默认关闭。升级会读取已有配置。

## 快速上手

1. **选择执行环境。** 在左侧「通道」点击「新建」，选择已有 Windows 账户，或同时创建本机账户和通道。跨机器通道需要填写目标主机与账户，并在「高级选项」配置两端可读写的指令桥目录。填写密码后点击「保存凭据」。仅在当前桌面执行时，可直接在「任务」页启用「本地执行」。
2. **添加任务。** 在左侧「任务」选择执行通道，通过「添加 → 添加脚本…」打开脚本目录。选择脚本后关联已安装目录，或在支持的卡片上下载。目录中找不到的脚本可以手动添加。
3. **执行和查看进度。** 使用主窗口的「开始」执行已启用的队列，也可单独启动某条通道。去「画面」查看远程桌面，在「运行态势」查看各通道当前执行的脚本和进度。通道如提示代理异常，可在「设置 → 环境预检」部署代理或重检。

## 通道与任务编排

![通道页：目标主机、账户与凭据](docs/images/screenshot-channels.png)

- **会话通道。** 一条通道对应目标主机上的一个 Windows 账户。Rust 代理随目标账户登录启动，在该会话中运行任务并回传事件与进度。本机通道可选已有账户，也可新建账户并选择是否在 Windows 登录界面显示。
- **独立控制。** 不同通道可以并行，同一通道按队列顺序执行。每条通道可以独立开始、暂停、继续和停止。脚本任务支持超时处理及按进程或窗口判断完成。
- **凭据与收尾。** 运行配置中的账户密码保存在 Windows 凭据管理器，日常使用的 `config.json` 不含明文密码。导出配置时若勾选「一并导出密码」，导出文件会包含明文密码。队列收尾可按配置保持会话、断开、注销或关机。

![任务与脚本界面（历史截图，以当前任务库与编排为准）](docs/images/screenshot-tasks.png)

「任务」页可拖拽调整队列和子任务，折叠面板，并撤销最近 20 步编排操作。脚本以外还可添加等待任务。子任务支持截图标注点击、模板图片定位和控件录制回放，截图标注可预览点击落点。

### 脚本目录与更新

脚本卡片会显示启动参数、日志和下载的适配情况。BetterGI、MaaEnd 和 MAA_bbb 等脚本提供实时日志适配，具体能力以对应卡片为准。待配置的任务会在执行时跳过。

关联脚本目录后，可在任务详情查看识别到的版本和来源。支持更新的压缩包可直接更新到原目录，保留任务引用的启动路径。支持 Mirror 酱的脚本可手动开启该下载选项。

窗口协议 v2 支持明确选择同名窗口、后台只读、无预览控制取帧和显式恢复。[窗口 MCP](winui3/docs/window-mcp.md) 说明权限及点击风险；[本机帧接口](winui3/docs/shared-frames.md) 说明硬件要求。仅限配套试装版。

## 远程画面

「画面」页提供主画面加侧栏和网格布局。可拖动分隔条、交换画面位置并保留布局。网格每页最多显示 4 路，各路可独立全屏，mstscax 纹理画面还可弹为独立窗口。工具栏可注销单个通道或全部通道。

远程桌面支持 **mstscax 纹理**、**mstscax 控件内嵌**、**FreeRDP 内嵌**和 **mstsc 独立窗口**。内嵌画面支持键鼠操作。FreeRDP 可在连接与设备支持时使用硬件解码及 AVC444 GPU 直显，并提供可选的跨会话显存直传。内嵌画面帧率可在「设置 → 开发者」开启。

需要启用本机多用户远程桌面时，在设置的「多用户并发远程桌面（RDP）」中选择「一键解锁」。安装版和绿色版自带 RDP Wrapper。缺少当前 Windows 构建的 INI 时，可以同步配置或手工提交。启用和卸载可能重启本机远程桌面服务，请保存工作后从本机操作。移除 Yomori 前，可先在同一页卸载已启用的 RDP Wrapper。

## 统计、日志和诊断

- **统计**包含近 60 天耗时趋势、近 30 天执行热力图和按日明细。卡片可拖拽排序和调整大小。执行时间线支持缩放与筛查，同一时段的错误会聚合，悬停可查看关联日志和截图。手动停止的任务也会写入执行历史。
- **日志**可查看主控、通道及已适配脚本的运行信息。排障时可从设置导出本地诊断包。
- **本机 MCP**：在「设置 → 开发者」查看实际开关和地址。未配置令牌时，能访问回环端口的本机进程也可能管理任务、查看画面和发送输入。**未设令牌不等于只读**。不需要时关闭服务；需要限制访问时配置令牌，不要对外转发端口。
- **外部 Agent 接入**：先读 [MCP 接入指南](docs/mcp-agent-integration.md)，核对当前主控实际提供的工具和目标范围。参见[窗口取帧与输入](winui3/docs/window-mcp.md)、[共享帧接口](winui3/docs/shared-frames.md)和[脚本下载与任务配置](winui3/docs/mcp-scripts.md)。
- **完成通知**可分别开启单个任务和单条通道的完成提醒。

窗口支持云母或亚克力背景。收进系统托盘后任务继续运行，可通过托盘图标恢复窗口。`F8` 可停止执行，`Ctrl+Alt+F8` 可紧急停止。

## 应用更新

在「设置 → 关于」选择正式版或测试版渠道并检查更新。应用优先通过对应的 Mirror 酱渠道查询版本。配置 CDK 后可优先通过 Mirror 酱下载安装包并校验。镜像不可用时，应用按「网络代理」设置回退到 GitHub。

## 使用限制

- 一次最多并行 **8 条会话通道**，超过上限的通道会列入跳过结果。同一主机上能同时运行多少个账户，取决于目标系统可用的交互式会话数。两条通道连接同一主机和账户时会共用会话。
- 目标电脑需要能接收 RDP 连接，目标账户需要设置登录密码。会话代理在目标账户登录后启动。
- 退出主程序会终止其本地任务。已经由会话代理接管的任务可在目标会话继续运行。

## 文档与源码

| 文档 | 内容 |
|---|---|
| [文档导航](docs/README.md) | 按使用场景选择手册、协议和工程知识 |
| [四层九域](llmdoc/architecture.mdx) | 开发者从业务问题定位源码与验证入口，无需安装工具 |
| [更新日志](winui3/CHANGELOG.md) | 各版本功能、默认值与升级变更 |
| [会话与任务手册](winui3/USER_GUIDE.md) | 配置通道、编排任务、查看画面和排障 |
| [技术与构建说明](winui3/README.md) | 构建依赖、发布包及内部实现 |
| [专项规范](winui3/docs/) | 会话代理协议、MCP、共享帧和日志适配 |

主程序位于 `winui3/src/Yomori.App/`，Rust 会话代理位于 `winui3/agent-rs/`，FreeRDP 原生桥接位于 `winui3/src/Yomori.RdpNative/`。构建和打包由 GitHub Actions 执行，入口见 [构建工作流](.github/workflows/build.yml) 和 [正式发布工作流](.github/workflows/release.yml)。

主控端的 `config.json`、`logs/` 和 `runtime_stats/` 默认位于程序目录。仓库提供 [示例配置](config.example.json)。查找业务实现和回归入口请从[工程知识地图](llmdoc/architecture.mdx)开始。

## 反馈与交流

缺陷或功能建议可提交 Issue。请附上 Yomori 版本、复现步骤和必要的脱敏日志。[提交 Issue](https://github.com/AITNR/Yomori/issues)

使用与配置讨论见 [QQ 群 1070749681](https://qm.qq.com/q/Zm2aC5L10u)。项目已从 [AITNR/Yomori-old](https://github.com/AITNR/Yomori-old) 迁移到本仓库，旧仓库保留作历史存档。

## 贡献者与致谢

| 贡献者 | 贡献 |
|---|---|
| [AITNR](https://github.com/AITNR) | 项目开发、维护与版本发布 |
| [Tonkic](https://github.com/Tonkic) | 界面与任务编排、RDP 显存直传、会话代理与本机 MCP 服务 |
| [MirrorChyanDesu](https://github.com/MirrorChyanDesu) | 接入 Mirror 酱分发 |
| [yukikino001-ship-it](https://github.com/yukikino001-ship-it) | 提交早期 v1.0 版本 |

特别感谢 [Tonkic](https://github.com/Tonkic) 提供 GPT，支持 Yomori 的开发。

## Star 趋势

[![Yomori 的 GitHub Star 数量随时间变化](https://api.star-history.com/svg?repos=AITNR/Yomori&type=Date)](https://www.star-history.com/#AITNR/Yomori&Date)

## 许可证

本项目采用 [GNU General Public License v3.0](LICENSE)。Copyright (c) 2026 YukinoChan。分发程序时须提供对应源码与许可证全文。分发修改版时须按 GPL-3.0 发布并提供对应源码。

发布包包含 FFmpeg、FreeRDP、WinPR、RDP Wrapper、OpenSSL、zlib、cJSON、.NET 与 Windows App SDK 等组件。完整版权声明与许可证见安装目录或发布包中的 `THIRD-PARTY-NOTICES.txt`，也可通过「设置 → 关于 → 开源许可」查看。[第三方组件清单](winui3/third_party/components.json)

---

<p align="right">
  <img alt="访问量" src="https://count.getloli.com/@Yomori?theme=booru-lewd&amp;padding=7&amp;offset=0&amp;align=top&amp;scale=1&amp;pixelated=1&amp;darkmode=auto">
</p>
