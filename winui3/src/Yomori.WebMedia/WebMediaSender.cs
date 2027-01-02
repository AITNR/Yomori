using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Yomori.WebMedia;

// One worker and one pair of anonymous pipes per observation. No addresses, SDP
// or frames in arguments, environment, files or logs. Only one operation in flight.
public sealed class WebMediaSender(Guid observationId, IPAddress local, IPAddress peer) : IWebMediaSender
{
    private const int MaxSdp = 32768;
    private const uint MarkerReceiptMagic = 0x31524D59; // YMR1
    private readonly CancellationTokenSource _lost = new();
    private readonly object _gate = new();
    private long _lastMarkerWrittenAt;
    private Process? _worker;
    private CancellationTokenRegistration _lease;
    private Task<bool>? _release;
    private enum Phase { New, Offered, AwaitingPort, Ready }
    // Private worker pipe. Unflagged lengths and the ready receipt retain the host-only format.
    private const uint MaskedAnswer = 0x80000000, ConfirmPort = 0x40000000, Prepared = 2, Ready = 1;
    private Phase _phase;
    private int _busy;
    public CancellationToken Lost => _lost.Token;
    public long LastMarkerWrittenAt => Volatile.Read(ref _lastMarkerWrittenAt);
    private Stream Input => _worker!.StandardInput.BaseStream;
    private Stream Output => _worker!.StandardOutput.BaseStream;

    private static bool Private(IPAddress ip) => ip.GetAddressBytes() is
        [10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _];

    public static bool IsAvailable
    {
        get
        {
            try { using var verified = OpenWorker(); return true; }
            catch (Exception) { return false; }
        }
    }

    private static FileStream OpenWorker()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Yomori.WebMedia.Pion.exe");
        using var hash = typeof(WebMediaSender).Assembly.GetManifestResourceStream("Yomori.WebMedia.Pion.sha256")
            ?? throw new InvalidOperationException();
        using var reader = new StreamReader(hash);
        // Hold the read lock through process creation. Default builds have no embedded hash.
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (Convert.ToHexString(SHA256.HashData(file)) != reader.ReadToEnd().Trim()) throw new InvalidDataException();
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    private void Start()
    {
        using var file = OpenWorker();
        lock (_gate)
        {
            Lost.ThrowIfCancellationRequested();
            var start = new ProcessStartInfo(file.Name)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppContext.BaseDirectory,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            start.Environment.Clear();
            start.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            _worker = Process.Start(start) ?? throw new InvalidOperationException();
            _worker.Exited += (_, _) => _ = _lost.CancelAsync();
            _worker.EnableRaisingEvents = true;
        }
    }

    private void Stop()
    {
        _ = _lost.CancelAsync();
        lock (_gate)
        {
            // Killing the per-lease worker also drops any blocked pipe write and
            // discards unsent packet buffers. Never queue a stop behind a frame.
            try { if (_worker is { HasExited: false }) _worker.Kill(); }
            catch (Exception) { /* ReleaseAsync independently verifies process exit. */ }
        }
    }

    private static void SignalExit(object? state) => ((WebMediaSender)state!).Stop();

