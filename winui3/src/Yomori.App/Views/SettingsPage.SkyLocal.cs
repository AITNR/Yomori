using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;
using Yomori.Contracts;
using Yomori.Services;
using Yomori.ViewModels;

namespace Yomori.Views;

public sealed partial class SettingsPage
{
    private sealed record LocalChoice(SkyLocalWindow Row, int Index)
    {
        public override string ToString() => $"{Index}. {Row.Program} · {Row.Width}×{Row.Height}" + (Row.Foreground ? " · 前台" : "");
    }
    private sealed class LocalRound(SkyEditorBasis basis, SurfaceIdentityKey key, Window owner)
    {
        internal readonly SkyEditorBasis Basis = basis;
        internal readonly SurfaceIdentityKey Key = key;
        internal readonly Window Owner = owner;
        internal readonly CancellationTokenSource Stop = new();
        internal string Status = "正在挂接已有直传画面…";
        internal Command? List;
        internal LocalChoice? Choice;
        internal Guid Ticket;
        internal long Expires = Environment.TickCount64 + 15000;
        internal bool Testing, Completed;
    }
    private LocalRound? _skyLocal;
    private readonly DispatcherTimer _skyLocalWatch = new() { Interval = TimeSpan.FromMilliseconds(200) };

    private void WireLocalSky()
    {
        SkyRefresh.Click += async (_, _) => await ListLocalSkyAsync();
        SkyPreview.Click += async (_, _) => await PreviewLocalSkyAsync();
        SkyTestStart.Click += async (_, _) => await TestLocalSkyAsync();
        SkyUseExe.Click += (_, _) =>
        {
            if (SkyIdle && _skyLocal is { Choice: { } choice } round && LocalSkyCurrent(round)) SkyExe.Text = choice.Row.Program;
        };
        SkyWindows.SelectionChanged += (_, _) =>
        {
            if (_skySync || _skyLocal is not { } round) return;
            if (!SkyIdle || !LocalSkyCurrent(round)) { EndLocalSky(); return; }
            ClearLocalImage();
            round.Choice = SkyWindows.SelectedItem as LocalChoice;
            round.Ticket = Guid.Empty;
            SkyResult.Text = "请核对所选窗口并在本机预览。";
            UpdateSky();
        };
        SkyTestEnabled.Toggled += (_, _) =>
        {
            if (_skySync || !_skyActive) return;
            if (!SkyTestEnabled.IsOn && _skyLocal?.Testing == true) EndLocalSky();
            UpdateSky();
        };
        SkyTestSteps.SelectionChanged += (_, _) => { if (!_skySync && _skyActive) UpdateSky(); };
        _skyLocalWatch.Tick += (_, _) =>
        {
            if (_skyLocal is not { } round || LocalSkyCurrent(round)) return;
            EndLocalSky();
            if (_skyActive && !_unloaded) SkyResult.Text = round.Testing ? "输入已停止，请核对原会话回执，勿补投。" : "窗口或画面已失效，请刷新窗口。";
        };
        Unloaded += (_, _) => EndLocalSky();
    }

