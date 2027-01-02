using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Yomori.Services;

/// <summary>本机 window_pipe_v1 读者。调用方核对来源，并在结束时另行请求 Host 关闭流。</summary>
internal sealed class WorkspaceFrameReader : IDisposable
{
    private const string PipePrefix = "YomoriFrames_";
    private const string ResourcePrefix = @"Local\YomoriRead_";
    private const int MaxFrameAgeMs = 5000;
    private readonly NamedPipeClientStream _pipe;
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationToken _stopped;
    private readonly string[] _resources = new string[2];
    private readonly byte[] _command = new byte[1];
    private readonly byte[] _ticket = new byte[25];
    private int _busy, _disposed;
    private long _version, _sequence;

    internal string Stream { get; }
    internal string ChannelId { get; }
    internal string SessionGeneration { get; }
    internal int Width { get; }
    internal int Height { get; }
    internal long AdapterLuid { get; }

    // 默认 ToString 不应输出共享资源名或票据。
    internal readonly struct Frame
    {
        internal string ResourceName { get; }
        internal int Slot { get; }
        internal long Version { get; }
        internal long Sequence { get; }
        internal long CapturedAtMs { get; }
        internal int Width { get; }
        internal int Height { get; }
        internal long AdapterLuid { get; }

        internal Frame(WorkspaceFrameReader reader, int slot, long version, long sequence, long capturedAtMs)
        {
            ResourceName = reader._resources[slot];
            Slot = slot;
            Version = version;
            Sequence = sequence;
            CapturedAtMs = capturedAtMs;
            Width = reader.Width;
            Height = reader.Height;
            AdapterLuid = reader.AdapterLuid;
        }
    }

