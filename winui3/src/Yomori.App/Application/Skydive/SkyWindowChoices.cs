using Yomori.Models;
using Yomori.Services;

namespace Yomori.UseCases.Skydive;

internal static class SkyWindowChoices
{
    internal static bool MayStart(CodexWindow window, SkydiveConfig config, bool external, bool otherWork) =>
        config.Enabled && (!window.Controlled || config.ControlEnabled) && window.Target.Current &&
        (!external && window.Controlled || !otherWork && !window.ReferenceExpired) &&
        (!external || config.ExternalEnabled && window.Controlled && !window.Monitor);

    internal static string? Restriction(CodexWindow window, bool locked) => window switch
    {
        { Controlled: true, Foreground: false } => "请先将目标切到副会话前台",
        { Controlled: false, IsProbe: false } => "请在设置中允许普通目标",
        _ when SkyStopTrace.Blocked(window.Controlled, locked, false) => "专用探针要求解除人工输入锁",
        _ => null
    };

    internal static IEnumerable<CodexWindow> Candidates(IEnumerable<CodexWindow> rows, bool enabled, bool includeDesktop)
    {
        foreach (var row in rows.OrderByDescending(w => w.Foreground))
        {
            if (!enabled || row.IsProbe) { yield return row; continue; }
            yield return row with { Scope = SkyScope.Window };
            if (includeDesktop && row.Foreground)
                yield return row with { Scope = SkyScope.SessionDesktop, Label = $"整屏 · 仅控制 {row.Exe}" };
        }
    }
}
