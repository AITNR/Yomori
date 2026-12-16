# RDP Wrapper 部署目录 ACL 修复计划书

## 现场证据

- 本机安装路径为 `C:\Program Files\Yomori\Yomori.exe`，版本 `2.6.4-dev.239+6f57a6c86ecc5327c642991c783eb440caeed6ab`。`TermService` 正在运行，服务账户为 `NT AUTHORITY\NetworkService`，`ServiceDll` 当前指向 `C:\Windows\System32\termsrv.dll`。本次只读核查时没有运行中的 Yomori 进程。
- `C:\Program Files\Yomori RDP Wrapper` 和其旧部署子目录 `20261212-193635-1348f96f` 都有受保护的 DACL，所有者均为 `BUILTIN\Administrators`。两个目录都显式授予 SYSTEM 和 Administrators 完全控制、NETWORK SERVICE 读取和执行，以及 `AITNR\AITNR` 完全控制。最后一条权限会触发写权限检查。现有证据无法确定该条权限由哪个操作写入。
- 本机日志 `C:\Program Files\Yomori\logs\2026-12-12(4).log` 中，21:02:20、21:02:53 和 21:03:20 的尝试都已通过 INI 校验，随后在启用随包组件时失败。其他尝试在 INI 校验阶段停止。本机 `termsrv.dll` 为 `10.0.26100.9949`，安装版内置 INI 中没有对应的精确版本段。ACL 修复验收时可使用之前已通过校验的兼容 INI 或补丁段。

## 根因和接入点

[RdpTransactionStore.TryHardenDirectory()](../winui3/src/Yomori.App/Services/RdpTransactionStore.cs#L654) 当前读取原 DACL，去掉继承的权限，再追加 SYSTEM 和 Administrators 权限。原有的个人账户显式授权仍留在目录上，随后被 `DirectoryIsRestricted()` 判为可写，因此 `RdpBundledWrapper.PrepareDirectory()` 报错。账户属于 Administrators 组时，仍可通过组 SID 获得管理员权限，单独的账户 SID 无需出现在部署目录 DACL 中。

## 实施方案

首次部署直接应用固定 ACL，以 Windows 的写入结果决定能否继续。部署流程省去 ACL 枚举和写后回读。

1. 在 [RdpBundledWrapper.PrepareDirectory()](../winui3/src/Yomori.App/Services/RdpBundledWrapper.cs#L369) 沿用 `AgentKeyStore.ApplyAcl()` 的写法，从新安全描述符构造完整 DACL。按固定 SID 设置受保护、可向子目录和文件继承的规则。SYSTEM 与 Administrators 为完全控制，NETWORK SERVICE 为读取和执行，所有者设为 Administrators。已有根目录先检查目录类型，再一次性写入安全描述符。新事务子目录使用同一安全描述符创建。Windows 成功应用权限后，再复制 `rdpwrap.dll` 和写入 INI。每次首次部署处理部署根目录和本次事务子目录，保留旧事务子目录和备份文件。
2. `Stage()` 在校验所复制的 DLL 哈希并写入 INI 后返回 DLL 路径。[RdpUnlockService.InstallBundledAsync()](../winui3/src/Yomori.App/Services/RdpUnlockService.cs#L758) 使用该路径继续首次启用流程。`Activate()` 在设置 `ServiceDll` 前仍核对服务原值和新部署 DLL 的哈希。远程桌面服务按已有确认步骤重启，随后验证监听和 DLL 加载状态。
3. 已部署组件的 INI 更新、恢复及清理继续沿用现有的目录类型及 ACL 校验。事务备份和下载工具目录继续使用 `RdpTransactionStore` 的现有 ACL 入口。

## 边界与异常处理

- 已有部署根目录统一应用固定权限，旧目录上的个人账户授权随描述符替换移除。每次启用使用新的事务 ID，若该事务子目录意外已存在则退出。
- 遇到重解析点或 Windows 拒绝写入安全描述符时，停止部署并记录对应路径和失败原因，退出点位于复制组件和更改远程桌面服务之前。保留现有事务回滚和 DLL 哈希检查。
- 读取已启用的部署时若发现目录权限被放宽，仍按现有流程报错。首次部署不会将旧目录里已存在的 DLL 或 INI 当成本次部署产物。

## 验证与验收

- 使用 GitHub Actions 在隔离的 Windows 临时目录回归四种情况。已有根目录包含个人 SID 的显式 `FullControl`、新建目录、已有合规目录均应成功。测试程序读回 ACL，核对三种成功场景只有预期 SID 和权限。重解析点或无法写入 ACL 的目录应在复制文件和改动服务前被拒绝。
- 构建成功后，安装新测试版并重新打开 Yomori。保留本机当前有问题的部署根目录，从原入口提交兼容 `10.0.26100.9949` 的 INI 或补丁段后重试。读回根目录和新事务子目录的 ACL，确认个人 SID 写入项已去除。确认 `TermService` 的实际 DLL 指向新部署目录、监听正常，再重新连接目标账户并确认登录完成。