    private WorkspaceFrameReader(string pipe, string stream, string channel, string generation,
        int width, int height, long adapterLuid)
    {
        _pipe = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification);
        _stopped = _stop.Token;
        Stream = stream;
        ChannelId = channel;
        SessionGeneration = generation;
        Width = width;
        Height = height;
        AdapterLuid = adapterLuid;
    }

    /// <summary>仅接受本机 Host 首次开流返回的 ready 对象。握手后不保留状态对象或证明。</summary>
    internal static Task<WorkspaceFrameReader> ConnectAsync(JsonElement status, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        JsonElement Field(string name) => status.ValueKind == JsonValueKind.Object && status.TryGetProperty(name, out var value)
            ? value : throw new InvalidDataException("Missing video status field.");
        string Text(string name) => Field(name) is { ValueKind: JsonValueKind.String } value &&
            value.GetString() is string text && !string.IsNullOrWhiteSpace(text)
            ? text : throw new InvalidDataException("Invalid video status string.");
        int Number(string name) => Field(name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out int n)
            ? n : throw new InvalidDataException("Invalid video status number.");
        long DecimalText(string name) => long.TryParse(Text(name), NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out long n) ? n : throw new InvalidDataException("Invalid video identifier.");

        if (Text("phase") != "ready" || Text("protocol") != LocalFramePipe.Protocol || Text("format") != "d3d11" ||
            Field("forInput").ValueKind != JsonValueKind.False || Field("connected").ValueKind != JsonValueKind.False)
            throw new InvalidDataException("Expected a ready read-only video stream.");
        string pipe = Text("pipe"), stream = Text("stream"), secret = Text("secret");
        int pid = Number("serverPid"), width = Number("width"), height = Number("height");
        long started = DecimalText("serverStarted"), adapter = DecimalText("adapterLuid");
        if (!pipe.StartsWith(PipePrefix, StringComparison.Ordinal) || !Suffix(pipe.AsSpan(PipePrefix.Length)) ||
            !Suffix(stream) || pid <= 0 || started <= 0 || adapter == 0 || !DirectFrameLayout.SupportsSize(width, height) ||
            secret.Length != 64 || !secret.All(char.IsAsciiHexDigitUpper))
            throw new InvalidDataException("Invalid video endpoint or layout.");

        var reader = new WorkspaceFrameReader(pipe, stream, Text("channelId"), Text("sessionGeneration"), width, height, adapter);
        return reader.HandshakeAsync(pid, started, Convert.FromHexString(secret), cancellationToken);
    }

    private static bool Suffix(ReadOnlySpan<char> value) => value.Length == 32 &&
        !value.ContainsAnyExcept("0123456789abcdef");

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerSessionId(SafePipeHandle pipe, out uint session);

    private void VerifyServer(int pid, long started)
    {
        using var self = Process.GetCurrentProcess();
        if (!GetNamedPipeServerProcessId(_pipe.SafePipeHandle, out uint actual) || actual != pid ||
            !GetNamedPipeServerSessionId(_pipe.SafePipeHandle, out uint session) || session != self.SessionId ||
            LocalFramePipe.VerifyPeer(pid) != started)
            throw new UnauthorizedAccessException("Video server identity mismatch.");
    }

    private async Task<WorkspaceFrameReader> HandshakeAsync(int pid, long started, byte[] proof, CancellationToken cancellationToken)
    {
        using var io = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        io.CancelAfter(5000);
        try
        {
            try
            {
                await _pipe.ConnectAsync(io.Token).ConfigureAwait(false);
                VerifyServer(pid, started);
                await _pipe.WriteAsync(proof, io.Token).ConfigureAwait(false);
            }
            finally { CryptographicOperations.ZeroMemory(proof); }

            var names = new byte[64];
            await _pipe.ReadExactlyAsync(names, io.Token).ConfigureAwait(false);
            string first = Encoding.ASCII.GetString(names, 0, 32), second = Encoding.ASCII.GetString(names, 32, 32);
            if (!Suffix(first) || !Suffix(second) || first == second)
                throw new InvalidDataException("Invalid video slot names.");
            _resources[0] = ResourcePrefix + first;
            _resources[1] = ResourcePrefix + second;
            io.Token.ThrowIfCancellationRequested();
            return this;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.frame-reader.handshake-timeout.9b27c6e8", handledRoute: true);
            Dispose();
            throw new TimeoutException("Video handshake timed out.");
        }
        catch
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.frame-reader.handshake.8873eff7", handledRoute: true);
            Dispose();
            throw;
        }
    }

    private static int Remaining(long capturedAtMs)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (capturedAtMs <= 0 || capturedAtMs > now || now - capturedAtMs >= MaxFrameAgeMs)
            throw new InvalidDataException("Invalid video frame time.");
        return MaxFrameAgeMs - (int)(now - capturedAtMs);
    }

    /// <summary>
    /// 仅允许一次在途借用。回调只读打开纹理，取得互斥键 1，完成复制、提交并释放到键 0 后才能返回。
    /// 回调应响应取消，不得保留借用指针。仅本方法成功完成后才可发布结果。失败时断开，不重放票据。
    /// </summary>
    internal async Task ReadAsync(Func<Frame, CancellationToken, ValueTask> consume, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(consume);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _busy, 1) != 0)
            throw new InvalidOperationException("A video frame is already in flight.");

        using var io = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopped);
        try
        {
            io.CancelAfter(6000);
            _command[0] = 1;
            await _pipe.WriteAsync(_command, io.Token).ConfigureAwait(false);
            await _pipe.ReadExactlyAsync(_ticket, io.Token).ConfigureAwait(false);
            int slot = _ticket[0];
            long version = BinaryPrimitives.ReadInt64LittleEndian(_ticket.AsSpan(1));
            long sequence = BinaryPrimitives.ReadInt64LittleEndian(_ticket.AsSpan(9));
            long captured = BinaryPrimitives.ReadInt64LittleEndian(_ticket.AsSpan(17));
            if (slot > 1 || version <= _version || sequence <= _sequence)
                throw new InvalidDataException("Invalid video frame slot or order.");
            io.CancelAfter(Remaining(captured));
            io.Token.ThrowIfCancellationRequested();
            await consume(new Frame(this, slot, version, sequence, captured), io.Token).ConfigureAwait(false);
            io.Token.ThrowIfCancellationRequested();
            Remaining(captured);
            await _pipe.WriteAsync(_ticket, io.Token).ConfigureAwait(false);
            await _pipe.ReadExactlyAsync(_command, io.Token).ConfigureAwait(false);
            if (_command[0] != 1) throw new InvalidDataException("Invalid video return acknowledgement.");
            io.Token.ThrowIfCancellationRequested();
            Remaining(captured);
            _version = version;
            _sequence = sequence;
        }
        catch (OperationCanceledException) when (io.IsCancellationRequested &&
            !cancellationToken.IsCancellationRequested && !_stopped.IsCancellationRequested)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.frame-reader.read-timeout.d695c49f", handledRoute: true);
            Dispose();
            throw new TimeoutException("Video frame timed out.");
        }
        catch
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.frame-reader.read.9b188213", handledRoute: true);
            Dispose();
            throw;
        }
        finally { Volatile.Write(ref _busy, 0); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _stop.Cancel(); }
        finally
        {
            _pipe.Dispose();
            _stop.Dispose();
        }
    }
}
