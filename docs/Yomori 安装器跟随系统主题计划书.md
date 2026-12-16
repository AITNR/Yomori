# Yomori 安装器跟随系统主题计划书

## 改动范围

让 Yomori 安装向导和卸载向导在启动时，根据 Windows 的应用主题选择浅色或深色。主题由 Inno Setup 原生读取。用户在向导打开期间切换 Windows 主题后，重新打开向导即可应用新主题。

## 接入点与行为

1. 将 [`installer.iss` 的 `[Setup]` → `WizardStyle`](../winui3/tools/installer.iss#L104) 从 `modern` 改为 `modern dynamic`。沿用现代向导布局。此项由 Inno Setup 编译进安装包，无需添加 Pascal Script 事件或应用设置。
2. [`build.yml`](../.github/workflows/build.yml#L573) 已锁定 Inno Setup 6.7.3。编译器根据 `dynamic` 打包两种外观，向导在启动时读取 Windows 应用颜色模式。高对比度主题和 `/NOSTYLE` 沿用 Inno 的原生样式处理。 [Inno Setup 样式文档](https://jrsoftware.org/is6help/topic_setup_wizardstyle.htm)
3. 在 [`winui3/CHANGELOG.md` 的「通知与版本更新」](../winui3/CHANGELOG.md#L47) 记录安装与卸载向导跟随 Windows 主题。

## 验证与验收

- 本地核对安装脚本和更新日志的差异。提交并推送后，由 GitHub Actions 编译安装 EXE，核对同一次运行的 `headSha` 和 `app-package`，并通过现有覆盖安装验证。
- 在隔离的 Windows 环境，打开「设置 → 个性化 → 颜色」，将应用模式分别设置为浅色、深色。每次切换后重新打开同一个安装 EXE，检查向导主体、文字、按钮和目录输入框是否采用对应主题。完成一次安装后，用该安装生成的卸载程序重复检查浅色和深色，看到界面即可取消。
- 验收以同一份安装包在两种 Windows 应用主题下都能正确显示为准。记录测试系统版本和安装包来源。
