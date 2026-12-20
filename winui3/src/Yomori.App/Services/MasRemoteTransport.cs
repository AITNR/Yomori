// -*- coding: utf-8 -*-
// 主控侧跨机 MAS 双向执行流。
//
// 代理 TCP 帧单行上限 1 MB，而 MAS Worker 的 4 字节 JSON 帧允许 32 MiB。
// 这里把裸字节流切成 mas_data 分片，经会话服务端转发；每个方向独立维护
// 4 个在途分片窗口与累计确认，接收侧使用有界队列，严格校验执行 ID 与序号。
// 跨机链路尚未真机验证，默认关闭，由网关显式检查开关后使用。

using System.IO;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Yomori.Models;

namespace Yomori.Services;

internal static class MasRemoteTransport
{
    public const int MinimumRemoteMasExecutor = 3;
    public const int MinimumRemoteMasDownloadExecutor = 3;
    private const string EnvironmentSwitch = "YOMORI_ENABLE_REMOTE_MAS";

    /// <summary>跨机 MAS 执行开关。未设置环境变量时保持关闭。</summary>
    public static bool Enabled { get; set; } =
        string.Equals(Environment.GetEnvironmentVariable(EnvironmentSwitch), "1", StringComparison.Ordinal);

    public static string NewExecutionId() => Guid.NewGuid().ToString("N");

    public static bool IsExecutionId(string? value)
    {
        if (value is not { Length: 32 }) return false;
        foreach (var ch in value)
        {
            if (!char.IsAsciiDigit(ch) && ch is not (>= 'a' and <= 'f')) return false;
        }
        return true;
    }

    public static bool IsDigest(string? value)
    {
        if (value is not { Length: 64 }) return false;
        foreach (var ch in value)
        {
            if (!char.IsAsciiDigit(ch) && ch is not (>= 'a' and <= 'f')) return false;
        }
        return true;
    }

    public static bool IsAccountSid(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 184 || !value.StartsWith("S-1-", StringComparison.Ordinal)) return false;
        try
        {
            var sid = new SecurityIdentifier(value);
            return string.Equals(sid.Value, value, StringComparison.Ordinal);
        }
        catch (ArgumentException)
        {
            FailureLog.Write("agent-mas.invalid-sid", null, null, 0, level: FailureLog.Level.Warning);
            return false;
        }
    }

    public static string BuildRemoteArguments(string package, string module, string runtimeHash, string pluginHash, string executionId)
    {
        if (string.IsNullOrWhiteSpace(package) || package.Length > 91 || package.IndexOfAny([' ', '"', '\r', '\n', '\t']) >= 0)
            throw new InvalidOperationException("MAS 插件包名无效");
        if (string.IsNullOrWhiteSpace(module) || module.Length > 64 || module.IndexOfAny([' ', '"', '\r', '\n', '\t']) >= 0)
            throw new InvalidOperationException("MAS 插件模块无效");
        if (!IsDigest(runtimeHash) || !IsDigest(pluginHash))
            throw new InvalidOperationException("MAS 组件校验值无效");
        if (!IsExecutionId(executionId))
            throw new InvalidOperationException("MAS 执行标识无效");
        return string.Join(' ', "--mas-remote", "--mas-package", package, "--mas-module", module,
            "--mas-runtime", runtimeHash, "--mas-hash", pluginHash, "--mas-execution", executionId);
    }

    /// <summary>构造发往目标代理的任务：剥离本机配置，仅保留远端执行描述参数。</summary>
    public static TaskConfig PrepareRemoteTask(TaskConfig source, string package, string module,
        string runtimeHash, string pluginHash, string executionId)
    {
        var clone = source.Clone();
        clone.MasProfileJson = null;
        clone.ScriptPath = string.Empty;
        clone.UseArgs = true;
        clone.Args = BuildRemoteArguments(package, module, runtimeHash, pluginHash, executionId);
        clone.WaitMode = "DirectProcess";
        return clone;
    }
}

