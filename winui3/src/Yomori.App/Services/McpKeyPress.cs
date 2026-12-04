using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Yomori.Services;

/// <summary>Run a bounded key press, releasing even when validation or dispatch fails.</summary>
internal static class McpKeyPress
{
    // The native event loop may wait 500ms before draining input. Leave a bounded margin.
    internal const int QueueHoldMilliseconds = 650;
    internal const int MinHoldMilliseconds = 40;
    internal const int MaxHoldMilliseconds = 5000;
    internal const int ValidationIntervalMilliseconds = 50;

    internal static async Task HoldAsync(int milliseconds, Func<Task> validate, CancellationToken cancellation,
        Func<long>? elapsedMilliseconds = null, Func<int, CancellationToken, Task>? delay = null)
    {
        var clock = Stopwatch.StartNew();
        elapsedMilliseconds ??= () => clock.ElapsedMilliseconds;
        delay ??= Task.Delay;
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            var remaining = milliseconds - elapsedMilliseconds();
            if (remaining <= 0) return;
            await delay((int)Math.Min(ValidationIntervalMilliseconds, remaining), cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            if (elapsedMilliseconds() < milliseconds)
                await validate().ConfigureAwait(false);
        }
    }

    internal static async Task ExecuteTrackedAsync(Func<bool, Task<bool>> send,
        Func<Task> validate, int milliseconds, Func<int, Task>? delay = null)
    {
        if (milliseconds is < MinHoldMilliseconds or > MaxHoldMilliseconds)
            throw new ArgumentOutOfRangeException(nameof(milliseconds));
        delay ??= Task.Delay;
        await validate().ConfigureAwait(false);
        Exception? failure = null;
        try
        {
            if (!await send(true).ConfigureAwait(false))
                throw new InvalidOperationException("Key-down dispatch was not confirmed.");
            await delay(milliseconds).ConfigureAwait(false);
        }
        catch (Exception error) { failure = error; }
        finally
        {
            try
            {
                if (!await send(false).ConfigureAwait(false))
                    throw new InvalidOperationException("Key-up dispatch was not confirmed; stop input.");
            }
            catch (Exception error)
            {
                failure = failure is null ? error : new AggregateException(failure, error);
            }
        }
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    internal static async Task ExecuteAsync(Func<bool, bool> send, Func<Task> validate, Func<int, Task>? delay = null)
    {
        delay ??= milliseconds => Task.Delay(milliseconds);
        await validate().ConfigureAwait(false);
        Exception? failure = null;
        try
        {
            if (!send(true)) throw new InvalidOperationException("Key-down was not queued.");
            await delay(QueueHoldMilliseconds).ConfigureAwait(false);
        }
        catch (Exception error) { failure = error; }
        finally
        {
            try
            {
                if (!send(false)) throw new InvalidOperationException("Key-up was not queued; stop input.");
            }
            catch (Exception error)
            {
                failure = failure is null ? error : new AggregateException(failure, error);
            }
        }
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
