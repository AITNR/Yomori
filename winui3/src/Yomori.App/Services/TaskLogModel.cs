namespace Yomori.Services;

/// <summary>One on-demand GPU worker shared by all task log streams.</summary>
internal static class TaskLogModel
{
    private static readonly object SessionLock = new();
    private static bool _enabled;
    private static bool _errorsEnabled;
    private static bool _importing;
    private static int _users;
    private static Session? _current;
    private static Task _stopping = Task.CompletedTask;
    private static long _generation;

    public static bool Installed => TaskLogModelPackage.Installed;
    public static bool Enabled => Volatile.Read(ref _enabled) && !Volatile.Read(ref _importing) && Installed;
    internal static bool ErrorsEnabled => Enabled && Volatile.Read(ref _errorsEnabled);
    internal static string Identity => TaskLogModelPackage.Current?.Identity ?? "no-model";
    internal static long Generation => Interlocked.Read(ref _generation);
    internal static Action<string>? DiagnosticLog { get; set; }

    internal static bool IsCurrentAnalysis(string identity, long generation) =>
        identity.Length != 0 && Enabled && identity == Identity && generation == Generation;

    internal static void Report(string message, string? correlation = null)
    {
        try { DiagnosticLog?.Invoke(message); }
        catch (Exception ex) { FailureLog.Write("log-model.diagnostic-callback", ex, correlation, level: FailureLog.Level.Warning); }
    }

    public static void SetEnabled(bool enabled, bool errorsEnabled = false)
    {
        lock (SessionLock)
        {
            Volatile.Write(ref _enabled, enabled);
            Volatile.Write(ref _errorsEnabled, errorsEnabled);
            if (!enabled) StopSession();
        }
    }

    internal static Task SuspendForImportAsync()
    {
        lock (SessionLock)
        {
            Volatile.Write(ref _importing, true);
            StopSession();
            return _stopping;
        }
    }

    internal static void ResumeAfterImport()
    {
        lock (SessionLock) Volatile.Write(ref _importing, false);
    }

    public static Usage Acquire()
    {
        lock (SessionLock)
        {
            _users++;
            return new Usage();
        }
    }

    private static void StopSession()
    {
        if (_current is not { } session) return;
        _current = null;
        session.CancelIdleTimerLocked();
        Interlocked.Increment(ref _generation);
        _stopping = session.StopAsync();
    }

    // Monotonic, no worker or timer dependency: can be exercised without a model.
    // All production transitions are under SessionLock.
    internal sealed class IdleState
    {
        internal const int DelayMs = 120_000;
        private int _active;
        private long? _idleSince;

        internal void Enter()
        {
            _active++;
            _idleSince = null;
        }

        internal bool Leave(long now)
        {
            if (--_active != 0) return false;
            _idleSince = now;
            return true;
        }

        // -1 = no idle window; 0 = expired; otherwise rearm a previously queued callback.
        internal int Remaining(long now) => _active != 0 || _idleSince is not { } since
            ? -1 : (int)Math.Clamp(DelayMs - (now - since), 0L, (long)DelayMs);
    }

    internal sealed class Usage : IDisposable
    {
        private bool _disposed;

        public Session? ActiveSession
        {
            get
            {
                lock (SessionLock)
                {
                    if (_disposed || !_enabled || _importing || TaskLogModelPackage.Current is not { } manifest) return null;
                    if (_current is not null && _current.Identity != manifest.Identity) StopSession();
                    return _current ??= new Session(_stopping, manifest, Generation);
                }
            }
        }

        public void Dispose()
        {
            lock (SessionLock)
            {
                if (_disposed) return;
                _disposed = true;
                if (--_users == 0) StopSession();
            }
        }
    }

