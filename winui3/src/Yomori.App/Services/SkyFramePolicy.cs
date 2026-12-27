namespace Yomori.Services;

// Only an explicit no-write reply may advance this state. Never use it as a frame clock.
internal sealed class SkyFramePolicy(long started)
{
    internal const string Capability = "sky-frame-v1";
    internal const string Sample = "sky-sample-v1";
    internal const string Reopen = "sky-reopen-v1";
    internal const string Idle = "sky_frame_idle_v1";
    internal const int StartupMs = 4000, RunningMs = 15000;
    private long _last = started;
    private bool _published, _rebuilt, _reopening;
    internal int IdleCount { get; private set; }
    internal static bool Fresh(long timestamp, long now) => timestamp > 0 && now - timestamp is >= 0 and < 5000;
    internal bool Expired(long now) => now < _last || now - _last >= (_published ? RunningMs : StartupMs);
    internal bool OnIdle(long now, bool safe)
    {
        IdleCount++;
        Misses++;
        _reopening = false;
        if (Expired(now) || !safe || _rebuilt || _published && now - _last < 4000) return false;
        return _reopening = _rebuilt = true;
    }
    internal int Continuous { get; private set; }
    internal int Samples { get; private set; }
    internal int Misses { get; private set; }
    internal long Age(long now) => Math.Max(0, now - _last);
    internal void Published(long now, bool sampled = false)
    {
        // A new quiet spell may rebuild once. An isolated frame produced only by
        // reopening must not cause repeated reopen cycles on a static desktop.
        if (sampled) Samples++; else Continuous++;
        if (!_reopening && !sampled) _rebuilt = false;
        _reopening = false;
        _published = true;
        _last = now;
        IdleCount = 0;
    }
    internal static CodexFailure Failure(CodexIssue issue) => new(issue switch
    {
        CodexIssue.PreviewFrame => "未取得有效的副会话预检画面，未提交任务。请确认目标可见。",
        CodexIssue.BeforeSignal => "建会前未能复核原目标和画面，请重新选择目标。",
        CodexIssue.FirstVideo => "等待首张实时画面超时，已停止。请检查目标是否仍在刷新。",
        CodexIssue.VideoIdle => "连续 15 秒没有有效新画面，已停止共享。请检查副会话。",
        CodexIssue.CaptureCopy => "显存复制或帧确认失败，已停止共享，不重用该画面。",
        CodexIssue.InputEvidence => "未取得操作后的有效新画面，已停止，请人工核对。",
        _ => "副会话画面来源已失效或无法核验，请检查窗口、显示器和代理连接。"
    }, issue);
}

// Only adaptive reads take the sampling lease. A dispatch owns the other side until
// its evidence has arrived. The primary video loop must never wait behind input.
internal sealed class SkySampleGate
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private sealed class Lease(SemaphoreSlim gate) : IDisposable
    {
        private int _closed;
        public void Dispose() { if (Interlocked.Exchange(ref _closed, 1) == 0) gate.Release(); }
    }
    internal IDisposable? TrySample(bool safe) => safe && _gate.Wait(0) ? new Lease(_gate) : null;
    internal async Task<IDisposable> DispatchAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        return new Lease(_gate);
    }
    internal static bool Evidence(bool sampled, long ticks, long floor) => !sampled && ticks > floor;
    internal static bool Released(bool reserved, bool uncertain, int held, long floor) =>
        reserved && !uncertain && held == 0 && floor > 0;
}
