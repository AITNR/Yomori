using Microsoft.UI.Dispatching;

namespace Yomori.Services;

/// <summary>
/// 连接与首帧分配结束后再回收工作集，避免刚写热的画面页立刻被逐出。
/// 后一次连接重置同一个定时器，空闲巡检不会推迟已经安排的回收。
/// </summary>
internal sealed class WorkingSetTrimScheduler : IDisposable
{
    private const int SettleSeconds = 10;
    private const int MinArmMilliseconds = 50;

    private readonly DispatcherQueue _dispatcher;
    private readonly Action<string> _log;
    private readonly Func<bool> _isEnabled;
    private readonly Func<bool> _isBusy;

    // 保活定时器，调度状态只在 UI 线程修改。
    private DispatcherQueueTimer? _timer;
    private string? _pendingId;
    private long _waitingUntil;
    private long _lastTrimTicks;
    private bool _disposed;

    public WorkingSetTrimScheduler(
        DispatcherQueue dispatcher,
        Action<string> log,
        Func<bool> isEnabled,
        Func<bool> isBusy)
    {
        _dispatcher = dispatcher;
        _log = log;
        _isEnabled = isEnabled;
        _isBusy = isBusy;
    }

    public bool IsWaiting => _pendingId is not null;

    public void Notify(string source) => RequestTrim(source, minIntervalMinutes: null);

    public void NotifyIdle(int minIntervalMinutes) => RequestTrim("空闲巡检", minIntervalMinutes);

    private void RequestTrim(string source, int? minIntervalMinutes)
    {
        var id = Guid.NewGuid().ToString("N");
        RunOnUi(() => Schedule(source, minIntervalMinutes, id),
            minIntervalMinutes.HasValue ? "idle" : "notify", id);
    }

    private void Schedule(string source, int? minIntervalMinutes, string id)
    {
        if (_disposed || !CheckEnabled(id)) return;

        var now = Environment.TickCount64;
        var wasWaiting = IsWaiting;
        if (minIntervalMinutes is { } minutes &&
            (wasWaiting || (_lastTrimTicks != 0 && now - _lastTrimTicks < minutes * 60000L)))
        {
            return;
        }

        _waitingUntil = now + SettleSeconds * 1000L;
        _pendingId = id;
        if (!TryArmTimer(id)) return;

        WriteStatus(wasWaiting
            ? $"{source}：重置回收计时，再等 {SettleSeconds} 秒。"
            : $"{source}：开始计时，{SettleSeconds} 秒后回收工作集。", id);
    }

    public void Cancel()
    {
        var dispatchId = Guid.NewGuid().ToString("N");
        RunOnUi(() =>
        {
            if (_disposed) return;
            var pendingId = _pendingId;
            _pendingId = null;
            if (TryStopTimer("cancel", pendingId ?? dispatchId) && pendingId is not null)
                WriteStatus("已取消尚未执行的工作集回收。", pendingId);
        }, "cancel", dispatchId);
    }

    private void RunOnUi(Action action, string operation, string id)
    {
        var stage = $"memory.trim-{operation}-check-thread";
        try
        {
            if (!_dispatcher.HasThreadAccess)
            {
                stage = $"memory.trim-{operation}-enqueue";
                if (!_dispatcher.TryEnqueue(() => RunAction(action, operation, id)))
                    FailureLog.Write($"memory.trim-{operation}-queue-rejected", correlation: id);
                return;
            }
        }
        catch (Exception ex)
        {
            FailureLog.Write(stage, ex, id);
            return;
        }

        RunAction(action, operation, id);
    }

    private static void RunAction(Action action, string operation, string id)
    {
        try { action(); }
        catch (Exception ex) { FailureLog.Write($"memory.trim-{operation}-execute", ex, id); }
    }

    private bool CheckEnabled(string id)
    {
        try { return _isEnabled(); }
        catch (Exception ex)
        {
            FailureLog.Write("memory.trim-check-enabled", ex, id);
            return false;
        }
    }

    private bool TryArmTimer(string id)
    {
        var stage = "memory.trim-create-timer";
        try
        {
            if (_timer is null)
            {
                var timer = _dispatcher.CreateTimer();
                stage = "memory.trim-configure-timer";
                timer.IsRepeating = false;
                stage = "memory.trim-subscribe-tick";
                timer.Tick += OnTick;
                _timer = timer;
            }
            else if (!TryStopTimer("rearm", id))
            {
                _pendingId = null;
                return false;
            }

            stage = "memory.trim-set-interval";
            var delay = Math.Max(MinArmMilliseconds, _waitingUntil - Environment.TickCount64);
            _timer.Interval = TimeSpan.FromMilliseconds(delay);
            stage = "memory.trim-start-timer";
            _timer.Start();
            return true;
        }
        catch (Exception ex)
        {
            _pendingId = null;
            FailureLog.Write(stage, ex, id);
            return false;
        }
    }

    private bool TryStopTimer(string operation, string id)
    {
        try { _timer?.Stop(); return true; }
        catch (Exception ex)
        {
            FailureLog.Write($"memory.trim-{operation}-stop-timer", ex, id);
            return false;
        }
    }

    private void OnTick(DispatcherQueueTimer sender, object args)
    {
        if (_disposed || _pendingId is not { } id) return;
        RunAction(() => CompleteTrim(id), "tick", id);
    }

    private void CompleteTrim(string id)
    {
        if (Environment.TickCount64 < _waitingUntil)
        {
            TryArmTimer(id);
            return;
        }

        _pendingId = null;
        if (!CheckEnabled(id)) return;

        bool busy;
        try { busy = _isBusy(); }
        catch (Exception ex)
        {
            FailureLog.Write("memory.trim-check-busy", ex, id);
            return;
        }

        // 跳过时也记本轮时间，避免巡检每分钟重复安排回收。
        _lastTrimTicks = Environment.TickCount64;
        if (busy)
        {
            WriteStatus("任务执行中，跳过本次工作集回收。", id);
            return;
        }

        var result = WorkingSetTrimmer.TryTrim(id);
        WriteStatus(result is { } r
            ? $"已请求回收工作集（当前 {r.Before} MiB），提交量不变；实际常驻值见下一次 [memory] 采样。"
            : "工作集回收未完成，可按操作编号查看诊断日志。", id);
    }

    private void WriteStatus(string message, string id)
    {
        try { _log($"[内存] {message}（操作 {id}）"); }
        catch (Exception ex) { FailureLog.Write("memory.trim-status-callback", ex, id); }
    }

    public void Dispose()
    {
        var dispatchId = Guid.NewGuid().ToString("N");
        RunOnUi(() =>
        {
            if (_disposed) return;
            _disposed = true;
            var id = _pendingId ?? dispatchId;
            _pendingId = null;
            if (_timer is not { } timer) return;

            TryStopTimer("dispose", id);
            try { timer.Tick -= OnTick; }
            catch (Exception ex) { FailureLog.Write("memory.trim-unsubscribe-tick", ex, id); }
            _timer = null;
        }, "dispose", dispatchId);
    }
}
