using Yomori.Services;
using Yomori.ViewModels;

namespace Yomori.Views;

// Exactly one independent display can own a channel. A late Closed must not retire its successor.
internal static class MstscaxCaptureWindow
{
    private static readonly Dictionary<string, RdpChannelWindow> Windows = new();
    internal static bool Contains(string id) => Windows.ContainsKey(id);
    internal static bool IsRegistered(RdpChannelWindow window) => !window.IsClosed &&
        ReferenceEquals(Windows.GetValueOrDefault(window.Key.Channel), window);
    internal static bool IsForeground(SurfaceIdentityKey key, MstscaxCaptureView owner)
    {
        // On first attachment HostingWindow is committed only after the model grants the lease.
        return Windows.TryGetValue(key.Channel, out var window) && !window.IsClosed && window.Key == key &&
            (owner.HostingWindow is { } host ? ReferenceEquals(host, window) :
                owner.XamlRoot is { } root && root == window.Content?.XamlRoot) &&
            MstscaxCaptureView.IsForeground(window);
    }
    internal static void Close(string id) => Windows.GetValueOrDefault(id)?.Close();
    internal static void Activate(string id) => Windows.GetValueOrDefault(id)?.Activate();
    internal static void Open(SurfaceIdentityKey key, string name, bool fullScreen, object? fullScreenOwner,
        Func<bool> canOpen, Action changed)
    {
        RdpChannelWindow? created = null;
        try
        {
            if (Windows.TryGetValue(key.Channel, out var existing))
            {
                if (existing.Key == key) { existing.Show(fullScreen); return; }
                existing.Close();
                // Close may still be pending or its handlers may have registered a successor.
                if (Windows.ContainsKey(key.Channel) || !canOpen()) return;
            }
            var window = new RdpChannelWindow(key, name) { FullScreenOwner = fullScreen ? fullScreenOwner : null };
            created = window;
            if (Windows.ContainsKey(key.Channel) || !canOpen()) { window.Close(); return; }
            Windows.Add(key.Channel, window);
            window.Closed += (_, _) =>
            {
                if (Windows.GetValueOrDefault(key.Channel) != window) return;
                Windows.Remove(key.Channel);
                changed();
            };
            window.Show(fullScreen);
            created = null;
            changed();
        }
        catch (Exception error)
        {
            FailureLog.Write("graphics.open-window", error, localOnly: true);
            try
            {
                if (created != null && ReferenceEquals(Windows.GetValueOrDefault(key.Channel), created))
                    Windows.GetValueOrDefault(key.Channel)?.Close();
                else if (created is { IsClosed: false }) created.Close();
            }
            catch (Exception cleanup) { FailureLog.Write("graphics.close-failed-open", cleanup, localOnly: true); }
            if (created != null)
            {
                if (ReferenceEquals(Windows.GetValueOrDefault(key.Channel), created)) Windows.Remove(key.Channel);
                try { created.CancelFailedOpen(); }
                catch (Exception cleanup) { FailureLog.Write("graphics.detach-failed-open", cleanup, localOnly: true); }
            }
            App.Capture.ReportDisplay("无法打开独立画面，请检查原连接。");
            changed();
        }
    }
    internal static void CloseFullScreens(object owner) => CloseMatching(window => window.IsFullScreenFor(owner));
    internal static void CloseAll() => CloseMatching(_ => true);
    internal static void Reconcile(Func<SurfaceIdentityKey, bool> current) => CloseMatching(window => !current(window.Key));
    private static void CloseMatching(Func<RdpChannelWindow, bool> matches)
    {
        foreach (var window in Windows.Values.ToArray())
        {
            try { if (IsRegistered(window) && matches(window)) window.Close(); }
            catch (Exception error) { FailureLog.Write("graphics.close-window", error, localOnly: true); }
        }
    }
}
