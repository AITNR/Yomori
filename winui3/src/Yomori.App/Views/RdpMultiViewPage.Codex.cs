namespace Yomori.Views;

public sealed partial class RdpMultiViewPage
{
    private void OnCodexRequested(object? sender, string id)
    {
        if (!VM.Config.Skydive.Enabled || !_pageAlive || sender is not RdpSurfaceCell cell || cell.ChannelId != id || string.IsNullOrWhiteSpace(id)) return;
        // A navigation hint only. Settings resolves the current channel and requires a fresh preview.
        VM.Navigate(SettingsPage.SkydiveRoute + id);
    }
}
