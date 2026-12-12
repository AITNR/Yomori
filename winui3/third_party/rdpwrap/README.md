# RDP Wrapper Library

来源为 `stascorp/rdpwrap` 的 `a5c64a43319e4e375b391ad42c41504bcb349b4a`。DLL 源文件及导出定义来自 `src-x86-x64-Fusix/`，INI 来自 `res/rdpwrap.ini`。许可证为上游 Apache-2.0。`stdafx.h` 调整了 Windows SDK 头文件的结构体对齐，`Export.def` 更新了模块名以匹配实际 DLL。其余引入文件保留上游原始字节。 [上游源码](https://github.com/stascorp/rdpwrap/tree/a5c64a43319e4e375b391ad42c41504bcb349b4a/src-x86-x64-Fusix) · [上游许可证](https://github.com/stascorp/rdpwrap/blob/a5c64a43319e4e375b391ad42c41504bcb349b4a/LICENSE)

Yomori 的 GitHub Actions 构建 x64 DLL，检查 PE 架构和依赖，并把组件及哈希放入安装版、绿色版的 `rdp-wrapper/`。随包的上游 INI 日期为 `2018-10-10`。当它和本机配置均缺少当前系统构建时，Yomori 可按需同步 INI 或接受用户提供的配置。 [源码集成计划书](../../../docs/RDP%20Wrapper%20源码集成计划书.md)
