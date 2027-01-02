using Microsoft.UI.Xaml;
using Yomori.Contracts;
using Yomori.Models;
using Yomori.Views;

namespace Yomori.ViewModels;

// A display is always scoped to the issuing Host and to one graphical child.
internal readonly record struct SurfaceIdentityKey(Guid Epoch, string Channel, Guid Instance, string Mode, int Pid)
{
    internal static SurfaceIdentityKey Of(Guid epoch, SurfaceView view) =>
        new(epoch, view.Channel, view.Instance, view.Mode, view.Pid);
    internal bool Matches(Guid epoch, SurfaceView view) => this == Of(epoch, view);
    internal static bool CanPopOut(SurfaceView? view) => view is
        { Mode: "embedded" or "mstscax_capture" or "direct_gpu", State: "connected" or "presenting", Error: null };
}

internal interface IRenderView
{
    bool RdpSurfaceSoftwareOnly { get; }
    bool EmbeddedRdpFpsEnabled { get; }
    bool IsSurfaceInputLocked(string? channelId);
    event Action? SurfaceRefreshRequested;
}

internal interface ICaptureView : IRenderView
{
    WorkspaceTile? Attach(MstscaxCaptureView owner, SurfaceIdentityKey expected, bool observer);
    Task DetachAsync(MstscaxCaptureView owner, WorkspaceTile tile);
    bool Owns(MstscaxCaptureView owner, WorkspaceTile tile);
    bool CanClaim(MstscaxCaptureView owner, WorkspaceTile tile);
    void ReportDisplay(string message);
}

internal interface ISurfaceCell : IRenderView
{
    Func<bool> CaptureSkydiveAccess();
    SurfaceIdentityKey? Identity(string channelId);
    SurfaceView? Surface(string channelId);
    bool IsSurfacePoppedOut(string channelId);
    string StateText(string channelId);
    Task ToggleMuteAsync(SurfaceIdentityKey target);
    Task ToggleObservationAsync(SurfaceIdentityKey target);
    Task<bool> SetInputLockAsync(string channelId, bool locked);
}

internal interface ISurfacePage : IRenderView
{
    void AppendLog(string message);
    string ChannelDisplayName(string? channelId);
    bool IsSurfacePoppedOut(string channelId);
    Task ConnectChannelSurfaceAsync(string channelId);
    Task DisconnectAsync(string channelId, XamlRoot root);
    void OpenWindow(string channelId, bool fullScreen, object? fullScreenOwner = null);
}

internal interface IRdpChannelPage : ISurfacePage
{
    Task OpenBridgeAsync(string id);
    ProfileChannel? Channel(string channelId);
    RunInfo? Run(string channelId);
    Task<(ActivityInfo[] Events, ScriptLine[] Lines)> ReadChannelHistoryAsync(string batch, string channelId, CancellationToken ct);
    Task ShowShotsAsync(string channelId, XamlRoot root);
    int RdpChannelEventsWidth { get; }
    Task<bool> SaveEventsWidthAsync(int width);
}

internal interface IMultiViewPage : ISurfacePage
{
    bool SkydiveEnabled { get; }
    IReadOnlyList<string> SurfaceGridChannelIds { get; }
    string RdpSurfaceLayoutMode { get; }
    string RdpSurfaceMainChannel { get; }
    bool HasSurface(string? channelId);
    SurfacePageOrder CaptureRdpSurfaceOrder(string layout);
    double? ReadRdpSurfaceLayoutRatio(string layout, string axis);
    Task<bool> SaveLayoutAsync(string mode);
    Task<bool> SaveRatioAsync(string layout, string axis, double ratio);
    Task<bool> SaveMainAsync(string channelId);
    Task<bool> SwapAsync(string layout, int pageSize, int pageIndex, IReadOnlyList<string> visible, int from, int to);
    ProfileChannel? ConnectedTarget(string id);
    Task LogoffAsync(IReadOnlyList<(string Id, ProfileChannel Target)> targets);
    void Navigate(string target);
}
