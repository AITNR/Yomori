// -*- coding: utf-8 -*-
// 跨机 MAS 组件按需上传流。
//
// 控制器只上传由自身嵌入构建清单解析出的固定组件文件；目标代理用其独立的
// 嵌入清单重新校验名称、摘要与大小。分片使用 4 个在途窗口，目标在数据落盘
// 后才累计确认；取消、断连或失败会发送中止帧并释放流，目标清理临时文件。

using System.IO;
using System.Runtime.ExceptionServices;

namespace Yomori.Services;

internal sealed class AgentMasAssetUpload
{
    private readonly SemaphoreSlim _window = new(AgentProtocol.MasWindow, AgentProtocol.MasWindow);
    private readonly object _gate = new();
    private readonly Func<AgentFrame, CancellationToken, Task<bool>> _sendAsync;
    private readonly Action<AgentMasAssetUpload> _release;
    private readonly TaskCompletionSource<MasComponentResultFrame> _result =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _cancel = new();
    private long _nextSendSeq;
    private long _ackedSeq;
    private bool _closed;
    private bool _faulted;
    private bool _resultDelivered;
    private int _released;
    private Exception? _error;
    private int _abortSent;

    public AgentMasAssetUpload(string generation, string commandId, string executionId, string accountSid,
        string name, string hash, long bytes,
        Func<AgentFrame, CancellationToken, Task<bool>> sendAsync, Action<AgentMasAssetUpload> release)
    {
        if (string.IsNullOrEmpty(generation)) throw new ArgumentException("会话代次无效", nameof(generation));
        if (string.IsNullOrWhiteSpace(commandId)) throw new ArgumentException("命令标识无效", nameof(commandId));
        if (!MasRemoteTransport.IsExecutionId(executionId)) throw new ArgumentException("执行标识无效", nameof(executionId));
        if (!MasRemoteTransport.IsAccountSid(accountSid)) throw new ArgumentException("账户 SID 无效", nameof(accountSid));
        if (!IsAssetName(name)) throw new ArgumentException("组件名称无效", nameof(name));
        if (!MasRemoteTransport.IsDigest(hash)) throw new ArgumentException("组件摘要无效", nameof(hash));
        if (bytes <= 0 || bytes > 8L * 1024 * 1024 * 1024) throw new ArgumentException("组件大小无效", nameof(bytes));
        Generation = generation;
        CommandId = commandId;
        ExecutionId = executionId;
        AccountSid = accountSid;
        Name = name;
        Hash = hash;
        Bytes = bytes;
        _sendAsync = sendAsync;
        _release = release;
    }

    public string Generation { get; }
    public string CommandId { get; }
    public string ExecutionId { get; }
    public string AccountSid { get; }
    public string Name { get; }
    public string Hash { get; }
    public long Bytes { get; }
    public string Key => ExecutionId + "/" + Name;

    private static bool IsAssetName(string? name)
    {
        if (name == "mas-runtime") return true;
        if (name is not { Length: > 0 and <= 91 } || !name.StartsWith("auto-mas-", StringComparison.Ordinal)) return false;
        foreach (var ch in name)
        {
            if (!char.IsAsciiLetterLower(ch) && !char.IsAsciiDigit(ch) && ch != '-') return false;
        }
        return true;
    }

    public async Task SendBeginAsync(CancellationToken cancellationToken)
    {
        ThrowIfUnavailable();
        bool sent;
        try
        {
            sent = await _sendAsync(new MasComponentBeginFrame
            {
                Id = CommandId, ExecutionId = ExecutionId, Name = Name, Hash = Hash, Bytes = Bytes,
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            FailureLog.Write("agent-mas.component-begin", error, CommandId, 0);
            Fault(error);
            throw;
        }
        if (!sent)
        {
            Fault(new IOException("组件同步开始帧发送失败：代理会话已变更或未连接"));
            ThrowFault();
        }
    }

    public async Task UploadAsync(Stream source, CancellationToken cancellationToken)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cancel.Token);
        var token = linked.Token;
        Exception? failure;
        try
        {
            if (_result.Task.IsCompleted)
            {
                ResolveCompletedResult();
                return;
            }
            failure = await UploadCoreAsync(source, token).ConfigureAwait(false);
            if (_result.Task.IsCompleted)
            {
                ResolveCompletedResult();
                return;
            }
        }
        finally
        {
            Release();
        }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        throw new InvalidOperationException("组件同步未完成");
    }

