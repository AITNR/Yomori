using Yomori.Contracts;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.ViewModels;

internal sealed partial class HostPageModels : ISkydivePage
{
    private SkydiveConfig _skySettings = new();
    private RdpChannel[] _skyChannels = [];
    private SkyEditorBasis? _skyBasis;
    private CancellationTokenSource? _skyRun;
    private bool _skyExternal;

    SkydiveConfig ISkydivePage.SkySettings => _skySettings;
    IReadOnlyList<RdpChannel> ISkydivePage.SkyChannels => _skyChannels;
    SkyEditorBasis? ISkydivePage.SkyBasis => _session.Connected ? _skyBasis : null;
    bool ISkydivePage.SkyBusy => _skyRun != null;
    private event Action? LocalSkyStopped;
    event Action? ISkydivePage.LocalSkyStopped { add => LocalSkyStopped += value; remove => LocalSkyStopped -= value; }
    void ISkydivePage.StopSky()
    {
        _skyRun?.Cancel();
        LocalSkyStopped?.Invoke();
    }

    async Task<Reply> ISkydivePage.LocalSkyAsync(SkyEditorBasis basis, Command request, CancellationToken token)
    {
        if (!SkyLocalRequest.Valid(request) || request.Version != basis.Version || request.Revision != basis.Revision ||
            basis.Workspace != _session.WorkspaceId) throw new InvalidOperationException();
        // Like a display heartbeat, cancellation must be able to overtake a pending frame request.
        bool CurrentViewer() => SkyCurrent(basis) && _skyBasis == basis && _skyRun == null && Current?.Active == null &&
            !_detached && !_session.HasPending && GraphicsControl(request.Channel!) is { } viewer &&
            viewer.Tile.Epoch == basis.Epoch && viewer.Window == App.MainWindow &&
            viewer.Tile.LiveBinding == request.Binding && viewer.Tile.Target.Instance == request.Instance &&
            (!SkyLocalRequest.IsStep(request.Scope) || !GraphicsLocked(request.Channel) && basis.Settings.Control);
        if (request.Scope != "cancel" && !CurrentViewer()) throw new OperationCanceledException(token);
        var reply = await _session.GraphicsClient.SendAsync(request, basis.Epoch, token);
        token.ThrowIfCancellationRequested();
        if (reply.Error != null || reply.Position.Epoch != basis.Epoch || request.Scope != "cancel" &&
            (!CurrentViewer() || reply.SkyLocal?.Round.ToString("N") != request.Name)) throw new InvalidOperationException();
        return reply;
    }
    Task ISkydivePage.OpenSkyGraphicsAsync(string channelId) => ConnectGraphicsAsync(channelId, "direct_gpu");
    void ISkydivePage.SkyDraft(bool dirty) => _session.SetDraft("skydive.editor", dirty);

    partial void RefreshSky()
    {
        if (!_session.Connected || Current is not { Profile: { Sky: { } sky } profile } view || view.Maintenance)
        {
            _skyRun?.Cancel();
            if (_skyBasis != null)
            {
                _skyBasis = null;
                Notify(nameof(ISkydivePage.SkyBasis));
            }
            return;
        }
        if (view.Active != null || _skyExternal && profile.Policy?.Mcp != "write") _skyRun?.Cancel();
        var next = new SkyEditorBasis(_session.WorkspaceId, view.Position.Epoch, profile.Version, view.Revision, sky);
        if (_skyBasis == next) return;
        var rebind = _skyBasis == null || _skyBasis.Epoch != next.Epoch || _skyBasis.Version != next.Version || _skyBasis.Settings != sky;
        _skyBasis = next;
        if (rebind)
        {
            _skyRun?.Cancel();
            _skySettings = new SkydiveConfig
            {
                Enabled = sky.Enabled, ControlEnabled = sky.Control, ExternalEnabled = sky.External,
                VoiceEnabled = sky.Voice, RealtimeModel = sky.Model, ReasoningEffort = sky.Effort
            };
            _skyChannels = profile.Channels.Where(c => !string.IsNullOrWhiteSpace(c.Host) && RdpTargets.IsLocal(c.Host))
                .Select(c => new RdpChannel { Id = c.Id, Name = c.Name, User = c.Account ?? "", Host = c.Host!,
                    Enabled = c.Enabled, InputLocked = c.InputLocked }).ToArray();
            Notify(nameof(ISkydivePage.SkySettings));
            Notify(nameof(ISkydivePage.SkyChannels));
        }
        Notify(nameof(ISkydivePage.SkyBasis));
    }

    private bool SkyCurrent(SkyEditorBasis basis) => _session.Connected && _session.WorkspaceId == basis.Workspace &&
        Current is { Maintenance: false } view && view.Position.Epoch == basis.Epoch &&
        view.Profile?.Version == basis.Version && view.Profile.Sky == basis.Settings;

