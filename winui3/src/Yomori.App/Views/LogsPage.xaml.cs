// -*- coding: utf-8 -*-
using System;
using System.Collections.Specialized;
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

    private readonly ILogsPage? _workspaceSource;
    public LogsPage() : this(null) { }
    internal LogsPage(ILogsPage? source)
    {
        _workspaceSource = source;
        InitializeComponent();
        if (source != null) PageHelp.Visibility = LogFolderAction.Visibility = Visibility.Collapsed;
        Loaded += (_, _) =>
        {
            if (_active) return;
            _active = true;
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
            FollowTailSwitch.Toggled -= OnFollowChanged;
            ((INotifyCollectionChanged)VM.FilteredLogLines).CollectionChanged -= OnRowsChanged;
            VM.DetachLogPage();
        };
    }

    internal ILogsPage VM => _workspaceSource ?? App.Logs;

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

    private void OnOpenFolder(object sender, RoutedEventArgs e) => VM.OpenDirectory(AppPaths.LogDir);
}
