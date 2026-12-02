# Yomori · 代理端 Rust 重写计划书（TCP 版）

- 日期：2026-11-30
- 适用版本：`main` @ `7e83bba` 之后
- 相关文件：`winui3/src/Yomori.Agent/`（现 .NET 代理）、`winui3/src/Yomori.App/Services/{AgentHost,RdpAgentRunner,RdpBridge,ScriptRunner,ExternalLogTail,ProcessHelper}.cs`、`winui3/tools/installer.iss`
- 关联计划：《Yomori-代理提权计划书-2026-11-30.md》（提权并入本文第六章）
- **本版变更**：通讯从"共享目录文件桥"整体改为 **TCP + NDJSON**，原文件桥章节作废

---

## 决策记录

| # | 议题 | 决定 | 落地 |
|---|---|---|---|
| 1 | 是否两套实现并存一个版本周期 | **接受**，用 `agent_impl` 开关分流 | 7.1 |
| 2 | Rust 版版本号起点 | **`3.0.0`**（.NET 版停在 `2.x`） | 7.1 |
| 3 | CRT 链接方式 | **静态 CRT**，无 `vcruntime*.dll` 依赖 | 4.5 |
| 4 | P4 期间是否允许边角行为延后 | **允许**，但必须在缺口表里逐条列出 | 3.10 |
| 5 | 是否同期做代码签名 | **不做**，R4 风险接受 | 九章 R4 |
| 6 | 通讯方式 | **一步到位纯 TCP**，不留文件桥回退 | 第三章 |
| 7 | 离线投递 | **去掉**。代理未连接 → 开跑前阻止并提示 | 3.7 |
| 8 | 谁监听 | **主控监听 `127.0.0.1`，代理反向连接**（安全论证见 3.2） | 3.1 / 3.2 |
| 9 | 代理启动感知 | 主控显示代理状态（在线/离线/版本/完整性）；**连接建立即"已启动"** | 3.9 / 7.4 |
| 10 | 谁落盘 | **代理不写任何桥文件**；`stats` / 日志留档全由主控落盘。代理只写自己的运行日志 | 3.11 |
| 11 | 身份校验方式 | **用密码做挑战应答**（不用 PID→SID 令牌校验） | 3.3 |
| 12 | 密钥来源 | **固定复用该通道已保存的 RDP 密码**，不提供独立的"代理密码"入口 | 3.3.1 |

> 后续若变更，改本表并写明原因，不要在正文里悄悄改。

---

## 第零章 台账

| 批 | 内容 | 产出 | 自测 | 入库 |
|---|---|---|---|---|
| P0 | **协议冻结**：消息表 + 帧格式 + 身份校验规则 + 黄金样本 | `docs/agent-protocol.md` + `tests/fixtures/agent/`（16 份样本）+ `tools/agent-fixtures/` | 样本验证全绿（含 HMAC 交叉验证）；主工程冒烟全绿 | **2026-11-30 · `5bd97db` · 已推送** |
| **P0.5** | **双端改 TCP**：主控服务端 + C# 代理客户端 + **密码挑战应答 + `agent.key` 下发与 ACL**；文件桥退休 | `AgentProtocol` / `AgentKeyStore` / `AgentSessionServer` / `AgentSessionClient` / `AgentSessionGateway` / `AgentSessionManager` | 端到端跑通一条任务，错误密码被拒 | **a `37ba348` · b `fb42c4f` · c `6b7d775` · d1 `d22dc6a` · d2 `fd8ec0a`，均已推送**；d 遗留项见 0.5 |
| P1 | Rust 骨架：连接/重连 + 消息收发 + 状态推送 | `agent-rs/`，骨架已落地（任务执行留 P4） | 与 P0 样本逐字节比对 + 真实 Rust↔主控握手 | **骨架已推送 `946d026`**；执行器留 P4 |
| P2 | 进程管理：启动 / 监控 / 进程树五步终止 | `proc.rs` + `examples/proc_cli.rs` | 差分测试（Toolhelp32 / 后代 / 终止） | **已推送 `f59dcdf`** |
| P3 | 外部日志抽水：编码探测 / 增量读 / 降噪闸门 | `logtail.rs` + `winfs.rs` + `text.rs` + `examples/logtail_cli.rs` | 差分测试（12 组夹具逐拍比对） | **已推送 `e1dfff2`** |
| P4 | 任务执行器：script / wait / finish + 并发组 + 超时 + 收尾 | `runner.rs` + `task.rs` + `monitor.rs` + `time.rs` + **缺口表** | 差分测试（最重要） | **已推送 `2af63d5` / `22c39ab` / `40addd0`** |
| P5 | 统计 / **截图（经 `shot` 消息回传）** / 会话收尾 | `stats.rs` + `shot.rs` + `wts.rs` + 会话层读路径 | 冒烟 + 真机 | **已推送 `221af0a` / `69b8856`** |
| P6 | **提权**：计划任务（参数带 `--connect`）+ 完整性上报 + **卸载清理（含 `agent.key`）** | `integrity.rs` + `AgentAutoStartTask.cs` + 改 `RdpSessionService` / `AgentStartGate` / 安装器 | 冒烟 38 项 + 真机（见 6.4） | **已推送 `e683105` / `35eb8a6` / `c9bb3db`** |
| P7 | 双实现并存与切换 | `agent_impl` + 部署分流 + 主控侧日志投影 + 四种状态 | 冒烟（新增 42 项）+ 主控/代理双向编译 | **已推送 `1f17934` / `a6def69`** |
| P8 | 真机矩阵与切换默认 | `AgentMatrixCheck` + 默认翻 `rust` + CI/安装器硬带 Rust 载荷 | 冒烟（新增 14 项，矩阵 11 条自动化）+ 人工 2 条待验（安装器编译已由 CI 兑掉） | **已推送 `6220659` / `a0b48c4` / `ca3c48c`**；人工项见 0.13、CI 修复见 0.14 |
| P8.5 | 装完代理离线的现场修复 | 自启项参数改 `--connect`（`.lnk` 三处）+ 端口取默认通道 + 旧项迁移 | 编译 0 错 + 冒烟新增 7 条 | **已推送 `04576a0`**；见 0.15 |
| P8.6 | 目标桌面黑终端 | Release 编成窗口子系统 + 写线程诊断落文件 + 版本 3.0.1 | 冒烟新增 2 条（源码 + PE 子系统），2852 PASS | **已推送 `7f56e02`**；见 0.16 |
| P8.7 | 一个通道一条自启任务 | 任务名带通道 id + 一次部署覆盖全部通道 + 预检拆三层事实 + 回执与判据分家 | 冒烟 2859 PASS（新增 5 条）+ 双向编译 0 错 | **已推送 `7388254`**；见 0.17 |
| P8.8 | 实时日志一直为空 | `logtail.rs` 接进 runner：每任务一个抽水器 + 250ms 抽水线程 + 只发原始行 | 新增端到端用例（脚本日志行真的回到主控）+ cargo test 68 | **已推送 `b47cf49`**；见 0.18 |
| P8.9 | 装完仍空：任务日志路径过期 | 5 秒没匹配到文件发 warn 帧（点名任务与路径）+ 发帧收口 | 新增端到端用例（不存在的目录 → warn 帧） | **已推送 `596bd1f`**；现场改路径即好，见 0.19 |
| P9 | 开跑流程：先连再等 | 去掉「代理未连接」弹窗 → 先连通道 → 等代理 45 秒 → 超时才判失败 | 编译 0 错 + 冒烟断言改写（禁旧弹窗文案） | **已推送 `5d2116c`**；见 0.20 |
| P10 | GUI 操作录制/回放 | 按控件身份录制与回放，分辨率/DPI/窗口位置变化不点错 | 语法校验 + 空录制/空回放跑通 + 安装器随包 | **已推送 `2a919d4`**；见 0.21 |

> **P0.5 是新插入的**：协议要换，就必须先把 C# 两端改成同一套协议，否则并存期要维护两套。
> P1–P5 的 Rust 工作不动，只是把"文件桥"换成"会话"。

### 0.1 P0 实施记录（2026-11-30，提交 `5bd97db`）

1. 协议规范落 `docs/agent-protocol.md`；黄金样本 16 份落 `tests/fixtures/agent/`，
   由 `tools/agent-fixtures/AgentFixtures.csproj` 链入真实 C# 模型产出，可重复生成。
2. `auth-vectors.json` 已用 C# `HMACSHA256` 与 Python `hmac` 独立实现交叉验证，
   key 与 mac 逐字节一致。
3. **冻结时发现并修复一个既有 bug**：`TaskConfig.ExternalLogKeywordsText` 的
   `[JsonIgnore]` 写在 XML 注释同一行，被整行吞掉，导致这个 UI 派生属性一直被序列化进
   `config.json` 和 `command.json`。已改为独立行。主控忽略未知字段，历史配置不受影响。
4. 新增 `repo/.gitattributes`，对 `tests/fixtures/agent/**` 与 `tools/agent-fixtures/*.py`
   固定 `eol=lf`。本机 `core.autocrlf=true`，不固定会在 checkout 时把换行变成 `\r\n`，
   逐字节比对必失败，且 NDJSON 帧尾多一个 `\r`。
5. 自测：样本验证脚本全绿；主工程冒烟（不带 `-p:Platform=x64`）全部通过。
6. **留给 P0.5 的动作**：抓一遍真实 TCP 连接的消息流，替换当前按规范手写的信封，
   作为 P1 的唯一基准。

### 0.2 P0.5a 实施记录（2026-11-30，提交 `37ba348`）

1. 新增 `Services/AgentProtocol.cs`：15 种消息的帧模型、严格反序列化、NDJSON 分帧读写。
   冒烟覆盖 P0 全部 28 行样本逐字节往返、粘包/拆包、大小写严格、残帧拒绝。
2. 新增 `Services/AgentKeyStore.cs`：密钥派生、HMAC 计算、原子写与 ACL 回读断言。
3. **两处规范修正已同步回协议文档**：
   - 字段顺序固定 `type`、`id` 在最前。`System.Text.Json` 序列化继承类型时会把派生类字段
     排在基类之前，直接序列化会让 `type`/`id` 落到行尾，与冻结样本不一致；
     实现改为显式有序字典输出。Rust 侧必须按第 5 章表格顺序输出。
   - ACL 改为**切断继承 + 显式白名单**，不用 `BUILTIN\Users` 显式 Deny。
     通道账户本身属于 Users 组，Deny 优先于 Allow 会把它一起挡住，代理将读不到 key。
4. 主工程 Debug x64 编译通过；冒烟全绿。
5. 冒烟工程（工作区 `_smoke/`，不在 git 仓库内）新增 `AgentProtocolCheck.cs`，
   并显式引用 `Microsoft.WindowsDesktop.App` 以取得 `FileInfo.Get/SetAccessControl`；
   主工程由 WinUI 间接带入该框架，冒烟必须自己声明。

### 0.3 P0.5b 实施记录（2026-11-30，提交 `fb42c4f`）

1. 新增 `AgentSessionClient`：代理回连、认证、`hello` 上报、重连退避（3 s→10 s，
   前 5 次写日志）、`ping/pong`。读帧线程只把 `command` / `stop` 投递到 channel，
   **不参与任务执行** —— 保住计划书 4.3 的第 3 条纪律。
2. 新增 `AgentSessionTransport`：以内存 `RdpStatus` 作累加器，把既有几十处状态回调
   翻译成 `status` / `log` / `stats` 消息，不写任何桥文件。
3. `AgentHost` 改为解析 `--connect:host:port`，缺参数直接写 `startup_error` 退出，
   不退化成"无连接运行"。`RdpTargets` 增加 `--agent` 开关识别与新参数解析。
4. `RdpAgentRunner` 的停止从 500 ms 轮询改为 `RequestStop(bool)`，由 stop 消息直接调用。
5. 协议文档的握手顺序统一为样本顺序 `challenge → auth → hello → hello_ok`。
6. 冒烟里 6 条针对文件桥轮询的源码判据改写为 TCP 语义的等价判据
   （退避上限、读线程不执行任务、连上后清零、配置错误落盘、空闲归属、停止无残留），
   **判据数量未减少**。主工程 Debug x64 编译通过，冒烟全绿。
7. 当前为中间态：代理已不发桥文件，主控侧仍在读桥（P0.5c 处理）。

### 0.4 P0.5c 实施记录（2026-11-30，提交 `6b7d775`）

1. 新增 `Services/AgentSessionServer.cs`：一个实例对应一个账户/端口，
   只绑 `127.0.0.1`；`challenge → auth → hello → hello_ok` 握手，
   密码错误只回 `hello_reject`，不下发任何指令；同一账户只留一条会话，
   新连接顶掉旧连接；`status` / `log` / `stats` / `shot` 分别进 channel，
   在线判据为「会话建立且 20 秒内有消息」。认证连续失败 3 次冷却 30 秒。
2. 冒烟 `AgentSessionCheck` 端到端覆盖握手、身份读取、指令下发/接收、
   状态/实时日志、停止，以及错误密码拒绝与拒绝后不下发指令，全绿；
   主工程 Debug x64 编译 0 错误。
3. 修复三处协议实现问题：
   - `AgentProtocol.Serialize` 原先直接写 `frame.Type`，调用方未设值时帧首字段为空；
     改为按帧类型自动推断 `type`，`ping/pong` 保留对象自身取值。
   - `AgentSessionClient` 原先在握手成功后才置 `_connected`，把握手自己的
     `auth` / `hello` 当成「会话未连接」丢弃；改为连接建立即允许写。
   - 服务端单次认证失败原先无日志，改为记录拒绝原因（不写 nonce/MAC/密码）。
4. **TCP 收尾坑（已写入实现注释）**：代理按协议在 `auth` 后立刻发 `hello`；
   服务端若认证失败即关 socket，接收缓冲里未读的 `hello` 会让 `closesocket`
   发 RST，客户端读不到 `hello_reject`，只看到 connection reset。
   修法是先把在途帧读完再回拒绝帧。Rust 侧实现拒绝路径必须保留同样顺序。
5. 当前仍为中间态：`AgentSessionServer` 只是独立类 + 冒烟验证，
   主控开跑路径尚未接入；P0.5d 负责接入并让文件桥退休。

### 0.5 P0.5d 实施记录（2026-11-30，d1 `d22dc6a` / d2 `fd8ec0a`）

1. d1 新增 `IRdpChannelGateway`：`RdpBridge` 与 `AgentSessionGateway` 共用同一组
   「下发指令 / 复位状态 / 读状态 / 读实时日志 / 写停止」方法，
   状态机与完成判定不必重写。`AgentSessionGateway` 把 log 帧按 Seq 游标消费，
   把 stats / shot 帧单独缓冲，供后续落盘。
2. d1 新增 `AgentSessionManager`：启动时按所有已配置通道开户（监听 127.0.0.1），
   用该通道已保存的 RDP 密码派生 `agent.key`，写盘带 ACL 回读断言；
   保存密码成功后立即 `RefreshKey`，服务端每次握手重读 key，代理下次重连生效。