    private async Task<Exception?> UploadCoreAsync(Stream source, CancellationToken token)
    {
        try
        {
            var buffer = new byte[AgentProtocol.MasChunkBytes];
            long total = 0;
            while (true)
            {
                if (_result.Task.IsCompleted) return null;
                token.ThrowIfCancellationRequested();
                ThrowIfUnavailable();
                int read = 0;
                while (read < buffer.Length)
                {
                    int count = await source.ReadAsync(buffer.AsMemory(read, buffer.Length - read), token).ConfigureAwait(false);
                    if (count == 0) break;
                    read += count;
                }
                if (_result.Task.IsCompleted) return null;
                if (read == 0) break;
                total += read;
                if (total > Bytes) throw new InvalidDataException("组件文件大小超过构建清单");
                if (!await WaitForWindowAsync(token).ConfigureAwait(false)) return null;
                if (_result.Task.IsCompleted)
                {
                    _window.Release();
                    return null;
                }
                long seq;
                lock (_gate)
                {
                    if (_closed || _faulted)
                    {
                        _window.Release();
                        ThrowFaultLocked();
                        throw new IOException("组件同步流已关闭");
                    }
                    if (_nextSendSeq == long.MaxValue)
                    {
                        _window.Release();
                        throw new InvalidOperationException("组件发送序号已耗尽");
                    }
                    seq = ++_nextSendSeq;
                }
                var frame = new MasComponentDataFrame
                {
                    Id = CommandId,
                    ExecutionId = ExecutionId,
                    Name = Name,
                    Seq = seq,
                    Data = Convert.ToBase64String(buffer, 0, read),
                };
                bool sent;
                try
                {
                    sent = await _sendAsync(frame, token).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    if (_result.Task.IsCompleted) return null;
                    FailureLog.Write("agent-mas.component-data-send", error, CommandId, 0);
                    var failure = error is OperationCanceledException ? error : new IOException("组件数据帧发送失败", error);
                    Fault(failure);
                    return failure;
                }
                if (!sent)
                {
                    if (_result.Task.IsCompleted) return null;
                    var failure = new IOException("组件数据帧发送失败：代理会话已变更或未连接");
                    Fault(failure);
                    return failure;
                }
            }
            if (total != Bytes) throw new InvalidDataException("组件文件大小与构建清单不一致");
            if (!_result.Task.IsCompleted)
                await _result.Task.WaitAsync(token).ConfigureAwait(false);
            return null;
        }
        catch (OperationCanceledException error) when (token.IsCancellationRequested)
        {
            if (_result.Task.IsCompleted) return null;
            FailureLog.Write("agent-mas.component-cancel", error, CommandId, 0, level: FailureLog.Level.Info);
            var failure = new OperationCanceledException("组件同步已取消");
            Fault(failure);
            return failure;
        }
        catch (Exception error)
        {
            if (_result.Task.IsCompleted) return null;
            FailureLog.Write("agent-mas.component-upload", error, CommandId, 0);
            Fault(error);
            return error;
        }
    }

    public bool TryAcceptAck(MasComponentAckFrame frame, out string error)
    {
        error = string.Empty;
        if (!Matches(frame.ExecutionId, frame.Name))
        {
            error = "组件确认帧执行标识或组件名不匹配";
            return false;
        }
        var invalid = false;
        lock (_gate)
        {
            if (_closed || _faulted)
            {
                error = "组件同步流已关闭";
                return false;
            }
            if (frame.Seq <= _ackedSeq || frame.Seq > _nextSendSeq)
            {
                error = $"组件确认序号无效：已确认 {_ackedSeq}，已发送 {_nextSendSeq}，收到 {frame.Seq}";
                FaultLocked(new InvalidDataException(error));
                invalid = true;
            }
            else
            {
                _window.Release((int)(frame.Seq - _ackedSeq));
                _ackedSeq = frame.Seq;
            }
        }
        if (invalid)
        {
            _cancel.Cancel();
            _result.TrySetException(new InvalidDataException(error));
            Release();
            _ = SendAbortAsync("protocol-error");
            return false;
        }
        return true;
    }

