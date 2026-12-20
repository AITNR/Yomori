// -*- coding: utf-8 -*-
// 跨机 MAS 下载结果投影。
//
// 控制器已经通过 MasDownloadService 完成下载后，只把快照中的普通文件投影到目标账户
// 可读的固定下载目录。传输绑定命令、执行、账户 SID 与独立传输 ID，使用有界分片窗口、
// 目标落盘后累计确认、长度与摘要校验；目标端只接受安全文件名，临时文件校验通过后
// 原子改名。断连、取消或协议错误会中止传输并由目标端清理临时文件。

using System;
using System.Buffers;
using System.Globalization;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Yomori.Services;

internal static class MasRemoteDownloads
{
    internal const long MaxFileBytes = 4L * 1024 * 1024 * 1024;
    internal static readonly TimeSpan DefaultProgressTimeout = TimeSpan.FromMinutes(2);
    private const int MaxNameLength = 96;
    private const int MaxTargetPathLength = 1024;

    internal static async Task<JsonObject> ProjectAsync(Stream duplex, JsonObject snapshot,
        CancellationToken cancellationToken)
    {
        if (duplex is null) throw new ArgumentNullException(nameof(duplex));
        if (snapshot is null) throw new ArgumentNullException(nameof(snapshot));

        var result = (JsonObject)snapshot.DeepClone();
        if (!IsSucceeded(result))
            return result;

        if (duplex is not AgentMasDuplexStream stream)
            throw new NotSupportedException("跨机 MAS 下载结果只能通过受控代理执行流传输。");
        return await ProjectOnStreamAsync(stream, result, cancellationToken).ConfigureAwait(false);
    }

    internal static Task<JsonObject> ProjectOnStreamAsync(AgentMasDuplexStream stream, JsonObject snapshot,
        CancellationToken cancellationToken) =>
        ProjectOnStreamAsync(stream, snapshot, cancellationToken, null);

