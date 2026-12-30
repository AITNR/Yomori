namespace Yomori.Services;

internal enum SkyScope { Preview, Window, SessionDesktop }

internal sealed record CodexWindow(CodexTarget Target, string Exe, string Reference, string Label, long ListedAt,
    SkyScope Scope = SkyScope.Preview, bool Foreground = false)
{
    internal bool Controlled => Scope != SkyScope.Preview;
    internal bool IsProbe => Exe.Equals("WindowInputProbe.exe", StringComparison.OrdinalIgnoreCase);
    internal bool Monitor => Scope == SkyScope.SessionDesktop && Exe == "Yomori.SessionDesktop" && Reference.Length == 0;
    internal static CodexWindow Desktop(CodexTarget target) => new(target, "Yomori.SessionDesktop", "", "整个副会话桌面", Environment.TickCount64, SkyScope.SessionDesktop, true);
    // The agent's 30 s lifetime includes time for capability checks and the capture gate.
    internal const int ReferenceLifetimeMs = 27_000;
    internal bool ReferenceExpired => Environment.TickCount64 - ListedAt >= ReferenceLifetimeMs;
    public override string ToString() => Label;
}
