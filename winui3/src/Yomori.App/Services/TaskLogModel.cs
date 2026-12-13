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

    internal static void Report(string message)
    {
        try { DiagnosticLog?.Invoke(message); }
        catch { /* Diagnostics must not stop log classification. */ }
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
        Interlocked.Increment(ref _generation);
        _stopping = session.StopAsync();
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
        private Task? _previousStop = previousStop;
        private Task<TaskLogModelProcess?>? _worker;
        private Task? _shutdown;
        private int _queued;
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
                    try
                    {
                        await predecessor.ConfigureAwait(false);
                        return _stop.IsCancellationRequested || manifest is null ? null :
                            await TaskLogModelProcess.StartAsync(manifest, _stop.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (TaskLogModelProcess.IsRuntimeFailure(ex))
                    {
                        if (!_stop.IsCancellationRequested) Report($"GPU 日志模型未能启动（{ex.GetType().Name}），已回退到原有日志显示。");
                        return null;
                    }
                });
            }
        }

        public async Task<bool> CheckReadyAsync(CancellationToken cancellation) =>
            await GetWorkerAsync().WaitAsync(cancellation).ConfigureAwait(false) is { IsAlive: true } && !_stop.IsCancellationRequested;

        public Task StopAsync()
        {
            lock (_gate)
            {
                if (_shutdown is not null) return _shutdown;
                _stop.Cancel();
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

        public Task<int?> ClassifyAsync(string name, string text, string[] history, CancellationToken cancellation = default) =>
            ClassifyAsync(new TaskLogModelInput(name, text, history), cancellation);

        /// <summary>Null means runtime miss; 0 is deliberately classified as background.</summary>
        public async Task<int?> ClassifyAsync(TaskLogModelInput input, CancellationToken cancellation = default)
        {
            if (_stop.IsCancellationRequested || cancellation.IsCancellationRequested) return null;
            if (Interlocked.Increment(ref _queued) > 64)
            {
                Interlocked.Decrement(ref _queued);
                return null;
            }
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellation);
                deadline.CancelAfter(TimeSpan.FromSeconds(2));
                if (await GetWorkerAsync().WaitAsync(deadline.Token).ConfigureAwait(false) is not { IsAlive: true } worker) return null;
                await _slots.WaitAsync(deadline.Token).ConfigureAwait(false);
                try
                {
                    var result = await worker.ScoreAsync(input, deadline.Token).ConfigureAwait(false);
                    return deadline.IsCancellationRequested ? null : result;
                }
                finally { _slots.Release(); }
            }
            catch (Exception ex) when (TaskLogModelProcess.IsRuntimeFailure(ex)) { return null; }
            finally { Interlocked.Decrement(ref _queued); }
        }
    }
}
