namespace Yomori.Services;

internal sealed record CodexFrame(string Png, int Width, int Height, int ClientWidth, int ClientHeight, long CapturedAt)
{
    internal void RequireFresh()
    {
        if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - CapturedAt is < 0 or >= 5000)
            throw new CodexFailure("画面过期，请重新预览。");
    }
    public override string ToString() => $"{Width}×{Height}";
}
