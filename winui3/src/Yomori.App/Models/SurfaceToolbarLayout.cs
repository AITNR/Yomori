namespace Yomori.Models;

internal enum SurfaceActionPlacement { Hidden, Inline, More }

/// <summary>按单格顶栏的可用宽度（DIP）排布。声音、相对鼠标和锁定固定留在操作区。</summary>
internal readonly record struct SurfaceToolbarLayout(
    bool Wide, bool Narrow, int ButtonWidth, int Spacing, int Padding, int TitleGap,
    SurfaceActionPlacement Promote, SurfaceActionPlacement FullScreen)
{
    public SurfaceActionPlacement PopOut => Wide ? SurfaceActionPlacement.Inline : SurfaceActionPlacement.More;
    public SurfaceActionPlacement Disconnect => Narrow ? SurfaceActionPlacement.More : SurfaceActionPlacement.Inline;

    public static SurfaceToolbarLayout Measure(double width, bool isThumbnail, bool allowFullScreen)
    {
        var wide = width >= 500;
        var narrow = width < 280;
        var secondary = narrow ? SurfaceActionPlacement.More : SurfaceActionPlacement.Inline;
        // 160 DIP 格子扣除边框后可能只有 156。先让出留白，保留 24 DIP 拖动把手。
        var tight = width < 164;
        var spacing = wide ? 6 : tight ? 0 : 3;
        var padding = wide ? 8 : tight ? 0 : 4;
        var gap = wide ? 8 : tight ? 0 : 4;
        var button = wide ? 34 : tight ? Math.Clamp((int)((width - 24) / 4), 0, 28) : 28;
        return new(wide, narrow, button, spacing, padding, gap,
            isThumbnail ? secondary : SurfaceActionPlacement.Hidden,
            allowFullScreen ? secondary : SurfaceActionPlacement.Hidden);
    }
}
