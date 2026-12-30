# Yomori 文档导航

想知道功能现在由谁负责，先看[四层九域与调用链](../llmdoc/architecture.mdx)。想知道某次修改为什么这样做，再看当时的计划书。两者不一致时，以当前分支的实现、测试及可复现的运行证据为准。

| 要做的事 | 从这里开始 |
| --- | --- |
| 安装或使用 | [项目介绍](../README.md) · [用户指南](../winui3/USER_GUIDE.md) · [测试版变更](../winui3/CHANGELOG.md) |
| 接入代理、MCP 或日志 | [代理协议](../winui3/docs/agent-protocol.md) · [MCP 接入](mcp-agent-integration.md) · [窗口操作](../winui3/docs/window-mcp.md) · [共享帧](../winui3/docs/shared-frames.md) · [日志适配](../winui3/docs/external-log-adapter-guide.md) |
| 开发与验收 | [项目规则](../AGENTS.md) · [源码检查、云端回归与真机验证](../llmdoc/development/checks.mdx) |
| 追溯架构演进 | [早期 WinUI 迁移报告](overview.md) · [R17–R22](dev49-r17-r22-plan.md) · [Skydive 融合](skydive-domain-integration-plan.md) · [R23–R29](dev569-r23-r29-architecture-reduction-plan.md) |

`docs/` 继续保存计划和跨模块设计，`winui3/docs/` 保存专项规范。`llmdoc/` 记录当前业务约束和验证入口，不替代原协议，也不自动索引所有历史计划。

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

## 修改后如何复核

```powershell
ydoc status
ydoc delta
ydoc validate
ydoc eval
```

- `index` 列出知识页元数据，`search` 按需生成缓存。`.llmdoc-tmp/` 下的索引和访问记录只保留在本地。
- 更改业务所有权、异常处理或协议时复核对应页及前置依赖；纯样式变化不需要重写业务说明。`status` 和 `delta` 给出线索，不证明内容正确。
- [评测集](../llmdoc.probes.json) 分别检查中文问题前三名、源码归属及禁止的错误关联。总通过率不等于中文检索命中率。失败先检查内容和路径；只有实际职责变化时才更新预期。
- `meta.json` 标记的是已核实的代码版本。核对完对应源码和测试后，才用 `ydoc fingerprint --update execution/remote.mdx` 这类定点命令刷新已审页面，提交前检查差异。不要用批量刷新掩盖未复核的变化。Git 提交和推送仍依照仓库授权执行。