3. 通道新增 `agent_port`（单通道设置新增 `target_agent_port`），
   `RdpConfig.Sanitize()` 一次性分配并落盘（23200 起，跳过已占用），
   **不按列表序号推导**，避免删通道后已部署代理的 `--connect` 参数失效。
4. d2 主控开跑路径改走网关：下发指令、归属复位、1 Hz 状态/日志读取、
   停止与重发全部不再碰 `command.json` / `status.json` / `stop.json`。
   开跑闸门改为「会话建立且 20 s 内有消息」，不在线直接阻止并提示。
   代理日志帧由主控按通道归档（TRACE/DEBUG 仍按降噪闸门过滤）。
   单通道与多通道共用同一路径；`RdpChannelSession` 只依赖网关接口。
5. 自测：冒烟新增 8 条会话网关判据（含未连接拒绝下发、Seq 游标去重、
   源码判据「开跑路径确实走网关」），主工程 Debug x64 编译 0 错误，
   全量冒烟全绿；两处源码锚点（`WriteCommand` / `ChannelFromSettings`）随实现同步更新，判据未删。
6. **遗留（P5 已处理，见 0.10）**：`stats` / `shot` 帧已到主控但尚未落盘 —— 现有 `stats-sample`
   的 `records` 里没有脚本名，按现格式写入会把所有脚本并成一条；需要扩协议字段并同步
   黄金样本后再落盘。缺口已登记进 `docs/agent-protocol.md` §9（提交 `b0bc641`）。
   `RdpBridge.cs` 暂保留给统计读取与「打开桥目录」入口，执行链路已完全不走它；
   原计划「P5 迁走这两处后整文件删除」**未执行**：C# 代理与既有通道仍在用文件桥，
   真要删得等 P7 双实现切换完成（理由见 0.10 第 5 条）。

### 0.6 P1a 实施记录（2026-11-30，提交 `946d026`）

1. 工具链：经本机 7897 代理安装 rustup，stable 1.100.1（x86_64-pc-windows-msvc）；
   MSVC 链接器在 VS 2022 BuildTools 里，构建时需把它加进 PATH。
2. 新建 `winui3/agent-rs/`：仅 `serde` + `serde_json`（开 `preserve_order`）两个依赖。
   base64、SHA-256/HMAC 自己实现，不引第三方 crate —— 少依赖且能逐字节对齐 C#。
3. `proto.rs` 按 P0 样本字段顺序定义 15 种帧；`secret.rs` 派生 key、算 MAC、
   按 C# 规则归一化 Slug；`session.rs` 独占写线程 + 解析投递分离的读循环，
   重连退避 3 s→10 s，连上过就清零。
4. 产物：Release 441 KB，`dumpbin /DEPENDENTS` 只有 `ADVAPI32 / KERNEL32 / WS2_32 /
   bcryptprimitives / ntdll / api-ms-win-core-synch-l1-2-0`，**没有 vcruntime\*.dll**，
   静态 CRT 目标达成。
5. 自测：`cargo test` 4 项全绿 —— P0 全部 NDJSON 样本逐字节往返（≥28 行）、
   HMAC 向量与 C# 交叉验证、Slug 归一化、坏帧拒绝；
   C# 冒烟新增真实 Rust 代理与主控服务端握手/下发/状态回传 4 项，全绿。
6. 已知缺口已登记协议 §9：P1 骨架收到 `command` 只回 `phase=error`（P4 补执行器），
   完整性由环境变量注入默认 unknown（P6 补探测），日志时间为 UTC（P5 补 chrono）。
   **P4 完成前不得用 `agent_impl=rust` 部署**。

### 0.7 P2 实施记录（2026-12-01，提交 `f59dcdf`）

1. `proc.rs` 五步终止与 C# 完全同序：Toolhelp32 快照记树 → `taskkill /PID <pid> /T /F`
   → 复查① → 剩余从叶子往根 `TerminateProcess` → 200 ms 后复查②。
   结论只来自「目标还在不在」，不看 taskkill 退出码；后代一律按 **PID** 登记。
2. Toolhelp32 结构按 x64 精确对齐：`th32DefaultHeapID` 是 `ULONG_PTR`、必须带 `dwFlags`，
   `PROCESSENTRY32W` 必须 568 字节；`SHELLEXECUTEINFOW` 必须 112 字节。
   两个尺寸都写进单测 —— 错一个字段就会读到错位的镜像名/父 PID，且不会报错。
3. 启动：`CreateProcess` 路径遇到 WinError 740 自动降级 `ShellExecuteEx(runas)`；
   用户取消 UAC 返回 `Cancelled`，调用方必须写日志，不能静默失败。
   监控：普通子进程用 `try_wait`，提权进程用 `WaitForSingleObject + GetExitCodeProcess`；
   句柄在 `Drop` 里 `CloseHandle`。
4. 差分测试：新增 `examples/proc_cli.rs`（不随代理发布），C# 冒烟直接调用它，
   对比同一个 PID 的父 PID、从父进程枚举到自己、以及 Rust 终止 ping 整树后
   C# `ProcessHelper.IsSameProcessAlive` 复查无残留。Rust 单测 8 项 + 黄金样本 4 项全绿。
5. 已知差异：`start_process` 的参数切分只处理空白与双引号，不支持转义引号/反斜杠转义；
   任务参数以 `--autostart` 这类简单形式为主，P4 接真实任务表时若遇到复杂参数再补
   `CommandLineToArgvW` 对齐。Release 仍为 441 KB、无 vcruntime 依赖。

### 0.8 P3 实施记录（2026-12-01，提交 `e1dfff2`）

1. 三个新模块，职责不重叠：
   - `winfs.rs`：FindFirstFileW 枚举（与 `Directory.EnumerateFiles` 同源）+ `GetFileAttributesExW`
     元数据 + MultiByteToWideChar(936) 解码；
   - `text.rs`：规整（ANSI / 控制字符 / 压空白 / 截断）、三写法级别识别、关键字命中、归档闸门；
   - `logtail.rs`：逐文件 cursor（offset / creation / 64 字节锚点 / pending / 进度段 / BOM 状态）。
2. **不引 encoding_rs**：GBK 的权威实现就是代码页 936 —— .NET 的
   `Encoding.GetEncoding(936)` 内部也是 `MultiByteToWideChar`。直接调同一个系统函数，
   边缘字节映射与主控端逐字节一致，也省掉两万多码位的表。Release 体积未变（441 KB），
   `dumpbin` 仍无 vcruntime。
3. 逐条复刻 `ExternalLogTail` 的未适配链路（`view=raw`），包括四个容易写错的点：
   - `offset` 只提交"已经进了 `Pending` 的字节"，行数上限截断时下一拍从同一位置重读；
   - 孤立 `\r` 是进度刷新而非换行（`10%\r20%\r30%\n` 只出 `30%` 与后续整行）；
   - 字符宽度按 BOM 决定（UTF-16=2、UTF-32=4），行界比较按码元对齐；
   - 单行超 64 KB 进"丢弃扫描"，命中行界时用 `[日志行原始字节超限，已截断]` 收尾。
4. 长度一律按 **UTF-16 码元**算（`string.Length` 的等价物）。截断点落在代理对中间时
   Rust 退一个码元保住完整字符，C# 会留下孤立高位代理 —— 只在含 emoji 的超长行上有差别，
   已登记在协议 §9。
5. 差分测试：新增 `examples/logtail_cli.rs`（不随代理发布），支持 `append / truncate /
   rename / poll / drain` 的动作序列 —— 截断重建、半行补齐、文件轮转都跨拍，
   一次性进程比不出真实行为。C# 冒烟用 `ExternalLogTail(view=raw)` 跑同一夹具、
   同一动作序列，**逐拍逐行**比对文本 / 级别 / 关键词命中。
   12 组夹具全 PASS，另 Rust 单测 29 项（含 `FindDataW`=592 字节、GBK 解码、
   进度条、BOM 码元切分）+ 黄金样本 4 项全绿。
6. 本段未接线的部分（P4 处理）：`logtail` 只负责"抽出行"，**不做投影与逐脚本精简**
   （`ExternalLogProjector` + 4 个 adapter，共约 2000 行）—— 那是显示形态，属于主控侧；
   `Tick()` 的心跳/中断提示同样未移植。两处均登记在协议 §9。

### 0.9 P4 实施记录（2026-12-01，提交 `2af63d5` / `22c39ab` / `40addd0`）

1. 四个新模块，按「数据 / 探测 / 执行 / 时间」切开：
   - `task.rs`：`command.tasks[]` 内层结构，逐条对齐 `TaskConfig.Sanitize`
     （收尾恒启用、`wait_seconds` 夹到 0–3600、`order` 缺省回落序号、
     关键词归一化、清理三栏 `split_text(...).join("; ")`）；
     六个枚举各自的 `normalize`（未知值回落默认，不报错）与 `label`。
     排序键与 C# 一致：`(is_finish, order)` 稳定排序。
   - `monitor.rs`：对齐 `BuildMonitorSpec` 的四级优先级
     `window_keywords → process_keywords → wait_mode + wait_process_name → direct_process`；
     `EnumWindows` 回调用 `extern "system"` 且**回调内绝不 panic**（unwind 穿过原生帧直接 abort）；
     命令行关键词走 powershell CIM，8 秒预算 + 750 ms/32 条缓存，**查询失败不写缓存**。
   - `runner.rs`：执行器主干（约 1600 行），见第 2 条。
   - `time.rs`：`GetSystemTimePreciseAsFileTime` + `FileTimeToLocalFileTime`，
     `iso8601()` 取 `FILETIME` 低位正好 7 位小数，**不引 chrono**；`hhmmss()` / `date_text()` /
     `format_seconds()`（MM:SS，超一小时升 HH:MM:SS）。`log.rs` 的时间同步从 UTC 改为本地。
2. 执行器四条纪律（写进模块头注释，违约即出事故）：
   - **读线程不执行**：`read_loop` 只做「解析 → 投递」，任务跑在独立线程；
   - **停止是可取消等待**：`StopFlag` 用 `Mutex<bool>` + `Condvar`，`wait(timeout)`
     在停止时立刻返回 true，所有等待（监控节拍、启动确认、送回车）都走它；
   - **收尾只登记**：`finish` 任务不真断开，只记「已登记收尾」，真断开/注销留给 P5；
   - **异常 ≠ 停止**：出错写终态为 `error`，绝不动停止标志。
3. 并发组**不能用 `thread::scope`** —— `scope` 在闭包返回时强制 join 全部线程，
   「只等组首」就退化成「等全部」。改为 `Vec<JoinHandle>` + `Arc<Mutex<Vec<(usize, RunOutcome)>>>`，
   `wait_first` 只 join 第一个，组内逐个起、间隔 200 ms。
4. 清理（`cleanup_for_tasks`）顺序也是学 C#：学后代 → 直接脚本进程 → 后代（跳公共宿主）→
   监控命中镜像名 → 三段名单（启动脚本进程 / 目标进程 / 游戏与扩展进程）→ 窗口标题兜底 → 复查。
   **踩到过的坑**：清理里的节拍写成 `self.stop.wait(350ms)` 是错的 —— 清理时停止标志必然为 true，
   `wait` 立刻返回 true 就把后面所有清理全 `return` 掉了（「点了停止游戏还在跑」正是这个形状）。
   清理节拍一律 `std::thread::sleep`，注释标明「这是清理节拍，不是可取消等待」。
5. **中文镜像名 panic**：`bare_image_name` 用 `text[len-4..]` 按字节切 `.exe`，
   遇到「带清理名单的脚本」这类中文任务名（会被当镜像名用）直接
   `start byte index 5 is not a char boundary` → 进程 abort、`phase` 为空、检查全红。
   改为 `checked_sub` + `is_char_boundary`，补 `bare_image_name_handles_multibyte_names`。
6. 缺口表从 7 条扩到 **13 条**（协议 §9），本段关闭 3 条：
   #2 任务执行 → 已实现；#4 运行日志本地时间 → 已实现；#11 按关键词清理 → 已实现（差异仅日志措辞）。
   新增：#12 第二条 `command` 立即 `ack{ok:false}` 拒绝；#13 超时分支无自动化用例
   （`timeout_minutes` 最小 1 分钟，冒烟跑不动）；#8/#9/#10 明确 P5 兑现。
7. 验证：`cargo test` **56 项** + 黄金样本 **4 项**全绿；C# 冒烟新增 6 组真机行为
   （短脚本 / 等待任务 / 并发组 / 收尾 / 停止杀树 / 按名单清理）全 PASS，其中
   并发组 3.8 s（串行下限约 6 s）、停止后树外进程确实被关。
   Release 648704 字节，`dumpbin` 仍无 `vcruntime*.dll`。
   **P5 未完成前仍不得用 `agent_impl=rust` 部署。**

### 0.10 P5 实施记录（2026-12-01，提交 `221af0a` / `69b8856`）

1. 三个新模块，各管一件事：
   - `stats.rs`：按脚本名累计「次数 / 总时长 / 平均值 / 最后一次」。口径逐字段对齐
     `RuntimeStatsManager`：PascalCase 键、整数不写成浮点（`AverageSeconds: 180` 不是 `180.0`）、
     `Math.Round` 的五取偶（用 `round_ties_even`，不是 `round`）。
     落盘位置**有意偏离 C#**：改落 `%ProgramData%\Yomori\runtime_stats\<账户>` ——
     C# 那处在 `<exe 目录>`，代理副本装在 Program Files 下时未提权静默写不进去。
     主控读的仍是它自己那份 `stats.json`，代理这份只服务于「同机多次跑同一脚本算平均」。
   - `shot.rs`：GDI 抓虚拟全屏（`src|CAPTUREBLT`）→ GDI+ 编码 PNG → base64 进 `shot` 帧。
     用 GDI+ 而不是自写 PNG 编码器：C# 的 `Bitmap.Save` 底层就是它，同档图像才可比；
     手写 stored-deflate 会让 4K 截图涨到 8 MB base64，贴着 12 MB 帧上限。
     GDI+ 是扁平 C 接口，不引 COM、不 `CoInitialize`；`GdiplusStartupInput` 在 x64 必须 24 字节。
   - `wts.rs`：收尾动作真执行。会话号取**当前进程所在会话**（`ProcessIdToSessionId`），
     `bWait` 一律 FALSE；读不到会话号就跳过 —— 绝不拿 0（服务会话）去调 WTS 断别人的台。
     注销前先把握手终态与 `bye` 排进写队列并等 300 ms，否则主控看到的是「代理凭空消失」。
2. 统计归属按决策 10 落地：**代理不写桥文件**，`stats` / `shot` 由主控落盘
   （`AgentArtifactSink`）。`stats.records[]` 补 `Name`（协议缺口 #1）：
   原来那批记录是字典的**值**，压进数组脚本名就丢了，主控按旧格式落盘只会并成一条。
