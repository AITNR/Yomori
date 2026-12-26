using Yomori.ViewModels;

namespace Yomori.Services;

// One coordinator per main VM. All state transitions run on the UI thread. A revoked
// observation stays registered until the outstanding read / RPC has actually unwound.
internal sealed class CodexSessionCoordinator
{
    private CancellationTokenSource? _operation;
    private TaskCompletionSource? _settled;
    private CodexObservationGuard? _grant;
    private WindowGpuCapture? _slot;
    private SubscriptionVideo? _video;
    private CodexWindow? _bound;
    private bool _cleanupFailed;
    private FreeRdpChannelInput? _input;
    internal bool Testing { get; private set; }
    internal bool InputUncertain { get; private set; } = !FreeRdpChannelInput.CheckRecovery();
    internal bool HeaderOwns { get; set; }
    internal bool CanTest => _input is { Challenge: false } && !InputUncertain && !PreviewExpired && !Revoked;
    internal string? TestHint { get; private set; }

    internal CodexWindow? Preview => _video?.Window ?? _slot?.Window;
    internal bool Continuous => _video != null;
    internal bool PreviewExpired => _video?.Expired ?? (_slot?.Expired == true);
    internal bool Busy => _settled != null;
    internal bool Blocked => _cleanupFailed;
    internal bool Releasing { get; private set; }
    internal bool Revoked => _grant?.Token.IsCancellationRequested == true || _video?.Invalid == true;
    internal Task Settled => _settled?.Task ?? Task.CompletedTask;

