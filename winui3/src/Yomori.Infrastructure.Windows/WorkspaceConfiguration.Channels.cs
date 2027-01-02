using System.Text.Json;
using System.Text.Json.Nodes;
using Yomori.Contracts;
using Yomori.UseCases.Configuration;
using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Editing;

namespace Yomori.Backend.Windows;

public sealed partial class WorkspaceConfiguration
{
    public ChannelDetails ReadChannelDetails() => new(_value.Rdp.Channels.Select(c =>
        new ChannelDetail(c.Id, c.BridgePath, c.InputLocked, c.AllInputLocked)).ToArray(),
        NeverExpires: _value.Rdp.ChannelPasswordNeverExpires);

    public string ChannelDirectory(string channel, string? proposed = null)
    {
        CheckCurrent();
        var item = _value.Rdp.Channels.Single(c => c.Id == channel);
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(RdpChannelPaths.BridgeRoot()));
        string raw = proposed ?? item.BridgePath;
        if (raw.Length > 0 && (!Path.IsPathFullyQualified(raw) || raw.Any(char.IsControl)))
            throw new InvalidOperationException("桥目录必须使用绝对路径。");
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(RdpChannelPaths.Resolve(raw, item.User, root)));
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            path[root.Length..].Contains(':')) throw new InvalidOperationException("桥目录必须位于应用的通道目录内。");
        for (DirectoryInfo? part = new(path); part != null; part = part.Parent)
            Workspace.CheckPath(part.FullName);
        return path;
    }

    // Preserve unknown preferences, including the two independent lock flags. A projected
    // effective lock may also be inherited from a second channel targeting the same account.
    public void EditChannelField(string channel, ChannelAction action, Action committed)
    {
        CheckCurrent();
        var old = _value.Rdp.Channels.Single(c => c.Id == channel);
        using (ChannelRemovalFiles.LockSettings(_manager.ConfigPath))
        {
            var source = Capture();
            if (source.Digest != Version || ChannelRemovalFiles.Pending(_manager.ConfigPath))
                throw new InvalidOperationException("通道配置已改变。");
            var root = source.ParseObject();
            var row = root["rdp"]!["channels"]!.AsArray().OfType<JsonObject>().Single(r => r["id"]?.GetValue<string>() == channel);
            if (action.Kind == "bridge" && action.Bridge is { } path)
            {
                if (old.Enabled || _listeners?.All.Any(a => a.Channel == channel) == true)
                    throw new InvalidOperationException("请先停用通道并关闭监听。");
                row["bridge_path"] = path.Length == 0 ? "" : ChannelDirectory(channel, path);
            }
            else if (action.Kind is "input-lock" or "all-input-lock" && action.Locked.HasValue)
                row[action.Kind == "input-lock" ? "input_locked" : "all_input_locked"] = action.Locked.Value;
            else throw new InvalidOperationException("通道字段无效。");
            LegacyQueueSource.AtomicWrite(_manager.ConfigPath, JsonSerializer.SerializeToUtf8Bytes(root), source.IsCurrent);
            committed();
        }
        Reload();
    }
}
