namespace Yomori.Contracts;

// A detached projection. Credentials and execution grants must never be included here.
public sealed record WindowPreferences(string CloseAction, string WallpaperPath, bool SidebarCollapsed,
    int? X, int? Y, int Width, int Height, bool Maximized, string Backdrop, int BackdropOpacity,
    string SurfaceMainChannel, string SurfaceLayoutMode, Dictionary<string, double> SurfaceLayoutRatios,
    string[] SurfaceSlotOrder, int ChannelEventsWidth, bool NavPaneCollapsed)
{
    // Echo on window-layout edits. Profile.Version still covers the complete configuration file.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? PlacementVersion { get; init; }
}

public sealed record UiPreferences(bool ShutdownAfterDone, bool EnableTimeoutScreenshot, bool EnableLogErrorScreenshot,
    bool TrimWorkingSetOnIdle, bool NotifyLocalTaskDone, bool AudioEnabled, bool GfxEnabled,
    int ShutdownDelaySeconds, int ExternalLogKeepFiles, int ConnectTimeoutSeconds,
    string ClientMode, string RenderBackend, string DecodeBackend, string UpdateCheckMode,
    string UpdateProxyMode, string UpdateProxyUrl, string RdpAccelerationPrefix, bool DeveloperMode,
    bool ShowEmbeddedRdpFps, bool AutoReturnToControllerSession, bool LowChromaAvc444,
    bool ChannelPasswordNeverExpires, bool UuSessionFixEnabled, int McpPort, bool WindowVideo, int WindowVideoFps)
{
    public int? ListeningMcpPort { get; init; }
}

public sealed record ProgramApproval(string Path, string FileId, long Size, string Sha256)
{
    public override string ToString() => "ProgramApproval";
}
public sealed record ProgramSelection(bool Local, bool Agent, int[] Indices);
public sealed record ProgramOffer(Guid Ticket, ProgramApproval[] Programs, int Unavailable);