3. **会话层两个真问题（本段最要紧的部分）**：
   - **空闲即掉线**。原读路径是 `BufReader::read_line` + 握手后把 socket 读超时清成 `None`。
     实测清掉之后读**仍会在 5 秒报 10060**，代理于是把「没数据」当成断线，空闲 5 秒就自己重连；
     日志表现是「已连接 → 5 秒后失败」的死循环，停止与超时的终态全丢在旧连接上。
     重写为 `LineReader`：自己管缓冲与 `\n` 分帧，读超时翻译成「这一拍没数据」，
     缓冲区原样保留，断线只认 EOF 与真错误。这同时解决了 `read_line` 超时丢半截行的问题。
   - **代理从不发心跳**。主控按「20 秒内有消息」判在线，代理空闲时不发一个字节 →
     主控把在线通道判成掉线 → 用户点开跑被闸门拒。现在按 `hello_ok.heartbeatSeconds`
     （缺省 10、下限 3）在空闲拍发 `ping`。协议 §6 原先写的是「主控发 ping」，
     实际两端都没实现，本次一并改正为「代理发、主控回 `pong`」。
4. **冒烟自己踩的坑（必须记住）**：`CheckFinishTask` 的收尾任务配的是 `disconnect`。
   P4 阶段 Rust 只登记不执行，所以一直「安全」；P5 真实现之后，这条用例**真的把跑冒烟
   的那个会话断开了**（日志「已断开会话 1」），本机 `qwinsta` 当场从「运行中」变「断开」，
   之后所有依赖桌面的用例集体失效（`BitBlt 抓屏失败`）。已改为 `Keep` 并写明原因。
   **结论：自动化里不许出现 disconnect / logoff 的收尾动作**，真断开只能人工验（缺口 #14）。
5. 与计划的一处偏离：计划写「P5 迁走 stats / shot 后 `RdpBridge.cs` 整文件删除」，
   实际**不删**。C# 代理与既有通道仍在用文件桥读写 status / command，
   统计读取方（`StatsSourcePlanner`）也还在读桥目录；真删要等 P7 双实现切换完成。
   本段只把**写入**路径收到主控（`AgentArtifactSink` → `RdpBridge.WriteStatsSnapshot`）。
6. 缺口表 13 → **15 条**（协议 §9）。本段关闭：#1 stats 带脚本名、#8 超时截图、
   #9 收尾动作真执行、#13 超时分支端到端（已被冒烟覆盖）。
   新增：#14 断开/注销无自动化用例（跑一次就把冒烟自己杀掉，只能人工验）；
   #15 统计存两份（代理一份只服务本机平均）。#5 外部日志投影、#6 心跳提示
   **定案移交主控侧**：投影是纯行变换，主控已有现成实现与 adapter，代理只发原始行 + 级别，
   P7 接线时在主控对收到的 `log` 帧再投一次。
7. 验证：
   - `cargo test` **65 项**（新增 9 项：统计合并与取偶、PNG 头与 base64 还原、
     `GdiplusStartupInput` 尺寸、`safe_component` 保留中文、会话号可读）+ 黄金样本 **4 项**全绿。
   - C# 全量冒烟 **全部通过**（0 FAIL）。P5 新增/加固 12 项，关键值：
     `stats 记录带脚本名`、`stats 跨轮累计到 2 次`、`超时后目标进程被强制结束`、
     `收到超时前/后两张截图 -> before_kill:4267x1440 | after_kill:4267x1440`、
     `截图 base64 能解回真正的 PNG -> 210238 字节，头 89-50-4E-47`。
     修完读路径后代理会话日志**只有 1 次连接、0 次重连**。
   - Release **684032 字节**（P4 是 648704），`dumpbin` 仍无 `vcruntime*.dll`。
   - 冒烟加了 `YOMORI_SMOKE_KEEP=1`：失败时保留临时目录并打印路径，
     代理自己的运行日志与截图都在里面（排查这次掉线全靠它）。
8. **仍不得用 `agent_impl=rust` 部署**：P6（提权 / 完整性上报 / 卸载清理）与
   P7（双实现切换）都还没做。

### 0.11 P6 实施记录（2026-12-01，提交 `e683105` / `35eb8a6`）

1. **Rust 侧只做一件事：把完整性级别从"环境变量"换成"真探测"**（`integrity.rs`）。
   用 `TokenElevation` 而不是 `TokenElevationType` —— 后者在 UAC 关闭的账户上恒为
   `Full`，分不清"真管理员"和"UAC 被我关了"；前者直接答"这个令牌现在是不是完整的"，
   与 C# 的 `Environment.IsPrivilegedProcess` 同语义。探测失败按 `medium` 上报：
   宁可显示"未提权"，也不谎报之后让用户去撞 UAC。
   冒烟顺带改了口径：不再注入 `YOMORI_AGENT_INTEGRITY`，而是断言**代理上报的级别
   与本进程实际权限一致**（`Rust 代理身份正确 -> 3.0.0/rust/medium`）。注入就等于
   把要验的东西绕过去了。
2. **主控侧新增 `Services/AgentAutoStartTask.cs`**：XML 生成是纯函数，
   `schtasks /create /tn /xml /f` 三条系统调用。`ExecutionTimeLimit=PT0S`、电池两项
   `false`、`StopOnIdleEnd=false`、`IgnoreNew`、`InteractiveToken` 每一条都对应一个
  踩过的坑，注释里写明了。
3. **任务名必须纯 ASCII 且不撞车**：去 `机器名\` 前缀与 `@域` 后缀、只留 `[A-Za-z0-9_-]`；
   一旦改写过（含中文账户名）就追加 FNV-1a 稳定短哈希 —— 否则「张三」「李四」会被
   归一成同一个 `_______`，两个账户抢同一条任务，登录时互相顶掉。
4. **三条降级路径一律说出口**（这是本段最容易做错的地方）：
   没分配端口 / 账户不在 `Administrators` / `schtasks` 注册失败或被策略拦 →
   退回 `.lnk` 并在部署结果里写明"本次降级为普通权限"。静默降级会变成
   「部署看起来成功、目标程序照样弹 UAC」这种最难查的形态。
   复核也不信返回码：注册后必须 `TryQuery` 再查一次。
5. **双代理**：`CleanupAllStartupShortcuts()` 连**当前名**的 `.lnk` 一起删。
   升级用户同时有 `.lnk` 和任务时，登录会起两个代理抢同一路通道 ——
   `IgnoreNew` 只挡同一个任务，挡不住快捷方式拉起的那一份。
6. **卸载清理**：删任务 → 删 `.lnk` → 删桥上的固定文件（**含 `agent.key`**）→ 删副本。
   只删 `agent.key` / `status.json` / `command.json` / `stop.json` / `stats.json` /
   `live-log-*.ndjson`，**不** `DelTree` 整个 `rdp\<账户>`（那里还有截图和用户日志）。
   安装器 `[Code]` 同步：`DeleteAgentTasks` + `RemoveAgentSecrets`，
   顺序 `taskkill` → 删任务 → `DelTree`。
7. **闸门**：`AgentStartGate` 加「自启判据可注入」的重载，原签名一行没动 ——
   既有 6 处按路径调用的冒烟断言全部保持绿色。
8. **顺带修掉一个可观测性缺口**：`AgentSessionServer` 原来把 `ack` 帧直接丢掉，
   代理拒收（上一轮没跑完）时两端日志都查不到原因，用户看到的是"点了开始但没反应"。
   现在记 `LastAck` 并写一条日志。
9. 验证：
   - `cargo test` **68 项** + 黄金样本 4 项全绿（新增 3 项：级别取值、文案、连查一致）。
   - C# 全量冒烟 **全部通过（0 FAIL）**，P6 新增 38 项，关键值：
     `中文账户名归一后是纯 ASCII -> YomoriAgent____23fc39c2`、
     `不同中文账户名不会撞同一个任务`、`XML 能被解析且根节点是 Task`、
     `路径含 & < 时 XML 仍可解析`、`代理上报的完整性级别与本进程实际一致 -> 代理=medium 期望=medium`。
   - 一条 `[SKIP]`：**计划任务真机往返（注册/查询/删除）** —— 当前进程未提权，
     且本机沙箱把 `schtasks.exe` 列入黑名单（任何调用方式都被拦）。
     这一条只能在真机、以管理员身份验，已并入 6.4 的验收项。
10. **偏离**：`AgentAutoStartTask.cs` 没能从 `Yomori.Agent` 工程排除 —— 引用点在
    `RdpSessionService` 里，而那个文件本来就在代理的编译范围中。代理运行期一次都不会
    调用它（注册只发生在主控端部署时），文件头已写明。
11. `AgentVersion` 2.1.9 → **2.2.0**：`RdpSessionService` 链接进代理工程，
    这次改动让载荷字节变了，而版本号是安装器判断"要不要替换副本"的唯一判据。
12. **仍不得用 `agent_impl=rust` 部署**：P7（双实现切换）还没做；
    提权链路的真机验证（6.4 六项）也还没跑。
    → **P8 解除**：开关与分流已就绪、默认已翻 `rust`；6.4 仍缺真机往返，
    已作为人工项登记在 0.13（沙箱禁 `schtasks.exe`，开发机跑不了）。

### 0.12 P7 实施记录（2026-12-01，提交 `1f17934` / `a6def69`，已推送）

P7 分三段落地，对外可观察的行为一次给全：**开关能切、日志不变形、状态分得清**。

#### P7a `agent_impl` 开关与载荷分流

1. **配置项** `rdp.agent_impl`（`dotnet` / `rust`，默认 `dotnet`）。取值经
   `AgentImpls.Normalize` 归一：只认 `rust`（大小写不敏感），其余一律回落 `dotnet`。
   刻意不抛错、不留空 —— 这个值决定"部署哪一份载荷"，留空会让部署走到
   「两个目录都找不到」的岔路上，报出来的错与真实原因无关。
2. **载荷目录分开**（`<BaseDir>\agent\` 与 `<BaseDir>\agent-rust\`）。两个 exe **同名同路径**，
   共用一个目录时打包阶段后一个会覆盖前一个。
3. **身份判据自动分流**：源目录有没有 `<stem>.dll` 就是两种载荷的天然分界 ——
   有（.NET）走三件套逐字节比，没有（Rust 单文件）走整文件 SHA-256。
   不传"是不是单文件"的开关，因为漏传的表现是"每次都全量重铺"或"改了却不更新"。
4. **副本目录标记** `agent_impl.txt`：两套载荷的 exe 同名，只看文件名分不出目录里躺的是哪一套。
   标记与目标实现不符 → 整目录重建（否则 .NET 那份的 300 多个依赖文件会永远留着）。
   标记缺失按 `dotnet` 处理 —— P7 之前部署的副本一定是 .NET 那份，不能因为升级就把所有人判成要重建。
5. **Rust 载荷缺失时部署直接失败**，绝不回退成"复制主控端整个目录"：
   回退等于静默把 .NET 那份又铺一遍，而两种实现的界面表现几乎一致，这种错很难在现场认出来。
6. **`TryDowngradeAgentManifest` 收紧**：原来判"含 asInvoker 才免改"，Rust exe
   两个标记都不含（没有嵌入 manifest）会被送去跑 mt.exe 重写资源。改为
   **只在实际含 `requireAdministrator` 时才改写** —— 没有声明就是 Windows 默认的 asInvoker。
7. **`IsAgentPayloadCurrent` 分流**：Rust 产物没有 VERSIONINFO（没接 `build.rs` 嵌 rc），
   `FileVersionInfo` 读出来是空串，拿版本判会恒 false（每次安装都重铺）。
   改比整文件 SHA-256 —— Rust 构建产物字节稳定，比内容正是"是不是同一份构建"的原义。
8. **部署结果与安装日志都写明实现**：第一句就是「代理实现：.NET / Rust」。
   切换之后两套实现的现场表现几乎一致，只有这句与版本号前缀（3.x = Rust / 2.x = .NET）能分辨。
9. **打包**：`package_release.py` 加 `--agent-rust-dir`，只搬 exe（不搬 target/release 下的
   pdb/incremental），并断言 `agent-rust/` 里**不能出现 dll** —— 出现就说明构建方式变了
   （偏离开静态 CRT 单文件）。`installer.iss` 同步加一条 `#if FileExists` 包住的条目
   （没给 Rust 载荷就整段不生成），卸载段补 `{app}\agent-rust`。
   ⚠️ 本机没有 Inno，安装器这段只做形状校对，未编译验证。
   （P8 起已由 CI 兜住：`build.yml` 每次都会在真 Inno Setup 下编安装包，见 0.14。）
10. `AgentVersion` 2.2.0 → **2.3.0**。

#### P7b 主控侧日志投影（缺口 #5 / #6 关闭）

11. **投影流水线抽出**：`ExternalLogTail` 里那段「原始行 → 上屏行」的逻辑搬到
    `Services/ExternalLogPipeline.cs`，文件采集与 TCP 通道共用同一份。
    不抽的话两份必然在下次改动后分叉 —— 同一份脚本日志，本机执行与通道执行显示不一样，
    这种差异没人查得出来。Tail 只保留字节层（增量读、BOM/GBK、行切分）。
12. **`AgentLogProjector`**：收到 `log` 帧时投影一次，返回 0..n 帧
    （适配器跨行合成会产多条）。保留原帧的 `id` / `seq` / `time` / `taskName`，
    只替换 `message` / `compact` / `kind` / `level` —— 排序与去重靠 `seq`，重编号会打乱会话层游标。
13. **心跳与"日志中断"**由 `TryReadLiveLogs` 这条 1 Hz 读路径驱动（缺口 #6）。
    心跳帧接着会话最大 `seq` 往后编，否则面板按 seq 去重会把它丢掉。
    `kind` 用枚举名（`Heartbeat` / `Gap` / `TaskStart`…）而不是小写字面量 ——
    主控侧归档一直是 `ExternalLogKind.ToString()`，换写法会让归档里出现两种口径。
14. **关键字是任务级的，每轮指令下发时重设**：上一轮的关键字留在投影器里会让
    这一轮的「关键字命中」标记张冠李戴。

#### P7c 四种状态（§7.4）

15. **修掉一处 P0.5 遗留的死判据**：`IsAgentOnline` 原来只读桥里的 `status.json`，
    而 TCP 迁移后代理**不再写桥文件**（决策 10）—— 在线的代理会被判成离线。
    新增 `AgentOnlineProbe` 注入口，由主控在启动时接到会话层
    （`AgentSessionGateway.IsOnline`：会话建立且 20 s 内有消息）。
    返回 `null` = 没接上或给不出结论，回退桥判定（冒烟/单测保持旧语义）。
16. **新增「进程在跑但没连上」**：`IsAgentProcessRunning()` 跨会话枚举 `Yomori.Agent`。
    四种状态 = 已连接（附版本 · 实现 · 是否提权）/ 起来了但没连上（端口不通 / 密钥被拒 / 版本不匹配）/
    代理未启动（未登录或自启项没生效）/ 无法判定（非本机）。
    后两种的处置方式完全不同，合并成一句会让排障走进死路。
17. **「已连接」那一行带摘要**：`AgentLinkSummaryProbe` 从会话层的 `hello` 取
    版本 / 实现 / 完整性，显示成 `3.0.0 · Rust · 已提权`。

#### 验证与盲区

