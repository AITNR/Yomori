using System;
using Yomori.Models;

namespace Yomori.Services;

/// <summary>
/// 统一解析 MAS 任务插件：旧任务和官方受信插件继续走 MasComponents 的受信清单与准入；
/// 社区任务只按显式 community: 引用和任务固定的 wheel 摘要解析本机社区存储，不参与官方校验。
/// </summary>
internal static class MasPluginResolver
{
    internal static bool IsCommunity(string? plugin) => MasCommunity.IsReference(plugin);
    internal static bool IsCommunity(TaskConfig task) => task.MasPlugin is not null && IsCommunity(task.MasPlugin);

    /// <summary>社区任务必须带创建时固定的 wheel 摘要，不从插件中心最新版本漂移。</summary>
    internal static MasComponents.Package? Resolve(TaskConfig task, bool remote) =>
        Resolve(task.MasPlugin, task.MasCommunityHash, remote);

    internal static MasComponents.Package? Resolve(string? plugin, string? communityHash, bool remote)
    {
        if (MasCommunity.TryGetReferencePackage(plugin, out var package))
        {
            if (remote || string.IsNullOrWhiteSpace(communityHash)) return null;
            return MasCommunity.TryFindInstalled(package, communityHash, out var resolved, out _, out _)
                ? resolved
                : null;
        }
        var name = (plugin ?? string.Empty).Trim();
        if (name.Length == 0) return null;
        return remote
            ? MasComponents.FindTarget(name)
            : MasComponents.Find(name) ?? MasComponents.FindTarget(name);
    }

    internal static (string ScriptType, MasEditorSchema Schema)? ResolveProfileSchema(TaskConfig task) =>
        ResolveProfileSchema(task.MasPlugin, task.MasCommunityHash);

    internal static (string ScriptType, MasEditorSchema Schema)? ResolveProfileSchema(string? plugin,
        string? communityHash)
    {
        if (MasCommunity.TryGetReferencePackage(plugin, out var package))
        {
            if (string.IsNullOrWhiteSpace(communityHash) ||
                !MasCommunity.TryFindInstalled(package, communityHash, out var resolved, out _, out _) ||
                resolved.Editor is not { } editor || string.IsNullOrWhiteSpace(resolved.ScriptType))
                return null;
            return (resolved.ScriptType, editor);
        }
        var name = (plugin ?? string.Empty).Trim();
        if (name.Length == 0) return null;
        var component = MasComponents.Find(name) ?? MasComponents.FindTarget(name);
        if (component is null) return null;
        return (component.ScriptType, component.Editor ?? MasEditorSchema.Legacy(component.ScriptType));
    }
}
