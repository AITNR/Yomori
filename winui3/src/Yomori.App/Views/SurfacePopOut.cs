using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;
using Yomori.Services;
using Yomori.ViewModels;

namespace Yomori.Views;

public sealed partial class RdpSurfaceCell
{
    private sealed record FrozenImage(SurfaceIdentityKey Key, BitmapImage Sharp, BitmapImage Blurred);
    private FrozenImage? _freeze;
    private bool _sampling;
    private long _lastSample;
    private Storyboard? _freezeTransition;
    internal bool HasFreeze => _freeze != null && _freeze.Key == _key && DisplayView.HasPicture;

    // Only capture the worker's own HWND. Never copy an arbitrary screen rectangle or use
    // a cached image as a new presentation / input signal. Snapshot encoding runs off UI.
    private async void RefreshFreeze()
    {
        if (_sampling || Environment.TickCount64 - _lastSample < 750 || !DisplayView.HasPicture ||
            _key is not { } key || DisplayView.Display is not { } tile || tile.CaptureSource == 0) return;
        var hwnd = tile.CaptureSource;
        _sampling = true;
        _lastSample = Environment.TickCount64;
        try
        {
            var pair = await Task.Run(() =>
            {
                if (!Valid()) return null;
                using var bitmap = MstscaxFrameProbe.CaptureWindowContentChecked(hwnd);
                return bitmap == null || !Valid() ? null : FreezeFrameEncoder.Encode(bitmap, new(0, 0, bitmap.Width, bitmap.Height));
                bool Valid() => NativeMethods.IsWindow(hwnd) && NativeMethods.GetWindowThreadProcessId(hwnd, out var pid) != 0 && pid == key.Pid;
            });
            if (pair is not { } frames || DisplayView.Display != tile) return;
            var sharp = await DecodeAsync(frames.Sharp);
            var blurred = await DecodeAsync(frames.Blurred);
            if (DisplayView.Display == tile && _key == key && VM.Identity(key.Channel) == key && DisplayView.HasPicture)
                _freeze = new(key, sharp, blurred);
        }
        catch (Exception error) { FailureLog.Write("graphics.freeze", error, localOnly: true, coalesce: true); }
        finally { _sampling = false; }
    }
    private static async Task<BitmapImage> DecodeAsync(byte[] bytes)
    {
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream))
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }
        stream.Seek(0);
        var image = new BitmapImage();
        await image.SetSourceAsync(stream);
        return image;
    }
    internal void Freeze(bool blurred)
    {
        if (!HasFreeze || _freeze is not { } image) return;
        HideFreezeFrame();
        SharpFrame.Source = image.Sharp;
        SharpFrame.Visibility = blurred ? Visibility.Collapsed : Visibility.Visible;
        FreezeFrame.Source = image.Blurred;
        FreezeFrame.Opacity = blurred ? 1 : 0;
        FreezeFrame.Visibility = Visibility.Visible;
        if (blurred) return;
        var fade = new DoubleAnimation { From = 0, To = 1, Duration = new Duration(TimeSpan.FromMilliseconds(280)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, EnableDependentAnimation = true };
        Storyboard.SetTarget(fade, FreezeFrame);
        Storyboard.SetTargetProperty(fade, "Opacity");
        _freezeTransition = new Storyboard();
        _freezeTransition.Children.Add(fade);
        _freezeTransition.Begin();
    }
    internal void HideFreezeFrame()
    {
        _freezeTransition?.Stop();
        _freezeTransition = null;
        SharpFrame.Visibility = FreezeFrame.Visibility = Visibility.Collapsed;
        SharpFrame.Source = FreezeFrame.Source = null;
        FreezeFrame.Opacity = 0;
    }
}