    internal Task StopAsync()
    {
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
        if (_bound != null) _bound.Target.Client.InputStarting -= grant.Revoke;
        try
        {
            if (_video != null) await _video.DisposeAsync();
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
        _video = null;
        _bound = null;
        _grant = null;
        grant.Dispose();
    }

    internal async Task ExecuteAsync(Func<CancellationToken, Task> work, bool retainPreview = false)
    {
        if (Busy || _cleanupFailed) throw new CodexFailure("上一项操作尚未清理完成。");
        using var operation = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        _operation = operation;
        var settled = _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool keep = false, unconfirmed = false;
        try
        {
            await work(operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            if (Revoked) throw new CodexFailure("目标已改变或其他操作已接管，本轮停止。");
            keep = retainPreview && Preview != null;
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
            if (!keep) await ReleaseAsync();
            _cleanupFailed |= unconfirmed;
            _operation = null;
            _settled = null;
            settled.TrySetResult();
        }
    }

    internal async Task PreviewAsync(CodexWindow window, Action validate, Func<CodexFrame, CancellationToken, Task> show,
        CancellationToken stop, int continuousFps = 0)
    {
        validate();
        if (_grant != null) throw new CodexFailure("请先停止上一个窗口的预览。");
        var target = window.Target;
        var grant = CodexObservationGuard.TryObserve(MainViewModel.SharingTarget(target.Channel, target.User, true, target.Server))
            ?? throw new CodexFailure("通道正忙，请等待任务或输入结束。");
        _grant = grant;
        _bound = window;
        target.Client.InputStarting += grant.Revoke;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop, grant.Token);
        var ct = linked.Token;
        validate();
        if (continuousFps != 0)
        {
            _video = await Task.Run(() => SubscriptionVideo.OpenAsync(window, continuousFps, grant, ct), ct);
            await CaptureAsync(validate, show, ct);
            return;
        }
        _slot = await Task.Run(() => WindowGpuCapture.OpenAsync(window, ct), ct);
        var preview = await CaptureAsync(validate, show, ct);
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
        var frame = _video is { } video ? await video.ReadAsync(ct) :
            _slot is { } slot ? await Task.Run(() => slot.ReadAsync(ct), ct) : throw new CodexFailure("请重新预览。");
        Check();
        await show(frame, ct);
        Check();
        return frame;
    }

    internal bool CanDrive => HeaderOwns && _input != null && !Continuous && !InputUncertain && !PreviewExpired && !Revoked && !Blocked;

    internal async Task DriveAsync(CodexWindow window, CodexAccount account, string model, string task, Action validate,
        Func<CodexFrame, CancellationToken, Task> show, Action<string> status, CancellationToken stop)
    {
        account.RequireWorkspace();
        validate();
        if (!HeaderOwns || !CanDrive || Testing || _slot?.IsTestWindow != true || _input is not { } input ||
            !ReferenceEquals(window, Preview) || !ReferenceEquals(window, _bound) ||
            string.IsNullOrWhiteSpace(task) || task.Length > 1000 || !CodexAppServerClient.InteractiveModelId(model) ||
            _grant is not { } grant || !grant.TryControl())
            throw new CodexFailure("需要预览并授权同一配套测试窗口。", CodexIssue.Target);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop, grant.Token);
        linked.CancelAfter(TimeSpan.FromSeconds(90));
        var ct = linked.Token;
        void Check()
        {
            ct.ThrowIfCancellationRequested();
            grant.Token.ThrowIfCancellationRequested();
            validate();
            if (!window.Target.Current || !ReferenceEquals(window, Preview)) throw SkyReceipt.Invalid();
        }
        async Task<CodexFrame> Observe(CancellationToken token)
        {
            var frame = await CaptureAsync(Check, show, token);
            await input.VerifyDriveFrameAsync(frame, token);
            Check();
            return frame;
        }
        async Task<int> Execute(SkyStep action, CodexFrame observation, CancellationToken token)
        {
            Check();
            await input.RunAsync(false, Check, show, status, token, action, observation);
            Check();
            return input.Confirmed;
        }
        Testing = true;
        try
        {
            Check();
            using var client = await CodexAppServerClient.StartAsync(ct);
            client.Rpc.SharingRevoked = grant.Token;
            var target = window.Target;
            client.Rpc.CommitObservation = write => target.Server.CommitObservation(target.Generation, target.Epoch, write);
            Check();
            var session = new CodexChannelSession(client, Observe, Check, status, drive: Execute);
            await session.RunAsync(account, model, task, ct);
            Check();
        }
        finally
        {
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

    internal async Task<CodexProposal?> RunAsync(CodexWindow window, CodexAccount account, SkydiveEngine? engine, string? model, string task,
        Action validate, Func<CodexFrame, CancellationToken, Task> show, Action<string> status, CancellationToken stop,
        Action<int>? submitted = null)
    {
        if ((engine == null) == (model == null) || model is { Length: 0 })
            throw new CodexFailure("必须明确选择一种可用的连接模式。", CodexIssue.Protocol);
        account.RequireWorkspace();
        if (PreviewExpired) throw new CodexFailure("窗口预览已过期，请刷新窗口并重新预览。");
        if (InputUncertain || Testing || Preview == null || _grant is not { } grant || !ReferenceEquals(Preview, window) ||
            !ReferenceEquals(_bound, window) || string.IsNullOrWhiteSpace(task) || task.Length > 1000)
            throw new CodexFailure("请确认任务并重新预览所选窗口。");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop, grant.Token);
        var ct = linked.Token;
        void Check()
        {
            ct.ThrowIfCancellationRequested();
            grant.Token.ThrowIfCancellationRequested();
            if (Revoked) throw new CodexFailure("窗口视频源已失效，请重新选窗。", CodexIssue.Target);
            validate();
        }
        Check();
        using var client = await CodexAppServerClient.StartAsync(ct);
        client.Rpc.SharingRevoked = grant.Token;
        var target = window.Target;
        client.Rpc.CommitObservation = write => target.Server.CommitObservation(target.Generation, target.Epoch, write);
        Check();
        if (engine != null)
        {
            if (_slot == null || Continuous) throw new CodexFailure("需要重新预览原生视频窗口。", CodexIssue.Target);
            using var backend = await SkydiveBackend.OpenAsync(client, account, ct);
            Check();
            await SkydiveLive.RunAsync(_slot, backend, engine, task, Check, token => client.RequireAccountAsync(account, token),
                message => { Check(); status(message); }, ct);
            Check();
            return null;
        }
        var session = new CodexChannelSession(client, token => CaptureAsync(Check, show, token), Check,
            message => { Check(); status(message); }, submitted);
        var proposal = await session.RunAsync(account, model!, task, ct);
        Check();
        return proposal;
    }
}
