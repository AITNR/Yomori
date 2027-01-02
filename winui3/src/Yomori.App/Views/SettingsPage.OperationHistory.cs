using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Helpers;
using Yomori.Services;

namespace Yomori.Views;

public sealed partial class SettingsPage
{
    private bool _viewingOperations;

    private async void OnOperationHistory(object sender, RoutedEventArgs e)
    {
        if (_viewingOperations || _unloaded || !IsLoaded) return;
        _viewingOperations = true;
        var generation = _loadGeneration;
        try { await ShowOperationHistoryAsync(generation); }
        catch (Exception error)
        {
            if (IsCurrentLoad(generation))
            {
                FailureLog.Write("settings.history-open", code: error.HResult, localOnly: true, coalesce: true);
                ShowSettingsStatus("无法查看操作记录，请检查后台连接后重试。");
            }
        }
        finally { _viewingOperations = false; }
    }

    private async Task ShowOperationHistoryAsync(long generation)
    {
        var reader = VM.OpenOperationHistory();
        if (!reader.Connected)
        {
            ShowSettingsStatus("请先连接后台，再查看操作记录。");
            return;
        }
        using var lifetime = new CancellationTokenSource();
        var token = lifetime.Token;
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var records = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        var scroll = new ScrollViewer { Content = records, MaxHeight = 320 };
        var dialog = new ContentDialog
        {
            Title = "后台操作记录",
            Content = new StackPanel { Spacing = 12, Children = { status, scroll } },
            PrimaryButtonText = "下一页", SecondaryButtonText = "首页", CloseButtonText = "关闭",
            IsPrimaryButtonEnabled = false, IsSecondaryButtonEnabled = false, DefaultButton = ContentDialogButton.Close
        };

        bool opened = false, loading = false;
        bool Current() => !token.IsCancellationRequested && IsCurrentLoad(generation) && IsLoaded && reader.Connected;
        void Dismiss()
        {
            if (token.IsCancellationRequested) return;
            lifetime.Cancel();
            if (opened) dialog.Hide();
        }
        void PageUnloaded(object sender, RoutedEventArgs args) => Dismiss();
        void ConnectionChanged() { if (!reader.Connected) Dismiss(); }

        async Task LoadAsync(bool first)
        {
            if (loading || !Current()) return;
            loading = true;
            dialog.IsPrimaryButtonEnabled = dialog.IsSecondaryButtonEnabled = false;
            status.Text = "正在读取操作记录…";
            records.Text = "";
            try
            {
                var page = await reader.ReadAsync(first, token);
                if (!Current()) return;
                status.Text = $"第 {page.Number} 页 · 待核实操作优先" + (page.More ? "" : " · 已到末页");
                records.Text = page.Text;
                scroll.ChangeView(null, 0, null, true);
                dialog.IsPrimaryButtonEnabled = page.More;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.settings-history.cancel.1f6a34fb", handledRoute: true);
            }
            catch (Exception error)
            {
                if (Current())
                {
                    FailureLog.Write("settings.history-read", code: error.HResult, localOnly: true, coalesce: true);
                    status.Text = error is InvalidDataException
                        ? "记录已变化或分页不完整，请从首页重新查看。" : "暂时无法读取操作记录，请点击首页重试。";
                }
            }
            finally
            {
                loading = false;
                if (Current()) dialog.IsSecondaryButtonEnabled = true;
            }
        }

        dialog.Opened += async (_, _) =>
        {
            opened = true;
            if (!Current()) { dialog.Hide(); return; }
            await LoadAsync(true);
        };
        dialog.PrimaryButtonClick += async (_, args) => { args.Cancel = true; await LoadAsync(false); };
        dialog.SecondaryButtonClick += async (_, args) => { args.Cancel = true; await LoadAsync(true); };
        dialog.Closing += (_, _) => lifetime.Cancel();
        var session = App.Session;
        Unloaded += PageUnloaded;
        session.Changed += ConnectionChanged;
        try { await DialogHelper.ShowAsync(dialog); }
        finally
        {
            session.Changed -= ConnectionChanged;
            Unloaded -= PageUnloaded;
            lifetime.Cancel();
        }
    }
}