    private async Task<T> RunAsync<T>(Phase phase, int seconds, CancellationToken stopped, Func<Task<T>> run)
    {
        if (Interlocked.Exchange(ref _busy, 1) != 0) { Stop(); return default!; }
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stopped);
            limit.CancelAfter(TimeSpan.FromSeconds(seconds));
            using var stop = limit.Token.UnsafeRegister(SignalExit, this);
            if (_phase != phase || Lost.IsCancellationRequested) throw new InvalidOperationException();
            var result = await run().ConfigureAwait(false);
            limit.Token.ThrowIfCancellationRequested();
            Lost.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception) { Stop(); return default!; }
        finally { Volatile.Write(ref _busy, 0); }
    }

    public Task<string?> CreateOfferAsync(CancellationToken stopped) => RunAsync<string?>(Phase.New, 8, stopped, async () =>
    {
        if (observationId == Guid.Empty || !Private(local) || !Private(peer)) throw new InvalidOperationException();
        _lease = stopped.UnsafeRegister(SignalExit, this);
        Start();
        byte[] addresses = [.. local.GetAddressBytes(), .. peer.GetAddressBytes()];
        await Input.WriteAsync(addresses, Lost).ConfigureAwait(false);
        uint length = await ReadReceiptAsync().ConfigureAwait(false);
        if (length is 0 or > MaxSdp) throw new InvalidDataException();
        byte[] data = new byte[length];
        await Output.ReadExactlyAsync(data, Lost).ConfigureAwait(false);
        _phase = Phase.Offered;
        return Encoding.ASCII.GetString(data);
    });

    public Task<bool> AcceptAnswerAsync(string answerSdp, CancellationToken stopped) =>
        AnswerAsync(answerSdp, false, stopped);

    public Task<bool> PrepareMaskedAnswerAsync(string answerSdp, CancellationToken stopped) =>
        AnswerAsync(answerSdp, true, stopped);

    private Task<bool> AnswerAsync(string answerSdp, bool masked, CancellationToken stopped) => RunAsync(Phase.Offered, 9, stopped, async () =>
    {
        if (answerSdp is not { Length: > 0 and <= MaxSdp } || answerSdp.Any(c => c > 127)) throw new InvalidDataException();
        byte[] data = new byte[4 + answerSdp.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(data, (uint)answerSdp.Length | (masked ? MaskedAnswer : 0));
        Encoding.ASCII.GetBytes(answerSdp, data.AsSpan(4));
        try { await Input.WriteAsync(data, Lost).ConfigureAwait(false); }
        finally { CryptographicOperations.ZeroMemory(data); }
        if (await ReadReceiptAsync().ConfigureAwait(false) != (masked ? Prepared : Ready)) throw new InvalidDataException();
        _phase = masked ? Phase.AwaitingPort : Phase.Ready;
        return true;
    });

    public Task<bool> ConfirmMaskedPortAsync(int port, CancellationToken stopped) => RunAsync(Phase.AwaitingPort, 2, stopped, async () =>
    {
        if (port is < 1 or > ushort.MaxValue) throw new InvalidDataException();
        byte[] data = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(data, ConfirmPort | (uint)port);
        await Input.WriteAsync(data, Lost).ConfigureAwait(false);
        if (await ReadReceiptAsync().ConfigureAwait(false) != Ready) throw new InvalidDataException();
        _phase = Phase.Ready;
        return true;
    });

    public ValueTask<uint?> SendH264Async(ReadOnlyMemory<byte> annexB, long captureTimestampUs,
        bool keyFrame, CancellationToken stopped) => new(SendH264CoreAsync(annexB, captureTimestampUs, keyFrame, stopped));

    private async Task<uint?> SendH264CoreAsync(ReadOnlyMemory<byte> annexB, long captureTimestampUs,
        bool keyFrame, CancellationToken stopped)
    {
        Interlocked.Exchange(ref _lastMarkerWrittenAt, 0);
        MarkerReceipt? receipt = await RunAsync<MarkerReceipt?>(Phase.Ready, 1, stopped, async () =>
        {
            if (annexB.Length is 0 or > 4194304 || captureTimestampUs < 0) throw new InvalidDataException();
            long startedAt = Stopwatch.GetTimestamp();
            byte[] header = new byte[13];
            BinaryPrimitives.WriteInt32LittleEndian(header, annexB.Length);
            BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(4), captureTimestampUs);
            header[12] = keyFrame ? (byte)1 : (byte)0;
            await Input.WriteAsync(header, Lost).ConfigureAwait(false);
            await Input.WriteAsync(annexB, Lost).ConfigureAwait(false);
            var result = await ReadMarkerReceiptAsync().ConfigureAwait(false);
            long receivedAt = Stopwatch.GetTimestamp();
            if (result.WrittenAt < startedAt || result.WrittenAt > receivedAt) throw new InvalidDataException();
            return result;
        }).ConfigureAwait(false);
        if (receipt is not { } marker) return null;
        Volatile.Write(ref _lastMarkerWrittenAt, marker.WrittenAt);
        return marker.Timestamp;
    }

    private async ValueTask<uint> ReadReceiptAsync()
    {
        byte[] reply = new byte[4];
        await Output.ReadExactlyAsync(reply, Lost).ConfigureAwait(false);
        return BinaryPrimitives.ReadUInt32LittleEndian(reply);
    }

    private async ValueTask<MarkerReceipt> ReadMarkerReceiptAsync()
    {
        byte[] reply = new byte[16];
        await Output.ReadExactlyAsync(reply, Lost).ConfigureAwait(false);
        if (BinaryPrimitives.ReadUInt32LittleEndian(reply) != MarkerReceiptMagic)
            throw new InvalidDataException();
        long writtenAt = BinaryPrimitives.ReadInt64LittleEndian(reply.AsSpan(8));
        if (writtenAt <= 0) throw new InvalidDataException();
        return new(BinaryPrimitives.ReadUInt32LittleEndian(reply.AsSpan(4)), writtenAt);
    }

    private readonly record struct MarkerReceipt(uint Timestamp, long WrittenAt);

    public Task<bool> ReleaseAsync()
    {
        Stop();
        lock (_gate) return _release ??= ConfirmExitAsync();
    }

    private async Task<bool> ConfirmExitAsync()
    {
        await _lease.DisposeAsync().ConfigureAwait(false);
        if (_worker is null) return true;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _worker.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            _worker.StandardInput.Dispose();
            _worker.StandardOutput.Dispose();
            _worker.StandardError.Dispose();
            return _worker.HasExited;
        }
        catch (Exception) { return false; }
        finally { _worker.Dispose(); }
    }
}
