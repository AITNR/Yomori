using Microsoft.UI.Dispatching;

namespace Yomori.Services;

/// <summary>
/// 连接与首帧分配结束后再回收工作集，避免刚写热的画面页立刻被逐出。
/// 只响应连接成功事件。等待期间有另一路连接成功时，合并为一次整理。
/// </summary>
internal sealed class WorkingSetTrimScheduler : IDisposable
{
    private const int SettleSeconds = 18;
    private const int MinArmMilliseconds = 50;

    private readonly DispatcherQueue _dispatcher;
    private readonly Action<string> _log;
    private readonly Func<bool> _isEnabled;
    private readonly Func<long> _tickCount;
    private readonly Func<string, (long Before, long? After)?> _trim;

    // 定时器及待处理请求只在 UI 线程修改。取消和退出可从其它线程立即使旧请求失效。
    private DispatcherQueueTimer? _timer;
    private string? _pendingId;
    private long _waitingUntil;
    private long _lastConnectedAt = long.MinValue;
    private int _acceptedGeneration;
    private int _generation;
    private int _stopping;

    public WorkingSetTrimScheduler(
        DispatcherQueue dispatcher,
        Action<string> log,
        Func<bool> isEnabled,
        Func<long>? tickCount = null,
        Func<string, (long Before, long? After)?>? trim = null)
    {
        _dispatcher = dispatcher;
        _log = log;
        _isEnabled = isEnabled;
        _tickCount = tickCount ?? (static () => Environment.TickCount64);
        _trim = trim ?? (static id => WorkingSetTrimmer.TryTrim(id));
    }

    public void NotifyConnected(string source, Func<bool> isCurrentConnection)
    {
        if (Volatile.Read(ref _stopping) != 0) return;
        var generation = Volatile.Read(ref _generation);
        var connectedAt = _tickCount();
        var id = Guid.NewGuid().ToString("N");
        if (!CheckEnabled(id)) return;

        RunOnUi(() => Schedule(source, connectedAt, generation, id, isCurrentConnection), "notify", id);
    }

    private void Schedule(string source, long connectedAt, int generation, string id, Func<bool> isCurrentConnection)
    {
        if (Volatile.Read(ref _stopping) != 0 || generation != Volatile.Read(ref _generation) ||
            !CheckEnabled(id) || !isCurrentConnection())
        {
            return;
        }

        // 不让晚入队的早期成功事件覆盖较新的计时，或在较新的回收已经执行后再次安排。
        if (_acceptedGeneration == generation && connectedAt <= _lastConnectedAt) return;

        var wasWaiting = _acceptedGeneration == generation && _pendingId is not null;
        _acceptedGeneration = generation;
        _lastConnectedAt = connectedAt;
        _waitingUntil = connectedAt + SettleSeconds * 1000L;
        _pendingId = id;
        if (!TryArmTimer(id)) return;

        WriteStatus(wasWaiting
            ? $"{source}：重置回收计时，再等 {SettleSeconds} 秒。"
            : $"{source}：开始计时，{SettleSeconds} 秒后回收工作集。", id);
    }

    public void Cancel()
    {
        if (Volatile.Read(ref _stopping) != 0) return;
        Interlocked.Increment(ref _generation);
        var dispatchId = Guid.NewGuid().ToString("N");
        RunOnUi(() =>
        {
            // 若取消操作入队期间用户已经重新开启并成功连接，不取消新请求。
            if (_pendingId is not { } pendingId || _acceptedGeneration == Volatile.Read(ref _generation))
                return;

            _pendingId = null;
            if (TryStopTimer("cancel", pendingId))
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
            var delay = Math.Max(MinArmMilliseconds, _waitingUntil - _tickCount());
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
        if (Volatile.Read(ref _stopping) != 0 || _pendingId is not { } id ||
            _acceptedGeneration != Volatile.Read(ref _generation))
        {
            return;
        }

        RunAction(() => CompleteTrim(id), "tick", id);
    }

    private void CompleteTrim(string id)
    {
        if (_tickCount() < _waitingUntil)
        {
            TryArmTimer(id);
            return;
        }

        _pendingId = null;
        if (!CheckEnabled(id) || Volatile.Read(ref _stopping) != 0 ||
            _acceptedGeneration != Volatile.Read(ref _generation))
        {
            return;
        }

        var result = _trim(id);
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
        if (Interlocked.Exchange(ref _stopping, 1) != 0) return;
        var dispatchId = Guid.NewGuid().ToString("N");
        RunOnUi(() =>
        {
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
