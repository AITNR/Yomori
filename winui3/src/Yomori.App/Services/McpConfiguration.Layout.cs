using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

internal static partial class McpConfiguration
{
    internal sealed record Appearance(string theme, string backdrop, int backdrop_opacity)
    {
        internal static Appearance Capture(AppConfig config) => new(config.Theme,
            WindowBackdrops.Normalize(config.Backdrop), WindowBackdrops.NormalizeOpacity(config.BackdropOpacity));

        internal void ApplyTo(AppConfig config)
        {
            config.Theme = theme;
            config.Backdrop = backdrop;
            config.BackdropOpacity = backdrop_opacity;
        }
    }

    internal static Appearance? PatchAppearance(Appearance current, JsonElement patch)
    {
        if (!Fields(patch, "theme", "backdrop", "backdrop_opacity") || !patch.EnumerateObject().Any()) return null;
        var (theme, backdrop, opacity) = current;
        if (patch.TryGetProperty("theme", out _))
        {
            var requested = Text(patch, "theme");
            if (requested is null || !AppConfig.ThemeItems.Any(item => item.Key == requested)) return null;
            theme = requested;
        }
        if (patch.TryGetProperty("backdrop", out _))
        {
            var requested = Text(patch, "backdrop");
            if (requested is null || !WindowBackdrops.Items.Any(item => item.Key == requested)) return null;
            backdrop = requested;
        }
        return Number(patch, "backdrop_opacity", WindowBackdrops.MinOpacity, WindowBackdrops.MaxOpacity, ref opacity)
            ? new(theme, backdrop, opacity) : null;
    }

    internal sealed record Notifications(bool notify_on_task_done, bool notify_on_channel_done, bool notify_on_all_done)
    {
        internal static Notifications Capture(RdpConfig config)
            => new(config.NotifyOnTaskDone, config.NotifyOnChannelDone, config.NotifyOnAllDone);

        internal void ApplyTo(RdpConfig config)
        {
            config.NotifyOnTaskDone = notify_on_task_done;
            config.NotifyOnChannelDone = notify_on_channel_done;
            config.NotifyOnAllDone = notify_on_all_done;
        }
    }

    internal static Notifications? PatchNotifications(Notifications current, JsonElement patch)
    {
        if (!Fields(patch, "notify_on_task_done", "notify_on_channel_done", "notify_on_all_done")
            || !patch.EnumerateObject().Any()) return null;
        var (task, channel, all) = current;
        return Boolean(patch, "notify_on_task_done", ref task) && Boolean(patch, "notify_on_channel_done", ref channel)
            && Boolean(patch, "notify_on_all_done", ref all) ? new(task, channel, all) : null;
    }

    internal sealed record Layout(string mode, string main_channel_id, string[] slot_order, SortedDictionary<string, double> ratios)
    {
        internal static Layout Capture(WindowConfig window) => new(
            WindowConfig.NormalizeSurfaceLayoutMode(window.SurfaceLayoutMode), window.SurfaceMainChannel,
            window.SurfaceSlotOrder.ToArray(), new(window.SurfaceLayoutRatios
                .Where(p => KnownRatio(p.Key) && p.Value is >= 0.05 and <= 0.95)
                .ToDictionary(p => p.Key, p => p.Value), StringComparer.Ordinal));

        internal void ApplyTo(WindowConfig window)
        {
            window.SurfaceLayoutMode = mode;
            window.SurfaceMainChannel = main_channel_id;
            window.SurfaceSlotOrder = slot_order.ToList();
            window.SurfaceLayoutRatios = window.SurfaceLayoutRatios.Where(p => !KnownRatio(p.Key))
                .Concat(ratios).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        }
    }

    private static bool KnownMode(string? mode) => mode is WindowConfig.SurfaceLayoutAuto or WindowConfig.SurfaceLayoutGrid
        or WindowConfig.SurfaceLayoutMain or WindowConfig.SurfaceLayoutLeftRight
        or WindowConfig.SurfaceLayoutTopBottom or WindowConfig.SurfaceLayoutFree;

    private static bool KnownRatio(string entry) => entry.Split(':') is [var mode, "vertical" or "horizontal"] && KnownMode(mode);

    internal static Layout? PatchLayout(Layout current, JsonElement patch, IReadOnlyList<RdpChannel> channels)
    {
        if (!Fields(patch, "mode", "main_channel_id", "slot_order", "ratios") || !patch.EnumerateObject().Any())
            return null;
        var (mode, main, slots, oldRatios) = current;
        if (patch.TryGetProperty("mode", out _))
        {
            var requested = Text(patch, "mode");
            if (!KnownMode(requested)) return null;
            mode = requested!;
        }
        if (patch.TryGetProperty("main_channel_id", out _))
        {
            var id = Text(patch, "main_channel_id");
            if (id is null || (id.Length > 0 && FindExact(channels, id, c => c.Id) is null)) return null;
            main = id;
        }
        if (patch.TryGetProperty("slot_order", out var order))
        {
            if (order.ValueKind != JsonValueKind.Array || order.GetArrayLength() > 128) return null;
            var ids = order.EnumerateArray().Select(row => row.ValueKind == JsonValueKind.String ? row.GetString() : null).ToArray();
            if (ids.Any(id => FindExact(channels, id, c => c.Id) is null) ||
                ids.Distinct(StringComparer.OrdinalIgnoreCase).Count() != ids.Length) return null;
            slots = ids.Select(id => id!).ToArray();
        }
        var ratios = new SortedDictionary<string, double>(oldRatios, StringComparer.Ordinal);
        if (patch.TryGetProperty("ratios", out var updates))
        {
            if (updates.ValueKind != JsonValueKind.Object) return null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var update in updates.EnumerateObject())
            {
                if (!KnownRatio(update.Name) || !seen.Add(update.Name) || update.Value.ValueKind != JsonValueKind.Number
                    || !update.Value.TryGetDouble(out var ratio) || !double.IsFinite(ratio)
                    || ratio is < 0.05 or > 0.95) return null;
                ratios[update.Name] = ratio;
            }
        }
        return new(mode, main, slots, ratios);
    }
}
