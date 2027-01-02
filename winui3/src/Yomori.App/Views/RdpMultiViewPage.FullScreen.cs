namespace Yomori.Views;

public sealed partial class RdpMultiViewPage
{
    // A window must not keep the page (and all its cells) alive.
    private readonly object _fullScreenOwner = new();

    private void OnCellFullScreen(object? sender, string channelId)
    {
        if (_pageAlive && sender is RdpSurfaceCell cell && cell.ChannelId == channelId)
            VM.OpenWindow(channelId, true, _fullScreenOwner);
    }
    internal void CloseCellFullScreens() => MstscaxCaptureWindow.CloseFullScreens(_fullScreenOwner);
}
