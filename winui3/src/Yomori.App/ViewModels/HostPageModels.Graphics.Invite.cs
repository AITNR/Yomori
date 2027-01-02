using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Contracts;
using Yomori.Services;
using Yomori.Views;
using Decision = Yomori.ViewModels.GraphicsInviteReview.Decision;
using Outcome = Yomori.ViewModels.GraphicsInviteReview.Outcome;

namespace Yomori.ViewModels;

internal interface IGraphicsInvitePage
{
    Task ReviewGraphicsInviteAsync(string id, XamlRoot root, CancellationToken leave);
}

internal sealed partial class HostPageModels : IGraphicsInvitePage
{
    async Task IGraphicsInvitePage.ReviewGraphicsInviteAsync(string id, XamlRoot root, CancellationToken leave)
    {
        if (_graphicsPrompting) { Report("请先完成正在进行的画面确认。"); return; }
        var workspace = _session.WorkspaceId;
        var generation = _session.InteractionGeneration;
        using var scope = CancellationTokenSource.CreateLinkedTokenSource(leave, _session.PermissionReview);
        var ct = scope.Token;
        bool SameSession() => workspace != Guid.Empty && workspace == _session.WorkspaceId &&
            generation == _session.InteractionGeneration && _session.Connected;
        Snapshot? Live() => SameSession() && !ct.IsCancellationRequested && !_detached && !_graphicsClosing &&
            !_graphicsHidden && !_session.HasPending && App.MainWindow?.Content?.XamlRoot == root ? GraphicsSnapshot : null;
        _graphicsPrompting = true;
        try
        {
            if (Live() is not { } basis) { Report("请先接入后台并核实未决操作。"); return; }
            var review = new GraphicsInviteReview(basis, id);
            if (!review.Unchanged(basis))
            {
                Report("请核对当前通道、图形授权、代理、MCP 写入和 Skydive 外部申请权限，任务运行期间无法核对。");
                return;
            }
            var choices = GraphicsModes.Where(m => GraphicsInviteReview.Supports(m.Mode) &&
                (!review.Channel.InputLocked || m.Mode != "mstscax") &&
                (review.Original == null || review.Original.Mode == m.Mode)).ToArray();
            if (choices.Length == 0) { Report("原画面模式与通道授权不匹配。"); return; }
            var picker = new ComboBox { ItemsSource = choices.Select(m => $"{m.Label}（{m.Mode}）").ToArray(), MinWidth = 270,
                Header = "选择申请中的显示方式", SelectedIndex = choices.Length == 1 ? 0 : -1 };
            var select = new ContentDialog { XamlRoot = root, Title = "核对外部连接", Content = new StackPanel
            {
                Spacing = 10, Children = { new TextBlock { TextWrapping = TextWrapping.Wrap,
                    Text = $"{review.Channel.Name}（{id}）\n仅查询 MCP 连接或断开申请。请与发起人核对通道和显示方式。" }, picker }
            }, PrimaryButtonText = "查询申请", CloseButtonText = "取消", IsPrimaryButtonEnabled = picker.SelectedIndex >= 0 };
            picker.SelectionChanged += (_, _) => select.IsPrimaryButtonEnabled = picker.SelectedIndex >= 0;
            var selection = await ShowInviteDialogAsync(select, () => review.Unchanged(Live()), ct);
            if (!review.Unchanged(Live())) throw new OperationCanceledException();
            if (selection != ContentDialogResult.Primary || picker.SelectedIndex < 0) return;
            var (mode, label) = choices[picker.SelectedIndex];
            Task<Reply> Send(Command command, CancellationToken token)
            {
                // Only cleanup can outlive this page, always on the original connection.
                if (!SameSession()) throw new OperationCanceledException();
                return GraphicsSendAsync(command, review.Epoch, token);
            }
            void RevokeInput()
            {
                if (!_graphicsOwners.TryGetValue(id, out var owner)) return;
                if (review.Original is not { } original ||
                    !SurfaceIdentityKey.Of(review.Epoch, original).Matches(owner.Tile.Epoch, owner.Tile.Target))
                    throw new InvalidOperationException("画面持有者已变更。");
                owner.Owner.Revoke();
            }
            var result = await review.RunAsync(mode, Live, Send, () => _session.RefreshAsync(),
                (disconnect, code, valid) => ConfirmGraphicsInviteAsync(review, root, mode, label, disconnect, code, valid, ct),
                RevokeInput, ct, () => Environment.TickCount64);
            if (leave.IsCancellationRequested || _detached || _graphicsHidden || _graphicsClosing) return;
            if (!SameSession() || ct.IsCancellationRequested) throw new OperationCanceledException();
            Report(result switch
            {
                Outcome.Declined => "本机已拒绝，未发起连接或断开。",
                Outcome.Cancelled => "已取消核对，本机未同意申请。",
                Outcome.ConnectRequested => "已提交本次连接，请在当前通道核对登录状态。",
                Outcome.DisconnectRequested => "已提交本次断开，请核对原画面状态。",
                _ => "未能确认原画面操作结果，请核对后台状态，勿重复提交。"
            });
        }
        catch (Exception error)
        {
            // Do not propagate a reply, exception message or review code into logs or history.
            FailureLog.Write("graphics.invite", code: error.HResult, localOnly: true);
            if (leave.IsCancellationRequested || _detached || _graphicsHidden || _graphicsClosing) return;
            Report(!SameSession() ? "与原后台的连接已中断，结果未确认，请核对原通道，勿重复提交。" :
                error is TimeoutException ? "申请核对超时，请向发起人核实状态。" :
                "申请可能不存在、已撤回或已过期。请核对原通道、显示方式和授权，勿重复提交。");
        }
        finally { _graphicsPrompting = false; }
    }

