using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yomori.Contracts;
using Yomori.Services;

namespace Yomori.Backend.Windows;

public sealed partial class WorkspaceConfiguration
{
    // Keep these five display values outside config.json. Its exact bytes, including legacy
    // window settings and unknown fields, remain the authority for every execution check.
    private sealed record SavedPlacement(Guid Revision, int? X, int? Y, int Width, int Height, bool Maximized);
    private string PlacementPath => Path.Combine(Path.GetDirectoryName(_manager.ConfigPath)!, "window-placement.json");
    private const string UnreadablePlacement = "unavailable";

    private static bool ValidPlacement(int? x, int? y, int width, int height) =>
        x is null or >= -32768 and <= 32768 && y is null or >= -32768 and <= 32768 &&
        width is >= 0 and <= 65535 && height is >= 0 and <= 65535;

    private WindowPreferences WithWindowPlacement(WindowPreferences legacy)
    {
        try
        {
            Workspace.CheckPath(PlacementPath);
            using var file = File.OpenRead(PlacementPath);
            if (file.Length is < 1 or > 512) throw new InvalidDataException();
            var bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            var saved = JsonSerializer.Deserialize<SavedPlacement>(bytes);
            // Only accept the exact writer format. Missing, duplicate or additional fields
            // must never be read as defaults or overwritten by an automatic placement save.
            if (saved == null || saved.Revision == Guid.Empty || !ValidPlacement(saved.X, saved.Y, saved.Width, saved.Height) ||
                !bytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(saved))) throw new InvalidDataException();
            return legacy with { X = saved.X, Y = saved.Y, Width = saved.Width, Height = saved.Height,
                Maximized = saved.Maximized, PlacementVersion = Convert.ToHexString(SHA256.HashData(bytes)) };
        }
        catch (FileNotFoundException) { return legacy; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            return legacy with { PlacementVersion = UnreadablePlacement };
        }
    }

    private FileStream HoldWindowLock()
    {
        try { return ChannelRemovalFiles.LockSettings(_manager.ConfigPath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("窗口偏好正在使用或不可写，请刷新后重试。");
        }
    }

    // Called inside the normal profile writer lock. Return true only when no config write
    // is needed. A mixed edit cannot be committed atomically across the two files.
    private bool SaveWindowEdit(JsonObject root, string? json)
    {
        try
        {
            var next = ParseWindow(json);
            var fields = new LegacyQueueSource("", Encoding.UTF8.GetBytes(json!)).ParseObject();
            if (!JsonNode.DeepEquals(fields, JsonSerializer.SerializeToNode(next))) throw new InvalidDataException();
            var current = Window;
            if (next.PlacementVersion != current.PlacementVersion)
                throw new InvalidOperationException("窗口位置已改变，请刷新后再保存。");
            bool moved = (next.X, next.Y, next.Width, next.Height, next.Maximized) !=
                         (current.X, current.Y, current.Width, current.Height, current.Maximized);
            var other = next with { X = current.X, Y = current.Y, Width = current.Width, Height = current.Height,
                Maximized = current.Maximized, SurfaceSlotOrder = current.SurfaceSlotOrder, SurfaceLayoutRatios = current.SurfaceLayoutRatios };
            if (other != current || !next.SurfaceSlotOrder.SequenceEqual(current.SurfaceSlotOrder) ||
                next.SurfaceLayoutRatios.Count != current.SurfaceLayoutRatios.Count ||
                next.SurfaceLayoutRatios.Any(p => !current.SurfaceLayoutRatios.TryGetValue(p.Key, out var ratio) || p.Value != ratio))
            {
                if (moved) throw new InvalidOperationException("请分别保存窗口位置和其他偏好。");
                EditWindow(root, next);
                return false;
            }
            if (!moved) return true;
            if (current.PlacementVersion == UnreadablePlacement)
                throw new InvalidOperationException("窗口位置记录无法核实，已保留原文件。");
            using var pin = PinCurrent();
            var saved = new SavedPlacement(Guid.NewGuid(), next.X, next.Y, next.Width, next.Height, next.Maximized);
            LegacyQueueSource.AtomicWrite(PlacementPath, JsonSerializer.SerializeToUtf8Bytes(saved),
                () => Window.PlacementVersion == current.PlacementVersion);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            // A failed placement write is a rejected preference, never an uncertain execution.
            throw new InvalidOperationException("窗口偏好无效或无法保存，请核对原记录及文件权限。");
        }
    }
}