internal sealed class AgentMasDuplexStream : Stream
{
    private const string FaultReason = "stream-fault";
    private readonly Channel<(long Seq, byte[] Data)> _inbound = Channel.CreateBounded<(long Seq, byte[] Data)>(new BoundedChannelOptions(AgentProtocol.MasWindow * 2)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.Wait,
        AllowSynchronousContinuations = false,
    });
    private readonly TaskCompletionSource<int> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _window = new(AgentProtocol.MasWindow, AgentProtocol.MasWindow);
    private readonly SemaphoreSlim _downloadProjectionGate = new(1, 1);
    private readonly SemaphoreSlim _readGate = new(1, 1);
    private readonly object _gate = new();
    private readonly Dictionary<string, AgentMasRemoteDownload> _downloads = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _downloadProjections = new(StringComparer.Ordinal);
    private readonly Func<AgentFrame, CancellationToken, Task<bool>> _sendAsync;
    private readonly Action<AgentMasDuplexStream> _release;
    private long _nextSendSeq;
    private long _ackedSeq;
    private long _nextReceiveSeq;
    private bool _closed;
    private bool _faulted;
    private bool _completed;
    private bool _peerClosed;
    private int _closeSent;
    private int _released;
    private int _disposed;
    private Exception? _error;
    private byte[]? _pending;
    private int _pendingOffset;

    public AgentMasDuplexStream(string generation, string commandId, string executionId, string accountSid,
        Func<AgentFrame, CancellationToken, Task<bool>> sendAsync, Action<AgentMasDuplexStream> release,
        int masExecutor = MasRemoteTransport.MinimumRemoteMasExecutor)
    {
        if (!MasRemoteTransport.IsExecutionId(executionId)) throw new ArgumentException("执行标识无效", nameof(executionId));
        if (!MasRemoteTransport.IsAccountSid(accountSid)) throw new ArgumentException("账户 SID 无效", nameof(accountSid));
        if (masExecutor <= 0) throw new ArgumentException("MAS 执行能力版本无效", nameof(masExecutor));
        Generation = generation;
        CommandId = commandId;
        ExecutionId = executionId;
        AccountSid = accountSid;
        MasExecutor = masExecutor;
        _sendAsync = sendAsync;
        _release = release;
    }

    public string Generation { get; }
    public string CommandId { get; }
    public string ExecutionId { get; }
    public string AccountSid { get; }
    public int MasExecutor { get; }
    internal bool SupportsRemoteDownloads => MasExecutor >= MasRemoteTransport.MinimumRemoteMasDownloadExecutor;

    internal Task<JsonObject> ProjectDownloadAsync(JsonObject snapshot, CancellationToken cancellationToken) =>
        MasRemoteDownloads.ProjectOnStreamAsync(this, snapshot, cancellationToken);

    internal bool TryAddDownload(AgentMasRemoteDownload download)
    {
        lock (_gate)
        {
            if (_closed || _faulted || !SupportsRemoteDownloads) return false;
            return _downloads.TryAdd(download.TransferId, download);
        }
    }

    internal void RemoveDownload(AgentMasRemoteDownload download)
    {
        lock (_gate)
        {
            if (_downloads.TryGetValue(download.TransferId, out var current) &&
                ReferenceEquals(current, download))
                _downloads.Remove(download.TransferId);
        }
    }

    internal async Task<bool> SendDownloadFrameAsync(AgentFrame frame, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_closed) throw new ObjectDisposedException(nameof(AgentMasDuplexStream), "MAS 远端执行流已关闭");
            if (_faulted) ThrowFaultLocked();
            if (!SupportsRemoteDownloads)
                throw new NotSupportedException("目标代理版本过旧，不支持跨机下载结果传输");
        }
        return await _sendAsync(frame, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<string> ReuseOrProjectDownloadAsync(string cacheKey,
        Func<CancellationToken, Task<string>> project, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(cacheKey)) throw new ArgumentException("下载缓存键无效", nameof(cacheKey));
        if (project is null) throw new ArgumentNullException(nameof(project));
        await _downloadProjectionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                if (_closed) throw new ObjectDisposedException(nameof(AgentMasDuplexStream), "MAS 远端执行流已关闭");
                if (_faulted) ThrowFaultLocked();
                if (_downloadProjections.TryGetValue(cacheKey, out var cached)) return cached;
            }
            var projected = await project(cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                if (_closed) throw new ObjectDisposedException(nameof(AgentMasDuplexStream), "MAS 远端执行流已关闭");
                if (_faulted) ThrowFaultLocked();
                _downloadProjections[cacheKey] = projected;
            }
            return projected;
        }
        finally
        {
            _downloadProjectionGate.Release();
        }
    }

    internal bool TryAcceptDownloadAck(MasDownloadAckFrame frame, out string error)
    {
        error = string.Empty;
        AgentMasRemoteDownload? download;
        lock (_gate)
        {
            if (_closed || _faulted)
            {
                error = "MAS 远端执行流已关闭";
                return false;
            }
            if (!_downloads.TryGetValue(frame.TransferId, out download))
            {
                error = "MAS 下载传输不存在或已结束";
                return false;
            }
        }
        return download.TryAcceptAck(frame, out error);
    }

    internal bool TryAcceptDownloadResult(MasDownloadResultFrame frame, out string error)
    {
        error = string.Empty;
        AgentMasRemoteDownload? download;
        lock (_gate)
        {
            if (_closed || _faulted)
            {
                error = "MAS 远端执行流已关闭";
                return false;
            }
            if (!_downloads.TryGetValue(frame.TransferId, out download))
            {
                error = "MAS 下载传输不存在或已结束";
                return false;
            }
        }
        return download.TryAcceptResult(frame, out error);
    }

    private void CancelDownloads(string reason, bool notifyPeer)
    {
        List<AgentMasRemoteDownload> active;
        lock (_gate)
        {
            _downloadProjections.Clear();
            if (_downloads.Count == 0) return;
            active = new List<AgentMasRemoteDownload>(_downloads.Values);
            _downloads.Clear();
        }
        foreach (var download in active)
        {
            try { download.CancelFromServer(reason, notifyPeer); }
            catch (Exception error) { FailureLog.Write("agent-mas.download-release", error, CommandId, 0); }
        }
    }

    public Task<int> WaitReadyAsync(CancellationToken cancellationToken) => _ready.Task.WaitAsync(cancellationToken);

    public bool TryAcceptData(MasDataFrame frame, out string error)
    {
        error = string.Empty;
        if (!string.Equals(frame.ExecutionId, ExecutionId, StringComparison.Ordinal))
        {
            error = "MAS 数据帧执行标识不匹配";
            return false;
        }
        if (frame.Data.Length == 0 || frame.Data.Length > (AgentProtocol.MasChunkBytes + 2) / 3 * 4 + 4)
        {
            error = "MAS 数据帧长度无效";
            Fault(new InvalidDataException(error));
            return false;
        }
        byte[] data;
        try { data = Convert.FromBase64String(frame.Data); }
        catch (FormatException)
        {
            FailureLog.Write("agent-mas.data-base64", null, CommandId, 0);
            error = "MAS 数据帧不是合法 base64";
            Fault(new InvalidDataException(error));
            return false;
        }
        if (data.Length == 0 || data.Length > AgentProtocol.MasChunkBytes)
        {
            error = "MAS 数据分片超过上限";
            Fault(new InvalidDataException(error));
            return false;
        }

        bool full = false;
        bool sequenceInvalid = false;
        lock (_gate)
        {
            if (_closed || _faulted)
            {
                error = "MAS 执行流已关闭";
                return false;
            }
            if (frame.Seq <= 0 || frame.Seq != _nextReceiveSeq + 1)
            {
                error = $"MAS 数据序号不连续：期望 {_nextReceiveSeq + 1}，收到 {frame.Seq}";
                sequenceInvalid = true;
            }
            else if (!_inbound.Writer.TryWrite((frame.Seq, data)))
            {
                full = true;
            }
            else
            {
                _nextReceiveSeq = frame.Seq;
            }
        }
        if (sequenceInvalid)
        {
            Fault(new InvalidDataException(error), notifyPeer: true);
            return false;
        }
        if (full)
        {
            error = "MAS 入站队列已满";
            Fault(new IOException(error));
            return false;
        }
        return true;
    }

    public bool TryAcceptAck(MasAckFrame frame, out string error)
    {
        error = string.Empty;
        if (!string.Equals(frame.ExecutionId, ExecutionId, StringComparison.Ordinal))
        {
            error = "MAS 确认帧执行标识不匹配";
            return false;
        }
        bool invalid = false;
        lock (_gate)
        {
            if (_closed || _faulted)
            {
                error = "MAS 执行流已关闭";
                return false;
            }
            if (frame.Seq <= _ackedSeq || frame.Seq > _nextSendSeq)
            {
                error = $"MAS 确认序号无效：已确认 {_ackedSeq}，已发送 {_nextSendSeq}，收到 {frame.Seq}";
                invalid = true;
            }
            else
            {
                var newly = (int)(frame.Seq - _ackedSeq);
                _ackedSeq = frame.Seq;
                _window.Release(newly);
            }
        }
        if (invalid)
        {
            Fault(new InvalidDataException(error), notifyPeer: true);
            return false;
        }
        return true;
    }

    public void AcceptReady(int pid)
    {
        if (pid <= 0)
        {
            Fault(new InvalidDataException("MAS Worker 进程标识无效"));
            return;
        }
        lock (_gate)
        {
            if (_closed || _faulted) return;
        }
        _ready.TrySetResult(pid);
    }

    /// <summary>宿主正常结束后标记完成，释放流但不发送关闭帧终止目标端 Worker。</summary>
    public void MarkCompleted()
    {
        lock (_gate)
        {
            if (_closed || _faulted) return;
            _completed = true;
            _closed = true;
        }
        _inbound.Writer.TryComplete();
        CancelDownloads("stream-completed", notifyPeer: true);
        ReleaseOnce();
    }

    public void OnPeerClosed(string reason)
    {
        lock (_gate)
        {
            if (_closed || _faulted) return;
            _closed = true;
            _peerClosed = true;
        }
        _inbound.Writer.TryComplete();
        CancelDownloads("peer-closed", notifyPeer: false);
        if (!_ready.Task.IsCompleted)
            _ready.TrySetException(new IOException(string.IsNullOrWhiteSpace(reason)
                ? "MAS 远端执行已关闭" : $"MAS 远端执行已关闭：{reason}"));
        ReleaseOnce();
    }

    public void CancelFromServer(string reason, bool notifyPeer)
    {
        var error = new IOException(string.IsNullOrWhiteSpace(reason) ? "MAS 远端执行已取消" : $"MAS 远端执行已取消：{reason}");
        lock (_gate)
        {
            if (_closed || _faulted) return;
            _faulted = true;
            _error = error;
        }
        _inbound.Writer.TryComplete(error);
        CancelDownloads(reason, notifyPeer: false);
        _ready.TrySetException(error);
        ReleaseOnce();
        if (notifyPeer) SendClosedBestEffort(reason);
    }

    public void Fault(Exception error) => Fault(error, notifyPeer: true);

    private void Fault(Exception error, bool notifyPeer)
    {
        bool faulted = false;
        lock (_gate)
        {
            if (_closed || _faulted) return;
            FaultLocked(error, notifyPeer);
            faulted = true;
        }
        if (faulted) CancelDownloads(FaultReason, notifyPeer: false);
    }

    private void FaultLocked(Exception error, bool notifyPeer)
    {
        _faulted = true;
        _error = error;
        _inbound.Writer.TryComplete(error);
        _ready.TrySetException(error);
        ReleaseOnce();
        if (notifyPeer) SendClosedBestEffort(FaultReason);
    }

    private void ReleaseOnce()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0) return;
        try { _release(this); }
        catch (Exception error) { FailureLog.Write("agent-mas.stream-release", error, CommandId, 0); }
    }

    private void SendClosedBestEffort(string reason)
    {
        if (Interlocked.Exchange(ref _closeSent, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _sendAsync(new MasClosedFrame { Id = CommandId, ExecutionId = ExecutionId, Reason = reason }, cts.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception error)
            {
                FailureLog.Write("agent-mas.send-closed", error, CommandId, 0, level: FailureLog.Level.Info);
            }
        });
    }

    private async Task SendAckAsync(long seq)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        bool sent;
        try
        {
            sent = await _sendAsync(new MasAckFrame
            {
                Id = CommandId, ExecutionId = ExecutionId, Seq = seq,
            }, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            FailureLog.Write("agent-mas.send-ack", error, CommandId, 0);
            var failure = new IOException("MAS 数据确认发送失败", error);
            Fault(failure, notifyPeer: false);
            throw failure;
        }
        if (!sent)
        {
            var failure = new IOException("MAS 数据确认发送失败：代理会话已变更或未连接");
            Fault(failure, notifyPeer: false);
            throw failure;
        }
    }

    private void ThrowIfUnavailable()
    {
        lock (_gate)
        {
            if (_closed) throw new ObjectDisposedException(nameof(AgentMasDuplexStream), "MAS 远端执行流已关闭");
            if (_faulted) ThrowFaultLocked();
        }
    }

    private void ThrowIfFaulted()
    {
        lock (_gate)
        {
            if (_faulted) ThrowFaultLocked();
        }
    }

    private void ThrowFaultLocked()
    {
        if (_error is not null) ExceptionDispatchInfo.Capture(_error).Throw();
        throw new IOException("MAS 远端执行流已失败");
    }

    private async Task WriteCoreAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfUnavailable();
            await _window.WaitAsync(cancellationToken).ConfigureAwait(false);
            long seq;
            lock (_gate)
            {
                if (_closed || _faulted)
                {
                    _window.Release();
                    ThrowIfUnavailable();
                    throw new IOException("MAS 远端执行流已关闭");
                }
                if (_nextSendSeq == long.MaxValue) throw new InvalidOperationException("MAS 发送序号已耗尽");
                seq = ++_nextSendSeq;
            }

            var count = Math.Min(AgentProtocol.MasChunkBytes, buffer.Length - offset);
            var chunk = Convert.ToBase64String(buffer.Span.Slice(offset, count));
            var frame = new MasDataFrame { Id = CommandId, ExecutionId = ExecutionId, Seq = seq, Data = chunk };
            bool sent;
            try
            {
                sent = await _sendAsync(frame, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                FailureLog.Write("agent-mas.send-data", error, CommandId, 0);
                Fault(error is OperationCanceledException ? error : new IOException("MAS 数据帧发送失败", error), notifyPeer: false);
                throw;
            }
            if (!sent)
            {
                var error = new IOException("MAS 数据帧发送失败：代理会话已变更或未连接");
                Fault(error, notifyPeer: false);
                throw error;
            }
            offset += count;
        }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.Length == 0) return;
        await WriteCoreAsync(buffer, cancellationToken).ConfigureAwait(false);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteCoreAsync(buffer.AsMemory(offset, count), cancellationToken);

    public override void Write(byte[] buffer, int offset, int count) =>
        WriteCoreAsync(buffer.AsMemory(offset, count), CancellationToken.None).GetAwaiter().GetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.Length == 0) return 0;
        await _readGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_pending is not null && _pendingOffset < _pending.Length)
                {
                    var pendingCopied = Math.Min(_pending.Length - _pendingOffset, buffer.Length);
                    new ReadOnlyMemory<byte>(_pending, _pendingOffset, pendingCopied).CopyTo(buffer);
                    _pendingOffset += pendingCopied;
                    if (_pendingOffset >= _pending.Length)
                    {
                        _pending = null;
                        _pendingOffset = 0;
                    }
                    return pendingCopied;
                }
                _pending = null;
                _pendingOffset = 0;

                (long Seq, byte[] Data) item;
                try
                {
                    if (!await _inbound.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        ThrowIfFaulted();
                        return 0;
                    }
                    if (!_inbound.Reader.TryRead(out item)) continue;
                }
                catch (ChannelClosedException error)
                {
                    FailureLog.Write("agent-mas.read-closed", error, CommandId, 0, level: FailureLog.Level.Info);
                    ThrowIfFaulted();
                    return 0;
                }

                var chunk = item.Data;
                if (chunk.Length == 0) continue;
                var copied = Math.Min(chunk.Length, buffer.Length);
                chunk.AsMemory(0, copied).CopyTo(buffer);
                if (copied < chunk.Length)
                {
                    _pending = chunk;
                    _pendingOffset = copied;
                }
                await SendAckAsync(item.Seq).ConfigureAwait(false);
                return copied;
            }
        }
        finally
        {
            _readGate.Release();
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public override void Flush() { }
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            bool notifyPeer;
            bool completed;
            lock (_gate)
            {
                completed = _completed;
                notifyPeer = !_completed && !_peerClosed && !_closed && !_faulted;
                _closed = true;
                if (!completed)
                {
                    _faulted = true;
                    _error ??= new ObjectDisposedException(nameof(AgentMasDuplexStream), "MAS 远端执行流已释放");
                }
            }
            var error = new ObjectDisposedException(nameof(AgentMasDuplexStream), "MAS 远端执行流已释放");
            _inbound.Writer.TryComplete(completed ? null : error);
            if (!completed) _ready.TrySetException(error);
            CancelDownloads("stream-disposed", notifyPeer: false);
            ReleaseOnce();
            if (notifyPeer) SendClosedBestEffort("disposed");
        }
        base.Dispose(disposing);
    }
}
