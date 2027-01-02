using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Helpers;
using Yomori.Services;
using Yomori.ViewModels;

namespace Yomori.Views;

public sealed partial class StatsPage
{
    private Task ShowTimelineErrorAsync(TimelineEvent item) => item.Run == null ? Task.CompletedTask : ShowRunHistoryAsync(item.Run);

    private async Task ShowRunHistoryAsync(RuntimeStatsRun run)
    {
        if (_showingErrorScreenshot || XamlRoot is not { } root || !_active || _statsLifetime == null ||
            VM is not HostPageModels source || !Guid.TryParseExact(run.Record.SessionId, "N", out var batch)) return;
        _showingErrorScreenshot = true;
        CloseErrorPreview();
        using var view = CancellationTokenSource.CreateLinkedTokenSource(_statsLifetime.Token, source.HistoryConnection);
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(view.Token);
        try
        {
            var text = new TextBlock { Text = "正在读取该通道的批次异常…", TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            var dialog = new ContentDialog
            {
                XamlRoot = root, Title = run.Source + " · 批次异常与警告", CloseButtonText = "关闭",
                Content = new ScrollViewer { Content = text, MaxHeight = 460, MinWidth = Math.Min(320, Math.Max(0, root.Size.Width - 112)) },
                PrimaryButtonText = "查看批次日志", SecondaryButtonText = source.HistoryHasShots && run.Channel.Length > 0 ? "通道截图" : ""
            };
            Task? replay = null;
            dialog.Opened += (_, _) =>
            {
                if (view.IsCancellationRequested) dialog.Hide();
                else replay = ReplayAsync();
            };
            using var close = view.Token.Register(() => DispatcherQueue.TryEnqueue(() => { if (dialog.IsLoaded) dialog.Hide(); }));
            ContentDialogResult result;
            try { result = await DialogHelper.ShowAsync(dialog); }
            finally
            {
                reading.Cancel();
                if (replay != null) await replay;
            }
            if (view.IsCancellationRequested || !_active) return;
            if (result == ContentDialogResult.Primary) await source.LocateRunAsync(batch, view.Token);
            if (result == ContentDialogResult.Secondary) await source.ShowGraphicsShotsAsync(run.Record.SessionId, root, run.Channel);

            async Task ReplayAsync()
            {
                try
                {
                    var result = await source.HistoryFindingsAsync(run, reading.Token);
                    if (!reading.IsCancellationRequested) text.Text = result;
                }
                catch (Exception error)
                {
                    if (!reading.IsCancellationRequested)
                    {
                        FailureLog.Write("stats.replay-history", code: error.HResult, localOnly: true, coalesce: true);
                        text.Text = "暂时无法读取异常。仍可查看本批次的日志与任务事件。";
                    }
                }
            }
        }
        catch (Exception error)
        {
            if (!view.IsCancellationRequested)
            {
                FailureLog.Write("stats.show-run-history", code: error.HResult, localOnly: true, coalesce: true);
                VM.AppendLog("暂时无法打开批次详情。");
            }
        }
        finally { _showingErrorScreenshot = false; }
    }
}
