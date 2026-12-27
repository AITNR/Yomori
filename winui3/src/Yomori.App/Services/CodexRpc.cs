using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;

namespace Yomori.Services;

// Stable numeric diagnostics. Never include RPC payloads or server error text in the log.
internal enum CodexIssue
{
    Account = 101, AccountChanged = 102, Isolation = 103, Logout = 104,
    RequestRefused = 301, Protocol = 302, Interrupted = 303, Timeout = 304, Cancelled = 305,
    Target = 401, Cleanup = 402, LocalTest = 403,
    AuthMethod = 501, AuthMissing = 502, AuthFormat = 503, AuthExpiry = 504, Workspace = 505, Identity = 506,
    Sending = 510, NoResponse = 511, NetworkTimeout = 512, QueryCancelled = 513,
    Unauthorized = 521, Forbidden = 522, RateLimited = 523, Redirect = 524, HttpFailure = 525,
    ResponseBody = 530, ResponseShape = 531, ExplicitDenial = 532,
    EngineModel = 535, EngineEffort = 536, Signaling = 542, VideoEncoding = 543,
    PreviewFrame = 544, BeforeSignal = 545, FirstVideo = 546, VideoIdle = 547,
    CaptureSource = 548, CaptureCopy = 549, InputEvidence = 550,
    InputTarget = 551, InputRetired = 552, InputUnconfirmed = 553, InputRelease = 554, InputNotSent = 555
}

internal sealed class CodexFailure(string message, CodexIssue? issue = null) : Exception(message)
{
    internal CodexIssue? Issue { get; } = issue;
}

internal sealed class CodexRpc : IDisposable
{
    private readonly Process? _process;
    private readonly Stream _input, _output;
    private readonly SemaphoreSlim _writes = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly Channel<JsonElement> _events = Channel.CreateBounded<JsonElement>(32);
    private readonly CancellationTokenSource _stop = new();
    private int _serial, _disposed;
    private const int MaxLine = 1024 * 1024;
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
        // This client is only an identity broker. No model turns or server-initiated requests.
        if (hasId || method.StartsWith("item/", StringComparison.Ordinal) || method.StartsWith("turn/", StringComparison.Ordinal))
            throw new InvalidDataException();
        if (method is not ("account/login/completed" or "error")) return;
        if (!_events.Writer.TryWrite(message.Clone())) throw new InvalidDataException();
    }

    internal ValueTask<JsonElement> NextAsync(CancellationToken ct) => _events.Reader.ReadAsync(ct);

    internal async Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        int id = Interlocked.Increment(ref _serial);
        var waiter = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(id, waiter)) throw new InvalidOperationException();
        try
        {
            await SendAsync(new { id, method, @params = parameters }, deadline.Token).ConfigureAwait(false);
            return await waiter.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        finally { _pending.TryRemove(id, out _); }
    }

    internal Task InitializedAsync(CancellationToken ct) => SendAsync(new { method = "initialized", @params = new { } }, ct);

    private async Task SendAsync(object payload, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        if (bytes.Length > MaxLine) throw new CodexFailure("Codex 消息过大，已停止。");
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _stop.Token.ThrowIfCancellationRequested();
            ct.ThrowIfCancellationRequested();
            await _output.WriteAsync(bytes.AsMemory(), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            await _output.WriteAsync(new byte[] { 10 }.AsMemory(), ct).ConfigureAwait(false);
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
