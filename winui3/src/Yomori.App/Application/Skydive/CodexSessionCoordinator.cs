using Yomori.Domain.Skydive;
using Yomori.Services;

namespace Yomori.UseCases.Skydive;

// One coordinator per main VM. All state transitions run on the UI thread. A revoked
// observation stays registered until the outstanding read / RPC has actually unwound.
internal sealed partial class CodexSessionCoordinator
{
    private CancellationTokenSource? _operation;
    private TaskCompletionSource? _settled;
    private CodexObservationGuard? _grant;
    private WindowGpuCapture? _slot;
    private CodexWindow? _bound;
    private bool _cleanupFailed;
    private FreeRdpChannelInput? _input;
    internal bool Testing { get; private set; }
    internal bool InputUncertain { get; private set; } = !FreeRdpChannelInput.CheckRecovery();
    internal bool HeaderOwns => HeaderTarget != null;
    internal bool CanTest => _input is { Challenge: false } && !InputUncertain && !PreviewExpired && !Revoked;
    internal string? TestHint { get; private set; }

    internal CodexWindow? Preview => _slot?.Window;
    internal bool PreviewExpired => (_slot?.Expired == true);
    internal bool Busy => _settled != null;
    internal bool Blocked => _cleanupFailed;
    internal bool Releasing { get; private set; }
    internal bool Revoked => _grant?.Token.IsCancellationRequested == true;
    internal Task Settled => _settled?.Task ?? Task.CompletedTask;

    // UI-thread coordination: no late worker may clear a newly reserved marker.
    internal bool RefreshRecovery()
    {
        // A retired capture or peer may still require an application restart.
        // Its quarantine is separate from the logged-off session's input marker.
        if (Busy || Testing || Releasing || _grant != null && !(_cleanupFailed && Revoked)) return false;
        InputUncertain = !FreeRdpChannelInput.CheckRecovery();
        if (!InputUncertain)
        {
            CodexObservationGuard.RecoveryVerified();
            if (TestHint == FreeRdpChannelInput.UncertainMessage) TestHint = null;
        }
        return !InputUncertain && !Blocked;
    }
    internal async Task RecheckAfterLogoffAsync()
    {
        if (!InputUncertain && !FreeRdpChannelInput.HasPending) return;
        if (Busy) await Settled;
        RefreshRecovery();
    }

    internal SkyStopTrace StopTrace { get; private set; } = new();
    internal Task StopAsync(SkyStopReason reason = SkyStopReason.User)
    {
        if (Busy || _grant != null) StopTrace.Mark(reason);
        _grant?.Revoke();
        if (Busy)
        {
            var pending = Settled;
            _operation?.Cancel();
            return pending;
        }
        if (_grant == null || Blocked) return Task.CompletedTask;
        var settled = _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return ClosePreviewAsync(settled);
    }

    private async Task ClosePreviewAsync(TaskCompletionSource settled)
    {
        try { await ReleaseAsync(); }
        finally { _settled = null; settled.TrySetResult(); }
    }

    private async Task ReleaseAsync()
    {
        if (_grant is not { } grant || _cleanupFailed) return;
        Releasing = true;
        _input = null;
        TestHint = null;
        grant.Revoke();
        if (_bound != null) _bound.Target.Client.InputStarting -= grant.ManualInput;
        try
        {
            if (_slot != null) await _slot.CloseSourceAsync();
            _slot?.Dispose();
        }
        catch
        {
            FailureLog.Write("codex.preview-release");
            _cleanupFailed = true;
            return; // Do not hand a second target a lease after uncertain cleanup.
        }
        finally { Releasing = false; }
        _slot = null;
        _bound = null;
        _grant = null;
        grant.Dispose();
    }

