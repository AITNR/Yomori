using System.Reflection;

namespace Yomori.Services;

/// <summary>
/// 判断当前构建是测试版还是正式版，只用来决定「本次运行启用故障转储」的初始状态。
///
/// 与「检查更新」的渠道设置无关：渠道只决定去哪条发布流比对版本，不改变程序行为。
/// 这里的口径与发布流程一致 —— ci.yml 的滚动预发布（-dev.N）、本机自编译（-dev.local）、
/// release.yml 手动发的预发布（如 -rc1）都算测试版；干净的三段版本号算正式版。
/// </summary>
internal static class DiagnosticBuild
{
    /// <summary>本次运行的默认值：测试版开、正式版关。</summary>
    internal static bool DumpEnabledByDefault { get; } =
        IsTestBuild(typeof(DiagnosticBuild).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    /// <summary>
    /// 纯函数，便于专项测试用合成版本号验证。既接受带 '+提交哈希' 的信息版本，也接受已去掉哈希的版本号。
    /// </summary>
    internal static bool IsTestBuild(string? informationalVersion)
    {
        if (string.IsNullOrWhiteSpace(informationalVersion)) return false;

        // UpdateService.CurrentVersion 会去掉 '+提交哈希'；这里也兼容带哈希的原始信息版本。
        var plus = informationalVersion.IndexOf('+');
        var version = plus >= 0 ? informationalVersion[..plus] : informationalVersion;

        // 正式版形如 2.4.1 / 2.4.1.0；预发布在第三段之后挂 '-dev.42' / '-dev.local' / '-rc1'。
        var dash = version.IndexOf('-');
        return dash > 0 && dash < version.Length - 1;
    }
}
