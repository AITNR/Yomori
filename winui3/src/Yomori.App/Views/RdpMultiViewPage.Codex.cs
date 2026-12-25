namespace Yomori.Views;

public sealed partial class RdpMultiViewPage
{
    private void OnCodexRequested(object? sender, string id)
    {
        if (!_pageAlive || sender is not RdpSurfaceCell cell || cell.ChannelId != id || string.IsNullOrWhiteSpace(id)) return;
        // A navigation hint only. Settings resolves the current channel and requires a fresh preview.
        VM.Navigate(SettingsPage.SkyDriveRoute + id);
    }
}
