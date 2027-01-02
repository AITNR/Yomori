using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Helpers;
using Yomori.ViewModels;
using FailureLog = global::Yomori.Services.FailureLog;

namespace Yomori.Views;

public sealed partial class StatsPage
{
    private Visibility ChannelTotalsVisibility => VM is IChannelTotalsPage ? Visibility.Visible : Visibility.Collapsed;

    private async void OnShowChannelTotals(object sender, RoutedEventArgs e)
    {
        if (!_active || _statsLifetime == null || XamlRoot is not { } root || sender is not Button button ||
            VM is not IChannelTotalsPage source) return;
        using var view = CancellationTokenSource.CreateLinkedTokenSource(_statsLifetime.Token, source.HistoryConnection);
        var token = view.Token;
        button.IsEnabled = false;
        try
        {
            const int pageSize = 5;
            var text = new TextBlock { Text = "正在读取通道累计…", TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            var scroll = new ScrollViewer { Content = text, MaxHeight = 380, MinWidth = Math.Clamp(root.Size.Width - 112, 0, 380) };
            var dialog = new ContentDialog
            {
                XamlRoot = root, Title = "通道累计", CloseButtonText = "关闭",
                PrimaryButtonText = "上一页", SecondaryButtonText = "下一页",
                IsPrimaryButtonEnabled = false, IsSecondaryButtonEnabled = false,
                Content = new StackPanel
                {
                    Spacing = 12,
                    Children =
                    {
                        new TextBlock { Text = "按通道汇总后台所有日期的批次，含本机。与 60 天任务趋势分开计算，未计入旧版导入记录。", TextWrapping = TextWrapping.Wrap },
                        scroll
                    }
                }
            };
            string[] rows = [];
            int index = 0;
            void Display(int page)
            {
                if (token.IsCancellationRequested || page < 0 || page * pageSize >= rows.Length) return;
                index = page;
                int pages = (rows.Length - 1) / pageSize + 1;
                dialog.Title = $"通道累计 · {page + 1}/{pages}";
                text.Text = string.Join("\n\n", rows.Skip(page * pageSize).Take(pageSize));
                scroll.ChangeView(null, 0, null, true);
                dialog.IsPrimaryButtonEnabled = page > 0;
                dialog.IsSecondaryButtonEnabled = page + 1 < pages;
            }
            dialog.PrimaryButtonClick += (_, args) => { args.Cancel = true; Display(index - 1); };
            dialog.SecondaryButtonClick += (_, args) => { args.Cancel = true; Display(index + 1); };
            dialog.Opened += async (_, _) =>
            {
                if (token.IsCancellationRequested) { dialog.Hide(); return; }
                try
                {
                    rows = await source.ReadChannelTotalsAsync(token);
                    if (token.IsCancellationRequested) return;
                    if (rows.Length == 0) text.Text = "暂无已结束或待核实的通道批次。";
                    else Display(0);
                }
                catch (Exception error)
                {
                    if (!token.IsCancellationRequested)
                    {
                        FailureLog.Write("stats.read-channel-totals", code: error.HResult, localOnly: true, coalesce: true);
                        text.Text = "通道累计读取失败或记录已变化，请关闭后重试。";
                    }
                }
            };
            using var close = token.Register(() => DispatcherQueue.TryEnqueue(() => { if (dialog.IsLoaded) dialog.Hide(); }));
            await DialogHelper.ShowAsync(dialog);
        }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested)
            {
                FailureLog.Write("stats.show-channel-totals", code: error.HResult, localOnly: true, coalesce: true);
                VM.AppendLog("暂时无法打开通道累计。");
            }
        }
        finally
        {
            view.Cancel();
            button.IsEnabled = true;
        }
    }
}
