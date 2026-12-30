using System;
using System.Collections.Generic;
using Yomori.Models;
using Yomori.Modules.ScriptAdapters.Contracts;

namespace Yomori.Modules.ScriptAdapters.BuiltIns.MaaBbb;

/// <summary>MAA_bbb（识宝小助手）前端日志的显式识别描述。</summary>
public static class MaaBbbAdapterDescriptor
{
    public const string AdapterId = "maabbb";

    private static readonly string[] Entries =
    {
        "mab.exe",
        "Maa_bbb.exe",
    };

    /// <summary>只登记前端日志分支。内核日志分支由 MaaEnd 描述复用 MaaEnd 工厂。</summary>
    public static AdapterDescriptor Description { get; } = new(
        AdapterId,
        Array.AsReadOnly(new MatchRule[]
        {
            new("preset", 210, input => MatchesPreset(input) && !PrefersMaafwKernel(input)),
            new("entry", 211, input => MatchesEntry(input) && !PrefersMaafwKernel(input)),
            new("log-path", 212, input => MatchesLogPath(input) && !PrefersMaafwKernel(input)),
        }),
        static () => new MaaBbbLogAdapter(),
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
        if (name.Length == 0) return false;
        foreach (var candidate in Entries)
        {
            if (string.Equals(name, candidate, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    public static bool MatchesLogPath(MatchInput input)
    {
        var path = (input.LogPath ?? string.Empty).Trim();
        return path.Length > 0 && path.IndexOf("Maa_bbb", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    /// <summary>保留旧的文件名优先、混合模式优先 GUI 的 MaaFW 分流规则。</summary>
    public static bool PrefersMaafwKernel(MatchInput input)
    {
        var path = (input.LogPath ?? string.Empty).Trim();
        var pattern = input.OtherHints.Count > 0
            ? (input.OtherHints[0] ?? string.Empty).Trim()
            : string.Empty;

        var file = FileNameOf(path);
        if (string.Equals(file, "maafw.log", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(file, "maa.log", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (pattern.Length == 0 || pattern.IndexOf("gui.log", StringComparison.OrdinalIgnoreCase) >= 0)
            return false;

        return pattern.IndexOf("maafw.log", StringComparison.OrdinalIgnoreCase) >= 0 ||
               pattern.IndexOf("maa.log", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static string FileNameOf(string value)
    {
        if (value.Length == 0) return string.Empty;
        var cut = value.LastIndexOfAny(new[] { '\\', '/' });
        return cut >= 0 ? value[(cut + 1)..].Trim() : value;
    }
}
