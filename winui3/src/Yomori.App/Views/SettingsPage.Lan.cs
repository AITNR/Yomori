using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Contracts;
using Yomori.Services;
using Yomori.ViewModels;

namespace Yomori.Views;

public sealed partial class SettingsPage
{
    partial void InitializeLanSettings(StackPanel panel)
    {
        LanSettings? current = null;
        Loaded += (_, _) => current ??= new LanSettings(panel, App.Session, App.PageModels);
        Unloaded += (_, _) =>
        {
            current?.Close();
            current = null;
            panel.Children.Clear();
        };
    }

    // The switches belong to one invocation of the common startup dialog. Closing or
    // failing the dialog discards them without persisting anything in preferences.
    private static void AddLanGrantOptions(StackPanel panel, Dictionary<string, ToggleSwitch> boxes)
    {
        ToggleSwitch Add(string key, string title, string help)
        {
            var toggle = new ToggleSwitch { Header = title, OnContent = "", OffContent = "" };
            boxes.Add(key, toggle);
            panel.Children.Add(toggle);
            panel.Children.Add(new TextBlock { Text = help, FontSize = 13, TextWrapping = TextWrapping.Wrap });
            return toggle;
        }
        var web = Add("web", "本次允许远程 Web 只读访问", "还需在「远程 Web 访问」打开局域网直连，并在本机逐台批准设备。");
        var tasks = Add("web-tasks", "本次允许为远程 Web 设备授予任务操作", "还需为每台已配对设备选择时段、通道和任务。配对时只授予查看权限。");
        var package = LanMediaHost.Package;
        var observation = package.Observation ? Add("web-observation", "本次允许 Web 单窗口观察",
            "需要 Web 只读访问和图形宿主。选窗还需通道代理，开放申请后须在本机逐次批准。") : null;
        var input = package.Input ? Add("web-input", "本次允许 Web 远程输入",
            "需要单窗口观察和通道代理。与本机手动输入独立，每次操作都须在原画面确认。") : null;
        void Sync()
        {
            tasks.IsEnabled = web.IsOn;
            if (!web.IsOn) tasks.IsOn = false;
            var available = package.LaunchOptions(web.IsOn, boxes["graphics"].IsOn, boxes["agent"].IsOn, observation?.IsOn == true);
            if (input != null)
            {
                input.IsEnabled = available.Input;
                if (!available.Input) input.IsOn = false;
            }
            if (observation != null)
            {
                observation.IsEnabled = available.Observation;
                if (!available.Observation) observation.IsOn = false;
            }
        }
        web.Toggled += (_, _) => Sync();
        boxes["graphics"].Toggled += (_, _) => Sync();
        boxes["agent"].Toggled += (_, _) => Sync();
        if (observation != null) observation.Toggled += (_, _) => Sync();
        Sync();
    }
}

// One instance per Loaded lifetime. Replies from a detached tree never target its successor.
internal sealed partial class LanSettings
{
    private readonly StackPanel _panel;
    private readonly HostSession _session;
    private readonly HostPageModels _models;
    private readonly CancellationTokenSource _closed = new();
    private readonly Window? _owner = App.MainWindow;
    private CancellationTokenSource? _starting;
    private Guid _startingEpoch;

    internal LanSettings(StackPanel panel, HostSession session, HostPageModels models)
    {
        _panel = panel;
        _session = session;
        _models = models;
        AddLanSettings(panel);
        session.Changed += HostChanged;
        if (_owner != null) _owner.Closed += OwnerClosed;
        HostChanged();
    }

    private void OwnerClosed(object sender, WindowEventArgs args) => Close();

    internal void Close()
    {
        if (_closed.IsCancellationRequested) return;
        _session.Changed -= HostChanged;
        if (_owner != null) _owner.Closed -= OwnerClosed;
        _lanPoll.Stop();
        _closed.Cancel();
        _ = StopLanAsync("");
    }

    private void HostChanged()
    {
        if (_closed.IsCancellationRequested) return;
        if (_starting != null && (!_connected || _view?.Position.Epoch != _startingEpoch)) _starting.Cancel();
        if (_lan is { } desktop && !MatchesLanHost(desktop))
            _ = StopLanAsync("后台已断开或更换，已关闭局域网直连。请重新核对本次授权。");
        if (!_lanBusy) _lanPower.IsEnabled = _connected && !_lanStopping;
        RefreshLanWindowSelection();
    }

    private Guid _id => _session.WorkspaceId;
    private bool _connected => !_closed.IsCancellationRequested && _session.Connected && _id != Guid.Empty;
    private Snapshot? _view => _connected ? _session.Current : null;
    private Snapshot View => _view ?? throw new InvalidOperationException("请先接入后台。");
    private void RequireConnected() => _ = View;
    private string[] _channels => Channels(View);
    private static string[] Channels(Snapshot view) => ["", .. (view.Profile?.Channels ?? []).Select(c => c.Id)
        .Concat((view.Agents ?? []).Select(a => a.Channel)).Distinct(StringComparer.Ordinal)];
    private static string ChannelName(string id) => id.Length == 0 ? "本机" : id;
    private async Task<Snapshot> ReadSnapshotAsync(CancellationToken ct)
    {
        // A cancelled local review must not make the shared Host session go offline.
        // Only cancel this wait. The session owns any refresh already in progress.
        ct.ThrowIfCancellationRequested();
        await _session.RefreshAsync().WaitAsync(ct);
        ct.ThrowIfCancellationRequested();
        return View;
    }

    private static TextBlock Text(double size, string value = "") => new()
    {
        Text = value, FontSize = size, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
    };
    private static StackPanel Row(params UIElement[] elements)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        foreach (var item in elements) row.Children.Add(item);
        return row;
    }
}