18. **冒烟 2819 PASS / 0 FAIL / 5 SKIP**。P7 新增两组：
    - `AgentImplSwitch`（25 项）：归一、目录分流、标记判据、单文件身份比较、源码接线；
    - `AgentLogProjector`（17 项）：空行不出帧、普通行原样保 seq、MaaFW 噪声被吞、
      任务边界上屏且 Compact=false、BetterGI 族被识别、关键字可重设、网关接线形状。
19. **改了一条既有断言（不是删判据）**：`BetterGIAdapterCheck` 的两条"分派层"断言原本只读
    `ExternalLogTail.cs`；分派层搬到 pipeline 后，把两个文件的源码拼起来看 ——
    断言跟的是行为判据，不该绑死实现位置。
20. `documents/agent-protocol.md` 新增第 11 章（双实现并存对照表），缺口表 #5 / #6 关闭。
21. **仍不得用 `agent_impl=rust` 部署**：P8 真机矩阵（含提权链路 6.4 六项、断开/注销人工验）
    还没跑。开关与分流已就绪，翻默认是 P8 的事。
22. **未做**：`RdpBridge` 整文件删除。它的引用点还有 12 处（`MakeEvent` 静态工厂、
    `AgentAutoDeploy` 的忙碌扫描、`StatsSourcePlanner`、`MainViewModel` 两处），
    逐个迁移属于"文件桥退役"的收尾，不与本段混在一起 —— 混进来会让这次提交
    同时改"部署哪套实现"与"桥还留不留"，出问题时无法二分。

---

### 0.13 P8 实施记录（2026-12-01，提交 `6220659` / `a0b48c4`，已推送）

**这一段的目标不是"再写点代码"，而是把矩阵里那 18 条变成能复跑的东西，并且当场兑掉
翻默认的两个前置：`agent_impl` 默认值、打包与 CI 必须真的带 Rust 载荷。**

#### 8.4 矩阵的执行情况

**自动化（11 条，进 `_smoke/AgentMatrixCheck.cs`，每次冒烟都跑）**

| 场景 | 判据 |
|---|---|
| 端口被占 | `Start()` 抛错，文案里**带端口号**（R9） |
| 影子进程冒充 / 错误密码 | 错误 key 被拒；key 对但 `hello.user` 不符也被拒（R8） |
| 连续失败 3 次 | 第 4 次**用正确密码也进不来**（冷却），且服务端日志写明 |
| `agent.key` 缺失 / 为空 | 代理退出码 3，`startup_error.log` 分开写两种原因，**不退化成无密码直连** |
| 主控重启 | 同端口重新监听 → 代理 12 s 内重连（退避上限 10 s） |
| 重连补发 status | 重连后 5 s 内收到**上一条指令 id + `running`**，不是显示空闲 |
| 断线期间任务在跑 | 脚本跑完、标记文件出现 —— 断线**不中断执行** |
| ack 正常 / 拒收 | 首条 `ack.ok=true`；忙时第二条被拒（`ok=false`） |
| 代理被杀 | 进程确实退出；服务端 20 s 内落 `IsOnline=false` |
| 进程判据认两套映像名 | `Yomori.Agent` 与 `yomori-agent` 都在 `AgentImpls.AllProcessNames` |
| 被拒会话不写状态 | 冒充失败后 `IsOnline` 仍为 false |

**人工（3 条，开发机做不了，写在这里当待办）**

1. **计划任务真机往返**（6.4 六项）：沙箱把 `schtasks.exe` 列进黑名单，任何调用方式都
   `拒绝访问`。要在真机上验一次"注册 → 查询 → 代理以管理员身份起来 → 卸载后任务消失"。
2. **断开 / 注销收尾**（缺口 #14）：`WTSDisconnectSession` 成功即锁屏、
   `WTSLogoffSession` 直接结束会话，跑一次就把冒烟自己杀掉。验法：先 `keep` 跑通，
   再改 `disconnect` 看是否回锁屏、`logoff` 看是否回登录页。
3. ~~**安装器编译**：本机没有 Inno Setup~~ → **2026-12-01 已由 CI 兑掉**（见 0.14）：
   build.yml 的第 18 步就是在真 Inno Setup 下编安装包，而且这次编的正是
   「`agent-rust\` 改为必需项」之后的版本 —— 编译通过即证明该段路径与文件名对得上。
   仍未验的是**装到真机**那一步（升装、卸载清理、`ProgramData` 残留）。

#### 矩阵抓出来的两个真缺陷

1. **「代理进程在不在」在 Rust 下恒为 false**。`IsAgentProcessRunning()` 按
   `Yomori.Agent` 枚举进程，而 cargo 产物叫 `yomori-agent.exe` —— 切到 Rust 之后，
   四状态里的「起来了但没连上」永远显示成「未启动」，R14 的残留提示也跟着失效。
   修：`AgentImpls.AllProcessNames` 同时认两个映像名。
   顺带把产物命名这条约束写进 `Cargo.toml` 与 `package_release.py`：Cargo 不允许
   crate 名带点号，所以打包时**必须**把 `yomori-agent.exe` 复制成 `Yomori.Agent.exe`
   （部署侧按这个常量找主程序）。
2. **重连后不补发 status**。`Runner::status_frame()` 定义了、注释还写着"重连后补发用"，
   但**从来没被调用过**。主控重启后代理 3 秒就重连上了，界面却一直显示空闲，要等下一次
   状态变化（最坏 60 秒后的脉搏）才知道脚本还在跑；用户看见空闲就再点一次开始，
   那次会被 busy 拒收 —— 现场表现是"点了没反应"。
   修：`Shared.last_status` 缓存最近一帧（`Arc<Mutex<..>>`，Runner 与 Shared **必须**
   拿同一个实例），`hello_ok` 之后立刻补发；只补已有缓存，不编造"空闲"帧。

#### 另外三处补齐（矩阵要求，但此前只有日志、界面不说）

3. **ack 被拒收**：主控原来发完就当成功。现在 `WriteCommand` 之后等 1.5 秒 ack，
   `ok=false` 当场终止这条通道并提示「上一批还在执行」。等不到 ack **不算失败** ——
   ack 丢了和"代理没收到"是两回事，前者照常等状态推送即可。
4. **改密码后密钥刷新失败**：`RefreshKey` 的返回值原来被丢掉，失败只写一行日志。
   现在两处保存凭据都会弹窗说明「代理密钥未更新，需重新部署」—— 这个故障的现象是
   "代理明明起来了却连不上"，不说明就只能靠猜。
5. **代理被杀后的残留提示**（R14）：新增 `AgentLastPhaseProbe`，会话层记着最后收到的
   phase（断开不清）。进程没了且最后 phase 是 `running`/`stopping` → 就绪状态里提示
   "那一轮启动的脚本/游戏不会被自动结束，请手动收尾"。

#### 翻默认

- `AgentImpls.Default` → `rust`。旧配置没有 `agent_impl` 键的走默认值 = **升级即切 Rust**
  （有意为之：安装包同时带两套，切过去失败只是部署报错，不会半死不活）。
- `package_release.py` 的 `--agent-rust-dir` 改成 **required**：默认实现是 Rust，
  包里没有这一份等于装完谁都部署不了。
- `installer.iss` 的 `agent-rust\` 段去掉 `#if FileExists`，改成必需项 —— 打包漏铺
  就在编译期报"源文件缺失"，比装完才在目标机上出事好。
- `build.yml` 加 `cargo build --release` + 体积上限断言（>5 MB 说明静态 CRT / strip
  的构建约束被改过），并把产物目录传给打包脚本。
- 回滚路径仍在：`agent_impl=dotnet` + 重新部署 = 回到 2.x 那条已验证的路（7.3）。

验证：冒烟 **2842 PASS / 0 FAIL / 5 SKIP**（P8 新增 14 项）；`cargo test` 68 + golden 4；
主控与 .NET 代理双向编译 0 错；Rust Release 688640 字节、无 `vcruntime` 依赖。

### 0.14 P8 推送后的 CI 修复（2026-12-01，提交 `ca3c48c`，已推送）

**现象**：P8 推上去之后，`ci.yml` 与 `build.yml` 两个 run 都是 **0 秒 failure**，
页面上只有一句 `This run likely failed because of a workflow file issue`，
`--log-failed` 报 `log not found`（没有 job 就没有日志）。

**根因**：不是编译失败，是 **`build.yml` 变成非法 YAML**。上一提交在「构建 Rust 代理」
之后插入新 step 时，把紧随其后那条 step 的 `- name:` 行与它的 `shell:` 写到了同一行：

```
- name: 校验 UU 修复载荷已进产物        shell: pwsh
```

`yaml` 在这里直接断（`mapping values are not allowed here`，第 307 行 42 列）。
`build.yml` 解析失败 → 不产生 job；`ci.yml` 是通过 `uses: ./.github/workflows/build.yml`
调用它的，于是调用方也一并 `startup_failure`。**这也解释了为什么没改过的 `ci.yml`
会一起红** —— 它不是独立失败，是被拖下水的。

**修复**：拆回两行；提交前用 `yaml.safe_load` 把两个 workflow 都过一遍，并 grep 检查
`- name: .* (shell|run|uses|with|env):` 这类粘连行。重新推送后 CI 5 分 54 秒通过
（`46570600823`）。

**顺带兑掉的验证**（这些是本地做不了、只能靠 CI 的）：

| 项 | 结果 |
|---|---|
| `cargo build --release` 在 runner 上能编 | 通过，产物 **576 KB**（< 5 MB 上限断言） |
| 打包脚本 `--agent-rust-dir` 必需项生效 | `dist/app/agent-rust/Yomori.Agent.exe` 已生成（改名逻辑正确） |
| `installer.iss` 的 `agent-rust\` 必需段能编 | 第 18 步「编译安装程序」success —— 0.13 的第 3 条人工项降级为「只剩真机安装未验」 |

**教训（写进流程）**：`gh run view` 报 `0s` + `workflow file issue` + `log not found`
这三件同时出现，就是 **YAML/表达式静态错误**，不要去翻编译日志（根本没有）。
先本地 `yaml.safe_load`，再看 `gh api .../actions/workflows` 的 `state`
（`state` 仍是 `active` 不代表文件合法，它只表示这个 workflow 被 GitHub 登记过）。

### 0.15 装完代理离线：自启项参数还是文件桥时代的（2026-12-01，提交 `04576a0`）

**现象**（P8 测试版首次真机安装）：安装日志写「已完成」，`%ProgramData%\Yomori\agent`
确实按 Rust 重建成了单文件（589824 字节，`agent_impl.txt=rust`），程序也起来了，
但界面永远「代理不在线」。

**证据**（`%ProgramData%\Yomori\agent\startup_error.log`，只有一行）：

```
[12:05:31] 缺少 --connect:host:port 参数，代理未启动。
```

**根因：`.lnk` 降级路径从来没跟着 TCP 改造，而安装期又必然走到它。**

1. 三条写 `.lnk` 的路径（手动部署 / 只开自启 / 安装期）都调
   `RdpTargets.BuildAgentArguments(bridgePath)` —— 那是文件桥时代的形状
   `--rdp-agent [--bridge:...]`。Rust 代理只认 `--agent --connect:host:port`，
   缺了就写 `startup_error.log` 退出。**.NET 时代两种形状都认，所以这个洞一直没暴露。**
2. `ResolveConfiguredAgentPort()` 要求「所有通道的 `agent_port` 取值唯一才用」。
   多通道（zdh / bh3）必然不唯一 → 恒返回 0 → `TryRegisterAutoStartTask` 判
   「通道还没分配端口」→ 降级 `.lnk` → 撞上缺陷 1。两台缺陷串起来，**必然离线**。
3. 安装期那条「已有自启项一律不动」的纪律（P6 为保护用户配的 `--bridge:`／端口）
   正好把这个坏 `.lnk` 永久保护下来，连重装都不修。

**修复**

- 新增 `RdpTargets.BuildAgentAutoStartArguments(port, bridgePath, impl)`：
  端口有效 → `--agent --connect:127.0.0.1:<port>`；Rust 且拿不到端口 → **返回 null**，
  调用方不写自启项并说明「先在通道页里连一次通道」。
  **宁可不写，也不写一个注定起不来的** —— 后者会把「没自启」伪装成「自启了但连不上」。
- `ResolveConfiguredAgentPort()` 改为取 `rdp.target_agent_port`（默认通道那一路）。
  登录自启本质上只承载一个代理进程、只能连一路，其余通道在通道页里各自连接
  （那条路会把该通道的端口传给 `DeployAgent`）—— 这条限制已写进结果文案。
- 迁移：实现是 Rust 且只剩 `.lnk` → 按当前端口重写一次（端口来自通道配置，
  不是用户手填，重写不丢设置）；计划任务注册成功或已存在 → 把同目录 `.lnk` 收掉
  （否则每次登录起两个代理抢同一路端口，`IgnoreNew` 只管任务不管快捷方式）。

**真机上立刻恢复的办法**（不改代码也行）：程序里选目标通道 → 点
「部署会话代理」→ 它会先 `CleanupAllStartupShortcuts()` 删掉旧 `.lnk`，再按该通道
`agent_port` 注册计划任务（参数是 `--connect:` 形状）→ 注销目标账户重新登录。
之后看 `%ProgramData%\Yomori\agent\logs\` 是否开始有内容。

**顺带澄清**：同一时间的「隔离信任」告警（`C:\Program Files\Argus Privileged\`
下的 `argus-taskmgr-launcher.exe`，QVM 启发式）与本故障无关 —— 那是第三方组件，
而 Yomori 的两个代理副本（安装目录、ProgramData）都在、字节数一致，且代理是
**自己拒绝启动**（缺参数），不是被拦截。

**验证**：主控 Debug/x64 编译 0 错；冒烟全通过，新增 7 条断言（rust 自启参数
不得出现 `--rdp-agent`、没端口时返回 null、dotnet 仍可退回旧形状、三处降级都走新入口、
端口解析不再要求全表唯一）。

---

### 0.16 目标桌面上的黑色终端：Rust 代理是控制台子系统（2026-12-01，提交 `7f56e02`）

现场现象：代理已经连上、任务能跑，但**目标账户的桌面上多了一个全黑的窗口**，
标题是 `C:\ProgramData\Yomori\agent\Yomori.Agent.exe`，最小化按钮还在，
关掉就等于杀掉代理。

**根因**：cargo 默认产出**控制台子系统**（PE `Subsystem = 3`）。计划任务或启动项
用交互令牌拉起控制台程序时，Windows 会替它在那个会话的桌面上开一个控制台窗口。
代理不往 stdout 写东西，所以窗口全黑；进程在跑就一直在。
.NET 那份是 `WinExe`（`Subsystem = 2`），所以这个缺陷从 P0.5 换实现以来一直藏着，
直到真机上第一次跑 Rust 才看见。

**修法**：`main.rs` 顶上加

```rust
#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]
```

只对 Release 生效 —— debug 保留控制台，本地调试时日志还能直接看，冒烟也用 debug 产物
（`CreateNoWindow` 本来就不开窗）。

**连带必须改的一处**：窗口子系统下 `stderr` 是无效句柄，`eprintln!` 写进去等于丢掉。
`writer_loop` 里那两处（帧序列化失败、写帧失败后退出）改成写 `AgentLog` 文件 ——
否则 Release 下的现象是「代理还在跑但一个帧都不发了，日志里没有任何解释」，
比原来更难查。`shot.rs` / `wts.rs` 里剩下的 `eprintln!` 全在 `#[cfg(test)]` 里，不受影响。

