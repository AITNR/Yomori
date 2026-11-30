# 代理协议黄金样本

本协议样本由批次 P0 冻结，规范见 `docs/agent-protocol.md`。

样本来源：

- `payload`（`tasks[]` / `events[]` / `records[]`）由现有 C# 模型直接序列化产出；
- 协议信封按规范手写，P0.5 完成后替换为真实连接抓包；
- `command-legacy.ndjson` 是唯一手写的 payload，因为老配置不由当前模型产出。

重新生成与验证：

```
dotnet run --project tools/agent-fixtures/AgentFixtures.csproj -- tests/fixtures/agent
python tools/agent-fixtures/verify_fixtures.py tests/fixtures/agent
```

接近 12 MB 上限的 `shot` 样本由 `tools/agent-fixtures/gen_large_shot.py` 生成到临时目录，不入库。
