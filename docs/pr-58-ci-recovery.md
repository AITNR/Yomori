# PR #58 剩余 CI 修复与验收

沿用[前后端分离计划](yomori-frontend-backend-separation-plan.md)和[远程 Web 计划](yomori-remote-web-plan.md)已确定的权限与交付边界。首轮基线为 f533cea6ce。首轮只改 CI 与测试，保留实包校验、普通权限 Web 验证和后台退出保护。

## 失败原因和处理范围

1. [整包](https://github.com/AITNR/Yomori/actions/runs/53303365733)与[主 CI](https://github.com/AITNR/Yomori/actions/runs/53303370124)都在撤销回执的重复键用例中提前报缺失。让 [ReceiptChecks](../winui3/tests/OriginalUndoJourneyChecks/test_undo_journey.py) 模拟真实的规范化临时目录，再由原来的 [export](../winui3/tests/OriginalUndoJourneyChecks/evidence.py) 拒绝重复键和已有文件。保留路径、链接数与包身份校验。
2. [后端联调](https://github.com/AITNR/Yomori/actions/runs/53303365724/job/165073979145)的单次 Control 进程申请了绑定进程的桌面确认，另一个进程无法消费或撤回它。[check_backend.py](../winui3/tests/check_backend.py) 在桌面和画面两个用例中核对保护生效，限定在同一后台代次，等确认过期后正常退出。仅明确未生效的准入忙碌允许限时重试，其他错误立刻失败。普通收尾和恢复状态保持原有处理。
3. [Web 管道](https://github.com/AITNR/Yomori/actions/runs/53303365724/job/165073978899)在启动普通权限 Web 时被拒绝。在 [remote-web 检查](../.github/actions/remote-web-checks/action.yml) 中分开编译和运行，仅在 GitHub 托管 Windows 环境使用临时标准账户运行需要真实进程的观察、输入、身份和浏览器夹具。限制文件访问范围，结束时清理账户。启动失败或子进程失败须传递到作业，禁止跳过用例或以管理员权限重试。

## 第二轮排查和修复计划

提交 7e8d6386 的 [Web 作业](https://github.com/AITNR/Yomori/actions/runs/53308453103/job/165089963259)已完成观察、身份、输入和双端浏览器检查。[后端作业](https://github.com/AITNR/Yomori/actions/runs/53308453103/job/165089963258)通过两处桌面确认收尾，在混合批次检查中把本机任务停止通知当成了提前发出的批次通知。导入用例使用另一份工作区，在启动批次前用 set_task_notifications 分别关闭本机、远程任务通知，核对通道关闭和批次开启。继续要求中途无通知、最后恰好一条同批次的「批次已停止」。保留其他用例的独立通知覆盖。

### 代理地址保存与回滚

[桌面打包](https://github.com/AITNR/Yomori/actions/runs/53308453143/job/165090124773)越过撤销回执检查，在 HostProxyJournalChecks 的四组中仅 SealedEnvelope 成功。另三组都在同一处替换文件失败。现有实现先打开旧配置防止外部改动，又要原子替换同一路径。Windows 将这次替换也视为删除旧名称，本机 NTFS 临时文件复现了共享冲突 32。

1. 在 [ProxySettingsJournal](../winui3/src/Yomori.Infrastructure.Windows/ProxySettingsJournal.cs) 中给配置替换限定一个短生命周期的 Windows 文件事务。用 CreateFileTransactedW 在同一事务中打开暂存源和原目标。源仍只共享读，目标仅在事务内部允许替换所需的删除共享。事务外的并发写入、删除、移走和覆盖都必须失败。标记、回执、隔离归档和其他普通打开保持原路径。
2. 在 [PublishProxy](../winui3/src/Yomori.Infrastructure.Windows/WorkspaceConfiguration.Proxy.cs) 和 [ResolveProxy](../winui3/src/Yomori.Infrastructure.Windows/WorkspaceConfiguration.ProxyRecovery.cs) 中保留设置锁、现有身份与摘要复核、原凭据核对和来源限制。用两端已核实的句柄执行原有重命名，完成后才提交文件事务。重新打开并核对落盘结果后，继续原保存或恢复流程。不改变配置格式、批准条件和凭据读写顺序。
3. 事务创建、打开、重命名或提交失败时停止，未提交的操作回滚。仍按已有证据核对结果，保留无法确认的记录。文件事务仅适用于支持该功能的本地 NTFS 卷。Windows 已不推荐新应用依赖 TxF，不能假设所有磁盘或未来 Windows 版本都支持。不得回退到先释放目标、再凭文件名覆盖的方案。
4. [HostProxyJournalChecks](../winui3/tests/HostProxyJournalChecks/Program.cs) 保留四组现有断言，增加未提交撤回和外部移走、覆盖拒绝用例。只操作临时文件和凭据替身。记录错误类别及数字错误码，不输出路径、配置内容或凭据。要求同一 Windows Actions 运行中全部通过。

本机仅用 Python 调用系统文件 API，在新建的临时目录内验证了原始共享冲突、事务持有期间另一个进程无法写入或删除两端文件、未提交撤回以及提交后的文件身份。该实验没有运行 Yomori 或访问实际配置。真实 C# 调用和托管运行器磁盘支持情况须由云端核对。

### 运行器验证与接入

提交 94e72405 的[桌面打包](https://github.com/AITNR/Yomori/actions/runs/53311997778/job/165101182228)与[主 CI](https://github.com/AITNR/Yomori/actions/runs/53312003308/job/165102111455)均通过 TransactionSupport 和 SealedEnvelope。其他三组仍在旧的 Rename 路径失败，说明两个运行器均可使用文件事务，但尚未覆盖实际保存和恢复。

将已验证的 [ProxyFileReplacement](../winui3/src/Yomori.Infrastructure.Windows/ProxyFileReplacement.cs) 移入 Windows 基础设施层，沙箱直接链接这一份实现。保存和回滚在同一文件事务里核对两端身份及内容，重命名后提交，关闭事务再重新打开目标。回滚还要求重新打开的文件与还原用暂存文件身份一致，才允许继续清理标记。目标被独占时，测试要求先释放已打开的源文件，两个文件的身份和内容都不能改变。

本轮 135 项离线检查通过，沙箱项目列出的 12 个 C# 文件通过语法解析。云端须在同一提交上复核五组 Windows 实测、后端联调、两处打包及候选包验收。冷回退报告须单独核实，缺少兼容祖先时不能记作回退通过。

### Web 窗口并发复核

提交 e6a41dc5 的 [remote-web](https://github.com/AITNR/Yomori/actions/runs/53314740530/job/165109635353) 通过普通账户管道联调，在 [BridgeAsync](../winui3/tests/WebObservationHostChecks/PipeChecks.cs) 的六路并发检查失败。旧断言无法区分空结果和身份变化。[Inspect](../winui3/src/Yomori.WebBridge/LocalObservationHost.cs) 持锁同步等待管道异步回执，六个阻塞调用与回执竞争同一线程池。日志没有证明窗口实际改变，也没有记录是否超时。

仅调整测试的调度和错误分类。六个调用各用独立线程，在同一道屏障汇合后请求原窗口。屏障等待有上限，仍受整组取消信号约束。六次均须返回非空、原身份且未撤销的结果。保留生产的一秒复核时限、真实管道、主动失效、跨通道拒绝和旧代次释放检查。必须由 Actions 完成 Host 和 Bridge 进程联调及后续浏览器测试。

### 浏览器输入联调保活帧

提交 a305d0b1 的[整包桌面作业](https://github.com/AITNR/Yomori/actions/runs/53315794399/job/165113276993)在 Web 输入浏览器联调的 `clean` 首次拒绝步骤失败；同一提交的[前后端联调](https://github.com/AITNR/Yomori/actions/runs/53315794648)通过。日志显示拒绝回执和停止回执均已收到，但页面仍显示默认停止提示。夹具只在显式步骤呈现合成帧，桌面审批往返超过 350 ms 时，[前端输入会话](../web/remote-client/src/observation/input.ts)的帧过期计时会先发送停止并把阶段置为停止中，随后到达的拒绝消息不再写入拒绝提示。生产页面帧流持续呈现，无需放宽这项安全检查。

在 [mount.mjs](../winui3/tests/WebInputBrowserChecks/mount.mjs) 增加仅供夹具使用的定时呈现，使用独立的保活时间戳，并在 [check_browser.py](../winui3/tests/WebInputBrowserChecks/check_browser.py) 中于输入申请发出后、等待审批期间开启，在拒绝消息送入后或批准注入前停止。保活时间戳的浏览器回执只在本地丢弃，不发送给服务端。保留拒绝提示、批准后新帧、过期停止和物理坐标等原有断言，验收须看到两个浏览器场景通过。

### 后端联调时限

[94e72405 后端作业](https://github.com/AITNR/Yomori/actions/runs/53311997549/job/165101047412) 在 14:40:20 UTC 启动，14:56:59 通过混合批次通知，14:59:18 通过第三种代理监测，14:59:20 达到作业的 19 分钟上限。此时尚未执行完缺失窗口、代理掉线、重启、分页与归档。将 [backend 作业](../.github/workflows/verify-host-split.yml) 上限调整到 30 分钟，保留实际计时、各步超时和失败条件。验收须看到慢客户端跨重启检查与两份归档完成。

## 验收

本地仅运行离线 Python 测试、PowerShell 与 YAML 解析、差异检查。核对忙碌超时、非准入错误、结果不明和正常结束，复测长短路径。用同一 PR 分支的新提交核对 Actions 的四项失败检查、下游候选包和回退判定。云端检查与真机验收分别记录。

### Windows 观察夹具临时目录清理

[CI #599](https://github.com/AITNR/Yomori/actions/runs/53319408365/job/165126546423) 在 WebObservationHostChecks 的最终目录删除报告 0x80070005；日志不能确定是否同时存在更早的失败。只处理本测试新复制文件的只读位，等待已退出子进程的文件占用短暂释放后限次重试删除。清理仍失败时不得单独报通过；若主体也失败，保留首错并附清理错误类别。不改生产文件、权限、超时或测试断言。
