# PR #58 剩余 CI 修复与验收

沿用[前后端分离计划](yomori-frontend-backend-separation-plan.md)和[远程 Web 计划](yomori-remote-web-plan.md)已确定的权限与交付边界。基线为 f533cea6ce。只改 CI 与测试，保留实包校验、普通权限 Web 验证和后台退出保护。

## 失败原因和处理范围

1. [整包](https://github.com/AITNR/Yomori/actions/runs/53303365733)与[主 CI](https://github.com/AITNR/Yomori/actions/runs/53303370124)都在撤销回执的重复键用例中提前报缺失。让 [ReceiptChecks](../winui3/tests/OriginalUndoJourneyChecks/test_undo_journey.py) 模拟真实的规范化临时目录，再由原来的 [export](../winui3/tests/OriginalUndoJourneyChecks/evidence.py) 拒绝重复键和已有文件。保留路径、链接数与包身份校验。
2. [后端联调](https://github.com/AITNR/Yomori/actions/runs/53303365724/job/165073979145)的单次 Control 进程申请了绑定进程的桌面确认，另一个进程无法消费或撤回它。[check_backend.py](../winui3/tests/check_backend.py) 在桌面和画面两个用例中核对保护生效，限定在同一后台代次，等确认过期后正常退出。仅明确未生效的准入忙碌允许限时重试，其他错误立刻失败。普通收尾和恢复状态保持原有处理。
3. [Web 管道](https://github.com/AITNR/Yomori/actions/runs/53303365724/job/165073978899)在启动普通权限 Web 时被拒绝。在 [remote-web 检查](../.github/actions/remote-web-checks/action.yml) 中分开编译和运行，仅在 GitHub 托管 Windows 环境使用临时标准账户运行需要真实进程的观察、输入、身份和浏览器夹具。限制文件访问范围，结束时清理账户。启动失败或子进程失败须传递到作业，禁止跳过用例或以管理员权限重试。

## 验收

本地仅运行离线 Python 测试、PowerShell 与 YAML 解析、差异检查。核对忙碌超时、非准入错误、结果不明和正常结束，复测长短路径。用同一 PR 分支的新提交核对 Actions 的四项失败检查、下游候选包和回退判定。云端检查与真机验收分别记录。
