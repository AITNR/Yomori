using Yomori.Models;
using static Yomori.Models.SurfaceActionPlacement;

internal static class SurfaceToolbarLayoutChecks
{
    public static Task Run()
    {
        double[] widths = [120, 136, 156, 160, 163.5, 164, 180, 249, 279, 279.9, 280, 420, 499, 499.9, 500, 520, 1024];
        foreach (var width in widths)
        foreach (var thumbnail in new[] { false, true })
        foreach (var fullScreen in new[] { false, true })
        {
            var layout = SurfaceToolbarLayout.Measure(width, thumbnail, fullScreen);
            var context = $"width={width}, thumbnail={thumbnail}, fullScreen={fullScreen}: {layout}";
            var secondary = width < 280 ? More : Inline;
            if (layout.Wide != (width >= 500) || layout.Narrow != (width < 280) ||
                layout.Promote != (thumbnail ? secondary : Hidden) ||
                layout.PopOut != (width >= 500 ? Inline : More) ||
                layout.FullScreen != (fullScreen ? secondary : Hidden) || layout.Disconnect != secondary)
                throw new InvalidOperationException($"Incorrect action placement: {context}");

            var actions = new[] { layout.Promote, layout.PopOut, layout.FullScreen, layout.Disconnect };
            if (actions.Any(action => action == More) != !layout.Wide ||
                actions.Count(action => action != Hidden) != 2 + (thumbnail ? 1 : 0) + (fullScreen ? 1 : 0))
                throw new InvalidOperationException($"Missing action or unreachable menu: {context}");

            // The three core actions always stay inline. Reserve all Auto columns at their maximum.
            var strip = 3 + (layout.Wide ? 0 : 1) +
                new[] { layout.PopOut, layout.FullScreen, layout.Disconnect }.Count(action => action == Inline);
            var used = layout.Padding * 2 + strip * layout.ButtonWidth + (strip - 1) * layout.Spacing
                + 24 + layout.TitleGap
                + (layout.Promote == Inline ? (layout.Wide ? 76 : 28) + layout.TitleGap : 0)
                + (layout.Wide ? 76 + layout.TitleGap : 0);
            var titleRoom = width - used;
            if (layout.ButtonWidth != (width >= 500 ? 34 : width < 136 ? 24 : 28) ||
                titleRoom < (layout.Wide ? 50 : layout.Narrow ? 0 : 29))
                throw new InvalidOperationException($"Invalid toolbar budget ({used} DIP): {context}");
        }
        return Task.CompletedTask;
    }
}
