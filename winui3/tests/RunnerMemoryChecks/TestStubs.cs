namespace Yomori.Services
{
    public static class ScreenshotService
    {
        public static string? CaptureFullScreen(string directory, string fileName) => null;
    }

    internal sealed class UpdateNetworkSettings { }

    internal static class UpdateService
    {
        internal static Task<System.Text.Json.JsonDocument?> GetLatestGitHubReleaseAsync(
            string repository, UpdateNetworkSettings network, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Runner checks use local release fixtures.");
    }
}
