using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Yomori.Services;

/// <summary>
/// 受控独立按键状态机（<c>key_down</c> / <c>key_up</c> / <c>release_all</c>）：
/// <list type="bullet">
/// <item>每次 <c>key_down</c> 绑定唯一 <c>pressId</c> 与发起时的原生 <c>session</c>，最长保持 6000ms；</item>
/// <item>到期、撤销租约、断线或调用 <c>release_all</c> 时，只在**原会话**补发松键，绝不跨重连误发到新会话；</item>
/// <item>同一会话同一按键未释放前拒绝重复 <c>key_down</c>。</item>
/// </list>
/// </summary>
internal sealed class McpDesktopInput : IDisposable
{
    internal const int DefaultMaxHoldMilliseconds = 6000;
    internal const int MinMaxHoldMilliseconds = 40;
    internal const int MaxMaxHoldMilliseconds = 6000;

    private readonly object _gate = new();
    private readonly Dictionary<string, HeldKeyEntry> _heldByPressId = new(StringComparer.Ordinal);
    private readonly Func<int, bool, bool, ushort, CancellationToken, Task<bool>> _sendTrackedKeyAsync;
    private readonly Func<int, CancellationToken, Task> _delayAsync;
    private bool _disposed;

    internal McpDesktopInput(
        Func<int, bool, bool, ushort, CancellationToken, Task<bool>> sendTrackedKeyAsync,
        Func<int, CancellationToken, Task>? delayAsync = null)
    {
        _sendTrackedKeyAsync = sendTrackedKeyAsync;
        _delayAsync = delayAsync ?? Task.Delay;
    }

    internal int ActiveCount
    {
        get
        {
            lock (_gate)
            {
                return _heldByPressId.Count;
            }
        }
    }

    internal async Task<KeyDownResult> KeyDownAsync(
        string channelId,
        int session,
        ushort scancode,
        bool extended,
        int maxHoldMs,
        Func<Task> validateAsync)
    {
        if (scancode == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(scancode));
        }

        if (maxHoldMs is < MinMaxHoldMilliseconds or > MaxMaxHoldMilliseconds)
        {
            throw new ArgumentOutOfRangeException(nameof(maxHoldMs));
        }

        if (session <= 0)
        {
            throw new InvalidOperationException("Session is not connected.");
        }

        await validateAsync().ConfigureAwait(false);

        var pressId = Guid.NewGuid().ToString("N");
        var entry = new HeldKeyEntry(pressId, channelId, session, scancode, extended, maxHoldMs);

        lock (_gate)
        {
            if (_disposed)
            {
                entry.TimerCts.Dispose();
                throw new ObjectDisposedException(nameof(McpDesktopInput));
            }

            if (_heldByPressId.Values.Any(existing =>
                    existing.Session == session
                    && existing.Scancode == scancode
                    && existing.Extended == extended))
            {
                entry.TimerCts.Dispose();
                throw new InvalidOperationException("Key is already held on this session; release it before pressing again.");
            }

            _heldByPressId[pressId] = entry;
        }

        var dispatched = false;
        try
        {
            dispatched = await _sendTrackedKeyAsync(session, true, extended, scancode, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            RemoveAndCancel(pressId);
            // 按下派发异常时仍在原会话尝试一次松键兜底
            try { _ = await _sendTrackedKeyAsync(session, false, extended, scancode, CancellationToken.None).ConfigureAwait(false); }
            catch { }
            throw;
        }

        if (!dispatched)
        {
            RemoveAndCancel(pressId);
            try { _ = await _sendTrackedKeyAsync(session, false, extended, scancode, CancellationToken.None).ConfigureAwait(false); }
            catch { }
            throw new InvalidOperationException("Key-down dispatch was not confirmed.");
        }

        _ = AutoReleaseAfterTimeoutAsync(entry);
        return new KeyDownResult(pressId, channelId, session, scancode, extended, maxHoldMs);
    }

