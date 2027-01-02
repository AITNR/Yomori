using System.Security.Cryptography;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Contracts;
using Yomori.Services;

namespace Yomori.ViewModels;

internal sealed partial class HostPageModels
{
    // Only comparisons survive a pause. Never carry an instruction, device, input mode,
    // approval or media connection into the next review.
    private sealed class SkyLiveSequence
    {
        internal CodexAccount? Account;
        internal bool ResumeRequested;
        internal bool Desktop;
        internal string? Program;
        internal readonly HashSet<Guid> Reviews = [];
        internal readonly HashSet<Guid> Operations = [];
        internal readonly HashSet<Guid> Requests = [];
    }

    private async Task SkyLiveAsync(WorkspaceTile tile, long window, Guid binding, SkyEditorBasis basis, bool external,
        WorkspaceSkyConsole console, CancellationTokenSource stop, Func<bool> Valid, Action<string> Status,
        Func<ContentDialog, Task<ContentDialogResult>> ConfirmAsync, SkyLiveSequence sequence)
    {
        using var segment = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        var ct = segment.Token;
        bool Current() => !ct.IsCancellationRequested && Valid();
        bool continuing = sequence.Account != null;
        bool paused = false, revoked = false;
        Guid? review = null;
        Task? revocation = null;
        WorkspaceLiveControl? executor = null;
        WorkspaceLiveMode mode = WorkspaceLiveMode.Observe;
        Task? heartbeat = null;
        SkyRunControl? control = null;
        SkyInstruction? original = null;
        Guid? outstanding = null;
        Task? ack = null;
        void Check() { if (!Current()) throw new OperationCanceledException(ct); }
        Task RevokeAsync()
        {
            if (review is not Guid ticket) return Task.CompletedTask;
            return revocation ??= tile.RevokeLiveAsync(window, ticket, binding);
        }
        // Do not wait for the peer process, audio or an in-flight input RPC
        // to finish before asking the Host to revoke the original review.
        var ui = tile.Body.DispatcherQueue;
        using var revokeOnStop = ct.Register(() =>
        {
            if (ui.HasThreadAccess) _ = RevokeAsync();
            else ui.TryEnqueue(() => { _ = RevokeAsync(); });
        });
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
                                !sequence.Requests.Add(next.Request) || !control.Enqueue(next.Request.ToString("N"), next.Text))
                                throw new CodexFailure("委派内容或模式已变化，已停止。请重新申请。");
                            outstanding = next.Request;
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.sky.monitor-end.15661d24", handledRoute: true);
            }
            catch (Exception ex) { FailureLog.Write("sky.live-monitor", code: ex.HResult, localOnly: true); stop.Cancel(); }
            finally { if (!ct.IsCancellationRequested) stop.Cancel(); }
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
                FailureLog.Write("sky.live-ack", code: error.HResult, localOnly: true);
                stop.Cancel();
            }
        }
        try
        {
            Check();
            var profiles = external || continuing ? null : await SkyProfilesAsync(basis, ct);
            Check();
            var scope = new ComboBox { Header = "本轮共享范围", ItemsSource = new[] { "前台窗口", "整个副会话桌面" }, SelectedIndex = 0 };
            if (continuing) { scope.SelectedIndex = sequence.Desktop ? 1 : 0; scope.IsEnabled = false; }
            var panel = new StackPanel { Spacing = 10 };
            panel.Children.Add(scope);
            var candidates = profiles?.Profiles.Where(p => p.ChannelId == tile.Target.Channel)
                .OrderByDescending(p => p.Id == profiles.DriveProfileId).ToArray() ?? [];
            var choose = new ComboBox { Header = "窗口配置（可选）", ItemsSource = new[] { "不使用已保存的指令" }
                .Concat(candidates.Select(p => p.Name)).ToArray(), SelectedIndex = 0 };
            if (candidates.Length != 0) panel.Children.Add(choose);
            scope.SelectionChanged += (_, _) => { choose.SelectedIndex = 0; choose.IsEnabled = scope.SelectedIndex == 0; };
            panel.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Text = external ?
                "本次仅等待一个外部委派。核对指令并确认前不会共享画面。" :
                "核对实际目标后再确认共享范围、指令和键鼠权限。整个桌面可能包含其他窗口和通知。" });
            if (await ConfirmAsync(new ContentDialog { Title = "选择要检查的目标", Content = panel,
                PrimaryButtonText = external ? "等待委派" : "检查目标" }) != ContentDialogResult.Primary)
            { Status("已取消目标检查。"); return; }
            bool desktop = scope.SelectedIndex == 1;
            var local = !desktop && !external && !continuing && choose.SelectedIndex > 0 ? candidates[choose.SelectedIndex - 1] : null;
            Status("正在核对目标和账号…");
            var snapshot = await _session.QueryAsync(new("snapshot"), ct);
            Check();
            if (snapshot.Error != null || snapshot.Snapshot is not { Profile: { Sky: { Enabled: true } sky } profile } ||
                snapshot.Position.Epoch != basis.Epoch || profile.Version != basis.Version || snapshot.Snapshot.Active != null)
                throw new CodexFailure("后台或配置已变化，请重新确认。");
            SkydiveEngine.Validate(sky.Model, sky.Effort);
            using var client = await CodexAppServerClient.StartWorkspaceAsync(basis.Workspace, ct);
            var account = await client.AccountAsync(ct) ?? throw new CodexFailure("请在设置中登录 Skydive。");
            account.RequireWorkspace();
            if (continuing && (account != sequence.Account || desktop != sequence.Desktop))
                throw new CodexFailure("账号或共享范围已变化，请重新开始。");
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
                catch (Exception ex) { FailureLog.Write("sky.live-devices", code: ex.HResult, localOnly: true); }
            }
            Check();
            var view = await tile.PrepareLiveAsync(window, profile.Version, external, desktop, ct);
            review = view.Review!.Value;
            Check();
            if (!WorkspaceLiveApproval.MatchesScope(desktop, view))
                throw new CodexFailure("返回的共享目标和所选范围不符，已取消本轮申请。", CodexIssue.InputTarget);
            if (!sequence.Reviews.Add(review.Value) || continuing && !string.Equals(sequence.Program, view.Program, StringComparison.OrdinalIgnoreCase))
                throw new CodexFailure("核对编号重复或目标程序已变化，请重新开始。", CodexIssue.InputTarget);
            sequence.Account = account;
            sequence.Desktop = desktop;
            sequence.Program = view.Program;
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
                if (!sequence.Operations.Add(original.Operation) || !sequence.Requests.Add(original.Request))
                    throw new CodexFailure("请提交新的委派申请，旧指令不会重发。");
            }
            if (local != null && (local.ChannelId != tile.Target.Channel ||
                local.ProcessExe.Length != 0 && !local.ProcessExe.Equals(view.Program, StringComparison.OrdinalIgnoreCase) ||
                local.InstructionTemplate.Length > 800 || local.InstructionTemplate.Any(char.IsControl)))
                throw new CodexFailure("窗口配置与实际进程不一致或指令无效，请重新选择。");
            var localPrompt = local == null ? "" : $"配置「{local.Name}」 · 允许的输入模式 {local.Strategy}。" +
                (local.ProcessExe.Length > 0 && local.Strategy != "absolute" ?
                    $"相对移动水平 {local.Horizontal}%、垂直 {local.Vertical}%，垂直反转{(local.Invert ? "开" : "关")}。" : "") +
                (local.InstructionTemplate.Length == 0 ? "" : $"\n确认后将发送以下指令：\n{local.InstructionTemplate}");
            var voice = device == null ? "本轮仅文字，麦克风已禁用。" : $"可手动开麦：{device}。开麦后持续发送声音，直到关闭麦克风或停止观察。";
            var duration = external ? "两分钟" : "五分钟";
            var target = desktop ? "整个副会话桌面" : "副会话前台窗口";
            var strategy = original?.Strategy switch { "absolute" => "绝对定位", "relative" => "相对移动", _ => "自动（由本机选择）" };
            var prompt = original == null ? localPrompt : $"外部委派 {original.Operation:N}\n请求模式为{strategy}。允许原客户端追加最多八条指令。请核对完整操作编号和以下文字。\n\n{original.Text}\n";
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
                var selected = await ApproveLiveControlAsync(summary, duration, original, local?.Strategy, ConfirmAsync);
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
                var policy = mode == WorkspaceLiveMode.Relative && !external && !desktop &&
                    local is { ProcessExe.Length: > 0 } && string.Equals(local.ProcessExe, view.Program, StringComparison.OrdinalIgnoreCase)
                    ? new InputPolicy("relative", local.Horizontal, local.Vertical, local.Invert) : null;
                executor = new(mode, external, Check, () => source.ReturnedFrame,
                    tile.BindLiveControl(window, profile.Version, review.Value), policy);
                Status(mode == WorkspaceLiveMode.Relative ? "允许本轮相对控制。" : "允许本轮绝对控制。");
            }
            if (original != null)
            {
                var next = await tile.InstructionAsync(window, review.Value, original.Operation, ct);
                if (next != original) throw new InvalidOperationException("委派已变化，未发送文字。");
                outstanding = next.Request;
            }
            control = new(external ? null : device?.Id) { LocalConsole = !external, LineInput = !external && device?.Line == true,
                InitialDraftCurrent = Current, QueuedDraftCurrent = Current, InstructionStatus = (_, phase) =>
                {
                    // Pause drops queued text synchronously, before it cancels the segment.
                    if (control?.Paused == true || !Current()) return;
                    if (original != null && outstanding is Guid pending && phase is "sent" or "unknown" or "discarded")
                        ack = AcknowledgeAsync(original.Operation, pending, phase == "sent");
                    if (Current()) Status(phase switch { "queued" => "文字已排队", "sending" => "正在发送文字…",
                        "sent" => "文字已发送", _ => "请核对本轮文字状态" });
                } };
            control.Attach(segment);
            console.Bind(control, Current, () => stop.Cancel(), external: external);
            heartbeat = MonitorAsync(review.Value);
            using var backend = await SkydiveBackend.OpenAsync(client, account, ct);
            Check();
            var drive = new SkydiveLive.Drive(source, null, original?.Text ?? local?.InstructionTemplate ?? "", control,
                _ => throw SkyReceipt.Invalid(), (_, _, _) => throw SkyReceipt.Invalid(),
                executor is null ? new WorkspaceLiveObserver(Check) : executor, new());
            await SkydiveLive.RunAsync(drive, backend, engine, Check, token => client.RequireAccountAsync(account, token),
                text => { if (Current()) Status(text); }, ct);
            Status(executor == null ? "观察已结束。" : "实时控制已结束，请核对操作效果。");
        }
        catch (OperationCanceledException)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.sky.live-cancel.3ad6c78a", handledRoute: true);
            paused = control?.Paused == true && ct.IsCancellationRequested && Valid();
            Status(paused ? "正在撤回共享和输入权限…" : executor == null ? "已取消共享。" : "已停止共享并请求撤销控制。");
        }
        catch (Exception ex)
        {
            FailureLog.Write("sky.live", code: ex.HResult, localOnly: true);
            Status(ex is CodexFailure ? ex.Message : "实时会话已中止，请检查账号、原窗口和直传连接。");
        }
        finally
        {
            segment.Cancel();
            var revoke = RevokeAsync();
            console.Unbind();
            control?.Disconnect();
            if (ack != null) await ack;
            if (review.HasValue)
            {
                try
                {
                    await revoke;
                    revoked = true;
                    if (stop.IsCancellationRequested && executor != null && !executor.Unconfirmed && !executor.AwaitingReleasedFrame)
                        Status("已撤回本轮授权，请核对操作效果。");
                    if (executor?.Unconfirmed == true) Status("键鼠投递或释放未确认，请人工核对，勿重试。");
                    else if (executor?.AwaitingReleasedFrame == true) Status("键鼠已释放，共享流未确认操作后的新画面。请人工核对，勿重试。");
                }
                catch (Exception ex) { FailureLog.Write("sky.live-revoke", code: ex.HResult, localOnly: true); Status("未确认后台停止，请检查连接。"); }
            }
            if (heartbeat != null) await heartbeat;
        }
        if (!paused || !revoked || !Valid() || control == null || executor?.Unconfirmed == true || executor?.AwaitingReleasedFrame == true)
            return;
        Status(external ? "已暂停并撤回委派。15 秒内可继续核对新申请，须重新确认。" : "已暂停。继续时重新核对目标和权限，保持静音，不重发原指令。");
        try { sequence.ResumeRequested = await console.WaitForResumeAsync(control, Valid, () => tile.Frames, stop.Token) && Valid(); }
        catch (TimeoutException error) when (external)
        {
            FailureLog.Write("sky.live-pause-expired", code: error.HResult, level: FailureLog.Level.Info, localOnly: true);
            Status("等待继续已超时，旧委派已撤回。请重新申请。");
        }
    }

    private static async Task<WorkspaceLiveMode?> ApproveLiveControlAsync(string summary, string duration,
        SkyInstruction? instruction, string? localStrategy, Func<ContentDialog, Task<ContentDialogResult>> confirm)
    {
        var options = new[] { WorkspaceLiveMode.Absolute, WorkspaceLiveMode.Relative }
            .Where(mode => WorkspaceLiveApproval.Allowed(mode, instruction) && (localStrategy is null or "auto" ||
                (mode == WorkspaceLiveMode.Absolute ? localStrategy == "absolute" : localStrategy == "relative"))).ToArray();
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
