namespace Yomori;

// Revocation only requests cancellation. Never send input while waiting for the final receipt.
internal static class SkyStop
{
    private static string Phase(string state) => state.Split(':', 2)[0];
    internal static bool Terminal(string state) => Phase(state) is "images-ended" or "ended" or "partial_released" or "delivered_released" or "rejected" or "release_unknown" or "unknown";
    internal static string Message(string state)
    {
        var parts = state.Split(':', 2);
        if (parts is ["images-ended", var images]) return $"图片共享已结束，已生成 {images} 张。";
        var prefix = parts.Length == 2 && Terminal(state) ? $"已确认投递 {parts[1]} 步。" : "";
        return prefix + Detail(parts[0]);
    }
    private static string Detail(string state) => state switch
    {
        "ended" => "核对已结束。",
        "partial_released" => "已执行部分步骤，输入已释放，剩余步骤已取消。",
        "delivered_released" => "输入已投递，控制已释放。",
        "rejected" => "本次输入未投递。",
        "release_unknown" => "释放未确认，请核对远端按键和鼠标。",
        "unknown" => "投递结果不明，请勿重试。",
        _ => "停止结果未确认，请核对远端状态。"
    };

    internal static async Task<string> WaitAsync(Func<Task<string>> read, Func<bool> current, Func<Task> delay)
    {
        for (int attempt = 0; attempt < 48 && current(); attempt++)
        {
            var state = await read();
            if (!current()) break;
            if (Terminal(state)) return state;
            if (attempt < 47) await delay();
        }
        return "timeout";
    }
}
