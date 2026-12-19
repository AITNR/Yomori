using System;
using System.Text.RegularExpressions;

namespace Yomori.Models;

internal static class StartupClickWindowTitle
{
    // Require a version-like token. Digits in product names (M9A, Windows 11) are significant.
    private static readonly Regex Version = new(
        @"(?<![\p{L}\p{N}])(?:(?:(?:version|ver\.?|版本)\s*[:：]?\s*|v)\d+(?:\.\d+){0,3}|\d+(?:\.\d+){1,3})(?:[-.]?(?:alpha|beta|rc|preview|dev|pre|nightly)(?:[.-]?\d+)?)?(?:\+[a-z0-9.-]+)?(?![\p{L}\p{N}])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Build = new(@"(?<![\p{L}\p{N}])(?:build|构建)\s*[:：#]?\s*\d+(?![\p{L}\p{N}])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex DateTime = new(@"(?<!\d)\d{4}[-/.]\d{1,2}[-/.]\d{1,2}(?:[ T]+\d{1,2}:\d{2}(?::\d{2})?)?(?!\d)|(?<!\d)\d{1,2}:\d{2}(?::\d{2})?(?!\d)");
    private static readonly Regex EmptyBrackets = new(@"\[\s*\]|\(\s*\)|【\s*】|（\s*）");
    private static readonly Regex Separators = new(@"\s*[-–—|｜·]+\s*|\s+");

    internal static string Normalize(string? title)
    {
        var stable = DateTime.Replace(title ?? string.Empty, " ");
        stable = Build.Replace(stable, " ");
        stable = Version.Replace(stable, " ");
        stable = EmptyBrackets.Replace(stable, " ");
        return Separators.Replace(stable, " ").Trim();
    }

    internal static string ClassKey(string? windowClass)
    {
        var value = windowClass?.Trim() ?? string.Empty;
        // WPF registers HwndWrapper[app;thread;guid] for each new window instance.
        if (!value.StartsWith("HwndWrapper[", StringComparison.Ordinal) || !value.EndsWith("]", StringComparison.Ordinal))
            return value;
        var separator = value.LastIndexOf(';');
        return value.IndexOf(';') < separator
            && Guid.TryParseExact(value.Substring(separator + 1, value.Length - separator - 2), "D", out _)
            ? value.Substring(0, separator) + "]" : value;
    }

    internal static bool Matches(string? title, string keywords) => keywords.Length > 0
        && Normalize(title).IndexOf(keywords, StringComparison.OrdinalIgnoreCase) >= 0;
}
