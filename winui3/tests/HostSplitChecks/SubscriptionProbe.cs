// Single writer. Each reader requests a bounded replay from its own last applied cursor.
// No sender waits for an acknowledgement while holding the calendar or the replay window.
internal sealed class SubscriptionProbe(CalendarProbe calendar, Guid epoch)
{
    private const int Capacity = 3;
    private readonly Queue<RunUpdate> _tail = new();
    private RunUpdate _current = new(new Cursor(epoch, 0), calendar.ReadRun());

    private void Publish()
    {
        _current = new(new Cursor(epoch, _current.Position.Sequence + 1), calendar.ReadRun());
        if (_tail.Count == Capacity) _tail.Dequeue();
        _tail.Enqueue(_current);
    }

    private Replay Since(Cursor cursor)
    {
        var high = _current.Position;
        if (cursor.Epoch != high.Epoch) return new("epoch", high, []);
        if (cursor.Sequence < high.Sequence - _tail.Count || cursor.Sequence > high.Sequence)
            return new("range", high, []);
        return new("changes", high, _tail.Where(x => x.Position.Sequence > cursor.Sequence).ToArray());
    }

    internal async Task CheckAsync(Task execution, CancellationToken ct)
    {
        var initial = _current;
        int slow = await ClientSession.RunAsync<int>("slow", ct, async (client, pipe, output, token) =>
        {
            await OpenAsync(pipe, initial, token);
            if (await ProbeWire.ReadAsync<Hello>(pipe, token) != new Hello(ProbeWire.Version, "waiting"))
                throw new InvalidDataException("Slow reader did not load the initial state");
            // Delay this client's acknowledgement deterministically. A second real pipe must
            // make progress and observe settlement before we let the slow client continue.
            var pending = ProbeWire.ReadAsync<Cursor>(pipe, token);
            int fast = await ClientSession.RunAsync<int>("fast", token, async (other, channel, report, fastToken) =>
            {
                await OpenAsync(channel, initial, fastToken);
                var from = await ProbeWire.ReadAsync<Cursor>(channel, fastToken);
                if (from != initial.Position) throw new InvalidDataException("Wrong initial cursor");
                Publish(); Publish(); Publish(); // Three controlled running-state samples.
                var full = Since(from);
                var changes = full.Changes;
                if (changes.Length != Capacity) throw new InvalidDataException("Missing cached samples");
                await ProbeWire.WriteAsync(channel, full with
                {
                    Changes = [changes[0], changes[0], changes[1], changes[2]]
                }, fastToken);
                var next = await ProbeWire.ReadAsync<Cursor>(channel, fastToken);
                if (next != _current.Position) throw new InvalidDataException("Full replay was not applied");
                Publish(); Publish();
                calendar.CompleteExecutor();
                await execution.WaitAsync(fastToken);
                Publish();
                var batch = Since(next);
                if (batch.Changes.Length != Capacity || _current.Run is not { Starts: 1, Finishes: 1 })
                    throw new InvalidDataException("Missing final state");
                // Lose a middle sequence in transit. Receiving the terminal item must not bridge the gap.
                await ProbeWire.WriteAsync(channel, batch with { Changes = [batch.Changes[0], batch.Changes[2]] }, fastToken);
                await ResyncAsync(channel, "gap", fastToken);
                var stale = Since(await ProbeWire.ReadAsync<Cursor>(channel, fastToken));
                if (stale.Outcome != "epoch") throw new InvalidDataException("Expected an old host cursor");
                await ProbeWire.WriteAsync(channel, stale, fastToken);
                await ResyncAsync(channel, "epoch", fastToken);
                await other.WaitForExitAsync(fastToken);
                if (other.ExitCode != 0 || (await report).Trim() != "fast-ok") throw new InvalidDataException("Fast reader failed");
                return other.Id;
            });
            if (pending.IsCompleted || client.HasExited) throw new InvalidDataException("Slow reader was not pending");
            Console.WriteLine($"subscription fast={fast} settled while slow={client.Id} awaiting acknowledgement");
            await ProbeWire.WriteAsync(pipe, new Hello(ProbeWire.Version, "resume"), token);
            var delayed = await pending;
            var expired = Since(delayed);
            if (delayed != initial.Position || expired.Outcome != "range" || _tail.Count != Capacity)
                throw new InvalidDataException("Expired cursor retained or buffer exceeded");
            await ProbeWire.WriteAsync(pipe, expired, token);
            await ResyncAsync(pipe, "range", token);
            await client.WaitForExitAsync(token);
            if (client.ExitCode != 0 || (await output).Trim() != "slow-ok") throw new InvalidDataException("Slow reader failed");
            return client.Id;
        });
        if (_current.Run != calendar.ReadRun() || _current.Position.Sequence != 6)
            throw new InvalidOperationException("Unexpected state after subscriber recovery");
        Console.WriteLine($"PASS subscription slow={slow} capacity={Capacity} full=3 duplicate=1 gap=1 epoch=1 range=1 final=6");
    }

    private static async Task OpenAsync(Stream pipe, RunUpdate initial, CancellationToken ct)
    {
        if (await ProbeWire.ReadAsync<Hello>(pipe, ct) != new Hello(ProbeWire.Version, "subscribe"))
            throw new InvalidDataException("Unexpected subscription handshake");
        await ProbeWire.WriteAsync(pipe, initial, ct);
    }

    private async Task ResyncAsync(Stream pipe, string reason, CancellationToken ct)
    {
        if (await ProbeWire.ReadAsync<Hello>(pipe, ct) != new Hello(ProbeWire.Version, "snapshot-" + reason))
            throw new InvalidDataException("Expected an explicit snapshot request");
        await ProbeWire.WriteAsync(pipe, _current, ct);
        if (await ProbeWire.ReadAsync<RunUpdate>(pipe, ct) != _current)
            throw new InvalidDataException("Reader did not restore the same settlement");
    }
}
