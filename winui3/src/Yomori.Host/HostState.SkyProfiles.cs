using System.Diagnostics;
using System.Text.Json;
using Yomori.Contracts;

namespace Yomori.Host;

internal sealed partial class HostState
{
    private static bool SkyEditor(int peer)
    {
        if (peer <= 0) return false;
        try
        {
            using var ui = Process.GetProcessById(peer);
            var expected = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Yomori.exe"));
            return string.Equals(ui.MainModule?.FileName, expected, StringComparison.OrdinalIgnoreCase) && !ui.HasExited;
        }
        catch (Exception) { return false; }
    }

    private static bool ValidSkyProfileEdit(Command c, int peer) =>
        c.Name is { Length: > 0 and <= SkyProfileEdit.MaxLength } && c.Version is { Length: > 0 } &&
        c == new Command("profile", c.Operation, c.Revision, "sky-profile", c.Name, Version: c.Version) && SkyEditor(peer);

    private Reply ReadSkyProfiles(Guid id, Command c, int peer)
    {
        if (c != new Command("sky-profiles", Revision: c.Revision, Offset: c.Offset, Version: c.Version) || !SkyEditor(peer))
            return Failure(id, "denied", "sky", "无法确认窗口配置请求。", "请在原窗口重新核对。");
        if (_maintenance || _blocked || ShuttingDown) return Busy(id);
        try
        {
            if (c.Version == _config.Version && c.Revision == _calendar.Revision)
            {
                using var pin = _config.PinCurrent();
                var page = _config.ReadSkyProfiles(c.Offset);
                var body = JsonSerializer.Serialize(page);
                if (body.Length <= 65536) return new(id, Position, SkyProfilesChunk: body);
            }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException) { }
        return Failure(id, "stale", "sky", "窗口配置不可用或已更改。", "请刷新后重新核对。");
    }
}