    internal static async Task<JsonObject> ProjectOnStreamAsync(AgentMasDuplexStream stream, JsonObject snapshot,
        CancellationToken cancellationToken, TimeSpan? progressTimeout)
    {
        if (stream is null) throw new ArgumentNullException(nameof(stream));
        if (snapshot is null) throw new ArgumentNullException(nameof(snapshot));
        if (progressTimeout is { } requestedTimeout && requestedTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(progressTimeout));
        var effectiveProgressTimeout = progressTimeout ?? DefaultProgressTimeout;

        var result = (JsonObject)snapshot.DeepClone();
        if (!IsSucceeded(result))
            return result;

        if (!stream.SupportsRemoteDownloads)
            throw new NotSupportedException("目标代理版本过旧，不支持跨机下载结果传输；请更新并重新部署代理后重连。");
        if (result["writer_unconfirmed"] is JsonValue unconfirmedNode &&
            unconfirmedNode.TryGetValue<bool>(out var unconfirmed) && unconfirmed)
            throw new InvalidOperationException("执行器下载未确认停写，无法投影到目标电脑。");

        if (result["path"] is not JsonValue pathNode ||
            !pathNode.TryGetValue<string>(out var sourcePath) ||
            string.IsNullOrWhiteSpace(sourcePath) || sourcePath.Length > 4096 ||
            sourcePath.IndexOfAny(Path.GetInvalidPathChars()) >= 0 ||
            !Path.IsPathFullyQualified(sourcePath))
            throw new InvalidDataException("MAS 下载结果路径无效。");

        var fullPath = Path.GetFullPath(sourcePath);
        var name = Path.GetFileName(fullPath);
        if (!IsSafeFileName(name))
            throw new InvalidDataException("MAS 下载结果文件名不能安全投影到目标电脑。");

        var info = new FileInfo(fullPath);
        if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("MAS 下载结果文件不存在或不是普通文件。");
        var length = info.Length;
        if (length <= 0 || length > MaxFileBytes)
            throw new InvalidDataException("MAS 下载结果文件大小超出限制。");

        var generation = result["generation"] is JsonValue generationNode &&
                         generationNode.TryGetValue<string>(out var generationText) &&
                         !string.IsNullOrWhiteSpace(generationText)
            ? generationText
            : null;
        string targetPath;
        if (generation is not null)
        {
            var cacheKey = string.Concat(generation, "\0", fullPath, "\0",
                length.ToString(CultureInfo.InvariantCulture));
            targetPath = await stream.ReuseOrProjectDownloadAsync(cacheKey,
                token => ProjectFileAsync(stream, fullPath, name, length, effectiveProgressTimeout, token),
                cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            targetPath = await ProjectFileAsync(stream, fullPath, name, length, effectiveProgressTimeout,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        result["path"] = targetPath;
        return result;
    }

    private static async Task<string> ProjectFileAsync(AgentMasDuplexStream stream, string fullPath, string name,
        long length, TimeSpan progressTimeout, CancellationToken cancellationToken)
    {
        await using var source = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            AgentProtocol.MasChunkBytes, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (source.Length != length || source.Length <= 0 || source.Length > MaxFileBytes)
            throw new InvalidDataException("MAS 下载结果文件在传输前发生变化。");
        var hash = await HashAsync(source, cancellationToken).ConfigureAwait(false);
        if (source.Length != length)
            throw new InvalidDataException("MAS 下载结果文件在传输前发生变化。");
        source.Position = 0;

        var transferId = Guid.NewGuid().ToString("N");
        var download = new AgentMasRemoteDownload(stream, transferId, name, hash, length, progressTimeout);
        if (!stream.TryAddDownload(download))
            throw new IOException("MAS 远端下载传输已关闭或目标代理版本不支持。");
        try
        {
            return await download.ProjectAsync(source, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            download.Release();
        }
    }

    private static bool IsSucceeded(JsonObject snapshot) =>
        snapshot["state"] is JsonValue stateNode &&
        stateNode.TryGetValue<string>(out var state) &&
        string.Equals(state, "succeeded", StringComparison.Ordinal);

    private static async Task<string> HashAsync(Stream source, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(AgentProtocol.MasChunkBytes);
        try
        {
            while (true)
            {
                var count = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)
                    .ConfigureAwait(false);
                if (count == 0) break;
                hash.AppendData(buffer, 0, count);
            }
            return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal static bool IsSafeFileName(string? value)
    {
        if (value is not { Length: > 0 and <= MaxNameLength }) return false;
        var first = value[0];
        if (!IsAsciiAlphanumeric(first)) return false;
        foreach (var ch in value)
        {
            if (!IsAsciiAlphanumeric(ch) && ch is not ('.' or '_' or '-')) return false;
        }
        if (value[^1] is '.' or ' ') return false;
        var dot = value.IndexOf('.');
        var stem = dot >= 0 ? value[..dot] : value;
        return !IsReservedDeviceName(stem);
    }

    internal static bool IsValidTargetPath(string? value)
    {
        if (value is not { Length: > 0 and <= MaxTargetPathLength }) return false;
        if (!Path.IsPathFullyQualified(value)) return false;
        foreach (var ch in value)
        {
            if (char.IsControl(ch)) return false;
        }
        return true;
    }

    private static bool IsAsciiAlphanumeric(char value) =>
        value is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9';

    private static bool IsReservedDeviceName(string value) =>
        value.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
        (value.Length == 4 &&
         (value.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
          value.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
         value[3] is >= '1' and <= '9');
}

internal sealed class AgentMasRemoteDownload
{
    private const string FaultReason = "download-fault";
    private readonly AgentMasDuplexStream _stream;
    private readonly TimeSpan _progressTimeout;
    private readonly SemaphoreSlim _window = new(AgentProtocol.MasWindow, AgentProtocol.MasWindow);
    private readonly object _gate = new();
    private readonly CancellationTokenSource _cancel = new();
    private readonly TaskCompletionSource<MasDownloadResultFrame> _result =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _nextSendSeq;
    private long _ackedSeq;
    private long _sentBytes;
    private bool _closed;
    private bool _faulted;
    private bool _resultDelivered;
    private CancellationTokenSource? _progress;
    private int _abortSent;
    private int _released;
    private Exception? _error;

    internal AgentMasRemoteDownload(AgentMasDuplexStream stream, string transferId, string name, string hash,
        long bytes, TimeSpan progressTimeout)
    {
        if (stream is null) throw new ArgumentNullException(nameof(stream));
        if (!MasRemoteTransport.IsExecutionId(stream.ExecutionId))
            throw new ArgumentException("执行标识无效", nameof(stream));
        if (!MasRemoteTransport.IsAccountSid(stream.AccountSid))
            throw new ArgumentException("账户 SID 无效", nameof(stream));
        if (!MasRemoteTransport.IsExecutionId(transferId))
            throw new ArgumentException("传输标识无效", nameof(transferId));
        if (!MasRemoteDownloads.IsSafeFileName(name))
            throw new ArgumentException("下载文件名无效", nameof(name));
        if (!MasRemoteTransport.IsDigest(hash))
            throw new ArgumentException("下载摘要无效", nameof(hash));
        if (bytes <= 0 || bytes > MasRemoteDownloads.MaxFileBytes)
            throw new ArgumentException("下载大小无效", nameof(bytes));
        if (progressTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(progressTimeout));
        _stream = stream;
        _progressTimeout = progressTimeout;
        TransferId = transferId;
        Name = name;
        Hash = hash;
        Bytes = bytes;
    }

    internal string TransferId { get; }
    internal string Name { get; }
    internal string Hash { get; }
    internal long Bytes { get; }

    internal async Task<string> ProjectAsync(Stream source, CancellationToken cancellationToken)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cancel.Token);
        using var progress = new CancellationTokenSource();
        using var combined = CancellationTokenSource.CreateLinkedTokenSource(linked.Token, progress.Token);
        progress.CancelAfter(_progressTimeout);
        lock (_gate)
        {
            if (_closed || _faulted) ThrowIfUnavailableLocked();
            _progress = progress;
        }
        var token = combined.Token;
        try
        {
            await SendFrameAsync(new MasDownloadBeginFrame
            {
                Id = _stream.CommandId,
                ExecutionId = _stream.ExecutionId,
                TransferId = TransferId,
                AccountSid = _stream.AccountSid,
                Name = Name,
                Hash = Hash,
                Bytes = Bytes,
            }, token).ConfigureAwait(false);

            var buffer = new byte[AgentProtocol.MasChunkBytes];
            long total = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                ThrowIfUnavailable();
                var early = await EarlyResultAsync(token).ConfigureAwait(false);
                if (early is not null) return early;

                var read = 0;
                while (read < buffer.Length)
                {
                    var count = await source.ReadAsync(buffer.AsMemory(read, buffer.Length - read), token)
                        .ConfigureAwait(false);
                    if (count == 0) break;
                    read += count;
                }
                if (read == 0) break;
                total += read;
                if (total > Bytes) throw new InvalidDataException("MAS 下载文件大小超出快照。");

                await _window.WaitAsync(token).ConfigureAwait(false);
                long seq;
                lock (_gate)
                {
                    if (_closed || _faulted)
                    {
                        _window.Release();
                        ThrowIfUnavailableLocked();
                        throw new IOException("MAS 下载传输已关闭。");
                    }
                    if (_nextSendSeq == long.MaxValue)
                    {
                        _window.Release();
                        throw new InvalidOperationException("MAS 下载发送序号已耗尽。");
                    }
                    seq = ++_nextSendSeq;
                    _sentBytes += read;
                }

                await SendFrameAsync(new MasDownloadDataFrame
                {
                    Id = _stream.CommandId,
                    ExecutionId = _stream.ExecutionId,
                    TransferId = TransferId,
                    Seq = seq,
                    Data = Convert.ToBase64String(buffer, 0, read),
                }, token).ConfigureAwait(false);
            }

            if (total != Bytes)
                throw new InvalidDataException("MAS 下载文件大小与快照不一致。");
            var result = await _result.Task.WaitAsync(token).ConfigureAwait(false);
            return CompleteResult(result);
        }
        catch (OperationCanceledException error) when (cancellationToken.IsCancellationRequested)
        {
            FailureLog.Write("mas.remote-download.cancel", error, _stream.CommandId, 0, level: FailureLog.Level.Info);
            Fault(new OperationCanceledException("MAS 下载传输已取消", error), notifyPeer: true, reason: "cancelled");
            throw new OperationCanceledException("MAS 下载传输已取消", error);
        }
        catch (OperationCanceledException error) when (progress.IsCancellationRequested && !linked.IsCancellationRequested)
        {
            if (_result.Task.IsCompletedSuccessfully)
            {
                var completed = _result.Task.Result;
                if (completed.Ok) return CompleteResult(completed);
                throw FailTargetResult(completed);
            }
            var timeout = new TimeoutException("MAS 下载结果传输无进展超时", error);
            FailureLog.Write("mas.remote-download.timeout", timeout, _stream.CommandId, 0,
                level: FailureLog.Level.Warning);
            Fault(timeout, notifyPeer: true, reason: "progress-timeout");
            throw timeout;
        }
        catch (OperationCanceledException error)
        {
            if (_result.Task.IsCompletedSuccessfully && _result.Task.Result is { Ok: false } failed)
                throw FailTargetResult(failed);
            FailureLog.Write("mas.remote-download.faulted", error, _stream.CommandId, 0, level: FailureLog.Level.Info);
            ThrowIfUnavailable();
            throw;
        }
        catch (Exception error)
        {
            FailureLog.Write("mas.remote-download.failed", error, _stream.CommandId, 0);
            Fault(error, notifyPeer: true);
            throw;
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_progress, progress)) _progress = null;
            }
            Release();
        }
    }

