using Yomori.Contracts;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

internal sealed record SkyEditorBasis(Guid Workspace, Guid Epoch, string Version, long Revision, SkyPreferences Settings);
internal enum SkyAccountAction { Query, Login, Logout, Check }

internal interface ISkydivePage
{
    SkydiveConfig SkySettings { get; }
    IReadOnlyList<RdpChannel> SkyChannels { get; }
    SkyEditorBasis? SkyBasis { get; }
    bool SkyBusy { get; }
    void StopSky();
    event Action? LocalSkyStopped;
    Task<Reply> LocalSkyAsync(SkyEditorBasis basis, Command request, CancellationToken token);
    Task StartSkyAsync(string channelId, bool external = false);
    Task InspectSkyAsync(string channelId);
    Task OpenSkyGraphicsAsync(string channelId);
    Task<SkydiveConfig> ReadSkyProfilesAsync(SkyEditorBasis basis, CancellationToken token);
    Task SaveSkyAsync(SkyEditorBasis basis, string key, bool? enabled = null, string? name = null);
    Task<CodexAccount?> SkyAccountAsync(SkyEditorBasis basis, SkyAccountAction action, CodexAccount? previous,
        Action<string> status, CancellationToken token);
    void SkyDraft(bool dirty);
}

public sealed partial class MainViewModel
{
    bool ILegacyChannelsPage.SetControlLock(RdpChannel channel, bool locked) => SetControlLock(channel, locked);
}
