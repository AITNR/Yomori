using System.Text.RegularExpressions;

namespace Yomori.Modules.Extensions;

internal static class ExtensionPaths
{
    // 清单使用 / 分隔。逐段白名单同时排除空段、.、..、盘符、反斜杠、数据流和末尾的点或空格。
    private static readonly Regex Segment = new(@"\A[A-Za-z0-9_-]+(?:\.[A-Za-z0-9_-]+)*\z", RegexOptions.NonBacktracking);
    private static readonly Regex Device = new(@"\A(?:CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(?:\.|\z)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    internal static bool IsSegment(string name) => name is { Length: > 0 and <= 96 } &&
        Segment.IsMatch(name) && !Device.IsMatch(name);

    internal static bool IsResource(string path) => path is { Length: > 0 and <= 240 } &&
        path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
        !path.Equals(ExtensionContract.ManifestName, StringComparison.OrdinalIgnoreCase) &&
        path.Split('/').All(IsSegment);
}
