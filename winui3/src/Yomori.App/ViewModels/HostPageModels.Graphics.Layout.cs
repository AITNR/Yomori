using Yomori.Contracts;
using Yomori.Models;

namespace Yomori.ViewModels;

internal sealed partial class HostPageModels
{
    private WindowPreferences? GraphicsLayout => GraphicsSnapshot?.Profile?.Window;
    private async Task<bool> SaveGraphicsLayoutAsync(Func<WindowPreferences, WindowPreferences?> edit)
    {
        var saved = false;
        await GuardGraphicsAsync(async () =>
        {
            if (GraphicsLayout is not { } baseline || edit(baseline) is not { } next)
                throw new InvalidOperationException("画面布局或通道已改变，请刷新后重新操作。");
            saved = await SaveWindowAsync(baseline, next);
        });
        return saved;
    }
    int IRdpChannelPage.RdpChannelEventsWidth => GraphicsLayout?.ChannelEventsWidth ?? 360;
    Task<bool> IRdpChannelPage.SaveEventsWidthAsync(int width) => SaveGraphicsLayoutAsync(p => p with { ChannelEventsWidth = width });
    string IMultiViewPage.RdpSurfaceLayoutMode => WindowConfig.NormalizeSurfaceLayoutMode(GraphicsLayout?.SurfaceLayoutMode ?? WindowConfig.SurfaceLayoutMain);
    string IMultiViewPage.RdpSurfaceMainChannel => GraphicsLayout?.SurfaceMainChannel ?? "";
    SurfacePageOrder IMultiViewPage.CaptureRdpSurfaceOrder(string layout) => new(GraphicsLayout?.SurfaceSlotOrder ?? [],
        layout == WindowConfig.SurfaceLayoutMain ? GraphicsLayout?.SurfaceMainChannel ?? "" : null);
    double? IMultiViewPage.ReadRdpSurfaceLayoutRatio(string layout, string axis) =>
        GraphicsLayout?.SurfaceLayoutRatios.TryGetValue($"{layout}:{axis}", out var ratio) == true ? ratio : null;
    Task<bool> IMultiViewPage.SaveLayoutAsync(string mode) => SaveGraphicsLayoutAsync(p => p with { SurfaceLayoutMode = WindowConfig.NormalizeSurfaceLayoutMode(mode) });
    Task<bool> IMultiViewPage.SaveMainAsync(string id) => SaveGraphicsLayoutAsync(p => GraphicsIds.Contains(id) ? p with { SurfaceMainChannel = id } : null);
    Task<bool> IMultiViewPage.SaveRatioAsync(string layout, string axis, double ratio) => SaveGraphicsLayoutAsync(p =>
        p with { SurfaceLayoutRatios = new Dictionary<string, double>(p.SurfaceLayoutRatios) { [$"{layout}:{axis}"] = ratio } });
    Task<bool> IMultiViewPage.SwapAsync(string layout, int pageSize, int pageIndex, IReadOnlyList<string> visible, int from, int to) =>
        SaveGraphicsLayoutAsync(p => ((IMultiViewPage)this).CaptureRdpSurfaceOrder(layout).Exchange(GraphicsIds, pageSize, pageIndex, visible, from, to)
            is { } result ? p with { SurfaceSlotOrder = result.Order.ToArray(), SurfaceMainChannel = result.NewMain ?? p.SurfaceMainChannel } : null);
}