    internal sealed class Session(Task previousStop, TaskLogModelPackage.Manifest? manifest = null, long generation = 0)
    {
        private readonly object _gate = new();
        private readonly SemaphoreSlim _slots = new(1);
        private readonly CancellationTokenSource _stop = new();
        private readonly string _correlation = Guid.NewGuid().ToString("N");
        private Task? _previousStop = previousStop;
        private Task<TaskLogModelProcess?>? _worker;
        private Task? _shutdown;
        private readonly IdleState _idle = new();
        private System.Threading.Timer? _idleTimer;
        private int _queued;
        private int _queueFull;
        private int _workerUnavailable;
        private int _workerWaitTimeout;
        private int _slotWaitTimeout;
        private int _missTotalsWritten;
        internal string Identity => manifest?.Identity ?? "no-model";
        internal long Generation => generation;

        private Task<TaskLogModelProcess?> GetWorkerAsync()
        {
            lock (_gate)
            {
                if (_stop.IsCancellationRequested) return Task.FromResult<TaskLogModelProcess?>(null);
                if (_worker is not null) return _worker;
                var predecessor = _previousStop!;
                _previousStop = null;
                return _worker = Task.Run(async () =>
                {
                    var waitingForPredecessor = true;
                    try
                    {
                        await predecessor.ConfigureAwait(false);
                        waitingForPredecessor = false;
                        return _stop.IsCancellationRequested || manifest is null ? null :
                            await TaskLogModelProcess.StartAsync(manifest, _correlation, _stop.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (TaskLogModelProcess.IsRuntimeFailure(ex))
                    {
                        if (waitingForPredecessor) FailureLog.Write("log-model.worker-predecessor-stop", ex, _correlation);
                        if (!_stop.IsCancellationRequested) Report($"GPU 日志模型未能启动（{ex.GetType().Name}），已回退到原有日志显示。", _correlation);
                        return null;
                    }
                });
            }
        }

        private void BeginActivity()
        {
            lock (SessionLock) _idle.Enter();
        }

        private void EndActivity()
        {
            lock (SessionLock)
            {
                if (!_idle.Leave(Environment.TickCount64) || !ReferenceEquals(_current, this)) return;
                _idleTimer ??= new System.Threading.Timer(static state => ((Session)state!).ExpireIdle(),
                    this, Timeout.Infinite, Timeout.Infinite);
                _idleTimer.Change(IdleState.DelayMs, Timeout.Infinite);
            }
        }

        private void ExpireIdle()
        {
            lock (SessionLock)
            {
                if (!ReferenceEquals(_current, this) || _idleTimer is null) return;
                var remaining = _idle.Remaining(Environment.TickCount64);
                if (remaining < 0) return;
                if (remaining > 0) _idleTimer.Change(remaining, Timeout.Infinite);
                else StopSession();
            }
        }

        internal void CancelIdleTimerLocked()
        {
            _idleTimer?.Dispose();
            _idleTimer = null;
        }

        public async Task<bool> CheckReadyAsync(CancellationToken cancellation)
        {
            BeginActivity();
            try
            {
                return await GetWorkerAsync().WaitAsync(cancellation).ConfigureAwait(false) is { IsAlive: true } &&
                    !_stop.IsCancellationRequested;
            }
            finally { EndActivity(); }
        }

        public Task StopAsync()
        {
            lock (_gate)
            {
                if (_shutdown is not null) return _shutdown;
                try { _stop.Cancel(); }
                catch (Exception error) { FailureLog.Write("log-model.worker-cancel-session", error, _correlation); }
                if (Volatile.Read(ref _queued) == 0) ReportMissTotals();
                var worker = _worker;
                _worker = null;
                if (worker is null) return _shutdown = _previousStop ?? Task.CompletedTask;
                return _shutdown = Task.Run(async () =>
                {
                    var process = await worker.ConfigureAwait(false);
                    process?.Dispose();
                });
            }
        }

        public Task<TaskLogModelJudgment?> ClassifyAsync(string name, string text, string[] history, CancellationToken cancellation = default) =>
            ClassifyAsync(new TaskLogModelInput(name, text, history), cancellation);

        /// <summary>Null means runtime miss; 0 is deliberately classified as background.</summary>
        public async Task<TaskLogModelJudgment?> ClassifyAsync(TaskLogModelInput input, CancellationToken cancellation = default)
        {
            if (_stop.IsCancellationRequested || cancellation.IsCancellationRequested) return null;
            BeginActivity();
            var queued = Interlocked.Increment(ref _queued);
            var stage = "log-model.worker-wait";
            try
            {
                if (_stop.IsCancellationRequested || cancellation.IsCancellationRequested) return null;
                if (queued > 64)
                {
                    ReportMiss("log-model.queue-full", ref _queueFull);
                    return null;
                }
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellation);
                deadline.CancelAfter(TimeSpan.FromSeconds(2));
                if (await GetWorkerAsync().WaitAsync(deadline.Token).ConfigureAwait(false) is not { IsAlive: true } worker)
                {
                    if (!_stop.IsCancellationRequested && !cancellation.IsCancellationRequested)
                        ReportMiss("log-model.worker-unavailable", ref _workerUnavailable);
                    return null;
                }
                stage = "log-model.slot-wait";
                await _slots.WaitAsync(deadline.Token).ConfigureAwait(false);
                try
                {
                    stage = "log-model.score";
                    if (!worker.IsAlive)
                    {
                        if (!_stop.IsCancellationRequested && !cancellation.IsCancellationRequested)
                            ReportMiss("log-model.worker-unavailable", ref _workerUnavailable);
                        return null;
                    }
                    var result = await worker.ScoreAsync(input, deadline.Token, _stop.Token, cancellation).ConfigureAwait(false);
                    return deadline.IsCancellationRequested ? null : result;
                }
                finally { _slots.Release(); }
            }
            catch (OperationCanceledException ex)
            {
                if (_stop.IsCancellationRequested || cancellation.IsCancellationRequested) return null;
                switch (stage)
                {
                    case "log-model.worker-wait":
                        ReportMiss("log-model.worker-wait-timeout", ref _workerWaitTimeout, ex);
                        break;
                    case "log-model.slot-wait":
                        ReportMiss("log-model.slot-wait-timeout", ref _slotWaitTimeout, ex);
                        break;
                    default:
                        FailureLog.Write("log-model.score-deadline", ex, _correlation);
                        break;
                }
                return null;
            }
            catch (Exception ex) when (TaskLogModelProcess.IsRuntimeFailure(ex))
            {
                FailureLog.Write(stage, ex, _correlation);
                return null;
            }
            finally
            {
                EndActivity();
                if (Interlocked.Decrement(ref _queued) == 0 && _stop.IsCancellationRequested) ReportMissTotals();
            }
        }

        public async Task<int?> ClassifyLabelAsync(TaskLogModelInput input, CancellationToken cancellation = default) =>
            (await ClassifyAsync(input, cancellation).ConfigureAwait(false))?.Label;

        private void ReportMiss(string operation, ref int total, Exception? error = null)
        {
            var count = Interlocked.Increment(ref total);
            // Log the first miss and exponentially spaced totals while the display is busy.
            if ((count & (count - 1)) == 0)
                FailureLog.Write(operation, error, _correlation, level: FailureLog.Level.Warning, observations: count);
        }

        private void ReportMissTotals()
        {
            if (Interlocked.Exchange(ref _missTotalsWritten, 1) != 0) return;
            WriteTotal("log-model.queue-full-total", _queueFull);
            WriteTotal("log-model.worker-unavailable-total", _workerUnavailable);
            WriteTotal("log-model.worker-wait-timeout-total", _workerWaitTimeout);
            WriteTotal("log-model.slot-wait-timeout-total", _slotWaitTimeout);

            void WriteTotal(string operation, int count)
            {
                if (count > 0) FailureLog.Write(operation, correlation: _correlation, level: FailureLog.Level.Info, observations: count);
            }
        }
    }
}
