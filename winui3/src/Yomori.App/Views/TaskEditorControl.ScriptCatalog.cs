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
using Yomori.UseCases.Editing;

namespace Yomori.Views;

public sealed partial class TaskEditorControl
{
    private bool _scriptCatalogOpen;

    private TaskConfig? _scriptFolderTask;

    private long _scriptFolderGeneration;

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

    private async Task ShowScriptCatalogAsync()
    {
        if (_scriptCatalogOpen || !_isPageLoaded || !VM.CanEdit || App.MainWindow is not { } window) return;
        var generation = _loadGeneration;
        // 新建任务时编辑器仍可能折叠，弹窗使用可见宿主而不是编辑器的 XamlRoot。
        var dialogRoot = (LibraryOwner is { } owner ? owner.XamlRoot : XamlRoot) ?? window.Content?.XamlRoot;
        if (dialogRoot is null)
        {
            FailureLog.Write("script-catalog.no-xaml-root", level: FailureLog.Level.Warning);
            return;
        }

        var viewport = dialogRoot.Size;
        var channelId = LibraryEnvironment;
        var remote = ScriptRunsOnRemoteHost(channelId);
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
        const string searchPlaceholder = "搜索游戏、脚本或框架";
        var search = new TextBox { PlaceholderText = searchPlaceholder };
        AutomationProperties.SetName(search, searchPlaceholder);
        var updateAdaptation = new Button
        {
            Content = "更新适配",
            IsEnabled = App.PageModels.Adaptations.CanCheck,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(updateAdaptation, "检查脚本适配更新");
        var searchRow = new Grid { ColumnSpacing = 8 };
        searchRow.ColumnDefinitions.Add(new ColumnDefinition());
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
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
        var dialogContentWidth = Math.Clamp(viewport.Width - 96, 240, 660);
        var content = new StackPanel { Spacing = 12, Width = dialogContentWidth };
        content.Children.Add(searchControls);
        content.Children.Add(results);
        var title = new TextBlock
        {
            Text = "选择脚本",
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var manualAdd = new Button
        {
            Content = "没有你的脚本？手动添加",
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
            PrimaryButtonText = "创建任务",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
            Content = content,
            Style = (Style)Resources["ScriptCatalogDialogStyle"],
        };
        AutomationProperties.SetName(dialog, title.Text);
        dialog.Resources["ContentDialogMaxWidth"] = 740d;
        var queue = DispatcherQueue;
        var dialogOpen = false;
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
            var selectedId = (list.SelectedItem as ScriptCatalogItem)?.Project.Id;
            var matches = catalog.Where(item => words.All(word =>
                item.SearchText.Contains(word, StringComparison.OrdinalIgnoreCase))).ToArray();
            list.ItemsSource = matches;
            list.SelectedItem = selectedId is null ? null : matches.FirstOrDefault(item =>
                item.Project.Id.Equals(selectedId, StringComparison.OrdinalIgnoreCase));
            noResults.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            SizeColumns();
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
            var updates = App.PageModels.Adaptations;
            updateAdaptation.IsEnabled = updates.CanCheck;
            var updateResult = updates.Checking ? "正在检查脚本适配…" : updates.LastResult;
            adaptationStatus.Text = updateResult.Length == 0 ? $"脚本适配 v{library.Rev}"
                : $"脚本适配 v{library.Rev} · {updateResult}";
        }

        void OnLibraryChanged(string correlation)
        {
            if (!queue.TryEnqueue(() =>
            {
                try { if (dialogOpen && IsCurrentPage(generation)) RefreshCatalog(); }
                catch (Exception error) { FailureLog.Write("script-catalog.refresh-library", error, correlation); }
            })) FailureLog.Write("script-catalog.enqueue-library", correlation: correlation, level: FailureLog.Level.Warning);
        }

        updateAdaptation.Click += async (_, _) =>
        {
            if (!dialogOpen || !IsCurrentPage(generation) || !updateAdaptation.IsEnabled) return;
            var correlation = Guid.NewGuid().ToString("N")[..12];
            try { await App.PageModels.Adaptations.CheckAsync(); }
            catch (Exception error) { FailureLog.Write("script-catalog.check-adaptation", error, correlation); }
            finally { OnLibraryChanged(correlation); }
        };

        list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = list.SelectedItem is ScriptCatalogItem;;
        list.Loaded += (_, _) => SizeColumns();
        list.SizeChanged += (_, _) => SizeColumns();
        search.TextChanged += (_, _) => Filter();
        dialog.Opened += (_, _) =>
        {
            dialogOpen = true;
            RefreshCatalog();
            SizeColumns();
            search.Focus(FocusState.Programmatic);
        };
        dialog.Closed += (_, _) => { dialogOpen = false; };
        Filter();
        _scriptCatalogOpen = true;
        App.PageModels.Adaptations.Changed += OnLibraryChanged;
        try
        {
            var result = await DialogHelper.ShowAsync(dialog);
            if (!await DialogHelper.ToUiThreadAsync(window)) return;
            if (!IsCurrentPage(generation)) return;

            var selected = result == ContentDialogResult.Primary ? list.SelectedItem as ScriptCatalogItem : null;
            var project = selected is null ? null : LaunchPresetStore.Library.Projects.FirstOrDefault(candidate =>
                candidate.Id.Equals(selected.Project.Id, StringComparison.OrdinalIgnoreCase));
            if (project is null && !(addManually && result == ContentDialogResult.None)) return;

            LibraryOwner?.CreateDraft(project is null ? new TaskConfig { Name = "" } : ScriptSetup.NewScript(project, ""), true);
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
            App.PageModels.Adaptations.Changed -= OnLibraryChanged;
            _scriptCatalogOpen = false;
        }
    }

    private void RefreshScriptSummary(TaskConfig? task)
    {
        if (task is not null && TaskCompatibilityGuard.IsLegacyMasTask(task))
        {
            ScriptSummaryCard.Visibility = Visibility.Collapsed;
            LegacyScriptPathRow.Visibility = Visibility.Collapsed;
            ScriptTransferProgress.Visibility = Visibility.Collapsed;
            ScriptTransferStatus.Visibility = Visibility.Collapsed;
            CancelScriptTransferButton.Visibility = Visibility.Collapsed;
            return;
        }
        var library = LaunchPresetStore.Library;
        var project = FindScriptProject(task, library);
        ScriptSummaryCard.Visibility = project is not null ? Visibility.Visible : Visibility.Collapsed;
        LegacyScriptPathRow.Visibility = project is null ? Visibility.Visible : Visibility.Collapsed;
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
        if (sourceCheckout && VM.RdpEnabled && task.ChannelId.Length > 0)
            ScriptDirectoryText.Text = "源码运行需移到本地执行，或为此通道更换 EXE 启动目录。";
        ToolTipService.SetToolTip(ScriptDirectoryText, sourceCheckout
            ? "源码运行需要安装 uv，并在源码根目录执行 uv sync。" : null);
        ScriptFolderButton.Content = remote ? "填写远端路径" : task.HasScriptPath ? "更换目录" : "选择目录";
        var transferringTask = ReferenceEquals(task, _scriptTransferTask);
        var folderPickerActive = _scriptFolderTask is not null && _scriptFolderGeneration == _loadGeneration;
        var canManage = VM.CanEdit && _scriptTransfer is null && !folderPickerActive;
        ScriptInspectButton.Visibility = remote ? Visibility.Collapsed : Visibility.Visible;
        ScriptInspectButton.IsEnabled = canManage && !remote;
        ScriptFolderButton.IsEnabled = canManage;
        ScriptPackageButton.IsEnabled = canManage;
        ScriptPackageButton.Content = task.HasScriptPath ? "检查更新" : "下载";
        var hasMirror = project.MirrorChyanRid.Length > 0;
        ScriptMirrorChyanCheckBox.Visibility = hasMirror && !remote ? Visibility.Visible : Visibility.Collapsed;
        ScriptMirrorChyanCheckBox.IsEnabled = canManage;
        ScriptMirrorChyanCheckBox.IsChecked = VM.ScriptPreferMirrorChyan;
        var tryMirror = hasMirror && VM.ScriptPreferMirrorChyan;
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

    private bool ScriptRunsOnRemoteHost(TaskConfig task) => ScriptRunsOnRemoteHost(LibraryEnvironment);

    private bool ScriptRunsOnRemoteHost(string channelId) => VM.IsRemoteRdpChannel(channelId);

    private bool CanSetScriptPath(TaskConfig task, string channelId, long generation) =>
        IsCurrentPage(generation) && VM.CanEdit && IsEditorTarget(task) && task.IsScriptTask && task.ChannelId == channelId;

    private async void OnChooseScriptDirectory(object sender, RoutedEventArgs e)
    {
        var generation = _loadGeneration;
        if (!IsCurrentPage(generation)) return;

        var library = LaunchPresetStore.Library;
        if (_scriptFolderTask is not null && _scriptFolderGeneration == generation
            || _scriptTransfer is not null
            || App.MainWindow is not { } window || EditorTask is not { } task
            || FindScriptProject(task, library) is not { } project || !VM.CanEdit) return;

        if (!IsEditorTarget(task)) return;
        var channelId = task.ChannelId;
        var originalPath = task.ScriptPath;
        var remote = ScriptRunsOnRemoteHost(task);
        _scriptFolderTask = task;
        _scriptFolderGeneration = generation;
        try
        {
            RefreshScriptSummary(task);
            string? path;
            var useEntryDefaults = true;
            if (remote)
            {
                if (!IsCurrentPage(generation)) return;
                var box = new TextBox { Header = "目标机器上的脚本入口路径", Text = task.ScriptPath };
                var dialog = new ContentDialog
                {
                    Title = $"配置 {project.Name}",
                    Content = box,
                    PrimaryButtonText = "保存路径",
                    CloseButtonText = "取消",
                };
                var result = await DialogHelper.ShowAsync(dialog);
                if (!IsCurrentPage(generation)) return;
                if (!await DialogHelper.ToUiThreadAsync(window)) return;
                if (!IsCurrentPage(generation)) return;
                if (result != ContentDialogResult.Primary) return;
                path = box.Text.Trim().Trim('"');
                if (!Path.IsPathFullyQualified(path) || !ScriptPackageService.IsSupportedEntry(path))
                {
                    if (!IsCurrentPage(generation)) return;
                    await DialogHelper.ShowMessageAsync("路径格式不正确", "请填写目标机器上 .exe、.cmd、.bat 或 .py 文件的完整路径。");
                    if (!IsCurrentPage(generation)) return;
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
                if (!IsCurrentPage(generation)) return;
                if (!await DialogHelper.ToUiThreadAsync(window)) return;
                if (!IsCurrentPage(generation)) return;
                if (directory is null || !CanSetScriptPath(task, channelId, generation)) return;
                var includeSource = !VM.RdpEnabled || channelId.Length == 0;
                var entries = await Task.Run(() => ScriptPackageService.FindEntries(project, directory,
                    includeSubdirectories: true, includeOneDragonSource: includeSource, library: library));
                if (!IsCurrentPage(generation)) return;
                if (!await DialogHelper.ToUiThreadAsync(window)) return;
                if (!IsCurrentPage(generation)) return;
                if (!CanSetScriptPath(task, channelId, generation)) return;
                if (entries.Count == 0)
                {
                    useEntryDefaults = false;
                    path = await PickUnlistedScriptEntryAsync(project, directory, () => IsCurrentPage(generation));
                    if (!IsCurrentPage(generation)) return;
                }
                else
                {
                    path = await ChooseScriptEntryAsync(project, entries, directory, () => IsCurrentPage(generation));
                    if (!IsCurrentPage(generation)) return;
                }
            }

            if (!await DialogHelper.ToUiThreadAsync(window)) return;
            if (!IsCurrentPage(generation)) return;
            if (path is not null && CanSetScriptPath(task, channelId, generation) && task.ScriptPath == originalPath

                && remote == ScriptRunsOnRemoteHost(task))
            {
                if (!remote && !File.Exists(path)) throw new IOException($"找不到启动文件：{path}");
                if (project.Id == OneDragonInstallation.ProjectId && OneDragonInstallation.GetSourceRoot(path) is not null
                    && VM.RdpEnabled && channelId.Length > 0)
                {
                    if (!IsCurrentPage(generation)) return;
                    await DialogHelper.ShowMessageAsync("请选择 EXE 启动器", "一条龙源码运行可在本地执行组绑定。");
                    if (!IsCurrentPage(generation)) return;
                    return;
                }
                if (!IsCurrentPage(generation)) return;
                SetCatalogScriptPath(task, library, project, path, useEntryDefaults);
            }
        }
        catch (Exception ex)
        {
            FailureLog.Write("script-catalog.bind-directory", ex, channelId);
            if (!await DialogHelper.ToUiThreadAsync(window)) return;
            if (!IsCurrentPage(generation)) return;
            await DialogHelper.ShowMessageAsync("无法绑定脚本目录", ex.Message);
            if (!IsCurrentPage(generation)) return;
        }
        finally
        {
            var onUi = await DialogHelper.ToUiThreadAsync(window);
            var stillCurrent = IsCurrentPage(generation);
            if (onUi && _scriptFolderGeneration == generation && ReferenceEquals(_scriptFolderTask, task))
            {
                _scriptFolderTask = null;
                _scriptFolderGeneration = 0;
                if (stillCurrent) RefreshScriptSummary(EditorTask);
            }
        }
    }

    private static async Task<string?> PickUnlistedScriptEntryAsync(LaunchProject project, string directory,
        Func<bool>? isCurrent = null)
    {
        bool Current() => isCurrent?.Invoke() != false;
        if (!Current()) return null;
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
        if (!Current()) return null;
        if (result != ContentDialogResult.Primary) return null;
        var path = await DialogHelper.PickOpenFileAsync(
            ("脚本入口", ".exe"), ("脚本入口", ".cmd"), ("脚本入口", ".bat"), ("脚本入口", ".py"));
        if (!await DialogHelper.ToUiThreadAsync(window)) return null;
        if (!Current()) return null;
        return path is not null && ScriptPackageService.IsSupportedEntry(path) ? path : null;
    }

    private static async Task<string?> ChooseScriptEntryAsync(LaunchProject project, IReadOnlyList<string> entries,
        string directory, Func<bool>? isCurrent = null)
    {
        bool Current() => isCurrent?.Invoke() != false;
        if (!Current()) return null;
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
        if (!Current()) return null;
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

        if (ReferenceEquals(task, EditorTask)) SyncForm();
    }

    private async void OnInspectScriptPackage(object sender, RoutedEventArgs e)
    {
        var generation = _loadGeneration;
        var library = LaunchPresetStore.Library;
        if (!IsCurrentPage(generation) || LibraryBusy || LibraryOwner?.CanEditLibrary != true ||
            App.MainWindow is not { } window || EditorTask is not { } task || ScriptRunsOnRemoteHost(task) ||
            TaskCompatibilityGuard.IsLegacyMasTask(task) || FindScriptProject(task, library) is not { } project) return;

        using var lease = ScriptTransferGate.TryEnter();
        if (lease is null)
        {
            await ShowScriptPackageDialogAsync("脚本操作中", "请等待当前脚本操作完成。");
            return;
        }
        var channelId = task.ChannelId;
        var environment = LibraryEnvironment;
        var original = task.ScriptPath;
        var revision = library.Rev;
        var projectId = project.Id;
        using var transfer = new CancellationTokenSource(TimeSpan.FromMinutes(60));
        _scriptTransfer = transfer;
        _scriptTransferTask = task;
        bool CurrentTarget() => !transfer.IsCancellationRequested && ReferenceEquals(transfer, _scriptTransfer) &&
            CanSetScriptPath(task, channelId, generation) && LibraryOwner?.CanEditLibrary == true &&
            LibraryEnvironment == environment && !ScriptRunsOnRemoteHost(task) && task.ScriptPath == original &&
            library.Rev == revision && ReferenceEquals(library, LaunchPresetStore.Library) &&
            project.Id == projectId && ReferenceEquals(project, FindScriptProject(task, library));

        async Task<string?> ConfirmEntryAsync(IReadOnlyList<string> entries)
        {
            if (!await DialogHelper.ToUiThreadAsync(window) || !CurrentTarget()) return null;
            var list = new ListView { SelectionMode = ListViewSelectionMode.Single, MaxHeight = 240 };
            AutomationProperties.SetName(list, "已安装的脚本入口");
            foreach (var entry in entries)
                list.Items.Add(new ListViewItem { Tag = entry, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Content = new TextBlock { Text = entry, TextWrapping = TextWrapping.Wrap } });
            list.SelectedIndex = entries.Count == 1 ? 0 : -1;
            var dialog = new ContentDialog
            {
                Title = $"为 {project.Name} 选择已安装入口",
                Content = list,
                PrimaryButtonText = original.Length == 0 ? "填入任务草稿" : "替换草稿中的入口",
                IsPrimaryButtonEnabled = list.SelectedIndex >= 0,
                CloseButtonText = "取消",
                Style = (Style)Resources["ScriptCatalogDialogStyle"],
            };
            list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = list.SelectedIndex >= 0;
            var result = await DialogHelper.ShowAsync(dialog);
            if (!await DialogHelper.ToUiThreadAsync(window) || !CurrentTarget()) return null;
            return result == ContentDialogResult.Primary ? (list.SelectedItem as ListViewItem)?.Tag as string : null;
        }

        try
        {
            CancelScriptTransferButton.Content = "取消查找";
            ReportScriptTransfer("正在查找后台已安装的脚本入口…");
            var path = await VM.InspectPackageAsync(projectId, ConfirmEntryAsync, transfer.Token);
            if (!await DialogHelper.ToUiThreadAsync(window) || path == null || !CurrentTarget()) return;
            SetCatalogScriptPath(task, library, project, path);
        }
        catch (OperationCanceledException) when (transfer.IsCancellationRequested)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.script-catalog.inspect-cancel.569d5561", handledRoute: true);
        }
        catch (Exception error)
        {
            if (await DialogHelper.ToUiThreadAsync(window) && !transfer.IsCancellationRequested &&
                IsCurrentPage(generation) && IsEditorTarget(task))
            {
                if (CurrentTarget())
                    FailureLog.Write("script-catalog.inspect-package", code: error.HResult, localOnly: true, coalesce: true);
                await ShowScriptPackageDialogAsync("未能使用已安装入口", error is InvalidOperationException
                    ? error.Message : "请核对后台连接和安装目录后重新查找。");
            }
        }
        finally
        {
            if (await DialogHelper.ToUiThreadAsync(window) && ReferenceEquals(transfer, _scriptTransfer))
            {
                _scriptTransfer = null;
                _scriptTransferTask = null;
                CancelScriptTransferButton.Content = "取消下载";
                if (IsCurrentPage(generation)) RefreshScriptSummary(EditorTask);
            }
        }
    }

    private void OnManageScriptPackage(object sender, RoutedEventArgs e) => _ = TransferScriptAsync();

    private async void OnScriptMirrorChyanClick(object sender, RoutedEventArgs e)
    {
        var generation = _loadGeneration;
        if (!IsCurrentPage(generation)) return;
        var enabled = ScriptMirrorChyanCheckBox.IsChecked == true;
        var previous = VM.ScriptPreferMirrorChyan;
        if (previous == enabled) return;
        var correlation = Guid.NewGuid().ToString("N")[..12];
        ScriptMirrorChyanCheckBox.IsEnabled = false;
        try { await VM.SetScriptPreferMirrorChyanAsync(enabled, correlation); }
        catch (Exception error)
        {
            if (!IsCurrentPage(generation)) return;
            if (error is not OperationCanceledException { CancellationToken.IsCancellationRequested: true })
                FailureLog.Write("script-catalog.save-mirror", code: error.HResult, localOnly: true, coalesce: true);
            ScriptMirrorChyanCheckBox.IsChecked = previous;
            ShowToggleNotice("镜像偏好尚未确认。" + error.Message, "知道了", null);
        }
        finally
        {
            if (IsCurrentPage(generation)) RefreshScriptSummary(EditorTask);
        }
    }

    private void OnCancelScriptTransfer(object sender, RoutedEventArgs e) => _scriptTransfer?.Cancel();

    private async Task TransferScriptAsync()
    {
        var library = LaunchPresetStore.Library;
        if (App.MainWindow is not { } window || EditorTask is not { } task || FindScriptProject(task, library) is not { } project
            || !VM.CanEdit || _scriptTransfer is not null || _scriptFolderTask is not null) return;

        var generation = _loadGeneration;
        if (!IsEditorTarget(task)) return;
        using var packageLease = ScriptTransferGate.TryEnter();
        if (packageLease is null)
        {
            await DialogHelper.ShowMessageAsync("脚本传输中", "请等待当前下载或更新完成。");
            return;
        }
        var update = task.HasScriptPath;
        var tryMirror = VM.ScriptPreferMirrorChyan && project.MirrorChyanRid.Length > 0;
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

        var original = task.ScriptPath;
        var selected = update ? original : null;
        var environment = LibraryEnvironment;
        using var transfer = new CancellationTokenSource(TimeSpan.FromMinutes(60));
        _scriptTransfer = transfer;
        _scriptTransferTask = task;
        bool CurrentTarget() => !transfer.IsCancellationRequested && IsCurrentPage(generation) && IsEditorTarget(task) &&
            ReferenceEquals(transfer, _scriptTransfer) && task.ScriptPath == original && task.ScriptProjectId == project.Id &&
            LibraryEnvironment == environment && !ScriptRunsOnRemoteHost(task);
        var progress = new Progress<Yomori.Contracts.PackageView>(p =>
        {
            if (CurrentTarget()) ReportScriptTransfer(p.Message, p.Percent);
        });
        try
        {
            if (update && await ShowScriptPackageDialogAsync("核对已安装脚本", $"允许后台核对 {project.Name} 的版本和入口？{Environment.NewLine}{original}",
                "取消", "检查更新") != ContentDialogResult.Primary) return;
            if (!CurrentTarget()) return;
            ReportScriptTransfer("正在核对后台脚本目录和版本…");
            var result = await VM.ManagePackageAsync(project.Id, selected, null, progress, transfer.Token);
            if (!CurrentTarget()) return;
            if (result.Phase == "preview")
            {
                var location = update ? original : result.Installed == null ? "由后台创建独立安装目录" : "后台已管理的安装目录";
                var content = string.Join(Environment.NewLine, project.Name + " · " + result.Version, result.Source, location,
                    "替换程序后需要重新核对执行权限。不会启动脚本。");
                if (await ShowScriptPackageDialogAsync(result.Installed == null ? "下载脚本？" : "在原目录更新脚本？", content,
                    "取消", "确认") != ContentDialogResult.Primary || !CurrentTarget()) return;
                result = await VM.ManagePackageAsync(project.Id, selected, result, progress, transfer.Token);
            }
            if (!CurrentTarget()) return;
            if (result.Phase == "manual")
            {
                var paths = await VM.PackageEntriesAsync(result);
                if (!CurrentTarget() || paths.Length != 1) return;
                if (await ShowScriptPackageDialogAsync("需要手动安装", result.Message, "关闭", "打开保存目录") == ContentDialogResult.Primary
                    && CurrentTarget()) VM.OpenDirectory(paths[0]);
                return;
            }
            if (!update && result.Phase is "installed" or "updated" or "checked" && result.Programs is { Length: > 0 })
            {
                var paths = await VM.PackageEntriesAsync(result);
                if (!CurrentTarget() || paths.Length == 0) return;
                var path = await ChooseScriptEntryAsync(project, paths, Path.GetDirectoryName(paths[0])!, CurrentTarget);
                if (path == null || !CurrentTarget()) return;
                SetCatalogScriptPath(task, library, project, path);
            }
            if (IsCurrentPage(generation)) await ShowScriptPackageDialogAsync(project.Name, result.Message);
        }
        catch (OperationCanceledException) when (transfer.IsCancellationRequested)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.script-catalog.transfer-cancel.9d1259fc", handledRoute: true);
            if (IsCurrentPage(generation)) VM.AppendLog("已请求取消脚本传输，请核对后台的实际安装状态。");
        }
        catch (Exception error)
        {
            if (IsCurrentPage(generation))
            {
                if (CurrentTarget())
                    FailureLog.Write("script-catalog.transfer-package", code: error.HResult, localOnly: true, coalesce: true);
                await ShowScriptPackageDialogAsync("脚本操作未完成",
                error is InvalidOperationException ? error.Message : "请核对后台连接和脚本目录，勿重复安装。");
            }
        }
        finally
        {
            if (ReferenceEquals(_scriptTransfer, transfer))
            {
                _scriptTransfer = null;
                _scriptTransferTask = null;
                if (IsCurrentPage(generation)) RefreshScriptSummary(EditorTask);
            }
        }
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
        var generation = _loadGeneration;
        var result = await ShowScriptPackageDialogAsync(title, message,
            closeText: "关闭", primaryText: primaryText);
        if (!await DialogHelper.ToUiThreadAsync(window)) return;
        if (result == ContentDialogResult.Primary && IsCurrentPage(generation)) OpenScriptDownloadPage(page);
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