    public bool TryAcceptResult(MasComponentResultFrame frame, out string error)
    {
        error = string.Empty;
        if (!Matches(frame.ExecutionId, frame.Name))
        {
            error = "组件结果帧执行标识或组件名不匹配";
            return false;
        }
        lock (_gate)
        {
            if (_closed || _faulted)
            {
                error = "组件同步流已关闭";
                return false;
            }
            if (_resultDelivered)
            {
                error = "重复的组件结果帧";
                return false;
            }
            _resultDelivered = true;
        }
        _result.TrySetResult(frame);
        return true;
    }

    private async Task<bool> WaitForWindowAsync(CancellationToken cancellationToken)
    {
        if (_result.Task.IsCompleted) return false;
        using var waitCancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var wait = _window.WaitAsync(waitCancel.Token);
        if (wait.IsCompleted)
        {
            await wait.ConfigureAwait(false);
            return true;
        }
        var completed = await Task.WhenAny(wait, _result.Task).ConfigureAwait(false);
        if (completed == _result.Task)
        {
            waitCancel.Cancel();
            try
            {
                await wait.ConfigureAwait(false);
                if (wait.Status == TaskStatus.RanToCompletion) _window.Release();
            }
            catch (OperationCanceledException error) when (waitCancel.IsCancellationRequested)
            {
                FailureLog.Write("agent-mas.component-window-cancel", error,
                    CommandId, 0, level: FailureLog.Level.Info);
            }
            return false;
        }
        await wait.ConfigureAwait(false);
        return true;
    }

    private void ResolveCompletedResult()
    {
        if (!_result.Task.IsCompletedSuccessfully) _result.Task.GetAwaiter().GetResult();
        var result = _result.Task.Result;
        if (!result.Ok)
            throw new InvalidOperationException(result.Error.Length > 0 ? result.Error : "目标代理组件安装失败");
        lock (_gate) { _closed = true; }
    }

    public void CancelFromServer(string reason, bool notifyPeer)
    {
        lock (_gate)
        {
            if (_closed || _faulted) return;
            _closed = true;
        }
        _cancel.Cancel();
        _result.TrySetException(new IOException("组件同步已取消：" + reason));
        Release();
        if (notifyPeer) _ = SendAbortAsync(reason);
    }

    public void Fault(Exception error)
    {
        lock (_gate)
        {
            if (_faulted || _closed) return;
            FaultLocked(error);
        }
        _cancel.Cancel();
        _result.TrySetException(error);
        Release();
        _ = SendAbortAsync("protocol-error");
    }

    private void FaultLocked(Exception error)
    {
        _faulted = true;
        _error = error;
    }

    private void ThrowIfUnavailable()
    {
        lock (_gate)
        {
            if (_closed) throw new ObjectDisposedException(nameof(AgentMasAssetUpload), "组件同步流已关闭");
            if (_faulted) ThrowFaultLocked();
        }
    }

    private void ThrowFault()
    {
        lock (_gate)
        {
            if (_faulted) ThrowFaultLocked();
        }
    }

    private void ThrowFaultLocked()
    {
        if (_error is not null) ExceptionDispatchInfo.Capture(_error).Throw();
        throw new IOException("组件同步流已失败");
    }

    private bool Matches(string executionId, string name) =>
        string.Equals(executionId, ExecutionId, StringComparison.Ordinal) &&
        string.Equals(name, Name, StringComparison.Ordinal);

    private void Release()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0) _release(this);
    }

    private async Task SendAbortAsync(string reason)
    {
        if (Interlocked.Exchange(ref _abortSent, 1) != 0) return;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _sendAsync(new MasComponentAbortFrame
            {
                Id = CommandId, ExecutionId = ExecutionId, Name = Name, Reason = reason,
            }, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            FailureLog.Write("agent-mas.component-abort", error, CommandId, 0, level: FailureLog.Level.Info);
            // 会话已断开或已换代时中止帧无法送达，目标会在线路断开时自行回收。
        }
    }
}