    private async Task<string?> EarlyResultAsync(CancellationToken token)
    {
        if (!_result.Task.IsCompleted) return null;
        var result = await _result.Task.WaitAsync(token).ConfigureAwait(false);
        return CompleteResult(result);
    }

    private string CompleteResult(MasDownloadResultFrame result)
    {
        if (!result.Ok)
            throw new IOException(result.Error.Length > 0 ? result.Error : "目标代理未能保存 MAS 下载结果。");
        if (!MasRemoteDownloads.IsValidTargetPath(result.Path))
            throw new InvalidDataException("目标代理返回的 MAS 下载路径无效。");
        lock (_gate)
        {
            if (result.Ok && _sentBytes < Bytes)
                throw new InvalidDataException("目标代理在发送完下载数据前报告成功。");
            if (_faulted) ThrowIfUnavailableLocked();
            _closed = true;
        }
        return result.Path;
    }

    private IOException FailTargetResult(MasDownloadResultFrame failed)
    {
        var failure = new IOException(failed.Error.Length > 0
            ? failed.Error
            : "目标代理未能保存 MAS 下载结果。");
        FailureLog.Write("mas.remote-download.failed", failure, _stream.CommandId, 0);
        Fault(failure, notifyPeer: true);
        return failure;
    }

    internal bool TryAcceptAck(MasDownloadAckFrame frame, out string error)
    {
        error = string.Empty;
        if (!Matches(frame.Id, frame.ExecutionId, frame.TransferId))
        {
            error = "下载确认帧绑定不匹配";
            return false;
        }
        bool invalid = false;
        lock (_gate)
        {
            if (_closed || _faulted)
            {
                error = "MAS 下载传输已关闭";
                return false;
            }
            if (frame.Seq <= _ackedSeq || frame.Seq > _nextSendSeq)
            {
                error = $"下载确认序号无效：已确认 {_ackedSeq}，已发送 {_nextSendSeq}，收到 {frame.Seq}";
                invalid = true;
            }
            else
            {
                _window.Release((int)(frame.Seq - _ackedSeq));
                _ackedSeq = frame.Seq;
                _progress?.CancelAfter(_progressTimeout);
            }
        }
        if (invalid)
        {
            var failure = new InvalidDataException(error);
            Fault(failure, notifyPeer: true);
            return false;
        }
        return true;
    }

