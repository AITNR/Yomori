namespace Yomori.Services;

// Local fixed diagnostics and Drive share receipt checks, never the decision loop.
internal sealed class SkyTestRun(SkyReceipt initial, int cx, int cy)
{
    private bool _started, _drive, _inFlight, _failed;
    private SkyReceipt _previous = initial;
    internal int Confirmed { get; private set; }
    internal bool Pending { get; private set; }
    internal bool Resumable => !_failed && !_inFlight && !Pending;

    internal async Task RunAsync(bool single, Func<int, CancellationToken, Task<SkyReceipt>> inspect,
        Action<SkyStep, SkyReceipt, bool> submit, Action settled, Action<string> status, CancellationToken stop)
    {
        if (_started || initial.State.Pattern != null || !initial.Complete(0, cx, cy)) throw SkyReceipt.Invalid();
        _started = true;
        int limit = single ? 1 : 5;
        while (Confirmed < limit)
        {
            status($"本地实测 {Confirmed + 1}/{limit} · 核对窗口与画面");
            await AdvanceAsync((SkyStep)Confirmed, inspect, submit, settled, status, stop);
        }
        status($"本地实测完成 · {Confirmed} 步，{_previous.State.Events} 个事件，按住 0。未上传画面。");
    }

    internal async Task DriveOnceAsync(SkyStep requested, Func<int, CancellationToken, Task<SkyReceipt>> inspect,
        Action<SkyStep, SkyReceipt, bool> submit, Action settled, Action<string> status, CancellationToken stop)
    {
        if (_inFlight || _failed || Pending || (_started && !_drive) || !initial.Complete(0, cx, cy)) throw SkyReceipt.Invalid();
        _started = _drive = _inFlight = true;
        try
        {
            var allowed = initial.ExpectedStep(Confirmed);
            if (requested != (allowed is SkyStep.Select08 or SkyStep.Back ? SkyStep.Open : allowed))
                throw new CodexFailure("模型动作与测试窗口当前状态不符，本步未发送。", CodexIssue.Protocol);
            // One accepted model call can cause exactly one verified state transition.
            await AdvanceAsync(requested, inspect, submit, settled, status, stop);
        }
        catch
        {
            FailureLog.Write("sky.drive-step-rejected", code: (int)CodexIssue.LocalTest);
            _failed = true;
            throw;
        }
        finally { _inFlight = false; }
    }

    private async Task AdvanceAsync(SkyStep step, Func<int, CancellationToken, Task<SkyReceipt>> inspect,
        Action<SkyStep, SkyReceipt, bool> submit, Action settled, Action<string> status, CancellationToken stop)
    {
        async Task<SkyReceipt> Check(int expected, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var receipt = await inspect(expected, token);
            token.ThrowIfCancellationRequested();
            receipt.SameTarget(initial);
            if (!long.TryParse(receipt.Seq, out long seq) || !long.TryParse(_previous.Seq, out long last) || seq <= last ||
                !receipt.Complete(expected, cx, cy)) throw SkyReceipt.Invalid();
            if (_drive && initial.State.Proof != null &&
                ((receipt.State.Step == _previous.State.Step) != (receipt.State.Proof == _previous.State.Proof))) throw SkyReceipt.Invalid();
            _previous = receipt;
            return receipt;
        }
        int index = Confirmed;
        var before = await Check(index, stop);
        if (step != SkyStep.Right && !before.AtPoint)
        {
            Pending = true;
            submit(step, before, true);
            using var moved = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            do { before = await Check(index, moved.Token); } while (!before.AtPoint);
            settled();
            Pending = false;
        }
        stop.ThrowIfCancellationRequested();
        Pending = true;
        submit(step, before, false);
        status($"{(_drive ? "Drive" : "本地实测")} {index + 1} · 已入队，等待窗口回执");
        using var ack = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var after = await Check(index + 1, ack.Token);
        if (step != SkyStep.Right && !after.AtPoint) throw SkyReceipt.Invalid();
        settled();
        Pending = false;
        Confirmed++;
        stop.ThrowIfCancellationRequested();
    }
}
