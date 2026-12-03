// -*- coding: utf-8 -*-
using System;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Models;
using Yomori.Services;
using Yomori.ViewModels;

namespace Yomori.Views;

public sealed partial class StatsPage : Page
{
    /// <summary>刷新反馈 2s 自动收起（字段持有防 GC）。</summary>
    private DispatcherQueueTimer? _refreshStatusTimer;

    public StatsPage()
    {
        InitializeComponent();
        VM.RefreshStats();
    }

    public MainViewModel VM => App.ViewModel;

    private void OnRefresh(object sender, RoutedEventArgs e)
    {
        VM.RefreshStats();
        _refreshStatusTimer?.Stop();
        RefreshStatusText.Text = $"更新于 {DateTime.Now:HH:mm:ss}";
        RefreshStatusText.Visibility = Visibility.Visible;
        _refreshStatusTimer = DispatcherQueue.CreateTimer();
        _refreshStatusTimer.Interval = TimeSpan.FromSeconds(2);
        _refreshStatusTimer.IsRepeating = false;
        _refreshStatusTimer.Tick += (timer, _) =>
        {
            timer.Stop();
            RefreshStatusText.Visibility = Visibility.Collapsed;
        };
        _refreshStatusTimer.Start();
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e) => VM.OpenDirectory(AppPaths.StatsDir);

    /// <summary>
    /// 打开桥目录根：会话通道的统计快照（stats.json）就落在各账户子目录里，
    /// 本机那份 runtime_stats 是空的时，排障要来这里看。
    /// </summary>
    private void OnOpenBridgeFolder(object sender, RoutedEventArgs e) =>
        VM.OpenDirectory(RdpChannelPaths.BridgeRoot());
}
