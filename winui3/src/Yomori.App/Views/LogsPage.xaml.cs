// -*- coding: utf-8 -*-
using System;
using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Helpers;
using Yomori.Services;
using Yomori.ViewModels;

namespace Yomori.Views;

public sealed partial class LogsPage : Page
{
    private DispatcherQueueTimer? _clearNoticeTimer;
    private string[] _clearedLines = Array.Empty<string>();
    private bool _active;
    private bool _scrollQueued;
    private bool _compactHeader;
    private readonly ViewMotion _logMotion = new();
    private CancellationTokenSource? _historyView;

    public LogsPage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (_active) return;
            _active = true;
            _historyView = new();
            if (VM is HostPageModels history)
            {
                history.PropertyChanged += OnHistoryChanged;
                SyncHistory(history);
            }
            SyncLevelSegmentedSelection();
            VM.AttachLogPage();
            ((INotifyCollectionChanged)VM.FilteredLogLines).CollectionChanged += OnRowsChanged;
            FollowTailSwitch.Toggled += OnFollowChanged;
            QueueScroll();
        };
        Unloaded += (_, _) =>
        {
            if (!_active) return;
            _logMotion.Stop();
            _active = false;
            if (VM is HostPageModels history) history.PropertyChanged -= OnHistoryChanged;
            _historyView?.Cancel();
            _historyView?.Dispose();
            _historyView = null;
            ResetUndo();
            FollowTailSwitch.Toggled -= OnFollowChanged;
            ((INotifyCollectionChanged)VM.FilteredLogLines).CollectionChanged -= OnRowsChanged;
            VM.DetachLogPage();
        };
    }

    internal ILogsPage VM => App.Logs;

    private void OnHeaderSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (LevelSegmented is null || FollowTailLabel is null) return;
        var width = e.NewSize.Width;
        FollowTailLabel.Visibility = width < 400 ? Visibility.Collapsed : Visibility.Visible;
        var compact = width < 600;
        if (_compactHeader == compact) return;
        _compactHeader = compact;
        Grid.SetColumn(LevelSegmented, compact ? 0 : 1);
        Grid.SetColumnSpan(LevelSegmented, compact ? 3 : 1);
        Grid.SetRow(LevelSegmented, compact ? 1 : 0);
        LevelSegmented.Margin = compact ? new Thickness(0, 8, 0, 0) : new Thickness(8, 0, 0, 0);
    }

    private void SyncLevelSegmentedSelection()
    {
        if (LevelSegmented is null)
        {
            return;
        }

        var target = VM.LogLevelFilter ?? "all";
        for (var i = 0; i < LevelSegmented.Items.Count; i++)
        {
            if (LevelSegmented.Items[i] is SegmentedItem item && string.Equals(item.Tag as string, target, StringComparison.Ordinal))
            {
                LevelSegmented.SelectedIndex = i;
                return;
            }
        }
    }

    private void OnLevelSegmentedChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_active && LevelSegmented?.SelectedItem is SegmentedItem item && item.Tag is string filter &&
            !string.Equals(VM.LogLevelFilter ?? "all", filter, StringComparison.Ordinal))
        {
            VM.LogLevelFilter = filter;
            _logMotion.Show(LogList);
        }
    }

    private void OnRowsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action is NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Reset) QueueScroll();
    }

    private void OnFollowChanged(object sender, RoutedEventArgs e) => QueueScroll();

    // 按数据变化而不是容器实现触发，避免虚拟化列表末项不在视口时停止跟随。
    private void QueueScroll()
    {
        if (!_active || !FollowTailSwitch.IsOn || _scrollQueued) return;
        _scrollQueued = true;
        if (!DispatcherQueue.TryEnqueue(ScrollToBottom)) _scrollQueued = false;
    }

    private void ScrollToBottom()
    {
        _scrollQueued = false;
        if (!_active || !FollowTailSwitch.IsOn || LogList.Items.Count == 0)
        {
            return;
        }

        LogList.ScrollIntoView(LogList.Items[^1]);
    }

    private void OnClear(object sender, RoutedEventArgs e)
    {
        var saved = VM.ClearLogsWithUndo();
        if (saved.Length == 0) return; // 连点一次空列表不应丢失上一次撤销。
        _clearedLines = saved;
        _clearNoticeTimer?.Stop();
        ClearNoticeBar.IsOpen = true;
        _logMotion.Stop();
        _clearNoticeTimer = DispatcherQueue.CreateTimer();
        _clearNoticeTimer.Interval = TimeSpan.FromSeconds(5);
        _clearNoticeTimer.IsRepeating = false;
        _clearNoticeTimer.Tick += (timer, _) =>
        {
            timer.Stop();
            if (!ReferenceEquals(timer, _clearNoticeTimer)) return;
            _clearNoticeTimer = null;
            _clearedLines = Array.Empty<string>();
            ClearNoticeBar.IsOpen = false;
        };
        _clearNoticeTimer.Start();
    }

    private void OnUndoClear(object sender, RoutedEventArgs e)
    {
        _clearNoticeTimer?.Stop();
        ClearNoticeBar.IsOpen = false;
        _clearNoticeTimer = null;
        var saved = _clearedLines;
        _clearedLines = Array.Empty<string>();
        if (saved.Length > 0)
        {
            VM.RestoreClearedLogs(saved);
            _logMotion.Show(LogList);
        }
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e) => VM.OpenDirectory("history-folder");

    private void ResetUndo()
    {
        _clearNoticeTimer?.Stop();
        _clearNoticeTimer = null;
        _clearedLines = [];
        ClearNoticeBar.IsOpen = false;
    }

    private void OnHistoryChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_active && sender is HostPageModels history && e.PropertyName == nameof(HostPageModels.PinnedHistoryBatch))
            SyncHistory(history);
    }

    private void SyncHistory(HostPageModels history)
    {
        ResetUndo();
        HistoryLabel.Text = history.PinnedHistoryBatch is string batch ? "批次 · " + batch : "正在跟随最新批次";
        FollowLatest.Visibility = history.PinnedHistoryBatch == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnFollowLatest(object sender, RoutedEventArgs e) => App.PageModels.FollowLatestHistory();

    private async void OnFindBatch(object sender, RoutedEventArgs e)
    {
        if (VM is not HostPageModels history || _historyView == null || XamlRoot == null || sender is not Button button) return;
        using var view = CancellationTokenSource.CreateLinkedTokenSource(_historyView.Token, history.HistoryConnection);
        button.IsEnabled = false;
        try
        {
            var runs = await history.BrowseHistoryAsync(view.Token);
            if (view.IsCancellationRequested) return;
            var filter = new TextBox { PlaceholderText = "搜索日期、状态或批次", MinWidth = 250 };
            var list = new ListView { MaxHeight = 360, SelectionMode = ListViewSelectionMode.Single };
            var panel = new StackPanel { Spacing = 8, Children = { filter, list } };
            var dialog = new ContentDialog { Title = "查找批次", XamlRoot = XamlRoot, Content = panel,
                PrimaryButtonText = "查看日志", CloseButtonText = "取消", IsPrimaryButtonEnabled = false };
            var shown = runs;
            void Search()
            {
                shown = runs.Where(r => HistoryReader.Describe(r).Contains(filter.Text.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
                list.ItemsSource = shown.Select(HistoryReader.Describe).ToArray();
                list.SelectedIndex = shown.Length > 0 ? 0 : -1;
                dialog.IsPrimaryButtonEnabled = shown.Length > 0;
                dialog.Title = shown.Length == 0 ? "没有匹配的批次" : "查找批次";
            }
            filter.TextChanged += (_, _) => Search();
            Search();
            dialog.Opened += (_, _) => { if (view.IsCancellationRequested) dialog.Hide(); };
            using var close = view.Token.Register(() => DispatcherQueue.TryEnqueue(() => { if (dialog.IsLoaded) dialog.Hide(); }));
            if (await DialogHelper.ShowAsync(dialog) == ContentDialogResult.Primary && !view.IsCancellationRequested &&
                shown.ElementAtOrDefault(list.SelectedIndex) is { } selected && Guid.TryParseExact(selected.Batch, "N", out var id))
                await history.LocateRunAsync(id, view.Token);
        }
        catch (Exception error)
        {
            if (!view.IsCancellationRequested)
            {
                FailureLog.Write("logs.find-batch", code: error.HResult, localOnly: true, coalesce: true);
                history.ShowMessage("无法读取历史批次，请检查后台连接后重试。");
            }
        }
        finally { button.IsEnabled = true; }
    }
}
