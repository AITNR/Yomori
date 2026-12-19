using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Yomori.Services;

internal sealed record QueueTaskReceipt(string task_id, string? project_id, string stage = "unknown", int? elapsed_seconds = null,
    string? reason_code = null, string? reason = null, bool? is_abnormal = null)
{
    // No window identity is carried by a task event. Never infer ownership from the current foreground.
    public string current_phase => stage;
    public string foreground_window => "unknown";
    public string script_window => "unknown";
}

internal sealed record QueueBinding(string Channel, string Target, string Generation, string[] Scripts, int? Session);
internal sealed record QueueAudit(string PreviousStatus, bool WasRunning, string Revision, string Reason,
    string Evidence, string VerifiedChannel, DateTimeOffset At, string Source);

internal sealed record QueueOperation(string Controller, string OperationId, string? RequestDigest, string? RunId,
    string Status, string Owner, string? CommandId = null, bool Running = false, bool NeverDispatched = false, bool Sent = false,
    QueueTaskReceipt[]? TaskReceipts = null, QueueBinding? Binding = null, QueueAudit? Audit = null)
{
    internal bool MatchesRun(string? expectedRun) => expectedRun is null || RunId == expectedRun;
    public bool Terminal => Status is "completed" or "failed" or "cancelled" or "conflict" or "rejected" or "interrupted" or "outcome_unknown";
    internal string Revision => ConditionalQueueJournal.Digest(this);
    internal string LastDispatch => NeverDispatched ? "not_dispatched" : (Audit?.WasRunning ?? Running) ? "agent_accepted"
        : Sent ? "sent" : CommandId is null ? "reserved" : "send_unconfirmed";
    public object Public(string owner) => new
    {
        controller_id = Controller, operation_id = OperationId, run_id = RunId,
        status = !Terminal && Owner != owner ? "unknown" : Status,
        tasks = Audit is null ? TaskReceipts ?? [] : (TaskReceipts ?? []).Select(t =>
            t.stage == "running" ? t with { stage = "unknown" } : t).ToArray(),
        process_running = "unknown", business_result = "unknown",
        safe_to_continue = NeverDispatched ? "yes" : "unknown", user_action_required = !Terminal && Owner != owner,
        terminal = Terminal, is_running = !Terminal && Owner == owner && Running, never_dispatched = NeverDispatched,
        last_known_dispatch_stage = LastDispatch, resolution_source = Audit?.Source, reason_code = Audit?.Reason,
        resolved_at = Audit?.At, channel_id = Binding?.Channel ?? Audit?.VerifiedChannel,
        recovery_action = !Terminal && Owner != owner ? "recovery_inspect" : null,
        dispatch_stage = Audit?.Source == "human" ? "manual_resolution" : NeverDispatched ? "not_dispatched"
            : Terminal ? "agent_terminal" : Owner != owner ? "send_unconfirmed" : LastDispatch,
    };
}