    private void RequireSky(SkyEditorBasis basis)
    {
        if (!SkyCurrent(basis)) throw new InvalidOperationException("后台或配置已变化，请刷新后重新核对。");
    }

    private async Task<SkydiveConfig> SkyProfilesAsync(SkyEditorBasis basis, CancellationToken token)
    {
        RequireSky(basis);
        var config = _skySettings.Copy();
        var page = await SkyProfilesPage.ReadAsync(basis.Version, async offset =>
        {
            token.ThrowIfCancellationRequested();
            RequireSky(basis);
            var reply = await _session.QueryAsync(new("sky-profiles", Revision: basis.Revision,
                Version: basis.Version, Offset: offset), token);
            token.ThrowIfCancellationRequested();
            RequireSky(basis);
            if (reply.Error != null || reply.Position.Epoch != basis.Epoch)
                throw new InvalidOperationException("无法确认窗口配置，请刷新后再试。");
            return reply.SkyProfilesChunk;
        });
        config.Profiles = page.Rows.Select(p => new SkydiveProfile
        {
            Id = p.Id, Name = p.Name, ChannelId = p.Channel, ProcessExe = p.Program, Strategy = p.Strategy,
            Horizontal = p.Horizontal, Vertical = p.Vertical, Invert = p.Invert, InstructionTemplate = p.Template
        }).ToList();
        config.DriveProfileId = page.Selected;
        return config;
    }

    Task<SkydiveConfig> ISkydivePage.ReadSkyProfilesAsync(SkyEditorBasis basis, CancellationToken token) =>
        SkyProfilesAsync(basis, token);

    async Task ISkydivePage.SaveSkyAsync(SkyEditorBasis basis, string key, bool? enabled, string? name)
    {
        RequireSky(basis);
        if (key is not ("sky-enabled" or "sky-control" or "sky-external" or "sky-voice" or "sky-engine" or "sky-device" or "sky-profile"))
            throw new InvalidOperationException("未识别的 Skydive 设置。");
        if (enabled == false) _skyRun?.Cancel();
        var reply = await _session.SendForEpochAsync(new("profile", Guid.NewGuid(), basis.Revision,
            key, name, Enabled: enabled, Version: basis.Version), basis.Epoch);
        if (reply.Error is { } failure)
            throw new InvalidOperationException(failure.MayHaveApplied ? "保存结果未确认，请先核对后台状态。" : failure.Message + failure.Action);
        if (!_session.Connected || reply.Position.Epoch != basis.Epoch || Current?.Position.Epoch != basis.Epoch ||
            Current.Profile?.Sky == null) throw new InvalidOperationException("保存结果未确认，请重新连接后核对。");
    }

    async Task<CodexAccount?> ISkydivePage.SkyAccountAsync(SkyEditorBasis basis, SkyAccountAction action,
        CodexAccount? previous, Action<string> status, CancellationToken token)
    {
        void Check()
        {
            token.ThrowIfCancellationRequested();
            RequireSky(basis);
            if (!basis.Settings.Enabled || _skyRun != null) throw new InvalidOperationException("请启用 Skydive 并停止当前共享。");
        }
        async Task VerifyAsync(CancellationToken ct)
        {
            Check();
            var reply = await _session.QueryAsync(new("snapshot"), ct);
            Check();
            if (reply.Error != null || reply.Snapshot?.Position.Epoch != basis.Epoch ||
                reply.Snapshot.Profile?.Version != basis.Version || reply.Snapshot.Maintenance)
                throw new InvalidOperationException("后台已变化，请重新核对登录状态。");
        }
        await VerifyAsync(token);
        using var client = await CodexAppServerClient.StartWorkspaceAsync(basis.Workspace, token);
        Check();
        if (action == SkyAccountAction.Logout)
        {
            if (previous == null) throw new CodexFailure("请先查询账号。", CodexIssue.Account);
            await client.LogoutAsync(previous, token);
            await VerifyAsync(token);
            return null;
        }
        var account = action == SkyAccountAction.Login ? await client.LoginAsync(uri =>
        {
            Check();
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }, token) : await client.AccountAsync(token);
        await VerifyAsync(token);
        if (account == null) return null;
        if (previous != null && account != previous)
            throw new CodexFailure("账号或登录范围已变化，请重新查询。", CodexIssue.AccountChanged);
        if (action != SkyAccountAction.Check) return account;
        account.RequireWorkspace();
        var sky = basis.Settings;
        SkydiveEngine.Validate(sky.Model, sky.Effort);
        var engine = new SkydiveEngine(account.Workspace!, sky.Model, sky.Effort);
        using var backend = await SkydiveBackend.OpenAsync(client, account, token);
        await VerifyAsync(token);
        await SkydiveLive.RunAsync(null, backend, engine, Check, async ct =>
        {
            await client.RequireAccountAsync(account, ct);
            await VerifyAsync(ct);
        }, text => { Check(); status(text); }, token);
        await VerifyAsync(token);
        return account;
    }
}
