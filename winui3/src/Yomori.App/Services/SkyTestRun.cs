namespace Yomori.Services;

// Single-use state machine shared by the local runner and the simulated regression.
// Nothing here interprets a prompt or invokes a model.
internal sealed class SkyTestRun(SkyReceipt initial, int cx, int cy)
{
    private bool _started;
    internal int Confirmed { get; private set; }
    internal bool Pending { get; private set; }

    internal async Task RunAsync(bool single, Func<int, CancellationToken, Task<SkyReceipt>> inspect,
        Action<SkyStep, SkyReceipt, bool> submit, Action settled, Action<string> status, CancellationToken stop)
    {
        if (_started || !initial.Complete(0, cx, cy)) throw SkyReceipt.Invalid();
        _started = true;
        int limit = single ? 1 : 5;
        var previous = initial;
        async Task<SkyReceipt> Check(int index, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var receipt = await inspect(index, token);
            token.ThrowIfCancellationRequested();
            receipt.SameTarget(initial);
            if (!long.TryParse(receipt.Seq, out long seq) || !long.TryParse(previous.Seq, out long last) || seq <= last ||
                !receipt.Complete(index, cx, cy)) throw SkyReceipt.Invalid();
            previous = receipt;
            return receipt;
        }
        while (Confirmed < limit)
        {
            int index = Confirmed;
            var step = (SkyStep)index;
            status($"本地实测 {index + 1}/{limit} · 核对窗口与画面");
            var before = await Check(index, stop);
            if (step != SkyStep.Right && !before.AtPoint)
            {
                Pending = true;
                submit(step, before, true);
                // Once submitted, cancellation closes the send gate, not the local receipt reader.
                using var moved = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                do { before = await Check(index, moved.Token); } while (!before.AtPoint);
                settled();
                Pending = false;
            }
            stop.ThrowIfCancellationRequested();
            Pending = true;
            submit(step, before, false);
            status($"本地实测 {index + 1}/{limit} · 已入队，等待窗口回执");
            using var ack = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var after = await Check(index + 1, ack.Token);
            if (index > 0 && !after.AtPoint) throw SkyReceipt.Invalid();
            settled();
            Pending = false;
            Confirmed++;
            stop.ThrowIfCancellationRequested();
        }
        status($"本地实测完成 · {Confirmed} 步，{previous.State.Events} 个事件，按住 0。未上传画面。");
    }
}
