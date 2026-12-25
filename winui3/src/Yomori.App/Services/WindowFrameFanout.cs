using Buffer = Yomori.Services.ReadOnlyFrameBuffer;

namespace Yomori.Services;

// Internal scheduler for verified read-only window captures only. The owner holds
// the global reservations and keeps the captured input alive until TickAsync exits.
internal sealed class WindowFrameFanout : IDisposable
{
    internal sealed record Key(Buffer.Source Source, string UserSid, string Executable);
    private readonly object _gate = new();
    private readonly Key _key;
    private readonly TimeProvider _time;
    private readonly Dictionary<Buffer, (Func<int, bool, bool> Copy, string? DiagnosticId)> _readers = new();
    private readonly Dictionary<Buffer, long> _joined = new();
    private bool _closed, _capturing;
    private long _last;

    internal WindowFrameFanout(Key key, TimeProvider time)
    {
        if (string.IsNullOrWhiteSpace(key.UserSid) || string.IsNullOrWhiteSpace(key.Executable))
            throw new ArgumentException("Incomplete window domain");
        _key = key;
        _time = time;
    }

    internal bool HasReaders { get { lock (_gate) return !_closed && _readers.Count != 0; } }

    internal Buffer Join(Key verified, Action<int, bool> copy, string? diagnosticId = null) =>
        JoinReader(verified, (index, reclaim) => { copy(index, reclaim); return true; }, diagnosticId);

    internal Buffer JoinReader(Key verified, Func<int, bool, bool> copy, string? diagnosticId, long after = 0)
    {
        ArgumentNullException.ThrowIfNull(copy);
        lock (_gate)
        {
            if (_closed || verified != _key || _readers.Count >= 8)
                throw new InvalidOperationException("Window group unavailable");
            var reader = new Buffer(verified.Source, _time);
            _readers.Add(reader, (copy, diagnosticId));
            if (after > 0) _joined.Add(reader, after);
            return reader;
        }
    }

    // Caller must await this before disposing that reader's output textures.
    internal Task LeaveAsync(Buffer reader)
    {
        lock (_gate)
        {
            _joined.Remove(reader);
            if (_readers.Remove(reader)) reader.Close();
            else if (reader.Reason == null) throw new InvalidOperationException("Unknown reader");
            return reader.Drained;
        }
    }

    internal async Task<int> TickAsync(Func<CancellationToken, Task<Buffer.Frame>> capture,
        Func<Key> current, CancellationToken token, Action<Action>? withInput = null)
    {
        KeyValuePair<Buffer, (Func<int, bool, bool> Copy, string? DiagnosticId)>[] cohort;
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (_closed || _capturing) throw new InvalidOperationException("Window group unavailable");
            cohort = _readers.ToArray();
            if (cohort.Length == 0) return 0;
            _capturing = true;
        }
        Buffer.Source Verify()
        {
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_closed, this);
            }
            if (current() != _key) throw new InvalidOperationException("Window domain changed");
            return _key.Source;
        }
        try
        {
            Verify();
            var frame = await capture(token).ConfigureAwait(false);
            var source = Verify();
            if (frame.Origin != source) throw new InvalidOperationException("Invalid window source");
            if (frame.IsIdle)
            {
                // No write occurred, so never acquire the group's input mutex here.
                foreach (var (reader, _) in cohort)
                    if (!reader.Check(source)) _ = LeaveAsync(reader);
                return 0;
            }
            if (frame.Sequence <= _last)
                throw new InvalidOperationException("Invalid window capture");
            _last = frame.Sequence;
            // Continuous readers can join while the publisher is waiting for the
            // only new frame on an otherwise static window. Their source-time floor
            // below is authoritative. On-demand readers keep the original cohort.
            lock (_gate)
            {
                if (_joined.Count != 0) cohort = _readers.ToArray();
            }
            int published = 0;
            void Publish()
            {
                foreach (var (reader, output) in cohort)
                {
                    Verify();
                    lock (_gate)
                    {
                        if (_joined.TryGetValue(reader, out var floor) && frame.Sequence <= floor) continue;
                        _joined.Remove(reader);
                    }
                    bool copyFailed = false;
                    try
                    {
                        if (reader.Publish(frame, (index, reclaim) =>
                        {
                            try { if (!output.Copy(index, reclaim)) return null; }
                            catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException)
                            {
                                FailureLog.Write("frame-pipe.copy-to-reader", e, output.DiagnosticId ?? _key.Source.Channel, index);
                                copyFailed = true;
                                throw;
                            }
                            return Verify();
                        })) published++;
                    }
                    catch when (copyFailed) {
                        if (FailureLog.HandledRouteTraceEnabled)
                            FailureLog.Write("catch-route.delegated.window-frame-fanout.publish.29134f0e", handledRoute: true);
                        Verify();
                    } // Publish marked this output as Transfer.
                    // Only the resource owner awaits Drained. Never stall sibling readers here.
                    if (reader.Reason != null) _ = LeaveAsync(reader);
                }
            }
            if (withInput == null) Publish(); else withInput(Publish);
            return published;
        }
        catch {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.window-frame-fanout.tick-async.b6b87ee4", handledRoute: true);
            Dispose(); throw;
        }
        finally { lock (_gate) _capturing = false; }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _closed = true;
            foreach (var reader in _readers.Keys) reader.Close();
            _readers.Clear();
            _joined.Clear();
        }
    }
}
