using System;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Yomori.Services;

internal sealed class UiDispatch(Func<bool> hasThreadAccess, Func<Action, bool> enqueue)
{
    internal bool Post(Action action, string operation, string? correlation = null, bool alwaysEnqueue = false)
    {
        if (!alwaysEnqueue && HasAccess(operation, correlation))
        {
            Rethrow(Execute(action, operation, correlation));
            return true;
        }

        return TryEnqueue(() => Rethrow(Execute(action, operation, correlation)), operation, correlation) is null;
    }

    // An awaited operation can change application state. A slow queue is reported without
    // abandoning that operation or letting the caller assume that its action was cancelled.
    internal async Task RunAsync(Action action, string operation, string? correlation, TimeSpan reportAfter)
    {
        if (HasAccess(operation, correlation))
        {
            Rethrow(Execute(action, operation, correlation));
            return;
        }

        var started = Stopwatch.GetTimestamp();
        var pending = new PendingAction(action, operation, correlation);
        Rethrow(TryEnqueue(pending.Invoke, operation, correlation));
        Exception? error;
        try
        {
            error = await pending.Completion.WaitAsync(reportAfter).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            if (!pending.Completion.IsCompleted)
                FailureLog.Write(Stage(operation, pending.HasStarted ? "async-running-slow" : "async-queued-slow"),
                    correlation: correlation, level: FailureLog.Level.Warning, elapsedMs: Elapsed(started));
            error = await pending.Completion.ConfigureAwait(false);
        }
        Rethrow(error);
    }

    internal bool RunSync(Action action, string operation, string? correlation, TimeSpan timeout)
    {
        if (HasAccess(operation, correlation))
        {
            Rethrow(Execute(action, operation, correlation));
            return true;
        }

        var started = Stopwatch.GetTimestamp();
        var pending = new PendingAction(action, operation, correlation);
        Rethrow(TryEnqueue(pending.Invoke, operation, correlation));
        if (!pending.Completion.Wait(timeout) && !pending.Completion.IsCompleted)
        {
            var skipped = pending.TrySkip();
            FailureLog.Write(Stage(operation, skipped ? "sync-queued-timeout" : "sync-running-timeout"),
                correlation: correlation, elapsedMs: Elapsed(started));
            return false;
        }

        Rethrow(pending.Completion.GetAwaiter().GetResult());
        return true;
    }

    private bool HasAccess(string operation, string? correlation)
    {
        try { return hasThreadAccess(); }
        catch (Exception error)
        {
            FailureLog.Write(Stage(operation, "check-thread"), error, correlation);
            throw;
        }
    }

    private Exception? TryEnqueue(Action action, string operation, string? correlation)
    {
        try
        {
            if (enqueue(action)) return null;
            FailureLog.Write(Stage(operation, "queue-rejected"), correlation: correlation);
            return new InvalidOperationException("界面线程队列已关闭，无法执行界面操作。");
        }
        catch (Exception error)
        {
            FailureLog.Write(Stage(operation, "enqueue"), error, correlation);
            return error;
        }
    }

    private static Exception? Execute(Action action, string operation, string? correlation)
    {
        try { action(); return null; }
        catch (Exception error)
        {
            FailureLog.Write(Stage(operation, "execute"), error, correlation);
            return error;
        }
    }

    private static void Rethrow(Exception? error)
    {
        if (error is not null) ExceptionDispatchInfo.Throw(error);
    }

    private static string Stage(string operation, string stage) => $"ui.{operation.Replace('_', '-').ToLowerInvariant()}.{stage}";
    private static long Elapsed(long started) => (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;

    private sealed class PendingAction(Action action, string operation, string? correlation)
    {
        private const int Waiting = 0;
        private const int Started = 1;
        private const int Skipped = 2;
        private readonly TaskCompletionSource<Exception?> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Action? _action = action;
        private int _state;

        internal Task<Exception?> Completion => _completion.Task;
        internal bool HasStarted => Volatile.Read(ref _state) == Started;

        internal void Invoke()
        {
            if (Interlocked.CompareExchange(ref _state, Started, Waiting) != Waiting) return;
            var execute = _action!;
            _action = null;
            _completion.SetResult(Execute(execute, operation, correlation));
        }

        internal bool TrySkip()
        {
            if (Interlocked.CompareExchange(ref _state, Skipped, Waiting) != Waiting) return false;
            _action = null;
            return true;
        }
    }
}
