using System.IO;
using Yomori.Contracts;
using FailureLog = Yomori.Services.FailureLog;

namespace Yomori.ViewModels;

internal sealed partial class HostSession
{
    // This proof is never exposed through SendAsync. Only a fresh, verified snapshot can
    // authorize it. A missed proof expires at the Host and is not replayed on reconnect.
    private async Task<string?> ConfirmIdleAsync(Snapshot view, Guid observation, CancellationToken ct)
    {
        if (observation == Guid.Empty) throw new InvalidDataException("缺少快照首页标识，请重新读取快照。");
        var epoch = view.Position.Epoch;
        foreach (var batch in new[] { view.ShutdownBatch, view.AutoExitBatch }.Distinct())
        {
            if (string.IsNullOrWhiteSpace(batch)) continue;
            ct.ThrowIfCancellationRequested();
            if (HasDrafts || _pending != null || view.Unresolved != null || view.Profile?.Policy?.Pending != 0) break;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(850));
            var reply = await Endpoint.SendAsync(new("confirm-idle", Target: batch, Instance: observation), epoch, timeout.Token);
            if (reply.Position.Epoch != epoch || reply.Position.Sequence < view.Position.Sequence || reply.Error?.Code == "resync")
                throw new InvalidDataException("后台已更换，请重新核对退出计划。");
            if (reply.Error?.Code == "stale") return "退出或关机计划已变化，正在核对最新状态。";
            if (reply.Error != null) return "后台未确认无草稿状态，请核对退出或关机计划。";
        }
        return null;
    }

    // Shutdown and auto-exit have separate countdowns and independent cancellation receipts.
    // A retry needs a new authoritative snapshot that still names this exact batch and epoch.
    private sealed partial class Countdown(string method, string label)
    {
        private readonly object _sync = new();
        private (Guid Epoch, string Batch)? _target;
        private int _attempts;
        private long _last;
        private bool _freshForRetry;
        private string? Batch(Snapshot view) => method == "cancel-shutdown" ? view.ShutdownBatch : view.AutoExitBatch;
        private Command Cancel(string batch) => new(method, Target: batch);

        private string Warning => method == "cancel-shutdown"
            ? "取消关机未确认，关机请求可能已提交给 Windows。请立即核对系统状态并保留草稿。"
            : "取消自动退出未确认，请立即核对计划并保留草稿。";
        private string Success => $"有草稿或未决操作，已取消本次{label}。";
        private Snapshot Remove(Snapshot view) => method == "cancel-shutdown"
            ? view with { ShutdownBatch = null, ShutdownSeconds = 0 } : view with { AutoExitBatch = null };

        internal bool Due(Snapshot view)
        {
            lock (_sync) return Batch(view) is { Length: > 0 } batch &&
                (_target != (view.Position.Epoch, batch) || _attempts < 3 && Environment.TickCount64 - _last >= 500);
        }

        // Both paths share a budget. Only a new observation can permit a retry.
        private void Reserve(Guid epoch, string batch)
        {
            if (_target != (epoch, batch)) _attempts = 0;
            _target = (epoch, batch);
            _freshForRetry = false;
            _attempts++;
            _last = Environment.TickCount64;
        }

        internal async Task<(Snapshot View, string? Message)> ProtectAsync(IEndpoint endpoint, Snapshot view, CancellationToken ct)
        {
            if (Batch(view) is not { Length: > 0 } batch) return (view, null);
            var epoch = view.Position.Epoch;
            lock (_sync)
            {
                if (_veto is { } veto && veto.Matches(view, batch))
                {
                    if (veto.Accepted == true) return (Remove(view), Success);
                    if (veto.Accepted == null) return (view, null);
                    if (!_freshForRetry || !Due(view)) return (view, Warning);
                    _veto = null;
                }
                if (!Due(view)) return (view, Warning);
                Reserve(epoch, batch);
            }
            try
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                wait.CancelAfter(TimeSpan.FromMilliseconds(850));
                var reply = await endpoint.SendAsync(Cancel(batch), epoch, wait.Token);
                if (reply.Position.Epoch != epoch || reply.Position.Sequence < view.Position.Sequence)
                    throw new InvalidDataException("后台或回执游标已变化。");
                if (reply.Error?.Code == "stale")
                {
                    var (fresh, _) = await endpoint.ReadAsync(ct);
                    if (fresh.Position.Epoch != epoch) throw new InvalidDataException("后台已更换。");
                    ValidateSnapshot(fresh, view);
                    // A submitted power request also disappears from snapshots.
                    return (fresh, Warning);
                }
                if (reply.Error != null) return (view, Warning);
                lock (_sync) _attempts = 3;
                return (Remove(view), Success);
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.forwarded.session.protect-countdown.abec7908", handledRoute: true);
                throw new InvalidDataException(Warning, error);
            }
        }
    }
}
