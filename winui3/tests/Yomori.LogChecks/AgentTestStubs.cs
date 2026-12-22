namespace Yomori.Services;

internal static class RdpSessionService
{
    internal static Func<string?, string?, string?>? CredentialReader { get; set; }

    internal static string? ResolvePassword(string? host, string? user) =>
        (CredentialReader ?? throw new InvalidOperationException("Use a synthetic credential reader."))(host, user);

    internal static string AgentProgramDir => throw new InvalidOperationException("Use an explicit test directory.");
    internal static string AgentProgramDirSpare => throw new InvalidOperationException("Use an explicit test directory.");
}


public readonly record struct UpdateNetworkSettings(string ProxyMode, string ProxyUrl);
