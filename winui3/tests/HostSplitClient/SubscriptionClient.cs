internal sealed class SubscriptionClient
{
    private RunUpdate? _current;
    private int _applied, _duplicates;

    private string Apply(Replay replay)
    {
        var basis = _current ?? throw new InvalidOperationException("Fresh snapshot required");
        _current = null; // Invalidate immediately. Never commit a partial batch.
        if ((replay.Outcome is "range" or "epoch") && replay.Changes.Length == 0) return replay.Outcome;
        if (replay.Outcome != "changes" || replay.Watermark.Epoch != basis.Position.Epoch)
            throw new InvalidDataException("Invalid replay envelope");
        var candidate = basis;
        int count = 0;
        foreach (var update in replay.Changes)
        {
            if (update.Position.Epoch != basis.Position.Epoch) return "epoch";
            if (update.Position.Sequence <= candidate.Position.Sequence) { _duplicates++; continue; }
            if (update.Position.Sequence != candidate.Position.Sequence + 1) return "gap";
            if (update.Run.Batch != basis.Run.Batch || update.Run.Claim != basis.Run.Claim)
                throw new InvalidDataException("Changed run identity");
            candidate = update;
            count++;
        }
        if (candidate.Position != replay.Watermark) return "gap";
        _applied += count;
        _current = candidate;
        return "ok";
    }

    internal static async Task<int> RunAsync(Stream pipe, string role, CancellationToken ct)
    {
        await ProbeWire.WriteAsync(pipe, new Hello(ProbeWire.Version, "subscribe"), ct);
        var first = await ProbeWire.ReadAsync<RunUpdate>(pipe, ct);
        if (first.Position.Epoch == Guid.Empty || first.Position.Sequence != 0 ||
            first.Run is not { Starts: 1, Finishes: 0, Status: "dispatched" }) return 14;
        var reader = new SubscriptionClient { _current = first };
        if (role == "slow")
        {
            await ProbeWire.WriteAsync(pipe, new Hello(ProbeWire.Version, "waiting"), ct);
            if (await ProbeWire.ReadAsync<Hello>(pipe, ct) != new Hello(ProbeWire.Version, "resume")) return 15;
            await ProbeWire.WriteAsync(pipe, first.Position, ct);
            await RestoreAsync("range");
        }
        else
        {
            await ProbeWire.WriteAsync(pipe, first.Position, ct);
            if (reader.Apply(await ProbeWire.ReadAsync<Replay>(pipe, ct)) != "ok" || reader._applied != 3 ||
                reader._duplicates != 1 || reader._current?.Run != first.Run) return 16;
            await ProbeWire.WriteAsync(pipe, reader._current.Position, ct);
            await RestoreAsync("gap");
            if (reader._applied != 3) return 17;
            var old = reader._current! with { Position = new Cursor(Guid.NewGuid(), 6) };
            reader._current = old;
            await ProbeWire.WriteAsync(pipe, old.Position, ct);
            await RestoreAsync("epoch");
        }
        Console.WriteLine(role + "-ok");
        return 0;

        async Task RestoreAsync(string reason)
        {
            var replay = await ProbeWire.ReadAsync<Replay>(pipe, ct);
            if (reader.Apply(replay) != reason || reader._current != null)
                throw new InvalidDataException("Accepted stale or partial state");
            await ProbeWire.WriteAsync(pipe, new Hello(ProbeWire.Version, "snapshot-" + reason), ct);
            var snapshot = await ProbeWire.ReadAsync<RunUpdate>(pipe, ct);
            var expected = new RunUpdate(new Cursor(first.Position.Epoch, 6),
                first.Run with { Status = "completed", Finishes = 1 });
            if (snapshot != expected || snapshot.Position != replay.Watermark)
                throw new InvalidDataException("Snapshot does not match original run");
            reader._current = snapshot;
            await ProbeWire.WriteAsync(pipe, snapshot, ct);
        }
    }
}
