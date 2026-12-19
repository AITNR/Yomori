# MCP 受管脚本包验证

## 范围

让 yomori_script_package 只安装能够核对来源和 SHA-256 的受管发布包。继续使用现有 MCP 工具、仅在配置令牌后执行的访问检查、一次性预览确认、异步工作与受管目录。不从 MCP 参数接收 URL、摘要、包路径或命令，不执行脚本，不影响副会话。

## 数据流

1. ScriptPackageService.ReadRelease 从已登记仓库的 GitHub 发布元数据取资产名、该 tag 的下载 URL 与资产 SHA-256。目录模式允许精确使用该 tag 匹配发行文件。SRA 仅识别官方完整 ZIP，不匹配 Core/Lite/Setup。
2. YomoriMcpServer.Scripts 把受管来源、版本、URL 和摘要固定在预览确认里。GitHub 无 SHA-256 时明确拒绝自动安装。Mirror 酱保持在确认后才请求交付链接和摘要。
3. ScriptPackageTransfer 下载时校验摘要。下载是否走 Mirror 酱不由“有摘要”推断。暂存层重复核验实际文件，错误不解包、不落正式目录。GitHub 保留原资产名，只有镜像无文件名才按文件头识别。用户可见结果不包含外部鉴权信息或落盘路径。
4. 测试仅从进程内部注入新的根目录和下载后端，不在 MCP schema 或产品配置开放。

## 验收

- RunnerMemoryChecks 检查无摘要、确认后资产变化、校验不一致、取消、旧包更新、错误归属和重复安装。
- Windows 编译主控。独立 MCP HTTP 服务验证官方 SRA v2.28.1 固定 SHA-256：预览不写盘 → 确认 → 安装回执 → 目录入口读回；坏摘要无安装；不执行产生的 EXE。
- 若使用本机已校验的官方缓存代替网络传输，明确区分在线下载与离线验收，不改变正在运行的主控或配置。
