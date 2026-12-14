namespace Yomori.Services
{
    internal static class RdpToolRunner
    {
        internal static bool IsToolRunning(out int failedQueries, string? correlation) =>
            throw new InvalidOperationException("The ledger fixture does not inspect real tools.");
    }

    internal static class RdpToolProcessTree
    {
        internal static bool AnyBlockingAlive(IEnumerable<Models.RdpToolProcessRecord> records, out string detail,
            out int unverified, string? correlation) =>
            throw new InvalidOperationException("The ledger fixture does not inspect real processes.");
    }

    internal static class RdpBundledWrapper
    {
        internal static (bool Ok, string Message) Restore(Models.RdpTransactionManifest transaction) =>
            throw new InvalidOperationException("The ledger fixture does not restore real services.");

        internal static (bool Ok, string Message) RestoreIni(Models.RdpTransactionManifest transaction) =>
            throw new InvalidOperationException("The ledger fixture does not write real INI files.");
    }

    internal static class RdpSessionService
    {
        // 外部日志清理用例显式传入夹具目录。禁止测试误用真实部署路径。
        internal static string AgentProgramDir => throw new InvalidOperationException("Use explicit log fixture roots.");
        internal static string AgentProgramDirSpare => throw new InvalidOperationException("Use explicit log fixture roots.");
    }

    public static class ScreenshotService
    {
        public static string? CaptureFullScreen(string directory, string fileName, string? correlation = null) => null;
    }

    internal sealed class UpdateNetworkSettings
    {
        internal static UpdateNetworkSettings FromConfig(Yomori.Models.AppConfig _) => new();
        internal static HttpClient NetworkClient(UpdateNetworkSettings network, bool allowAutoRedirect = true) =>
            throw new InvalidOperationException("Runner checks do not fetch adaptation releases.");

        internal static Task<System.Text.Json.JsonDocument?> GetLatestGitHubReleaseAsync(
            string repository, UpdateNetworkSettings network, CancellationToken cancellationToken, string? correlation = null) =>
            throw new InvalidOperationException("Runner checks use local release fixtures.");
    }
}