**验证**：
- `cargo build`（debug）→ `Subsystem = 3`；`cargo build --release` → `Subsystem = 2`，
  产物 687 616 字节、仍远低于 5 MB 上限。
- Release 产物无控制台运行：缺参数时照样写 `startup_error.log` 并 `exit 2`（窗口子系统
  不影响退出码与文件日志）。
- 冒烟 **2852 PASS / 0 FAIL / 5 SKIP**，新增 2 条断言：源码含
  `cfg_attr(windows_subsystem)`（改回去就红）、Release 产物 PE `Subsystem == 2`
  （只断言源码不够 —— release profile 独立，编译选项写错一样退化）。
- **打包侧也钉死**（`7719d02`）：`build.yml` 的「构建 Rust 代理」这一步加了三行 PE 读取，
  `Subsystem != 2` 直接 throw。冒烟只在开发机上跑，真正决定用户装到哪个产物的就是这一步。
- 代理版本 3.0.0 → **3.0.1**（日志首行与 `hello.agent_version`），现场据此确认跑的是
  修过的构建。

**现场恢复**：装新测试版 → 点一次「部署会话代理」（Rust 副本按整文件哈希比对，
3.0.1 的哈希不同必然替换）→ **注销目标账户再登录**（旧进程不会自己变成新版，
它那块控制台窗口也只能靠结束进程消失）。

---

### 0.17 一个通道一条自启任务：一次部署覆盖全部通道（2026-12-01，提交 `7388254`）

现场三条（同一次会话报的）：

1. 点「连接全部通道」弹「会话代理未开启登录自启」，可日志里那条部署明明成功了；
2. 设置页「环境检查」同一张卡上同时显示「代理状态：尚未部署会话代理」和
   「会话代理已部署（目标账户需注销重连才生效）」—— 两句互相打架；
3. 部署一次只给**当前选中的那条通道**注册自启任务，另一条通道永远没有。

**根因一（判据）**：`IsAgentDeployed` 用的是 `AnyTaskExists()` ——「本机有没有任何一条
`YomoriAgent_` 任务」。而部署只给当前通道注册一条，于是打开另一条通道时，
"有任务但不是我这条"被判成"没有自启"。判据把"全局有"当成了"这个通道有"。

**根因二（回执污染实时判据）**：那张卡同时显示 `ChannelAgentStatusText`（实时算出）
和 `RdpStatusText`（动作发生时的瞬时反馈，刷新预检时**不清**）。半小时前的部署回执
就这样挂在了今天的判据下面。

**改法**：

| 项 | 改前 | 改后 |
|---|---|---|
| 任务名 | `YomoriAgent_<账户>` | `YomoriAgent_<账户>_<通道 id>`（id 8 位十六进制，不用显示名 —— 空格/中文会把 `schtasks` 的引号与 CSV 解析搞脆） |
| 部署范围 | 当前选中通道一条 | 配置里**每条启用通道**一条（端口取各自 `agent_port`） |
| 判据 | `AnyTaskExists()`（全局） | 逐条 `schtasks /query /tn` + 5 秒缓存 |
| 迁移 | — | 注册后删掉不带后缀的旧任务；配置里删掉的通道其任务按前缀枚举后删除 |
| 预检文案 | 一个 bool（已部署/未部署） | 三层事实：副本在不在 / 每条通道的自启在不在（缺哪几条）/ 此刻在线吗 |
| 卡片回执 | `RdpStatusText`（不清） | `ChannelAgentActionText`（刷新时清空） |

三个入口共用 `RegisterAutoStartForAllChannels`：手动部署、只补自启（闸门里的
「开启登录自启」）、安装期 `AutoDeployForInstall`。**一条都没建成**才退回 `.lnk`
（非管理员 / 端口没分配 / 被策略拦），原因逐条写进部署回执。

**验证**：主控与 .NET 代理双向编译 0 错；冒烟 **2859 PASS / 0 FAIL / 5 SKIP**，
新增 5 条断言（任务名带通道后缀、通道 id 非法字符剔掉、不带后缀时与迁移前任务名
逐字一致、按通道各注册一条、回执与实时判据分家）。
RustAgentCheck 的等待/截图用例在本机偶发超时（两次红的不同条，与本改动无关）。

**现场恢复**：装新测试版 → 点一次「部署会话代理」→ 会看到
「已注册登录自启计划任务 2 条：`YomoriAgent_zdh_default → 23201`、
`YomoriAgent_bh3_5c24fe85 → 23202`」→ 注销目标账户重新登录。

---

### 0.18 实时日志一直为空：`logtail.rs` 从来没被调用（2026-12-01，提交 `b47cf49`）

现场：任务在跑、状态与耗时都对，主控面板的「实时日志」一条都没有。
用户猜是"代理读的日志没发过来"——**猜对了**。

**根因**：`logtail.rs` 在 P3 就移植完了（文件发现 / 增量读 / 编码探测 / 降噪闸门，
连单元测试都有），`TaskSpec` 的 `external_log_*` 字段也一直解析着，
但**运行期没有任何地方构造 `LogTail`**：`LogTail::new` 只在它自己的 `#[cfg(test)]` 里出现过。
字段、模块、测试齐活，就是没接上 —— 于是代理一行 `log` 帧都不发。
P8 把默认实现切成 Rust 之后，主控面板从"能看实时日志"变成"永远是空的"。

这也解释了为什么 P7 的验收没抓到：P7 验的是**主控侧**的投影流水线
（`AgentLogProjector` / `ExternalLogPipeline`，那部分确实是好的，冒烟里
「服务端收到实时日志」「网关读回实时日志」两条一直绿），而"代理到底发没发"没人验。

**改**（`runner.rs`）：

| 项 | 做法 |
|---|---|
| 抽水器粒度 | 每条任务一个（日志路径 / 通配符 / 编码 / 关键字都是任务级的） |
| 摘除 | 按令牌（`tail_token`），不按任务名 —— 并发组里同名任务会误伤 |
| 线程生命周期 | `run()` 起、`run_inner()` 返回后置位 + join，收尾再抽一次 |
| 节拍 | 250 ms，与 C# 代理的 `_liveLogTimer` 一致 |
| 帧内容 | `message` 只发**原始行**；级别前缀 / 关键字 / 逐脚本适配器归主控的投影器 |
| 降噪 | TRACE/DEBUG 默认不发，`YOMORI_EXTERNAL_LOG_VERBOSE=1` 打开（与 C# 同一条闸门） |

**验证**：新增端到端用例「脚本写进日志文件的行真的发回了主控」—— 脚本往日志文件
追加 `LOG-MARKER-FIRST` / `LOG-MARKER-SECOND`，断言主控收到含该标记的 `log` 帧。
首次运行即通过，这是"代理真的在读"的唯一直接证据（源码断言做不到）。
`cargo test` 68 + golden 4；主控 Debug/x64 编译 0 错；release 720 896 字节、`Subsystem=2`；
代理版本 3.0.1 → **3.0.2**。

**写这条用例时踩到的坑**（已写进注释与协议 11.3）：任务跑完还有 15 秒监控静默期，
把这条用例插在按秒计时的用例中间，后面一串「没进入 running / 终态不对 / stats 少一条」
全红 —— 那些是**被推歪的**，不是真缺陷。放在整组最后，并等它回到 `done` 再收尾。

---

### 0.19 装完 3.0.2 日志还是空：任务里的日志路径是旧的（2026-12-01，提交 `596bd1f`）

3.0.2 上线后现场复测：代理日志里已经出现

```
[18:23:04] 实时日志：开始跟踪 C:\Program Files\March7thAssistant_v2.7.0\logs（任务「March7th Assistant.exe」）。
[18:23:58] 实时日志：停止跟踪 (未知文件)
```

**读是读了，但那个目录一个文件都没有。** 这台机器上 March7th 2.7 把日志挪到了
`<安装目录>\userdata\logs`（里面有当天的 `2026-12-01.log`，51KB，正在写），
而任务里的「实时日志路径」还停在 `<安装目录>\logs`（2.6 时代的位置）。

所以这一条不是代码缺陷，是**任务配置过期**。但产品不该让它表现成"什么都没有"：

| 改 | 说明 |
|---|---|
| 5 秒还没匹配到文件 → 发一条 `warn` 级 `log` 帧 | 点名任务与路径，提示「请检查任务里的实时日志路径；脚本稍后才建目录时会自动开始采集」，只提示一次 |
| 发帧收口成 `send_log_frame` | 序号只在一处递增，诊断与正文不会各编一套 |
| 冒烟新增端到端用例 | 把任务指向不存在的目录，断言主控收到 warn 帧 |

代理版本 3.0.2 → **3.0.3**。

**给现场的处理**：任务「March7th Assistant.exe」的实时日志路径改成
`C:\Program Files\March7thAssistant_v2.7.0\userdata\logs`（通配符 `*.log` 不变），
不用重新部署代理 —— 路径在指令里下发，改完再跑一轮就生效。

---

### 0.20 开跑流程：先连通道，再等代理 45 秒（2026-12-01，提交 `5d2116c`）

现场：点「开始执行」先弹「代理未连接 / 本轮不下发任何指令」，用户还得自己去点
「连接本通道」。可**连接通道本身就会把代理拉起来**（登录自启任务），
这个弹窗把"还没连"说成了"别连"。

**改法**：

| 位置 | 改前 | 改后 |
|---|---|---|
| `ValidateChannel` | 代理不在线 → 弹窗 + 整轮不下发 | 不再按在线与否拦下，只留账户/凭据/远程桌面开关这类真·配置错误 |
| `RunChannelAsync` | 先写指令（代理没连上就"下发失败"）再连通道 | 先连通道（`ConnectChannelSurfaceNow`，与按钮同一条路径）→ 等代理上线 |
| 等待上限 | 复用 `connect_timeout_seconds`（那是等会话的） | **45 秒**（`AgentOnlineTimeoutSeconds`），超时判这条通道失败 |
| 失败时的动作 | 弹窗要求用户自己补一步 | 状态栏「失败：45 秒内代理未连接」+ 三条排查方向 + 既有的「注销重连」引导 |

两个必须记住的实现细节：

1. **顺序只能是"先连后发"**：代理只认已建立的会话，指令写早了 `WriteCommand` 直接失败。
2. **连过就别再连**（`preConnected`）：mstscax 模式重复 `StartMstscaxChannel` 会重建连接（画面闪一下），
   mstsc 模式还会多开一个窗口。

判据用会话层探针 `_agentSessions.IsOnline(channel)`，不是桥里的 `status.json`
（TCP 迁移后它不再更新，会把在线代理判成离线）。

**验证**：主控 Debug/x64 编译 0 错；冒烟断言改写为「开跑按会话在线判定，且不再用弹窗拦下」——
同时要求 `WaitForAgentOnlineAsync` 与 45 秒常量存在，并**禁止**那句弹窗文案回来。

---

### 0.21 GUI 操作录制 / 回放：按控件身份而不是屏幕坐标（2026-12-01，提交 `2a919d4`）

现场需求：TRRAS.exe（按键精灵编译出来的 GUI）启动后**不会自动执行脚本**，
必须在界面里选脚本、点“运行”；而具体点哪个控件是用户自己设的，不是开发时写死的。
所以要的是**录一次用户的操控，执行时照着点**，并且不能因为分辨率 / DPI / 窗口位置
变了就点错。

**约束**：主控端和目标会话是两个会话，主控注入键鼠到不了目标桌面 ——
这件事只能由**目标会话里的代理**做（脚本任务）。

| 脚本 | 做什么 |
|---|---|
| `tools/GuiRecord.ps1` | 轮询鼠标/按键；按下时用 UI Automation 把光标下的控件解析成「顶层窗口 → 该控件的路径」（`ControlType + Name + AutomationId + 同名序号`），另存窗口内百分比坐标兜底与相对上一步的毫秒间隔；`Ctrl+Shift+F12` 结束并写 JSON |
| `tools/GuiReplay.ps1` | 按路径逐层重新找控件，优先 `Invoke / Select / Toggle / ExpandCollapse`；找不到才退回百分比坐标点击（日志打 `[fallback]`）；按键用 `keybd_event` 原样重放 |

为什么不用绝对坐标：分辨率、DPI、窗口位置一变全点错，控件身份与这些无关。
为什么保留百分比兜底：自绘控件 UIA 看不到，只能按窗口内相对位置点（那种情况换分辨率仍可能偏）。

