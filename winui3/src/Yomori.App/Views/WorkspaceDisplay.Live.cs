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
        var scope = new ComboBox { ItemsSource = new[] { "前台窗口", "整个桌面" }, SelectedIndex = 0,
            VerticalAlignment = VerticalAlignment.Center };
        var start = new Button { Content = "实时观察" };
        var state = new TextBlock { VerticalAlignment = VerticalAlignment.Center, MaxWidth = 420,
            TextTrimming = TextTrimming.CharacterEllipsis };
        var offer = new Button { Content = "等待委派" };
        bar.Children.Add(scope);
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
            bool desktop = scope.SelectedIndex == 1;
            scope.IsEnabled = false;
            offer.IsEnabled = false;
            start.Content = "停止观察";
            var window = WinRT.Interop.WindowNative.GetWindowHandle(this).ToInt64();
            var binding = tile.LiveBinding;
            Guid? review = null;
            Task? revocation = null;
            WorkspaceLiveControl? executor = null;
            WorkspaceLiveMode mode = WorkspaceLiveMode.Observe;
            Task? heartbeat = null;
            SkyRunControl? control = null;
            SkyInstruction? original = null;
            Guid? outstanding = null;
            Task? ack = null;
            var instructions = new HashSet<Guid>();
            bool Current() => !ct.IsCancellationRequested && !_closed && ReferenceEquals(session, stop) &&
                binding != Guid.Empty && tile.LiveBinding == binding;
            void Check() { if (!Current()) throw new OperationCanceledException(ct); }
            void Status(string message)
            {
                if (_closed || !ReferenceEquals(session, stop)) return;
                state.Text = message;
                ToolTipService.SetToolTip(state, message);
            }
            Task RevokeAsync()
            {
                if (review is not Guid ticket) return Task.CompletedTask;
                return revocation ??= tile.RevokeLiveAsync(window, ticket, binding);
            }
            // Do not wait for the peer process, audio or an in-flight input RPC
            // to finish before asking the Host to revoke the original review.
            var ui = DispatcherQueue;
            using var revokeOnStop = ct.Register(() =>
            {
                if (ui.HasThreadAccess) _ = RevokeAsync();
                else ui.TryEnqueue(() => { _ = RevokeAsync(); });
            });
            async Task<ContentDialogResult> ConfirmAsync(ContentDialog dialog)
            {
                Check();
                dialog.XamlRoot = root.XamlRoot;
                dialog.CloseButtonText = "取消";
                dialog.DefaultButton = ContentDialogButton.Close;
                using var hide = ct.Register(() => ui.TryEnqueue(() => { if (!_closed) dialog.Hide(); }));
                var choice = await dialog.ShowAsync();
                Check();
                return choice;
            }
            async Task MonitorAsync(Guid ticket)
            {
                try
                {
                    while (Current())
                    {
                        await Task.Delay(external || executor != null ? 600 : 2000, ct);
                        Check();
                        var phase = await tile.SkyProgressAsync(window, ticket);
                        if (phase != "video" && !(executor != null && phase == "executing")) break;
                        Check();
                        console.Refresh();
                        if (original != null && outstanding == null && control is { Connected: true, MediaReady: true,
                            Sending: false, WaitingForFrame: false, ClosingRound: false })
                        {
                            var next = await tile.InstructionAsync(window, ticket, original.Operation, ct);
                            Check();
                            if (next != null)
                            {
                                if (next.Operation != original.Operation || next.Strategy != original.Strategy || next.Request == Guid.Empty ||
                                    !instructions.Add(next.Request) || !control.Enqueue(next.Request.ToString("N"), next.Text))
                                    throw new CodexFailure("委派内容或模式已变化，已停止。请重新申请。");
                                outstanding = next.Request;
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
                if (binding == Guid.Empty) throw new CodexFailure("请等待单路直传画面就绪。");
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
                var view = await tile.PrepareLiveAsync(window, profile.Version, external, desktop, ct);
                review = view.Review!.Value;
                Check();
                if (!WorkspaceLiveApproval.MatchesScope(desktop, view))
                    throw new CodexFailure("返回的共享目标和所选范围不符，已取消本轮申请。", CodexIssue.InputTarget);
                if (external)
                {
                    Status($"请在 27 秒内让原客户端查询 targets 并发送{(desktop ? "桌面" : "窗口")}委派。未共享画面。");
                    var started = Environment.TickCount64;
                    while (original == null && Environment.TickCount64 - started < 27000)
                    {
                        original = await tile.InstructionAsync(window, review.Value, null, ct);
                        if (original == null) await Task.Delay(450, ct);
                        Check();
                    }
                    if (original == null) throw new CodexFailure("未收到委派，请重新申请。");
                    if (original.Operation == Guid.Empty || original.Request == Guid.Empty ||
                        original.Strategy is not ("auto" or "absolute" or "relative"))
                        throw new CodexFailure("委派标识或模式无效。请重新申请。");
                    instructions.Add(original.Request);
                }
                var voice = device == null ? "本轮仅文字，麦克风已禁用。" : $"可手动开麦：{device}。开麦后持续发送声音，直到关闭麦克风或停止观察。";
                var duration = external ? "两分钟" : "五分钟";
                var target = desktop ? "整个副会话桌面" : "副会话前台窗口";
                var strategy = original?.Strategy switch { "absolute" => "绝对定位", "relative" => "相对移动", _ => "自动（由本机选择）" };
                var prompt = original == null ? "" : $"外部委派 {original.Operation:N}\n请求模式为{strategy}。允许原客户端追加最多八条指令。请核对完整操作编号和以下文字。\n\n{original.Text}\n";
                var summary = $"{target} · {view.Program} · {view.Width} × {view.Height} · {Views.SettingsPage.MaskSkyAccount(account)} · {sky.Model}";
                bool canControl = sky.Control && snapshot.Snapshot.AllowInput &&
                    profile.Channels.SingleOrDefault(c => c.Id == tile.Target.Channel)?.InputLocked == false;
                var details = new TextBlock { TextWrapping = TextWrapping.Wrap,
                    Text = $"{summary}\n会发送实时画面和提交的文字，最多{duration}。切换本机窗口会停止。" +
                        (desktop ? "其他窗口、通知及弹窗也会被分享。" : "") + $"\n{voice}\n{prompt}" };
                var choice = await ConfirmAsync(new ContentDialog { Title = $"向实时服务共享{target}？",
                    Content = new ScrollViewer { Content = details, MaxHeight = 360 },
                    PrimaryButtonText = "仅观察", SecondaryButtonText = canControl ? "核对键鼠权限…" : "" });
                if (choice == ContentDialogResult.Secondary && canControl)
                {
                    var selected = await ApproveLiveControlAsync(summary, duration, original, ConfirmAsync);
                    if (selected == null) { Status("已取消共享和键鼠授权。"); return; }
                    mode = selected.Value;
                }
                else if (choice != ContentDialogResult.Primary) { Status("已取消共享。"); return; }
                await client.RequireAccountAsync(account, ct);
                Check();
                var pipe = await tile.OpenLiveAsync(window, profile.Version, view, original, mode, ct);
                Check();
                if (pipe.ServerPid != profile.Policy?.HostPid) throw new InvalidDataException();
                using var source = await WorkspaceLiveSource.ConnectAsync(pipe, review.Value, Check, ct);
                if (mode != WorkspaceLiveMode.Observe)
                {
                    executor = new(mode, external, Check, () => source.ReturnedFrame,
                        tile.BindLiveControl(window, profile.Version, review.Value));
                    start.Content = mode == WorkspaceLiveMode.Relative ? "停止共享和相对控制" : "停止共享和绝对控制";
                }
                if (original != null)
                {
                    var next = await tile.InstructionAsync(window, review.Value, original.Operation, ct);
                    if (next != original) throw new InvalidOperationException("委派已变化，未发送文字。");
                    outstanding = next.Request;
                }
                control = new(external ? null : device?.Id) { LocalConsole = !external, LineInput = !external && device?.Line == true,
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
                    _ => throw SkyReceipt.Invalid(), (_, _, _) => throw SkyReceipt.Invalid(),
                    executor is null ? new WorkspaceLiveObserver(Check) : executor, new());
                await SkydiveLive.RunAsync(drive, backend, engine, Check, token => client.RequireAccountAsync(account, token), Status, ct);
                Status(executor == null ? "观察已结束。" : "实时控制已结束，请核对操作效果。");
            }
            catch (OperationCanceledException) { Status(executor == null ? "观察已停止。" : "已停止共享并请求撤销控制。"); }
            catch (Exception ex)
            {
                FailureLog.Write("workspace.live", code: ex.HResult, localOnly: true);
                Status(ex is CodexFailure or InvalidOperationException ? ex.Message : "实时会话已中止，请检查账号、原窗口和直传连接。");
            }
            finally
            {
                stop.Cancel();
                var revoke = RevokeAsync();
                if (!_closed) { console.Unbind(); strip.Visibility = Visibility.Collapsed; }
                control?.Disconnect();
                if (ack != null) await ack;
                if (review.HasValue)
                {
                    try
                    {
                        await revoke;
                        if (executor?.Unconfirmed == true) Status("键鼠投递或释放未确认，请人工核对，勿重试。");
                        else if (executor?.AwaitingReleasedFrame == true) Status("键鼠已释放，共享流未确认操作后的新画面。请人工核对，勿重试。");
                    }
                    catch (Exception ex) { FailureLog.Write("workspace.live-revoke", code: ex.HResult, localOnly: true); Status("未确认后台停止，请检查连接。"); }
                }
                if (heartbeat != null) await heartbeat;
                session = null;
                if (!_closed) { start.Content = "实时观察"; offer.IsEnabled = scope.IsEnabled = true; }
            }
        }
    }

    private static async Task<WorkspaceLiveMode?> ApproveLiveControlAsync(string summary, string duration,
        SkyInstruction? instruction, Func<ContentDialog, Task<ContentDialogResult>> confirm)
    {
        var options = new[] { WorkspaceLiveMode.Absolute, WorkspaceLiveMode.Relative }
            .Where(mode => WorkspaceLiveApproval.Allowed(mode, instruction)).ToArray();
        var modes = new ComboBox { PlaceholderText = "请选择本轮控制模式", HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = options.Select(mode => mode == WorkspaceLiveMode.Relative ? "相对移动和键盘" : "绝对定位和键盘").ToArray() };
        var warning = instruction == null ? "模型将根据本机指令操作。" :
            $"外部委派 {instruction.Operation:N}\n原客户端可追加最多八条指令，本次最多 60 步，麦克风禁用。";
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap,
            Text = $"{summary}\n{warning}\n最多{duration}。授权后可真实发送按键、文字和鼠标操作。请关闭敏感窗口。切换本机窗口或点击停止可撤销。" });
        content.Children.Add(modes);
        content.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap,
            Text = "绝对定位使用共享画面的坐标。相对模式仅允许单次鼠标位移，键盘单独发送。每组结束后释放输入。" });
        var dialog = new ContentDialog { Title = "单独授权本轮键鼠控制？", Content = content,
            PrimaryButtonText = "共享并允许控制", IsPrimaryButtonEnabled = false };
        modes.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = modes.SelectedIndex >= 0;
        return await confirm(dialog) == ContentDialogResult.Primary && modes.SelectedIndex >= 0
            ? options[modes.SelectedIndex] : null;
    }
}
