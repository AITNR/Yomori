using System.Globalization;
using Yomori.Contracts;
using static Yomori.WebBridge.WebTaskState;

namespace Yomori.WebBridge;

// One per Bridge lifetime and Host epoch. This is a bounded index of *live* approvals,
// never a durable ledger. A missing intent/operation cannot be reconstructed from a
// browser request. Old confirmations and old intents fail closed after a restart.
internal sealed class WebTaskOperations(Guid workspace, Guid epoch, IWebTaskHost host, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Guid _generation = Guid.NewGuid();
    private readonly object _gate = new();
    private readonly Dictionary<WebTaskIntent, Entry> _intents = [];
    private readonly Dictionary<Guid, Entry> _operations = [];
    private static readonly WebTaskReceipt Forbidden = new(Guid.Empty, Denied);
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);
    private const int Capacity = 512;

    private sealed class Entry(BridgeTaskAccess access, WebTaskConfirmation ticket,
        WebStartPlan? start, WebStopPlan? stop, long issued)
    {
        internal readonly BridgeTaskAccess Access = access;
        internal readonly WebTaskConfirmation Ticket = ticket;
        internal readonly WebStartPlan? Start = start;
        internal readonly WebStopPlan? Stop = stop;
        internal readonly long Issued = issued;
        internal WebTaskReceipt? Result;
    }

    internal Guid Generation => _generation;
    internal WebTaskIntent NewIntent() => new(Generation, Guid.NewGuid());

    private static bool Id(string? value) => value is { Length: > 0 and <= 160 } and not "*" &&
        value.Trim() == value && !value.Any(char.IsControl);
    private static bool Channel(string? channel) => channel is { Length: <= 64 } &&
        !channel.Equals("local", StringComparison.OrdinalIgnoreCase) &&
        channel.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'); // Only "" denotes local.
    private bool Live(BridgeTaskAccess a) => !a.Device.Revoked.IsCancellationRequested &&
        !a.Grant.Revoked.IsCancellationRequested && _clock.GetUtcNow() < a.Grant.ExpiresAt &&
        _clock.GetUtcNow() < a.Device.ExpiresAt;

    private BridgeTaskAccess? Capture(BridgeTaskAccess? access)
    {
        if (access is not { Device: { } d, Grant: { } g } || workspace == Guid.Empty || epoch == Guid.Empty ||
            d.Workspace != workspace || g.Workspace != workspace || g.Epoch != epoch || g.GrantId == Guid.Empty ||
            d.DeviceId == Guid.Empty || g.DeviceId != d.DeviceId || !d.Revoked.CanBeCanceled || !g.Revoked.CanBeCanceled ||
            !Live(access) || d.Channels is not { Length: > 0 } || g.Queues.IsDefaultOrEmpty) return null;
        var visible = d.Channels.ToHashSet(StringComparer.Ordinal);
        var unique = new HashSet<(string, string)>();
        if (visible.Any(c => !Channel(c)) || g.Queues.Any(q => q == null || !Id(q.Slot) || !Channel(q.Channel) ||
            !visible.Contains(q.Channel) || !unique.Add((q.Slot.ToUpperInvariant(), q.Channel.ToUpperInvariant())))) return null;
        return new(d with { DeviceName = "", Channels = visible.Order(StringComparer.Ordinal).ToArray() },
            g with { Queues = [.. g.Queues.OrderBy(q => q.Slot, StringComparer.Ordinal).ThenBy(q => q.Channel, StringComparer.Ordinal)] });
    }

    private bool Same(BridgeTaskAccess a, BridgeTaskAccess? b) => b != null && Live(a) &&
        a.Device with { Channels = b.Device.Channels } == b.Device && a.Device.Channels.SequenceEqual(b.Device.Channels) &&
        a.Grant with { Queues = b.Grant.Queues } == b.Grant && a.Grant.Queues.SequenceEqual(b.Grant.Queues);

    private static bool Allows(WebTaskGrant grant, string slot, string channel, bool stop) => grant.Queues.Any(q =>
        q.Slot == slot && q.Channel == channel && (stop ? q.Stop : q.Preflight && q.Start));

    private static bool Valid(WebTaskGrant grant, WebStartTarget target, WebStartPlan? plan)
    {
        if (plan == null || plan.Target != target || plan.Digest is not { Length: 64 } ||
            !plan.Digest.All(char.IsAsciiHexDigitUpper) || plan.Queues.IsDefaultOrEmpty) return false;
        var channels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var q in plan.Queues)
            if (q == null || !channels.Add(q.Channel) || !Allows(grant, target.Slot, q.Channel, false) ||
                target.Channel != null && target.Channel != q.Channel || q.Steps.IsDefaultOrEmpty ||
                q.Steps.Where((s, i) => s == null || (s.TaskId == ""
                    ? s.WaitSeconds is < 1 or > 3600 || s.BeforeConnect && i != 0
                    : !Id(s.TaskId) || s.WaitSeconds != 0 || s.BeforeConnect)).Any() ||
                !q.Steps.Any(s => Id(s.TaskId))) return false;
        return true;
    }

    internal Task<WebTaskConfirmation?> PrepareStartAsync(Func<BridgeTaskAccess?> authorize, WebTaskIntent intent,
        WebStartTarget target, CancellationToken ct = default) => PrepareAsync(authorize, intent, target, null, ct);

    internal Task<WebTaskConfirmation?> PrepareStopAsync(Func<BridgeTaskAccess?> authorize, WebTaskIntent intent,
        WebStopTarget target, CancellationToken ct = default) => PrepareAsync(authorize, intent, null, target, ct);

    private bool Fresh(Entry entry) => _clock.GetUtcNow() < entry.Ticket.ExpiresAt &&
        _clock.GetElapsedTime(entry.Issued) < Lifetime;

    private async Task<WebTaskConfirmation?> PrepareAsync(Func<BridgeTaskAccess?> authorize, WebTaskIntent intent,
        WebStartTarget? start, WebStopTarget? stop, CancellationToken ct)
    {
        var access = Capture(authorize());
        if (access == null || intent.Generation != _generation || intent.Id == Guid.Empty) return null;
        var grant = access.Grant;
        if (start != null)
        {
            if (start.Workspace != workspace || start.Epoch != epoch || start.Revision < 0 || !Id(start.Slot) ||
                !Id(start.ProfileVersion) || !DateOnly.TryParseExact(start.TodayKey, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out _) || !grant.Queues.Any(q => q.Slot == start.Slot && q.Preflight && q.Start &&
                    (start.Channel == null || start.Channel == q.Channel))) return null;
        }
        else if (stop == null || stop.Workspace != workspace || stop.Epoch != epoch || !WebTaskResults.BatchId(stop.Batch) ||
            !Channel(stop.Channel) || !grant.Queues.Any(q => q.Stop && q.Channel == stop.Channel)) return null;

        WebTaskConfirmation? Existing(Entry e) => Same(e.Access, access) && e.Start?.Target == start &&
            e.Stop?.Target == stop && (e.Result != null || Fresh(e)) ? e.Ticket : null;
        lock (_gate) if (_intents.TryGetValue(intent, out var existing)) return Existing(existing);

        using var wait = Deadline(access, ct);
        WebStartPlan? launch = null;
        WebStopPlan? halt = null;
        try
        {
            if (start != null)
            {
                launch = await host.PreflightAsync(grant, start, wait.Token).WaitAsync(wait.Token).ConfigureAwait(false);
                if (!Valid(grant, start, launch)) return null;
            }
            else
            {
                halt = await host.CheckStopAsync(grant, stop!, wait.Token).WaitAsync(wait.Token).ConfigureAwait(false);
                if (halt == null || halt.Target != stop || halt.RunOperation == Guid.Empty ||
                    !Allows(grant, halt.Slot, stop!.Channel, true)) return null;
            }
        }
        catch (Exception ex) when (WebTaskResults.Unavailable(ex)) { return null; }
        if (!Same(access, Capture(authorize()))) return null;
        lock (_gate)
        {
            if (!Live(access) || wait.IsCancellationRequested) return null;
            if (_intents.TryGetValue(intent, out var prior)) return Existing(prior);
            // Never evict a live intent to make space, including after an unknown result.
            if (_intents.Count >= Capacity)
            {
                foreach (var old in _intents.Values.Where(e => !Live(e.Access)).ToArray())
                {
                    _intents.Remove(old.Ticket.Intent);
                    _operations.Remove(old.Ticket.Operation);
                }
                if (_intents.Count >= Capacity) return null;
            }
            var expires = new[] { _clock.GetUtcNow() + Lifetime, grant.ExpiresAt, access.Device.ExpiresAt }.Min();
            var ticket = new WebTaskConfirmation(intent, Guid.NewGuid(), Guid.NewGuid(), expires,
                start?.Slot ?? halt!.Slot, launch?.Queues ?? [], stop);
            var entry = new Entry(access, ticket, launch, halt, _clock.GetTimestamp());
            _intents.Add(intent, entry);
            _operations.Add(ticket.Operation, entry);
            return ticket;
        }
    }

    private static CancellationTokenSource Deadline(BridgeTaskAccess access, CancellationToken ct)
    {
        var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, access.Device.Revoked, access.Grant.Revoked);
        wait.CancelAfter(TimeSpan.FromSeconds(12));
        return wait;
    }

    private async Task<bool> RecheckAsync(Entry e, CancellationToken ct)
    {
        var grant = e.Access.Grant;
        if (e.Start is not { } start)
            return await host.CheckStopAsync(grant, e.Stop!.Target, ct).WaitAsync(ct).ConfigureAwait(false) == e.Stop;
        var current = await host.PreflightAsync(grant, start.Target, ct).WaitAsync(ct).ConfigureAwait(false);
        return Valid(grant, start.Target, current) && current!.Digest == start.Digest &&
            current.Queues.Length == start.Queues.Length && current.Queues.Zip(start.Queues).All(pair =>
                pair.First.Channel == pair.Second.Channel && pair.First.Steps.SequenceEqual(pair.Second.Steps));
    }

    internal async Task<WebTaskReceipt> ConfirmAsync(Func<BridgeTaskAccess?> authorize, WebTaskIntent intent,
        Guid confirmation, CancellationToken ct = default, WebStopTarget? stop = null)
    {
        var access = Capture(authorize());
        Entry? e;
        lock (_gate)
        {
            if (!_intents.TryGetValue(intent, out e) || e.Ticket.Confirmation != confirmation ||
                e.Stop?.Target != stop || !Same(e.Access, access))
                return Forbidden;
            if (e.Result != null) return e.Result;
            if (!Fresh(e)) return Forbidden;
            // Consume before any await. Concurrent duplicates get this same operation and cannot dispatch.
            e.Result = new(e.Ticket.Operation, Checking);
        }
        using var wait = Deadline(e.Access, ct);
        var result = new WebTaskReceipt(e.Ticket.Operation, Rejected);
        try
        {
            if (await RecheckAsync(e, wait.Token).ConfigureAwait(false) && Same(e.Access, Capture(authorize())) &&
                Fresh(e) && !wait.IsCancellationRequested)
            {
                // From this point a lost response is never evidence that nothing ran.
                result = new(e.Ticket.Operation, Unknown);
                var send = e.Start != null
                    ? host.StartCheckedAsync(e.Access.Grant, e.Start, e.Ticket.Operation, wait.Token)
                    : host.StopCheckedAsync(e.Access.Grant, e.Stop!, wait.Token);
                var reply = await send.WaitAsync(wait.Token).ConfigureAwait(false);
                result = WebTaskResults.Submitted(e.Ticket, e.Start, reply);
            }
        }
        catch (Exception ex) when (WebTaskResults.Unavailable(ex)) { }
        finally { lock (_gate) e.Result = result; }
        return Same(e.Access, Capture(authorize())) ? result : Forbidden;
    }

    internal async Task<WebTaskReceipt> QueryAsync(Func<BridgeTaskAccess?> authorize, Guid operation,
        CancellationToken ct = default)
    {
        var access = Capture(authorize());
        Entry? e;
        WebTaskReceipt previous;
        lock (_gate)
        {
            if (!_operations.TryGetValue(operation, out e) || !Same(e.Access, access) || e.Result == null) return Forbidden;
            previous = e.Result;
            if (previous.State is not (Unknown or Running or StopRequested)) return previous;
        }
        using var wait = Deadline(e.Access, ct);
        var current = new WebTaskReceipt(operation, Unknown, previous.Batch);
        try
        {
            current = await WebTaskResults.QueryAsync(host, previous, e.Start, e.Stop, wait.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (WebTaskResults.Unavailable(ex)) { }
        if (!Same(e.Access, Capture(authorize()))) return Forbidden;
        lock (_gate)
        {
            // A slow poll must never overwrite a newer terminal observation.
            if (!Live(e.Access)) return Forbidden;
            if (ReferenceEquals(e.Result, previous) && current.State != Unknown) e.Result = current;
            return ReferenceEquals(e.Result, previous) ? current : e.Result!;
        }
    }
}