`installer.iss` 把两份脚本装到 `{commonappdata}\Yomori\gui\`（本机已部署一份，可直接用），
卸载时连带用户录的 JSON 一起清掉。协议文档补了 `11.4`。

**验证**：两份脚本语法校验 0 错；空录制能写出合法 JSON，空回放能走完查找窗口与收尾流程。
踩坑：PS 5.1 里 `List[object]` 塞进 `@()` 再 `ConvertTo-Json` 会抛
`Argument types do not match`，必须先 `.ToArray()`。

**用法**：先连目标通道 → 加一条脚本任务跑录制器（脚本路径 `powershell.exe`，参数
`-NoProfile -ExecutionPolicy Bypass -File C:\ProgramData\Yomori\gui\GuiRecord.ps1 -Output C:\ProgramData\Yomori\gui\trras.json -TitleContains TRRAS`），
在目标桌面按 `Ctrl+Shift+F12` 结束 → 之后加回放任务指向 JSON。
建议把脚本的 `-Log` 指到任务的「实时日志路径」，这样在主控面板就能看到每一步命中了哪个控件。

---

## 第一章 目标与判断

### 1.1 现状成本

| 项 | 现状 | 说明 |
|---|---|---|
| 载荷体积 | ≈73 MB | .NET 8 自包含运行时 + 依赖 |
| 代理链源码 | ≈9,000 行 C# | `ScriptRunner` 2959 / `ProcessHelper` 1197 / `ExternalLogTail` 919 / `RdpBridge` 901 / `RdpAgentRunner` 663 |
| 源码复用方式 | 链接 + 排除 24 个文件 | 黑名单要持续维护，漏排就把界面栈拖回常驻进程 |
| 通讯 | 共享目录 5 个文件 | 1 s 轮询 / 5 s 心跳 / 500 ms 独立停止线程 / 字节偏移增量读 / 原子替换 / ACL 授权 |

### 1.2 目标

1. **体积**：单文件、零运行时依赖，目标 ≤ 3 MB。
2. **能力收敛**：只保留"执行外部脚本 + 回报进度"。
3. **提权**：计划任务以最高权限启动（第六章）。
4. **通讯换 TCP**：去掉轮询与文件竞态，并**顺带堵掉一个现存的安全洞**（见 2.4）。
5. **可测**：协议有黄金样本，行为有差分测试。

### 1.3 非目标

- **不改任务语义**（三种类型、并发组、超时动作、收尾动作）。
- **不重写主控 UI**，主控只换"怎么把指令送到代理"。
- **不在本期做** UIA / 点击注入（另一份计划书）。
- **不做跨机器**。只绑 `127.0.0.1`；"连真正的另一台机器"要连带解决"怎么把代理装过去"，另立题目。

### 1.4 最重要的一句判断

> 这是**换实现 + 换传输**，不是换产品。任何"顺手优化"都会变成主控端的行为回归。
> 所以第一笔产出是 **P0 的协议表 + 黄金消息样本**，不是代码。

---

## 第二章 现状盘点

### 2.1 代理真正在跑的那条链

| 文件 | 行数 | Rust 对应 |
|---|---|---|
| `AgentHost.cs` | 247 | `main.rs` / `session.rs` |
| `RdpAgentRunner.cs` | 663 | `runner.rs` |
| `RdpBridge.cs` | 901 | **整文件作废**（主控不再读写任何桥文件） |
| `Models/RdpChannelPaths.cs` | — | **保留**：`Slug(账户名)` 仍用于派生端口与 `agent.key` 路径 |
| `ScriptRunner.cs` | 2959 | `task.rs` |
| `ExternalLogTail.cs` | 919 | `logtail.rs` |
| `ExternalLogStore.cs` / `ExternalLogFilter.cs` | 452 / 315 | 同上 |
| `ProcessHelper.cs` / `MonitoredProcess.cs` | 1197 / 291 | `proc.rs` |
| `RuntimeStatsManager.cs` | — | `stats.rs` |
| `ScreenshotService.cs` | 43 | `shot.rs` |
| `FileLogger.cs` | 149 | `log.rs`（格式逐字对齐） |

### 2.2 职责清单

| # | 职责 | 失败形态（真实发生过） |
|---|---|---|
| 1 | 连接主控并保持（含断线重连） | 主控重启后代理失联且不自愈 |
| 2 | 上报自身状态：版本 / 用户 / 完整性 / 在线 | 主控看不出"代理旧版本"或"没提权" |
| 3 | 收指令、按序执行、回报进度 | 状态不更新 → 界面像卡死 |
| 4 | 随时可被打断（停止） | 停在启动确认/进程清理阶段收不到停止 |
| 5 | 并发组 | 组内并行、组间串行搞错 |
| 6 | 进程登记 + 进程树五步终止 | 只 `taskkill /PID` → 孙进程残留 |
| 7 | 外部日志抽取 + 编码探测 + 轮转 | 编码猜错 → 面板全是问号 |
| 8 | 降噪闸门（INFO+，**Unknown 保留**） | 把 Unknown 滤掉 → 用户以为脚本没输出 |
| 9 | 每 60 s 一条脉搏 | 太密挤掉真事件，太疏看着像卡死 |
| 10 | 超时现场截图 | — |
| 11 | 统计快照 | 热力图空 |
| 12 | 会话收尾（保持/断开/注销），延迟 1.5 s 主动释放画面 | 等原生回调 → 画面定格 |

### 2.3 已核实"代理不需要"的东西

| 依赖 | 谁在用 | 结论 |
|---|---|---|
| WASAPI / `ProcessAudioMute` | 只有 `RdpHostMain` | 不需要 COM 音频 |
| `ConfigManager`（读 `config.json`） | 只有 `RdpHostMain` | 代理不读主控配置 |
| `LowLevelKeyboardHook` | 全屏 RDP 键盘接管 | 不需要 |
| `RdpOperationLock`（`Global\`） | 解锁/卸载链 | 不需要 |

### 2.4 为什么必须结束文件桥（本次改协议的真实理由）

**洞一：桥目录对普通用户可写。** 实测 ACL：

```
C:\ProgramData\Yomori\rdp
  BUILTIN\Administrators   FullControl
  BUILTIN\Users            ReadAndExecute, Synchronize
  BUILTIN\Users            Write            ← 能创建/写入文件
```

而代理读 `command.json` 是**零校验**的：反序列化 → `Tasks` → 逐条执行。于是：

```
任意本地用户：echo {...} > C:\ProgramData\Yomori\rdp\zdh\command.json
代理：读到 → 执行其中的脚本路径
```

- 代理未提权时：跨账户乱执行（`bh3` 能让 `zdh` 的代理跑任意程序）。
- **代理提权后：本地管理员提权** —— 普通用户写个 JSON 就能让高权限代理跑任意 exe。

这条与"给代理提权"的决定直接冲突，必须在提权之前或同时解决。
同一个洞还能伪造 `status.json` 骗主控、删 `stop.json` 让你停不下来。

**洞二：远程主机是假的。** `RdpTargets` 注释写"也支持局域网/公网 IP 或主机名"，但代理部署在**本机** `%ProgramData%\Yomori\agent`、桥目录也在本机。填远程 IP：RDP 连得上，那边没有代理，任务永不执行且不报错。

**结论**：改成 TCP 后，代理**不再读任何可被普通用户写入的文件**，命令入口只剩一条需要身份校验的连接，洞一消失。
（唯一例外是 `agent.key` —— 只读密钥文件，ACL 显式拒绝 `BUILTIN\Users`，见 3.3。）

---

## 第三章 通讯协议（TCP）

### 3.1 拓扑与端口

```
主控端（管理员）                                     代理（目标会话）
  监听 127.0.0.1:<port>   ◄──── 主动连接（失败重试）────  Yomori.Agent.exe
  接受连接 → 校验对端身份 → 建会话
```

| 项 | 规则 |
|---|---|
| 绑定地址 | **只绑 `127.0.0.1`**，绝不绑 `0.0.0.0` |
| 端口 | **每账户一个**，存在 `config.json` 的通道字段 `agent_port`。**通道创建时分配一次并落盘，此后永不复算**（`23100` 已被 MCP 服务占用，从 `23200` 起找空位）。
**不能按"列表序号"推导** —— 删掉一个通道会让后面的全部错位，已部署的代理参数仍指向旧端口，表现是"代理起来了却连不上" |
| 代理怎么知道端口 | 写进**计划任务命令行**：`--agent --connect:127.0.0.1:23201`（任务由主控注册，改它需要管理员） |
| 多通道同账户 | 代理是**每账户一份**，一条连接被同账户的多个通道共用。因此**同一账户同一时刻只允许一个通道处于执行中**：第二个通道点开跑要拦住并提示「该账户已有任务在跑」。
这条现在也是事实（共用桥目录），但从未写明，属于隐性约束，本次要显式化 |
| 端口冲突 | bind 失败必须明确报错并指出哪个端口被占，不能静默 |

### 3.2 为什么是"主控监听、代理回连"

安全上是这一个理由决定的：

| 方向 | 本地攻击者能做什么 | 后果 |
|---|---|---|
| **代理监听**（主控连进来） | 连上就是"主控"，可直接发 `command` | **任意高权限执行** —— 等于把 2.4 的洞原样搬到 TCP 上 |
| **主控监听**（代理连进来） | 只能冒充"代理"上报假状态 | 最多污染状态面板，**不能执行任何东西** |

代理不监听，就没有人能给它下命令。这是这个方向唯一但决定性的优势。

另外两个附带好处：主控每次启动端口不变（不 churn）；代理侧只有一条"连不上就退避重试"的逻辑。

> 方向与认证是两件事：方向保证"没人能给代理下命令"，认证保证"连上来的确实是我们的代理"。
> 认证用密码做挑战应答（见 3.3），**密码本身不进协议、不进命令行**。

### 3.3 身份校验：密码挑战应答（决策 11）

#### 为什么不是"直接把密码发过去"

项目既有纪律是**密码只进凭据管理器**。把密码明文写进 socket——哪怕只是 loopback——等于给这条纪律开个口子，而且日志、抓包、内存转储里都可能留下它。

所以用**挑战应答**，密码本身永不上线：

```
主控 → challenge  { "nonce": "<32 字节 base64>" }
代理 → auth       { "mac": "<base64(HMAC-SHA256(key, nonce || agentNonce))>", "agentNonce": "<16 字节 base64>" }
主控 校验通过 → hello_ok；不通过 → hello_reject{reason:"认证失败"} 并断开
```

- 比较必须**定时安全**（C# 用 `CryptographicOperations.FixedTimeEquals`，Rust 用 `subtle::ConstantTimeEq`）。
- `nonce` 每次连接新生成，不重用；`agentNonce` 由代理生成，防"重放同一份 auth"。
- 连续 3 次失败 → 主控对该端口**冷却 30 s**，避免被在线穷举。

#### key 从哪来（这是必须解决的关键点）

`key = HMAC-SHA256(密码, 固定盐 "yomori-agent-v1")`，不直接用密码原文，这样同一密码在不同通道派生出不同 key（盐里再掺账户 slug）。

**代理必须拿到密码才算得出 mac，而代理不能从命令行读**（同机其他用户 `wmic process get commandline` 能读到别人的命令行）。落地方案：

| 环节 | 做法 |
|---|---|
| 密码来源 | **固定复用该通道已保存的 RDP 密码**（决策 12）。**没有**独立的"代理密码"输入框，也不做任何覆盖/例外 |
| 部署前置 | 凭据里没有该通道密码 → **部署直接失败**，提示「请先在通道设置里填写该账户的密码」。不允许"空密码当认证通过" |
| 部署时 | 主控（管理员）算出 key，写 `%ProgramData%\Yomori\rdp\<slug>\agent.key`（base64 的 32 字节，**不写密码原文**） |
| 文件 ACL | **切断继承且不复制父目录 ACE** + `Administrators` 完全控制 + **该通道账户**读取；**不得显式 Deny `BUILTIN\Users`**（通道账户本身属于 Users，Deny 优先于 Allow 会连它一起挡住）。写完回读 ACL 断言，不通过即中止部署 |
| 代理读取 | 启动时读该文件；读不到/为空 → 日志写"未配置代理连接密码"并**不尝试连接**（不要退化成"无密码直连"） |
| 改密码 | **保存密码成功后自动重算并覆盖 `agent.key`**，不等用户去点重新部署（见 3.3.2） |

> **这没有违反决策 10"代理不写文件"**：`agent.key` 是**只读密钥**，而且 ACL 把普通用户挡在外面。
> 2.4 那个洞的本质是"代理读了一个**任何人可写**的文件"，不是"代理读了文件"。
> 区别要写进代码注释，否则以后有人会拿"代理不读文件"来砍掉这段。

#### 3.3.1 密码怎么取（不要另写一套查找逻辑）

主控侧已有 `RdpSessionService.ResolvePassword(host, targetUser)`，它处理了三件容易被漏掉的事：

1. 刚保存、还没落盘的密码在内存里（`PendingPassword`）；
2. 环回主机统一改写成别名（`127.0.0.2`），凭据键按别名存；
3. 别名读不到时要**回退老键**（历史遗留的凭据条目）。

凭据存在**主控账户**自己的保险库里（`CredWrite` 写的是当前用户），代理账户读不到 —— 这正是必须由主控派生 `agent.key` 再下发的原因。

**部署与刷新密钥时必须走这一个入口**。另写一段"按用户名查凭据"的逻辑，会在"刚改完密码"或"历史条目"这两种情况下取到空，
而空密码的症状是"部署成功、代理一直认证失败"，排查方向会彻底跑偏。

取不到时按三类原因分别报，不要合并成一句"读取密码失败"：

| 原因 | 提示 |
|---|---|
| 凭据不存在 | 「该通道还没保存密码，请先在通道设置里填写并保存」 |
| 凭据存在但读失败 | 「读取凭据失败：<Win32 错误>（可能需要重新保存一次密码）」 |
| 密码为空串 | 「密码为空，不能用于代理认证」 |

#### 3.3.2 改密码后的密钥刷新

因为密钥完全由密码派生（决策 12），密码一变、旧 key 立刻失效。所以**把刷新挂在"保存密码"这个动作上**，而不是只提示用户：

```
保存通道密码成功
  → 该账户的代理已部署？（agent.key 存在）
     ├─ 是 → 重算 key、覆盖 agent.key、重读 ACL 断言 → 日志「已更新代理密钥」
     └─ 否 → 什么都不做（下次部署会写）
