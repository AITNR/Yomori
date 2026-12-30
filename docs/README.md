# Yomori 文档导航

**开发从[四层九域知识地图](../llmdoc/architecture.mdx)开始，使用软件从[快速上手](../README.md#快速上手)开始。** 所有页面均可直接阅读。计划书解释当时的取舍，不代替当前源码、测试或[项目规则](../AGENTS.md#工作流程)。

## 现行指南和专项规范

| 要做的事 | 从这里开始 |
| --- | --- |
| 安装或使用 | [项目介绍](../README.md) · [旧版会话手册](../winui3/USER_GUIDE.md) · [版本变更](../winui3/CHANGELOG.md) · [隐私政策](../PRIVACY.md) |
| 接入代理或日志 | [代理协议](../winui3/docs/agent-protocol.md) · [共享帧](../winui3/docs/shared-frames.md) · [日志适配](../winui3/docs/external-log-adapter-guide.md) |
| 接入 MCP | [接入示例](mcp-agent-integration.md) · [工具与权限](../llmdoc/execution/mcp.mdx) · [窗口操作](../winui3/docs/window-mcp.md) · [脚本和任务](../winui3/docs/mcp-scripts.md) |
| 开发与验收 | [项目规则](../AGENTS.md) · [源码检查、云端回归与真机验证](../llmdoc/development/checks.mdx) |

## 从问题找到当前实现

| 问题 | 首选入口 | 继续核实 |
| --- | --- | --- |
| 任务位置、执行范围或时间不对 | [编排](../llmdoc/tasks/edit.mdx) · [日历](../llmdoc/scheduling/calendar.mdx) | [配置回滚](../llmdoc/application/save.mdx) |
| 在线但没执行，或停止后还在等 | [预检](../llmdoc/environment/preflight.mdx) · [回执](../llmdoc/execution/remote.mdx) | [运行与结算](../llmdoc/execution/lifecycle.mdx) |
| 脚本与适配包版本不一致 | [脚本安装](../llmdoc/scripts/catalog.mdx) · [目录热更新](../llmdoc/scripts/adaptations.mdx) | [适配库规范](../script-adaptations/README.md) |
| 远程画面卡住、切窗或黑屏 | [画面归还](../llmdoc/desktop/surface.mdx) · [采集](../llmdoc/desktop/capture.mdx) · [恢复](../llmdoc/desktop/recovery.mdx) | [原生运行时](rdp-runtime-release.md) · [卡关提醒](visual-stall-monitor.md) |
| 日志、截图和统计结果不同 | [展示与归档](../llmdoc/feedback/logs.mdx) · [模型](../llmdoc/feedback/model.mdx) | [外部日志](../winui3/docs/live-script-logs.md) |
| 向导、使用数据或更新渠道 | [向导与隐私](../llmdoc/application/onboarding.mdx) · [检查更新](../llmdoc/application/updates.mdx) | [构建与交付](../llmdoc/development/checks.mdx) |
| AI 能看到画面却不能控制 | [会话](../llmdoc/skydive/session.mdx) · [媒体](../llmdoc/skydive/media.mdx) | [目标占用](../llmdoc/skydive/ownership.mdx) · [输入证据](../llmdoc/skydive/input-evidence.mdx) |

追溯历史时查[早期迁移](overview.md)、[Skydive 融合记录](skydive-domain-integration-plan.md)或 Git 历史。实测数字要带版本、负载和验证范围。未实施的设计、独立实验和历史审批不属于现行规则。

## 检索工程知识

可以直接读 MDX。需要检索时，在仓库根目录用 Node.js 18 及以上版本运行下列 PowerShell 命令。首次通过 npm 获取固定版本的 CLI，无需全局安装；这些命令不启动 Yomori。

```powershell
function ydoc { npx.cmd --yes @tokenroll/llmdoc@3.9.0 @args }
ydoc tree
ydoc --limit 3 search '远程启动 ACK 超时怎么办'
ydoc context --files winui3/src/Yomori.App/Application/Runs/RemoteDispatch.cs
ydoc show execution/remote.mdx
```

示例会把你引到[远程回执](../llmdoc/execution/remote.mdx)，文件关联还会提示先读[批次结算](../llmdoc/execution/lifecycle.mdx)。按相关页的 `code.paths` 找实现；未映射不表示文件没有影响，仍要查调用方。检索为本地词法匹配，查询尽量包含业务词或代码符号，不输入凭据、账号或真实日志。

已知文件时用 `ydoc context --files AGENTS.md docs/README.md` 直接定位开发流程。CLI 不可用时，直接从上表打开 MDX 和专项原文，对照当前工作树的调用方、实现与测试；不需要修改全局助手设置。

## 修改后如何复核

```powershell
ydoc status
ydoc delta
ydoc validate
ydoc eval
```

- `index` 列出知识页元数据，`search` 按需生成缓存。`.llmdoc-tmp/` 下的索引和访问记录只保留在本地。
- 将 `status`、`delta` 与 `git diff` 和本次新增文件对照。未映射的历史计划可能触发深入检查，先辨别是否属于本任务。知识页外的源码及专项指南用仓库相对路径和 `code.paths` 关联；MDX 正文的相对链接只指向知识库内页面，跨目录的可点击链接放在本导航。
- [评测集](../llmdoc.probes.json) 分别检查中文问题前三名、源码归属及禁止的错误关联。总通过率不等于中文检索命中率。失败先检查内容和路径；只有实际职责变化时才更新预期。
- `meta.json` 的指纹记录当前 HEAD，不记录尚未提交的实现。映射文件仍在修改时保留待复核状态；变更提交并复核后才按页执行如 `ydoc fingerprint --update execution/remote.mdx`，核对台账差异。不要自动执行 `llmdoc commit`，提交与推送另按授权处理。
