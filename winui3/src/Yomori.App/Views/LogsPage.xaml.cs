// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Services;
using Yomori.ViewModels;

namespace Yomori.Views;

public sealed partial class LogsPage : Page
{
    private DispatcherQueueTimer? _clearNoticeTimer;
    private List<string> _clearedLines = new();

    public LogsPage()
    {
        InitializeComponent();
        Loaded += (_, _) => ScrollToBottom();
    }

    public MainViewModel VM => App.ViewModel;

    /// <summary>新日志进来时保持吸附在底部；关掉跟随就停。</summary>
    private void OnLogItemRendering(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (FollowTailSwitch.IsOn && args.ItemIndex >= VM.FilteredLogLines.Count - 1)
        {
            _ = DispatcherQueue.TryEnqueue(ScrollToBottom);
        }
    }

    private void ScrollToBottom()
    {
        if (!FollowTailSwitch.IsOn || LogList.Items.Count == 0)
        {
            return;
        }

        LogList.ScrollIntoView(LogList.Items[^1]);
    }

    private void OnClear(object sender, RoutedEventArgs e)
    {
        _clearedLines = VM.FilteredLogLines.Select(row => row.Text).ToList();
        VM.ClearLogs();
        _clearNoticeTimer?.Stop();
        ClearNoticeBar.IsOpen = true;
        _clearNoticeTimer = DispatcherQueue.CreateTimer();
        _clearNoticeTimer.Interval = TimeSpan.FromSeconds(5);
        _clearNoticeTimer.IsRepeating = false;
        _clearNoticeTimer.Tick += (timer, _) =>
        {
            timer.Stop();
            ClearNoticeBar.IsOpen = false;
        };
        _clearNoticeTimer.Start();
    }

    private void OnUndoClear(object sender, RoutedEventArgs e)
    {
        _clearNoticeTimer?.Stop();
        ClearNoticeBar.IsOpen = false;
        if (_clearedLines.Count > 0)
        {
            VM.RestoreClearedLogs(_clearedLines);
            _clearedLines.Clear();
        }
    }

    private void SetLevelFilter(string filter, string label)
    {
        VM.LogLevelFilter = filter;
        LevelFilterButton.Content = $"级别筛选：{label}";
    }

    private void OnLevelFilterAll(object sender, RoutedEventArgs e) => SetLevelFilter("all", "全部");

    private void OnLevelFilterWarnings(object sender, RoutedEventArgs e) => SetLevelFilter("warnings", "警告和错误");

    private void OnLevelFilterErrors(object sender, RoutedEventArgs e) => SetLevelFilter("errors", "仅错误");

    private void OnOpenFolder(object sender, RoutedEventArgs e) => VM.OpenDirectory(AppPaths.LogDir);
}
