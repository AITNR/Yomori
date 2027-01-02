namespace Yomori;

internal readonly record struct WorkspaceLayout(double Left, double Top, double Width, double Height)
{
    internal const int Limit = 4;
    internal static WorkspaceLayout Place(double w, double h, int index)
    {
        if (index is < 0 or >= Limit || w < 1 || h < 1) throw new ArgumentOutOfRangeException();
        if (index == 0) return new(0, 0, w, h);
        double gap = Math.Min(10, Math.Min(w, h) / 30);
        double height = Math.Min((h - 4 * gap) / 3, w * 0.28 * 9 / 16 + 38);
        double width = Math.Min(w * 0.28, Math.Max(1, height - 38) * 16 / 9);
        return new(w - width - gap, h - index * (height + gap), width, height);
    }
    internal static WorkspaceLayout Fit(double width, double height, double ratio)
    {
        if (!double.IsFinite(ratio) || ratio <= 0) throw new ArgumentOutOfRangeException(nameof(ratio));
        var w = Math.Min(width, height * ratio);
        var h = w / ratio;
        return new((width - w) / 2, (height - h) / 2, w, h);
    }
}
