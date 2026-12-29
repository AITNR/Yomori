using System;
using System.Collections.Generic;
using Yomori.Models;
using Yomori.Modules.ScriptAdapters.Contracts;

namespace Yomori.Modules.ScriptAdapters.BuiltIns.BetterGI;

/// <summary>BetterGI 的内置识别描述。匹配只读输入，创建仍委托现有解析器。</summary>
public static class BetterGIAdapterDescriptor
{
    public const string AdapterId = "bgi";

    private static readonly string[] Entries = { "BetterGI.exe" };

    /// <summary>供目录和离线测试使用的单处显式登记描述。</summary>
    public static AdapterDescriptor Description { get; } = new(
        AdapterId,
        Array.AsReadOnly(new MatchRule[]
        {
            new("preset", 0, MatchesPreset),
            new("entry", 1, MatchesEntry),
            new("log-path", 2, MatchesLogPath),
        }),
        static () => new BetterGILogAdapter(),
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
        var pattern = input.OtherHints.Count > 0
            ? (input.OtherHints[0] ?? string.Empty).Trim()
            : string.Empty;
        return path.IndexOf("BetterGI", StringComparison.OrdinalIgnoreCase) >= 0 ||
               path.IndexOf("better-genshin-impact", StringComparison.OrdinalIgnoreCase) >= 0 ||
               pattern.IndexOf("better-genshin-impact", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    /// <summary>保留旧的两条头行加一条正文、且排除三月七标准行的内容探测。</summary>
    public static bool Probe(IReadOnlyList<string> lines)
    {
        if (lines is null || lines.Count == 0) return false;

        var headers = 0;
        var bodies = 0;
        var hasMarch7thStandard = false;
        foreach (var line in lines)
        {
            if (line is null) continue;
            if (March7thGrammar.IsForeignFamily(line) || BetterGIGrammar.IsForeignFamily(line)) return false;
            if (March7thGrammar.StandardLine.IsMatch(line)) hasMarch7thStandard = true;

            var header = BetterGIGrammar.HeaderLine.Match(line);
            if (header.Success &&
                header.Groups["mod"].Value.IndexOf(
                    BetterGIGrammar.ModulePrefix, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                headers++;
            }
            else if (line.Trim().Length > 0 && !BetterGIGrammar.IsSeparator(line))
            {
                bodies++;
            }
        }

        return headers >= 2 && bodies >= 1 && !hasMarch7thStandard;
    }

    private static string FileNameOf(string value)
    {
        if (value.Length == 0) return string.Empty;
        var cut = value.LastIndexOfAny(new[] { '\\', '/' });
        return cut >= 0 ? value[(cut + 1)..].Trim() : value;
    }
}
