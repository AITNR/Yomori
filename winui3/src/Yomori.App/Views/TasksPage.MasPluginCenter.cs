using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text.Json;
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

namespace Yomori.Views;

public sealed partial class TasksPage
{
    private void OnMasVersionButtonLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not DropDownButton button || button.Flyout is not null) return;
        var stable = new ToggleMenuFlyoutItem();
        var preview = new ToggleMenuFlyoutItem();
        var menu = new MenuFlyout();
        menu.Items.Add(stable);
        menu.Items.Add(preview);
        button.Flyout = menu;
        MasPluginCard? observed = null;

        void UpdateLabels()
        {
            if (observed is not { } card) return;
            stable.IsChecked = !card.Preview;
            preview.IsChecked = card.Preview;
            stable.Text = card.CandidateFor(false) is { } released ? $"正式版 · {released.Version}" : "正式版";
            preview.Text = card.CandidateFor(true) is { } beta ? $"测试版 · {beta.Version}" : "测试版";
        }

        void Changed(object? _, System.ComponentModel.PropertyChangedEventArgs __) => UpdateLabels();
        void StopObserving()
        {
            if (observed is not null) observed.PropertyChanged -= Changed;
            observed = null;
        }

        menu.Opened += (_, _) =>
        {
            StopObserving();
            if (button.Tag is not MasPluginCard card) return;
            observed = card;
            card.PropertyChanged += Changed;
            UpdateLabels();
            card.Read(card);
        };
        menu.Closed += (_, _) => StopObserving();
        button.Unloaded += (_, _) => StopObserving();
        stable.Click += (_, _) => { if (button.Tag is MasPluginCard card) card.Choose(card, false); };
        preview.Click += (_, _) => { if (button.Tag is MasPluginCard card) card.Choose(card, true); };
    }

    private async Task ShowMasPluginCenterAsync(TaskConfig? managementTask)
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
            FailureLog.Write("mas.catalog.no-xaml-root", level: FailureLog.Level.Warning);
            return;
        }

        var viewport = dialogRoot.Size;
        var channelId = LibraryOwner is not null ? LibraryEnvironment : managementTask?.ChannelId ?? scope!.Id;
        var remote = ScriptRunsOnRemoteHost(channelId);
        var mainSession = IsControllerMainMasSession(channelId);
        bool IsCurrent() => _isPageLoaded && VM.CanEdit &&
            (managementTask is not null ? IsMasHostTarget(managementTask) :
                LibraryOwner is not null ? LibraryEnvironment == channelId :
                VM.SelectedScope is { CanAddTask: true } selected && selected.Id == scope?.Id);
        var network = UpdateNetworkSettings.FromConfig(VM.Config);
        var theme = Application.Current.Resources;
        var search = new TextBox { PlaceholderText = "搜索插件或包名" };
        AutomationProperties.SetName(search, search.PlaceholderText);
        var adaptationStatus = new TextBlock
        {
            Foreground = (Brush)theme["YomoriTextSecondaryBrush"], TextWrapping = TextWrapping.Wrap,
            MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var searchControls = new StackPanel { Spacing = 6 };
        var officialPreviewButton = new Button
        {
            Content = "官方安装预检",
            Visibility = Visibility.Collapsed,
        };
        AutomationProperties.SetName(officialPreviewButton, "AUTO-MAS 官方只读安装预检");
        var searchRow = new Grid { ColumnSpacing = 8 };
        searchRow.ColumnDefinitions.Add(new ColumnDefinition());
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(officialPreviewButton, 1);
        searchRow.Children.Add(search);
        searchRow.Children.Add(officialPreviewButton);
        searchControls.Children.Add(searchRow);
        var localWheel = new Button
        {
            Content = "安装本地 WHEEL",
            Visibility = remote || managementTask is not null ? Visibility.Collapsed : Visibility.Visible,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        AutomationProperties.SetName(localWheel, "安装本地社区插件 WHEEL 文件");
        searchControls.Children.Add(localWheel);
        searchControls.Children.Add(adaptationStatus);
        var dialogContentWidth = Math.Clamp(viewport.Width - 96, 240, 660);
        var content = new StackPanel { Spacing = 12, Width = dialogContentWidth };
        content.Children.Add(searchControls);
        var plugins = new GridView
        {
            SelectionMode = ListViewSelectionMode.Single,
            ItemsPanel = (ItemsPanelTemplate)Resources["ScriptCatalogItemsPanel"],
            ItemContainerStyle = (Style)Resources["ScriptCatalogItemStyle"],
            ItemTemplate = (DataTemplate)Resources["MasPluginCardTemplate"],
            Height = Math.Clamp(viewport.Height - 348, 120, 300),
        };
        ScrollViewer.SetHorizontalScrollMode(plugins, ScrollMode.Disabled);
        ScrollViewer.SetHorizontalScrollBarVisibility(plugins, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollMode(plugins, ScrollMode.Enabled);
        ScrollViewer.SetVerticalScrollBarVisibility(plugins, ScrollBarVisibility.Auto);
        var noResults = new TextBlock { Text = "没有找到匹配的插件", HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        var results = new Grid();
        results.Children.Add(plugins);
        results.Children.Add(noResults);
        content.Children.Add(results);
        var details = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        var detailScroll = new ScrollViewer
        {
            Content = details,
            Height = 84,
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
        content.Children.Add(detailScroll);
        content.Children.Add(masConfirmPanel);
        using var catalogLifetime = new CancellationTokenSource();
        int catalogGeneration = 0;
        var listings = MergeMasListings(MasCatalog.Last ?? MasCatalog.Cached() ?? Array.Empty<MasListing>(),
            MasCatalog.Bundled());
        var cards = new Dictionary<string, MasPluginCard>(StringComparer.Ordinal);
        IReadOnlyDictionary<string, MasCatalog.UpstreamDecision>? marketDecisions = null;
        var dialog = new ContentDialog
        {
            Title = "MAS 插件中心",
            XamlRoot = dialogRoot,
            PrimaryButtonText = "正在读取组件…",
            CloseButtonText = managementTask is not null ? "关闭" : "取消",
            DefaultButton = ContentDialogButton.None,
            IsPrimaryButtonEnabled = false,
            Content = content,
            Style = (Style)Resources["ScriptCatalogDialogStyle"],
        };
        AutomationProperties.SetName(dialog, "MAS 插件中心");
        dialog.Resources["ContentDialogMaxWidth"] = 740d;
        var dialogOpen = false;
        void SizeColumns()
        {
            if (plugins.ItemsPanelRoot is not ItemsWrapGrid panel || plugins.ActualWidth <= 12) return;
            var columns = plugins.ActualWidth < 410 ? 1 : 2;
            panel.MaximumRowsOrColumns = columns;
            panel.ItemWidth = Math.Floor((plugins.ActualWidth - 12) / columns);
        }
        plugins.Loaded += (_, _) => SizeColumns();
        plugins.SizeChanged += (_, _) => SizeColumns();
        bool installingMas = false;
        bool officialPreviewRunning = false;
        MasListing? lastOfficialPreviewCandidate = null;
        string? lastOfficialPreviewMessage = null;
        MasListing? pendingMasListing = null;
        MasComponents.Package? pendingMasPackage = null;
        bool pendingMasRemoteConfirmation = false;
        Task? pendingStatusRefresh = null;

        bool HasLiveCard(MasPluginCard card) => dialogOpen && IsCurrent() &&
            cards.TryGetValue(card.Key, out var current) && ReferenceEquals(current, card);
        MasComponents.Package? ExactTarget(MasPluginCard card)
        {
            if (card.Candidate is not { } candidate || candidate.UpstreamPluginId.Length == 0 ||
                MasComponents.FindTarget(candidate.Package) is not { } target ||
                !string.Equals(target.PluginId, candidate.UpstreamPluginId, StringComparison.Ordinal) ||
                !string.Equals(target.Version, candidate.Version, StringComparison.Ordinal) ||
                (!remote && card.Decision?.SdkState == "mismatch")) return null;
            // An exact match with the sealed catalog has already passed the strict
            // packaging SDK gate. This also permits first install before Python exists.
            return target;
        }

        static bool CommunityPackage(string package) => MasComponents.FindTarget(package) is null;
        string? ManagedPackage()
        {
            if (managementTask?.MasPlugin is not { } plugin) return null;
            return MasCommunity.TryGetReferencePackage(plugin, out var normalized) ? normalized : plugin;
        }
        bool IsCommunityCard(MasPluginCard? card) =>
            card is not null && CommunityPackage(card.Listing.Package);

        void Filter()
        {
            var previous = (plugins.SelectedItem as MasPluginCard)?.Key;
            var words = search.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var matches = listings.Where(listing =>
                {
                    var text = $"{listing.Name} {listing.Package} {listing.Description} {listing.Author}";
                    return words.All(word => text.Contains(word, StringComparison.OrdinalIgnoreCase));
                }).Select(listing =>
                {
                    var key = MasCatalog.NormalizeDistribution(listing.Package) + "|" + listing.UpstreamPluginId;
                    if (!cards.TryGetValue(key, out var row) || row.Listing != listing)
                    {
                        row = new MasPluginCard(listing, VM.Config.MasPreviewPluginIds.Contains(key),
                            card => _ = LoadVersionsAsync(card), SelectChannel);
                        row.MarketDecision = marketDecisions?.GetValueOrDefault(listing.Package);
                        row.Choices = MasCatalog.CachedReleaseChoices(listing, out _);
                        cards[key] = row;
                    }
                    return row;
                }).ToArray();
            plugins.ItemsSource = matches;
            var managed = ManagedPackage();
            plugins.SelectedItem = matches.FirstOrDefault(item => item.Key == previous) ??
                matches.FirstOrDefault(item => item.Listing.Package.Equals(managed, StringComparison.OrdinalIgnoreCase)) ??
                matches.FirstOrDefault();
            noResults.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            SizeColumns();
        }

        void SelectManagedMasListing()
        {
            if (ManagedPackage() is not { } name || search.Text.Length != 0 ||
                plugins.ItemsSource is not MasPluginCard[] matches) return;
            if (matches.FirstOrDefault(item => item.Listing.Package.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } managed)
                plugins.SelectedItem = managed;
        }

        async Task EvaluateChosenVersionAsync(MasPluginCard card)
        {
            if (!HasLiveCard(card) || card.Candidate is not { } candidate || candidate.Version == card.Listing.Version ||
                candidate == card.EvaluatedCandidate || candidate == card.EvaluationInProgress) return;
            card.EvaluationInProgress = candidate;
            var cancellation = catalogLifetime.Token;
            var evaluated = await MasCatalog.ReadUpstreamDecisionsAsync(new[] { candidate }, cancellation);
            if (!await DialogHelper.ToUiThreadAsync(window) || !HasLiveCard(card)) return;
            if (card.EvaluationInProgress == candidate) card.EvaluationInProgress = null;
            if (card.Candidate != candidate) return;
            card.CandidateDecision = evaluated.GetValueOrDefault(candidate.Package);
            card.EvaluatedCandidate = card.CandidateDecision is not null ? candidate : null;
            if (ReferenceEquals(plugins.SelectedItem, card)) ShowMasSelection();
        }

        async Task LoadVersionsAsync(MasPluginCard card)
        {
            if (!HasLiveCard(card) || card.Loading || !card.Listing.FromUpstream) return;
            var cached = MasCatalog.CachedReleaseChoices(card.Listing, out var fresh);
            card.Choices ??= cached;
            if (fresh)
            {
                card.Refresh();
                await EvaluateChosenVersionAsync(card);
                return;
            }
            card.LookupFailed = false;
            card.Loading = true;
            card.Refresh();
            var cancellation = catalogLifetime.Token;
            MasCatalog.ReleaseChoices? versions = null;
            try
            {
                versions = await MasCatalog.ReadReleaseChoicesAsync(card.Listing, network, cancellation);
            }
            catch (Exception error) when (error is IOException or HttpRequestException or JsonException or OperationCanceledException)
            {
                if (!cancellation.IsCancellationRequested)
                    FailureLog.Write("mas.catalog.releases", error, level: FailureLog.Level.Info);
            }
            if (!await DialogHelper.ToUiThreadAsync(window) || !HasLiveCard(card)) return;
            card.Loading = false;
            if (versions is not null) card.Choices = versions;
            card.LookupFailed = versions is null;
            card.Refresh();
            if (ReferenceEquals(plugins.SelectedItem, card)) ShowMasSelection();
            await EvaluateChosenVersionAsync(card);
        }

        void SelectChannel(MasPluginCard card, bool preview)
        {
            if (!HasLiveCard(card) || installingMas || pendingMasListing is not null) return;
            if (card.Preview != preview)
            {
                var preferences = VM.Config.MasPreviewPluginIds;
                var existed = preferences.Contains(card.Key);
                if (preview) preferences.Add(card.Key);
                else preferences.Remove(card.Key);
                if (!VM.SaveConfig())
                {
                    if (existed) preferences.Add(card.Key);
                    else preferences.Remove(card.Key);
                    adaptationStatus.Text = "未能保存版本渠道，已保留原选择。";
                    return;
                }
                card.Preview = preview;
                card.Refresh();
            }
            plugins.SelectedItem = card;
            ShowMasSelection();
            _ = LoadVersionsAsync(card);
            _ = EvaluateChosenVersionAsync(card);
        }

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
            results.Visibility = detailScroll.Visibility = Visibility.Visible;
            if (refreshSelection) ShowMasSelection();
        }
        void EnterMasConfirmation(MasListing listing, MasComponents.Package package, bool remoteSelection = false)
        {
            if (installingMas || !IsCurrent()) return;
            pendingMasListing = listing;
            pendingMasPackage = package;
            pendingMasRemoteConfirmation = remoteSelection;
            var status = remoteSelection ? null : MasComponents.GetDisplayStatus(listing.Package);
            masConfirmText.Text = MasInstallConfirmationText(listing, package, status, remote, mainSession, remoteSelection);
            searchControls.Visibility = Visibility.Collapsed;
            results.Visibility = detailScroll.Visibility = Visibility.Collapsed;
            masConfirmPanel.Visibility = Visibility.Visible;
            var downgrade = status?.Installed is { } previous && IsDowngrade(package.Version, previous.Version);
            var replace = !remoteSelection && status?.Installed is { } installed && installed.Plugin.Hash != package.Plugin.Hash;
            dialog.PrimaryButtonText = remoteSelection ? "确认来源并选择远端程序"
                : !replace ? "确认安装"
                : downgrade ? $"确认降级到 {package.Version}"
                : IsMarketUpdate(listing, status?.Installed, package) ? $"确认更新到 {package.Version}"
                : $"确认切换安装包到 {package.Version}";
            dialog.SecondaryButtonText = "返回";
            dialog.IsPrimaryButtonEnabled = true;
            dialog.IsSecondaryButtonEnabled = true;
        }
        bool IsDowngrade(string target, string installed) =>
            (plugins.SelectedItem is MasPluginCard card && card.Decision is { InstalledComparison: "older" } decision &&
                decision.InstalledVersion == installed) || MasReleaseVersion.ComparePublished(target, installed) < 0;

        bool IsMarketUpdate(MasListing listing, MasComponents.Package? installed, MasComponents.Package target) =>
            plugins.SelectedItem is MasPluginCard card && card.Decision is { UpdateAvailable: true } decision &&
            string.Equals(installed?.Version, decision.InstalledVersion, StringComparison.Ordinal) &&
            string.Equals(listing.Version, target.Version, StringComparison.Ordinal);

        void ShowCommunityMasSelection(MasPluginCard card, MasListing listing)
        {
            if (pendingMasListing is not null || !IsCurrent()) return;
            if (installingMas) return;
            var compatibility = MasCommunityCompat.Evaluate(listing);
            var installed = !remote ? MasCommunity.FindInstalledLatest(listing.Package) : null;
            var installedReady = installed is { Ready: true };
            var installedMatches = installedReady &&
                string.Equals(installed!.Version, listing.Version, StringComparison.OrdinalIgnoreCase);
            (bool CanRun, string Reason, string Summary) execution = installedReady
                ? MasExecutionState(installed!, remote, mainSession)
                : (false, string.Empty, string.Empty);
            var canPreview = !remote && card.Candidate is { FromUpstream: true };
            officialPreviewButton.Visibility = canPreview ? Visibility.Visible : Visibility.Collapsed;
            officialPreviewButton.IsEnabled = canPreview && !officialPreviewRunning && !installingMas;
            var prefix = new List<string>();
            if (card.Candidate is { } candidate)
                prefix.Add($"所选{card.ChannelName}：{candidate.Version}");
            else
                prefix.Add($"{card.ChannelName}：{card.VersionLabel}");
            if (remote)
                prefix.Add("社区插件仅支持本机执行，不支持跨电脑或远端通道。");
            else if (installedReady)
                prefix.Add(installedMatches
                    ? $"已安装社区插件 {installed!.Version}"
                    : $"已安装社区插件 {installed!.Version}（插件中心当前为 {listing.Version}，已有任务继续固定原版本）");
            else if (installed is not null)
                prefix.Add("已安装的社区插件文件校验失败，请按同一版本重新安装。");
            else
                prefix.Add("尚未安装社区插件");
            if (lastOfficialPreviewCandidate == listing && lastOfficialPreviewMessage is not null)
                prefix.Add(lastOfficialPreviewMessage);
            if (execution.Summary.Length > 0) prefix.Add(execution.Summary);
            if (execution.Reason.Length > 0) prefix.Add("运行限制：" + execution.Reason);
            prefix.Add(listing.Details);
            details.Text = string.Join("\n", prefix);
            detailScroll.ChangeView(null, 0, null, true);

            dialog.SecondaryButtonText = string.Empty;
            dialog.IsSecondaryButtonEnabled = false;
            dialog.IsPrimaryButtonEnabled = false;
            dialog.PrimaryButtonText = "暂不可用";
            if (remote)
            {
                dialog.PrimaryButtonText = "仅支持本机执行";
                return;
            }
            if (!compatibility.CanInstall)
            {
                dialog.PrimaryButtonText = compatibility.Declared ? "不兼容当前 MAS" : "缺少兼容声明";
                return;
            }
            if (managementTask is not null)
            {
                if (installedReady && installedMatches)
                {
                    dialog.PrimaryButtonText = "已安装";
                    return;
                }
                dialog.PrimaryButtonText = installedReady
                    ? $"安装 {listing.Version}（不改变已固定任务）"
                    : $"安装社区插件 {listing.Version}";
                dialog.IsPrimaryButtonEnabled = true;
                return;
            }
            if (!installedReady)
            {
                dialog.PrimaryButtonText = "安装社区插件";
                dialog.IsPrimaryButtonEnabled = true;
                return;
            }
            if (!execution.CanRun)
            {
                dialog.PrimaryButtonText = "已安装（不可加入队列）";
                dialog.SecondaryButtonText = installedMatches ? string.Empty : $"安装 {listing.Version}";
                dialog.IsSecondaryButtonEnabled = !installedMatches;
                return;
            }
            dialog.PrimaryButtonText = (LibraryOwner is not null ? "创建 MAS 任务" : "加入队列") + $" · {installed!.Version}";
            dialog.IsPrimaryButtonEnabled = true;
            dialog.SecondaryButtonText = installedMatches ? string.Empty : $"安装 {listing.Version}";
            dialog.IsSecondaryButtonEnabled = !installedMatches;
        }

        officialPreviewButton.Click += async (_, _) =>
        {
            if (!dialogOpen || remote || !IsCurrent() || installingMas || officialPreviewRunning ||
                pendingMasListing is not null || plugins.SelectedItem is not MasPluginCard card ||
                card.Candidate is not { FromUpstream: true } candidate || ExactTarget(card) is not null) return;
            officialPreviewRunning = true;
            officialPreviewButton.IsEnabled = false;
            officialPreviewButton.Content = "正在预检…";
            MasCatalog.OfficialPreflight result;
            try
            {
                result = await MasCatalog.ReadOfficialPreflightAsync(candidate, catalogLifetime.Token);
            }
            catch (OperationCanceledException) when (catalogLifetime.IsCancellationRequested)
            {
                FailureLog.Write("mas.catalog.official-preflight-cancelled", level: FailureLog.Level.Info);
                return;
            }
            catch (Exception error)
            {
                FailureLog.Write("mas.catalog.official-preflight", error, level: FailureLog.Level.Info);
                result = new(MasCatalog.OfficialPreflightState.Rejected);
            }
            if (!await DialogHelper.ToUiThreadAsync(window) || !dialogOpen || !IsCurrent()) return;
            officialPreviewRunning = false;
            officialPreviewButton.Content = "官方安装预检";
            if (ReferenceEquals(plugins.SelectedItem, card) && card.Candidate == candidate)
            {
                lastOfficialPreviewCandidate = candidate;
                lastOfficialPreviewMessage = result.State switch
                {
                    MasCatalog.OfficialPreflightState.InputReady =>
                        $"已生成 AUTO-MAS 官方求解输入（保留 {result.Retained} 个已装插件），尚未求解或安装。",
                    MasCatalog.OfficialPreflightState.SdkMismatch => "所选版本不匹配当前 MAS SDK。",
                    MasCatalog.OfficialPreflightState.UnknownMetadata => "缺少所选版本的上游 SDK 元数据，未生成求解输入。",
                    MasCatalog.OfficialPreflightState.RuntimeUnavailable => "当前没有可读取的已验证运行时，未运行上游预检。",
                    _ => "官方只读预检未通过，未改动已安装组件。",
                };
            }
            ShowMasSelection();
        };

        void ShowMasSelection(bool observeRefresh = true)
        {
            if (pendingMasListing is not null || !IsCurrent()) return;
            var card = plugins.SelectedItem as MasPluginCard;
            if (card is not null && IsCommunityCard(card))
            {
                ShowCommunityMasSelection(card, card.Candidate ?? card.Listing);
                return;
            }
            var listing = card?.Candidate ?? card?.Listing;
            var target = card is null ? null : ExactTarget(card);
            var canPreview = !remote && card?.Candidate is { FromUpstream: true } && target is null;
            officialPreviewButton.Visibility = canPreview ? Visibility.Visible : Visibility.Collapsed;
            officialPreviewButton.IsEnabled = canPreview && !officialPreviewRunning && !installingMas;
            var status = !remote && listing is not null ? MasComponents.GetDisplayStatus(listing.Package) : null;
            var installed = status?.Installed;
            if (!remote && listing is not null && MasComponents.FindTarget(listing.Package) is not null &&
                status is null && observeRefresh)
            {
                var refresh = MasComponents.RefreshDisplayStatusesAsync();
                if (!ReferenceEquals(pendingStatusRefresh, refresh))
                {
                    pendingStatusRefresh = refresh;
                    _ = ObserveStatusRefreshAsync(refresh);
                }
            }
            var offeredReplacement = !remote && target is not null && installed is not null &&
                installed.Plugin.Hash != target.Plugin.Hash;
            var replacementText = !offeredReplacement || target is null || listing is null ? string.Empty :
                installed is not null && IsDowngrade(target.Version, installed.Version) ? $"降级到 {target.Version}" :
                IsMarketUpdate(listing, installed, target) ? $"更新到 {target.Version}" : $"切换安装包到 {target.Version}";
            var executionSource = remote ? target : installed;
            (bool CanRun, string Reason, string Summary) execution = executionSource is null
                ? (false, string.Empty, string.Empty) : MasExecutionState(executionSource, remote, mainSession);

            var prefix = new List<string>();
            if (card?.Candidate is { } candidate)
                prefix.Add($"所选{card.ChannelName}：{candidate.Version}");
            else if (card is not null)
                prefix.Add($"{card.ChannelName}：{card.VersionLabel}" + (card.LookupFailed ? "，可点版本按钮重试。" : ""));
            if (card is { LookupFailed: true, Choices: not null })
                prefix.Add("版本刷新失败，正在展示上次获取的记录。");
            if (installed is not null) prefix.Add($"已安装：{installed.Version}");
            if (!remote && card?.Decision?.SdkState == "mismatch")
                prefix.Add("上游声明的 SDK 版本与当前运行时不匹配。");
            else if (!remote && card?.Decision?.SdkState == "match")
                prefix.Add("上游声明的 SDK 版本匹配（不代表本机全部依赖已验证）。");
            else if (!remote && card?.Candidate is { FromUpstream: true })
                prefix.Add(target is null ? "尚未确认所选版本的 SDK 要求。"
                    : "所选版本与随应用验证的安装包一致；上游 SDK 明细暂未读取。");
            if (card?.Candidate is { } selected && target is null)
            {
                prefix.Add("所选版本暂无可用的受信安装包。");
                if (canPreview)
                {
                    if (selected == lastOfficialPreviewCandidate && lastOfficialPreviewMessage is not null)
                        prefix.Add(lastOfficialPreviewMessage);
                    prefix.Add(MasCatalog.OfficialInstallerGate);
                }
            }
            else if (remote && target is not null)
                prefix.Add(MasRemoteTransport.Enabled
                    ? $"目标按受信清单验证 {target.Version}，不使用主控机安装状态。"
                    : $"跨机默认关闭；受信目标声明版本 {target.Version}。");
            else if (target is not null && installed is null && status is not null)
                prefix.Add($"需下载 {status.MissingBytes / 1048576d:F1} MiB" +
                           (status.BundledRuntimeNeeded ? "（MAS 运行时已内置）" : ""));
            if (execution.Summary.Length > 0) prefix.Add(execution.Summary);
            if (execution.Reason.Length > 0) prefix.Add("运行限制：" + execution.Reason);
            if (listing is not null) prefix.Add(listing.Details);
            details.Text = string.Join("\n", prefix);
            detailScroll.ChangeView(null, 0, null, true);

            dialog.SecondaryButtonText = string.Empty;
            dialog.IsSecondaryButtonEnabled = false;
            dialog.IsPrimaryButtonEnabled = false;
            dialog.PrimaryButtonText = card is null ? "未选中插件" : "安装包暂未就绪";
            if (installingMas || card is null) return;
            if (remote)
            {
                dialog.PrimaryButtonText = managementTask is not null ? "远端由目标代理管理" :
                    !MasRemoteTransport.Enabled ? "跨机默认关闭" :
                    target is null ? "安装包暂未就绪" : execution.CanRun ? $"选择 {target.Version}" : "不可加入队列";
                dialog.IsPrimaryButtonEnabled = managementTask is null && MasRemoteTransport.Enabled && execution.CanRun;
                return;
            }
            if (status is null && target is not null)
            {
                dialog.PrimaryButtonText = "组件状态尚未确认";
                return;
            }
            if (managementTask is null && installed is not null && execution.CanRun)
            {
                dialog.PrimaryButtonText = (LibraryOwner is not null ? "创建 MAS 任务" : "加入队列") + $" · {installed.Version}";
                dialog.IsPrimaryButtonEnabled = true;
                dialog.SecondaryButtonText = replacementText;
                dialog.IsSecondaryButtonEnabled = offeredReplacement;
                return;
            }
            if (target is not null && (installed is null || offeredReplacement))
            {
                dialog.PrimaryButtonText = offeredReplacement ? replacementText : $"安装 {target.Version}";
                dialog.IsPrimaryButtonEnabled = true;
                return;
            }
            if (installed is not null) dialog.PrimaryButtonText = managementTask is not null ? $"已安装 {installed.Version}" : "已安装（不可加入队列）";
        }

        async Task InstallMasAsync(MasListing listing, MasComponents.Package package)
        {
            if (installingMas || !IsCurrent()) return;
            installingMas = true;
            dialog.IsPrimaryButtonEnabled = dialog.IsSecondaryButtonEnabled = false;
            search.IsEnabled = plugins.IsEnabled = localWheel.IsEnabled = false;
            officialPreviewButton.IsEnabled = false;
            var status = new Progress<string>(message =>
            {
                if (dialogOpen && installingMas) adaptationStatus.Text = message;
            });
            string result;
            MasComponents.Package? installedBefore = null;
            try
            {
                installedBefore = await MasComponents.FindReadyForActionAsync(listing.Package);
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
            if (!await DialogHelper.ToUiThreadAsync(window) || !dialogOpen || !IsCurrent()) return;
            installingMas = false;
            search.IsEnabled = plugins.IsEnabled = localWheel.IsEnabled = officialPreviewButton.IsEnabled = true;
            adaptationStatus.Text = result;
            ShowMasSelection();
        }

        async Task InstallCommunityAsync(MasListing listing)
        {
            if (installingMas || !IsCurrent() || remote) return;
            if (managementTask is not null && !IsMasHostTarget(managementTask)) return;
            var installedBefore = MasCommunity.FindInstalledLatest(listing.Package);
            installingMas = true;
            dialog.IsPrimaryButtonEnabled = dialog.IsSecondaryButtonEnabled = false;
            search.IsEnabled = plugins.IsEnabled = localWheel.IsEnabled = false;
            officialPreviewButton.IsEnabled = false;
            var status = new Progress<string>(message =>
            {
                if (dialogOpen && installingMas) adaptationStatus.Text = message;
            });
            string result;
            MasComponents.Package? installedAfter = null;
            try
            {
                installedAfter = await MasCommunity.InstallAsync(listing, network, status, catalogLifetime.Token);
                var updated = installedBefore is { Ready: true } &&
                    !string.Equals(installedBefore.CommunityWheelHash, installedAfter!.CommunityWheelHash,
                        StringComparison.Ordinal);
                result = updated
                    ? $"已安装社区插件 {listing.Name} {installedAfter.Version}（仅本机普通权限；已有任务仍固定原版本）。"
                    : $"已安装社区插件 {listing.Name} {installedAfter.Version}（仅本机普通权限）。";
            }
            catch (OperationCanceledException)
            {
                FailureLog.Write("mas.community.install.cancelled", level: FailureLog.Level.Info);
                result = installedBefore is { Ready: true }
                    ? $"已取消安装，原社区插件版本 {installedBefore.Version} 保持不变。"
                    : "已取消安装，未写入社区插件。";
            }
            catch (Exception ex)
            {
                FailureLog.Write("mas.community.install", ex);
                var fallback = MasCommunity.FindInstalledLatest(listing.Package);
                result = ex is UnauthorizedAccessException
                    ? "组件目录不可写，请以管理员身份重试。"
                    : installedBefore is { Ready: true } && fallback is { Ready: true }
                        ? $"安装社区插件失败，已保留原可用版本 {fallback.Version}。{ex.Message}"
                        : $"安装社区插件失败：{ex.Message}";
            }
            if (!await DialogHelper.ToUiThreadAsync(window) || !dialogOpen || !IsCurrent()) return;
            installingMas = false;
            search.IsEnabled = plugins.IsEnabled = localWheel.IsEnabled = officialPreviewButton.IsEnabled = true;
            adaptationStatus.Text = result;
            ShowMasSelection();
        }

        async Task InstallLocalCommunityAsync()
        {
            if (installingMas || managementTask is not null || remote || !dialogOpen || !IsCurrent()) return;
            var path = await DialogHelper.PickOpenFileAsync(("MAS 社区插件", ".whl"));
            if (path is null || !await DialogHelper.ToUiThreadAsync(window) || !dialogOpen || !IsCurrent()) return;
            installingMas = true;
            dialog.IsPrimaryButtonEnabled = dialog.IsSecondaryButtonEnabled = false;
            search.IsEnabled = plugins.IsEnabled = localWheel.IsEnabled = false;
            officialPreviewButton.IsEnabled = false;
            var status = new Progress<string>(message =>
            {
                if (dialogOpen && installingMas) adaptationStatus.Text = message;
            });
            string result;
            MasComponents.Package? installed = null;
            try
            {
                installed = await MasCommunity.InstallLocalAsync(path, network, status, catalogLifetime.Token);
                result = $"已安装本地社区插件 {installed.DisplayName} {installed.Version}（仅本机普通权限）。";
            }
            catch (OperationCanceledException)
            {
                FailureLog.Write("mas.community.install-local.cancelled", level: FailureLog.Level.Info);
                result = "已取消安装本地社区插件，未写入插件。";
            }
            catch (Exception ex)
            {
                FailureLog.Write("mas.community.install-local", ex);
                result = $"安装本地社区插件失败：{ex.Message}";
            }
            if (!await DialogHelper.ToUiThreadAsync(window) || !dialogOpen || !IsCurrent()) return;
            installingMas = false;
            search.IsEnabled = plugins.IsEnabled = localWheel.IsEnabled = officialPreviewButton.IsEnabled = true;
            adaptationStatus.Text = result;
            if (installed is null) return;
            var synthetic = MasCommunity.ListingForPackage(installed);
            var merged = listings.Where(item =>
                !(item.Package.Equals(synthetic.Package, StringComparison.OrdinalIgnoreCase) &&
                  item.Version.Equals(synthetic.Version, StringComparison.OrdinalIgnoreCase))).ToList();
            merged.Insert(0, synthetic);
            listings = merged.ToArray();
            search.Text = string.Empty;
            Filter();
            if (plugins.ItemsSource is MasPluginCard[] visible)
            {
                var match = visible.FirstOrDefault(item =>
                    item.Listing.Package.Equals(synthetic.Package, StringComparison.OrdinalIgnoreCase) &&
                    item.Listing.Version.Equals(synthetic.Version, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                {
                    plugins.SelectedItem = match;
                    plugins.ScrollIntoView(match);
                }
            }
            ShowMasSelection();
        }

        localWheel.Click += async (_, _) => await InstallLocalCommunityAsync();

        plugins.SelectionChanged += (_, _) =>
        {
            ShowMasSelection();
            if (plugins.SelectedItem is MasPluginCard card) _ = EvaluateChosenVersionAsync(card);
        };
        MasComponents.Package? confirmedTaskPackage = null;
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;
            if (installingMas || !IsCurrent() || plugins.SelectedItem is not MasPluginCard card) return;
            if (pendingMasListing is { } pendingListing && pendingMasPackage is { } pendingPackage)
            {
                var remoteConfirmation = pendingMasRemoteConfirmation;
                ExitMasConfirmation(refreshSelection: false);
                if (!ReferenceEquals(ExactTarget(card), pendingPackage))
                {
                    ShowMasSelection();
                    return;
                }
                if (remoteConfirmation)
                {
                    confirmedTaskPackage = pendingPackage;
                    args.Cancel = false;
                    return;
                }
                await InstallMasAsync(pendingListing, pendingPackage);
                return;
            }
            if (IsCommunityCard(card))
            {
                var communityListing = card.Candidate ?? card.Listing;
                if (remote || !MasCommunityCompat.Evaluate(communityListing).CanInstall) return;
                if (managementTask is not null)
                {
                    if (!IsMasHostTarget(managementTask)) return;
                    var existingCommunity = MasCommunity.FindInstalledLatest(communityListing.Package);
                    if (existingCommunity is { Ready: true } &&
                        existingCommunity.Version.Equals(communityListing.Version, StringComparison.OrdinalIgnoreCase))
                        return;
                    await InstallCommunityAsync(communityListing);
                    return;
                }
                var installedCommunity = MasCommunity.FindInstalledLatest(communityListing.Package);
                if (installedCommunity is not { Ready: true })
                {
                    await InstallCommunityAsync(communityListing);
                    return;
                }
                if (!MasExecutionState(installedCommunity, remote, mainSession).CanRun) return;
                confirmedTaskPackage = installedCommunity;
                args.Cancel = false;
                return;
            }
            var installed = remote ? null : MasComponents.GetDisplayStatus(card.Listing.Package)?.Installed;
            if (managementTask is null && installed is not null &&
                MasExecutionState(installed, remote, mainSession).CanRun)
            {
                confirmedTaskPackage = installed;
                args.Cancel = false;
                return;
            }
            if (card.Candidate is not { } listing || ExactTarget(card) is not { } target) return;
            if (remote)
            {
                if (managementTask is null && MasRemoteTransport.Enabled && MasExecutionState(target, remote, mainSession).CanRun)
                    EnterMasConfirmation(listing, target, remoteSelection: true);
                return;
            }
            if (MasComponents.GetDisplayStatus(listing.Package) is not null && installed?.Plugin.Hash != target.Plugin.Hash)
                EnterMasConfirmation(listing, target);
        };
        dialog.SecondaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;
            if (installingMas || !IsCurrent()) return;
            if (pendingMasListing is not null)
            {
                ExitMasConfirmation();
                return;
            }
            if (remote || plugins.SelectedItem is not MasPluginCard card) return;
            if (IsCommunityCard(card))
            {
                var communityListing = card.Candidate ?? card.Listing;
                if (managementTask is not null || !MasCommunityCompat.Evaluate(communityListing).CanInstall) return;
                var installedCommunity = MasCommunity.FindInstalledLatest(communityListing.Package);
                if (installedCommunity is not { Ready: true } ||
                    installedCommunity.Version.Equals(communityListing.Version, StringComparison.OrdinalIgnoreCase)) return;
                await InstallCommunityAsync(communityListing);
                return;
            }
            if (card.Candidate is not { } listing || ExactTarget(card) is not { } target) return;
            var existing = MasComponents.GetDisplayStatus(listing.Package)?.Installed;
            if (existing is not null && existing.Plugin.Hash != target.Plugin.Hash)
                EnterMasConfirmation(listing, target);
        };
        async Task RefreshMasCatalogAsync()
        {
            var generation = ++catalogGeneration;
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
            if (!await DialogHelper.ToUiThreadAsync(window) || !dialogOpen || generation != catalogGeneration ||
                !IsCurrent()) return;
            if (managementTask is not null && !IsMasHostTarget(managementTask)) return;
            // Keep cached upstream discovery visible offline; do not calculate a fresh update verdict from it.
            listings = loaded ?? MergeMasListings(MasCatalog.Last ?? MasCatalog.Cached() ?? Array.Empty<MasListing>(),
                MasCatalog.Bundled());
            var suffix = notes.Count == 0 ? hint : string.Join("；", notes) + "。" + hint;
            adaptationStatus.Text = $"共 {listings.Length} 个插件 · {suffix}";
            Filter();
            SelectManagedMasListing();
            ShowMasSelection();

            // The bridge also supplies PEP 440 channels for the cards. A remote
            // host never uses the controller's SDK/installed verdict for permission.
            var decisionToken = catalogLifetime.Token;
            var snapshot = listings.Where(entry => loaded is not null || !entry.FromUpstream).ToArray();
            var evaluated = await Task.Run(() => MasCatalog.ReadUpstreamDecisionsAsync(snapshot, decisionToken));
            if (!await DialogHelper.ToUiThreadAsync(window) || !dialogOpen || generation != catalogGeneration ||
                !IsCurrent() || catalogLifetime.IsCancellationRequested) return;
            marketDecisions = evaluated;
            foreach (var card in cards.Values)
            {
                card.MarketDecision = evaluated.GetValueOrDefault(card.Listing.Package);
                card.Refresh();
            }
            ShowMasSelection(observeRefresh: false);
        }
        search.TextChanged += (_, _) => Filter();
        dialog.Opened += (_, _) =>
        {
            dialogOpen = true;
            SizeColumns();
            ShowMasSelection();
            _ = RefreshMasCatalogAsync();
            search.Focus(FocusState.Programmatic);
        };
        dialog.Closed += (_, _) => { dialogOpen = false; catalogLifetime.Cancel(); };
        Filter();
        SelectManagedMasListing();

        _scriptCatalogOpen = true;
        try
        {
            var result = await DialogHelper.ShowAsync(dialog);
            if (!await DialogHelper.ToUiThreadAsync(window)) return;
            if (managementTask is not null)
            {
                if (IsMasHostTarget(managementTask)) RefreshScriptSummary(managementTask);
                return;
            }
            if (!IsCurrent() || result != ContentDialogResult.Primary || confirmedTaskPackage is not { } expected)
                return;
            var component = remote ? MasComponents.FindTarget(expected.Name) :
                expected.Community
                    ? (MasCommunity.TryFindInstalled(expected.Name, expected.CommunityWheelHash,
                          out var pinned, out _, out _) && pinned.Ready ? pinned : null)
                    : await MasComponents.FindReadyForActionAsync(expected.Name);
            if (!await DialogHelper.ToUiThreadAsync(window) || !IsCurrent()) return;
            if (component is null || component.Plugin.Hash != expected.Plugin.Hash || component.Version != expected.Version)
            {
                MasComponents.InvalidateDisplayStatuses();
                _ = MasComponents.RefreshDisplayStatusesAsync();
                await DialogHelper.ShowMessageAsync("无法添加 MAS 任务", "选中的组件已变更或未通过校验，请重新打开插件中心。");
                return;
            }
            if (component is not null && MasExecutionState(component, remote, mainSession).CanRun)
            {
                var exe = await PickMasProgramPathAsync(window, component, taskPath: string.Empty, remote,
                    "无法添加 MAS 任务",
                    IsCurrent);
                if (exe is null || !IsCurrent()) return;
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
                    added.MasPlugin = component.Community ? MasCommunity.Reference(component.Name) : component.Name;
                    added.MasCommunityHash = component.Community ? component.CommunityWheelHash : null;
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
        }
        catch (Exception ex)
        {
            FailureLog.Write("mas.catalog.add-task", ex);
            if (await DialogHelper.ToUiThreadAsync(window) && _isPageLoaded)
                await DialogHelper.ShowMessageAsync("无法打开 MAS 插件中心", ex.Message);
        }
        finally
        {
            await DialogHelper.ToUiThreadAsync(window);
            dialogOpen = false;
            _scriptCatalogOpen = false;
        }
    }
}
