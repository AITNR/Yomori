namespace Yomori.Services;

internal sealed record InputPolicy(string Strategy, int Horizontal = 100, int Vertical = 100, bool Invert = false)
{
    internal bool Valid => Strategy is "auto" or "absolute" or "relative" && Horizontal is >= 10 and <= 200 && Vertical is >= 10 and <= 200;
}

internal sealed class InputModeResolver(InputPolicy policy, bool live = false)
{
    private string _candidate = "unknown";
    private long _last;
    internal string Mode { get; private set; } = "unknown";
    internal long Epoch { get; private set; }
    internal bool Stable => Mode is "absolute" or "relative";
    internal void Reset() { Mode = _candidate = "unknown"; Epoch++; }
    internal void Sample(long frame, string signal)
    {
        if (frame <= _last || !policy.Valid) { Reset(); throw new InvalidOperationException("控制帧过期或策略无效。"); }
        _last = frame;
        if (signal is not ("absolute" or "relative") || policy.Strategy != "auto" && signal != policy.Strategy)
        {
            Reset();
            return;
        }
        if (signal != _candidate)
        {
            _candidate = signal;
            Mode = live ? signal : "transition";
            Epoch++;
            return;
        }
        Mode = signal;
    }
}
