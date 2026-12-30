using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Yomori.Models;
using Yomori.Modules.ScriptAdapters.Contracts;

namespace Yomori.Modules.ScriptAdapters.BuiltIns.March7th;

/// <summary>March7thAssistant / March7th Launcher 的显式识别描述。</summary>
public static class March7thAdapterDescriptor
{
    public const string AdapterId = "m7a";

    private static readonly string[] Entries =
    {
        "March7th Launcher.exe",
        "March7th Assistant.exe",
    };

    private static readonly Regex LogPattern = new(
        @"^20\?\?-\?\?-\?\?\.log$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>供目录和离线测试使用的单处显式登记描述。</summary>
    public static AdapterDescriptor Description { get; } = new(
        AdapterId,
        Array.AsReadOnly(new MatchRule[]
        {
            new("preset", -30, MatchesPreset),
            new("entry", -29, MatchesEntry),
            new("log-path", -28, MatchesLogPath),
        }),
        static () => new March7thLogAdapter(),
        Probe);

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
        if (path.Length == 0 || path.IndexOf("March7thAssistant", StringComparison.OrdinalIgnoreCase) < 0)
            return false;

        var pattern = input.OtherHints.Count > 0
            ? (input.OtherHints[0] ?? string.Empty).Trim()
            : string.Empty;
        return pattern.Length == 0 || LogPattern.IsMatch(pattern);
    }

    /// <summary>保留旧的标准行加框线/标题/完成线组合探针和外族排除边界。</summary>
    public static bool Probe(IReadOnlyList<string> lines)
    {
        if (lines is null || lines.Count == 0) return false;

        var hasStandard = false;
        var hasFrame = false;
        foreach (var line in lines)
        {
            if (line is null) continue;
            if (March7thGrammar.IsForeignFamily(line) || BetterGIGrammar.IsForeignFamily(line)) return false;
            if (!hasStandard && March7thGrammar.StandardLine.IsMatch(line)) hasStandard = true;
            if (!hasFrame &&
                (March7thGrammar.BoxRule.IsMatch(line) ||
                 March7thGrammar.BoxTitle.IsMatch(line) ||
                 March7thGrammar.DoneRule.IsMatch(line)))
            {
                hasFrame = true;
            }
        }

        return hasStandard && hasFrame;
    }

    private static string FileNameOf(string value)
    {
        if (value.Length == 0) return string.Empty;
        var cut = value.LastIndexOfAny(new[] { '\\', '/' });
        return cut >= 0 ? value[(cut + 1)..].Trim() : value;
    }
}
