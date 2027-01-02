namespace Yomori.WebCapture;

public static class WebCaptureValidation
{
    public const int MaxAnnexBBytes = 4 * 1024 * 1024;

    public static bool IsValidWindow(DedicatedWindowCaptureRequest? target) => target is not null &&
        target.Workspace != Guid.Empty && target.HostEpoch != Guid.Empty && target.GraphicsInstance != Guid.Empty &&
        target.TargetGeneration != Guid.Empty && Opaque(target.Channel) && ValidTitle(target.Title) && target.Hwnd > 0 &&
        target.ProcessId > 0 && target.SessionId >= 0 && target.ProcessCreatedUtcTicks > 0 &&
        target.Width is >= 64 and <= 8192 &&
        target.Height is >= 64 and <= 8192 && (target.Width & 1) == 0 && (target.Height & 1) == 0 &&
        target.DedicatedWindow && target.Invalidated.CanBeCanceled && !target.Invalidated.IsCancellationRequested;

    public static bool IsValidTexture(DedicatedWindowTexture? texture, DedicatedWindowCaptureRequest target) =>
        texture is not null && IsValidWindow(target) && texture.NativeTexture != 0 &&
        texture.Workspace == target.Workspace && texture.HostEpoch == target.HostEpoch &&
        texture.GraphicsInstance == target.GraphicsInstance && texture.Channel == target.Channel &&
        texture.Title == target.Title && texture.Hwnd == target.Hwnd && texture.ProcessId == target.ProcessId &&
        texture.SessionId == target.SessionId && texture.ProcessCreatedUtcTicks == target.ProcessCreatedUtcTicks &&
        texture.TargetGeneration == target.TargetGeneration &&
        texture.Width == target.Width && texture.Height == target.Height && texture.DedicatedSource &&
        texture.CaptureTimestampTicks > 0 && texture.CaptureTimestampUs >= 0 && texture.CaptureTimestampFrequency > 0;

    public static bool IsValidFrame(EncodedVideoFrame? frame)
    {
        if (frame is null || frame.AnnexB.Length is 0 or > MaxAnnexBBytes || frame.TargetGeneration == Guid.Empty ||
            frame.FrameSequence == 0 || frame.CaptureTimestampTicks <= 0 || frame.CaptureTimestampUs < 0 ||
            frame.CaptureTimestampFrequency <= 0 || frame.Width is < 64 or > 8192 || frame.Height is < 64 or > 8192 ||
            (frame.Width & 1) != 0 || (frame.Height & 1) != 0) return false;
        return H264AnnexB.TryValidate(frame.AnnexB.Span, frame.KeyFrame);
    }

    private static bool Opaque(string? value) => value is { Length: > 0 and <= 128 } &&
        value.All(c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_' or '.' or '~');

    private static bool ValidTitle(string? value) => value is { Length: > 0 and <= 512 } && !value.Any(char.IsControl);
}

public static class H264AnnexB
{
    public static bool TryValidate(ReadOnlySpan<byte> bytes, bool keyFrame)
    {
        var data = bytes.ToArray();
        var hasSps = false;
        var hasPps = false;
        var hasVcl = false;
        var hasIdr = false;
        var sawStart = false;
        foreach (var nal in Nals(data))
        {
            sawStart = true;
            if (nal.Length == 0) return false;
            switch (nal.Span[0] & 0x1f)
            {
                case 1:
                    hasVcl = true;
                    break;
                case 5:
                    hasVcl = hasIdr = true;
                    break;
                case 6:
                    break;
                case 7:
                    hasSps = true;
                    break;
                case 8:
                    hasPps = true;
                    break;
                case 9:
                    break;
                default:
                    return false;
            }
        }
        return sawStart && hasSps && hasPps && hasVcl && hasIdr == keyFrame;
    }

    private static IEnumerable<ReadOnlyMemory<byte>> Nals(byte[] bytes)
    {
        var starts = new List<(int Offset, int Length)>();
        for (var i = 0; i + 3 < bytes.Length; i++)
        {
            var length = bytes[i] == 0 && bytes[i + 1] == 0 && bytes[i + 2] == 1 ? 3 :
                bytes[i] == 0 && bytes[i + 1] == 0 && bytes[i + 2] == 0 && bytes[i + 3] == 1 ? 4 : 0;
            if (length == 0) continue;
            starts.Add((i, length));
            i += length - 1;
        }
        for (var i = 0; i < starts.Count; i++)
        {
            var start = starts[i].Offset + starts[i].Length;
            var end = i + 1 < starts.Count ? starts[i + 1].Offset : bytes.Length;
            if (start > end) yield break;
            yield return bytes.AsMemory(start, end - start);
        }
    }
}
