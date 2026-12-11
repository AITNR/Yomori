// -*- coding: utf-8 -*-
using System;
using System.ComponentModel;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.Services;
using Yomori.ViewModels;

namespace Yomori.Views.Controls;

public sealed partial class NotificationDetailsView : UserControl
{
    private AppNotification? _item;
    private string? _displayedBody;
    private bool _tracking;

    public NotificationDetailsView() => InitializeComponent();

    private void SetTracking(bool tracking)
    {
        if (_tracking == tracking)
        {
            return;
        }

        _tracking = tracking;
        if (_item is not { } item)
        {
            return;
        }

        if (tracking)
        {
            item.PropertyChanged += OnItemChanged;
            Refresh();
        }
        else
        {
            item.PropertyChanged -= OnItemChanged;
        }
    }

    private void ShowNotification(AppNotification? item)
    {
        if (ReferenceEquals(_item, item))
        {
            return;
        }

        if (_tracking && _item is not null)
        {
            _item.PropertyChanged -= OnItemChanged;
        }

        _item = item;
        _displayedBody = null;
        if (_tracking && item is not null)
        {
            item.PropertyChanged += OnItemChanged;
        }

        Refresh();
        BodyScroll.ChangeView(null, 0, null, true);
    }

    public static async Task ShowDialogAsync(XamlRoot? root, AppNotification item)
    {
        if (root is null || App.MainWindow is not { } window)
        {
            return;
        }

        var details = new NotificationDetailsView();
        details.ShowNotification(item);
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Content = details,
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close,
        };

        void Resize()
        {
            details.Width = Math.Clamp(root.Size.Width - 104, 160, 680);
            details.Height = Math.Clamp(root.Size.Height - 160, 104, 570);
            dialog.Resources["ContentDialogMaxWidth"] = details.Width + 48;
        }

        void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => Resize();

        Resize();
        dialog.Opened += (_, _) => App.ViewModel.Notifications.MarkRead(item);
        root.Changed += OnRootChanged;
        try
        {
            // ContentDialog 托管内容的 Loaded 事件独立于弹窗的显示周期。
            details.SetTracking(true);
            await DialogHelper.ShowAsync(dialog);
        }
        finally
        {
            await DialogHelper.ToUiThreadAsync(window);
            details.SetTracking(false);
            root.Changed -= OnRootChanged;
        }
    }

    private void OnItemChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(AppNotification.Update) or nameof(AppNotification.Body))
        {
            Refresh();
        }
        else if (args.PropertyName is nameof(AppNotification.Progress) or nameof(AppNotification.DownloadStatus)
                 or nameof(AppNotification.DownloadedFile))
        {
            RefreshActions();
        }
    }

    private void Refresh()
    {
        var update = _item?.Update;
        Heading.Text = _item?.Title ?? string.Empty;
        Metadata.Text = update is null
            ? _item is { } item ? $"{item.KindText} · {item.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm}" : string.Empty
            : $"{update.CurrentVersion} → {update.Version} · {UpdateChannels.Label(update.Channel)}"
              + (update.PublishedAt is { } date ? $" · 发布于 {date.ToLocalTime():yyyy-MM-dd HH:mm}" : string.Empty);

        var body = update is null ? _item?.Body ?? string.Empty : update.Notes;
        if (_displayedBody != body)
        {
            _displayedBody = body;
            if (update is not null && !string.IsNullOrWhiteSpace(body))
            {
                ShowReleaseNotes(body);
            }
            else
            {
                BodyText.Text = update is not null ? "该发布未提供更新说明。" : body;
            }
        }

        RefreshActions();
    }

    private void ShowReleaseNotes(string notes)
    {
        BodyText.Inlines.Clear();
        var lines = notes.ReplaceLineEndings("\n").Split('\n');
        var codeFont = new FontFamily("Cascadia Mono, Consolas");
        var inCode = false;
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            var trimmed = line.TrimStart();
            var fence = trimmed.StartsWith("```", StringComparison.Ordinal)
                || trimmed.StartsWith("~~~", StringComparison.Ordinal);
            var run = new Run { Text = line };
            if (inCode || fence)
            {
                run.FontFamily = codeFont;
            }
            else if (trimmed.StartsWith('#'))
            {
                var heading = trimmed.TrimStart('#');
                if (heading.StartsWith(' '))
                {
                    run.Text = heading.TrimStart();
                    run.FontWeight = FontWeights.SemiBold;
                    run.FontSize = 16;
                }
            }

            BodyText.Inlines.Add(run);
            if (index + 1 < lines.Length)
            {
                BodyText.Inlines.Add(new LineBreak());
            }

            if (fence)
            {
                inCode = !inCode;
            }
        }
    }

    private void RefreshActions()
    {
        var item = _item;
        var inProgress = item?.HasProgress == true;
        var downloadComplete = !inProgress && item is { DownloadedFile.Length: > 0 };
        var caption = GetActionCaption(item);
        ActionButton.Content = inProgress ? "正在下载…" : caption;
        ActionButton.Visibility = inProgress || caption.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ActionButton.IsEnabled = !inProgress;
        ReleasePageButton.Visibility = item?.Update is { PageUrl.Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;

        DownloadProgress.Value = downloadComplete ? 100 : item?.ProgressValue ?? 0;
        DownloadProgress.IsIndeterminate = item?.IsProgressIndeterminate == true;
        ProgressTrack.Visibility = inProgress || downloadComplete ? Visibility.Visible : Visibility.Collapsed;
        StatusText.Text = downloadComplete ? $"100% · {item!.DownloadStatus}" : item?.DownloadStatus ?? string.Empty;
        StatusText.Visibility = StatusText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        DownloadFeedback.Visibility = inProgress || downloadComplete || StatusText.Text.Length > 0
            ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(StatusText, StatusText.Text.Length > 0 ? StatusText.Text : null);
    }

    private static string GetActionCaption(AppNotification? item)
    {
        if (item?.DownloadedFile is { Length: > 0 } file)
        {
            return MainViewModel.IsInstaller(file) ? "退出并安装" : "打开所在文件夹";
        }

        if (item?.Update is { DownloadUrl.Length: > 0 } update)
        {
            var extension = Path.GetExtension(UpdateService.FileNameFromUrl(update.DownloadUrl));
            return string.Equals(extension, ".zip", StringComparison.OrdinalIgnoreCase) ? "下载绿色包" : "下载安装包";
        }

        return item?.HasAction == true ? item.ActionText : string.Empty;
    }

    private void OnActionClicked(object sender, RoutedEventArgs e)
    {
        if (_item is { HasProgress: false } item)
        {
            _ = App.ViewModel.ExecuteNotificationActionAsync(item);
            RefreshActions();
        }
    }

    private void OnReleasePageClicked(object sender, RoutedEventArgs e)
    {
        if (_item is { Update: { } update } item)
        {
            App.ViewModel.OpenNotificationPage(item, update.PageUrl);
        }
    }
}
