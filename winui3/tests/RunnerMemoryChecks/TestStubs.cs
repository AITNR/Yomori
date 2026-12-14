namespace Yomori.Services
{
    public static class ScreenshotService
    {
        public static string? CaptureFullScreen(string directory, string fileName) => null;
    }

    internal sealed class UpdateNetworkSettings
    {
        internal static UpdateNetworkSettings FromConfig(Yomori.Models.AppConfig _) => new();
    }
}