    internal async Task<KeyUpResult> KeyUpAsync(string pressId)
    {
        if (string.IsNullOrWhiteSpace(pressId))
        {
            throw new ArgumentException("缺少 press_id", nameof(pressId));
        }

        var entry = RemoveAndCancel(pressId);
        if (entry is null)
        {
            return new KeyUpResult(Found: false, DispatchVerified: false, AutoReleased: true);
        }

        var verified = await SafeSendUpAsync(entry).ConfigureAwait(false);
        return new KeyUpResult(Found: true, DispatchVerified: verified, AutoReleased: false);
    }

    internal async Task<ReleaseAllResult> ReleaseAllAsync(string? channelId = null)
    {
        List<HeldKeyEntry> batch;
        lock (_gate)
        {
            batch = _heldByPressId.Values
                .Where(item => channelId is null || string.Equals(item.ChannelId, channelId, StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var item in batch)
            {
                _heldByPressId.Remove(item.PressId);
            }
        }

        var released = 0;
        var unconfirmed = 0;
        foreach (var entry in batch)
        {
            CancelTimer(entry);
            if (await SafeSendUpAsync(entry).ConfigureAwait(false))
            {
                released++;
            }
            else
            {
                unconfirmed++;
            }
        }

        return new ReleaseAllResult(released, unconfirmed);
    }

    private async Task AutoReleaseAfterTimeoutAsync(HeldKeyEntry entry)
    {
        try
        {
            await _delayAsync(entry.MaxHoldMilliseconds, entry.TimerCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            // 计时异常同样执行兜底释放
        }

        var removed = RemoveAndCancel(entry.PressId);
        if (removed is not null)
        {
            _ = await SafeSendUpAsync(removed).ConfigureAwait(false);
        }
    }

    private async Task<bool> SafeSendUpAsync(HeldKeyEntry entry)
    {
        try
        {
            return await _sendTrackedKeyAsync(entry.Session, false, entry.Extended, entry.Scancode, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch
        {
            return false;
        }
    }

    private HeldKeyEntry? RemoveAndCancel(string pressId)
    {
        HeldKeyEntry? entry;
        lock (_gate)
        {
            if (!_heldByPressId.Remove(pressId, out entry))
            {
                return null;
            }
        }

        CancelTimer(entry);
        return entry;
    }

    private static void CancelTimer(HeldKeyEntry entry)
    {
        try { entry.TimerCts.Cancel(); } catch { }
        try { entry.TimerCts.Dispose(); } catch { }
    }

    public void Dispose()
    {
        List<HeldKeyEntry> remaining;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            remaining = _heldByPressId.Values.ToList();
            _heldByPressId.Clear();
        }

        foreach (var entry in remaining)
        {
            CancelTimer(entry);
            try { _ = _sendTrackedKeyAsync(entry.Session, false, entry.Extended, entry.Scancode, CancellationToken.None); }
            catch { }
        }
    }

    internal sealed record KeyDownResult(
        string PressId,
        string ChannelId,
        int Session,
        ushort Scancode,
        bool Extended,
        int MaxHoldMilliseconds);

    internal sealed record KeyUpResult(bool Found, bool DispatchVerified, bool AutoReleased);

    internal sealed record ReleaseAllResult(int Released, int Unconfirmed);

    private sealed class HeldKeyEntry
    {
        public HeldKeyEntry(string pressId, string channelId, int session, ushort scancode, bool extended, int maxHoldMilliseconds)
        {
            PressId = pressId;
            ChannelId = channelId;
            Session = session;
            Scancode = scancode;
            Extended = extended;
            MaxHoldMilliseconds = maxHoldMilliseconds;
        }

        public string PressId { get; }
        public string ChannelId { get; }
        public int Session { get; }
        public ushort Scancode { get; }
        public bool Extended { get; }
        public int MaxHoldMilliseconds { get; }
        public CancellationTokenSource TimerCts { get; } = new();
    }
}
