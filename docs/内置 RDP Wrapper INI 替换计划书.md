# 内置 RDP Wrapper INI 替换计划书

## 范围和替换来源

将 [随包配置](../winui3/third_party/rdpwrap/rdpwrap.ini) 替换为用户指定的 [社区版 rdpwrap.ini](https://raw.githubusercontent.com/sebaxakerhtc/rdpwrap.ini/master/rdpwrap.ini)。此方案将完整文件按字节纳入仓库，构建时从当前 Yomori 提交取文件。

已核对 `master` 指向 `314105a95bd2458c05863952414b9ba0661a7dc1`。分支链接与固定提交链接返回的文件均为 580,186 字节，SHA-256 均为 `E7FEE479D5F85390FE7AD3384ACD893C4401456D81C4AC99BEA7CB89E6D84002`。文件头为 `Updated=2026-11-16`，含 `[Main]` 和 `[PatchCodes]`，采用无 BOM 的 UTF-8 和 CRLF。当前随包文件的 `Updated` 为 `2018-10-10`，最高精确版本段为 `[10.0.17763.1]`。新文件含 `[10.0.26100.1]` 等版本段，实际兼容性以目标机的 `termsrv.dll` 版本、服务回读和登录为准。 [固定提交文件](https://raw.githubusercontent.com/sebaxakerhtc/rdpwrap.ini/314105a95bd2458c05863952414b9ba0661a7dc1/rdpwrap.ini)

## 接入点和数据流

1. 从指定地址取得完整文件，核对来源和 SHA-256 后写入 `winui3/third_party/rdpwrap/rdpwrap.ini`。沿用该目录 `.gitattributes` 的 `rdpwrap.ini -text`，保留 CRLF 和上游文件头。旧版原生解析器 `INI_FILE::CreateStringsMap()` 按 CRLF 划分行，字节核对覆盖这一要求。
2. [打包脚本](../winui3/tools/package_rdp_wrapper.py) 的 `package()` 已复制该文件并将其 SHA-256 写入 `manifest.json`。将 `ini_updated` 改为快照的日期，记录 INI 的上游仓库和提交。现有 `upstream_sha` 供 `RdpBundledWrapper.ReadPackage()` 读取，继续指向 DLL 源码的提交。同步更新 [组件来源说明](../winui3/third_party/rdpwrap/README.md)。社区配置仓库根目录未见独立许可证文件，在 [第三方组件清单](../winui3/third_party/components.json) 中将 DLL 的 Apache-2.0 条目标注到 DLL 文件，并在来源说明中记录 INI 的实际出处和许可核查结果。
3. [GitHub Actions 构建](../.github/workflows/build.yml) 将清单嵌入程序，由 [项目文件](../winui3/src/Yomori.App/Yomori.App.csproj) 将组件放入 `rdp-wrapper/`。`verify_package()` 对照清单核验文件哈希，`RdpBundledWrapper.ReadPackage()` 再用嵌入清单校验随包 INI。
4. `RdpUnlockService.AcquireBundledIniAsync()` 优先处理手动输入。常规路径依次检查本机已有 INI、随包 INI 和启用在线更新时取得的候选。已有匹配配置时继续使用该配置。升级 Yomori 后，随包文件在首次启用 RDP 解锁或现有配置需要修复时才可能被选用。修复已部署组件需要重启远程桌面服务，之后重新连接目标账户验收。

## 边界和异常处理

- 下载失败、返回内容缺失或哈希与所选提交不符时，保留当前仓库文件，先核对获取结果。若 `master` 在实施前前进，重新核对分支与固定提交的字节，并记录实际采用的提交、日期和哈希。
- 随包文件缺失或哈希不符时，现有包校验报错。当前系统和 x64 架构缺少精确版本段时，沿用已有的在线同步和手动补充入口。候选核验失败时，现有流程在写入服务配置前退出。

## 验证和验收

- 本地对比固定提交、工作区文件和 Git 暂存内容的 SHA-256，确认字节一致。核对 CRLF、`[Main]` 下的 `Updated`、`[PatchCodes]` 和一个新增的 x64 版本段。对打包脚本做语法解析，对说明及清单做差异检查。
- 获得相应授权后使用 GitHub Actions 构建。按运行 ID、`headSha` 和作业结果核对独立归档。从对应 `app-package` 检查绿色版和安装版的 `rdp-wrapper/rdpwrap.ini`，要求两份资源的 SHA-256 均与所选快照一致，且清单的日期、来源和哈希相符。
- 在获准的 Windows x64 测试机上，用实际 `termsrv.dll` 精确版本存在于新 INI 的系统验证首次启用。测试机没有匹配的本机 INI 时，日志应显示使用随包配置。服务回读应显示监听正常，随后实际连接并登录目标账户。已有匹配本机配置时，核对其 SHA-256 保持一致。
