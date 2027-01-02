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
        internal static string AgentPayloadRoot => throw new NotSupportedException("No deployment in settings checks");
    }

    // No OS credential, network, export or watchdog operations in this host.
    internal enum CredentialReadStatus { Missing, Found, Failed }
    internal static class RdpCredentialStore
    {
        internal static CredentialReadStatus Presence;
        internal static int Writes, Deletes;
        internal static bool AllowWrite;
        internal static string? ReadSecret(string target, string? correlation) => throw new NotSupportedException();
        internal static (CredentialReadStatus, string?) ReadSecretWithStatus(string target, string? correlation) =>
            (Presence, Presence == CredentialReadStatus.Found ? "fixture" : null);
        internal static bool WriteSecret(string target, string account, string secret, string? correlation)
        {
            Writes++;
            return AllowWrite;
        }
        internal static bool DeleteSecret(string target, string? correlation)
        {
            Deletes++;
            return true;
        }
    }

    internal static class DiagnosticWatchdog
    {
        internal static Task? StartupTask => null;
        internal static bool IsEnabled => false;
        internal static bool DefaultEnabled => false;
        internal static Task SetEnabledAsync(bool enabled, IntPtr hwnd) => throw new NotSupportedException();
    }

    internal sealed record DiagnosticRun(object Snapshot, string MarkerStatus)
    {
        internal static DiagnosticRun? Current => null;
    }

    internal static class DiagnosticBundle
    {
        internal static Task ExportAsync(string destination, string logs, string data, object? run, string status) =>
            throw new NotSupportedException();
    }

    public static class ScreenshotService
    {
        public static string? CaptureFullScreen(string directory, string fileName, string? correlation = null) => null;
    }

    internal sealed class UpdateNetworkSettings
    {
        internal System.Threading.CancellationToken Revoked => default;
        internal static UpdateNetworkSettings FromConfig(Yomori.Models.AppConfig _) => new();
    }
}
