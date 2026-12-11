// -*- coding: utf-8 -*-
using System;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Models;

namespace Yomori.Views;

public sealed partial class NotificationsPage : Page
{
    private const double TwoColumnMinWidth = 740;

    private AppNotification? _selected;
    private bool _isWide;
    private bool _showDetail;

    public NotificationsPage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            App.ViewModel.Notifications.Changed += OnNotificationsChanged;
            Details.SetTracking(true);
            RefreshList();
            ApplyLayout();
        };
        Unloaded += (_, _) =>
        {
            Details.SetTracking(false);
            App.ViewModel.Notifications.Changed -= OnNotificationsChanged;
        };
    }

    private void OnNotificationsChanged(object? sender, EventArgs args) => RefreshList();

    private void RefreshList()
    {
        var center = App.ViewModel.Notifications;
        if (_selected is not null && !center.Items.Contains(_selected))
        {
            _selected = null;
            _showDetail = false;
            Details.ShowNotification(null);
            ApplyLayout();
        }

        var search = SearchBox.Text.Trim();
        var filter = (FilterBox.SelectedItem as ComboBoxItem)?.Tag as string;
        var filtered = center.Items.Where(item => MatchesFilter(item, filter)
            && (search.Length == 0 || item.Title.Contains(search, StringComparison.OrdinalIgnoreCase))).ToList();

        if (!NotificationList.Items.Cast<AppNotification>().SequenceEqual(filtered))
        {
            NotificationList.ItemsSource = filtered;
        }

        NotificationList.SelectedItem = filtered.Contains(_selected) ? _selected : null;
        ListEmptyHint.Text = center.Items.Count == 0 ? "暂无通知" : "没有符合条件的通知";
        ListEmptyHint.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        MarkAllButton.IsEnabled = center.HasUnread;
        ClearButton.IsEnabled = center.Items.Count > 0;
    }

    private static bool MatchesFilter(AppNotification item, string? filter) => filter switch
    {
        null or "all" => true,
        "unread" => !item.IsRead,
        _ => item.Kind == filter,
    };

    private void OnSearchChanged(object sender, TextChangedEventArgs args)
    {
        if (IsLoaded)
        {
            RefreshList();
        }
    }

    private void OnFilterChanged(object sender, SelectionChangedEventArgs args)
    {
        if (IsLoaded)
        {
            RefreshList();
        }
    }

    private void OnContentSizeChanged(object sender, SizeChangedEventArgs args)
    {
        _isWide = args.NewSize.Width >= TwoColumnMinWidth;
        ApplyLayout();
    }

    private void ApplyLayout()
    {
        ListColumn.Width = _isWide ? new GridLength(300) : new GridLength(1, GridUnitType.Star);
        DetailColumn.Width = _isWide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Grid.SetColumn(DetailPanel, _isWide ? 1 : 0);
        DetailPanel.Margin = _isWide ? new Thickness(12, 0, 0, 0) : new Thickness(0);
        ListPanel.Visibility = _isWide || !_showDetail ? Visibility.Visible : Visibility.Collapsed;
        DetailPanel.Visibility = _isWide || _showDetail ? Visibility.Visible : Visibility.Collapsed;
        BackButton.Visibility = !_isWide && _showDetail ? Visibility.Visible : Visibility.Collapsed;
        DetailToolbar.Visibility = _selected is null ? Visibility.Collapsed : Visibility.Visible;
        Details.Visibility = DetailToolbar.Visibility;
        DetailEmptyHint.Visibility = _selected is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnNotificationClicked(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is not AppNotification item)
        {
            return;
        }

        // 等 ListView 完成点击处理，再从「未读」列表移除这条。
        DispatcherQueue.TryEnqueue(() =>
        {
            var center = App.ViewModel.Notifications;
            if (!IsLoaded || !center.Items.Contains(item))
            {
                return;
            }

            _selected = item;
            _showDetail = true;
            Details.ShowNotification(item);
            ApplyLayout();
            center.MarkRead(item);
            if (!_isWide)
            {
                BackButton.Focus(FocusState.Programmatic);
            }
        });
    }

    private void OnBackToList(object sender, RoutedEventArgs args)
    {
        _showDetail = false;
        ApplyLayout();
        SearchBox.Focus(FocusState.Programmatic);
    }

    private void OnDeleteNotification(object sender, RoutedEventArgs args) => App.ViewModel.Notifications.Remove(_selected);

    private void OnMarkAllRead(object sender, RoutedEventArgs args) => App.ViewModel.Notifications.MarkAllRead();

    private async void OnClear(object sender, RoutedEventArgs args) => await App.ViewModel.ConfirmClearNotificationsAsync();
}
