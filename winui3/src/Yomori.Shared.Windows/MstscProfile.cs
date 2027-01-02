using System.Text;

namespace Yomori.Services;

internal static class MstscProfile
{
    internal static string BuildSessionContent(
        string address, int port, int width, int height, string? user, bool hasSavedCredential)
    {
        var builder = new StringBuilder();
        builder.AppendLine("full address:s:" + address);
        if (port > 0)
        {
            builder.AppendLine($"server port:i:{port}");
        }

        // 【必须】显式声明窗口模式。
        // 不写 screen mode id 时 mstsc 会沿用默认的全屏模式（i:2），
        // 而全屏下远程桌面尺寸由客户端显示器决定 ——
        // desktopwidth / desktopheight 直接被忽略，画面永远铺满整个屏幕。
        builder.AppendLine("screen mode id:i:1");
        builder.AppendLine("keyboardhook:i:2");
        if (!string.IsNullOrWhiteSpace(user))
        {
            builder.AppendLine("username:s:" + user);
        }

        if (width > 0 && height > 0)
        {
            builder.AppendLine($"desktopwidth:i:{width}");
            builder.AppendLine($"desktopheight:i:{height}");
            builder.AppendLine("dynamic resolution:i:0");
            builder.AppendLine("smart sizing:i:1");
        }

        builder.AppendLine("use multimon:i:0");
        builder.AppendLine($"prompt for credentials:i:{(hasSavedCredential ? 0 : 1)}");
        builder.AppendLine("authentication level:i:2");

        return builder.ToString();
    }
}