// A controller-only journal: never infer a terminal from missing process state after a crash.
internal sealed class ConditionalQueueJournal(string path)
{
    private sealed record Store(string Controller, Dictionary<string, QueueOperation> Operations);
    internal const string Contract = "conditional-queue-v1";
    internal const int MaxOperations = 2048;
    internal const int GroupChannels = 2;
    internal sealed record GroupMember(string OperationId, string Digest, QueueBinding? Binding = null);
    internal static bool Token(string? value) => value is not null && Regex.IsMatch(value, @"\A[A-Za-z0-9_-]{1,128}\z");
    internal static string Digest(object value) => Convert.ToHexString(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value))).ToLowerInvariant();

    internal static QueueOperation? FromAck(QueueOperation row, string command, bool accepted) =>
        row.CommandId != command || row.Terminal || row.Running ? null
        : accepted ? row with { Running = true, Sent = true }
        : row with { Status = "failed", Running = false, NeverDispatched = true };

    internal static QueueOperation? RecordNoWrite(QueueOperation row, string commandId)
        => row.Terminal || row.CommandId != commandId || row.Sent || row.Running ? null
            : row with { Status = "failed", NeverDispatched = true };

    internal static string? TerminalFromAgent(string phase, string outcome) => (phase, outcome) switch
    {
        ("done", "completed") => "completed",
        ("error", "failed") => "failed",
        ("stopped", "cancelled") => "cancelled",
        _ => null,
    };

    private T WithStore<T>(Func<Store, T> action)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var held = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (!File.Exists(path))
        {
            Save(new Store(Guid.NewGuid().ToString("N"), new(StringComparer.Ordinal)));
        }
        using var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (reader.Length > 4 * 1024 * 1024) throw new InvalidDataException();
        var state = JsonSerializer.Deserialize<Store>(reader) ?? throw new InvalidDataException();
        reader.Close();
        if (!Token(state.Controller) || state.Operations is null || state.Operations.Count > MaxOperations
            || state.Operations.Any(x => x.Value is null || x.Key != x.Value.OperationId || x.Value.Controller != state.Controller))
            throw new InvalidDataException();
        return action(state);
    }

    private void Save(Store state, Func<bool>? beforeReplace = null)
    {
        // Keep every operation key and terminal result; detailed telemetry is bounded independently.
        foreach (var old in state.Operations.Values.Where(x => x.Terminal && x.Audit is null && x.TaskReceipts is not null).Reverse().Skip(32).ToArray())
            state.Operations[old.OperationId] = old with { TaskReceipts = null };
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var writer = new FileStream(tmp, FileMode.CreateNew))
            {
                JsonSerializer.Serialize(writer, state);
                if (writer.Length > 4 * 1024 * 1024) throw new IOException("Conditional queue journal capacity exceeded");
                writer.Flush(flushToDisk: true);
            }
            if (beforeReplace is not null && !beforeReplace()) throw new IOException("Queue recovery evidence expired");
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }
        finally { File.Delete(tmp); }
    }

    internal string Controller() => WithStore(s => s.Controller);
    internal bool IsPending() => File.Exists(path) && WithStore(s => s.Operations.Values.Any(x => !x.Terminal));
    internal QueueOperation? Read(string controller, string id) => WithStore(s => s.Controller == controller
        ? s.Operations.GetValueOrDefault(id) : null);

    internal QueueOperation[] Pending() => File.Exists(path)
        ? WithStore(s => s.Operations.Values.Where(x => !x.Terminal).ToArray()) : [];

    internal QueueOperation? ResolveStale(string controller, string id, string run, string owner, string revision,
        string outcome, string reason, string evidence, string channel, string? verifiedPhase, Func<bool> stillSafe)
        => WithStore<QueueOperation?>(s =>
    {
        if (controller != s.Controller || !Token(run) || !s.Operations.TryGetValue(id, out var old)
            || old.Terminal || old.Owner == owner || !Token(old.Owner) || old.RunId != run || old.Revision != revision
            || old.Status != "accepted" || evidence.Length != 64 || old.Binding is { } b && b.Channel != channel) return null;
        var reserved = old.CommandId is null && !old.Sent && !old.Running;
        var original = verifiedPhase is "done" or "error" or "stopped";
        if (old.CommandId is null && !reserved || !((outcome, reason, verifiedPhase) switch
        {
            ("interrupted", "dispatch_interrupted", null) => reserved,
            ("outcome_unknown", "terminal_evidence_lost", null) => !reserved,
            ("completed", "verified_agent_terminal", "done") or ("failed", "verified_agent_terminal", "error")
                or ("cancelled", "verified_agent_terminal", "stopped") => !reserved,
            _ => false,
        }) || !stillSafe()) return null;
        var resolved = old with { Status = outcome, Running = false, NeverDispatched = reserved,
            Audit = new(old.Status, old.Running, revision, reason, evidence, channel, DateTimeOffset.UtcNow,
                original ? "agent" : "human") };
        s.Operations[id] = resolved;
        Save(s, stillSafe);
        return resolved;
    });

    internal (QueueOperation? Record, bool Created) Reserve(string controller, string id, string digest, string owner,
        bool eligible, QueueBinding? binding = null) => WithStore<(QueueOperation?, bool)>(s =>
    {
        if (s.Controller != controller || !Token(id)) return (null, false);
        if (s.Operations.TryGetValue(id, out var old))
            return (old.RequestDigest is null || old.RequestDigest == digest ? old : null, false);
        if (s.Operations.Count >= MaxOperations) return (null, false); // Never evict an idempotency key
        var accept = eligible && !s.Operations.Values.Any(x => !x.Terminal);
        var item = new QueueOperation(s.Controller, id, digest, accept ? Guid.NewGuid().ToString("N") : null,
            accept ? "accepted" : "conflict", owner, NeverDispatched: !accept, Binding: accept ? binding : null);
        s.Operations.Add(id, item);
        Save(s);
        return (item, accept);
    });

    // A group is reserved in one persisted write. Transport success is still proved separately for each channel.
    internal (QueueOperation[]? Records, bool Dispatch) ReserveGroup(string controller, GroupMember[] members, string owner,
        bool eligible) => WithStore<(QueueOperation[]?, bool)>(s =>
    {
        if (s.Controller != controller || members.Length != GroupChannels || members.Any(m => !Token(m.OperationId))
            || members.Select(m => m.OperationId).Distinct(StringComparer.Ordinal).Count() != members.Length)
            return (null, false);
        var current = members.Select(m => s.Operations.GetValueOrDefault(m.OperationId)).ToArray();
        if (current.Any(op => op is not null))
        {
            if (current.Where((op, index) => op is null || op.RequestDigest != members[index].Digest).Any())
                return (null, false);
            return (current.Select(op => op!).ToArray(), false);
        }
        if (s.Operations.Count > MaxOperations - members.Length) return (null, false);
        var accept = eligible && !s.Operations.Values.Any(op => !op.Terminal);
        var records = members.Select(m => new QueueOperation(controller, m.OperationId, m.Digest,
            accept ? Guid.NewGuid().ToString("N") : null, accept ? "accepted" : "conflict", owner,
            NeverDispatched: !accept, Binding: accept ? m.Binding : null)).ToArray();
        foreach (var operation in records) s.Operations.Add(operation.OperationId, operation);
        Save(s);
        return (records, accept);
    });

    internal QueueOperation? Cancel(string controller, string id, string? expectedRun, string owner) =>
        WithStore<QueueOperation?>(s =>
    {
        if (s.Controller != controller || !Token(id)) return null;
        if (!s.Operations.TryGetValue(id, out var old))
        {
            if (expectedRun is not null || s.Operations.Count >= MaxOperations) return null;
            old = new(s.Controller, id, null, null, "cancelled", owner, NeverDispatched: true);
            s.Operations.Add(id, old);
            Save(s);
            return old;
        }
        if (!old.MatchesRun(expectedRun)) return null;
        if (old.Terminal || old.Owner != owner || old.CommandId is not null) return old;
        var next = old with { Status = "cancelled", NeverDispatched = true };
        s.Operations[id] = next;
        Save(s);
        return next;
    });

    internal bool Set(string controller, string id, string owner, Func<QueueOperation, QueueOperation?> change)
        => WithStore(s =>
    {
        if (s.Controller != controller || !s.Operations.TryGetValue(id, out var old)
            || old.Terminal || old.Owner != owner || change(old) is not { } next) return false;
        s.Operations[id] = next;
        Save(s);
        return true;
    });
}
