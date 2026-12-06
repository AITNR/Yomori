using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Yomori.Views;

public sealed partial class RdpFpsOverlay : UserControl
{
    private long? _sampleStart;
    private ulong _sampleStartFrames;

    public RdpFpsOverlay() => InitializeComponent();

    internal double TopInset { get; set; }

    internal void Sample(long now, ulong frames)
    {
        if (_sampleStart is not long sampleStart || frames < _sampleStartFrames)
        {
            _sampleStart = now;
            _sampleStartFrames = frames;
            FpsText.Text = "— FPS";
            Visibility = Visibility.Visible;
            return;
        }

        var elapsed = now - sampleStart;
        if (elapsed >= 1000)
        {
            var fps = (frames - _sampleStartFrames) * 1000.0 / elapsed;
            FpsText.Text = $"{fps:0} FPS";
            _sampleStart = now;
            _sampleStartFrames = frames;
        }
    }

    internal void UpdatePosition(double viewWidth, double viewHeight, double frameWidth, double frameHeight)
    {
        if (Visibility != Visibility.Visible || frameWidth <= 0 || frameHeight <= 0)
        {
            return;
        }

        var scale = Math.Min(viewWidth / frameWidth, viewHeight / frameHeight);
        var left = (viewWidth - frameWidth * scale) / 2;
        var top = (viewHeight - frameHeight * scale) / 2;
        var margin = new Thickness(left + 8, Math.Max(top, TopInset) + 8, 0, 0);
        if (!Margin.Equals(margin))
        {
            Margin = margin;
        }
    }

    internal void Reset()
    {
        if (_sampleStart is null)
        {
            return;
        }

        _sampleStart = null;
        Visibility = Visibility.Collapsed;
    }
}