```

两个细节：

- **正在连接的会话不受影响**：认证是连接建立时的一次性动作，key 变了不会踢掉已建立的会话。下次重连才用新 key。
- 覆盖用"临时文件 + `MoveFileEx(REPLACE_EXISTING)`"，不要先删后写 —— 中间那一瞬代理若正好启动，会读到"文件不存在"并放弃连接。

> 若刷新失败（ACL / 占用），**必须在界面上明说"代理密钥更新失败，需重新部署"**，不能只写日志。
> 否则用户改完密码，代理静默失联。

#### 残余风险（要如实写进风险表）

| 场景 | 影响 | 处置 |
|---|---|---|
| 非管理员用户知道了通道密码 | 能连上来冒充代理、上报假状态 | 影响限于"污染状态面板 + 可能触发收尾动作"；PID 校验可作可选加固（P7 再评估） |
| 有人改 `agent.key` | 需要 Administrator 权限 | 等价于"已经是管理员"，不构成提权 |

另外保留一条**零成本的合理性检查**：`hello.pid` 必须与 `GetExtendedTcpTable` 查到的对端 PID 一致，映像名必须是 `Yomori.Agent.exe`。它挡不住有意的冒充，但能挡住"连错端口 / 连到别的程序"这类事故。

### 3.4 消息表

帧格式：**NDJSON**（每行一条完整 JSON，UTF-8，`\n` 分帧）。单行上限 **1 MB**，超限直接断开（不做"尽量解析"）。

信封字段统一 **camelCase**；`command.tasks[]` 内层**沿用现有 `TaskConfig` 的 snake_case 不变**（不动主控的配置序列化，改它等于改 `config.json` 格式）。这条不一致是刻意保留的，见 3.8。

| type | 方向 | 字段 |
|---|---|---|
| `challenge` | 主控 → 代理 | `nonce`（32 字节 base64） |
| `auth` | 代理 → 主控 | `mac`（base64）、`agentNonce`（16 字节 base64） |
| `hello` | 代理 → 主控 | `agentVersion`、`impl`（`rust`/`dotnet`）、`user`、`sessionId`、`integrity`（`high`/`medium`）、`pid`、`lastCommandId`、`lastPhase` |
| `hello_ok` | 主控 → 代理 | `serverVersion`、`heartbeatSeconds` |
| `hello_reject` | 主控 → 代理 | `reason`（人可读，写进代理日志） |
| `command` | 主控 → 代理 | `id`、`tasks[]`、`shutdownAfterDone`、`enableTimeoutScreenshot`、`preWaitDoneForOrder` |
| `ack` | 代理 → 主控 | `id`、`ok` |
| `status` | 代理 → 主控 | `id`、`phase`、`statusText`、`currentTask`、`progress`、`total`、`elapsedSeconds`、`events[]` |
| `log` | 代理 → 主控 | `id`、`seq`、`time`、`taskName`、`message`、`level`、`isAbnormal`、`compact`、`kind` |
| `stop` | 主控 → 代理 | `id`、`emergency` |
| `stats` | 代理 → 主控 | `id`、`records[]`（一轮跑完一次性发） |
| `shot` | 代理 → 主控 | `id`、`taskName`、`mime`（`image/png`）、`width`、`height`、`data`（base64） |
| `ping` / `pong` | 双向 | `t`（时间戳，用于测 RTT） |
| `bye` | 双向 | `reason` |

要点：

- `status.events[]` **上限 500 条**（沿用），超出由发送方丢最旧。
- `log` 是**流式**：不再有 `live-log-*.ndjson`、不再有字节偏移与游标。主控收到即落盘留档（用户要能导出）。
- `stats` 是**整批**而非增量，避免"半个统计"。
- 所有消息都带 `id`（指令 ID），便于识别并丢弃"旧指令的迟到消息"。

### 3.5 时间常数与超时

| 项 | 值 | 说明 |
|---|---|---|
| 建连后握手时限 | 5 s 总时长 | `challenge` → `auth` → `hello` 三步合计，超时断开（不逐步计时） |
| 认证失败冷却 | 3 次 / 30 s | 每端口计，防在线穷举 |
| `ping` 间隔 | 10 s | 主控发，代理回 `pong` |
| 判失联 | 20 s 无任何消息 | 沿用原阈值；标"离线" |
| 代理重连 | 3 s 起，退避到 10 s | 只在前 5 次写日志，之后静默（避免刷屏） |
| 任务脉搏事件 | 60 s | 沿用 |
| 启动后等桌面 | 5 s | 沿用 |
| 收尾释放画面延迟 | 1.5 s | 沿用 |
| 单行上限 | 1 MB（`shot` 单条放宽到 12 MB） | 超限断开；截图是低频单次事件，不值得为它做分块协议 |

**变化**：原来的"1 s 查指令 / 5 s 心跳 / 500 ms 独立停止线程"三条全部消失。
指令与停止都是即时消息，不再需要轮询 —— 这是改协议最直接的收益。

### 3.6 连接状态机

```
代理：启动 → 读 agent.key → 连接(重试) → auth → hello → 待命 ⇄ 执行中 → bye/断开 → 回到「连接(重试)」
主控：监听 → accept → challenge → 验 auth → 等 hello → 会话建立 ⇄ 收发 → 断开 → 标离线
```

规则：

1. 代理**必须常驻重连**：主控可能晚于代理启动（代理由登录自启拉起，主控可能还没开）。
2. 主控侧同一账户**只保留一条会话**：新连接进来顶掉旧的（旧连接发 `bye:"被新连接替换"`）。防"两个代理同时跑"。
3. 校验失败**不重试、不降级**，记日志并断开。

### 3.7 去掉离线投递（决策 7）

原文件桥有一个免费能力：代理没起来时主控先写文件，代理起来后读到。TCP 下不保留，改为：

```
用户点「开始执行」
  → 检查目标账户的会话状态
     ├─ 已连接 → 下发 command
     └─ 未连接 → 阻止开跑，提示「目标会话的代理未连接（原因：进程未启动 / 端口不通 / 校验被拒）」
```

理由（已确认）：**任务本来就要求通道在线**，假装能离线投递只会造成"看起来提交了其实没跑"。
与现有 `AgentStartGate` 语义一致，只是判定从"文件在不在"变成"连接在不在"。

### 3.8 JSON 键名规则（**最容易翻车的一条**）

| 范围 | 风格 | 原因 |
|---|---|---|
| 协议信封（`hello`/`status`/`log`/…） | **camelCase** | 新协议自选 |
| `command.tasks[]` 内层 | **snake_case** | 沿用 `TaskConfig` 的 `[JsonPropertyName]`，不改配置格式 |
| 留档文件（`stats.json`、导出日志） | 沿用现状 | 主控已在读 |

> 主控端 C# 读取时开着 `PropertyNameCaseInsensitive = true`，所以 Rust 若把 `phase` 写成 `Phase`，
> **当前主控照样能读** —— 这个错会被测试绿灯掩盖，等哪天收紧才爆。
> 所以协议测试必须**逐字节比对**，不能只测"能反序列化"。

### 3.9 语义陷阱

| 陷阱 | 正确语义 |
|---|---|
| 版本为空 | 只能表达"未知"，不能当"正常" |
| `phase` 取值 | `idle` / `running` / `done` / `stopped` / `error`；"在跑"**只认 `running`**（`idle` 曾也被算成在跑，已收紧） |
| 迟到的消息 | 一律按 `id` 丢弃，不按到达顺序猜 |
| 会话收尾 | 主动发终态 + 延迟 1.5 s 释放画面，不能等原生回调 |
| **"代理在线"的定义** | 会话建立且 20 s 内有消息。**"进程在跑但没连上"是另一种状态**，要分开显示（见 7.4） |

### 3.10 未实现项清单（决策 4 的强制产物）

P4 允许"稀有边角行为延后"，但**不能静默缺**。`docs/agent-protocol.md` 必须有一节：

```markdown
## 未实现（Rust 3.0.0 已知缺口）
| # | 行为 | C# 现状 | Rust 现状 | 影响 | 计划 |
|---|---|---|---|---|---|
| 1 | <逐脚本日志适配器的某条规则> | 已实现 | 未实现（退化为通用解析） | 该脚本面板会多几行原始日志 | 3.0.x 补 |
```

规则：

1. **每条缺口必须能说出"用户看到什么不同"**；写不出可见差异的不算缺口。
2. P4 验收时与差分测试结果一起过；**有一项没写进表就是阻断项**。
3. 差分测试里凡是"行为不同"的项，必须在这张表里有对应行。

### 3.11 落盘归属（决策 10）

| 数据 | 谁写 | 落点 |
|---|---|---|
| `stats.json` | **主控**（收到 `stats` 消息后） | 沿用现有统计目录 |
| 运行日志归档（原 `live-log-*.ndjson`） | **主控**（收到 `log` 消息后追加） | 沿用现有归档目录与命名（用户要能导出） |
| 会话报告 | **主控** | 现状不变 |
| 代理自身运行日志 | 代理（`log.rs`） | `%ProgramData%\Yomori\logs\agent-<user>-<date>.log` |

两条理由：

1. 代理**不写桥文件**，2.4 的洞就不存在；
2. 日志与统计是给主控展示的，代理写完再让主控读一遍是多余的一跳 —— 主控本来就有 `FileLogger` 与归档器。

**代价**：代理断线期间，主控拿不到这段时间的外部日志。所以代理保留自己的运行日志 ——
它只为"崩溃 / 断线排查"存在，**不是展示数据源**。这条要写进注释，否则以后有人会当冗余删掉。

### 3.12 幂等与重连同步

原稿没写、但真机上一定会遇到的两个场景。

#### 3.12.1 `command` 的幂等

`ack` 可能在途中丢掉（连接断在中途）。若不定义规则，主控重发就会**把整批任务再跑一遍** ——
重复启动游戏、重复清体力，代价比"没跑"大得多。

| # | 规则 |
|---|---|
| 1 | 代理只记住**最近一次**接受的 `id` 与它的终态（跑完/停止/失败），不建历史表 |
| 2 | `hello` 增 `lastCommandId`、`lastPhase`，重连时上报 |
| 3 | 主控**永不自动重发 `command`**。重发只能由用户再点一次「开始执行」—— 自动重发等于替用户决定"再跑一遍" |
| 4 | 用户再点时若 `lastCommandId` 相同且 `lastPhase` 是终态 → 提示「该批次已执行过（<终态>），确认再跑一遍？」 |

#### 3.12.2 重连后的状态同步

主控重启、或连接抖动重连时，代理可能正在跑一轮任务，而主控手里是旧状态。

| # | 规则 |
|---|---|
| 1 | `hello_ok` 后代理**立刻补发一条当前 `status`**（`running` + 当前任务 + 进度），作为同步完成信号 |
| 2 | **不补发历史 `log`**（会形成日志风暴），只补这之后的；主控在归档里插一条「连接中断，丢失约 N 秒日志」，别让缺口看起来像"脚本没输出" |
| 3 | 主控在收到那条 `status` 之前显示「正在同步状态…」，**不要显示成空闲** |
| 4 | **代理侧任务不因断线而中断** —— 连接只是汇报通道，不是执行前提。这条必须显式写，否则很容易被实现成"断线就停任务" |

### 3.13 「已部署」与「在线」是两个概念（别合并成一个判断）

`AgentStartGate` 现在用"快捷方式文件在不在"回答"代理就绪了吗"。改成 TCP 后这个问题分裂成两个，
**必须分开**，否则会出现"部署好了显示成没部署"或"没部署却允许开跑"：

| 判断 | 含义 | 怎么算 | 用在哪 |
|---|---|---|---|
| **已部署** | 程序副本 + 计划任务都在 | 副本目录有 `Yomori.Agent.exe` **且** `schtasks /query` 到该账户的任务 | 设置页「部署会话代理」按钮的状态、`AgentStartGate` 的 `PayloadPresent` 分支 |
| **在线** | 会话已建立且 20 s 内有消息 | 主控侧连接表 | 开跑前的闸门（3.7）、通道状态灯 |

`AgentStartGate.Result` 对应加一个 `AutoStartEnabled` 的语义收敛：它原来表示"自启项在"，
现在等于"计划任务在"（部署态），**不等于在线**。名字不改，注释要说清，否则以后有人拿它当"能开跑"用。

### 3.14 卸载与清理（含密钥）

改 TCP 后要清理的东西变了，而且**多了一项安全要求**：

| 对象 | 现状 | 必须改成 |
|---|---|---|
| 程序副本 `%ProgramData%\Yomori\agent\` | 卸载时 `DelTree` | 不变 |
| 计划任务 `YomoriAgent_<user>` | 无 | **卸载时 `schtasks /delete`**，且排在 `taskkill` 之后、`DelTree` 之前 |
| 公共启动目录 `.lnk` | 卸载时删 | 保留删除逻辑（迁移期可能残留），但不再是主路径 |
| 桥目录 `%ProgramData%\Yomori\rdp\<slug>\` | 不删（怕误删用户数据） | **删掉我们自己的文件**：`agent.key`、`status.json`、`command.json`、`stop.json`、`stats.json`、`live-log-*.ndjson` |
| **`agent.key`** | — | **必须删**。它是密码派生出来的密钥，留在盘上等于把认证凭据留在了公共目录 |

> 为什么 `agent.key` 必须删而不是"反正 ACL 挡着"：ACL 只挡普通用户，管理员和后续的任何提权程序都能读。
> 卸载之后用户可能已经改了密码、甚至这个账户已删，残留的 key 就是一份长期有效的凭据。
> 清理范围**只限上面列的固定文件名**，不要 `DelTree` 整个 `rdp\<slug>\` —— 那下面将来可能放用户自己的东西。

---

## 第四章 Rust 架构

### 4.1 依赖

| crate | 用途 |
|---|---|
| `windows` | Win32：socket、进程、Toolhelp、窗口、GDI、安全令牌 |
| `serde` + `serde_json` | 协议编解码 |
| `encoding_rs` | GBK(936) 等代码页 |
| `chrono` | 时间格式（必须显式 format，见 4.4） |

**刻意不引**：`tokio`（代理只有一条长连接 + 几条低频线程，标准线程 + channel 足够；引异步运行时的真实代价是"取消语义"复杂度，而停止/超时这套在 C# 里本来就是线程加标志位）、`tracing`（日志格式要对齐 `FileLogger`）、任何 UI/COM 框架。

### 4.2 模块

```
agent-rs/src/
├── main.rs        # 解析 --agent / --connect:，主线程
├── session.rs     # 连接、challenge/auth 认证、hello 握手、重连退避、读写分解、ping/pong
├── secret.rs      # 读 agent.key + HMAC-SHA256（与 C# 侧逐字节一致，见 8.2 #5）
├── proto.rs       # 消息类型（serde）+ 行分帧 + 1MB 上限
├── runner.rs      # 收指令、跑队列、推 status/log/stats
├── task.rs        # script / wait / finish + 并发组 + 超时
├── proc.rs        # 启动、监控、进程树五步终止、窗口匹配
├── logtail.rs     # 外部日志增量读 + 编码探测 + 降噪闸门
├── log.rs         # 本地运行日志（格式对齐 FileLogger，断线时唯一线索）
├── stats.rs       # 统计快照
├── shot.rs        # 超时截图（GDI）
├── wts.rs         # 会话收尾（断开 / 注销）
└── integrity.rs   # 完整性级别探测
```

> 注意：**没有 `bridge.rs`**。代理不再写任何桥文件，只保留自己的运行日志（崩溃/断线排查用）。

主控侧 P7 新增/改动的文件（与代理相对）：

| 文件 | 职责 |
|---|---|
| `Models/AgentImpls.cs` | `agent_impl` 取值归一、展示名、随包目录名 |
| `Services/ExternalLogPipeline.cs` | 「原始行 → 上屏行」流水线（从 `ExternalLogTail` 抽出，文件采集与 TCP 通道共用） |
| `Services/AgentLogProjector.cs` | 对代理发来的 `log` 帧投影一次 + 心跳/中断 |
| `Services/AgentPayloadIdentity.cs` | 身份判据按载荷形态自动分流（三件套 / 整文件 SHA-256） |
| `Services/RdpSessionService.cs` | 载荷目录分流、副本实现标记、形态重建、在线/进程探测口、四种状态文案 |

### 4.3 并发模型

| 线程 | 职责 |
|---|---|
| 主线程 | 连接/重连循环、读 socket、分发消息 |
| 写线程 | 独占写端，消息经 channel 排队 |
| 任务线程 | 跑任务队列，产出 status/log 消息 |
| 日志线程 | 增量 tail 外部日志 → 消息队列 |
| 脉搏 | 60 s 塞一条事件 |

两条纪律：

1. **写端只允许一个线程碰**。多线程直接写 socket 会把两行 JSON 交叉成一行废帧 —— 这是文件桥时代没有的新失败形态。
2. 停止不再需要独立轮询线程，但**任务执行体必须随时可被打断**：所有等待（启动确认、并发组等待、进程清理）都要用可取消的等待，不能 `sleep` 到底。
3. **读 socket 的线程永远不参与任务执行**。它只做「解析 → 塞 channel」，任务在别的线程跑。
   否则任务一卡（等启动确认、清理进程树），`stop` 就进不来 —— 这正是旧实现里
   "点停止后代理卡住不动"的同一个病根，只是换了形态。

### 4.4 行为对齐检查表（P1–P5 每批必过）

| # | 项 | 判据 |
|---|---|---|
| 1 | 进程树终止五步 | 与 C# 对同一棵树结果一致（含"不信返回值"的两轮确认） |
| 2 | 740 处理 | 目标需管理员而自身未提权时，日志写明而不是静默失败 |
| 3 | 外部日志编码探测 | 同一批现网日志，两边抽出的行数与内容一致 |
| 4 | 降噪闸门 | TRACE/DEBUG 被滤、**Unknown 保留**、每 500 行补一条摘要 |
| 5 | 并发组 | 组内并行、组间串行、策略一致 |
| 6 | 超时动作 | 各分支行为一致 |
| 7 | `events` 上限 | 超 500 条丢最旧 |
| 8 | 时间格式 | ISO 8601 含 **7 位小数**与时区（`chrono` 默认 9 位，必须显式格式化） |
| 9 | 收尾时序 | 终态先发、1.5 s 后释放 |
| 10 | 版本语义 | 空 = 未知；不写则主控不提示 |
| 11 | 帧完整性 | 大消息（500 条事件）不截断、不粘包 |
| 12 | 截图传输 | base64 解回的 PNG 与源文件逐字节一致；尺寸字段与实际相符 |

### 4.5 体积与启动

| 项 | 目标 | 手段 |
|---|---|---|
| 单文件 | ≤ 3 MB | `opt-level="z"`、`lto="fat"`、`codegen-units=1`、`strip=true` |
| 依赖 | 零 | **静态 CRT**（`-C target-feature=+crt-static`） |
| 冷启动 | < 50 ms | 无 JIT |

**CRT 已定案：静态。** 理由是"绝不能因缺 DLL 起不来"优先于体积：缺 `vcruntime*.dll` 时的失败形态是**进程秒退，连 `startup_error.log` 都写不出来**（写日志的代码自己也依赖 CRT）。

落地要求：CI 用 `dumpbin /dependents`（或 `objdump -p`）断言产物**不引用任何 `vcruntime*.dll`**，不能只看"Cargo 成功"。

---

## 第五章 崩溃与可观测性

| 场景 | C# 现状 | Rust 方案 |
|---|---|---|
| 启动即失败 | `startup_error.log` | 同文件名同格式（用户与排查脚本都按这个名找） |
| panic | 无（托管异常） | `std::panic::set_hook` → `crash.log` + backtrace |
| 原生崩溃 | WER + `.NET Runtime` 事件 1026 | `SetUnhandledExceptionFilter` → `crash.log`（模块基址 + 异常码） |
| 连不上主控 | — | 本地运行日志（`log.rs`），断线时唯一线索 |

纪律：**`crash.log` 的路径与格式不要改。**

---

## 第六章 提权

### 6.1 机制

计划任务 `HighestAvailable` + `InteractiveToken` + `LogonTrigger`（详见提权计划书）。
注册由**主控端**完成；代理不需要知道自己怎么被拉起。

### 6.2 计划任务参数

```xml
<Command>C:\ProgramData\Yomori\agent\Yomori.Agent.exe</Command>
<Arguments>--agent --connect:127.0.0.1:23201</Arguments>
```

`--connect:` 是新增的，取代原来的 `--bridge:`。端口由主控在该账户首次部署时分配并写入任务；换端口 = 重新注册任务。

### 6.3 Rust 侧要做的三件事

1. **上报完整性级别**：`hello.integrity` = `high` / `medium`，主控据此标"已提权 / 未提权"。
2. **740 明确化**：拉起 `requireAdministrator` 目标失败时，日志写"目标需要管理员，当前代理为<级别>"，不要直接抛 `Win32Exception`（中文系统上它的 `Message` 是空串）。
3. **启动第一行日志打印完整性级别**，与"配置文件：<BaseDir>"并列。
4. **读 `agent.key`**：读不到/为空就不连接，日志写"未配置代理连接密码"。
   **绝不允许**"读不到就无密码直连"——那等于把认证变成可选，比不做认证更糟。

### 6.4 验收

| # | 判据 |
|---|---|
| 1 | 计划任务存在，`HighestAvailable` + `InteractiveToken`，参数含 `--connect` |
| 2 | 注销重登后代理自动起来，任务管理器显示"管理员" |
| 3 | 主控界面显示"已连接 · 3.0.0 · 已提权" |
| 4 | 通道内拉起 `TRRAS.exe` 不弹 UAC、能起 |
| 5 | 账户不在管理员组 → 部署明说"降级为普通权限"，界面显示 `medium` |
| 6 | 通道密码未保存时点部署 → 明确提示先去填密码，不生成 key、不留半成品 |

---

## 第七章 迁移

### 7.1 两套实现并存（决策 1）

| 项 | 设计 |
|---|---|
| 开关 | `config.json` 增 `agent_impl: "dotnet" \| "rust"`，**P8 起默认 `rust`**；下一版删 .NET |
| 随包目录 | `<BaseDir>\agent\`（.NET）/ `<BaseDir>\agent-rust\`（Rust）。**不能共用**：两个 exe 同名同路径 |
| 部署目录 | 都用 `%ProgramData%\Yomori\agent\`（路径不变），靠目录里的 `agent_impl.txt` 分辨这一份是谁 |
| 版本区分 | Rust 从 **`3.0.0`** 起跳（.NET 停在 `2.x`）；Rust 二进制**没有** VERSIONINFO，主控不读版本号 |
| 实现标识 | `hello.impl`，状态里同步带一份（决策 9） |
| 程序集身份 | .NET 靠 `AgentPayloadIdentity` 比 `<stem>.dll + deps.json + runtimeconfig.json`；Rust 没有这三件 → 改比 `Yomori.Agent.exe` **整文件 SHA-256**（Rust 产物字节稳定，且不需要 mt.exe 改 manifest） |
| 切换动作 | 改 `agent_impl` → 重新部署（标记不符时整目录重建）。只改配置不部署 = 没切 |
| 兜底 | `agent_impl=rust` 但载荷缺失 → **部署直接失败**，不回退 .NET |

### 7.2 顺序（含 P0.5）

```
1. P0   冻结协议（消息表 + 样本）
2. P0.5 先把 C# 两端改成 TCP：主控加服务端、C# 代理加客户端
        —— 与 Rust 无关，但必须在前，否则并存期要维护两套协议
        **文件桥代码随本批整体删除**，不留兼容层、不留双写（决策 6：一步到位纯 TCP）
        过渡期只存在于开发分支，不进发布版
