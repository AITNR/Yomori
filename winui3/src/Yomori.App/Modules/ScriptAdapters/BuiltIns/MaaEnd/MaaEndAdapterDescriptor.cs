using System;
using Yomori.Models;
using Yomori.Modules.ScriptAdapters.BuiltIns.MaaBbb;
using Yomori.Modules.ScriptAdapters.Contracts;

namespace Yomori.Modules.ScriptAdapters.BuiltIns.MaaEnd;

/// <summary>MaaEnd 与其复用的 MAA_bbb MaaFW 内核日志的显式识别描述。</summary>
public static class MaaEndAdapterDescriptor
{
    public const string AdapterId = "maaend";

    /// <summary>
    /// MaaEnd 只认自身三类线索。MAA_bbb 内核日志的三条规则放在同一工厂下，
    /// 复现旧注册表中“命中 MAA_bbb 后按日志文件分流到 MaaEnd”的行为。
    /// </summary>
    public static AdapterDescriptor Description { get; } = new(
        AdapterId,
        Array.AsReadOnly(new MatchRule[]
        {
            new("preset", 100, MatchesPreset),
            new("entry", 101, MatchesEntry),
            new("log-path", 102, MatchesLogPath),
            new("maabbb-preset-kernel", 200, input => MaaBbbAdapterDescriptor.MatchesPreset(input) && MaaBbbAdapterDescriptor.PrefersMaafwKernel(input)),
            new("maabbb-entry-kernel", 201, input => MaaBbbAdapterDescriptor.MatchesEntry(input) && MaaBbbAdapterDescriptor.PrefersMaafwKernel(input)),
            new("maabbb-log-path-kernel", 202, input => MaaBbbAdapterDescriptor.MatchesLogPath(input) && MaaBbbAdapterDescriptor.PrefersMaafwKernel(input)),
        }),
        static () => new MaaEndLogAdapter(),
        Probe: null);

    public static bool MatchesPreset(MatchInput input)
    {
        var text = (input.PresetId ?? string.Empty).Trim();
        if (text.Length == 0) return false;
        var head = text.Split(':')[0].Trim();
        return string.Equals(head, AdapterId, StringComparison.OrdinalIgnoreCase);
    }

    public static bool MatchesEntry(MatchInput input)
    {
        var name = FileNameOf((input.Entry ?? string.Empty).Trim());
        return string.Equals(name, "MaaEnd.exe", StringComparison.OrdinalIgnoreCase);
    }

    public static bool MatchesLogPath(MatchInput input)
    {
        var path = (input.LogPath ?? string.Empty).Trim();
        return path.Length > 0 && path.IndexOf("MaaEnd", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static string FileNameOf(string value)
    {
        if (value.Length == 0) return string.Empty;
        var cut = value.LastIndexOfAny(new[] { '\\', '/' });
        return cut >= 0 ? value[(cut + 1)..].Trim() : value;
    }
}
