using System.Net;
using System.Net.NetworkInformation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;
using Yomori.Contracts;
using Yomori.Helpers;
using Yomori.Lan;
using Yomori.Services;
using WinButton = Microsoft.UI.Xaml.Controls.Button;

namespace Yomori.Views;

internal sealed partial class LanSettings
{
    private bool _lanChoosingTasks;
    private readonly Dictionary<Guid, string> _lanTaskSummaries = new();
    private readonly ToggleSwitch _lanPower = new() { Header = "局域网直连" };
    private readonly StackPanel _lanConfig = new() { Spacing = 8 };
    private readonly ContentControl _lanConfigHost = new(), _lanLiveHost = new();
    private readonly ComboBox _lanNetwork = new() { Header = "专用网络 · 网卡 · IPv4 地址", MinWidth = 320 };
    private readonly TextBox _lanPort = new() { Header = "HTTPS 端口", Text = "8443", Width = 130, MaxLength = 5 };
    private readonly ComboBox _lanCertificate = new() { Header = "HTTPS 证书", MinWidth = 320 };
    private readonly TextBlock _lanTrust = Text(13), _lanStatus = Text(14, "已关闭，未监听局域网。"), _lanCode = Text(17);
    private readonly StackPanel _lanLive = new() { Spacing = 8, Visibility = Visibility.Collapsed };
    private readonly StackPanel _lanDevices = new() { Spacing = 8 };
    private readonly TextBlock _lanLink = Text(16);
    private readonly Image _lanQr = new() { Width = 200, Height = 200, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly DispatcherTimer _lanPoll = new() { Interval = TimeSpan.FromSeconds(1) };
    private LanDesktop? _lan;
    private bool _lanBusy, _lanPolling, _lanReset, _lanStopping;
    private (Guid Id, bool Pending, Guid? TaskGrantId)[] _lanShown = [];
    private string? _lanProfileVersion;

    private LanMediaAccess CurrentLanMedia(Snapshot view) =>
        _models.LanGrantFor(view).Host.Access
            .Restrict(view.AllowGraphics && view.Profile?.Policy?.AgentEnabled == true, true);

    private bool MatchesLanHost(LanDesktop desktop) => _connected && _view is { } view &&
        _id == desktop.Options.Workspace && view.Position.Epoch == desktop.Options.Epoch &&
        (!desktop.TasksEnabled || CanGrantLanTasks(view)) &&
        (!desktop.ObservationAvailable || CurrentLanMedia(view).Observation) &&
        (!desktop.InputAvailable || CurrentLanMedia(view).Input);

    private static string MediaReadiness(LanMediaAccess requested, LanDesktop desktop)
    {
        if (LanMediaHost.Package.Observation && !requested.Observation)
            return "\n本窗口没有本次后端的观察授权。如需观察，请在空闲时通过本次后台授权重启并明确允许观察。";
        if (requested.Observation && !desktop.ObservationAvailable)
            return "\n单窗口观察未就绪。请核对同一专项包的采集、编码和传输组件。若启动时未启用会话代理或图形宿主，请在空闲时重新启动后端并授权。";
        if (LanMediaHost.Package.Input && !requested.Input)
            return "\n本次后端未授权远程输入。如有需要，请在空闲时重新启动后端并单独授权。";
        if (requested.Input && !desktop.InputAvailable)
            return "\n远程输入未就绪。请核对配套的输入专项组件与本次后端授权。观察仍需单独申请。";
        return "";
    }

    private void AddLanSettings(StackPanel panel)
    {
        panel.Children.Add(_lanPower);
        panel.Children.Add(Text(13, "请先在本次后台授权中开启 Web 只读访问。同一专用子网的设备配对后默认只读。关闭开关、离开设置页或退出界面会断开所有设备，后台任务继续运行。"));
        panel.Children.Add(_lanStatus);
        _lanConfigHost.Content = _lanConfig;
        panel.Children.Add(_lanConfigHost);
        _lanConfig.Children.Add(LanButton("查找专用网络", async () =>
        {
            _lanNetwork.ItemsSource = null;
            var networks = await Task.Run(LanNetworks.Discover);
            if (_closed.IsCancellationRequested) return;
            _lanNetwork.ItemsSource = networks;
            _lanStatus.Text = networks.Length == 0 ? "未找到可用的专用有线或 Wi-Fi 网络，请检查 Windows 网络配置。" : "请选择网卡和匹配的证书，然后打开局域网直连。";
            if (networks.Length == 1) _lanNetwork.SelectedIndex = 0;
        }));
        _lanConfig.Children.Add(_lanNetwork);
        _lanConfig.Children.Add(_lanPort);
        _lanConfig.Children.Add(_lanCertificate);
        _lanConfig.Children.Add(LanButton("为选定地址创建本地证书…", CreateLanCertificateAsync));
        _lanConfig.Children.Add(_lanTrust);
        _lanNetwork.SelectionChanged += async (_, _) =>
        {
            _lanCertificate.ItemsSource = null;
            _lanTrust.Text = "";
            if (_lanNetwork.SelectedItem is not LanNetwork network) return;
            try { await ListLanCertificatesAsync(network); }
            catch
            {
                if (!_closed.IsCancellationRequested && ReferenceEquals(_lanNetwork.SelectedItem, network))
                    FailureLog.Write("settings.lan-list-certificates", localOnly: true, coalesce: true);
                _lanStatus.Text = "无法读取当前用户的个人证书，请检查证书存储。";
            }
        };
        _lanCertificate.SelectionChanged += (_, _) =>
        {
            _lanTrust.Text = _lanCertificate.SelectedItem is LanCertificate cert ?
                $"服务器证书 SHA-256  {cert.Sha256}" + (cert.RootPath == null ? "" :
                $"\n通过可信方式将以下公开证书传给手机，核对 SHA-256 后再信任。切勿跳过浏览器警告。\n{cert.RootPath}\n签发证书 SHA-256  {cert.RootSha256}") : "";
        };
        _lanLiveHost.Content = _lanLive;
        AddObservationSettings(panel);
        AddLanInputSettings(panel);
        panel.Children.Add(_lanLiveHost);
        _lanLive.Children.Add(Text(13, "用同一局域网的手机扫码，或在浏览器输入地址。"));
        _lanLive.Children.Add(Row(_lanLink, LanButton("复制地址", () =>
        {
            var package = new DataPackage();
            package.SetText(_lanLink.Text);
            Clipboard.SetContent(package);
            return Task.CompletedTask;
        })));
        _lanLive.Children.Add(_lanQr);
        _lanLive.Children.Add(_lanCode);
        _lanLive.Children.Add(LanButton("生成新配对码", async () =>
        {
            if (_lan is not { } desktop || !MatchesLanHost(desktop)) return;
            var state = await desktop.IssueAsync(_closed.Token);
            if (desktop == _lan) RenderLan(state);
        }));
        _lanLive.Children.Add(Text(13, "新配对码会取消待确认申请。请核对两端的四位确认码，再选择可见通道并批准。"));
        _lanLive.Children.Add(_lanDevices);
        _lanPower.Toggled += async (_, _) =>
        {
            if (_lanReset || _lanStopping) return;
            await RunLanAsync(_lanPower.IsOn ? StartLanAsync : () => StopLanAsync("已关闭局域网直连。"));
        };
        _lanPoll.Tick += async (_, _) => await PollLanAsync();
    }

    private async Task ListLanCertificatesAsync(LanNetwork network, string? selected = null)
    {
        var certificates = await Task.Run(() => LanCertificates.Find(IPAddress.Parse(network.Address)));
        if (!ReferenceEquals(_lanNetwork.SelectedItem, network) || _closed.IsCancellationRequested) return;
        _lanCertificate.ItemsSource = certificates;
        _lanCertificate.SelectedItem = certificates.FirstOrDefault(c => c.Sha256 == selected) ?? certificates.FirstOrDefault();
        if (certificates.Length == 0) _lanTrust.Text = "没有匹配的证书。可将已有证书导入当前用户的个人证书存储，或创建本地证书。";
    }

    private async Task CreateLanCertificateAsync()
    {
        if (_lanNetwork.SelectedItem is not LanNetwork network) throw new InvalidOperationException("请先选择专用网络。");
        var dialog = new ContentDialog { XamlRoot = _panel.XamlRoot, Title = "创建本地证书？",
            Content = $"为 {network.Address} 生成一年期服务器证书，私钥保存在此用户的 Windows 个人证书存储。公开签发证书保存到本机，需自行在手机上核对并信任。不会安装受信任根证书或修改防火墙。",
            PrimaryButtonText = "创建证书", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        if (await DialogHelper.ShowAsync(dialog) != ContentDialogResult.Primary || _closed.IsCancellationRequested ||
            !ReferenceEquals(_lanNetwork.SelectedItem, network)) return;
        var cert = await Task.Run(() => LanCertificates.CreateLocal(IPAddress.Parse(network.Address), network.PrefixLength));
        await ListLanCertificatesAsync(network, cert.Sha256);
    }

    private WinButton LanButton(string label, Func<Task> action)
    {
        var button = new WinButton { Content = label };
        button.Click += async (_, _) => await RunLanAsync(action);
        return button;
    }

    private async Task RunLanAsync(Func<Task> action)
    {
        if (_lanBusy || _closed.IsCancellationRequested) return;
        _lanBusy = true;
        _lanPower.IsEnabled = _lanConfigHost.IsEnabled = _lanLiveHost.IsEnabled = false;
        try { await action(); }
        catch (Exception ex)
        {
            var message = ex switch
            {
                InvalidOperationException => ex.Message,
                OperationCanceledException => "局域网组件超时或提前退出，请核对组件版本、端口和证书。",
                UnauthorizedAccessException => "无法核对组件身份或访问本机证书。",
                System.Security.Cryptography.CryptographicException => "证书不可用，请核对地址、有效期和私钥。",
                _ => "局域网组件不可用，请检查网卡、端口、证书和配套程序。"
            };
            if (_lan is { } current && !current.Running) await StopLanAsync(message);
            else _lanStatus.Text = message;

            // Validation and bridge failures both use InvalidOperationException. Only exclude known UI refusals.
            var expected = ex is InvalidOperationException && message is
                "请先接入后台。" or "请先选择专用网络。" or "请选择专用网络、有效的 HTTPS 证书和 1 至 65535 的端口。" or
                "后台已更换，请重新核对授权。" or "请先核对今天的安排和后端启动权限。" or
                "今天没有该设备可见的时段和通道。请先在电脑上核对安排。" or "后台、时段或任务已变化，请刷新后重新选择。" or
                "后台通道已变化，请重新配对。" or "设备数量已达上限，请先撤销旧设备。" or "设备请求已失效，请重新核对配对状态。" or
                "当前后端未授权远程任务操作，或工作区已重启。" or "所选时段、通道或任务编号不支持远程授权，请在本机操作。" or
                "授权范围过大，请减少勾选的时段或任务。";
            // HostChanged cancels startup on disconnect or replacement. A live bridge has its own timeouts.
            var retired = ex is OperationCanceledException && (!_connected || _view?.Position.Epoch != _startingEpoch);
            if (!_closed.IsCancellationRequested && !expected && !retired)
                FailureLog.Write("settings.lan-action", localOnly: true, coalesce: true);
        }
        finally
        {
            _lanReset = true;
            _lanPower.IsOn = _lan != null;
            _lanReset = _lanBusy = false;
            _lanPower.IsEnabled = _connected && !_lanStopping;
            _lanLiveHost.IsEnabled = true;
            _lanConfigHost.IsEnabled = _lan == null;
        }
    }

    private async Task StartLanAsync()
    {
        RequireConnected();
        if (_lanNetwork.SelectedItem is not LanNetwork network || _lanCertificate.SelectedItem is not LanCertificate cert ||
            !int.TryParse(_lanPort.Text, out var port) || port is < 1 or > 65535)
            throw new InvalidOperationException("请选择专用网络、有效的 HTTPS 证书和 1 至 65535 的端口。");
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
        _starting = startup;
        _startingEpoch = View.Position.Epoch;
        try { await OpenLanAsync(network, cert, port, startup.Token); }
        finally { _starting = null; }
    }

    private async Task OpenLanAsync(LanNetwork network, LanCertificate cert, int port, CancellationToken ct)
    {
        var options = new LanEndpointOptions(_id, _startingEpoch, network.AdapterId, network.NetworkId,
            network.Address, network.PrefixLength, port, cert.Sha256);
        _lanStatus.Text = "正在核对网络、证书和配套程序…";
        using var endpoint = await Task.Run(() => LanEndpoint.ResolveEndpoint(options));
        if (IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e =>
                e.Port == port && (e.Address.Equals(endpoint.Address) || e.Address.Equals(IPAddress.Any))))
            throw new InvalidOperationException($"TCP 端口 {port} 已被占用，请选择其他端口。");
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream))
        {
            writer.WriteBytes(endpoint.AddressQrPng());
            await writer.StoreAsync();
            writer.DetachStream();
        }
        stream.Seek(0);
        var bitmap = new BitmapImage();
        await bitmap.SetSourceAsync(stream);
        await ReadSnapshotAsync(ct);
        if (_id != options.Workspace || View.Position.Epoch != options.Epoch) throw new InvalidOperationException("后台已更换，请重新核对授权。");
        var media = CurrentLanMedia(View);
        var desktop = await LanDesktop.StartAsync(options, ct, CanGrantLanTasks(View), media);
        try
        {
            var state = await desktop.IssueAsync(ct);
            ct.ThrowIfCancellationRequested();
            RequireConnected();
            if (!MatchesLanHost(desktop) || media != CurrentLanMedia(View))
                throw new InvalidOperationException("后台已更换，请重新核对授权。");
            _lanLink.Text = endpoint.Origin;
            _lanQr.Source = bitmap;
            var requested = _models.LanGrantFor(View).Host.Access;
            _lanStatus.Text = $"正在监听 {network.AdapterName} · {endpoint.Origin}。{FirewallStatus()} 如需放行，仅允许 Yomori.Web.exe 的专用网络 TCP {port} 端口及所选本地子网。" + MediaReadiness(requested, desktop);
            _lanLive.Visibility = Visibility.Visible;
            _lan = desktop;
            ResetObservation(desktop.ObservationAvailable);
            ResetLanInput(desktop.InputAvailable);
            RenderLan(state);
            _lanPoll.Start();
        }
        catch
        {
            if (_lan == desktop) await StopLanAsync("局域网启动未完成，请重新核对后台和配套组件。");
            else await desktop.DisposeAsync();
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.settings-lan.open.7f0a8e33", handledRoute: true);
            throw;
        }
    }

    private static string FirewallStatus()
    {
        try
        {
            dynamic policy = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2", true)!)!;
            return policy.FirewallEnabled[2] ? "Windows 专用网络防火墙已启用，未检测端口放行规则。" : "Windows 专用网络防火墙已关闭。";
        }
        catch
        {
            FailureLog.Write("settings.lan-firewall-status", localOnly: true, coalesce: true);
            return "无法读取专用网络防火墙状态。";
        }
    }

    private async Task PollLanAsync()
    {
        // Keep the desktop lease alive while the user reviews a potentially long task list.
        if (_lan is not { } desktop || _lanPolling || _lanBusy && !_lanChoosingTasks) return;
        _lanPolling = true;
        try
        {
            if (!MatchesLanHost(desktop) || !desktop.Running)
                throw new InvalidOperationException();
            var state = await desktop.StateAsync(_closed.Token);
            if (desktop == _lan && !_lanBusy) RenderLan(state);
            if (desktop == _lan && desktop.InputAvailable) await PollLanInputAsync(desktop);
            if (desktop == _lan && desktop.ObservationAvailable) await PollObservationAsync(desktop);
        }
        catch
        {
            if (desktop == _lan)
            {
                await StopLanAsync("局域网访问已停止，请核对后台、专用网络和证书后重新开启。" +
                    (desktop.InputAvailable ? "如有正在进行的输入，请在本机核对原窗口的键鼠状态。" : ""));
                if (!_closed.IsCancellationRequested && _lan == null)
                    FailureLog.Write("settings.lan-poll", localOnly: true, coalesce: true);
            }
        }
        finally { _lanPolling = false; }
    }

    private async Task StopLanAsync(string message)
    {
        if (_lan is not { } desktop) return;
        _lan = null;
        // The control pipe revokes all sessions. Close it before touching a possibly
        // unloading XAML tree, even when a review or confirmation is still pending.
        var stopped = desktop.DisposeAsync();
        _lanStopping = true;
        _lanPower.IsEnabled = false;
        _lanPoll.Stop();
        ResetLanInput(false);
        ResetObservation(false);
        _lanLive.Visibility = Visibility.Collapsed;
        _lanDevices.Children.Clear();
        _lanShown = [];
        _lanProfileVersion = null;
        _lanTaskSummaries.Clear();
        _lanLink.Text = _lanCode.Text = "";
        _lanQr.Source = null;
        _lanReset = true;
        _lanPower.IsOn = false;
        _lanReset = false;
        _lanConfigHost.IsEnabled = true;
        try
        {
            await stopped;
            if (_closed.IsCancellationRequested) return;
            var listening = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e =>
                e.Port == desktop.Options.Port && e.Address.ToString() == desktop.Options.Address);
            if (_lan != null || _closed.IsCancellationRequested) return;
            _lanStatus.Text = listening ? "原地址仍有监听，请核对局域网组件和占用端口的程序。" : message;
        }
        catch
        {
            if (_lan == null && !_closed.IsCancellationRequested)
            {
                _lanStatus.Text = "无法确认局域网组件已退出，请核对监听端口。";
                FailureLog.Write("settings.lan-stop", localOnly: true, coalesce: true);
            }
        }
        finally
        {
            _lanStopping = false;
            if (!_closed.IsCancellationRequested && !_lanBusy) _lanPower.IsEnabled = _connected;
        }
    }

    private bool CanGrantLanTasks(Snapshot view) => _models.LanGrantFor(view).Tasks;

    private void AddLanTaskActions(LanDevice device, WinButton revoke)
    {
        var grant = LanButton(device.TaskGrantId == null ? "授予任务权限…" : "重新授权…", () => ChooseLanTasksAsync(device));
        if (device.TaskGrantId is not Guid id)
        {
            _lanDevices.Children.Add(Row(grant, revoke));
            return;
        }
        _lanDevices.Children.Add(Text(13, $"任务操作至 {device.TasksExpireAt?.ToLocalTime():MM-dd HH:mm:ss}\n" +
            _lanTaskSummaries.GetValueOrDefault(id, "请重新核对授权范围。")));
        _lanDevices.Children.Add(Row(grant, LanButton("撤销任务权限", async () =>
        {
            if (_lan is not { } desktop) return;
            var state = await desktop.RevokeTasksAsync(device.DeviceId, _closed.Token);
            if (desktop == _lan) RenderLan(state);
        }), revoke));
        _lanDevices.Children.Add(Text(13, "撤销任务权限后保留设备配对，已受理的任务继续运行。"));
    }

    private sealed class LanTaskChoice(string slot, string channel)
    {
        public readonly string Slot = slot, Channel = channel;
        public readonly CheckBox Start = new() { Content = "预检并启动" }, Stop = new() { Content = "停止本通道" };
        public readonly CheckBox Move = new() { Content = "移动" }, Toggle = new() { Content = "启用或停用" },
            Undo = new() { Content = "撤销本设备操作" };
        public readonly List<(string Id, CheckBox Choice)> Tasks = [];
    }

    private async Task ChooseLanTasksAsync(LanDevice device)
    {
        RequireConnected();
        var basis = View;
        if (_lan is not { TasksEnabled: true } desktop || !CanGrantLanTasks(basis) ||
            basis.TodayScope is not { } scope || basis.TodayKey == null || basis.Profile == null)
            throw new InvalidOperationException("请先核对今天的安排和后端启动权限。");

        var choices = new List<LanTaskChoice>();
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(Text(14, $"{device.DeviceName} · 今天 {basis.TodayKey} · 规则 {scope}\n仅勾选需要的权限。重新授权会替换原范围。停止只作用于指定通道。编排会修改当前规则，同一任务编号的所有排期项共用授权。"));
        var duration = new ComboBox { Header = "有效时间（不超过配对期限）", ItemsSource = new[] { "15 分钟", "30 分钟", "1 小时" }, SelectedIndex = 0 };
        body.Children.Add(duration);
        var tasks = basis.Tasks.ToDictionary(t => t.Id, StringComparer.Ordinal);
        foreach (var slot in basis.Today)
        foreach (var queue in slot.Queues ?? [])
        {
            if (!device.Channels.Contains(queue.Channel) || !_channels.Contains(queue.Channel)) continue;
            var row = new LanTaskChoice(slot.Id, queue.Channel);
            choices.Add(row);
            var panel = new StackPanel { Spacing = 4 };
            panel.Children.Add(Row(row.Start, row.Stop));
            foreach (var id in queue.Tasks.Distinct(StringComparer.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(id) || !tasks.TryGetValue(id, out var task)) continue;
                row.Tasks.Add((id, new CheckBox { Content = Text(13, $"{task.Name} · {id}") }));
            }
            if (row.Tasks.Count > 0)
            {
                panel.Children.Add(Text(13, "允许编排下列选中任务，移动经过的任务也须选中。"));
                panel.Children.Add(Row(row.Move, row.Toggle, row.Undo));
                foreach (var task in row.Tasks) panel.Children.Add(task.Choice);
            }
            body.Children.Add(new Expander { Header = Text(14, $"{slot.Time ?? "手动"} · {slot.Id} · {ChannelName(queue.Channel)}"),
                HorizontalAlignment = HorizontalAlignment.Stretch, Content = panel });
        }
        if (choices.Count == 0) throw new InvalidOperationException("今天没有该设备可见的时段和通道。请先在电脑上核对安排。");

        var error = Text(13);
        var dialog = new ContentDialog { XamlRoot = _panel.XamlRoot, Title = "选择远程任务权限",
            Content = new StackPanel { Spacing = 6, Children = { new ScrollViewer { Content = body, MaxHeight = 390 }, error } },
            PrimaryButtonText = "确认授权", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        var control = new List<WebTaskQueueAccess>();
        var edits = new List<WebTaskEditAccess>();
        dialog.PrimaryButtonClick += (_, args) =>
        {
            control.Clear();
            edits.Clear();
            foreach (var row in choices)
            {
                bool start = row.Start.IsChecked == true, stop = row.Stop.IsChecked == true;
                if (start || stop) control.Add(new(row.Slot, row.Channel, start, start, stop));
                bool move = row.Move.IsChecked == true, toggle = row.Toggle.IsChecked == true, undo = row.Undo.IsChecked == true;
                var selected = row.Tasks.Where(t => t.Choice.IsChecked == true).Select(t => t.Id).ToArray();
                if (!move && !toggle && !undo && selected.Length == 0) continue;
                if (!move && !toggle || selected.Length == 0)
                {
                    error.Text = $"{row.Slot} · {ChannelName(row.Channel)} 请同时选择编排任务和移动或启停权限。";
                    args.Cancel = true;
                    return;
                }
                edits.Add(new(scope, row.Slot, row.Channel, [.. selected], move, toggle, undo));
            }
            if (control.Count == 0 && edits.Count == 0)
            {
                error.Text = "请展开时段并选择权限。若要撤销，请取消并选择「撤销任务权限」。";
                args.Cancel = true;
            }
        };
        _lanChoosingTasks = true;
        try { if (await DialogHelper.ShowAsync(dialog) != ContentDialogResult.Primary) return; }
        finally { _lanChoosingTasks = false; }

        if (desktop != _lan || !MatchesLanHost(desktop)) return;
        var latest = await ReadSnapshotAsync(_closed.Token);
        if (desktop != _lan || !_connected || !CanGrantLanTasks(latest) || latest.Position.Epoch != basis.Position.Epoch ||
            latest.TodayKey != basis.TodayKey || latest.TodayScope != scope || latest.Revision != basis.Revision ||
            latest.Profile?.Version != basis.Profile.Version)
            throw new InvalidOperationException("后台、时段或任务已变化，请刷新后重新选择。");
        var expires = DateTimeOffset.UtcNow.AddMinutes(duration.SelectedIndex switch { 1 => 30, 2 => 60, _ => 15 });
        var access = new WebTaskAccess(WebTaskAccess.CurrentVersion, _id, device.DeviceId, desktop.Options.Epoch,
            Guid.NewGuid(), expires < device.ExpiresAt ? expires : device.ExpiresAt, [.. control], [.. edits]);
        var state = await desktop.GrantTasksAsync(access, _closed.Token);
        if (desktop != _lan) return;
        if (state.Devices.SingleOrDefault(d => d.DeviceId == device.DeviceId)?.TaskGrantId is Guid grantId)
            _lanTaskSummaries[grantId] = string.Join("\n", control.Select(q =>
                $"{q.Slot} · {ChannelName(q.Channel)} · {(q.Start ? "预检并启动 " : "")}{(q.Stop ? "停止本通道" : "")}")
                .Concat(edits.Select(q => $"{q.Scope} · {q.Slot} · {ChannelName(q.Channel)} · {(q.Move ? "移动 " : "")}{(q.Toggle ? "启停 " : "")}{(q.Undo ? "撤销 " : "")}· {string.Join("、", q.TaskIds)}")));
        RenderLan(state);
    }

    private void RenderLan(PairingState state)
    {
        if (_lan is not { } active || !MatchesLanHost(active)) return;
        _lanCode.Text = state.Code == null ? "没有有效配对码" : $"配对码  {state.Code}  ·  {state.ExpiresAt?.ToLocalTime():HH:mm:ss} 前有效";
        var devices = state.Devices.Select(d => (d.DeviceId, d.Confirmation != null, d.TaskGrantId)).ToArray();
        if (_lanShown.SequenceEqual(devices) && _lanProfileVersion == _view?.Profile?.Version) return;
        _lanShown = devices;
        _lanProfileVersion = _view?.Profile?.Version;
        _lanDevices.Children.Clear();
        foreach (var id in _lanTaskSummaries.Keys.Where(id => !devices.Any(d => d.TaskGrantId == id)).ToArray())
            _lanTaskSummaries.Remove(id);
        if (_lan is { TasksEnabled: false } && devices.Length > 0)
            _lanDevices.Children.Add(Text(13, "本次任务只读。如需授权任务操作，请在空闲时通过本次后台授权重启，同时打开 Web 只读和任务操作开关。"));
        var profile = _lanProfileVersion;
        foreach (var device in state.Devices)
        {
            var label = _lan is { ObservationAvailable: true } or { InputAvailable: true } ?
                ObservationDevice(device.DeviceName, device.DeviceId) : device.DeviceName;
            _lanDevices.Children.Add(Text(15, $"{label}  ·  {device.ExpiresAt.ToLocalTime():HH:mm:ss} 前有效"));
            var revoke = LanButton(device.Confirmation == null ? "撤销访问" : "拒绝", async () =>
            {
                if (active != _lan) return;
                var updated = await active.RevokeAsync(device.DeviceId, _closed.Token);
                if (active == _lan) RenderLan(updated);
            });
            if (device.Confirmation == null)
            {
                var mode = device.TaskGrantId == null ? "任务只读" : "已授权部分任务操作";
                _lanDevices.Children.Add(Text(13, mode + " · " + (device.Channels.Length == 0 ? "仅主机状态" : string.Join("、", device.Channels.Select(ChannelName)))));
                if (_lan is { TasksEnabled: true } && device.Channels.Length > 0) AddLanTaskActions(device, revoke);
                else _lanDevices.Children.Add(revoke);
                continue;
            }
            _lanDevices.Children.Add(Text(18, $"请核对确认码  {device.Confirmation}"));
            var choices = new List<CheckBox>();
            foreach (var id in _channels)
            {
                var name = View.Profile?.Channels.FirstOrDefault(c => c.Id == id)?.Name ?? ChannelName(id);
                var check = new CheckBox { Content = "允许查看 · " + name, Tag = id };
                choices.Add(check);
                _lanDevices.Children.Add(check);
            }
            _lanDevices.Children.Add(Row(LanButton("确认只读配对", async () =>
            {
                var channels = choices.Where(c => c.IsChecked == true).Select(c => (string)c.Tag).ToArray();
                if (active != _lan || !MatchesLanHost(active)) return;
                var latest = await ReadSnapshotAsync(_closed.Token);
                if (active != _lan || !MatchesLanHost(active) || latest.Profile?.Version != profile ||
                    channels.Except(Channels(latest), StringComparer.Ordinal).Any()) throw new InvalidOperationException("后台通道已变化，请重新配对。");
                var approved = await active.ApproveAsync(device.DeviceId, channels, _closed.Token);
                if (active == _lan) RenderLan(approved);
            }), revoke));
        }
    }
}
