namespace Yomori.Services;

internal static class SkydiveEncoding
{
    // The native ABI returns stage 0 only for a complete access unit. Stage 13 is host-side validation.
    internal static void Check(int hr, int stage, int size, int capacity, int width, int height)
    {
        if (hr == 0 && stage == 0 && size >= 5 && size <= capacity && width is >= 64 and <= 1280 &&
            height is >= 64 and <= 1280 && ((width | height) & 1) == 0) return;
        stage = hr == 0 ? 13 : stage is >= 1 and <= 12 ? stage : 0;
        string reason = stage switch
        {
            1 => "输入纹理或时间戳无效",
            2 => "视频设备初始化失败",
            3 => "视频处理器创建失败",
            4 => "编码纹理创建失败",
            5 => "视频输入视图创建失败",
            6 => "无法在当前显卡上找到可用的 H.264 硬件编码器",
            7 => "H.264 硬件编码器配置失败",
            8 => "画面全黑或像素检查失败",
            9 => "显卡颜色转换失败",
            10 => "硬件编码器未接受视频帧",
            11 => "硬件编码器未返回有效帧",
            12 or 13 => "编码输出校验失败",
            _ => "视频编码失败"
        };
        FailureLog.Write("sky.encode-stage", code: stage, localOnly: true, level: FailureLog.Level.Warning);
        if (hr != 0) FailureLog.Write("sky.encode-hr", code: hr, localOnly: true, level: FailureLog.Level.Warning);
        string detail = hr == 0 ? $"阶段 {stage:D2}" : $"阶段 {stage:D2}，0x{hr:X8}";
        throw new CodexFailure($"{reason}（{detail}）。已停止，未发送该帧。", CodexIssue.VideoEncoding);
    }
}
