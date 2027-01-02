using Yomori.Services;
using Yomori.ViewModels;

namespace Yomori.Views;

// Native surface only. Mstscax and full-screen windows keep their own input and hosting lifetimes.
internal static class SurfacePopOut
{
    internal static void Open(ISurfacePage page, string channelId, int pageGeneration, Func<int, bool> current, Action refresh)
    {
        var client = page.GetSurfaceClient(channelId);
        if (client == null) return;
        var connectionInstance = client.ConnectionInstance;
        var windowTarget = SurfaceIdentity.NewWindowTarget();
        if (!SurfaceWindowLease.Shared.TryAcquire(channelId, connectionInstance, windowTarget, out var leaseOwner))
        {
            page.AppendLog($"[通道：{page.ChannelDisplayName(channelId)}] 这路画面已经在独立窗口里了。");
            return;
        }

        RdpChannelWindow? window = null;
        try
        {
            // Detach the existing renderer before the new window takes the client.
            page.MarkSurfacePoppedOut(channelId, true);
            refresh();
            window = new RdpChannelWindow(client, channelId, windowTarget);
            window.Closed += (_, _) => ReturnSurface();
            window.Activate();
            page.AppendLog($"[通道：{page.ChannelDisplayName(channelId)}] 画面已弹出到独立窗口。");
        }
        catch (Exception error)
        {
            FailureLog.Write("surface-popout.open", error, channelId);
            try { window?.Close(); }
            catch (Exception closeError) { FailureLog.Write("surface-popout.close-failed-open", closeError, channelId); }
            ReturnSurface();
        }

        void ReturnSurface()
        {
            try { window?.DetachView(); }
            catch (Exception error) { FailureLog.Write("surface-popout.detach-view", error, channelId); }
            var releasedTarget = window?.WindowTarget ?? windowTarget;
            // Close may synchronously invoke Closed on the activation-failure path.
            if (!SurfaceWindowLease.Shared.Release(channelId, connectionInstance, releasedTarget, leaseOwner, out var connectionStillOwned)) return;
            if (page.GetSurfaceClient(channelId)?.ConnectionInstance == connectionInstance && !connectionStillOwned)
                page.MarkSurfacePoppedOut(channelId, false);
            if (!current(pageGeneration)) return;
            try { refresh(); }
            catch (Exception error) { FailureLog.Write("surface-popout.refresh-after-close", error, channelId); }
        }
    }
}
