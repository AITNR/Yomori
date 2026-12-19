# MCP 按需浏览第一批

目标：保留现有工具名、默认响应和权限，只让已接入的客户端用更小的只读载荷浏览「通道 → 任务」。不改连接/队列/脚本/输入逻辑，也不添加权限模型。

- `YomoriMcpServer.cs`：`yomori_status` 接受 `view=summary`，只返回运行概况和通道摘要，不读日志。可通过 `channel` 缩小范围。
- `yomori_tasks(action=list, view=summary, channel=...)` 延续既有队列顺序，分页返回指定通道的可见任务概要。省略 `view` 时保持现有完整响应；需要现有详细任务字段时使用完整视图。这个读接口不启动任务，旧版全局启动不变。
- `limit` 默认 10、最大 50；`cursor` 只在摘要中有效，针对请求范围及可见条目顺序。游标是只读翻页凭证，不是任务 ID、执行审批或权限令牌。
- 摘要不返回系统用户名、日志、脚本参数、凭据或截图；保留 JSON 文本与结构化对象的兼容包装。
- 用现有 RunnerMemoryChecks 检查筛选/分页、修改顺序或范围后旧游标失效、过大页和无效游标拒绝，以及摘要不会返回账户名和日志。开发机编译与回归不等于 GitHub Actions 或 RDP 实机验证。

## 客户端示例

```text
yomori_status({view: "summary", limit: 8})
yomori_tasks({action: "list", view: "summary", channel: "<上一步返回的 id>", limit: 10})
yomori_tasks({action: "list", view: "summary", channel: "<相同 id>", limit: 10, cursor: "<nextCursor>"})
yomori_tasks({action: "list", channel: "<相同 id>"})  # 读现有完整任务字段
```

全量接口的 `index` 是主控展示序号，不是执行绑定。摘要只返回每页的投影和 `total`，最后一页的 `nextCursor` 省略。若目标或显示顺序已变，丢弃游标，从首页开始；状态翻页允许同一通道在线状态实时变化。摘要不允许额外请求日志。

| 能力 | 目前的 MCP 覆盖 |
| --- | --- |
| 主控和通道 | 状态、连接/断开；本次新增分层状态摘要；未实现 通道创建/删除或配置编辑 |
| 指定任务及队列 | 脚本目录、安装/配置预览、列表与全局启停；本次新增指定通道的任务分页；另见 [fork 受控队列](mcp-scoped-queue-phase1.md) 的单通道预览与按运行查停，未实现受控多通道并行 |
| 画面与输入 | 现有截图、帧流、窗口查询及受约束输入；没有新入口或权限变化 |
| 本机敏感和高影响设置 | 不公开凭据、不新增通用写设置、执行命令或高影响行为 |