    private void UpdateLocalSky(bool idle)
    {
        var local = _skyLocal;
        var choice = local?.Choice;
        SkyRefresh.IsEnabled = idle && SkySelectedChannel is { Enabled: true, InputLocked: false };
        SkyWindows.IsEnabled = idle && local?.List != null;
        SkyUseExe.IsEnabled = idle && choice != null;
        SkyPreview.IsEnabled = idle && choice != null && local?.Completed == false;
        SkyTestArea.Visibility = choice?.Row.Probe == true ? Visibility.Visible : Visibility.Collapsed;
        SkyTestEnabled.IsEnabled = idle && local != null && local.Ticket != Guid.Empty && SkyConfig.ControlEnabled;
        SkyTestSteps.IsEnabled = SkyTestEnabled.IsEnabled && SkyTestEnabled.IsOn;
        SkyTestStart.IsEnabled = SkyTestSteps.IsEnabled && SkyTestSteps.SelectedIndex is 0 or 1;
        SkyReady.Text = SkySelectedChannel == null ? "请先选择本机通道。" :
            SkySelectedChannel.InputLocked ? "通道输入已锁定。" :
            local == null ? "请先连接本机直传通道并结束其他控制，再刷新窗口。" : "同名窗口请按序号逐个核对，窗口列表最长有效 27 秒。";
    }
    private void ClearLocalImage()
    {
        SkySync(() => { SkyTestEnabled.IsOn = false; SkyTestSteps.SelectedIndex = 0; });
        SkyImage.Source = null;
        SkyImageArea.Visibility = Visibility.Collapsed;
    }
    private void LocalSkyFocus(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated) EndLocalSky();
    }
    private bool LocalSkyCurrent(LocalRound round) => ReferenceEquals(_skyLocal, round) && _skyActive && !_unloaded &&
        !round.Stop.IsCancellationRequested && !SkyPage.SkyBusy && SkyPage.SkyBasis == round.Basis &&
        Environment.TickCount64 < Math.Min(round.Expires, round.Choice?.Row.Expires ?? long.MaxValue) &&
        SkySelectedChannel?.Id == round.Key.Channel && App.SurfaceCell.Identity(round.Key.Channel) == round.Key &&
        SkyLocalDisplay.HostingWindow == round.Owner && SkyLocalDisplay.Display is { Failed: false } tile &&
        (round.List == null || tile.LiveBinding == round.List.Binding && tile.LiveBinding != Guid.Empty);

    private void EndLocalSky()
    {
        if (_skyLocal is not { } round) return;
        _skyLocal = null;
        _skyLocalWatch.Stop();
        round.Owner.Activated -= LocalSkyFocus;
        SkyPage.LocalSkyStopped -= EndLocalSky;
        round.Stop.Cancel();
        round.Stop.Dispose();
        if (round.List is { } list) _ = RevokeLocalSkyAsync(round.Basis, list);
        SkyLocalDisplay.Detach();
        SkyLocalDisplay.Visibility = Visibility.Collapsed;
        ClearLocalImage();
        SkySync(() => SkyWindows.ItemsSource = null);
        SkyResult.Text = round.Testing ? "本轮已停止，请核对原副会话的输入与释放结果，勿补投。" : "已停止本机预览。";
        UpdateSky();
    }
    private async Task RevokeLocalSkyAsync(SkyEditorBasis basis, Command list)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await SkyPage.LocalSkyAsync(basis, list with { Scope = "cancel" }, timeout.Token); }
        catch (Exception error)
        {
            // An unconfirmed revoke still matters after the preview has closed.
            FailureLog.Write("sky.settings-local-revoke", code: error.HResult, localOnly: true, coalesce: true);
            if (_skyActive && !_unloaded && _skyLocal == null) SkyResult.Text = "后台撤销回执未确认，已停止发送。请核对原画面，勿补投。";
        }
    }

    private async Task RunLocalSkyAsync(LocalRound round, Func<CancellationToken, Task> work)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(round.Stop.Token);
        stop.CancelAfter(TimeSpan.FromSeconds(30));
        _skyOperation = stop;
        UpdateSky();
        try { await work(stop.Token); }
        catch (Exception error)
        {
            if (ReferenceEquals(round, _skyLocal))
            {
                // EndLocalSky retires the round before cancellation. A live round can hit its own deadline.
                if (error is not OperationCanceledException || stop.IsCancellationRequested)
                    FailureLog.Write("sky.settings-local-operation", code: error.HResult, localOnly: true, coalesce: true);
                EndLocalSky();
                SkyResult.Text = round.Testing ? "未确认全部输入及释放。请核对原副会话和后台记录，勿重复投递。" :
                    "无法核验本机窗口，请检查原直传画面和配套代理，关闭弹出窗口并刷新。";
            }
        }
        finally { if (ReferenceEquals(_skyOperation, stop)) { _skyOperation = null; UpdateSky(); } }
    }
    private async Task ListLocalSkyAsync()
    {
        if (!SkyIdle || SkySelectedChannel is not { } channel || SkyPage.SkyBasis is not { } basis || App.MainWindow is not { } owner) return;
        if (App.SurfaceCell.Identity(channel.Id) is not { Mode: "direct_gpu" } key || key.Epoch != basis.Epoch ||
            App.SurfaceCell.IsSurfacePoppedOut(channel.Id)) { SkyResult.Text = "请先连接此通道的直传画面，并关闭弹出窗口。"; return; }
        if (_skyLocal is { } previous)
        {
            // Reuse the same healthy display lease, never a previous window or test ticket.
            if (!LocalSkyCurrent(previous)) { EndLocalSky(); return; }
            ClearLocalImage();
            SkySync(() => SkyWindows.ItemsSource = null);
            previous.Completed = false;
            previous.Choice = null;
            previous.Ticket = Guid.Empty;
        }
        var round = _skyLocal ??= new(basis, key, owner);
        await RunLocalSkyAsync(round, async token =>
        {
            if (round.List == null)
            {
                owner.Activated += LocalSkyFocus;
                SkyPage.LocalSkyStopped += EndLocalSky;
                SkyLocalDisplay.Visibility = Visibility.Visible;
                SkyLocalDisplay.Attach(key, owner, observer: false, popup: false);
                _skyLocalWatch.Start();
            }
            while (LocalSkyCurrent(round) && SkyLocalDisplay.Display?.LiveBinding == Guid.Empty) await Task.Delay(100, token);
            if (!LocalSkyCurrent(round) || SkyLocalDisplay.Display is not { } tile) throw new OperationCanceledException();
            long hwnd = WinRT.Interop.WindowNative.GetWindowHandle(owner).ToInt64();
            var list = round.List = tile.LocalSkyViewer(hwnd, basis.Version, basis.Revision);
            round.Expires = Environment.TickCount64 + 27000;
            round.Status = "正在读取本机窗口列表…";
            UpdateSky();
            var reply = await SkyPage.LocalSkyAsync(basis, list, token);
            if (!LocalSkyCurrent(round) || reply.SkyLocal is not { Windows: { Length: <= 32 } rows } result ||
                rows.Select(row => row.Id).Distinct().Count() != rows.Length) throw new InvalidOperationException();
            var choices = rows.Select((w, i) => new LocalChoice(w, i + 1)).OrderByDescending(x =>
                string.Equals(x.Row.Program, SkyExe.Text.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
            SkySync(() => { SkyWindows.ItemsSource = choices; SkyWindows.SelectedIndex = -1; });
            round.Status = "正在本机查看直传画面 · " + channel.DisplayName;
            SkyResult.Text = (choices.Length == 0 ? "未发现可预览窗口。" : "请选定窗口后在本机预览。") +
                (result.Partial ? "部分窗口无法列出。" : "");
        });
    }
    private async Task ShowLocalFrameAsync(LocalRound round, LocalChoice choice, Reply reply, CancellationToken token)
    {
        if (reply.ImageChunk is not { Length: > 0 and <= 368640 } png) throw new InvalidOperationException();
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream))
        {
            writer.WriteBytes(png);
            await writer.StoreAsync();
            writer.DetachStream();
        }
        stream.Seek(0);
        var image = new BitmapImage();
        await image.SetSourceAsync(stream);
        token.ThrowIfCancellationRequested();
        if (!LocalSkyCurrent(round) || round.Choice != choice) throw new OperationCanceledException();
        SkyImage.Source = image;
        SkyImageArea.Visibility = Visibility.Visible;
    }
    private async Task PreviewLocalSkyAsync()
    {
        if (!SkyIdle || _skyLocal is not { List: { } list, Choice: { } choice } round || !LocalSkyCurrent(round)) return;
        ClearLocalImage();
        round.Ticket = Guid.Empty;
        round.Status = "正在预览 · " + choice;
        await RunLocalSkyAsync(round, async token =>
        {
            var reply = await SkyPage.LocalSkyAsync(round.Basis, list with { Scope = "preview", Target = choice.Row.Id.ToString("N") }, token);
            await ShowLocalFrameAsync(round, choice, reply, token);
            round.Ticket = reply.SkyLocal!.Ticket;
            round.Status = "仅本机预览 · " + choice;
            SkyResult.Text = !choice.Row.Probe ? "仅本机预览，未上传。" : round.Ticket == Guid.Empty ?
                "仅可预览。请检查控制授权，并在副会话前台打开同次构建的全新固定测试窗口。" : "已核验固定测试窗口，请核对画面并逐轮确认。";
        });
    }
    private async Task TestLocalSkyAsync()
    {
        if (!SkyIdle || !SkyTestEnabled.IsOn || SkyTestSteps.SelectedIndex is not (0 or 1) ||
            _skyLocal is not { List: { } list, Choice: { } choice } round || !choice.Row.Probe ||
            !LocalSkyCurrent(round) || round.Ticket == Guid.Empty) return;
        int total = SkyTestSteps.SelectedIndex == 0 ? 1 : 5;
        string steps = total == 1 ? "仅按一次向右键" : "向右、打开菜单、向下滚动、选择 08、返回";
        await RunLocalSkyAsync(round, async token =>
        {
            var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "确认本轮真实键鼠输入？",
                Content = $"{SkySelectedChannel?.DisplayName} · {choice}\n通过 FreeRDP 执行{total}步，{steps}。不会上传画面或执行已保存的指令。",
                PrimaryButtonText = "仅允许本轮", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
            var queue = DispatcherQueue;
            using var hide = token.Register(() => queue.TryEnqueue(() => { if (dialog.IsLoaded) dialog.Hide(); }));
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || !LocalSkyCurrent(round) || round.Choice != choice || !SkyTestEnabled.IsOn)
            { if (ReferenceEquals(_skyLocal, round)) EndLocalSky(); return; }
            round.Testing = true;
            for (int i = 0; i < total; ++i)
            {
                token.ThrowIfCancellationRequested();
                if (!LocalSkyCurrent(round) || round.Choice != choice || round.Ticket == Guid.Empty || !SkyTestEnabled.IsOn)
                    throw new OperationCanceledException();
                var request = list with { Operation = Guid.NewGuid(), Enabled = true, Target = round.Ticket.ToString("N"),
                    Scope = i != 0 ? "next" : total == 1 ? "one" : "five" };
                round.Ticket = Guid.Empty;
                round.Status = $"固定实测 {i + 1}/{total} · 等待新画面和释放回执";
                UpdateSky();
                var reply = await SkyPage.LocalSkyAsync(round.Basis, request, token);
                if (reply.SkyLocal is not { } result || result.Confirmed != i + 1 ||
                    (result.Ticket == Guid.Empty) != (result.Confirmed == total)) throw new InvalidOperationException();
                await ShowLocalFrameAsync(round, choice, reply, token);
                round.Ticket = result.Ticket;
                SkyResult.Text = $"已确认 {result.Confirmed}/{total} 步，{result.Events} 个事件，按住 0。";
                if (i + 1 < total) await Task.Delay(600, token);
            }
            round.Testing = false;
            round.Completed = true;
            round.Status = "本轮已结束。再次实测前请重开专用窗口并刷新。";
            SkySync(() => SkyTestEnabled.IsOn = false);
        });
    }
}
