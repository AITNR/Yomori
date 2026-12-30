# 设置页问号说明：缩短悬停等待

历史基线 `497a4e8`。现行行为见 [HelpTip](../winui3/src/Yomori.App/Views/Controls/HelpTip.xaml.cs) 和[回归用例](../winui3/tests/test_modular_help_tip.py)。以下为该阶段的实施与验收记录，不代表当前安装版本。

## 问题与范围

用户已确认说明能显示，问题是等待过长。`winui3/src/Yomori.App/Views/SettingsPage.xaml` 有 40 个 `ShowOnHover="True"` 的 `HelpTip`。其他 6 页的 16 个问号沿用点击详情，不改页面文案、系统设置、其他控件的提示或更新通道。

基线 `Views/Controls/HelpTip.xaml.cs` 的 `ShowOnHover` 注册系统 `ToolTipService`，`OnPointerEntered` 只改透明度。已核对安装版 `Microsoft.UI.Xaml.winmd`：`ToolTipService` 未公开单项显示延迟，`ToolTip` 有 `PlacementTarget` 和 `IsOpen`。未实测原弹出耗时，不将系统鼠标悬停参数视为实际耗时。

## 确认方案

- 仅在悬停模式下由控件自行管理预览。解除 `TriggerButton` 的默认提示，复用 `_tip` 和 `SyncText` 的标题、正文、换行与宽度，锚定当前按钮，不让系统延迟和手动计时同时打开提示。
- `OnPointerEntered` 对鼠标启动 UI 线程一次性计时，目标 **250 毫秒**，不随指针在同一按钮内微动反复重置。到期复核同一次进入、按钮仍加载可见、指针仍在、详情未打开、内容非空，再显示。仅调整预览速度，保留原鼠标点击、键盘与触屏详情语义和无障碍文本。
- `ClosePreview` 统一停表、使旧回调失效并关闭已显示的提示。移出、取消、切分类导致隐藏、卸载、模式切换、打开详情时均清理；重新挂载不重复注册。关闭悬停模式时恢复原点击 Flyout。显示失败按项目约定记录操作名，不记录文案。

## 验证和验收

- 本地检查 XAML、C# 语法及源码回归，覆盖计时、取消、旧回调失效和默认点击模式；不在本地编译。云端构建、推送和安装按授权执行。
- 真机：设置 → 常规 → 启动后自动运行旧版队列，静置约四分之一秒出现完整说明；快速扫过不弹，移开立即收起；连续跨问号、切换分类或切页不残留。长文换行正常，键盘与触屏可开详情；首页、通道页点击仍有效。以实际弹出观感确认，不以计时常量代替真机验收。

## 实施记录

- `HelpTip.xaml` 给原问号文字命名 `PreviewOwner`。仅在悬停模式下取消按钮的自动提示，将 `_tip` 注册到不接收指针命中的文字上，由 `OnPreviewTick` 手动打开，定位到 `TriggerButton`。关闭悬停模式时恢复默认提示和点击卡片。
- `HelpTip.xaml.cs` 按每次鼠标进入创建一次性 `DispatcherQueueTimer`，用计时器实例排除过期回调。`SettingsPage.ShowSection` 通过折叠父面板切换分类，因此仅在等待和预览期间监听按钮及祖先的 `Visibility`，由 `ClosePreview` 统一取消计时、移除监听并关闭提示。
- 新增 `winui3/tests/test_modular_help_tip.py` 5 项源码和 XAML 检查。完整模块化回归 445/445（含新增 5 项），脚本设置检查 19/19；Roslyn 仅解析改动的 1 个 C# 文件，0 个语法错误；21 个视图 XAML 均通过 XML 解析。
- 当时尚未推送、构建或安装；实际鼠标、键盘与触屏体验需单独确认，250 毫秒是计时目标，不是实测耗时。
