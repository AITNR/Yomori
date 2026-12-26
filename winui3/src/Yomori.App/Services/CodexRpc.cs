using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;

namespace Yomori.Services;

// Stable numeric diagnostics. Never include RPC payloads or server error text in the log.
internal enum CodexIssue
{
    Account = 101, AccountChanged = 102, Isolation = 103, Logout = 104,
    Catalog = 201, ModelUnavailable = 202, NoVision = 203,
    RequestRefused = 301, Protocol = 302, Interrupted = 303, Timeout = 304, Cancelled = 305,
    Target = 401, Cleanup = 402, LocalTest = 403,
    AuthMethod = 501, AuthMissing = 502, AuthFormat = 503, AuthExpiry = 504, Workspace = 505, Identity = 506,
    Sending = 510, NoResponse = 511, NetworkTimeout = 512, QueryCancelled = 513,
    Unauthorized = 521, Forbidden = 522, RateLimited = 523, Redirect = 524, HttpFailure = 525,
    ResponseBody = 530, ResponseShape = 531, ExplicitDenial = 532, NoAssignment = 533,
    SignalTarget = 534, EngineModel = 535, EngineEffort = 536, EnginesReady = 540,
    EngineChanged = 541, Signaling = 542
}

// Fixed subcodes for SKY-533 only. Never attach the discovery response to an exception.
internal enum AssignmentShape
{
    Empty = 1, NestedAddressKey = 2, OptionsOnly = 3, EngineObject = 4,
    OtherContainer = 5, OtherFields = 6, // 07 reserved for the old truncated scan.
    NestedKnownTarget = 8, MultipleCandidates = 9, NonStringKey = 10
}

// Presence only: never retain property names, paths, values or exact response sizes.
[Flags]
internal enum AssignmentEvidence
{
    None = 0, Options = 1, Engine = 2, EngineHasFields = 4, NestedString = 8,
    KnownTarget = 16, MultipleStrings = 32, NonString = 64,
    BeyondSixLevels = 128, Over256Items = 256, OtherContainer = 512
}

internal sealed class CodexFailure(string message, CodexIssue? issue = null) : Exception(message)
{
    internal CodexIssue? Issue { get; } = issue;
    internal AssignmentShape? MissingAssignment { get; init; }
    internal AssignmentEvidence Evidence { get; init; }

    internal void LogAssignmentShape()
    {
        if (Issue == CodexIssue.NoAssignment && MissingAssignment is { } shape)
        {
            FailureLog.Write("sky.assignment-shape", code: (int)shape, level: FailureLog.Level.Warning);
            FailureLog.Write("sky.assignment-evidence", code: (int)Evidence, level: FailureLog.Level.Warning);
        }
    }
}

internal sealed class CodexRpc : IDisposable
{
    private readonly Process? _process;
    private readonly Stream _input, _output;
    private readonly SemaphoreSlim _writes = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly Channel<JsonElement> _events = Channel.CreateBounded<JsonElement>(32);
    private readonly CancellationTokenSource _stop = new();
    private int _serial, _toolPending, _disposed;
    private const int MaxLine = 12 * 1024 * 1024;
    internal CancellationToken SharingRevoked { private get; set; }
    // Each RPC process hosts at most one ephemeral thread and one authorized turn.
    private readonly TaskCompletionSource<JsonElement> _turnStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal CodexRpc(Process process) : this(process.StandardOutput.BaseStream, process.StandardInput.BaseStream)
    {
        _process = process;
        _ = DrainAsync(process.StandardError.BaseStream);
    }

    internal CodexRpc(Stream fromServer, Stream toServer)
    {
        _input = fromServer;
        _output = toServer;
        _ = Task.Run(ReadAsync);
    }

    private async Task DrainAsync(Stream stream)
    {
        try { await stream.CopyToAsync(Stream.Null, _stop.Token).ConfigureAwait(false); }
        catch
        {
            if (!_stop.IsCancellationRequested) FailureLog.Write("codex.stderr-closed", level: FailureLog.Level.Warning);
            Dispose();
        }
    }

