using System.IO;
using Yomori.Contracts;
using FailureLog = Yomori.Services.FailureLog;

namespace Yomori.ViewModels;

internal sealed partial class HostSession
{
    internal Task ShutdownAsync(CancellationToken ct = default)
    {
        var confirmed = RequireOnline();
        return SerializedAsync(async token =>
        {
            var epoch = confirmed.Position.Epoch;
            if (RequireOnline().Position.Epoch != epoch) throw new InvalidOperationException("后台已更换，请重新确认退出。");
            var basis = await RefreshCoreAsync(token, epoch);
            CheckShutdown(confirmed, basis);
            using var witness = Endpoint.Track(basis);
            Cursor? acquired = null;
            bool submitted = false;
            try
            {
                var prepared = await ExchangeAsync(new("prepare-shutdown"), epoch, token);
                RequireAccepted(prepared);
                // The original Host increments once per prepare. An intervening change or an
                // already-held maintenance state means ownership cannot safely be inferred.
                if (!basis.Maintenance && prepared.Position.Sequence == basis.Position.Sequence + 1)
                    acquired = prepared.Position;
                var frozen = await RefreshCoreAsync(token, epoch);
                if (!frozen.Maintenance) throw new InvalidDataException("未能确认后台进入维护状态。");
                CheckShutdown(confirmed, frozen);
                token.ThrowIfCancellationRequested();
                submitted = true;
                var shutdown = await ExchangeAsync(new("shutdown"), epoch, token);
                if (shutdown.Error is { MayHaveApplied: false }) submitted = false;
                RequireAccepted(shutdown);
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
                wait.CancelAfter(TimeSpan.FromSeconds(12));
                await witness.ConfirmExitAsync(wait.Token);
                _halted = true;
                LaunchedEpoch = null;
                Publish(new(frozen, false, "后台已退出。"));
                return true;
            }
            catch (Exception error) when (submitted)
            {
                if (!token.IsCancellationRequested && Connected)
                    FailureLog.Write("host-session.shutdown-receipt", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                Offline("后台退出未确认，请核对原进程和数据占用状态。");
                throw new InvalidOperationException("后台退出未确认，请核对原进程和数据占用状态。", error);
            }
            catch
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.forwarded.session.rollback-shutdown.ade819d3", handledRoute: true);
                if (acquired != null) await ResumeOwnedAsync(acquired);
                throw;
            }
        }, ct);
    }

    private static void RequireAccepted(Reply reply)
    {
        if (reply.Error is { } fault) throw new InvalidOperationException(fault.Message + " " + fault.Action);
    }

    private void CheckShutdown(Snapshot confirmed, Snapshot current)
    {
        if (HasDrafts) throw new InvalidOperationException("仍有未保存的草稿，请先核对再退出全部。");
        if (HasPending || current.Active != null || current.Package?.Phase is "checking" or "downloading" or "uncertain" ||
            current.ShutdownBatch != null)
            throw new InvalidOperationException("有运行中的任务、下载、关机计划或未决操作，请先核对并等待结束。");
        if (confirmed.Revision != current.Revision || confirmed.Profile?.Version != current.Profile?.Version ||
            !Enumerable.SequenceEqual((confirmed.Surfaces ?? []).Select(s => s.Instance).Order(),
                (current.Surfaces ?? []).Select(s => s.Instance).Order()))
            throw new InvalidOperationException("任务、配置或连接已改变，请重新确认退出范围。");
    }

    private async Task ResumeOwnedAsync(Cursor acquired)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        wait.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var (view, _) = await Endpoint.ReadAsync(wait.Token);
            if (view.Position != acquired || !view.Maintenance || view.Unresolved != null || view.Active != null ||
                view.Profile?.Policy?.Pending != 0) return;
            RequireAccepted(await ExchangeAsync(new("resume"), acquired.Epoch, wait.Token));
            await RefreshCoreAsync(wait.Token, acquired.Epoch);
        }
        catch (Exception)
        {
            if (!_lifetime.IsCancellationRequested && (Connected || wait.IsCancellationRequested))
                FailureLog.Write("host-session.resume-owned", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            Offline("退出已取消，无法确认维护状态。请重新接入核对。");
        }
    }
}
