# 多画面：浅色布局菜单与三路分隔线修复计划

状态：已实施并通过本地静态检查，待云端构建与实机验证。源码基线：`main` / `c00e102`。

## 范围与现状

只改 `winui3/src/Yomori.App/Views/RdpMultiViewPage.xaml` 及其 `.xaml.cs`。不改全局主题、布局配置、通道顺序、远程连接或画面渲染。

- `InitializeLayoutPicker()`（代码 399–498 行）动态生成 `Flyout`。面板背景固定为 `#D9242428`，边框固定为 `#FF3A3A42`，标题和说明却在创建时从应用资源取色。浅色主题下深字叠在深底上，切换主题也可能沿用旧画刷。
- `LayoutSurfaces()` 用本页 `displayIds.Count` 调用 `PlaceCell()`。自动、自由模式三路时左格跨两行，右格上下排列。XAML 中的 `HorizontalSplitter` 却从物理列 0 跨 3 列，`UpdateSplitterVisibility()` 仅根据通道总数和模式显隐，不改跨度。线条和 12 DIP 高的拖动区都覆盖左格。
- 三路 `SurfaceLayoutGrid` 分支让第 0 格跨左列两行，又把第 2 格放进左下，造成重叠。`SurfaceLayoutMain` 则是独立模式，右栏固定等分，已有逻辑不显示横向分隔条。

## 实施方案

### 1. 布局下拉菜单

- 合入时沿用远端 PR #43 的菜单修复。页面 `Page.Resources` 中的 `LayoutPickerFlyoutPresenterStyle` 使用 `YomoriSurface2Brush` 和 `YomoriSemanticBorderBrush`，标题、说明与勾选图标也通过主题资源取色。保留 `InitializeLayoutPicker()` 和 `RefreshLayoutPicker()` 的选中与禁用行为。此次提交只补三路排布和分隔条修复。

### 2. 让分隔条只占用实际分界

- `PlaceCell()` 的三路均等网格复用现有三路排布，避免左下重叠。非主画面模式统一为左侧跨两行、右上和右下各一格；保留两路专用模式在非两路时回退自动的行为。
- `LayoutSurfaces()` 在分页、排序后重建 `_slotCells`。`UpdateSplitterVisibility()` 直接读取 `_slotCells.Count` 和当前有效模式，避免翻页或动画后回退到总通道数。
- 三路左大右二时对整个 `HorizontalSplitter` 设置 `Grid.Column=2`、`Grid.ColumnSpan=1`，让线、拖动手柄、比例气泡和命中区一起留在右列。其他布局显式恢复 `0/3`，按原规则显隐。保留竖向分隔条、比例记忆、双击均分、键盘调整和换主动画期间的隐藏逻辑。不用遮罩盖线，也不改左格尺寸。

## 验证与验收

| 场景 | 通过条件 |
| --- | --- |
| 浅色、深色及不重启切换后重开菜单 | 标题、说明、底部提示和勾选清晰；悬停、选中、禁用可区分，选项可用性和选中结果不变。 |
| 三路自动、自由、均等网格 | 左格完整无遮挡，右侧两格不重叠；左格中线无横线、无调整光标、不截获鼠标操作；右侧可拖动、双击复位及键盘调整。 |
| 三路切四路再切回、两路上下或左右分栏、单路及空页 | 四路和上下分栏横条恢复全宽，左右分栏仅有竖条，单路与空页无分隔条。 |
| 主画面 + 小画面、窄窗切换、翻页至仅剩三路 | 主画面模式不新增横条；按实际生效布局及本页格数显示，换主动画结束后不残留错误分隔线。 |

本地仅做 XAML 解析、源码分支核对和 `git diff --check`。编译仅走 GitHub Actions，需提交或推送时另行取得授权。使用对应构建在 Windows 上核验上述视觉和交互结果，未实测项单列说明。