    internal static string? Text(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private async Task ReadAsync()
    {
        try
        {
            var bytes = new byte[16384];
            using var line = new MemoryStream();
            while (true)
            {
                int size = await _input.ReadAsync(bytes.AsMemory(), _stop.Token).ConfigureAwait(false);
                if (size == 0) break;
                for (int start = 0; start < size;)
                {
                    int end = Array.IndexOf(bytes, (byte)'\n', start, size - start);
                    int length = (end < 0 ? size : end) - start;
                    if (line.Length + length > MaxLine) throw new InvalidDataException();
                    line.Write(bytes, start, length);
                    if (end < 0) break;
                    using var doc = JsonDocument.Parse(line.GetBuffer().AsMemory(0, (int)line.Length));
                    Route(doc.RootElement);
                    line.SetLength(0);
                    start = end + 1;
                }
            }
        }
        catch
        {
            if (!_stop.IsCancellationRequested) FailureLog.Write("codex.rpc-invalid-or-interrupted");
        }
        finally { Dispose(); }
    }

    private void Route(JsonElement message)
    {
        var method = Text(message, "method");
        bool hasId = message.TryGetProperty("id", out var id);
        if (method == null)
        {
            if (!hasId || !id.TryGetInt32(out int number)) throw new InvalidDataException();
            if (!_pending.TryRemove(number, out var waiter)) return; // Late reply after cancellation.
            if (message.TryGetProperty("result", out var result) && !message.TryGetProperty("error", out _))
                waiter.TrySetResult(result.Clone());
            else waiter.TrySetException(new CodexFailure("Codex 拒绝了请求，请检查登录、额度和版本。", CodexIssue.RequestRefused));
            return;
        }
        // No approvals or other server requests. Never queue simultaneous tool calls.
        if (hasId && (method != "item/tool/call" || id.ValueKind is not (JsonValueKind.Number or JsonValueKind.String) ||
            Interlocked.Exchange(ref _toolPending, 1) != 0)) throw new InvalidDataException();
        if (!hasId && method == "item/tool/call") throw new InvalidDataException();
        if (method == "turn/started")
        {
            _turnStarted.TrySetResult(message.GetProperty("params").Clone());
            return;
        }
        if (method is "item/started" or "item/completed")
        {
            var kind = Text(message.GetProperty("params").GetProperty("item"), "type");
            if (kind is not ("agentMessage" or "userMessage" or "reasoning" or "dynamicToolCall" or "plan"))
                throw new InvalidDataException();
            if (kind != "agentMessage" || method != "item/completed") return;
        }
        else if (method is not ("item/tool/call" or "turn/completed" or "account/login/completed" or "error" or "model/rerouted")) return;
        if (!_events.Writer.TryWrite(message.Clone())) throw new InvalidDataException();
    }

    internal ValueTask<JsonElement> NextAsync(CancellationToken ct) => _events.Reader.ReadAsync(ct);

    internal async Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken ct, string? startingThread = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        int id = Interlocked.Increment(ref _serial);
        var waiter = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(id, waiter)) throw new InvalidOperationException();
        try
        {
            await SendAsync(new { id, method, @params = parameters }, deadline.Token, frame: method == "turn/start").ConfigureAwait(false);
            return await waiter.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (method == "turn/start" && startingThread != null && !_stop.IsCancellationRequested)
        {
            // The request may have arrived. Drain only its ID, never resume the turn or send another image.
            FailureLog.Write("codex.start-cancelled", code: (int)CodexIssue.Cancelled, level: FailureLog.Level.Info);
            await InterruptStartingAsync(startingThread, waiter.Task).ConfigureAwait(false);
            throw;
        }
        finally { _pending.TryRemove(id, out _); }
    }

    private async Task InterruptStartingAsync(string threadId, Task<JsonElement> reply)
    {
        using var cleanup = new CancellationTokenSource(1500);
        try
        {
            var first = await Task.WhenAny(reply, _turnStarted.Task).WaitAsync(cleanup.Token).ConfigureAwait(false);
            var result = await first.ConfigureAwait(false);
            if (first == _turnStarted.Task && Text(result, "threadId") != threadId) throw new InvalidDataException();
            if (Text(result.GetProperty("turn"), "id") is not { Length: > 0 and <= 256 } turnId || turnId.Any(char.IsControl))
                throw new InvalidDataException();
            await RequestAsync("turn/interrupt", new { threadId, turnId }, cleanup.Token).ConfigureAwait(false);
        }
        catch { FailureLog.Write("codex.interrupt-unconfirmed", level: FailureLog.Level.Warning); }
    }

    internal Task InitializedAsync(CancellationToken ct) => SendAsync(new { method = "initialized", @params = new { } }, ct);
    internal Task ReplyAsync(JsonElement id, object result, CancellationToken ct) => SendAsync(new { id, result }, ct, true);

    // Check capture ownership before the payload and again at the JSONL commit boundary.
    internal Func<Func<ValueTask>, ValueTask>? CommitObservation { private get; set; }

    private async Task SendAsync(object payload, CancellationToken ct, bool tool = false, bool frame = false)
    {
        ct.ThrowIfCancellationRequested();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        if (bytes.Length > MaxLine) throw new CodexFailure("Codex 消息过大，已停止。");
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _stop.Token.ThrowIfCancellationRequested();
            ct.ThrowIfCancellationRequested();
            if (frame || tool) SharingRevoked.ThrowIfCancellationRequested();
            var fence = frame || tool ? CommitObservation : null;
            ValueTask WriteBody() => _output.WriteAsync(bytes.AsMemory(), ct);
            if (fence != null) await fence(WriteBody).ConfigureAwait(false);
            else await WriteBody().ConfigureAwait(false);
            ValueTask CompleteLine()
            {
                ct.ThrowIfCancellationRequested();
                if (frame || tool) SharingRevoked.ThrowIfCancellationRequested();
                if (tool) Interlocked.Exchange(ref _toolPending, 0);
                return _output.WriteAsync(new byte[] { 10 }.AsMemory(), ct);
            }
            if (fence != null) await fence(CompleteLine).ConfigureAwait(false);
            else await CompleteLine().ConfigureAwait(false);
            await _output.FlushAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            if (!ct.IsCancellationRequested) FailureLog.Write("codex.rpc-send");
            Dispose(); // Never retry a partially written JSON line.
            throw;
        }
        finally { _writes.Release(); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        _events.Writer.TryComplete();
        foreach (var pending in _pending.Values) pending.TrySetCanceled();
        try { if (_process is { HasExited: false }) _process.Kill(entireProcessTree: true); }
        catch { FailureLog.Write("codex.stop-process"); }
        try { _output.Dispose(); } catch { FailureLog.Write("codex.close-stdin"); }
        try { _input.Dispose(); } catch { FailureLog.Write("codex.close-stdout"); }
        _process?.Dispose();
    }
}
