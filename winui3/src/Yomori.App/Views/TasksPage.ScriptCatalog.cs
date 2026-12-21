using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Views;

public sealed record ScriptCatalogBadge(string Label, string Description, Brush Color);

public sealed record ScriptCatalogItem(LaunchProject Project, string Metadata, ScriptCatalogBadge[] Badges)
{
    public string Name => Project.Name;
    public string Compatibility { get; } = string.Join(" · ", Badges.Select(badge => badge.Description));
    public string AccessibleName => $"{Name}，{Metadata}，{Compatibility}";
    public string SearchText => $"{Name} {Project.Id} {Metadata} {Compatibility} {string.Join(" ", Project.Entries)}";
}

public sealed partial class TasksPage
{
    private bool _scriptCatalogOpen;
    private TaskConfig? _scriptFolderTask;
    private CancellationTokenSource? _scriptTransfer;
    private TaskConfig? _scriptTransferTask;
    private string _scriptTransferStatus = string.Empty;
    private double _scriptTransferPercent;

    private static LaunchProject? FindScriptProject(TaskConfig? task, LaunchPresetLibrary? library = null) =>
        task is { IsScriptTask: true, ScriptProjectId: { } id }
        ? (library ?? LaunchPresetStore.Library).Projects.FirstOrDefault(project => project.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
        : null;

    private static string FrameworkName(LaunchPresetLibrary library, LaunchProject project) => project.Frontend switch
    {
        "oks" => "ok-script",
        "mfaa" or "mxu" or "picli" or "mfw" => "MaaFramework · " +
            LaunchPresetResolver.FindFrontend(library, project.Frontend)?.Name,
        _ when project.Id is "maaend" or "man" => "MaaFramework",
        _ => "独立项目",
    };

    private static MasListing[] MergeMasListings(IEnumerable<MasListing> preferred, IEnumerable<MasListing> fallback)
    {
        var result = new List<MasListing>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in preferred.Concat(fallback))
        {
            if (seen.Add(item.Package)) result.Add(item);
        }
        return result
            .OrderBy(item => item.Category switch { "脚本" => 0, "模拟器" => 1, "服务" => 2, _ => 3 })
            .ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    private static ScriptCatalogBadge[] ScriptCompatibilityBadges(LaunchPresetLibrary library, LaunchProject project, bool remote,
        Brush success, Brush warning, Brush danger)
    {
        var resolution = LaunchPresetResolver.ForProject(library, project, scriptPath: null);
        var log = project.Log ?? resolution.Frontend?.Log;
        var hasLaunchPreset = project.Commands.Count > 0 || resolution.Frontend?.Commands.Count > 0;
        var hasAutoDownload = !remote && (project.MirrorChyanRid.Length > 0 || ScriptPackageService.GetSource(project) is not null);
        var logBadge = log switch
        {
            not { Enabled: true, Dirs.Count: > 0 } => new ScriptCatalogBadge("日志", "日志未适配", danger),
            _ when ExternalLogAdapterRegistry.Select(new ExternalLogAdapterHint { PresetId = project.Id + ":" }) is not null =>
                new ScriptCatalogBadge("日志", "日志深度适配", success),
            _ when project.LogRules.Count > 0 => new ScriptCatalogBadge("日志", "日志展示已适配", success),
            _ => new ScriptCatalogBadge("日志", "日志基础适配", warning),
        };

        return new[]
        {
            new ScriptCatalogBadge("启动", hasLaunchPreset ? "启动参数已适配" : "启动参数需手动配置",
                hasLaunchPreset ? success : warning),
            logBadge,
            new ScriptCatalogBadge("下载", hasAutoDownload ? "支持在程序内下载" : "从项目页面下载",
                hasAutoDownload ? success : warning),
        };
    }

    private bool IsMasHostTarget(TaskConfig? task = null)
    {
        task ??= _settingsTask;
        return task is not null && _isPageLoaded && VM.CanEdit && !HasMasDraft
            && _settingsGroup == "host"
            && ReferenceEquals(_settingsTask, task)
            && ReferenceEquals(EditorTask, task)
            && IsSettingsTarget(task)
            && task.MasPlugin is not null;
    }

    private async void OnAddScriptTaskClick(object sender, RoutedEventArgs e) =>
        await ShowScriptCatalogAsync(managementTask: null);

    private async void OnManageMasComponents(object sender, RoutedEventArgs e)
    {
        if (_scriptCatalogOpen || _settingsTask is not { } task || !IsMasHostTarget(task)) return;
        await ShowScriptCatalogAsync(task);
    }

    private async void OnChangeMasProgram(object sender, RoutedEventArgs e)
    {
        if (_scriptCatalogOpen || App.MainWindow is not { } window
            || _settingsTask is not { } task || !IsMasHostTarget(task)) return;

        var pluginName = task.MasPlugin!;
        var originalPath = task.ScriptPath;
        var originalProfile = task.MasProfileJson;
        var channelId = task.ChannelId;
        var remote = ScriptRunsOnRemoteHost(task);
        var component = (!remote ? MasComponents.GetDisplayStatus(pluginName)?.Installed : null)
            ?? MasComponents.FindTarget(pluginName);
        if (component is null)
        {
            await DialogHelper.ShowMessageAsync("无法更换 MAS 程序",
                "当前 Yomori 构建未内置该插件的受信清单，无法校验所选程序。");
            return;
        }
        if (component.ScriptType.Length == 0)
        {
            await DialogHelper.ShowMessageAsync("无法更换 MAS 程序", "当前插件未声明可执行脚本入口。");
            return;
        }

        bool StillSameTarget() =>
            IsMasHostTarget(task)
            && string.Equals(task.MasPlugin, pluginName, StringComparison.Ordinal)
            && task.ChannelId == channelId
            && task.ScriptPath == originalPath
            && string.Equals(task.MasProfileJson, originalProfile, StringComparison.Ordinal)
            && remote == ScriptRunsOnRemoteHost(task);

        var correlation = NewEditId();
        try
        {
            var path = await PickMasProgramPathAsync(window, component, task.ScriptPath, remote,
                "无法更换 MAS 程序", StillSameTarget);
            if (!await DialogHelper.ToUiThreadAsync(window) || path is null || !StillSameTarget()) return;

            string? updatedProfileJson = null;
            try
            {
                var schema = MasProfile.NormalizeSchema(component.ScriptType, component.Editor);
                var existingJson = task.ReadMasProfileJson();
                if (existingJson is null && originalProfile is not null)
                    throw new InvalidDataException("现有加密配置无法读取。");
                if (existingJson is not null)
                {
                    var profile = MasProfile.Parse(existingJson, component.ScriptType, schema);
                    var before = profile.ToJson();
                    var root = MasProfile.ScriptValueFromScriptPath(path, schema);
                    if (root is null) throw new InvalidDataException("无法从所选程序路径生成脚本根目录。");
                    profile.SetScriptRootPath(root);
                    var after = profile.ToJson();
                    if (originalProfile is null || !string.Equals(after, before, StringComparison.Ordinal))
                        updatedProfileJson = MasProfile.ValidateJson(after);
                }
            }
            catch (Exception error)
            {
                FailureLog.Write("mas.program.profile", error, correlation);
                await DialogHelper.ShowMessageAsync("无法更换 MAS 程序",
                    "现有 MAS 配置无法解密或格式无效，原程序路径和配置保持不变。");
                return;
            }

            if (!StillSameTarget()) return;
            var previousPath = task.ScriptPath;
            var previousProfile = task.MasProfileJson;
            if (!ApplyEditorChange("mas-program", correlation, () =>
                {
                    task.ScriptPath = path;
                    if (updatedProfileJson is not null) task.SetMasProfileJson(updatedProfileJson);
                }, () =>
                {
                    task.ScriptPath = previousPath;
                    task.MasProfileJson = previousProfile;
                }))
            {
                if (_isPageLoaded && ReferenceEquals(EditorTask, task)) RefreshScriptSummary(task);
                ShowEditFailure("未能更换 MAS 托管程序，已还原原配置", correlation);
                return;
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("mas.program.change", error, correlation);
            if (await DialogHelper.ToUiThreadAsync(window) && _isPageLoaded)
                ShowEditFailure("未能更换 MAS 托管程序", correlation);
            return;
        }
        if (_isPageLoaded && ReferenceEquals(EditorTask, task)) RefreshScriptSummary(task);
    }

    private async Task ShowScriptCatalogAsync(TaskConfig? managementTask)
    {
        if (_scriptCatalogOpen || !_isPageLoaded || !VM.CanEdit || App.MainWindow is not { } window) return;
        ChannelScope? scope = null;
        if (managementTask is not null)
        {
            if (!IsMasHostTarget(managementTask)) return;
        }
        else if (LibraryOwner is null)
        {
            if (VM.SelectedScope is not { CanAddTask: true } selectedScope) return;
            scope = selectedScope;
        }

        // 新建任务时编辑器仍可能折叠，弹窗使用可见宿主而不是编辑器的 XamlRoot。
        var dialogRoot = (LibraryOwner is { } owner ? owner.XamlRoot : XamlRoot) ?? window.Content?.XamlRoot;
        if (dialogRoot is null)
        {
            FailureLog.Write("script-catalog.no-xaml-root", level: FailureLog.Level.Warning);
            return;
        }

        var viewport = dialogRoot.Size;
        var channelId = LibraryOwner is not null ? LibraryEnvironment : managementTask?.ChannelId ?? scope!.Id;
        var remote = ScriptRunsOnRemoteHost(channelId);
        var mainSession = IsControllerMainMasSession(channelId);
        var theme = Application.Current.Resources;
        var success = (Brush)theme["YomoriSuccessBrush"];
        var warning = (Brush)theme["YomoriWarningBrush"];
        var danger = (Brush)theme["YomoriDangerSemanticBrush"];
        var library = LaunchPresetStore.Library;
        ScriptCatalogItem[] BuildCatalog(LaunchPresetLibrary snapshot) => snapshot.Projects.OrderBy(project => project.Game)
            .ThenBy(project => project.Name)
            .Select(project => new ScriptCatalogItem(project, $"{project.Game} · {FrameworkName(snapshot, project)}",
                ScriptCompatibilityBadges(snapshot, project, remote, success, warning, danger))).ToArray();

        var catalog = BuildCatalog(library);
        var searchPlaceholder = managementTask is not null ? "搜索插件或包名" : "搜索游戏、脚本或框架";
        var search = new TextBox { PlaceholderText = searchPlaceholder };
        AutomationProperties.SetName(search, searchPlaceholder);
        var updateAdaptation = new Button
        {
            Content = "更新适配",
            IsEnabled = ScriptAdaptationUpdates.IsConfigured,
            Visibility = managementTask is null ? Visibility.Visible : Visibility.Collapsed,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(updateAdaptation, "检查脚本适配更新");
        var searchRow = new Grid { ColumnSpacing = 8 };
        searchRow.ColumnDefinitions.Add(new ColumnDefinition());
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var mas = new Button
        {
            Content = "MAS 插件中心",
            Visibility = managementTask is null ? Visibility.Visible : Visibility.Collapsed,
        };
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(mas, 2);
        searchRow.Children.Add(mas);
        searchRow.Children.Add(search);
        Grid.SetColumn(updateAdaptation, 1);
        searchRow.Children.Add(updateAdaptation);
        var adaptationStatus = new TextBlock
        {
            Foreground = (Brush)theme["YomoriTextSecondaryBrush"],
            TextWrapping = TextWrapping.Wrap,
        };
        var searchControls = new StackPanel { Spacing = 6 };
        searchControls.Children.Add(searchRow);
        searchControls.Children.Add(adaptationStatus);
        var list = new GridView
        {
            SelectionMode = ListViewSelectionMode.Single,
            ItemsPanel = (ItemsPanelTemplate)Resources["ScriptCatalogItemsPanel"],
            ItemContainerStyle = (Style)Resources["ScriptCatalogItemStyle"],
            ItemTemplate = (DataTemplate)Resources["ScriptCatalogItemTemplate"],
            Height = Math.Clamp(viewport.Height - 252, 165, 364),
        };
        ScrollViewer.SetHorizontalScrollMode(list, ScrollMode.Disabled);
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollMode(list, ScrollMode.Enabled);
        ScrollViewer.SetVerticalScrollBarVisibility(list, ScrollBarVisibility.Auto);
        AutomationProperties.SetName(list, "已适配脚本");
        var noResults = new TextBlock
        {
            Text = "没有找到匹配的脚本",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var results = new Grid();
        results.Children.Add(list);
        results.Children.Add(noResults);
        results.Visibility = managementTask is not null ? Visibility.Collapsed : Visibility.Visible;
        var dialogContentWidth = Math.Clamp(viewport.Width - 96, 240, 660);
        var content = new StackPanel { Spacing = 12, Width = dialogContentWidth };
        content.Children.Add(searchControls);
        content.Children.Add(results);
        var plugins = new ListView
        {
            Height = Math.Max(105, list.Height - 96),
            Visibility = managementTask is not null ? Visibility.Visible : Visibility.Collapsed,
        };
        var details = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        var detailScroll = new ScrollViewer
        {
            Content = details,
            Height = 84,
            Visibility = managementTask is not null ? Visibility.Visible : Visibility.Collapsed,
        };
        var masConfirmText = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        var masConfirmPanel = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
        masConfirmPanel.Children.Add(new TextBlock
        {
            Text = "确认前请核对来源、权限和运行模式",
            FontSize = 12,
            Foreground = (Brush)theme["YomoriTextSecondaryBrush"],
            TextWrapping = TextWrapping.Wrap,
        });
        masConfirmPanel.Children.Add(masConfirmText);
        AutomationProperties.SetName(plugins, "MAS 官方插件目录");
        content.Children.Add(plugins);
        content.Children.Add(detailScroll);
        content.Children.Add(masConfirmPanel);
        using var catalogLifetime = new CancellationTokenSource();
        bool browsingMas = managementTask is not null;
        int catalogGeneration = 0;
        MasListing[]? listings = MasCatalog.Last ?? MasCatalog.Cached() ?? MasCatalog.Bundled();
        IReadOnlyDictionary<string, MasCatalog.UpstreamDecision>? upstreamDecisions = null;
        string localSearch = "";
        var title = new TextBlock
        {
            Text = managementTask is not null ? "MAS 插件中心" : "选择脚本",
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var manualAdd = new Button
        {
            Content = "没有你的脚本？手动添加",
            Visibility = managementTask is null ? Visibility.Visible : Visibility.Collapsed,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var header = new Grid { Width = dialogContentWidth, ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(title);
        Grid.SetColumn(manualAdd, 1);
        header.Children.Add(manualAdd);
        var dialog = new ContentDialog
        {
            Title = header,
            XamlRoot = dialogRoot,
            PrimaryButtonText = managementTask is not null ? "正在读取组件…" : LibraryOwner != null ? "创建任务" : "选择并加入队列",
            CloseButtonText = managementTask is not null ? "关闭" : "取消",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
            Content = content,
            Style = (Style)Resources["ScriptCatalogDialogStyle"],
        };
        AutomationProperties.SetName(dialog, title.Text);
        dialog.Resources["ContentDialogMaxWidth"] = 740d;
        var queue = DispatcherQueue;
        var dialogOpen = false;
        var updateResult = updateAdaptation.IsEnabled ? string.Empty : "当前构建使用内置脚本适配。";
        var addManually = false;
        manualAdd.Click += (_, _) =>
        {
            addManually = true;
            dialog.Hide();
        };

        void SizeColumns()
        {
            if (list.ItemsPanelRoot is ItemsWrapGrid panel && list.ActualWidth > 12)
            {
                // 给滚动条留出空间，并向下取整，避免缩放时第二张卡片被挤到下一行。
                panel.ItemWidth = Math.Floor((list.ActualWidth - 12) / 2);
            }
        }

        void Filter()
        {
            var words = search.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (browsingMas)
            {
                var filtered = (listings ?? Array.Empty<MasListing>()).Where(item => words.All(word =>
                    $"{item} {item.Description}".Contains(word, StringComparison.OrdinalIgnoreCase))).ToArray();
                plugins.ItemsSource = filtered;
                plugins.SelectedIndex = filtered.Length > 0 ? 0 : -1;
                if (filtered.Length == 0 && listings != null) details.Text = "没有找到匹配的插件";
                return;
            }
            var selectedId = (list.SelectedItem as ScriptCatalogItem)?.Project.Id;
            var matches = catalog.Where(item => words.All(word =>
                item.SearchText.Contains(word, StringComparison.OrdinalIgnoreCase))).ToArray();
            list.ItemsSource = matches;
            list.SelectedItem = selectedId is null ? null : matches.FirstOrDefault(item =>
                item.Project.Id.Equals(selectedId, StringComparison.OrdinalIgnoreCase));
            noResults.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            SizeColumns();
        }

        void SelectManagedMasListing()
        {
            if (managementTask?.MasPlugin is not { } plugin || !string.IsNullOrEmpty(search.Text) ||
                plugins.ItemsSource is not IEnumerable<MasListing> current) return;
            var selected = current.FirstOrDefault(item =>
                item.Package.Equals(plugin, StringComparison.OrdinalIgnoreCase));
            if (selected is not null) plugins.SelectedItem = selected;
        }

        void RefreshCatalog()
        {
            var current = LaunchPresetStore.Library;
            if (!ReferenceEquals(library, current))
            {
                library = current;
                catalog = BuildCatalog(current);
                Filter();
            }
            if (browsingMas) return;
            adaptationStatus.Text = updateResult.Length == 0 ? $"脚本适配 v{library.Rev}"
                : $"脚本适配 v{library.Rev} · {updateResult}";
        }

        void OnLibraryChanged(string correlation)
        {
            if (!queue.TryEnqueue(() =>
            {
                try { if (dialogOpen && _isPageLoaded) RefreshCatalog(); }
                catch (Exception error) { FailureLog.Write("script-catalog.refresh-library", error, correlation); }
            })) FailureLog.Write("script-catalog.enqueue-library", correlation: correlation, level: FailureLog.Level.Warning);
        }

        updateAdaptation.Click += async (_, _) =>
        {
            if (!dialogOpen || !updateAdaptation.IsEnabled) return;
            var correlation = Guid.NewGuid().ToString("N")[..12];
            string result;
            try
            {
                updateAdaptation.IsEnabled = false;
                updateResult = "正在检查脚本适配…";
                RefreshCatalog();
                var check = ScriptAdaptationUpdates.CheckAsync(UpdateNetworkSettings.FromConfig(VM.Config), correlation);
                correlation = check.Correlation;
                result = await check.Result;
            }
            catch (Exception ex)
            {
                FailureLog.Write("script-catalog.check-adaptation", ex, correlation);
                result = $"检查脚本适配失败。诊断编号 {correlation}。";
            }

            if (!queue.TryEnqueue(() =>
            {
                try
                {
                    if (dialogOpen && _isPageLoaded)
                    {
                        updateResult = result;
                        updateAdaptation.IsEnabled = true;
                        RefreshCatalog();
                    }
                    VM.AppendLog($"[脚本适配] {result}");
                }
                catch (Exception error) { FailureLog.Write("script-catalog.report-adaptation-result", error, correlation); }
            })) FailureLog.Write("script-catalog.enqueue-adaptation-result", correlation: correlation, level: FailureLog.Level.Warning);
        };

        bool installingMas = false;
        MasListing? pendingMasListing = null;
        MasComponents.Package? pendingMasPackage = null;
        bool pendingMasRemoteConfirmation = false;
        Task? pendingStatusRefresh = null;

        async Task ObserveStatusRefreshAsync(Task refresh)
        {
            // Defer even if the scan just finished; do not repaint in the middle of selection rendering.
            await Task.Yield();
            await refresh;
            if (await DialogHelper.ToUiThreadAsync(window) && dialogOpen &&
                _isPageLoaded && ReferenceEquals(pendingStatusRefresh, refresh))
                ShowMasSelection(observeRefresh: false);
        }
        void ExitMasConfirmation(bool refreshSelection = true)
        {
            pendingMasListing = null;
            pendingMasPackage = null;
            pendingMasRemoteConfirmation = false;
            masConfirmPanel.Visibility = Visibility.Collapsed;
            searchControls.Visibility = Visibility.Visible;
            if (browsingMas)
            {
                plugins.Visibility = detailScroll.Visibility = Visibility.Visible;
                if (refreshSelection) ShowMasSelection();
            }
        }
        void EnterMasConfirmation(MasListing listing, MasComponents.Package package, bool remoteSelection = false)
        {
            if (installingMas) return;
            if (managementTask is not null && !IsMasHostTarget(managementTask)) return;
            pendingMasListing = listing;
            pendingMasPackage = package;
            pendingMasRemoteConfirmation = remoteSelection;
            var status = remoteSelection ? null : MasComponents.GetDisplayStatus(listing.Package);
            masConfirmText.Text = MasInstallConfirmationText(listing, package, status, remote, mainSession, remoteSelection);
            searchControls.Visibility = Visibility.Collapsed;
            plugins.Visibility = detailScroll.Visibility = Visibility.Collapsed;
            masConfirmPanel.Visibility = Visibility.Visible;
            var replace = !remoteSelection && status?.Installed is { } installed && installed.Plugin.Hash != package.Plugin.Hash;
            dialog.PrimaryButtonText = remoteSelection ? "确认来源并选择远端程序"
                : !replace ? "确认安装"
                : IsMarketUpdate(listing, status?.Installed, package) ? $"确认更新到 {package.Version}"
                : $"确认切换安装包到 {package.Version}";
            dialog.SecondaryButtonText = "返回";
            dialog.IsPrimaryButtonEnabled = true;
            dialog.IsSecondaryButtonEnabled = true;
        }
        bool HasMarketUpdate(MasListing listing, MasComponents.Package? installed) =>
            listing.FromUpstream && installed is not null && upstreamDecisions is not null &&
            upstreamDecisions.TryGetValue(listing.Package, out var decision) && decision.UpdateAvailable &&
            string.Equals(installed.Version, decision.InstalledVersion, StringComparison.Ordinal);

        bool IsMarketUpdate(MasListing listing, MasComponents.Package? installed, MasComponents.Package target) =>
            HasMarketUpdate(listing, installed) && string.Equals(listing.Version, target.Version, StringComparison.Ordinal);

        void ShowMasSelection(bool observeRefresh = true)
        {
            if (!browsingMas || pendingMasListing is not null) return;
            var listing = plugins.SelectedItem as MasListing;
            var target = listing == null ? null : MasComponents.FindTarget(listing.Package);
            var status = !remote && listing != null ? MasComponents.GetDisplayStatus(listing.Package) : null;
            var installed = status?.Installed;
            var installedReady = installed is not null;
            if (!remote && target is not null && status is null && observeRefresh)
            {
                var refresh = MasComponents.RefreshDisplayStatusesAsync();
                if (!ReferenceEquals(pendingStatusRefresh, refresh))
                {
                    pendingStatusRefresh = refresh;
                    _ = ObserveStatusRefreshAsync(refresh);
                }
            }
            // Different verified bytes can be an offline repair/replacement, not a release-order decision.
            var offeredReplacement = !remote && target != null && installedReady && installed!.Plugin.Hash != target.Plugin.Hash;
            var replacementText = offeredReplacement && listing is not null && target is not null
                ? IsMarketUpdate(listing, installed, target) ? $"更新到 {target.Version}" : $"切换安装包到 {target.Version}"
                : string.Empty;
            var executionSource = remote ? target : installedReady ? installed : target;
            (bool CanRun, string Reason, string Summary) execution = executionSource is null
                ? (false, string.Empty, string.Empty)
                : MasExecutionState(executionSource, remote, mainSession);
            var prefix = new List<string>();
            if (listing is { FromUpstream: true } && upstreamDecisions is not null &&
                upstreamDecisions.TryGetValue(listing.Package, out var upstream))
            {
                if (HasMarketUpdate(listing, installed))
                    prefix.Add(target is not null && string.Equals(target.Version, listing.Version, StringComparison.Ordinal)
                        ? $"AUTO-MAS 市场有新版：{listing.Version}"
                        : $"AUTO-MAS 市场有新版：{listing.Version}，对应安装包尚未就绪");
                if (upstream.SdkState == "match")
                    prefix.Add("上游声明的 SDK 版本匹配（不代表本机全部依赖已验证）");
                else if (upstream.SdkState == "mismatch")
                    prefix.Add("上游声明的 SDK 版本与当前运行时不匹配");
            }
            if (remote)
            {
                if (target != null)
                {
                    prefix.Add(MasRemoteTransport.Enabled
                        ? $"跨机执行：目标声明版本 {target.Version}（无需主控本地安装）"
                        : $"跨机默认关闭：受信目标声明版本 {target.Version}，需显式开启跨机 MAS 后才可加入队列");
                }
            }
            else if (target != null)
            {
                prefix.Add(offeredReplacement
                    ? $"已安装 {installed!.Version}，可用安装包 {target.Version}"
                    : installedReady ? $"已安装 {installed!.Version}"
                    : status is null ? "后台组件状态尚未确认。"
                    : status.BundledRuntimeNeeded
                        ? $"插件需下载 {status.MissingBytes / 1048576d:F1} MiB（MAS 运行时已内置）"
                        : $"需下载 {status.MissingBytes / 1048576d:F1} MiB");
            }
            if (execution.Summary.Length > 0) prefix.Add(execution.Summary);
            if (execution.Reason.Length > 0) prefix.Add("运行限制：" + execution.Reason);
            var detail = listing?.Details ?? string.Empty;
            if (execution.Summary.Length > 0)
                detail = string.Join("\n", detail.Split('\n').Where(line =>
                    !line.StartsWith("执行会话：", StringComparison.Ordinal) &&
                    !line.StartsWith("权限档：", StringComparison.Ordinal)));
            details.Text = prefix.Count > 0 ? string.Join("\n", prefix) + (detail.Length > 0 ? "\n" + detail : string.Empty) : detail;
            detailScroll.ChangeView(null, 0, null, true);
            if (target == null)
            {
                dialog.PrimaryButtonText = "安装包暂未就绪";
                dialog.SecondaryButtonText = string.Empty;
                dialog.IsPrimaryButtonEnabled = false;
                dialog.IsSecondaryButtonEnabled = false;
            }
            else if (!remote && status is null)
            {
                dialog.PrimaryButtonText = "组件状态尚未确认";
                dialog.SecondaryButtonText = string.Empty;
                dialog.IsPrimaryButtonEnabled = false;
                dialog.IsSecondaryButtonEnabled = false;
            }
            else if (managementTask is not null)
            {
                dialog.SecondaryButtonText = string.Empty;
                dialog.IsSecondaryButtonEnabled = false;
                if (remote)
                {
                    dialog.PrimaryButtonText = "远端由目标代理管理";
                    dialog.IsPrimaryButtonEnabled = false;
                }
                else if (!installedReady)
                {
                    dialog.PrimaryButtonText = "安装受信版本";
                    dialog.IsPrimaryButtonEnabled = !installingMas;
                }
                else if (offeredReplacement)
                {
                    dialog.PrimaryButtonText = replacementText;
                    dialog.IsPrimaryButtonEnabled = !installingMas;
                }
                else
                {
                    dialog.PrimaryButtonText = "已安装";
                    dialog.IsPrimaryButtonEnabled = false;
                }
            }
            else if (remote)
            {
                dialog.PrimaryButtonText = !MasRemoteTransport.Enabled ? "跨机默认关闭" : "不可加入队列";
                dialog.SecondaryButtonText = string.Empty;
                dialog.IsPrimaryButtonEnabled = MasRemoteTransport.Enabled && execution.CanRun && !installingMas;
                dialog.IsSecondaryButtonEnabled = false;
            }
            else if (!installedReady)
            {
                dialog.PrimaryButtonText = "安装受信版本";
                dialog.SecondaryButtonText = string.Empty;
                dialog.IsPrimaryButtonEnabled = !installingMas;
                dialog.IsSecondaryButtonEnabled = false;
            }
            else if (!execution.CanRun)
            {
                dialog.PrimaryButtonText = "已安装（不可加入队列）";
                dialog.SecondaryButtonText = replacementText;
                dialog.IsPrimaryButtonEnabled = false;
                dialog.IsSecondaryButtonEnabled = !installingMas && offeredReplacement;
            }
            else
            {
                dialog.PrimaryButtonText = LibraryOwner != null ? "创建 MAS 任务" : "选择脚本并加入队列";
                dialog.SecondaryButtonText = replacementText;
                dialog.IsPrimaryButtonEnabled = !installingMas;
                dialog.IsSecondaryButtonEnabled = !installingMas && offeredReplacement;
            }
        }

        async Task InstallMasAsync(MasListing listing, MasComponents.Package package)
        {
            if (installingMas) return;
            if (managementTask is not null && !IsMasHostTarget(managementTask)) return;
            installingMas = true;
            dialog.IsPrimaryButtonEnabled = dialog.IsSecondaryButtonEnabled = false;
            search.IsEnabled = plugins.IsEnabled = mas.IsEnabled = false;
            var status = new Progress<string>(message =>
            {
                if (dialogOpen && installingMas) adaptationStatus.Text = message;
            });
            string result;
            MasComponents.Package? installedBefore = null;
            try
            {
                installedBefore = await MasComponents.FindReadyForActionAsync(listing.Package);
                var network = UpdateNetworkSettings.FromConfig(VM.Config);
                await Task.Run(() => MasComponents.InstallAsync(package, network, status, catalogLifetime.Token),
                    catalogLifetime.Token);
                var updated = installedBefore is not null && installedBefore.Plugin.Hash != package.Plugin.Hash;
                result = updated
                    ? $"已更新 {listing.Name} 至 {package.Version}，共用私有运行环境。"
                    : $"已安装 {listing.Name} {package.Version}，共用私有运行环境。";
            }
            catch (OperationCanceledException)
            {
                FailureLog.Write("mas.install.cancelled", level: FailureLog.Level.Info);
                result = installedBefore is not null
                    ? $"已取消安装，原版本 {installedBefore.Version} 保持不变。"
                    : "已取消安装，未写入组件。";
            }
            catch (Exception ex)
            {
                FailureLog.Write("mas.install", ex);
                var fallback = await MasComponents.FindReadyForActionAsync(listing.Package);
                if (ex is UnauthorizedAccessException)
                {
                    result = installedBefore is not null
                        ? $"组件目录不可写，已保留原可用版本 {installedBefore.Version}，请以管理员身份重试。"
                        : "组件目录不可写，请以管理员身份重试。";
                }
                else if (installedBefore is not null && fallback is not null)
                {
                    result = $"安装失败，已保留原可用版本 {fallback.Version}。{ex.Message}";
                }
                else
                {
                    result = $"安装失败，未替换现有组件。{ex.Message}";
                }
            }
            finally
            {
                MasComponents.InvalidateDisplayStatuses();
                _ = MasComponents.RefreshDisplayStatusesAsync();
            }
            if (!await DialogHelper.ToUiThreadAsync(window) || !dialogOpen || !_isPageLoaded) return;
            installingMas = false;
            search.IsEnabled = plugins.IsEnabled = mas.IsEnabled = true;
            adaptationStatus.Text = result;
            ShowMasSelection();
        }

        plugins.SelectionChanged += (_, _) => ShowMasSelection();
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            if (!browsingMas) return;
            args.Cancel = true;
            if (installingMas) return;
            if (managementTask is not null && !IsMasHostTarget(managementTask)) return;
            if (pendingMasListing is { } pendingListing && pendingMasPackage is { } pendingPackage)
            {
                var remoteConfirmation = pendingMasRemoteConfirmation;
                if (managementTask is not null && !IsMasHostTarget(managementTask)) return;
                ExitMasConfirmation(refreshSelection: false);
                if (remoteConfirmation)
                {
                    args.Cancel = false;
                    return;
                }
                await InstallMasAsync(pendingListing, pendingPackage);
                return;
            }
            if (plugins.SelectedItem is not MasListing listing ||
                MasComponents.FindTarget(listing.Package) is not { } target) return;
            if (managementTask is not null)
            {
                if (!IsMasHostTarget(managementTask) || remote) return;
                var managedInstalled = MasComponents.GetDisplayStatus(listing.Package)?.Installed;
                if (managedInstalled is not null && managedInstalled.Plugin.Hash == target.Plugin.Hash) return;
                EnterMasConfirmation(listing, target);
                return;
            }
            if (remote)
            {
                var remoteExecution = MasExecutionState(target, remote, mainSession);
                if (!remoteExecution.CanRun) return;
                EnterMasConfirmation(listing, target, remoteSelection: true);
                return;
            }
            var display = MasComponents.GetDisplayStatus(listing.Package);
            if (display is null) return;
            if (display.Installed is not { } installed)
            {
                EnterMasConfirmation(listing, target);
                return;
            }
            var execution = MasExecutionState(installed!, remote, mainSession);
            if (!execution.CanRun) return;
            // Installed and executable: allow the dialog to close so the caller can bind a script.
            args.Cancel = false;
        };
        dialog.SecondaryButtonClick += (_, args) =>
        {
            if (!browsingMas) return;
            args.Cancel = true;
            if (installingMas) return;
            if (pendingMasListing is not null)
            {
                ExitMasConfirmation();
                return;
            }
            if (remote) return;
            if (plugins.SelectedItem is not MasListing listing ||
                MasComponents.FindTarget(listing.Package) is not { } target) return;
            var existing = MasComponents.GetDisplayStatus(listing.Package)?.Installed;
            if (existing is null || existing.Plugin.Hash == target.Plugin.Hash) return;
            EnterMasConfirmation(listing, target);
        };
        async Task RefreshMasCatalogAsync()
        {
            var generation = ++catalogGeneration;
            upstreamDecisions = null;
            var hint = managementTask is not null
                ? remote
                    ? "跨机组件由目标代理按受信清单安装；主控端此页只查看兼容版本。"
                    : "可安装或更新受信清单锁定的组件，不会加入队列或添加脚本。"
                : remote
                    ? (MasRemoteTransport.Enabled
                        ? "跨机执行按目标受信清单校验来源与权限；主控无需本地安装。"
                        : "跨机 MAS 执行默认关闭，需显式开启后才可选择远端程序。")
                    : "安装会下载受信清单锁定的第三方代码及私有运行环境。";
            adaptationStatus.Text = "正在刷新受信组件目录与插件目录…";
            var network = UpdateNetworkSettings.FromConfig(VM.Config);
            var notes = new List<string>();
            using (var trustedTimeout = CancellationTokenSource.CreateLinkedTokenSource(catalogLifetime.Token))
            {
                trustedTimeout.CancelAfter(TimeSpan.FromSeconds(20));
                try
                {
                    await MasComponents.RefreshCatalogAsync(network, trustedTimeout.Token);
                }
                catch (OperationCanceledException) when (!catalogLifetime.IsCancellationRequested)
                {
                    notes.Add("受信组件目录刷新超时，已回退内嵌组件目录");
                    FailureLog.Write("mas.catalog.trusted-timeout", level: FailureLog.Level.Warning);
                }
                catch (Exception ex)
                {
                    if (catalogLifetime.IsCancellationRequested) return;
                    notes.Add("受信组件目录不可用，已回退内嵌组件目录");
                    FailureLog.Write("mas.catalog.trusted", ex);
                }
            }
            if (catalogLifetime.IsCancellationRequested) return;
            MasListing[]? loaded = null;
            using (var catalogTimeout = CancellationTokenSource.CreateLinkedTokenSource(catalogLifetime.Token))
            {
                catalogTimeout.CancelAfter(TimeSpan.FromSeconds(20));
                try
                {
                    var official = await MasCatalog.ReadAsync(network, catalogTimeout.Token);
                    loaded = MergeMasListings(official, MasCatalog.Bundled());
                }
                catch (OperationCanceledException) when (!catalogLifetime.IsCancellationRequested)
                {
                    notes.Add("AUTO-MAS 市场刷新超时，使用已有目录");
                    FailureLog.Write("mas.catalog.timeout", level: FailureLog.Level.Warning);
                }
                catch (Exception ex)
                {
                    if (catalogLifetime.IsCancellationRequested) return;
                    notes.Add("AUTO-MAS 市场不可用，使用已有目录");
                    FailureLog.Write("mas.catalog", ex);
                }
            }
            if (catalogLifetime.IsCancellationRequested) return;
            if (!await DialogHelper.ToUiThreadAsync(window) || !dialogOpen || generation != catalogGeneration
                || !browsingMas || !_isPageLoaded) return;
            if (managementTask is not null && !IsMasHostTarget(managementTask)) return;
            // Keep cached upstream discovery visible offline; do not calculate a fresh update verdict from it.
            listings = loaded ?? MergeMasListings(MasCatalog.Last ?? MasCatalog.Cached() ?? Array.Empty<MasListing>(),
                MasCatalog.Bundled());
            var suffix = notes.Count == 0 ? hint : string.Join("；", notes) + "。" + hint;
            adaptationStatus.Text = $"共 {listings.Length} 个插件 · {suffix}";
            Filter();
            SelectManagedMasListing();
            ShowMasSelection();

            // The target SDK/installed snapshot for a remote agent is not the controller's.
            if (remote || loaded is null) return;
            var decisionToken = catalogLifetime.Token;
            var officialListings = loaded;
            var evaluated = await Task.Run(() => MasCatalog.ReadUpstreamDecisionsAsync(officialListings, decisionToken));
            if (!await DialogHelper.ToUiThreadAsync(window) || !dialogOpen || generation != catalogGeneration ||
                !browsingMas || !_isPageLoaded || catalogLifetime.IsCancellationRequested) return;
            upstreamDecisions = evaluated;
            ShowMasSelection(observeRefresh: false);
        }
        mas.Click += async (_, _) =>
        {
            if (managementTask is not null) return;
            ExitMasConfirmation(refreshSelection: false);
            browsingMas = !browsingMas;
            if (browsingMas) localSearch = search.Text;
            title.Text = browsingMas ? "MAS 插件中心" : "选择脚本";
            mas.Content = browsingMas ? "返回脚本" : "MAS 插件中心";
            search.PlaceholderText = browsingMas ? "搜索插件或包名" : "搜索游戏、脚本或框架";
            results.Visibility = manualAdd.Visibility = updateAdaptation.Visibility = browsingMas ? Visibility.Collapsed : Visibility.Visible;
            plugins.Visibility = detailScroll.Visibility = browsingMas ? Visibility.Visible : Visibility.Collapsed;
            dialog.IsPrimaryButtonEnabled = !browsingMas && list.SelectedItem is ScriptCatalogItem;
            search.Text = browsingMas ? "" : localSearch;
            Filter();
            if (!browsingMas) { dialog.PrimaryButtonText = LibraryOwner != null ? "创建任务" : "选择并加入队列"; dialog.SecondaryButtonText = string.Empty; RefreshCatalog(); return; }
            ShowMasSelection();
            await RefreshMasCatalogAsync();
        };
        list.SelectionChanged += (_, _) => { if (!browsingMas) dialog.IsPrimaryButtonEnabled = list.SelectedItem is ScriptCatalogItem; };
        list.Loaded += (_, _) => SizeColumns();
        list.SizeChanged += (_, _) => SizeColumns();
        search.TextChanged += (_, _) => Filter();
        dialog.Opened += (_, _) =>
        {
            dialogOpen = true;
            RefreshCatalog();
            SizeColumns();
            if (browsingMas) ShowMasSelection();
            if (managementTask is not null) _ = RefreshMasCatalogAsync();
            search.Focus(FocusState.Programmatic);
        };
        dialog.Closed += (_, _) => { dialogOpen = false; catalogLifetime.Cancel(); };
        Filter();
        if (managementTask is not null)
        {
            SelectManagedMasListing();
            ShowMasSelection();
        }

        _scriptCatalogOpen = true;
        ScriptAdaptationUpdates.LibraryChanged += OnLibraryChanged;
        try
        {
            var result = await DialogHelper.ShowAsync(dialog);
            if (!await DialogHelper.ToUiThreadAsync(window)) return;
            if (managementTask is not null)
            {
                if (IsMasHostTarget(managementTask)) RefreshScriptSummary(managementTask);
                return;
            }
            if (!_isPageLoaded || (LibraryOwner is null && (scope is null || VM.SelectedScope?.Id != scope.Id))) return;

            MasComponents.Package? component = null;
            if (browsingMas && result == ContentDialogResult.Primary &&
                plugins.SelectedItem is MasListing adapter)
            {
                if (remote) component = MasComponents.FindTarget(adapter.Package);
                else
                {
                    component = await MasComponents.FindReadyForActionAsync(adapter.Package);
                    if (!await DialogHelper.ToUiThreadAsync(window) || !_isPageLoaded || !VM.CanEdit ||
                        (LibraryOwner is null && (scope is null || VM.SelectedScope?.Id != scope.Id))) return;
                    if (component is null)
                    {
                        MasComponents.InvalidateDisplayStatuses();
                        _ = MasComponents.RefreshDisplayStatusesAsync();
                        await DialogHelper.ShowMessageAsync("无法添加 MAS 任务",
                            "未通过当前组件校验，请在 MAS 插件中心查看或重新安装后重试。");
                        return;
                    }
                }
            }
            if (component is not null && MasExecutionState(component, remote, mainSession).CanRun)
            {
                var exe = await PickMasProgramPathAsync(window, component, taskPath: string.Empty, remote,
                    "无法添加 MAS 任务",
                    () => _isPageLoaded && VM.CanEdit && (LibraryOwner is not null || (scope is not null && VM.SelectedScope?.Id == scope.Id)));
                if (exe is null) return;
                var schema = MasProfile.NormalizeSchema(component.ScriptType, component.Editor);
                var profile = MasProfile.CreateDefault(component.ScriptType,
                    MasProfile.ScriptValueFromScriptPath(exe, schema), component.DisplayName, schema);
                var boundAccounts = MasUnsupportedDeviceAccounts(profile);
                if (boundAccounts.Count > 0)
                {
                    await DialogHelper.ShowMessageAsync("无法添加 MAS 任务", MasUnsupportedDeviceMessage(boundAccounts));
                    return;
                }
                if ((LibraryOwner is not null ? new TaskConfig() : VM.AddTaskRelativeToSelection(TaskKinds.Script, append: true)) is { } added)
                {
                    added.MasPlugin = component.Name;
                    added.Name = component.DisplayName;
                    added.ScriptPath = exe;
                    added.WaitMode = WaitModes.DirectProcess;
                    added.SetMasProfileJson(profile.ToJson());
                    if (LibraryOwner is not null)
                    {
                        LibraryOwner.CreateDraft(added, false);
                        return;
                    }
                    RecordAddedTask(added);
                    TaskList.ScrollIntoView(added);
                    await EditMasProfileAsync(added);
                }
                return;
            }
            var selected = !browsingMas && result == ContentDialogResult.Primary ? list.SelectedItem as ScriptCatalogItem : null;
            var project = selected is null ? null : LaunchPresetStore.Library.Projects.FirstOrDefault(candidate =>
                candidate.Id.Equals(selected.Project.Id, StringComparison.OrdinalIgnoreCase));
            if (project is null && !(addManually && result == ContentDialogResult.None)) return;

            if (LibraryOwner is not null)
            {
                LibraryOwner.CreateDraft(project is null ? new TaskConfig { Name = "" } : ScriptSetup.NewScript(project, ""), true);
                return;
            }

            if (VM.AddTaskRelativeToSelection(TaskKinds.Script, project, append: true) is { } task)
            {
                RecordAddedTask(task);
                TaskList.ScrollIntoView(task);
                if (addManually) FocusTaskName();
                else OpenScriptSettings(task, "script");
            }
        }
        catch (Exception ex)
        {
            FailureLog.Write("script-catalog.add-task", ex);
            if (await DialogHelper.ToUiThreadAsync(window) && _isPageLoaded)
                await DialogHelper.ShowMessageAsync("无法添加脚本", ex.Message);
        }
        finally
        {
            await DialogHelper.ToUiThreadAsync(window);
            dialogOpen = false;
            ScriptAdaptationUpdates.LibraryChanged -= OnLibraryChanged;
            _scriptCatalogOpen = false;
        }
    }

    private void RefreshScriptSummary(TaskConfig? task)
    {
        var library = LaunchPresetStore.Library;
        var project = FindScriptProject(task, library);
        ScriptSummaryCard.Visibility = project is not null ? Visibility.Visible : Visibility.Collapsed;
        LegacyScriptPathRow.Visibility = project is null ? Visibility.Visible : Visibility.Collapsed;
        RefreshMasSummary(task);
        if (project is null || task is null) return;

        var resolution = LaunchPresetResolver.ForProject(library, project, task.ScriptPath);
        var log = project.Log ?? resolution.Frontend?.Log;
        ScriptProjectName.Text = project.Name;
        ScriptProjectMeta.Text = $"{project.Game} · {FrameworkName(library, project)}";
        if (log is { Enabled: true } && log.Dirs.Count > 0)
        {
            ScriptProjectMeta.Text += $"\n推荐日志 · {log.Dirs[0]}\\{log.Pattern}";
        }

        var remote = ScriptRunsOnRemoteHost(task);
        ScriptDirectoryText.Text = task.HasScriptPath ? task.ScriptPath : "待配置 · 选择脚本目录或下载后即可配置运行";
        var sourceCheckout = project.Id == OneDragonInstallation.ProjectId
            && OneDragonInstallation.GetSourceRoot(task.ScriptPath) is not null;
        if (sourceCheckout && VM.RdpSettings.Enabled && task.ChannelId.Length > 0)
            ScriptDirectoryText.Text = "源码运行需移到本地执行，或为此通道更换 EXE 启动目录。";
        ToolTipService.SetToolTip(ScriptDirectoryText, sourceCheckout
            ? "源码运行需要安装 uv，并在源码根目录执行 uv sync。" : null);
        ScriptFolderButton.Content = remote ? "填写远端路径" : task.HasScriptPath ? "更换目录" : "选择目录";
        var transferringTask = ReferenceEquals(task, _scriptTransferTask);
        var canManage = VM.CanEdit && _scriptTransfer is null && _scriptFolderTask is null;
        ScriptFolderButton.IsEnabled = canManage;
        ScriptPackageButton.IsEnabled = canManage;
        ScriptPackageButton.Content = task.HasScriptPath ? "检查更新" : "下载";
        var hasMirror = project.MirrorChyanRid.Length > 0;
        ScriptMirrorChyanCheckBox.Visibility = hasMirror && !remote ? Visibility.Visible : Visibility.Collapsed;
        ScriptMirrorChyanCheckBox.IsEnabled = canManage;
        ScriptMirrorChyanCheckBox.IsChecked = VM.Config.PreferMirrorChyanForScripts;
        var tryMirror = hasMirror && VM.Config.PreferMirrorChyanForScripts;
        ToolTipService.SetToolTip(ScriptPackageButton,
            remote || !tryMirror && !task.HasScriptPath && ScriptPackageService.GetSource(project) is null
                ? (task.HasScriptPath ? "打开项目页面查看版本" : "打开项目下载页")
                : tryMirror ? "优先使用 Mirror 酱，不可用时按设置的代理访问上游" : null);
        CancelScriptTransferButton.Visibility = transferringTask ? Visibility.Visible : Visibility.Collapsed;
        ScriptTransferProgress.Visibility = transferringTask ? Visibility.Visible : Visibility.Collapsed;
        ScriptTransferProgress.IsIndeterminate = _scriptTransferPercent <= 0;
        ScriptTransferProgress.Value = _scriptTransferPercent;
        ScriptTransferStatus.Text = transferringTask ? _scriptTransferStatus : string.Empty;
        ScriptTransferStatus.Visibility = transferringTask ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool ScriptRunsOnRemoteHost(TaskConfig task) => ScriptRunsOnRemoteHost(LibraryOwner is null ? task.ChannelId : LibraryEnvironment);

    private async Task<string?> PromptRemoteMasProgramPathAsync(string displayName, string taskPath)
    {
        if (App.MainWindow is not { } window) return null;
        var box = new TextBox
        {
            Header = $"目标电脑上的 {displayName} 程序完整路径",
            Text = taskPath,
            PlaceholderText = @"C:\Games\BetterGI\BetterGI.exe",
        };
        var dialog = new ContentDialog
        {
            Title = $"选择 {displayName} 程序",
            Content = box,
            PrimaryButtonText = "使用此路径",
            CloseButtonText = "取消",
        };
        var result = await DialogHelper.ShowAsync(dialog);
        if (!await DialogHelper.ToUiThreadAsync(window)) return null;
        if (result != ContentDialogResult.Primary) return null;
        var path = box.Text.Trim().Trim('"');
        if (path.Length == 0 || path.Any(char.IsControl) || !Path.IsPathFullyQualified(path) ||
            !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            await DialogHelper.ShowMessageAsync("路径格式不正确", "请填写目标电脑上 .exe 程序的完整路径。");
            return null;
        }
        return path;
    }

    private async Task<string?> PickMasProgramPathAsync(Window window, MasComponents.Package component,
        string taskPath, bool remote, string errorTitle, Func<bool> canContinue)
    {
        string? exe;
        if (remote)
        {
            exe = await PromptRemoteMasProgramPathAsync(component.DisplayName, taskPath);
            if (exe is null || !await DialogHelper.ToUiThreadAsync(window) || !canContinue()) return null;
        }
        else
        {
            var label = component.ScriptType switch
            {
                "BetterGI" => "BetterGI 主程序",
                "Okww" => "ok-ww 主程序",
                "OkNte" => "ok-nte 主程序",
                _ => $"{component.DisplayName} 启动程序",
            };
            exe = await DialogHelper.PickOpenFileAsync((label, ".exe"));
            if (!await DialogHelper.ToUiThreadAsync(window) || exe is null || !canContinue()) return null;
        }
        if (exe is null) return null;

        var fileName = Path.GetFileName(exe);
        if (component.ScriptType == "BetterGI" &&
            !fileName.Equals("BetterGI.exe", StringComparison.OrdinalIgnoreCase))
        {
            await DialogHelper.ShowMessageAsync(errorTitle, "请选择已安装的 BetterGI.exe。");
            return null;
        }
        if (component.ScriptType == "Okww")
        {
            if (!fileName.Equals("ok-ww.exe", StringComparison.OrdinalIgnoreCase))
            {
                await DialogHelper.ShowMessageAsync(errorTitle, "请选择 ok-ww 安装目录中的 ok-ww.exe。");
                return null;
            }
            if (!remote)
            {
                var root = Path.GetDirectoryName(exe) ?? string.Empty;
                if (!File.Exists(Path.Combine(root, "data", "apps", "ok-ww", "app.json")))
                {
                    await DialogHelper.ShowMessageAsync(errorTitle,
                        "请选择 ok-ww 安装目录中的 ok-ww.exe（同目录需包含 data/apps/ok-ww/app.json）。");
                    return null;
                }
            }
        }
        if (!remote && !File.Exists(exe))
        {
            await DialogHelper.ShowMessageAsync(errorTitle, "找不到所选脚本程序。");
            return null;
        }
        return exe;
    }

    private bool ScriptRunsOnRemoteHost(string channelId)
    {
        var channel = VM.Config.Rdp.Channels.FirstOrDefault(item =>
            string.Equals(item.Id, channelId, StringComparison.OrdinalIgnoreCase));
        return VM.RdpSettings.Enabled && channel is not null && !RdpTargets.IsLocal(channel.Host);
    }

    private bool CanSetScriptPath(TaskConfig task, string channelId) =>
        _isPageLoaded && VM.CanEdit && IsEditorTarget(task) && task.IsScriptTask && task.ChannelId == channelId;

    private async void OnChooseScriptDirectory(object sender, RoutedEventArgs e)
    {
        var library = LaunchPresetStore.Library;
        if (_scriptFolderTask is not null || _scriptTransfer is not null
            || App.MainWindow is not { } window || EditorTask is not { } task
            || FindScriptProject(task, library) is not { } project || !VM.CanEdit) return;

        var channelId = task.ChannelId;
        var originalPath = task.ScriptPath;
        var remote = ScriptRunsOnRemoteHost(task);
        _scriptFolderTask = task;
        try
        {
            RefreshScriptSummary(task);
            string? path;
            var useEntryDefaults = true;
            if (remote)
            {
                var box = new TextBox { Header = "目标机器上的脚本入口路径", Text = task.ScriptPath };
                var dialog = new ContentDialog
                {
                    Title = $"配置 {project.Name}",
                    Content = box,
                    PrimaryButtonText = "保存路径",
                    CloseButtonText = "取消",
                };
                var result = await DialogHelper.ShowAsync(dialog);
                if (!await DialogHelper.ToUiThreadAsync(window)) return;
                if (result != ContentDialogResult.Primary) return;
                path = box.Text.Trim().Trim('"');
                if (!Path.IsPathFullyQualified(path) || !ScriptPackageService.IsSupportedEntry(path))
                {
                    await DialogHelper.ShowMessageAsync("路径格式不正确", "请填写目标机器上 .exe、.cmd、.bat 或 .py 文件的完整路径。");
                    return;
                }
                var entry = Path.GetFileName(path);
                var frontend = LaunchPresetResolver.ForProject(library, project, path).Frontend;
                useEntryDefaults = project.Entries.Contains(entry, StringComparer.OrdinalIgnoreCase)
                    || frontend?.Entries.Contains(entry, StringComparer.OrdinalIgnoreCase) == true;
            }
            else
            {
                var directory = await DialogHelper.PickFolderAsync();
                if (!await DialogHelper.ToUiThreadAsync(window)) return;
                if (directory is null || !CanSetScriptPath(task, channelId)) return;
                var includeSource = !VM.RdpSettings.Enabled || channelId.Length == 0;
                var entries = await Task.Run(() => ScriptPackageService.FindEntries(project, directory,
                    includeSubdirectories: true, includeOneDragonSource: includeSource, library: library));
                if (!await DialogHelper.ToUiThreadAsync(window)) return;
                if (!CanSetScriptPath(task, channelId)) return;
                if (entries.Count == 0)
                {
                    useEntryDefaults = false;
                    path = await PickUnlistedScriptEntryAsync(project, directory);
                }
                else
                {
                    path = await ChooseScriptEntryAsync(project, entries, directory);
                }
            }

            if (!await DialogHelper.ToUiThreadAsync(window)) return;
            if (path is not null && CanSetScriptPath(task, channelId) && task.ScriptPath == originalPath
                && remote == ScriptRunsOnRemoteHost(task))
            {
                if (!remote && !File.Exists(path)) throw new IOException($"找不到启动文件：{path}");
                if (project.Id == OneDragonInstallation.ProjectId && OneDragonInstallation.GetSourceRoot(path) is not null
                    && VM.RdpSettings.Enabled && channelId.Length > 0)
                {
                    await DialogHelper.ShowMessageAsync("请选择 EXE 启动器", "一条龙源码运行可在本地执行组绑定。");
                    return;
                }
                SetCatalogScriptPath(task, library, project, path, useEntryDefaults);
            }
        }
        catch (Exception ex)
        {
            FailureLog.Write("script-catalog.bind-directory", ex, channelId);
            if (await DialogHelper.ToUiThreadAsync(window) && _isPageLoaded)
                await DialogHelper.ShowMessageAsync("无法绑定脚本目录", ex.Message);
        }
        finally
        {
            var onUi = await DialogHelper.ToUiThreadAsync(window);
            _scriptFolderTask = null;
            if (onUi && _isPageLoaded) RefreshScriptSummary(EditorTask);
        }
    }

    private static async Task<string?> PickUnlistedScriptEntryAsync(LaunchProject project, string directory)
    {
        if (App.MainWindow is not { } window) return null;
        var result = await DialogHelper.ShowAsync(new ContentDialog
        {
            Title = "未找到已登记的启动文件",
            Content = new TextBlock
            {
                Text = $"可手动选择 {project.Name} 的 .exe、.cmd、.bat 或 .py 启动文件。\n{directory}",
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = "手动选择启动文件",
            CloseButtonText = "取消",
        });
        if (!await DialogHelper.ToUiThreadAsync(window)) return null;
        if (result != ContentDialogResult.Primary) return null;
        var path = await DialogHelper.PickOpenFileAsync(
            ("脚本入口", ".exe"), ("脚本入口", ".cmd"), ("脚本入口", ".bat"), ("脚本入口", ".py"));
        return path is not null && ScriptPackageService.IsSupportedEntry(path) ? path : null;
    }

    private static async Task<string?> ChooseScriptEntryAsync(LaunchProject project, IReadOnlyList<string> entries, string directory)
    {
        if (App.MainWindow is not { } window) return null;
        if (entries.Count == 0)
        {
            await DialogHelper.ShowMessageAsync("未找到脚本入口", $"请选择包含 {project.Name} 启动文件的目录。\n{directory}");
            return null;
        }
        if (entries.Count == 1) return entries[0];

        var list = new ListView { SelectionMode = ListViewSelectionMode.Single, MaxHeight = 220 };
        foreach (var entry in entries)
        {
            var relative = Path.GetRelativePath(directory, entry);
            if (project.Id == OneDragonInstallation.ProjectId)
            {
                var label = Path.GetFileName(entry) switch
                {
                    OneDragonInstallation.RuntimeLauncher => "集成启动器",
                    OneDragonInstallation.SourceLauncher => "源码启动器",
                    _ => "源码运行（需先执行 uv sync）",
                };
                relative = $"{label} · {relative}";
            }
            list.Items.Add(new ListViewItem { Tag = entry, Content = relative });
        }
        list.SelectedIndex = 0;
        var result = await DialogHelper.ShowAsync(new ContentDialog
        {
            Title = "选择运行入口",
            Content = list,
            PrimaryButtonText = "绑定入口",
            CloseButtonText = "取消",
        });
        if (!await DialogHelper.ToUiThreadAsync(window)) return null;
        return result == ContentDialogResult.Primary ? (list.SelectedItem as ListViewItem)?.Tag as string : null;
    }

    private void SetCatalogScriptPath(TaskConfig task, LaunchPresetLibrary library, LaunchProject project, string path,
        bool useEntryDefaults = true)
    {
        var profile = ScriptRunsOnRemoteHost(task) ? new LauncherProfile() : LaunchPresetStore.BuildProfile(path, library);
        var resolution = LaunchPresetResolver.ForProject(library, project, path);
        var log = LaunchPresetResolver.ResolveLog(library, resolution, profile, path,
            useKnownLogLocation: true);
        var oldPath = task.ScriptPath;
        var useDefaults = useEntryDefaults && oldPath.Length == 0 && !task.UseArgs && string.IsNullOrWhiteSpace(task.Args)
                          && task.LaunchPresetId.Length == 0;
        var primary = useDefaults
            ? LaunchPresetResolver.Primary(LaunchPresetResolver.BuildChoices(resolution, profile, out _)
                .Where(choice => choice.Verified).ToList())
            : null;
        var previous = _suppressExternalLogEvents;
        _suppressExternalLogEvents = true;
        try
        {
            ScriptSetup.Bind(task, path, primary, log, library.Rev);
        }
        finally
        {
            _suppressExternalLogEvents = previous;
        }

        if (task.MasPlugin is not null) task.SynchronizeMasScriptRoot();
        if (ReferenceEquals(task, EditorTask)) SyncForm();
    }

    private void OnManageScriptPackage(object sender, RoutedEventArgs e) => _ = TransferScriptAsync();

    private void OnScriptMirrorChyanClick(object sender, RoutedEventArgs e)
    {
        VM.Config.PreferMirrorChyanForScripts = ScriptMirrorChyanCheckBox.IsChecked == true;
        RefreshScriptSummary(EditorTask);
    }

    private void OnCancelScriptTransfer(object sender, RoutedEventArgs e) => _scriptTransfer?.Cancel();

    private async Task TransferScriptAsync()
    {
        var library = LaunchPresetStore.Library;
        if (App.MainWindow is not { } window || EditorTask is not { } task || FindScriptProject(task, library) is not { } project
            || !VM.CanEdit || _scriptTransfer is not null || _scriptFolderTask is not null) return;

        using var packageLease = ScriptTransferGate.TryEnter();
        if (packageLease is null)
        {
            await DialogHelper.ShowMessageAsync("脚本传输中", "请等待当前下载或更新完成。");
            return;
        }
        var update = task.HasScriptPath;
        var tryMirror = VM.Config.PreferMirrorChyanForScripts && project.MirrorChyanRid.Length > 0;
        var remote = ScriptRunsOnRemoteHost(task);
        var upstreamPage = ScriptPackageService.DownloadPage(project, allowMirrorPage: remote);
        if (remote || !tryMirror && !update && ScriptPackageService.GetSource(project) is null)
        {
            OpenScriptDownloadPage(upstreamPage);
            return;
        }
        if (update && project.Id == "okap")
        {
            await OfferScriptDownloadPageAsync(upstreamPage,
                "请按当前使用的区服和包型选择更新包。使用 ok-ap.cmd 时请选择同区服的便携包。",
                "选择 ok-ap 更新包");
            return;
        }

        var mirrorPage = tryMirror ? MirrorChyanUpdate.ScriptPage(project.MirrorChyanRid) : null;
        var page = mirrorPage ?? upstreamPage;
        var originalPath = task.ScriptPath;
        var channelId = task.ChannelId;
        var network = UpdateNetworkSettings.FromConfig(VM.Config);
        var correlation = Guid.NewGuid().ToString("N");
        using var transfer = new CancellationTokenSource(TimeSpan.FromMinutes(60));
        _scriptTransfer = transfer;
        _scriptTransferTask = task;
        var token = transfer.Token;
        string? download = null;
        var keepDownload = false;
        var stage = "";
        var phase = "read-installed-version";
        var installedText = string.Empty;
        bool CanContinue() => !token.IsCancellationRequested && CanSetScriptPath(task, channelId)
            && task.ScriptPath == originalPath && string.Equals(task.ScriptProjectId, project.Id, StringComparison.OrdinalIgnoreCase)
            && !ScriptRunsOnRemoteHost(task);

        try
        {
            ScriptInstalledVersion? installed = null;
            if (update)
            {
                ReportScriptTransfer("正在读取已安装版本…");
                installed = await Task.Run(() => ScriptInstalledVersion.Read(project, originalPath), token);
                if (!await DialogHelper.ToUiThreadAsync(window, correlation)) return;
                token.ThrowIfCancellationRequested();
                if (!CanContinue()) return;
                installedText = installed switch
                {
                    null => "此安装目录没有可识别的版本信息。",
                    { CanCompare: true } => $"本地版本 · {installed.Value}（{installed.Origin}）",
                    _ => $"本地版本参考 · {installed.Value}（{installed.Origin}）",
                };
            }

            phase = "resolve-installation";
            var installedEntry = update ? ScriptPackageService.InstalledEntryPath(originalPath) : null;
            var oneDragon = project.Id == OneDragonInstallation.ProjectId;
            var sourceCheckout = oneDragon && OneDragonInstallation.GetSourceRoot(installedEntry) is not null;
            var installedLauncher = Path.GetFileName(installedEntry);
            string? mirrorPlatform = null;
            if (oneDragon)
            {
                // Mirror 酱用不同的架构标记区分两种安装包。
                mirrorPlatform = installedLauncher switch
                {
                    null => MirrorChyanUpdate.WindowsX64,
                    _ when string.Equals(installedLauncher, OneDragonInstallation.RuntimeLauncher, StringComparison.OrdinalIgnoreCase)
                        => MirrorChyanUpdate.WindowsX64,
                    _ when string.Equals(installedLauncher, OneDragonInstallation.SourceLauncher, StringComparison.OrdinalIgnoreCase)
                        => MirrorChyanUpdate.WindowsArm64,
                    _ => null,
                };
                tryMirror &= mirrorPlatform is not null;
            }

            MirrorChyanUpdate.ScriptRelease? mirror = null;
            string? mirrorError = null;
            if (tryMirror)
            {
                phase = "query-mirror-version";
                ReportScriptTransfer("正在查询 Mirror 酱版本…");
                (mirror, mirrorError) = await MirrorChyanUpdate.QueryScriptAsync(project.MirrorChyanRid, network,
                    cdk: null, token, mirrorPlatform, correlation);
                if (!await DialogHelper.ToUiThreadAsync(window, correlation)) return;
                token.ThrowIfCancellationRequested();
                if (!CanContinue()) return;
            }

            var folder = installedEntry is null ? null : Path.GetDirectoryName(installedEntry);
            var currentVersion = installed is { CanCompare: true } ? ScriptInstalledVersion.Normalize(installed.Value) : null;
            ScriptPackageService.Package? package;
            string versionSource;

            while (true)
            {
                var viaMirror = mirror is not null && mirrorError is null;
                versionSource = viaMirror ? "Mirror 酱" : "上游";
                page = viaMirror ? mirrorPage! : upstreamPage;
                package = null;
                var availableVersion = mirror?.Version;
                if (!viaMirror)
                {
                    if (tryMirror)
                    {
                        mirrorError ??= "Mirror 酱暂无此项目的发布包。";
                        FailureLog.Write("script-package.fallback-upstream", correlation: correlation, level: FailureLog.Level.Warning);
                        VM.AppendLog($"[脚本] {project.Name} · {mirrorError} 正在查询上游。");
                    }
                    phase = "query-upstream-version";
                    ReportScriptTransfer("正在查询上游版本…");
                    var latest = await ScriptPackageService.GetLatestAsync(project, network, token, installedEntry, correlation);
                    if (!await DialogHelper.ToUiThreadAsync(window, correlation)) return;
                    token.ThrowIfCancellationRequested();
                    if (!CanContinue()) return;
                    availableVersion = latest?.Version;
                    package = latest?.Package;
                }

                if (currentVersion is not null && ScriptInstalledVersion.NormalizeRelease(project, availableVersion) is { } publishedVersion)
                {
                    var comparison = UpdateService.CompareVersions(currentVersion, publishedVersion);
                    if (comparison >= 0)
                    {
                        var note = !viaMirror && mirrorError is not null ? $"\n{mirrorError}" : string.Empty;
                        await ShowScriptPackageDialogAsync(comparison == 0 ? "已是当前版本" : "本地版本较新",
                            $"{project.Name}\n{installedText}\n{versionSource}版本 · {availableVersion}{note}");
                        return;
                    }
                }

                var cdk = viaMirror ? MirrorChyanUpdate.ReadCdk() : null;
                if (viaMirror && string.IsNullOrEmpty(cdk))
                {
                    FailureLog.Write("script-package.mirror-cdk-missing", correlation: correlation, level: FailureLog.Level.Warning);
                    mirrorError = "尚未配置 Mirror 酱 CDK。";
                    continue;
                }

                if (!viaMirror && package is null)
                {
                    FailureLog.Write("script-package.no-matching-upstream-package", correlation: correlation,
                        level: sourceCheckout ? FailureLog.Level.Info : FailureLog.Level.Warning);
                    var versionLine = availableVersion is null ? "" : $"上游版本 · {availableVersion}\n";
                    var published = versionLine + (sourceCheckout
                        ? "请在源码目录通过 Git 更新，并执行 uv sync。"
                        : "上游暂无匹配的发布包。");
                    var mirrorNote = mirror is null ? mirrorError : $"Mirror 酱版本 · {mirror.Version}\n{mirrorError}";
                    await OfferScriptDownloadPageAsync((mirror is not null ? mirrorPage : null) ?? page,
                        $"{installedText}\n{mirrorNote}\n{published}".TrimStart(), update ? "检查更新" : "无法自动获取脚本");
                    return;
                }

                phase = "choose-destination";
                if (installedEntry is not null)
                {
                    const string archiveDescription = "压缩包会覆盖原目录中的同名文件，任务启动路径保持不变。";
                    const string installerDescription = "安装包将保存到现有脚本目录，下载后可打开并手动安装。";
                    var updateDescription = viaMirror ? $"{archiveDescription}{installerDescription}"
                        : package!.IsArchive ? archiveDescription : installerDescription;
                    var sourceDescription = !viaMirror && mirrorError is not null ? $"{versionSource}（{mirrorError}）" : versionSource;
                    var confirmation = await ShowScriptPackageDialogAsync($"下载 {project.Name} {availableVersion}",
                        $"{installedText}\n来源 · {sourceDescription}\n{updateDescription}\n现有启动路径 · {installedEntry}",
                        closeText: "取消", primaryText: "下载");
                    if (!await DialogHelper.ToUiThreadAsync(window, correlation)) return;
                    if (confirmation != ContentDialogResult.Primary) return;
                }
                else if (folder is null)
                {
                    ReportScriptTransfer("请选择保存目录…");
                    folder = await DialogHelper.PickFolderAsync();
                    if (!await DialogHelper.ToUiThreadAsync(window, correlation)) return;
                }
                if (folder is null || !CanContinue()) return;
                token.ThrowIfCancellationRequested();

                string? expectedSha256 = package?.Sha256;
                if (viaMirror && mirror is not null)
                {
                    phase = "query-mirror-delivery";
                    ReportScriptTransfer("正在获取 Mirror 酱下载地址…");
                    var (delivery, error) = await MirrorChyanUpdate.QueryScriptAsync(project.MirrorChyanRid, network, cdk,
                        token, mirror.Platform, correlation);
                    if (!await DialogHelper.ToUiThreadAsync(window, correlation)) return;
                    token.ThrowIfCancellationRequested();
                    if (!CanContinue()) return;
                    if (delivery is not { Url: { } url, Sha256: { } sha256 })
                    {
                        FailureLog.Write("script-package.mirror-delivery-unavailable", correlation: correlation, level: FailureLog.Level.Warning);
                        mirrorError = error ?? "无法获取 Mirror 酱下载地址。";
                        continue;
                    }
                    if (!string.Equals(delivery.Version, mirror.Version, StringComparison.OrdinalIgnoreCase))
                    {
                        FailureLog.Write("script-package.mirror-delivery-version-mismatch", correlation: correlation, level: FailureLog.Level.Warning);
                        mirrorError = "Mirror 酱的下载版本与检查结果不一致。";
                        continue;
                    }
                    package = new ScriptPackageService.Package(delivery.Version, "mirror-script.download", url);
                    expectedSha256 = sha256;
                }

                if (package is null) return;
                phase = "create-staging-directory";
                if (stage.Length == 0)
                {
                    stage = Path.Combine(folder, ".yomori-script-" + correlation);
                    Directory.CreateDirectory(stage);
                }
                download = Path.Combine(stage, package.Name);
                phase = "download-package";
                var result = await DownloadScriptCandidateAsync(package, download, network, expectedSha256, viaMirror, transfer,
                    window.DispatcherQueue, correlation);
                if (!await DialogHelper.ToUiThreadAsync(window, correlation)) return;
                token.ThrowIfCancellationRequested();
                if (!CanContinue()) return;
                if (!result.Ok)
                {
                    if (!viaMirror) throw new IOException(result.Message);
                    mirrorError = result.Message;
                    continue;
                }

                if (viaMirror)
                {
                    phase = "identify-mirror-package";
                    var name = ScriptPackageService.MirrorPackageName(project, package.Version, download);
                    if (name is null)
                    {
                        FailureLog.Write("script-package.mirror-format-unsupported", correlation: correlation, level: FailureLog.Level.Warning);
                        mirrorError = "Mirror 酱脚本包格式不受支持。";
                        download = null;
                        continue;
                    }
                    package = package with { Name = name };
                    var namedDownload = Path.Combine(stage, name);
                    File.Move(download, namedDownload);
                    download = namedDownload;
                }
                break;
            }

            VM.AppendLog($"[脚本] {project.Name} · 已从{versionSource}下载 {package.Version}。");
            if (!package.IsArchive)
            {
                phase = "verify-installer";
                if (!package.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !ScriptPackageService.IsWindowsExecutable(download, correlation))
                    throw new IOException("下载的安装包格式无效。");
                phase = "save-installer";
                var target = AvailableDownloadPath(folder, package.Name);
                File.Move(download, target);
                download = null;
                await ShowManualScriptInstallationAsync(window, target, folder, update, CanContinue, correlation);
                return;
            }

            ReportScriptTransfer("正在解压并检查脚本入口…");
            var extracted = Path.Combine(stage, "extracted");
            phase = "extract-package";
            var entries = await ScriptPackageService.ExtractAsync(project, package, download, extracted, token,
                writeVersionMarker: !update, library: library, correlation: correlation);
            if (!await DialogHelper.ToUiThreadAsync(window, correlation)) return;
            token.ThrowIfCancellationRequested();
            if (!CanContinue()) return;

            phase = "verify-script-entry";
            var singleInstaller = entries.Count == 0
                ? await Task.Run(() => ScriptPackageService.FindSingleInstaller(project, extracted, correlation), token) : null;
            if (!await DialogHelper.ToUiThreadAsync(window, correlation)) return;
            if (!CanContinue()) return;
            if (singleInstaller is not null)
            {
                phase = "save-extracted-installer";
                var target = AvailableDownloadPath(folder, Path.GetFileName(singleInstaller));
                File.Move(singleInstaller, target);
                await ShowManualScriptInstallationAsync(window, target, folder, update, CanContinue, correlation);
                return;
            }

            if (installedEntry is not null)
            {
                if (oneDragon && !entries.Any(entry => string.Equals(Path.GetFileName(entry), installedLauncher,
                        StringComparison.OrdinalIgnoreCase)))
                    throw new IOException($"下载包里没有现有启动器 {installedLauncher}，请从发布页选择对应的安装包。");
                ReportScriptTransfer("正在覆盖原目录…");
                phase = "apply-update";
                await Task.Run(() => ScriptPackageService.ApplyArchiveUpdate(project, package, extracted, installedEntry, stage, token,
                    correlation), token);
                FailureLog.Write("script-package.update-completed", correlation: correlation, level: FailureLog.Level.Info);
                if (!await DialogHelper.ToUiThreadAsync(window, correlation)) return;
                VM.AppendLog($"[脚本] {project.Name} 已在原目录更新至 {package.Version}。");
                if (_isPageLoaded)
                    await ShowScriptPackageDialogAsync("脚本已更新", $"{project.Name} · {package.Version}\n启动路径 · {installedEntry}");
                return;
            }

            if (entries.Count == 0) throw new IOException("发布包中没有找到适配的启动入口。");
            phase = "publish-extracted-package";
            if (oneDragon && entries.All(entry => string.Equals(Path.GetFileName(entry), OneDragonInstallation.SourceLauncher,
                    StringComparison.OrdinalIgnoreCase)))
            {
                var bundle = Path.GetDirectoryName(entries[0])!;
                if (!File.Exists(Path.Combine(bundle, OneDragonInstallation.Installer)))
                    throw new IOException("源码启动器包缺少安装器，请从发布页下载完整安装包。");
                var destination = AvailableDownloadPath(folder, Path.GetFileNameWithoutExtension(package.Name));
                var installFolder = Path.Combine(destination, Path.GetRelativePath(extracted, bundle));
                Directory.Move(extracted, destination);
                var action = await ShowScriptPackageDialogAsync("一条龙安装包已解压",
                    $"请运行 {OneDragonInstallation.Installer}。安装完成后，在任务中选择实际安装目录。\n{installFolder}",
                    closeText: "关闭", primaryText: "打开保存目录");
                if (!await DialogHelper.ToUiThreadAsync(window, correlation)) return;
                if (action == ContentDialogResult.Primary) VM.OpenDirectory(installFolder);
                return;
            }
            var path = await ChooseScriptEntryAsync(project, entries, extracted);
            if (!await DialogHelper.ToUiThreadAsync(window, correlation)) return;
            if (path is not null && CanContinue() && !token.IsCancellationRequested)
            {
                if (!File.Exists(path)) throw new IOException($"找不到启动文件：{path}");
                var destination = AvailableDownloadPath(folder, Path.GetFileNameWithoutExtension(package.Name));
                var relativeEntry = Path.GetRelativePath(extracted, path);
                Directory.Move(extracted, destination);
                SetCatalogScriptPath(task, library, project, Path.Combine(destination, relativeEntry));
            }
        }
        catch (OperationCanceledException error)
        {
            FailureLog.Write($"script-package.canceled-{phase}", error, correlation,
                level: token.IsCancellationRequested ? FailureLog.Level.Info : FailureLog.Level.Warning);
            if (await DialogHelper.ToUiThreadAsync(window, correlation))
                VM.AppendLog($"[脚本] {project.Name} 下载已取消或超时。");
        }
        catch (Exception ex)
        {
            FailureLog.Write($"script-package.{phase}", ex, correlation);
            if (ex is ScriptPackageService.UpdateRollbackException) keepDownload = true;
            var onUi = await DialogHelper.ToUiThreadAsync(window, correlation);
            var message = ex.Message;
            if (ex is ScriptPackageService.UpdateRollbackException)
            {
                if (onUi)
                {
                    VM.AppendLog($"[脚本] {project.Name} · {message.Replace('\n', ' ')}");
                    if (_isPageLoaded) await ShowScriptPackageDialogAsync("部分更新文件未能恢复", message);
                }
                return;
            }
            if (!token.IsCancellationRequested && download is not null && File.Exists(download))
            {
                try
                {
                    var target = AvailableDownloadPath(Path.GetDirectoryName(stage)!, Path.GetFileName(download));
                    File.Move(download, target);
                    message += $"\n下载包已保存，可手动处理。\n{target}";
                }
                catch (Exception saveError)
                {
                    keepDownload = true;
                    FailureLog.Write("script-package.preserve-failed-download", saveError, correlation);
                    message += $"\n下载包位于 {download}\n{saveError.Message}";
                }
            }
            if (onUi && !token.IsCancellationRequested)
                await OfferScriptDownloadPageAsync(page, update ? $"{installedText}\n{message}".TrimStart() : message);
        }
        finally
        {
            if (!keepDownload && stage.Length > 0)
            {
                try { await Task.Run(() => Directory.Delete(stage, recursive: true)); }
                catch (DirectoryNotFoundException) {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.normal.tasks-page-script-cata.transfer-script-asy.6e395f55", handledRoute: true);
                }
                catch (Exception ex)
                {
                    FailureLog.Write("script-package.delete-staging-directory", ex, correlation, level: FailureLog.Level.Warning);
                    if (await DialogHelper.ToUiThreadAsync(window, correlation))
                        VM.AppendLog($"[脚本] 无法清理下载包：{ex.Message}");
                }
            }
            var onUi = await DialogHelper.ToUiThreadAsync(window, correlation);
            _scriptTransfer = null;
            _scriptTransferTask = null;
            if (onUi && _isPageLoaded) RefreshScriptSummary(EditorTask);
        }
    }

    private async Task ShowManualScriptInstallationAsync(Window window, string installerPath,
        string directory, bool update, Func<bool> canContinue, string correlation)
    {
        var instructions = update
            ? "请手动打开安装包，在安装向导中选择原安装目录。如果更换了位置，安装后请重新绑定启动文件。"
            : "请手动打开安装包，在安装向导中选择安装目录。安装完成后回到 Yomori 绑定启动文件。";
        var directoryText = new TextBlock { Text = directory, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        var copy = new Button { Content = "复制目录" };
        var clipboardStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLiveSetting(clipboardStatus, AutomationLiveSetting.Polite);
        copy.Click += (_, _) =>
        {
            try
            {
                var data = new DataPackage();
                data.SetText(directory);
                Clipboard.SetContent(data);
                clipboardStatus.Text = "安装目录已复制。";
            }
            catch (Exception ex)
            {
                FailureLog.Write("script-package.copy-installation-directory", ex, correlation, level: FailureLog.Level.Warning);
                clipboardStatus.Text = "复制失败，可选中上方路径手动复制。";
                VM.AppendLog($"[脚本] 无法复制安装目录：{ex.Message}");
            }
        };

        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(new TextBlock { Text = instructions, TextWrapping = TextWrapping.Wrap });
        content.Children.Add(new TextBlock { Text = update ? "原安装目录" : "建议安装目录" });
        content.Children.Add(directoryText);
        content.Children.Add(copy);
        content.Children.Add(clipboardStatus);
        var action = await DialogHelper.ShowAsync(new ContentDialog
        {
            Title = "安装包已下载，需要手动安装",
            Content = content,
            PrimaryButtonText = "打开安装包",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            Style = (Style)Resources["ScriptCatalogDialogStyle"],
        });
        if (!await DialogHelper.ToUiThreadAsync(window, correlation)) return;
        if (action != ContentDialogResult.Primary || !canContinue()) return;

        try
        {
            if (!File.Exists(installerPath)) throw new FileNotFoundException("找不到已下载的安装包，文件可能已移动。");
            if (!ScriptPackageService.IsWindowsExecutable(installerPath, correlation)) throw new IOException("安装包无法读取或格式无效。");
            using var process = Process.Start(new ProcessStartInfo(installerPath)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(installerPath)!,
            }) ?? throw new IOException("Windows 未返回脚本安装程序进程。");
            FailureLog.Write("script-package.installer-started", correlation: correlation, code: process.Id, level: FailureLog.Level.Info);
        }
        catch (Exception ex)
        {
            FailureLog.Write("script-package.open-installer", ex, correlation,
                level: ex is Win32Exception { NativeErrorCode: 1223 } ? FailureLog.Level.Info : FailureLog.Level.Error);
            var detail = ex is Win32Exception { NativeErrorCode: 1223 } ? "已取消打开安装包。" : ex.Message;
            VM.AppendLog($"[脚本] 未能打开安装包：{detail}");
            await ShowScriptPackageDialogAsync("未能打开安装包", $"{detail}\n安装包路径 · {installerPath}");
        }
    }

    private async Task<(bool Ok, string Message)> DownloadScriptCandidateAsync(ScriptPackageService.Package package,
        string path, UpdateNetworkSettings network, string? expectedSha256, bool viaMirror, CancellationTokenSource transfer,
        Microsoft.UI.Dispatching.DispatcherQueue dispatcher, string correlation)
    {
        ReportScriptTransfer(viaMirror ? "正在通过 Mirror 酱下载…" : $"正在从上游下载 {package.Name}…");
        var progressClock = Stopwatch.StartNew();
        long lastProgressTick = -250;
        var isDownloading = true;
        var progress = new Progress<double>(fraction =>
        {
            var now = progressClock.ElapsedMilliseconds;
            var previous = Interlocked.Read(ref lastProgressTick);
            if (fraction < 1 && (now - previous < 250
                || Interlocked.CompareExchange(ref lastProgressTick, now, previous) != previous)) return;

            dispatcher.TryEnqueue(() =>
            {
                if (isDownloading && ReferenceEquals(_scriptTransfer, transfer))
                    ReportScriptTransfer("正在下载…", Math.Clamp(fraction * 100, _scriptTransferPercent, 100));
            });
        });

        var result = await ScriptPackageTransfer.DownloadAsync(package, path, network, expectedSha256, progress,
            transfer.Token, correlation, mirrorDelivery: viaMirror);
        isDownloading = false;
        return result;
    }

    private static string AvailableDownloadPath(string folder, string name)
    {
        var target = Path.Combine(folder, name);
        if (File.Exists(target) || Directory.Exists(target))
        {
            target = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(name)}-{Guid.NewGuid():N}{Path.GetExtension(name)}");
        }
        return target;
    }

    private void ReportScriptTransfer(string status, double percent = 0)
    {
        _scriptTransferStatus = status;
        _scriptTransferPercent = percent;
        if (_isPageLoaded) RefreshScriptSummary(EditorTask);
    }

    private async Task OfferScriptDownloadPageAsync(string page, string message, string title = "无法自动获取脚本",
        string primaryText = "打开下载页")
    {
        if (!_isPageLoaded || App.MainWindow is not { } window) return;
        var result = await ShowScriptPackageDialogAsync(title, message,
            closeText: "关闭", primaryText: primaryText);
        if (!await DialogHelper.ToUiThreadAsync(window)) return;
        if (result == ContentDialogResult.Primary) OpenScriptDownloadPage(page);
    }

    private void OpenScriptDownloadPage(string page)
    {
        if (!UpdateService.OpenUrl(page)) _ = ShowScriptPackageDialogAsync("无法打开下载页", page);
    }

    private Task<ContentDialogResult> ShowScriptPackageDialogAsync(string title, string message,
        string closeText = "知道了", string? primaryText = null)
        => DialogHelper.ShowAsync(new ContentDialog
        {
            Title = title,
            Content = message,
            CloseButtonText = closeText,
            PrimaryButtonText = primaryText,
            Style = (Style)Resources["ScriptCatalogDialogStyle"],
        });
}
