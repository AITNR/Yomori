# Yomori CI：Rust 会话代理复用验证

范围：在已有单次 WinUI 发布试验分支上验证；不合入 main、不改 NuGet、不跳过测试、不另发版本。已获本轮开始授权。所有编译在 GitHub Actions 的 Windows runner 执行。

## 接入

- `.github/workflows/build.yml` 继续执行所有 Rust 测试及其他 WinUI、FreeRDP ABI、安装覆盖升级和便携包校验。只在 Rust **release** 编译位置尝试复用两个文件：未签名的 EXE 和旁置 PDB。既有路径、PE/大小与 PDB 配对门继续执行；安装/便携版包内仍使用原路径和同样的检查。
- `winui3/tools/Prepare-RustAgentCache.ps1` 签印整个已跟踪 Rust 工程（源码、Cargo.toml、Cargo.lock、.cargo 配置、以后添加的 build.rs）、可能影响 Cargo 的根/祖先配置、工作流与校验工具；同时记录完整 rustc/cargo 版本、目标 x64 MSVC/Release、runner 镜像、已装 Windows SDK/VC 工具集及候选链接器哈希和干净环境条件。无法证明输入或发现不支持的外部路径/工作环境时，关闭缓存但执行正常编译，不放宽产物验收。
- 缓存限定维护者的 main push 或同仓指定的隔离测试分支 push，其他触发包括 PR、手动正式发布不读写二进制缓存。完整键包含 ref、输入 fingerprint、缓存 schema，无前缀回退。只在后续全部检查和上传成功后写入。恢复时校验 manifest、两个文件字节哈希、Windows PE 头和 EXE/PDB 标识。缓存污染/损坏只触发完整重编，不删除其他缓存；从不缓存密钥、token、签名素材、Cargo home、完整 target 或最终安装包。
- 若同键不存在，正常用 `cargo build --locked --release`。缓存未达到提速或可信性要求就弃用，不借成功构建掩盖未验证项。

## 验收

1. 新键冷构建，查看缓存恢复未命中和 release 编译、产物检查、上传后缓存保存，计量全部相关步骤。
2. 在同一隔离分支只加 WinUI 源码/界面非行为标记，确认缓存源码指纹不变、EXE/PDB 逐项恢复并重验、Rust release 不执行；统计准备/下载/校验的全部耗时。
3. 同一分支只加 Rust 源码非行为标记，确认键变且重新编译，即使行为没变也不能错误命中。
4. 分别记录两个包是否成功、EXE/PDB 校验结论、底层 Rust 单元测试仍在，以及冷写入额外时间。三组均不跑真实脚本或连接 RDP；最终只交补丁与结果，不自动合入 main。
