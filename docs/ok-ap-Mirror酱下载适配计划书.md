# OK-AzurPromilia Mirror 酱下载适配计划书

## 现状与范围

Mirror 酱资源 ID 为 `OK-AzurPromilia`。稳定渠道不带平台参数时返回 `v0.10.3`，带 `os=win&arch=x64` 时返回 `8001`。该版本的上游工作流上传 `ok-ap-win32-China-setup-*.exe`。上游 GitHub Releases 同时提供 China、Global 的安装版和便携版。[Mirror 酱项目](https://mirrorchyan.com/zh/projects?rid=OK-AzurPromilia) · [上游上传工作流](https://github.com/longer-sausage/ok-ap/blob/v0.10.3/.github/workflows/mirrorchyan_release.yml) · [发行资产](https://github.com/longer-sausage/ok-ap/releases/tag/v0.10.3)

Yomori 当前源码和已发布的适配包 v5 都没有填写 ok-ap 的 `mirrorChyanRid`。本次通过数据热更新打开现有的「通过 Mirror 酱」入口。Mirror 酱用于下载国服安装版。需要国际服或便携版时，到上游发布页选择相应的包。

## 接入与数据流

1. 在 [`script-adaptations/projects/okap.json`](../script-adaptations/projects/okap.json) 填写 `"mirrorChyanRid": "OK-AzurPromilia"`。更新 `manualHint`，明确 Mirror 酱提供国服安装版，便携版从上游选择地区并绑定 `ok-ap.cmd`。保留已有启动文件名和任务参数。上游发布页需要用户挑选区服和包型，沿用当前链接，不登记会隐式选择其中一款的 GitHub 资产模式。
2. 复用 [`TasksPage.ScriptCatalog.cs`](../winui3/src/Yomori.App/Views/TasksPage.ScriptCatalog.cs) 的 `RefreshScriptSummary` 和 `TransferScriptAsync`。本机任务显示「通过 Mirror 酱」复选框，沿用共用设置、默认关闭和自动保存。勾选才查询镜像。远端任务继续打开上游页面供用户选包。
3. 复用 [`MirrorChyanUpdate.QueryScriptAsync`](../winui3/src/Yomori.App/Services/MirrorChyanUpdate.cs) 的稳定渠道查询，收到 `8001` 后使用无平台参数重查，获取下载地址时沿用命中的平台参数。地址使用 HTTPS，下载仍走现有的 CDK、完整包和 SHA-256 验证。沿用 [`ScriptPackageService.MirrorPackageName`](../winui3/src/Yomori.App/Services/ScriptPackageService.cs) 的文件头识别和现有 EXE 保存流程。
4. 在 [适配提交指南](../script-adaptations/README.md) 记录 `mirrorChyanRid` 的填写方式。社区提交时列明 Mirror 酱实际提供的区服和包型，并附上游发布依据。

## 边界与异常处理

- 当前下载器保存 EXE 并提示用户手动运行。绑定 `ok-ap.cmd` 或 `ok-ap.exe` 的任务仍引用原路径，也保留原有参数。对已绑定便携版的任务使用镜像下载时，拿到的仍是国服安装包。便携版升级需从上游选同区服的便携包。
- 缺少 CDK、镜像未返回完整包、校验失败时，沿用当前的上游查询与手动下载页提示。版本检查后交付版本变化时沿用当前校验失败路径。取消下载遵循已有的清理流程。
- 本次沿用签名适配包现有字段。客户端需支持脚本适配热更新。绑定便携版 `.cmd` 继续要求已有多格式入口与进程跟踪修复，通道执行使用支持该功能的代理。

## 验证与验收

- 本地用 [`build.py`](../script-adaptations/build.py) 校验生成结果，确认 `okap` 的资源 ID、双启动入口和图标通过检查。再次查询 Mirror 酱公共元数据，确认稳定版和平台回退行为。需要编译的客户端解码检查交给 [GitHub Actions](../.github/workflows/ci.yml)。
- 使用支持热更新的客户端验证「添加脚本」中的 OK-AzurPromilia。更新适配后，本机任务出现「通过 Mirror 酱」，未勾选时跳转上游。勾选且有有效 CDK 时保存可校验的国服安装 EXE。分别核对缺少 CDK、校验失败，以及已绑定 `ok-ap.cmd` 时路径保留的行为。
- 适配包经授权发布后，回读签名载荷的修订号、资源 ID 和说明。用户在「添加脚本」检查适配更新后即可看到下载方式，验证时可先保存安装包，再决定是否手动安装。