3. P1–P5 Rust 实现
4. P6 提权 + P7 开关
5. P8 一个非关键通道跑满一个版本周期 → 翻默认 → 下版删 .NET 代理
```

### 7.3 回滚

- 单机：`agent_impl` 改回 `dotnet`，重新部署。
- 全量：默认值改回 `dotnet` 发一版。
- **.NET 代理工程在 P8 之后至少保留两个版本**。

### 7.4 界面要显示的四种状态（决策 9）

| 状态 | 判定 | 用户要看到 |
|---|---|---|
| 已连接 | 会话建立且 20 s 内有消息 | `已连接 · 版本 · 已提权/未提权` |
| 进程在跑但没连上 | `Yomori.Agent.exe` / `yomori-agent.exe` 任一在跑，但无连接 | `代理已启动但未连上（端口不通 / 校验被拒 / 版本不匹配）` |
| 进程不在 | 进程枚举不到 | `代理未启动` |
| 无法判定 | 会话本身没起来 | `会话未连接` |

第二行是本方案**新增**的能力：主控是管理员，可以跨会话枚举进程并拿到 `SessionId`，
所以能分清"没启动"和"起来了但连不上" —— 这两种的处置完全不同，合并显示会让排障走死路。

---

## 第八章 一致性测试

### 8.1 黄金样本（P0 产出）

`tests/fixtures/` 按场景归档。**来源要分清**（这一点原稿写错过）：

- `payload`（`tasks[]`、`events[]`、`records[]`）**由现有 C# 模型直接序列化产出**，不手写；
- 信封（`{"type":"command", ...}` 外层）在 P0 阶段**按规范手写** —— 因为 C# 侧的 TCP 实现要到 P0.5 才存在；
- **P0.5 完成后抓一遍真实连接的消息流，替换掉手写信封**，作为 P1 的唯一基准。

样本：

| 样本 | 内容 |
|---|---|
| `hello-*.ndjson` | 提权/未提权、dotnet/rust 两种实现 |
| `auth-vectors.json` | **固定 key + 固定 nonce → 期望 mac**，C# 与 Rust 必须算出同一个值 |
| `command-minimal` / `-wait` / `-concurrent` / `-finish` / `-legacy` | 五类指令 |
| `status-*.ndjson` | 对应的状态序列（完整一轮） |
| `log-*.ndjson` | 真实外部日志 → 抽出的消息 |
| `stats-*.ndjson` | 统计快照 |
| `shot-*.ndjson` | 超时截图（含一条接近 12 MB 上限的，验证上限边界） |

### 8.2 协议测试（Rust 侧 `tests/protocol.rs`）

1. 逐条读样本 → 反序列化 → 再序列化 → **与原始行逐字节比对**（暴露键名风格、转义、时间精度）；
2. 断言 `events` 上限、`phase` 取值集合、单行 1 MB 上限；
3. **粘包/拆包**：两条消息拼一行、一条消息分两次到达，都必须稳定；
4. 迟到的 `status`（`id` 不匹配）必须丢弃；
5. **HMAC 跨语言一致性**：用 `auth-vectors.json` 的固定输入，C# 与 Rust 算出的 `mac` 必须逐字节相同。
   要点：参与 HMAC 的是 **nonce 的原始字节**（不是它的 base64 文本），拼接顺序固定为 `nonce || agentNonce`；
   盐固定为字符串 `yomori-agent-v1` + 账户 slug。这三处任一处理不同，两边就永远对不上，而且现象是"认证一直失败"，看不出为什么。
6. `shot` 的 base64 能完整解回 PNG（尺寸与 `width`/`height` 一致），超 12 MB 必须拒绝整条并断开；
7. `hello` 的 `lastCommandId` / `lastPhase` 往返不丢，空值语义为"没有历史"。

### 8.3 差分测试

```
同一台机器、同一个脚本：
  跑 C# 代理（TCP）→ 录下整条连接的消息流
  跑 Rust 代理（TCP）→ 同上
  归一化（时间、PID、耗时）后逐条比对
```

归一化后仍不同的：进 3.10 缺口表，或判 R1 阻断。

### 8.4 真机矩阵

| 场景 | 关注点 |
|---|---|
| 单脚本任务正常退出 | 基本闭环 |
| 脚本拉起孙子进程后父进程退出 | 进程树登记（BFS 增量爬升） |
| 脚本卡死 | 超时 + 强杀 + 截图 |
| 外部日志持续写入 | 吞吐与去重 |
| 脚本输出 GBK | 编码探测 |
| 点停止（启动确认 / 执行中 / 清理中 各一次） | 立即响应 |
| 主控重启 | 代理 3 s 内重连，并**立刻补发当前 status**（不是显示空闲） |
| 断线期间任务在跑 | 任务**不被中断**，重连后进度接上，归档里有「丢失 N 秒日志」标记 |
| `ack` 丢失后用户再点开跑 | 提示「该批次已执行过」，不静默重跑 |
| 代理被杀 | 主控 20 s 内标离线，且能区分"进程在/不在"；**同时提示残留脚本需手动收尾**（R14） |
| 端口被占 | 主控 bind 失败明确报错 |
| **冒充代理连接**（用普通用户进程连进来） | **必须被拒绝并记日志** |
| 用错误密码连接 | 3 次后冷却 30 s，代理侧日志写明"认证失败" |
| `agent.key` 缺失 / 为空 | 代理不连接、日志写明，**不得退化成无密码直连** |
| 改密码并保存 | `agent.key` 自动刷新，代理下次重连即恢复正常，无需手动重新部署 |
| 改密码后禁用刷新（模拟失败） | 界面明说"代理密钥更新失败，需重新部署"，而不是静默失联 |
| 注销 / 断开 / 保持 三种收尾 | 时序与定格 |

---

## 第九章 风险

| # | 风险 | 影响 | 缓解 |
|---|---|---|---|
| R1 | **协议破裂**（键名风格/转义/时间精度） | 界面不更新且不报错 | 8.2 逐字节比对；P0 先冻结 |
| R2 | 时序差异（停止响应、收尾） | 体感卡住 | 8.3 差分 + 8.4 三阶段点停止 |
| R3 | 进程树终止不完全 | 残留进程，下次冲突 | 五步制逐条移植 |
| R4 | 新 exe 分发信誉 | Defender/SmartScreen 可能隔离 | **不做签名**（决策 5）。灰度、保持同路径同名、FAQ 写加白 |
| R5 | 两套实现漂移 | 下次改协议只改一边 | P8 后删 .NET 代理；删除前每条变更过 8.2 |
| R6 | 缺托管栈，崩溃难定位 | 排障成本上升 | 第五章三条路 |
| R7 | 提权影响面 | 通道内所有脚本变管理员 | 提权计划书 §1.3 已列明 |
| **R8** | **本地非管理员用户连 loopback 端口冒充代理** | 污染状态面板，可能触发收尾动作 | 3.3 密码挑战应答 + 3 次失败冷却 + PID/映像名合理性检查；8.4 有专门的错误密码与冒充用例 |
| **R9** | 端口冲突 / bind 失败 | 通道整个不可用 | bind 失败明确报错并指出端口；端口存配置可改 |
| **R10** | 多线程交叉写 socket 产生废帧 | 主控解析失败、连接被判坏 | 4.3 纪律：写端单线程独占 |
| **R11** | 重连风暴 | 代理刷日志、主控被连接打满 | 3 s→10 s 退避；同账户只保留一条会话 |
| **R12** | **改 RDP 密码后密钥到期** | 代理认证失败，表现像"代理没起来" | 3.3.2 在保存密码成功时**自动刷新** `agent.key`；刷新失败要界面明说；界面文案必须区分"认证失败"与"未启动" |
| **R13** | `agent.key` 的 ACL 配错 | 普通用户读到 key → 可冒充代理 | 切断继承 + 显式白名单；写完**回读 ACL 断言**，`BUILTIN\Users` 有 Allow 就中止部署。不能用 Deny——会挡住通道账户自己 |
| **R14** | 代理进程被杀时正在跑任务 | 它托管的脚本/游戏没人清理，残留 | **不修**（与现状相同）。主控检测到离线后提示用户手动收尾；要做自动清理得再有一个常驻组件，不在本期 |

---

## 第十章 决策与遗留

### 10.1 已定

见文首《决策记录》，九条全部落地，无待确认项阻塞开工。

### 10.2 实施中需要回报、但不需要预先决断

| # | 事项 | 处置 |
|---|---|---|
| 1 | P0 冻结时若发现同一语义在指令与状态里用了不同名字 | **按 C# 现状照抄**，不统一；统一是下一个大版本的事 |
| 2 | `stats` / 日志留档的落盘目录 | 沿用现状目录；写入方改为**主控**（决策 10），代理只写自己的运行日志 |
| 3 | 静态 CRT 若仍引用 `vcruntime` | **阻断发布**，先解决 |
| 4 | 同账户多通道共用一条连接 | 与现状等价，不做多路复用；要拆另立题目 |

### 10.3 明确不做

- 不做代码签名（决策 5）。
- 不做跨机器连接（只绑 `127.0.0.1`）。
- 不做离线投递（决策 7）。
- 不在本期做 UIA / 点击注入。
- 不做 `Global\` 共享内存简化。
