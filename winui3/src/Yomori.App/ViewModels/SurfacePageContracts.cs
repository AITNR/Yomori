using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

// WinUI-only ports. Presentation handles and preview frames never enter application commands.
internal interface IRenderView
{
    bool RdpSurfaceSoftwareOnly { get; }
    bool EmbeddedRdpFpsEnabled { get; }
    bool IsSurfaceInputLocked(string? channelId);
    event Action? SurfaceRefreshRequested;
}

internal interface ICaptureView : IRenderView
{
    bool AutomationBlocksManual(string? id);
    event Action EmbeddedRdpFpsChanged;
    void AppendLog(string message);
    string ChannelDisplayName(string? channelId);
    bool IsMstscaxCaptureMode { get; }
    bool IsMstscaxInputLocked(string? channelId);
    bool IsMstscaxLayoutLocked(string? channelId);
    bool SetMstscaxFullScreenInput(string channelId, bool enabled);
    MstscaxSurfaceState? MstscaxState(string? channelId);
    ConnectedSurfaceTarget? GetConnectedSurfaceTarget(string channelId);
    MstscaxCaptureSession? GetOrCreateCaptureSession(string channelId);
    void DisposeCaptureSession(string channelId, MstscaxCaptureSession? expected = null);
    Task OfferFreeRdpFallbackAsync(string channelId, MstscaxCaptureSession failedSession,
        SurfaceMountToken failedMount, ConnectedSurfaceTarget target, Func<bool> viewStillCurrent);
}

internal interface ISurfaceCell : IRenderView
{
    Func<bool> CaptureSkydiveAccess();
    bool AllInputLocked(string? id);
    bool IsEmbeddedMode { get; }
    bool UsesMstscaxMode { get; }
    bool IsSurfacePoppedOut(string? channelId);
    bool IsSurfaceMuted(string? channelId);
    bool SetSurfaceMuted(string? channelId, bool muted);
    bool SetSurfaceInputLocked(string? channelId, bool locked);
    void SetMstscaxLayoutLocked(string? channelId, bool locked);
    MstscaxSurfaceState? MstscaxState(string? channelId);
    string? SurfaceEndReason(string? channelId);
    string SurfaceStateText(string? channelId);
    bool SupportsRelativeMouse(string? channelId);
    bool IsCurrentSurfaceFreeze(string channelId, SurfaceFreezeCache.Frame frame);
    bool TryReadSurfaceFreeze(string channelId, out SurfaceFreezeCache.Frame frame);
}

internal interface ISurfacePage
{
    event Action? EmbedClientChanged;
    event Action? SurfaceRefreshRequested;
    void AppendLog(string message);
    string ChannelDisplayName(string? channelId);
    bool IsMstscaxMode { get; }
    bool IsMstscaxCaptureMode { get; }
    bool IsSurfacePoppedOut(string? channelId);
    void MarkSurfacePoppedOut(string? channelId, bool poppedOut);
    bool? IsChannelAgentOnline(string? channelId);
    bool HasMstscaxSession(string? channelId);
    string DescribeMstscaxConnection(string? channelId);
    MstscaxSurfaceState? MstscaxState(string? channelId);
    bool IsMstscaxInputLocked(string? channelId);
    bool? SetMstscaxInputLocked(string? channelId, bool locked);
    IMstscaxSurface? GetMstscaxSurface(string channelId);
    RdpEmbeddedClient? GetSurfaceClient(string? channelId);
    void SetMstscaxBounds(string channelId, IntPtr parentHwnd, int x, int y, int width, int height, bool visible);
    void CloseMstscaxChannel(string? channelId);
    void ConnectChannelSurface(string channelId);
    void ConnectChannelSurface(string channelId, int width, int height);
    void DisposeSurface(string? channelId, string? endReason = "会话已断开");
    SurfaceFreezeCache.Capture? BeginSurfaceFreezeCapture(string channelId);
    bool TryPublishSurfaceFreeze(SurfaceFreezeCache.Capture capture, Microsoft.UI.Xaml.Media.ImageSource sharp,
        Microsoft.UI.Xaml.Media.ImageSource blurred);
    bool TryReadSurfaceFreeze(string channelId, out SurfaceFreezeCache.Frame frame);
}

internal interface IRdpChannelPage : ISurfacePage
{
    (string Host, string User, string Generation)? InputProbeTarget(string id);
    RdpChannelSession? FindRemoteSession(string id);
    RdpChannelPageSnapshot? CaptureRdpChannelPage(RdpChannelSession? session, string channelId);
    bool HasRdpPagePreview(RdpChannelSession? session, string channelId);
    void OpenRdpPageBridge(RdpChannelSession? session, string channelId);
    int RdpChannelEventsWidth { get; }
    bool TrySaveRdpChannelEventsWidth(int width);
    bool IsCurrentSurfaceFreeze(string channelId, SurfaceFreezeCache.Frame frame);
    bool IsSurfaceMuted(string? channelId);
    bool SetSurfaceMuted(string? channelId, bool muted);
}

internal interface IMultiViewPage : ISurfacePage
{
    bool SkydiveEnabled { get; }
    IReadOnlyList<string> SurfaceGridChannelIds { get; }
    string RdpSurfaceLayoutMode { get; }
    string RdpSurfaceMainChannel { get; }
    bool IsEmbeddedMode { get; }
    bool UsesMstscaxMode { get; }
    bool HasSurface(string? channelId);
    SurfacePageOrder CaptureRdpSurfaceOrder(string layout);
    double? ReadRdpSurfaceLayoutRatio(string layout, string axis);
    bool TrySaveRdpSurfaceLayoutMode(string mode);
    bool TrySaveRdpSurfaceLayoutRatio(string layout, string axis, double ratio, SurfaceRatioChange change);
    bool TrySaveRdpSurfaceMainChannel(string channelId);
    bool TrySwapRdpSurfaceSlots(string layout, int pageSize, int pageIndex, IReadOnlyList<string> visible, int from, int to);
    bool SetMstscaxFullScreenInput(string channelId, bool enabled);
    void ClearMstscaxLayoutLocks();
    void SyncMstscaxBounds(string channelId, IntPtr parentHwnd, int x, int y, int width, int height, bool visible);
    nint GetMultiViewMstscWindow(string channelId, bool reportUnavailable = false);
    ConnectedSurfaceTarget? GetConnectedSurfaceTarget(string channelId);
    Task LogoffConnectedSurfacesAsync(IReadOnlyList<(string Id, ConnectedSurfaceTarget Target)> targets);
    Task<bool> ConfirmSingleSessionBeforeConnectAsync(string scope);
    Task ConnectChannelsSurfaceNowAsync(IReadOnlyList<string> channelIds);
    void Navigate(string target);
}
