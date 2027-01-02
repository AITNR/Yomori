using Yomori.Contracts;
using Yomori.Models;

namespace Yomori.Backend.Windows;

public sealed partial class WorkspaceConfiguration
{
    public SkyProfilesPage ReadSkyProfiles(int offset)
    {
        var sky = _value.Skydive;
        if (!sky.Enabled || sky.Profiles.Count > SkyProfilesPage.Maximum || offset < 0 ||
            offset % SkyProfilesPage.PageSize != 0 || (offset > 0 && offset >= sky.Profiles.Count))
            throw new InvalidOperationException("窗口配置不可用，请重新核对。");
        return new(Version, offset, sky.Profiles.Count, sky.DriveProfileId,
            sky.Profiles.Skip(offset).Take(SkyProfilesPage.PageSize).Select(p => new SkyWindowProfile(
                p.Id, p.Name, p.ChannelId, p.ProcessExe, p.Strategy, p.Horizontal, p.Vertical,
                p.Invert, p.InstructionTemplate)).ToArray());
    }

    private static void EditSkyProfile(AppConfig next, string? name)
    {
        var edit = SkyProfileEdit.Parse(name);
        var sky = next.Skydive;
        if (!sky.Enabled) throw new InvalidOperationException("请先开启 Skydive。");
        int index = sky.Profiles.FindIndex(p => p.Id == edit.Id);
        if (edit.Value is not { } value)
        {
            if (index < 0) throw new InvalidOperationException("配置已变化，请刷新后重新选择。");
            sky.Profiles.RemoveAt(index);
            if (sky.DriveProfileId == edit.Id) sky.DriveProfileId = "";
            return;
        }
        if (value.Name is not { Length: > 0 and <= 64 } || value.Name.Trim() != value.Name || value.Name.Any(char.IsControl) ||
            value.Channel is not { Length: > 0 and <= 160 } ||
            next.Rdp.Channels.Count(c => c.Id == value.Channel && RdpTargets.IsLocal(c.Host)) != 1 ||
            value.Program != "" && !SkydiveConfig.ValidExe(value.Program) || value.Template is not { Length: <= 800 } ||
            value.Template.Any(char.IsControl) || value.Strategy is not ("auto" or "absolute" or "relative") ||
            value.Horizontal is < 10 or > 200 || value.Vertical is < 10 or > 200 ||
            value.Program == "" && (value.Horizontal != 100 || value.Vertical != 100 || value.Invert) ||
            index < 0 && sky.Profiles.Count >= SkyProfilesPage.Maximum ||
            sky.Profiles.Any(p => p.Id != edit.Id && (p.Id.Equals(edit.Id, StringComparison.OrdinalIgnoreCase) ||
                p.Name.Equals(value.Name, StringComparison.OrdinalIgnoreCase))))
            throw new InvalidOperationException("请核对本机通道、配置名称、进程和输入参数。指令最多 800 字且不含控制字符。");
        var saved = (index < 0 ? new SkydiveProfile { Id = edit.Id } : sky.Profiles[index]) with
        {
            Name = value.Name, ChannelId = value.Channel, ProcessExe = value.Program, Strategy = value.Strategy,
            Horizontal = value.Horizontal, Vertical = value.Vertical, Invert = value.Invert, InstructionTemplate = value.Template
        };
        if (index < 0) sky.Profiles.Add(saved); else sky.Profiles[index] = saved;
        if (value.Template.Length > 0) sky.DriveProfileId = edit.Id;
        else if (sky.DriveProfileId == edit.Id) sky.DriveProfileId = "";
    }
}
