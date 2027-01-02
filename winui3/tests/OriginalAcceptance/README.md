# 原版 WinUI 候选证据核验

这一步给人工复核者使用。它只读本地材料，按[原版计划第 9 节](../../../docs/yomori-original-winui-host-frontend-plan.md#候选包验收矩阵)及[总计划第 12、13、15 节](../../../docs/yomori-frontend-backend-separation-plan.md#12-验收矩阵)交叉核对。没有联网、构建、解压到磁盘、安装或启动产品的入口。它不改清单勾选，不会批准迁移、发布或切换默认入口。

在维护者已核对的同版干净工作树根目录，用 Python 3.11 执行。先从独立审核记录指定完整候选 SHA，不能从待查归档抄取。下列变量分别指向两个独立的本地目录及该 SHA。

```powershell
py -3.11 -X utf8 -B winui3/tests/check_original_acceptance.py $Evidence --trusted $Trust --head-sha $Sha
py -3.11 -X utf8 -B -m unittest discover -s winui3/tests -p test_original_acceptance.py -v
```

联验故障组时，在 `winui3/tests` 目录运行 `py -3.11 -X utf8 -B -m unittest test_original_acceptance test_original_fault_recovery`。联验使用模拟观测和临时归档，调用实际报告写入器和读取器，覆盖无兼容祖先时写入器返回 0 但验收拒绝的情况。未执行真实故障场景。

核验缺项、矛盾、格式错误、未通过或受限返回 1，控制台只给固定标签或异常类型。完整通过后原样调用 [preflight](../test_modular_host_delivery.py) 的 `--require-acceptance` 模式并保留退出码。源码不合格返回 1，S9 待验返回 2。即使返回 0 仍须人工最终决定。命令行参数错误也会由 argparse 返回 2，可按输出区分。单独跑第二条命令只验证合成夹具。

## 必备目录

以下为固定文件名。不要把原始截图、运行账户、输入内容、访问凭据或含个人信息的原始日志交给工具。可信资料由维护者从已认证来源独立取得并控制写权限，不能由待验包提供。两个目录不得互相包含。使用本地普通文件，拒绝重解析点和硬链接。读取的单个 JSON 或日志最多 8 MiB。归档按原始字节算 SHA-256，禁止重新压缩或改动 ZIP 内成员。

```text
TRUST/
  split/    run.json  jobs.json  artifacts.json  tree.json  checkout-<每个作业的数字 ID>.log
  package/  run.json  jobs.json  artifacts.json  checkout-<每个作业的数字 ID>.log
  ancestor/ run.json  artifacts.json  compare.json  tree.json
  device-checkout.log
  review.json
EVIDENCE/
  app-package.zip  original-delivery.zip  original-ui.zip  original-rollback.zip
  original-plan.zip  original-phases.zip  original-undo.zip
  host-split.zip  backend.zip  host-soak.zip  original-batches.zip
  original-contracts.zip  original-fault-recovery.zip  ancestor-backend.zip
  A01.json  A02.json  …  A18.json  performance.json  ui-soak.json  soak.log
```

### 独立来源

- 在 `AITNR/Yomori` 核准同一 `codex/host-split-*` 分支、同一完整 SHA 的两个 push。分别取 `verify-host-package.yml` 和 `verify-host-split.yml` 的成功运行。两者独立保留运行号和尝试次数。改造前基线、短 SHA、失败或取消的运行、部分重跑缺作业都不接受。
- 每组保存 REST 的 `actions/runs/{id}`、`actions/runs/{id}/attempts/{attempt}/jobs`、`actions/runs/{id}/artifacts` 响应。列表应完整，按原结构保留 `total_count` 和全部条目。核对仓库名称和数字 ID、工作流路径和名称、作业 ID 和显示名、检出版本及必做步骤的编号、先后与成功结论。整包为「验证原版 WinUI 与独立后台整包」，分离为「验证前后端分离试验」。可复用构建的两个作业显示名含 `desktop / ` 前缀。
- 每个作业单独从 checkout 步骤截取最后的 `git log -1 --format=%H` 命令和紧邻的完整 SHA 输出，仅存这两行。允许 Windows、Linux 绝对路径、UTC 时间和 `[command]` 标记。设备侧在执行测试的检出目录记录同样两行到 `device-checkout.log`。只保存 SHA、夹入其他输出或用运行声明代填都会被拒绝。
- 除 `app-package` 外，候选归档在服务端的名称均为 `<本地 ZIP 文件主名>-<runId>-<attempt>-<headSha>`。按对应产物 ID 保留原始 ZIP。工具查唯一记录、来源、是否过期、字节数、摘要和成员名称。安装版及绿色版在 `app-package.zip` 内，按 [交付清单](../check_original_delivery.py) 的版本和两份文件名逐份重算字节数和摘要。另查 UI 两组各八页数字摘要、长期计划计数与退出边界。执行端原图、安装器产品版本及 UI 实际表现须人工核对。
- 候选作业必须完成「复验当前绿色包的离线回退兼容性」。整包冷回退另须在同次候选独立报告核到 `verified`、`previous`、`accepted=true` 和 `compatible-ancestor-tested`。人工另核祖先双包和安装、恢复过程。绿色包兼容性或后台 ACK 成功均不能证明冷回退。
- 长期计划和四阶段各核对同一候选的版本、运行、尝试、提交、产物 ID 和摘要。按[计划回执](../OriginalPlanUiChecks/evidence.py)复核未选、已选及撤权重启后的认领和结算。按[退出回执](../OriginalPhaseUiChecks/evidence.py)分别核对正常退出和异常终止的正整数 `elapsedMs`、预检确认、派发等待、执行中、进程退出未结算四个点及最终结算和释放。两批次本机结果只覆盖这些边界。
- [整包工作流](../../../.github/workflows/verify-host-package.yml)的候选作业须在四阶段复核后成功完成「复核原版跨通道任务与子任务连续撤销及候选包身份」。按该次整包运行下载 `original-undo-<runId>-<attempt>-<headSha>` 为 `original-undo.zip`。根目录只能有一份 [`original-undo.json`](../OriginalUndoJourneyChecks/evidence.py)。
- 百批次只读独立 `original-batches` 的 `source.txt` 和 `original-batch-recovery/` 下的离线、实际日志及 `evidence.json`。旧后台归档不能抵扣。契约组核对模块化、日历、Runner 和四项 golden。隔离 WGC 须有完整成功行。A08 还核对 `probe.log` 中跨年连续日历、预检期间改计划和午夜、时区、夏令时等边界的完整成功行。硬件休眠与恢复仍需真机证据。后台计时按原始样本复算 P50、P95、最大值。
- `soak.log` 保存单独获准执行的 8 小时隔离长测标准输出。首行 `SOAK_SOURCE`，紧接两行 `ready pid=<正整数> workers=0`，分别对应引导、正式采样。随后 51 行 `SOAK_SAMPLE` 的 Host PID 都须与第二次启动一致。最后一行须为 `PASS isolated reopen duration_seconds 28800`。复用[长测来源校验](../prepare_host_soak.py)和[样本校验](../summarize_host_soak.py)。多余文本、短测、旧格式及只提供真实 UI 长测都不接受。

### A09 连续撤销回执

报告只含 `runId`、`attempt`、`headSha`、`artifactId`、`artifactSha256`、`version` 和 `counts`。前三项对应整包运行，产物 ID 和 SHA-256 指向本次 `app-package.zip`，版本取自已复核的双包交付清单。撤销归档自身的 ID、大小和摘要由整包的可信产物列表单独核对。同版本换包或换尝试后，旧回执不能复用。

[原版界面驱动](../OriginalUndoJourneyChecks/driver.py)交替移动任务和调序子任务，共编辑 21 次。连续撤销最近 20 步后，保留第一次编辑的结果，撤销历史用尽。核验器独立要求 `counts` 恰好为下列六项，`exhausted` 必须为布尔真，其余必须为整数。缺项、额外字段、重复键、浮点数和意外启动均阻断。

```json
{"moves":11,"childReorders":10,"undoSteps":20,"checkedRevisions":41,"exhausted":true,"unexpectedStarts":0}
```

离线测试使用合成双包和模拟计数调用实际写入器，再交给独立核验器。回执只提供汇总，仍须另交 `A09.json` 和人工复核材料，核对原通道与顺序、双客户端冲突及迁移中断等现场结果。仅有回执不能通过 S9。

### 五项故障与 ACK 祖先

按[分离工作流](../../../.github/workflows/verify-host-split.yml)核对准备、构建、前四个场景、核对 ACK 后端祖先、执行 ACK 恢复和归档。下载的 `original-fault-recovery.zip` 根部应恰有以下五份文件。

~~~text
locked_terminal_check.json
disconnect_during_dispatch.json
concurrent_control_checks.json
input_recovery.json
ack_recovery.json
~~~

每份最多 16 KiB。按[故障契约](../OriginalFaultRecovery/evidence.py)调用 `read_report` 核对文件对应的场景、作业名、候选 SHA 与实际检出、运行 ID、尝试次数、模式以及逐项观测字段和值的类型。只接受 `status=passed` 且原因为空。失败、缺项、跳过、取消、受限均阻断。缺兼容前代时，即使作业成功并上传了 `blocked` 报告，候选仍不能通过。

仅 ACK 报告可带非空 `ancestor`。复核者须独立取得同仓库、同分支、同分离工作流且运行序号更早的成功 push，核实以下材料。

1. 在 `ancestor/` 保存祖先运行和产物列表。`compare.json` 为 `compare/{祖先SHA}...{候选SHA}`，必须严格领先，保留基线、共同祖先、前后计数、提交总数和以候选结尾的提交列表。
2. 在 `split/` 和 `ancestor/` 各保存对应提交的 `git/trees/{SHA}?recursive=1` 完整响应为 `tree.json`。两棵树分别绑定运行记录中 `head_commit.id` 与 `head_commit.tree_id`，均不得截断或含旧工作区窗口。按[祖先选择规则](../OriginalFaultRecovery/ancestor.py)核对协议和迁移边界的四个文件，Git blob ID 须逐个相同。
3. 单独下载祖先的 `backend-<runId>-<attempt>-<headSha>` 为 `ancestor-backend.zip`。核对报告中的运行 ID、尝试、SHA、产物 ID、大小和 SHA-256，复查 ZIP 内 `source.txt`、Host 与 Control 的配套文件和两侧共享程序集摘要。不得用本次后台包、整包或其他分支替代。

## 现场证据和独立人工复核

尚无统一现场采集器。下述 JSON 为本工具最小脱敏交换格式。独立复核者须查原始记录、操作授权和设备适用性，手工核准后才登记。现场文件、记录标签和人工结论本身都不能证明某人完成了测试。离线工具不能鉴别伪造的可信目录、日志或签字，不能从摘要还原像素、输入、代理或系统行为。真实执行与外部资料均需另行授权。

- 每个场景文件只含 `id`（对应文件主名）、`source`、`deviceId`、`mode="authorized-device"`、`scope="isolated-copy"`、`result="passed"`、`limitations=[]` 和 `observations`。来源含 `productSha/testSha/checkoutSha`、整包工作流路径 `workflow`、`candidateJobId` 和 `package`。后者与人工复核记录中的 `delivery` 完全相同。job 表示受测包的候选验证来源，设备实测在作业之外。实际有受限项时如实保留原因，工具将阻断。
- 逐项观测字段见 [OBSERVATIONS 与 observations](../check_original_acceptance.py)，类型严格，不能把 0/1 当布尔值。A04 为预检执行中、已派发、执行中、收尾各自正常关闭和进程终止。包内 `preflightConfirmation` 仅覆盖确认边界。A11、A12 逐一覆盖五个模式，按模式附对应目标脱敏标识摘要 `targetSha256` 和像素或落点记录摘要 `pixelsSha256`、`landingSha256`。两项同模式必须同目标。A17 如实记录两种包。人工核对实际像素、落点、释放、独立路径与原件，不能仅凭摘要填写结果。
- 性能记录要有同负载预热、至少三轮、两组各至少 200 个样本、查询和恢复延迟及基线和候选实测。建议目标由复核者结合实际条件判断。真实 UI 长测须连续至少 28,800 秒、退出重开至少 50 次，检查单多路交替、资源趋势和遗留租约。
- `review.json` 的严格字段见 [device_records](../check_original_acceptance.py) 和[仅用于格式演示的模拟构造](../test_original_acceptance.py)。`schema=1`，`branch/productSha/testSha/checkoutSha` 绑定实际候选；`package/split` 分别含 `runId/attempt/headSha/workflow/jobs`，jobs 以脚本角色名为键，各含数字 `id` 和实际 `checkoutSha`。`delivery` 含 `runId/attempt/headSha/artifactId/artifactSha256/version/packages`，两份包各按 `setup/portable` 记 `bytes/sha256`。`reviewerId/deviceId` 使用各 16 位小写十六进制脱敏标识。此版按同一设备核对，`authorized`、`localExecution` 必须为真，`targetChannels` 至少 2，`limitations` 必须为空列表。`files` 逐一以 20 个现场 JSON 和隔离长测日志的文件名为键，保存原文件 `bytes/sha256`。`topics` 按 `TOPICS` 的六个键记录逐项结论，只有全部为 `approved` 才可进入既有严格预检。
