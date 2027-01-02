using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Input;
using Microsoft.UI.Xaml.Controls;
using Yomori.Contracts;
using Yomori.Helpers;
using Yomori.Models;
using FailureLog = Yomori.Services.FailureLog;

namespace Yomori.ViewModels;

internal sealed partial class HostPageModels : IChannelsPage, IWizardPage
{
    private readonly ObservableCollection<RdpChannel> _channelItems = new();
    private ReadOnlyObservableCollection<RdpChannel>? _channelRows;
    private RdpChannel? _channelSelected;
    private readonly Dictionary<RdpChannel, Snapshot> _channelDrafts = new();
    private Snapshot? _channelShown;
    private readonly Dictionary<string, ChannelDetail> _channelDetails = new();
    private (Guid Epoch, string Version)? _channelDetailKey;
    private (Guid Epoch, string Version, long Revision)? _channelReadKey;
    private Task<ChannelDetails?>? _channelRead;
    private ChannelAccount[]? _channelAccounts;
    private bool _channelUpdating, _channelBusy;
    private string _channelStatus = "";
    private AsyncRelayCommand? _channelDeploy, _channelRemoveAgent;
    private IChannelsPage ChannelPage => this;
    ReadOnlyObservableCollection<RdpChannel> IChannelSelection.Channels => _channelRows ??= new(_channelItems);
    RdpChannel? IChannelSelection.SelectedChannel
    {
        get => _channelSelected;
        set
        {
            if (_channelUpdating || ReferenceEquals(value, _channelSelected) || value != null && !_channelItems.Contains(value)) return;
            _channelSelected = value;
            _channelStatus = "";
            Notify(nameof(IChannelSelection.SelectedChannel));
            ChannelNotify();
        }
    }
    private ProfileChannel? ChannelProfile => Current?.Profile?.Channels.FirstOrDefault(c => c.Id == _channelSelected?.Id);
    private AgentInfo? ChannelAgent => Current?.Agents?.FirstOrDefault(a => a.Channel == _channelSelected?.Id);
    private bool ChannelDirty => _channelSelected != null && _channelDrafts.ContainsKey(_channelSelected);
    bool IChannelsPage.ChannelDirty => ChannelDirty;
    bool IChannelsPage.ChannelBusy => _channelBusy;
    private bool ChannelEditable => _channelSelected is { } row && Current is { Profile: { } profile } view && _session.Connected &&
        (_channelDrafts.TryGetValue(row, out var basis) ? ChannelSame(basis) :
            _channelDetailKey == (view.Position.Epoch, profile.Version) && _channelDetails.ContainsKey(row.Id));
    bool IChannelsPage.HasSelectedChannel => !_channelBusy && ChannelEditable;
    string IChannelsPage.ChannelStatus => !_session.Connected ? "后台未连接，已保留草稿。" : _channelStatus.Length > 0 ? _channelStatus :
        ChannelDirty ? ChannelSame(_channelDrafts[_channelSelected!]) ? "尚未保存。" : "后台配置已改变，已保留草稿。请核对后放弃草稿并重新编辑。" :
        _channelSelected != null && !ChannelEditable ? "通道详情尚未核实，请稍候或刷新。" : "";
    string IChannelsPage.ChannelCredentialText => ChannelDirty ? "请先保存当前目标" : ChannelProfile?.Credential switch
    {
        "found" => "已保存在当前工作区", "missing" => "未保存", _ => "尚未核实"
    };
    string IChannelsPage.ChannelGrantText => _channelSelected is not { } ch || ChannelDirty ? "尚未核实" : !RdpTargets.IsLocal(ch.Host) ? "远程主机仅检查" :
        _channelAccounts?.FirstOrDefault(a => string.Equals(ch.User, a.Name, StringComparison.OrdinalIgnoreCase)) switch
        { { Admin: true } => "已是本机管理员", { Usable: true } => "未授予管理员权限", _ => "请刷新本机账户" };
    string IChannelsPage.ChannelAgentActionText => "检查并部署代理";
    string IChannelsPage.ChannelAgentStatusText => ChannelDirty ? "请先保存目标" : ChannelAgent?.Online == true ? "通道代理在线" : "通道代理未在线";
    string IChannelsPage.ChannelReadinessText => ChannelDirty ? "请先保存目标" : ChannelProfile?.Enabled == false ? "通道已停用" : ChannelAgent?.Readiness switch
    {
        "ready" => "代理已就绪，执行时会再次核对", "offline" => "等待目标会话登录或代理上线", "busy" => "正在处理任务",
        "session" => "目标会话不一致", "privilege" => "代理需要管理员权限", "target" or "identity" => "请核对账户、主机和端口",
        "manifest" => "监听配置冲突", "incompatible" => "代理版本不匹配", "pending" => "上次操作待核实", _ => "后台未启用此通道的监听"
    };
    string IChannelsPage.ChannelSessionSummary => ChannelDirty ? "目标未保存" : ChannelAgent?.FinishTarget ?? ChannelAgent?.CleanupTarget ?? "当前会话尚未核实";
    ICommand IChannelsPage.DeployChannelAgentCommand => _channelDeploy ??= new AsyncRelayCommand(() => ChannelRunAsync(() => ChannelInspectAgentAsync(false)));
    ICommand IChannelsPage.RemoveAgentCommand => _channelRemoveAgent ??= new AsyncRelayCommand(() => ChannelRunAsync(ChannelUninstallAsync));
    // The Host accepts fixed dimensions only.
    private static readonly KeyValuePair<string, string>[] ChannelSizes = RdpResolutions.ChannelItems.Where(i => i.Key != "auto").ToArray();
    IReadOnlyList<KeyValuePair<string, string>> IChannelsPage.ChannelResolutionItems => ChannelSizes;
    string IChannelsPage.ChannelResolutionKey => _channelSelected is { } c ? RdpResolutions.ToValue(c.DesktopWidth, c.DesktopHeight, true) : "";
    string IChannelsPage.ChannelBridgeDir => _channelSelected == null ? "" : !ChannelDirty && !ChannelEditable ? "尚未核实" : RdpChannelPaths.BridgeDirFor(_channelSelected);
    void IChannelsPage.AppendLog(string message) => Report(message);
    void IChannelsPage.Navigate(string target) => Navigate(target);
    void IChannelSelection.RefreshChannelReadiness() => _ = ChannelRefreshAsync();
    private async Task ChannelRefreshAsync()
    {
        try { if (_session.Connected) await _session.RefreshAsync(); }
        catch
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.channels.refresh.e79a6c10", handledRoute: true);
            ChannelMessage("未能刷新通道状态，请检查后台连接。");
        }
    }
    private void ChannelMessage(string text)
    {
        _channelStatus = text;
        Notify(nameof(IChannelsPage.ChannelStatus));
        if (text.Length > 0) Report(text);
    }
    private void ChannelNotify()
    {
        _session.SetDraft("channels.editor", _channelDrafts.Count != 0);
        foreach (var name in new[] { "ChannelStatus", "ChannelDirty", "ChannelBusy", "HasSelectedChannel", "ChannelCredentialText",
            "ChannelGrantText", "ChannelBridgeDir", "ChannelAgentStatusText", "ChannelReadinessText", "ChannelSessionSummary" }) Notify(name);
    }
    private bool ChannelSame(Snapshot basis) => !_detached && _session.Connected && Current is { } now && basis.Position.Epoch == now.Position.Epoch &&
        basis.Revision == now.Revision && basis.Profile?.Version == now.Profile?.Version;
    private Snapshot ChannelBasis()
    {
        if (!_session.Connected || Current is not { Profile: not null, Maintenance: false, Unresolved: null } now || _session.HasPending)
            throw new ChannelProblem("请先连接后台并核实未决操作。");
        return now;
    }
    private void ChannelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_channelUpdating || sender is not RdpChannel row || _channelShown is not { } view ||
            e.PropertyName is not ("Name" or "Host" or "User" or "BridgePath" or "DesktopWidth" or "DesktopHeight")) return;
        _channelDrafts.TryAdd(row, view);
        _channelStatus = "";
        ChannelNotify();
    }
    private void ChannelAdd(RdpChannel row)
    {
        row.PropertyChanged += ChannelChanged;
        _channelItems.Add(row);
    }
    private void ChannelDrop(RdpChannel row)
    {
        row.PropertyChanged -= ChannelChanged;
        _channelDrafts.Remove(row);
        _channelItems.Remove(row);
    }
    partial void RefreshChannels()
    {
        if (Current is not { Profile: { } profile } view || !_session.Connected)
        {
            _channelReadKey = null;
            _channelRead = null;
            _channelDetailKey = null;
            _channelDetails.Clear();
            _channelAccounts = null;
            ChannelNotify();
            return;
        }
        var before = _channelSelected;
        _channelShown = view;
        if (_channelReadKey != (view.Position.Epoch, profile.Version, view.Revision))
        {
            _channelReadKey = null;
            _channelRead = null;
        }
        bool changed = false, resolutionChanged = false;
        _channelUpdating = true;
        try
        {
            if (_channelDetailKey != (view.Position.Epoch, profile.Version))
            {
                _channelDetails.Clear();
                _channelAccounts = null;
                _channelDetailKey = null;
            }
            foreach (var row in _channelItems.Where(c => !_channelDrafts.ContainsKey(c) && profile.Channels.All(p => p.Id != c.Id)).ToArray())
            { ChannelDrop(row); changed = true; }
            foreach (var p in profile.Channels)
            {
                var row = _channelItems.FirstOrDefault(c => c.Id == p.Id);
                if (row == null) { row = new() { Id = p.Id }; ChannelAdd(row); changed = true; }
                if (_channelDrafts.ContainsKey(row)) continue;
                if (ReferenceEquals(row, before) && (row.DesktopWidth != p.Width || row.DesktopHeight != p.Height)) resolutionChanged = true;
                row.Name = p.Name; row.Host = p.Host ?? ""; row.User = p.Account ?? ""; row.Enabled = p.Enabled;
                row.AgentPort = p.AgentPort; row.DesktopWidth = p.Width; row.DesktopHeight = p.Height;
                row.CredentialSaved = p.Credential == "found";
                if (_channelDetails.TryGetValue(p.Id, out var detail))
                {
                    row.InputLocked = detail.InputLocked; row.AllInputLocked = detail.AllInputLocked; row.BridgePath = detail.Bridge;
                }
                else
                {
                    // The profile contains an effective lock. Never copy another account's
                    // inherited lock into either of the two editable preferences.
                    row.InputLocked = false; row.AllInputLocked = false; row.BridgePath = "";
                }
            }
            if (_channelSelected == null || !_channelItems.Contains(_channelSelected)) _channelSelected = _channelItems.FirstOrDefault();
        }
        finally { _channelUpdating = false; }
        if (changed) Notify(nameof(IChannelSelection.Channels));
        if (!ReferenceEquals(before, _channelSelected)) Notify(nameof(IChannelSelection.SelectedChannel));
        else if (resolutionChanged) Notify(nameof(IChannelsPage.ChannelResolutionKey));
        ChannelNotify();
        if (_channelDetailKey == null && profile.Channels.Length != 0) _ = ChannelDetailsAsync(view);
    }
    private bool ChannelApplyDetails(Snapshot view, ChannelDetails details)
    {
        if (!ChannelSame(view) || view.Profile is not { } profile || details.Channels == null ||
            details.Channels.Length != profile.Channels.Length || details.Channels.Any(d => d == null || d.Bridge == null) ||
            !details.Channels.Select(d => d.Id).ToHashSet(StringComparer.Ordinal).SetEquals(profile.Channels.Select(c => c.Id))) return false;
        _channelDetailKey = (view.Position.Epoch, profile.Version);
        _channelDetails.Clear();
        foreach (var d in details.Channels) _channelDetails[d.Id] = d;
        if (details.Accounts != null) _channelAccounts = details.Accounts;
        RefreshChannels();
        return true;
    }
    private Task<ChannelDetails?> ChannelDetailsAsync(Snapshot view)
    {
        // Share one read per basis across refreshes. A failed read waits for explicit
        // refresh or a new basis instead of retrying on every snapshot notification.
        var key = (view.Position.Epoch, view.Profile!.Version, view.Revision);
        if (_channelReadKey != key || _channelRead == null)
        {
            _channelReadKey = key;
            _channelRead = ChannelReadAsync(view, false);
        }
        return _channelRead;
    }
    private async Task<ChannelDetails?> ChannelReadAsync(Snapshot view, bool accounts)
    {
        try
        {
            var reply = await _session.QueryAsync(new("channels-inspect", Revision: view.Revision, Version: view.Profile!.Version, Enabled: accounts));
            if (reply.Error == null && reply.Position.Epoch == view.Position.Epoch && reply.ChannelDetails is { } details &&
                ChannelApplyDetails(view, details)) return details;
        }
        catch
        {
            if (ChannelSame(view))
                FailureLog.Write("channel.details", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            /* Keep drafts and any previously verified details. */
        }
        return null;
    }
    async Task<ChannelDetails?> IChannelsPage.InspectChannelsAsync()
    {
        if (!_session.Connected || Current is not { Profile: not null } view) return null;
        if (_channelDetailKey == null && _channelRead is { IsCompleted: true }) _channelReadKey = null;
        var result = await ChannelReadAsync(view, true);
        if (result == null && ChannelSame(view) && _channelDetailKey == null) await ChannelDetailsAsync(view);
        return result;
    }
    void IChannelsPage.NewChannel()
    {
        if (_channelBusy || !_session.Connected || Current?.Profile == null) return;
        var row = new RdpChannel { Id = Guid.NewGuid().ToString("N"), Enabled = false };
        _channelDrafts.Add(row, Current);
        ChannelAdd(row);
        ChannelPage.SelectedChannel = row;
        ChannelNotify();
    }
    void IChannelsPage.DiscardChannel()
    {
        if (_channelBusy || _channelSelected == null) return;
        _channelDrafts.Remove(_channelSelected);
        _channelStatus = "";
        RefreshChannels();
        Notify(nameof(IChannelsPage.ChannelResolutionKey));
    }
}
