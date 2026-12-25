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
    private CodexWindow? _bound;
    private bool _cleanupFailed;

    internal CodexWindow? Preview => _slot?.Window;
    internal bool PreviewExpired => _slot?.Expired == true;
    internal bool Busy => _operation != null;
    internal bool Blocked => _cleanupFailed;
    internal bool Revoked => _grant?.Token.IsCancellationRequested == true;
    internal Task Settled => _settled?.Task ?? Task.CompletedTask;

    internal Task StopAsync()
    {
        _grant?.Revoke();
        if (_operation != null) _operation.Cancel();
        else Release();
        return Settled;
    }

    private void Release()
    {
        if (_grant is not { } grant || _cleanupFailed) return;
        grant.Revoke();
        if (_bound != null) _bound.Target.Client.InputStarting -= grant.Revoke;
        try { _slot?.Dispose(); }
        catch
        {
            FailureLog.Write("codex.preview-release");
            _cleanupFailed = true;
            return; // Do not hand a second target a lease after uncertain cleanup.
        }
        _slot = null;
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
            keep = retainPreview && _slot != null;
        }
        catch (AgentSessionServer.CaptureUnconfirmedException)
        {
            FailureLog.Write("codex.capture-unconfirmed");
            unconfirmed = true;
            throw new CodexFailure("无法确认上一次取帧已结束，已停止共享。");
        }
        finally
        {
            if (!keep) Release();
            _cleanupFailed |= unconfirmed;
            _operation = null;
            _settled = null;
            settled.TrySetResult();
        }
    }

    internal async Task PreviewAsync(CodexWindow window, Action validate, Func<CodexFrame, CancellationToken, Task> show, CancellationToken stop)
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
        _slot = await Task.Run(() => WindowGpuCapture.OpenAsync(window, ct), ct);
        await CaptureAsync(validate, show, ct);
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
        var slot = _slot ?? throw new CodexFailure("请重新预览。");
        var frame = await Task.Run(() => slot.ReadAsync(ct), ct);
        Check();
        await show(frame, ct);
        Check();
        return frame;
    }

    internal async Task<CodexProposal?> RunAsync(CodexWindow window, string account, string model, string task,
        Action validate, Func<CodexFrame, CancellationToken, Task> show, Action<string> status, CancellationToken stop)
    {
        if (PreviewExpired) throw new CodexFailure("窗口预览已过期，请刷新窗口并重新预览。");
        if (_grant is not { } grant || !ReferenceEquals(Preview, window) || string.IsNullOrWhiteSpace(task))
            throw new CodexFailure("请确认任务并重新预览所选窗口。");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop, grant.Token);
        var ct = linked.Token;
        void Check() { ct.ThrowIfCancellationRequested(); grant.Token.ThrowIfCancellationRequested(); validate(); }
        Check();
        using var client = await CodexAppServerClient.StartAsync(ct);
        client.Rpc.SharingRevoked = grant.Token;
        Check();
        var session = new CodexChannelSession(client, token => CaptureAsync(Check, show, token), Check,
            message => { Check(); status(message); });
        var proposal = await session.RunAsync(account, model, task, ct);
        Check();
        return proposal;
    }
}