    internal async Task ExecuteAsync(Func<CancellationToken, Task> work, bool retainPreview = false, bool console = false)
    {
        if (Busy || _cleanupFailed) throw new CodexFailure("上一项操作尚未清理完成。");
        if (_grant == null) StopTrace = new();
        using var operation = new CancellationTokenSource();
        if (!console) operation.CancelAfter(TimeSpan.FromMinutes(5));
        _operation = operation;
        var settled = _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool keep = false, unconfirmed = false, reported = false;
        try
        {
            await work(operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            if (Revoked) throw new CodexFailure("目标已改变或其他操作已接管，本轮停止。");
            keep = retainPreview && Preview != null;
        }
        catch (Exception error) when (error is OperationCanceledException or CodexFailure
            { Issue: CodexIssue.Cancelled or CodexIssue.Timeout or CodexIssue.FirstVideo or CodexIssue.VideoIdle or CodexIssue.InputEvidence })
        {
            StopTrace.Mark(error switch
            {
                OperationCanceledException => SkyStopReason.Unknown,
                CodexFailure { Issue: CodexIssue.Cancelled } => SkyStopReason.Service,
                _ => SkyStopReason.Timeout
            });
            FailureLog.Write("sky.stop-origin", correlation: StopTrace.Id, code: (int)StopTrace.Reason,
                level: FailureLog.Level.Info, localOnly: true);
            reported = true;
            throw;
        }
        catch (SkydiveLive.CleanupUnconfirmed)
        {
            FailureLog.Write("sky.transport-unconfirmed", code: (int)CodexIssue.Cleanup);
            unconfirmed = true;
            throw new CodexFailure("无法确认收发进程已退出，已暂停共享。请重启 Yomori。", CodexIssue.Cleanup);
        }
        catch (AgentSessionServer.CaptureUnconfirmedException)
        {
            FailureLog.Write("codex.capture-unconfirmed");
            unconfirmed = true;
            throw new CodexFailure("无法确认上一次取帧已结束，已停止共享。", CodexIssue.Cleanup);
        }
        finally
        {
            if (!reported && StopTrace.Reason != SkyStopReason.None)
                FailureLog.Write("sky.stop-origin", correlation: StopTrace.Id, code: (int)StopTrace.Reason,
                    level: FailureLog.Level.Info, localOnly: true);
            if (!keep) await ReleaseAsync();
            _cleanupFailed |= unconfirmed;
            _operation = null;
            _settled = null;
            settled.TrySetResult();
        }
    }

    internal async Task PreviewAsync(CodexWindow window, Action validate, Func<CodexFrame, CancellationToken, Task> show,
        CancellationToken stop, bool desktopControl = false, bool localConsole = false)
    {
        validate();
        if (!ControlPolicy.CanPreview(HeaderOwns, window.Controlled, window.Monitor, localConsole, desktopControl)) throw SkyReceipt.Invalid();
        if (_grant != null) throw new CodexFailure("请先停止上一个窗口的预览。");
        var target = window.Target;
        var grant = CodexObservationGuard.TryObserve(ChannelControlTarget.Resolve(target.Channel, target.User, true, target.Server), StopTrace)
            ?? throw new CodexFailure("通道正忙，请等待任务或输入结束。");
        _grant = grant;
        _bound = window;
        target.Client.InputStarting += grant.ManualInput;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop, grant.Token);
        var ct = linked.Token;
        validate();
        _slot = await Task.Run(() => _media.Capture(window, ct, desktopControl, localConsole), ct);
        var preview = await CaptureAsync(validate, show, ct);
        if (window.Controlled)
        {
            InputUncertain = !FreeRdpChannelInput.CheckRecovery();
            if (InputUncertain) TestHint = FreeRdpChannelInput.UncertainMessage;
            else CodexObservationGuard.RecoveryVerified();
            return;
        }
        if (!_slot.IsTestWindow) return;
        TestHint = @"仅预览。请从 %ProgramFiles%\Yomori-SkyProbe 启动同次构建的新测试窗口，保持在副会话前台，确认代理已更新。";
        InputUncertain = !FreeRdpChannelInput.CheckRecovery();
        if (InputUncertain) { TestHint = FreeRdpChannelInput.UncertainMessage; return; }
        CodexObservationGuard.RecoveryVerified();
        try
        {
            var evidence = await Task.Run(() => _slot.CheckProbeAsync(ct), ct);
            validate();
            _input = new FreeRdpChannelInput(_slot, grant, preview, evidence);
            TestHint = _input.Challenge ? "随机测试窗已核验，请从顶部 Skydive 进入 Drive。" :
                "已核验专用窗口，可开始本地实测。测试完成后请重开测试窗口再试。";
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or AgentSessionServer.CaptureUnconfirmedException))
        {
            FailureLog.Write("sky.probe-unavailable", code: ex.HResult, level: FailureLog.Level.Warning);
        }
    }

    private async Task<CodexFrame> CaptureAsync(Action validate, Func<CodexFrame, CancellationToken, Task> show, CancellationToken ct)
    {
        void Check()
        {
            ct.ThrowIfCancellationRequested();
            if (Revoked) throw new CodexFailure("共享已停止。");
            validate();
        }
        Check();
        if (_slot is not { } slot) throw new CodexFailure("请重新预览。");
        CodexFrame frame;
        try { frame = await Task.Run(() => slot.ReadAsync(ct), ct); }
        catch (Exception error) when (slot.Window.Controlled && error is not (OperationCanceledException or
            AgentSessionServer.CaptureUnconfirmedException or CodexFailure { Issue: not null }))
        {
            var issue = slot.VideoTicks == 0 ? CodexIssue.PreviewFrame : CodexIssue.BeforeSignal;
            FailureLog.Write("sky.frame-preview", code: (int)issue, localOnly: true, level: FailureLog.Level.Warning);
            throw SkyFramePolicy.Failure(issue);
        }
        Check();
        await show(frame, ct);
        Check();
        return frame;
    }

    internal bool CanDrive => (_input is { Challenge: true } || Preview?.Controlled == true) && !InputUncertain && !PreviewExpired && !Revoked && !Blocked;

    internal async Task DriveAsync(CodexWindow window, CodexAccount account, SkydiveEngine engine, string task, SkyRunControl control, Action validate,
        Func<CodexFrame, CancellationToken, Task> show, Action<string> status, CancellationToken stop, InputPolicy? policy = null)
    {
        account.RequireWorkspace();
        validate();
        var input = _input;
        if (!CanDrive || Testing || _slot == null ||
            (window.Controlled ? policy?.Valid != true || input != null : !_slot.IsTestWindow || input == null) ||
            !ReferenceEquals(window, Preview) || !ReferenceEquals(window, _bound) ||
            (control.LocalConsole ? !window.Controlled : string.IsNullOrWhiteSpace(task) && !control.VoiceAllowed) || task.Length > 800 || account.Workspace != engine.Workspace ||
            _grant is not { } grant || !grant.TryControl())
            throw new CodexFailure("需要预览并授权同一控制目标。", CodexIssue.Target);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop, grant.Token);
        if (!control.LocalConsole) linked.CancelAfter(TimeSpan.FromSeconds(90));
        using var limitRegistration = linked.Token.Register(() =>
        {
            if (!stop.IsCancellationRequested && !grant.Token.IsCancellationRequested) StopTrace.Mark(SkyStopReason.Timeout);
        });
        var ct = linked.Token;
        void Check()
        {
            ct.ThrowIfCancellationRequested();
            grant.Token.ThrowIfCancellationRequested();
            validate();
            if (!window.Target.Current || !ReferenceEquals(window, Preview)) throw SkyReceipt.Invalid();
        }
        async Task<(CodexFrame, string)> Observe(CancellationToken token)
        {
            var frame = await CaptureAsync(Check, show, token);
            var proof = input == null ? "" : await input.VerifyDriveFrameAsync(frame, token);
            Check();
            return (frame, proof);
        }
        async Task Execute(SkyStep action, CodexFrame observation, CancellationToken token)
        {
            Check();
            if (input == null) throw SkyReceipt.Invalid();
            await input.RunAsync(false, Check, show, status, token, action, observation);
            Check();
        }
        Testing = true;
        try
        {
            Check();
            using var client = await _media.Connect(ct);
            Check();
            if (_slot.DesktopControl && (!HeaderOwns || !window.Monitor || !control.LocalConsole)) throw SkyReceipt.Invalid();
            var bound = window.Controlled ? new BoundControlExecutor(_slot, policy!, Check, HeaderOwns && control.LocalConsole) : null;
            var drive = new SkydiveLive.Drive(new WindowLiveSource(_slot), input, task, control, Observe, Execute, bound, StopTrace);
            while (true)
            {
                Check();
                using var segment = CancellationTokenSource.CreateLinkedTokenSource(ct);
                control.Attach(segment);
                try
                {
                    using var backend = await _media.Open(client, account, segment.Token);
                    Check();
                    await _media.Run(drive, backend, engine, Check, token => client.RequireAccountAsync(account, token),
                        message => { Check(); status(message); }, segment.Token);
                    Check();
                    return;
                }
                catch (OperationCanceledException) when (control.Paused && !ct.IsCancellationRequested)
                {
                    FailureLog.Write("sky.paused", code: 0, level: FailureLog.Level.Info, localOnly: true);
                    if (_slot.DesktopControl) throw new CodexFailure("整屏授权已结束，请重新开始。", CodexIssue.Cancelled);
                    if (FreeRdpChannelInput.HasPending || !(bound?.Resumable ?? input!.Resumable) || input != null && drive.Confirmed >= 5) throw SkyReceipt.Invalid();
                    Check();
                    status(control.LocalConsole ? "已暂停 · 点击继续时重新核验目标，不重发指令" : "已暂停 · 15 秒内可继续，继续时不会自动开麦");
                    await control.WaitForResumeAsync(ct);
                    Check();
                    if (PreviewExpired) throw new CodexFailure("暂停期间原画面引用已过期，请重新选择目标。", CodexIssue.Target);
                    if (control.LocalConsole) bound!.EndRound();
                    bound?.Reset();
                    // A new peer must never replay a previously submitted task, including external delegation.
                    if (bound != null) drive = drive with { TaskText = "" };
                    await client.RequireAccountAsync(account, ct);
                    await Observe(ct);
                    status("正在重新核对连接，麦克风已关闭…");
                }
            }
        }
        finally
        {
            control.Disconnect();
            Testing = false;
            InputUncertain = FreeRdpChannelInput.HasPending;
            if (InputUncertain) grant.HoldUnconfirmed();
        }
    }

    internal async Task TestAsync(CodexWindow window, bool single, Action validate,
        Func<CodexFrame, CancellationToken, Task> show, Action<string> status, CancellationToken stop)
    {
        validate();
        if (!CanTest || _input is not { } input || !ReferenceEquals(window, Preview) || _grant is not { } grant || !grant.TryControl())
            throw new CodexFailure("实测窗口或授权已失效，请重新预览。");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop, grant.Token);
        linked.CancelAfter(TimeSpan.FromSeconds(90));
        Testing = true;
        try { await input.RunAsync(single, validate, show, status, linked.Token); }
        finally
        {
            Testing = false;
            InputUncertain = FreeRdpChannelInput.HasPending;
            if (InputUncertain) grant.HoldUnconfirmed();
        }
    }
}
