using System.Globalization;

namespace Yomori.Services;

internal static class FrameReplyValidation
{
    [Flags]
    private enum Mismatch
    {
        None = 0,
        Dimensions = 1,
        Sequence = 2,
        SourceValue = 4,
        Binding = 8,
        Timestamp = 16,
        Adapter = 32,
    }

    internal static long CheckProbe(McpReplyFrame reply, long adapter, bool window, long width, long height)
    {
        var mismatch = Mismatch.None;
        if (!long.TryParse(reply.Data, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var luid) ||
            luid == 0 || luid != adapter)
            mismatch |= Mismatch.Adapter;
        if (reply.FrameSeq != 0) mismatch |= Mismatch.Sequence;
        if (!DirectFrameLayout.SupportsSize(reply.Width, reply.Height) ||
            reply.Width != reply.SourceWidth || reply.Height != reply.SourceHeight ||
            (!window && (reply.Width != width || reply.Height != height)))
            mismatch |= Mismatch.Dimensions;
        if (window ? string.IsNullOrEmpty(reply.WindowBinding) : reply.WindowBinding != null)
            mismatch |= Mismatch.Binding;
        Check(reply, mismatch, "mcp-frame.invalid-probe-reply", "无法核验显存源、窗口或适配器，请检查代理版本");
        return luid;
    }

    internal static long CheckDesktopSnapshotProbe(McpReplyFrame reply)
    {
        // The headless hardware device is negotiated by the authenticated agent instead
        // of by a UI renderer. Keep every other probe/binding check.
        if (!long.TryParse(reply.Data, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var luid) ||
            reply.Data != luid.ToString(CultureInfo.InvariantCulture))
            luid = 0;
        return CheckProbe(reply, luid, window: false, width: reply.Width, height: reply.Height);
    }

    internal static void CheckCapture(McpReplyFrame reply, int width, int height, long previous,
        string? expectedBinding, bool allowMissingBinding)
    {
        var mismatch = CheckDimensions(reply, width, height);
        if (reply.FrameSeq <= previous) mismatch |= Mismatch.Sequence;
        if (!long.TryParse(reply.Data, out var ticks) || ticks != reply.FrameSeq) mismatch |= Mismatch.SourceValue;
        if (reply.WindowBinding != expectedBinding && !(allowMissingBinding && reply.WindowBinding == null))
            mismatch |= Mismatch.Binding;
        Check(reply, mismatch, "mcp-frame.invalid-capture-reply", "显存帧序号、目标或尺寸无效");
    }

    // Monitor-only proves delivery, never an input binding. A new foreground can be
    // accepted only by an idle desktop source; a lease stays bound through release.
    internal static bool DesktopBinding(string? binding) => binding is { Length: 38 } &&
        binding.StartsWith("desk3:", StringComparison.Ordinal) &&
        binding[6..].All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/');
    internal static bool DesktopWaiting(string? binding) => binding is "desk3:wait" or "desk3:change";
    internal static bool ScopeMatches(string? binding, bool desktop) => desktop
        ? binding == "monitor-only" || DesktopWaiting(binding) || DesktopBinding(binding)
        : binding?.StartsWith("desk3:", StringComparison.Ordinal) != true;
    internal static bool PinnedBinding(string? binding, bool pinned, bool leased) => binding == "window-only"
        ? pinned && !leased
        : !pinned || binding is { Length: 32 } && binding.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/');
    internal static bool SupervisedFrame(McpReplyFrame? previous, McpReplyFrame next, bool monitor, bool leased)
    {
        if (next.FrameSeq <= (previous?.FrameSeq ?? 0) || string.IsNullOrEmpty(next.WindowBinding)) return false;
        if (next.WindowBinding == "monitor-only" && (!monitor || leased)) return false;
        if (leased && previous == null) return false;
        return previous == null || previous.WindowBinding == next.WindowBinding || monitor && !leased;
    }

    internal static void CheckConfirmation(McpReplyFrame reply, McpReplyFrame source, int width, int height)
    {
        var mismatch = CheckDimensions(reply, width, height);
        if (reply.FrameSeq <= 0) mismatch |= Mismatch.Sequence;
        if (reply.Data != source.Data) mismatch |= Mismatch.SourceValue;
        if (string.IsNullOrEmpty(reply.WindowBinding)) mismatch |= Mismatch.Binding;
        if (reply.CapturedAtMs != source.CapturedAtMs) mismatch |= Mismatch.Timestamp;
        Check(reply, mismatch, "mcp-frame.invalid-confirmation-reply", "窗口观察确认不匹配");
    }

    internal static void CheckAge(McpReplyFrame reply, long now)
    {
        var captured = reply.CapturedAtMs;
        if (captured > 0 && captured <= now && now - captured < 5000) return;
        var stage = captured <= 0 ? "mcp-frame.timestamp-invalid" : captured > now ? "mcp-frame.timestamp-future" : "mcp-frame.timestamp-expired";
        FailureLog.Write(stage, correlation: reply.Id, level: FailureLog.Level.Warning,
            elapsedMs: captured > 0 && captured <= now ? now - captured : null);
        throw new InvalidOperationException("显存帧时间无效或已过期");
    }

    private static Mismatch CheckDimensions(McpReplyFrame reply, int width, int height) =>
        reply.Width == width && reply.Height == height && reply.SourceWidth == width && reply.SourceHeight == height
            ? Mismatch.None : Mismatch.Dimensions;

    private static void Check(McpReplyFrame reply, Mismatch mismatch, string stage, string message)
    {
        if (mismatch == Mismatch.None) return;
        FailureLog.Write(stage, correlation: reply.Id, code: (int)mismatch, level: FailureLog.Level.Warning);
        throw new InvalidOperationException(message);
    }
}