    internal bool TryAcceptResult(MasDownloadResultFrame frame, out string error)
    {
        error = string.Empty;
        if (!Matches(frame.Id, frame.ExecutionId, frame.TransferId))
        {
            error = "下载结果帧绑定不匹配";
            return false;
        }
        bool earlySuccess = false;
        lock (_gate)
        {
            if (_closed || _faulted)
            {
                error = "MAS 下载传输已关闭";
                return false;
            }
            if (_resultDelivered)
            {
                error = "重复的下载结果帧";
                return false;
            }
            if (frame.Ok && _sentBytes < Bytes)
            {
                error = "目标代理在发送完下载数据前报告成功";
                earlySuccess = true;
            }
            else
            {
                _resultDelivered = true;
            }
        }
        if (earlySuccess)
        {
            var failure = new InvalidDataException(error);
            FailureLog.Write("mas.remote-download.early-success", failure, _stream.CommandId, 0,
                level: FailureLog.Level.Warning);
            Fault(failure, notifyPeer: true, reason: "early-success");
            return false;
        }
        _result.TrySetResult(frame);
        if (!frame.Ok)
        {
            // A failed target stops acknowledging data; wake a sender blocked on the window.
            _cancel.Cancel();
        }
        return true;
    }

    internal void CancelFromServer(string reason, bool notifyPeer)
    {
        var error = new IOException(string.IsNullOrWhiteSpace(reason) ? "MAS 下载传输已取消" : $"MAS 下载传输已取消：{reason}");
        lock (_gate)
        {
            if (_closed || _faulted) return;
            _faulted = true;
            _error = error;
        }
        _cancel.Cancel();
        _result.TrySetException(error);
        Release();
        if (notifyPeer) _ = SendAbortAsync(reason);
    }

