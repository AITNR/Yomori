using System.Security.Cryptography;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Contracts;
using Yomori.Services;

namespace Yomori;

internal sealed partial class WorkspaceDisplay
{
    private void AttachLiveConsole(Grid root, StackPanel bar, WorkspaceTile tile, Guid workspace)
    {
        var console = new WorkspaceSkyConsole();
        var start = new Button { Content = "实时观察" };
        var state = new TextBlock { VerticalAlignment = VerticalAlignment.Center, MaxWidth = 420,
            TextTrimming = TextTrimming.CharacterEllipsis };
        var offer = new Button { Content = "等待委派" };
        bar.Children.Add(start);
        bar.Children.Add(offer);
        bar.Children.Add(state);
        var strip = new Border { Child = console.Element, Visibility = Visibility.Collapsed };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(strip, 2);
        root.Children.Add(strip);
        CancellationTokenSource? session = null;
        void Stop() => session?.Cancel();
        Activated += (_, args) => { if (args.WindowActivationState == WindowActivationState.Deactivated) Stop(); };
        Closed += (_, _) => { Stop(); console.Dispose(); };
        start.Click += async (_, _) => await RunAsync(false);
        offer.Click += async (_, _) => await RunAsync(true);
        async Task RunAsync(bool external)
        {
            if (session != null) { Stop(); return; }
            using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            session = stop;
            var ct = stop.Token;
            offer.IsEnabled = false;
            start.Content = "停止观察";
            var window = WinRT.Interop.WindowNative.GetWindowHandle(this).ToInt64();
            Guid? review = null;
            Task? heartbeat = null;
            SkyRunControl? control = null;
            SkyInstruction? original = null;
            Guid? outstanding = null;
            Task? ack = null;
            bool Current() => !ct.IsCancellationRequested && !_closed && ReferenceEquals(session, stop) && tile.CanInput;
            void Check() { if (!Current()) throw new OperationCanceledException(ct); }
            void Status(string message)
            {
                if (_closed || !ReferenceEquals(session, stop)) return;
                state.Text = message;
                ToolTipService.SetToolTip(state, message);
            }
            async Task MonitorAsync(Guid ticket)
            {
                try
                {
                    while (Current())
                    {
                        await Task.Delay(external ? 600 : 2000, ct);
                        if (await tile.SkyProgressAsync(window, ticket) != "video") break;
                        Check();
                        console.Refresh();
                        if (original != null && outstanding == null && control is { Connected: true, MediaReady: true,
                            Sending: false, WaitingForFrame: false, ClosingRound: false })
                        {
                            var next = await tile.InstructionAsync(window, ticket, original.Operation, ct);
                            Check();
                            if (next != null)
                            {
                                outstanding = next.Request;
                                if (next.Operation != original.Operation || !control.Enqueue(next.Request.ToString("N"), next.Text))
                                    throw new InvalidOperationException();
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                catch (Exception ex) { FailureLog.Write("workspace.live-monitor", code: ex.HResult, localOnly: true); }
                finally { stop.Cancel(); }
            }
            async Task AcknowledgeAsync(Guid op, Guid request, bool sent)
            {
                try
                {
                    await tile.InstructionAsync(window, review!.Value, op, ct, request, sent);
                    if (sent && outstanding == request) outstanding = null;
                    else stop.Cancel();
                }
                catch (Exception error)
                {
                    FailureLog.Write("workspace.live-ack", code: error.HResult, localOnly: true);
                    stop.Cancel();
                }
            }
            try
            {
                Check();
                Status("正在核对当前工作区和账号…");
                var snapshot = await _client.SendAsync(new("snapshot"), Epoch, ct);
                if (snapshot.Snapshot?.Profile is not { Sky: { Enabled: true } sky } profile)
                    throw new CodexFailure("请在工作区设置中启用 Skydive。");
                SkydiveEngine.Validate(sky.Model, sky.Effort);
                using var client = await CodexAppServerClient.StartWorkspaceAsync(workspace, ct);
                var account = await client.AccountAsync(ct) ?? throw new CodexFailure("请在工作区设置中登录 Skydive。");
                account.RequireWorkspace();
                var engine = new SkydiveEngine(account.Workspace!, sky.Model, sky.Effort);
                SkyAudioInput? device = null;
                if (external && (!sky.Control || !sky.External || profile.Policy?.Mcp != "write"))
                    throw new CodexFailure("请先允许外部申请并明确授权后台 MCP 写入。");
                if (!external && sky.Voice)
                {
                    try
                    {
                        var devices = await SkydiveMicrophone.ListAsync();
                        var id = sky.DeviceHash == "" ? "" : devices.SingleOrDefault(d =>
                            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(d.Id))) == sky.DeviceHash)?.Id;
                        if (id != null) device = SkyAudioInput.Select(devices, id);
                    }
                    catch (Exception ex) { FailureLog.Write("workspace.live-devices", code: ex.HResult, localOnly: true); }
                }
                Check();
                var view = await tile.PrepareLiveAsync(window, profile.Version, external, ct);
                review = view.Review!.Value;
                Check();
                if (external)
                {
                    Status("请在 27 秒内让原客户端查询 targets 并发送委派。未共享画面。");
                    var started = Environment.TickCount64;
                    while (original == null && Environment.TickCount64 - started < 27000)
                    {
                        original = await tile.InstructionAsync(window, review.Value, null, ct);
                        if (original == null) await Task.Delay(450, ct);
                        Check();
                    }
                    if (original == null) throw new CodexFailure("未收到委派，请重新申请。");
                }
                var voice = device == null ? "本轮仅文字。" : $"可手动开麦：{device}。开麦后持续发送声音，直到关闭麦克风或停止观察。";
                var duration = external ? "两分钟" : "五分钟";
                var prompt = original == null ? "" : $"外部委派 {original.Operation:N}\n{original.Text}\n允许原客户端追加最多八条指令，不开麦。请核对完整操作编号。\n";
                var dialog = new ContentDialog { XamlRoot = root.XamlRoot, Title = "向实时服务共享前台窗口？",
                    Content = prompt + $"{view.Program} · {view.Width} × {view.Height} · {Views.SettingsPage.MaskSkyAccount(account)} · {sky.Model}\n" +
                         $"确认后会发送此窗口的实时画面和提交的文字，最多{duration}。仅可观察，不授权键鼠。切换到其他窗口会停止。\n" + voice,
                    PrimaryButtonText = "共享此窗口", CloseButtonText = "取消" };
                using (ct.Register(() => DispatcherQueue.TryEnqueue(() => { if (!_closed) dialog.Hide(); })))
                    if (await dialog.ShowAsync() != ContentDialogResult.Primary) { Status("已取消共享。"); return; }
                Check();
                await client.RequireAccountAsync(account, ct);
                var pipe = await tile.OpenLiveAsync(window, profile.Version, view, original?.Operation, ct);
                if (pipe.ServerPid != profile.Policy?.HostPid) throw new InvalidDataException();
                using var source = await WorkspaceLiveSource.ConnectAsync(pipe, review.Value, Check, ct);
                if (original != null)
                {
                    var next = await tile.InstructionAsync(window, review.Value, original.Operation, ct);
                    if (next != original) throw new InvalidOperationException("委派已变化，未发送文字。");
                    outstanding = next.Request;
                }
                control = new(device?.Id) { LocalConsole = !external, LineInput = device?.Line == true,
                    QueuedDraftCurrent = Current, InstructionStatus = (_, phase) =>
                    {
                        if (Current() && original != null && outstanding is Guid pending && phase is "sent" or "unknown" or "discarded")
                            ack = AcknowledgeAsync(original.Operation, pending, phase == "sent");
                        if (Current()) Status(phase switch { "queued" => "文字已排队", "sending" => "正在发送文字…",
                            "sent" => "文字已发送", _ => "请核对本轮文字状态" });
                    } };
                control.Attach(stop);
                console.Bind(control, Current, Stop, external: external);
                strip.Visibility = Visibility.Visible;
                heartbeat = MonitorAsync(review.Value);
                using var backend = await SkydiveBackend.OpenAsync(client, account, ct);
                Check();
                var drive = new SkydiveLive.Drive(source, null, original?.Text ?? "", control,
                    _ => throw SkyReceipt.Invalid(), (_, _, _) => throw SkyReceipt.Invalid(), new WorkspaceLiveObserver(Check), new());
                await SkydiveLive.RunAsync(drive, backend, engine, Check, token => client.RequireAccountAsync(account, token), Status, ct);
                Status("观察已结束。");
            }
            catch (OperationCanceledException) { Status("观察已停止。"); }
            catch (Exception ex)
            {
                FailureLog.Write("workspace.live", code: ex.HResult, localOnly: true);
                Status(ex is CodexFailure or InvalidOperationException ? ex.Message : "实时会话已中止，请检查账号、原窗口和直传连接。");
            }
            finally
            {
                stop.Cancel();
                if (!_closed) { console.Unbind(); strip.Visibility = Visibility.Collapsed; }
                control?.Disconnect();
                if (ack != null) await ack;
                if (review.HasValue)
                {
                    try { await tile.ReviewSkyAsync(window, review.Value, false); }
                    catch (Exception ex) { FailureLog.Write("workspace.live-revoke", code: ex.HResult, localOnly: true); Status("未确认后台停止，请检查连接。"); }
                }
                if (heartbeat != null) await heartbeat;
                session = null;
                if (!_closed) { start.Content = "实时观察"; offer.IsEnabled = true; }
            }
        }
    }
}
