using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.Services;
using Yomori.Views.Controls;

namespace Yomori.Views;

public sealed record ScriptCatalogBadge(string Label, string Description, Brush Color);

public sealed record ScriptCatalogItem(LaunchProject Project, string Metadata, ScriptCatalogBadge[] Badges, ImageSource? Icon)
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

    private static LaunchProject? FindScriptProject(TaskConfig? task) => task is { IsScriptTask: true, ScriptProjectId: { } id }
        ? LaunchPresetStore.Library.Projects.FirstOrDefault(project => project.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
        : null;

    private static string FrameworkName(LaunchProject project) => project.Frontend switch
    {
        "oks" => "ok-script",
        "mfaa" or "mxu" or "picli" or "mfw" => "MaaFramework · " +
            LaunchPresetResolver.FindFrontend(LaunchPresetStore.Library, project.Frontend)?.Name,
        _ when project.Id is "maaend" or "man" => "MaaFramework",
        _ => "独立项目",
    };

    private static ScriptCatalogBadge[] ScriptCompatibilityBadges(LaunchProject project, bool remote,
        Brush success, Brush warning, Brush danger)
    {
        var resolution = LaunchPresetResolver.ForProject(LaunchPresetStore.Library, project, scriptPath: null);
        var log = project.Log ?? resolution.Frontend?.Log;
        var hasLaunchPreset = project.Commands.Count > 0 || resolution.Frontend?.Commands.Count > 0;
        var hasAutoDownload = !remote && ScriptPackageService.GetSource(project) is not null;
        var logBadge = log switch
        {
            not { Enabled: true, Dirs.Count: > 0 } => new ScriptCatalogBadge("日志", "日志未适配", danger),
            _ when project.Log is not null && LaunchLogConfidences.Normalize(log.Confidence) is
                LaunchLogConfidences.Measured or LaunchLogConfidences.Source =>
                new ScriptCatalogBadge("日志", "日志深度适配", success),
            _ => new ScriptCatalogBadge("日志", "日志基础适配", warning),
        };

        return new[]
        {
            new ScriptCatalogBadge("启动", hasLaunchPreset ? "启动参数已适配" : "启动参数需手动配置",
                hasLaunchPreset ? success : warning),
            logBadge,
            new ScriptCatalogBadge("下载", hasAutoDownload ? "已适配自动下载" : "从上游页面下载",
                hasAutoDownload ? success : warning),
        };
    }

    private async void OnAddScriptTaskClick(object sender, RoutedEventArgs e)
    {
        if (_scriptCatalogOpen || !_isPageLoaded || !VM.CanEdit || App.MainWindow is not { } window
            || VM.SelectedScope is not { CanAddTask: true } scope) return;

        var remote = ScriptRunsOnRemoteHost(scope.Id);
        var theme = Application.Current.Resources;
        var success = (Brush)theme["YomoriSuccessBrush"];
        var warning = (Brush)theme["YomoriWarningBrush"];
        var danger = (Brush)theme["YomoriDangerSemanticBrush"];
        var catalog = LaunchPresetStore.Library.Projects.OrderBy(project => project.Game)
            .ThenBy(project => project.Name)
            .Select(project => new ScriptCatalogItem(project, $"{project.Game} · {FrameworkName(project)}",
                ScriptCompatibilityBadges(project, remote, success, warning, danger),
                ScriptProjectIcons.ForProject(project.Id))).ToArray();
        var search = new TextBox { PlaceholderText = "搜索游戏、脚本或框架" };
        AutomationProperties.SetName(search, "搜索游戏、脚本或框架");
        var list = new GridView
        {
            SelectionMode = ListViewSelectionMode.Single,
            ItemsPanel = (ItemsPanelTemplate)Resources["ScriptCatalogItemsPanel"],
            ItemContainerStyle = (Style)Resources["ScriptCatalogItemStyle"],
            ItemTemplate = (DataTemplate)Resources["ScriptCatalogItemTemplate"],
            Height = Math.Clamp(XamlRoot.Size.Height - 220, 165, 364),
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
        var content = new StackPanel { Spacing = 12, Width = Math.Clamp(XamlRoot.Size.Width - 96, 240, 660) };
        content.Children.Add(search);
        content.Children.Add(results);
        var dialog = new ContentDialog
        {
            Title = "选择脚本",
            PrimaryButtonText = "选择并加入队列",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
            Content = content,
            Style = (Style)Resources["ScriptCatalogDialogStyle"],
        };
        dialog.Resources["ContentDialogMaxWidth"] = 740d;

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
            var selected = list.SelectedItem as ScriptCatalogItem;
            var matches = catalog.Where(item => words.All(word =>
                item.SearchText.Contains(word, StringComparison.OrdinalIgnoreCase))).ToArray();
            list.ItemsSource = matches;
            if (selected is not null && matches.Contains(selected)) list.SelectedItem = selected;
            noResults.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            SizeColumns();
        }

        list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = list.SelectedItem is ScriptCatalogItem;
        list.Loaded += (_, _) => SizeColumns();
        list.SizeChanged += (_, _) => SizeColumns();
        search.TextChanged += (_, _) => Filter();
        dialog.Opened += (_, _) =>
        {
            SizeColumns();
            search.Focus(FocusState.Programmatic);
        };
        Filter();

        _scriptCatalogOpen = true;
        try
        {
            var result = await DialogHelper.ShowAsync(dialog);
            await DialogHelper.ToUiThreadAsync(window);
            if (result == ContentDialogResult.Primary
                && list.SelectedItem is ScriptCatalogItem { Project: var project }
                && _isPageLoaded && VM.SelectedScope?.Id == scope.Id
                && VM.AddTaskRelativeToSelection(TaskKinds.Script, project, append: true) is { } task)
            {
                RecordAddedTask(task);
                TaskList.ScrollIntoView(task);
            }
        }
        catch (Exception ex)
        {
            await DialogHelper.ToUiThreadAsync(window);
            if (_isPageLoaded) await DialogHelper.ShowMessageAsync("无法添加脚本", ex.Message);
        }
        finally
        {
            await DialogHelper.ToUiThreadAsync(window);
            _scriptCatalogOpen = false;
        }
    }

    private void RefreshScriptSummary(TaskConfig? task)
    {
        var project = FindScriptProject(task);
        ScriptSummaryCard.Visibility = project is not null ? Visibility.Visible : Visibility.Collapsed;
        LegacyScriptPathRow.Visibility = project is null ? Visibility.Visible : Visibility.Collapsed;
        if (project is null || task is null) return;

        var resolution = LaunchPresetResolver.ForProject(LaunchPresetStore.Library, project, task.ScriptPath);
        var log = project.Log ?? resolution.Frontend?.Log;
        ScriptProjectName.Text = project.Name;
        ScriptProjectMeta.Text = $"{project.Game} · {FrameworkName(project)}";
        if (log is { Enabled: true } && log.Dirs.Count > 0)
        {
            ScriptProjectMeta.Text += $"\n推荐日志 · {log.Dirs[0]}\\{log.Pattern}";
        }

        var remote = ScriptRunsOnRemoteHost(task);
        ScriptDirectoryText.Text = task.HasScriptPath ? task.ScriptPath : "待配置 · 选择脚本目录或下载后即可配置运行";
        ScriptFolderButton.Content = remote ? "填写远端路径" : task.HasScriptPath ? "更换目录" : "选择目录";
        var transferringTask = ReferenceEquals(task, _scriptTransferTask);
        var canManage = VM.CanEdit && _scriptTransfer is null && _scriptFolderTask is null;
        ScriptFolderButton.IsEnabled = canManage;
        ScriptPackageButton.IsEnabled = canManage;
        ScriptMirrorChyanCheckBox.IsEnabled = canManage;
        ScriptMirrorChyanCheckBox.IsChecked = VM.Config.PreferMirrorChyanForScripts;
        ScriptPackageButton.Content = task.HasScriptPath ? "检查更新" : "下载";
        var viaMirror = VM.Config.PreferMirrorChyanForScripts && project.MirrorChyanRid.Length > 0;
        ToolTipService.SetToolTip(ScriptPackageButton, viaMirror
            ? (remote ? "打开 Mirror 酱项目页" : "通过 Mirror 酱检查更新或下载")
            : remote || !task.HasScriptPath && ScriptPackageService.GetSource(project) is null
                ? (task.HasScriptPath ? "打开上游页面查看版本" : "打开上游下载页")
                : null);
        CancelScriptTransferButton.Visibility = transferringTask ? Visibility.Visible : Visibility.Collapsed;
        ScriptTransferProgress.Visibility = transferringTask ? Visibility.Visible : Visibility.Collapsed;
        ScriptTransferProgress.IsIndeterminate = _scriptTransferPercent <= 0;
        ScriptTransferProgress.Value = _scriptTransferPercent;
        ScriptTransferStatus.Text = transferringTask ? _scriptTransferStatus : string.Empty;
        ScriptTransferStatus.Visibility = transferringTask ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool ScriptRunsOnRemoteHost(TaskConfig task) => ScriptRunsOnRemoteHost(task.ChannelId);

    private bool ScriptRunsOnRemoteHost(string channelId)
    {
        var channel = VM.Config.Rdp.Channels.FirstOrDefault(item =>
            string.Equals(item.Id, channelId, StringComparison.OrdinalIgnoreCase));
        return VM.RdpSettings.Enabled && channel is not null && !RdpTargets.IsLocal(channel.Host);
    }

    private bool CanSetScriptPath(TaskConfig task, string channelId) =>
        _isPageLoaded && VM.CanEdit && VM.Tasks.Contains(task) && task.IsScriptTask && task.ChannelId == channelId;

    private async void OnChooseScriptDirectory(object sender, RoutedEventArgs e)
    {
        if (_scriptFolderTask is not null || _scriptTransfer is not null
            || App.MainWindow is not { } window || VM.SelectedTask is not { } task
            || FindScriptProject(task) is not { } project || !VM.CanEdit) return;

        var channelId = task.ChannelId;
        var originalPath = task.ScriptPath;
        var remote = ScriptRunsOnRemoteHost(task);
        _scriptFolderTask = task;
        try
        {
            RefreshScriptSummary(task);
            string? path;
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
                await DialogHelper.ToUiThreadAsync(window);
                if (result != ContentDialogResult.Primary) return;
                path = box.Text.Trim().Trim('"');
                if (!Path.IsPathFullyQualified(path) || !Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    await DialogHelper.ShowMessageAsync("路径格式不正确", "请填写目标机器上可执行文件的完整路径。");
                    return;
                }
            }
            else
            {
                var directory = await DialogHelper.PickFolderAsync();
                await DialogHelper.ToUiThreadAsync(window);
                if (directory is null || !CanSetScriptPath(task, channelId)) return;
                var entries = await Task.Run(() => ScriptPackageService.FindEntries(project, directory, includeSubdirectories: true));
                await DialogHelper.ToUiThreadAsync(window);
                if (!CanSetScriptPath(task, channelId)) return;
                path = await ChooseScriptEntryAsync(project, entries, directory);
            }

            await DialogHelper.ToUiThreadAsync(window);
            if (path is not null && CanSetScriptPath(task, channelId) && task.ScriptPath == originalPath
                && remote == ScriptRunsOnRemoteHost(task))
            {
                if (!remote && !File.Exists(path)) throw new IOException($"找不到启动文件：{path}");
                SetCatalogScriptPath(task, project, path);
            }
        }
        catch (Exception ex)
        {
            await DialogHelper.ToUiThreadAsync(window);
            if (_isPageLoaded) await DialogHelper.ShowMessageAsync("无法绑定脚本目录", ex.Message);
        }
        finally
        {
            await DialogHelper.ToUiThreadAsync(window);
            _scriptFolderTask = null;
            if (_isPageLoaded) RefreshScriptSummary(VM.SelectedTask);
        }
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
        foreach (var entry in entries) list.Items.Add(new ListViewItem { Tag = entry, Content = Path.GetRelativePath(directory, entry) });
        list.SelectedIndex = 0;
        var result = await DialogHelper.ShowAsync(new ContentDialog
        {
            Title = "选择运行入口",
            Content = list,
            PrimaryButtonText = "绑定入口",
            CloseButtonText = "取消",
        });
        await DialogHelper.ToUiThreadAsync(window);
        return result == ContentDialogResult.Primary ? (list.SelectedItem as ListViewItem)?.Tag as string : null;
    }

    private void SetCatalogScriptPath(TaskConfig task, LaunchProject project, string path)
    {
        var profile = ScriptRunsOnRemoteHost(task) ? new LauncherProfile() : LaunchPresetStore.BuildProfile(path);
        var resolution = LaunchPresetResolver.ForProject(LaunchPresetStore.Library, project, path);
        var log = LaunchPresetResolver.ResolveLog(LaunchPresetStore.Library, resolution, profile, path,
            useKnownLogLocation: true);
        var options = LaunchPresetResolver.BuildChoices(resolution, profile, out _).Where(choice => choice.Verified).ToList();
        var oldPath = task.ScriptPath;
        var useDefaults = oldPath.Length == 0 && !task.UseArgs && string.IsNullOrWhiteSpace(task.Args)
                          && task.LaunchPresetId.Length == 0;
        var previous = _suppressExternalLogEvents;
        _suppressExternalLogEvents = true;
        try
        {
            task.ScriptPath = path;
            if (useDefaults && LaunchPresetResolver.Primary(options) is { } primary)
            {
                LaunchPresetResolver.Apply(primary, task, applyRecommended: true, log, LaunchPresetStore.Library.Rev);
            }
            else if (oldPath.Length == 0 || task.ExternalLogPresetId.Length > 0)
            {
                LaunchPresetResolver.ApplyLog(task, log, LaunchPresetStore.Library.Rev, clearMissingDirectory: true);
            }
        }
        finally
        {
            _suppressExternalLogEvents = previous;
        }

        if (ReferenceEquals(task, VM.SelectedTask)) SyncForm();
    }

    private void OnManageScriptPackage(object sender, RoutedEventArgs e) => _ = TransferScriptAsync();

    private void OnScriptMirrorChyanClick(object sender, RoutedEventArgs e)
    {
        VM.Config.PreferMirrorChyanForScripts = ScriptMirrorChyanCheckBox.IsChecked == true;
        RefreshScriptSummary(VM.SelectedTask);
    }

    private void OnCancelScriptTransfer(object sender, RoutedEventArgs e) => _scriptTransfer?.Cancel();

    private async Task TransferScriptAsync()
    {
        if (App.MainWindow is not { } window || VM.SelectedTask is not { } task || FindScriptProject(task) is not { } project
            || !VM.CanEdit || _scriptTransfer is not null || _scriptFolderTask is not null) return;

        var update = task.HasScriptPath;
        var viaMirror = VM.Config.PreferMirrorChyanForScripts && project.MirrorChyanRid.Length > 0;
        var page = viaMirror ? MirrorChyanUpdate.ScriptPage(project.MirrorChyanRid) : ScriptPackageService.DownloadPage(project);
        if (ScriptRunsOnRemoteHost(task) || !viaMirror && !update && ScriptPackageService.GetSource(project) is null)
        {
            OpenScriptDownloadPage(page);
            return;
        }

        var originalPath = task.ScriptPath;
        var channelId = task.ChannelId;
        using var transfer = new CancellationTokenSource(TimeSpan.FromMinutes(60));
        _scriptTransfer = transfer;
        _scriptTransferTask = task;
        var token = transfer.Token;
        string? download = null;
        var keepDownload = false;
        var stage = "";
        var installedText = string.Empty;
        try
        {
            ScriptInstalledVersion? installed = null;
            if (update)
            {
                ReportScriptTransfer("正在读取已安装版本…");
                installed = await Task.Run(() => ScriptInstalledVersion.Read(project, originalPath), token);
                await DialogHelper.ToUiThreadAsync(window);
                token.ThrowIfCancellationRequested();
                if (!CanSetScriptPath(task, channelId) || task.ScriptPath != originalPath) return;
                installedText = installed switch
                {
                    null => "此安装目录没有可识别的版本信息。",
                    { CanCompare: true } => $"本地版本 · {installed.Value}（{installed.Origin}）",
                    _ => $"本地版本参考 · {installed.Value}（{installed.Origin}）",
                };
            }

            var versionSource = viaMirror ? "Mirror 酱" : "上游";
            ReportScriptTransfer($"正在查询{versionSource}版本…");
            var network = UpdateNetworkSettings.FromConfig(VM.Config);
            ScriptPackageService.Release? latest = null;
            MirrorChyanUpdate.ScriptRelease? mirror = null;
            string? mirrorError = null;
            if (viaMirror)
                (mirror, mirrorError) = await MirrorChyanUpdate.QueryScriptAsync(project.MirrorChyanRid, network, cdk: null, token);
            else
                latest = await ScriptPackageService.GetLatestAsync(project, network, token);
            await DialogHelper.ToUiThreadAsync(window);
            token.ThrowIfCancellationRequested();
            if (!CanSetScriptPath(task, channelId) || task.ScriptPath != originalPath) return;

            var availableVersion = mirror?.Version ?? latest?.Version;
            if (installed is { CanCompare: true } && ScriptInstalledVersion.Normalize(installed.Value) is { } currentVersion
                && ScriptInstalledVersion.NormalizeRelease(project, availableVersion) is { } publishedVersion)
            {
                var comparison = UpdateService.CompareVersions(currentVersion, publishedVersion);
                if (comparison >= 0)
                {
                    await ShowScriptPackageDialogAsync(comparison == 0 ? "已是当前版本" : "本地版本较新",
                        $"{project.Name}\n{installedText}\n{versionSource}版本 · {availableVersion}");
                    return;
                }
            }

            var package = latest?.Package;
            var cdk = mirror is null ? null : MirrorChyanUpdate.ReadCdk();
            if (viaMirror && (mirror is null || string.IsNullOrEmpty(cdk)))
            {
                var message = mirror is null ? mirrorError ?? "未查到 Mirror 酱发布版本。"
                    : $"Mirror 酱版本 · {mirror.Version}\n请在设置的「版本更新」中保存 Mirror 酱 CDK，或打开项目页。";
                VM.AppendLog($"[脚本] {project.Name} · {message.Replace('\n', ' ')}");
                await OfferScriptDownloadPageAsync(page, update ? $"{installedText}\n{message}" : message,
                    update ? "检查更新" : "通过 Mirror 酱下载", "打开 Mirror 酱项目页");
                return;
            }

            if (mirror is null && package is null)
            {
                var published = latest is null ? "未查到可比对的上游发布版本。" : $"上游版本 · {latest.Version}";
                var message = update ? $"{installedText}\n{published}" : "上游目前没有匹配的发布包。";
                await OfferScriptDownloadPageAsync(page, message, update ? "检查更新" : "无法自动获取脚本",
                    update ? "打开上游页面" : "打开下载页");
                return;
            }

            string? folder;
            string? installedEntry = null;
            if (update)
            {
                installedEntry = ScriptPackageService.InstalledEntryPath(originalPath);
                folder = Path.GetDirectoryName(installedEntry)!;
                const string archiveDescription = "压缩包会覆盖原目录中的同名文件，任务启动路径保持不变。";
                var updateDescription = mirror is not null
                    ? $"将通过 Mirror 酱下载完整脚本包。{archiveDescription}安装包保存后可手动运行。"
                    : package!.IsArchive
                    ? archiveDescription
                    : "安装包将保存到现有脚本目录，可手动运行。";
                var confirmation = await ShowScriptPackageDialogAsync($"下载 {project.Name} {availableVersion}",
                    $"{installedText}\n{updateDescription}\n现有启动路径 · {installedEntry}", closeText: "取消", primaryText: "下载");
                await DialogHelper.ToUiThreadAsync(window);
                if (confirmation != ContentDialogResult.Primary) return;
            }
            else
            {
                token.ThrowIfCancellationRequested();
                ReportScriptTransfer("请选择保存目录…");
                folder = await DialogHelper.PickFolderAsync();
                await DialogHelper.ToUiThreadAsync(window);
            }

            if (folder is null || !CanSetScriptPath(task, channelId) || task.ScriptPath != originalPath) return;
            token.ThrowIfCancellationRequested();

            string? expectedSha256 = null;
            if (mirror is not null)
            {
                ReportScriptTransfer("正在获取 Mirror 酱下载地址…");
                var (delivery, error) = await MirrorChyanUpdate.QueryScriptAsync(project.MirrorChyanRid, network, cdk,
                    token, mirror.WindowsPackage);
                await DialogHelper.ToUiThreadAsync(window);
                token.ThrowIfCancellationRequested();
                if (!CanSetScriptPath(task, channelId) || task.ScriptPath != originalPath) return;
                if (delivery is not { Url: { } url, Sha256: { } sha256 })
                    throw new IOException(error ?? "无法获取 Mirror 酱下载地址。");
                if (!string.Equals(delivery.Version, mirror.Version, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Mirror 酱发布了新版本，请重新检查后下载。");
                package = new ScriptPackageService.Package(delivery.Version, "mirror-script.download", url);
                expectedSha256 = sha256;
            }
            if (package is null) return;

            stage = Path.Combine(folder, ".yomori-script-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            download = Path.Combine(stage, package.Name);
            var progressClock = Stopwatch.StartNew();
            long lastProgressTick = -250;
            var dispatcher = window.DispatcherQueue;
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

            ReportScriptTransfer(viaMirror ? $"正在通过 Mirror 酱下载 {project.Name}…" : $"正在下载 {package.Name}…");
            var result = await UpdateService.DownloadAsync(package.Url, download, network, progress, token,
                timeout: TimeSpan.FromMinutes(60), expectedSha256: expectedSha256);
            await DialogHelper.ToUiThreadAsync(window);
            isDownloading = false;
            token.ThrowIfCancellationRequested();
            if (!result.Ok) throw new IOException(result.Message);
            if (!CanSetScriptPath(task, channelId) || task.ScriptPath != originalPath) return;

            if (viaMirror)
            {
                var name = ScriptPackageService.MirrorPackageName(project, package.Version, download)
                    ?? throw new IOException("此脚本包的格式需要从 Mirror 酱项目页手动处理。");
                package = package with { Name = name };
                var namedDownload = Path.Combine(stage, name);
                File.Move(download, namedDownload);
                download = namedDownload;
            }

            if (!package.IsArchive)
            {
                var target = AvailableDownloadPath(folder, package.Name);
                File.Move(download, target);
                var installHint = update
                    ? "请运行安装包。若安装位置有变化，可在第三列更换目录。"
                    : "安装完成后在第三列选择脚本目录。";
                var resultAction = await ShowScriptPackageDialogAsync("安装包已下载",
                    $"{installHint}\n{target}", closeText: "关闭", primaryText: "打开保存目录");
                await DialogHelper.ToUiThreadAsync(window);
                if (resultAction == ContentDialogResult.Primary) VM.OpenDirectory(folder);
                return;
            }

            ReportScriptTransfer("正在解压并检查脚本入口…");
            var extracted = Path.Combine(stage, "extracted");
            var entries = await ScriptPackageService.ExtractAsync(project, package, download, extracted, token,
                writeVersionMarker: !update);
            await DialogHelper.ToUiThreadAsync(window);
            token.ThrowIfCancellationRequested();
            if (!CanSetScriptPath(task, channelId) || task.ScriptPath != originalPath || ScriptRunsOnRemoteHost(task)) return;

            if (installedEntry is not null)
            {
                ReportScriptTransfer("正在覆盖原目录…");
                await Task.Run(() => ScriptPackageService.ApplyArchiveUpdate(project, package, extracted, installedEntry, stage, token), token);
                await DialogHelper.ToUiThreadAsync(window);
                VM.AppendLog($"[脚本] {project.Name} 已在原目录更新至 {package.Version}。");
                if (_isPageLoaded)
                    await ShowScriptPackageDialogAsync("脚本已更新", $"{project.Name} · {package.Version}\n启动路径 · {installedEntry}");
                return;
            }

            if (entries.Count == 0) throw new IOException("发布包中没有找到适配的启动入口。");
            var path = await ChooseScriptEntryAsync(project, entries, extracted);
            await DialogHelper.ToUiThreadAsync(window);
            if (path is not null && CanSetScriptPath(task, channelId) && task.ScriptPath == originalPath
                && !ScriptRunsOnRemoteHost(task) && !token.IsCancellationRequested)
            {
                if (!File.Exists(path)) throw new IOException($"找不到启动文件：{path}");
                var destination = AvailableDownloadPath(folder, Path.GetFileNameWithoutExtension(package.Name));
                var relativeEntry = Path.GetRelativePath(extracted, path);
                Directory.Move(extracted, destination);
                SetCatalogScriptPath(task, project, Path.Combine(destination, relativeEntry));
            }
        }
        catch (OperationCanceledException)
        {
            await DialogHelper.ToUiThreadAsync(window);
            VM.AppendLog($"[脚本] {project.Name} 下载已取消或超时。");
        }
        catch (Exception ex)
        {
            await DialogHelper.ToUiThreadAsync(window);
            var message = ex.Message;
            if (ex is ScriptPackageService.UpdateRollbackException)
            {
                keepDownload = true;
                VM.AppendLog($"[脚本] {project.Name} · {message.Replace('\n', ' ')}");
                if (_isPageLoaded) await ShowScriptPackageDialogAsync("部分更新文件未能恢复", message);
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
                    message += $"\n下载包位于 {download}\n{saveError.Message}";
                }
            }
            if (!token.IsCancellationRequested)
                await OfferScriptDownloadPageAsync(page, update ? $"{installedText}\n{message}".TrimStart() : message,
                    primaryText: viaMirror ? "打开 Mirror 酱项目页" : "打开下载页");
        }
        finally
        {
            if (!keepDownload && stage.Length > 0)
            {
                try { await Task.Run(() => Directory.Delete(stage, recursive: true)); }
                catch (Exception ex)
                {
                    await DialogHelper.ToUiThreadAsync(window);
                    VM.AppendLog($"[脚本] 无法清理下载包：{ex.Message}");
                }
            }
            await DialogHelper.ToUiThreadAsync(window);
            _scriptTransfer = null;
            _scriptTransferTask = null;
            if (_isPageLoaded) RefreshScriptSummary(VM.SelectedTask);
        }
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
        if (_isPageLoaded) RefreshScriptSummary(VM.SelectedTask);
    }

    private async Task OfferScriptDownloadPageAsync(string page, string message, string title = "无法自动获取脚本",
        string primaryText = "打开下载页")
    {
        if (!_isPageLoaded || App.MainWindow is not { } window) return;
        var result = await ShowScriptPackageDialogAsync(title, message,
            closeText: "关闭", primaryText: primaryText);
        await DialogHelper.ToUiThreadAsync(window);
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