    internal void Release()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
            _stream.RemoveDownload(this);
    }

    private void Fault(Exception error, bool notifyPeer, string reason = "protocol-error")
    {
        lock (_gate)
        {
            if (_closed || _faulted) return;
            _faulted = true;
            _error = error;
        }
        _cancel.Cancel();
        _result.TrySetException(error);
        Release();
        if (notifyPeer) _ = SendAbortAsync(reason);
    }

    private bool Matches(string commandId, string executionId, string transferId) =>
        string.Equals(commandId, _stream.CommandId, StringComparison.Ordinal) &&
        string.Equals(executionId, _stream.ExecutionId, StringComparison.Ordinal) &&
        string.Equals(transferId, TransferId, StringComparison.Ordinal);

    private void ThrowIfUnavailable()
    {
        lock (_gate)
        {
            if (_closed || _faulted) ThrowIfUnavailableLocked();
        }
    }

    private void ThrowIfUnavailableLocked()
    {
        if (_faulted && _error is not null) ExceptionDispatchInfo.Capture(_error).Throw();
        if (_closed) throw new ObjectDisposedException(nameof(AgentMasRemoteDownload), "MAS 下载传输已关闭");
        if (_faulted) throw new IOException("MAS 下载传输已失败");
    }

    private async Task SendFrameAsync(AgentFrame frame, CancellationToken cancellationToken)
    {
        bool sent;
        try
        {
            sent = await _stream.SendDownloadFrameAsync(frame, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException error)
        {
            FailureLog.Write("mas.remote-download.send-cancel", error, _stream.CommandId, 0,
                level: FailureLog.Level.Info);
            throw;
        }
        catch (Exception error)
        {
            FailureLog.Write("mas.remote-download.send-failed", error, _stream.CommandId, 0);
            throw new IOException("MAS 下载帧发送失败", error);
        }
        if (!sent) throw new IOException("MAS 下载帧发送失败：代理会话已变更或未连接");
    }

    private async Task SendAbortAsync(string reason)
    {
        if (Interlocked.Exchange(ref _abortSent, 1) != 0) return;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _stream.SendDownloadFrameAsync(new MasDownloadAbortFrame
            {
                Id = _stream.CommandId,
                ExecutionId = _stream.ExecutionId,
                TransferId = TransferId,
                Reason = string.IsNullOrWhiteSpace(reason) ? FaultReason : reason[..Math.Min(reason.Length, 128)],
            }, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            FailureLog.Write("mas.remote-download.abort", error, _stream.CommandId, 0, level: FailureLog.Level.Info);
        }
    }
}