    private async Task<Decision> ConfirmGraphicsInviteAsync(GraphicsInviteReview review, XamlRoot root,
        string mode, string label, bool disconnect, string code, Func<bool> valid, CancellationToken ct)
    {
        var target = review.Channel;
        var current = review.Original is { } surface
            ? $"{WorkspaceTile.SurfaceLabel(surface)}（进程 {surface.Pid}，{(surface.Mounted ? "已挂接" : "未挂接")}）"
            : "此通道没有图形连接";
        var scope = disconnect ? "仅断开本通道当前画面，不注销远程账户。" :
            "仅连接一次，可能切换已有会话。" + (mode switch
            {
                "direct_gpu" => "需要可信证书和配套独立代理，挂接会采集该桌面。",
                "embedded" => "需要可信证书及 AVC444 GPU 直显支持。",
                "mstscax" => "在独立原生窗口中查看。",
                _ => "通过窗口捕获显示。"
            });
        var verified = new CheckBox { Content = "已与发起人核对完整确认码、目标和操作", IsChecked = false };
        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = disconnect ? "同意外部断开申请？" : "同意外部连接申请？",
            Content = new ScrollViewer { MaxHeight = 390, Content = new StackPanel { Spacing = 10, Children =
            {
                new TextBlock { TextWrapping = TextWrapping.Wrap,
                    Text = "来源为 MCP 外部申请（yomori_connect）。后台未提供发起人身份，请通过可信渠道核对完整确认码。" },
                new TextBlock { Text = code, IsTextSelectionEnabled = false, TextWrapping = TextWrapping.Wrap, FontSize = 16 },
                new TextBlock { TextWrapping = TextWrapping.Wrap,
                    Text = $"通道　{target.Name}（{target.Id}）\n目标　{target.Host} · {target.Account}\n" +
                        $"画面　{label}（{mode}） · {target.Width} × {target.Height}\n当前　{current}\n" +
                        $"范围　{scope}不授予发起人查看画面或输入权限。\n" +
                        "申请在发起后 60 秒内有效，剩余时间未知。以后台复核为准。" },
                verified
            } } },
            PrimaryButtonText = disconnect ? "同意断开" : "同意连接", IsPrimaryButtonEnabled = false,
            SecondaryButtonText = "拒绝", CloseButtonText = "取消"
        };
        verified.Checked += (_, _) => dialog.IsPrimaryButtonEnabled = valid();
        verified.Unchecked += (_, _) => dialog.IsPrimaryButtonEnabled = false;
        var result = await ShowInviteDialogAsync(dialog, valid, ct);
        return result switch
        {
            ContentDialogResult.Primary when verified.IsChecked == true && valid() => Decision.Accept,
            ContentDialogResult.Secondary => Decision.Decline,
            _ => Decision.Cancel
        };
    }

    private async Task<ContentDialogResult> ShowInviteDialogAsync(ContentDialog dialog, Func<bool> valid, CancellationToken ct)
    {
        if (!valid()) throw new OperationCanceledException();
        dialog.DefaultButton = ContentDialogButton.Close;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        bool invalidated = false;
        void Recheck()
        {
            if (valid()) return;
            invalidated = true;
            if (dialog.IsLoaded) dialog.Hide();
        }
        var queue = dialog.DispatcherQueue;
        using var hide = ct.Register(() => queue.TryEnqueue(Recheck));
        GraphicsChanged += Recheck;
        void Tick(object? sender, object e) => Recheck();
        timer.Tick += Tick;
        timer.Start();
        try
        {
            var result = await dialog.ShowAsync();
            if (invalidated && valid()) throw new OperationCanceledException();
            return result;
        }
        finally
        {
            timer.Stop();
            timer.Tick -= Tick;
            GraphicsChanged -= Recheck;
            dialog.Content = null;
        }
    }
}
