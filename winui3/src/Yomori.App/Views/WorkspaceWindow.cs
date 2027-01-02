using System.Diagnostics;
using System.IO;
using Yomori.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Client;
using Yomori.Contracts;
using WinButton = Microsoft.UI.Xaml.Controls.Button;

namespace Yomori;

// Explicit isolated entry. Consumes projections only.
internal sealed partial class WorkspaceWindow : Window
{
    private readonly Guid _id;
    private readonly HostClient _client;
    private readonly CancellationTokenSource _closed = new();
    private readonly ContentControl _sessionActions = new();
    private readonly TextBlock _state = Text(14);
    private readonly TextBlock _message = Text(14);
    private readonly WinButton _cancelExit = new() { Content = "任务全部成功，即将退出工作区 · 取消本次自动退出", Visibility = Visibility.Collapsed };
    private readonly TextBlock _history = Text(14);
    private readonly TextBlock _detailTitle = Text(16);
    private readonly TextBlock _detail = Text(14);
    private readonly ComboBox _noticePicker = new() { Header = "工作区通知", Width = 410 };
    private Yomori.Contracts.Notice[] _noticeRows = [];
    private readonly ComboBox _runs = new() { Header = "选择运行记录", Width = 410 };
    private string[] _runIds = [];
    private string? _selectedRun = Program.WorkspaceRun;
    private string? _shownRun;
    private readonly TextBlock _notices = Text(14);
    private readonly StackPanel _online = new() { Spacing = 12 };
    private readonly ContentControl _commands = new() { IsEnabled = false, HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly ContentControl _startup = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly StackPanel _launch = new() { Spacing = 8 };
    private readonly ComboBox _channel = new() { Header = "目标通道", Width = 240 };
    private readonly ToggleSwitch _shots = new() { Header = "本次允许代理异常截图及历史查看", IsEnabled = false };
    private readonly ToggleSwitch _agent = new() { Header = "启用独立会话代理通道" };
    private readonly ToggleSwitch _desktop = new() { Header = "允许手动打开系统远程桌面" };
    private readonly TextBlock _desktopState = Text(14);
    private WorkspacePreviewWindow? _preview;
    private readonly ComboBox _scripts = new() { Header = "工作区脚本", Width = 260 };
    private readonly ComboBox _tasks = new() { Header = "任务库", Width = 260 };
    private readonly ComboBox _slots = new() { Header = "今天的时段", Width = 260 };
    private readonly TextBox _name = new() { Header = "任务名称", Width = 260, MaxLength = 120 };
    private readonly TextBox _time = new() { Header = "新时段时刻", PlaceholderText = "HH:mm，留空仅手动启动", Width = 260 };
    private readonly ToggleSwitch _automatic = new() { Header = "日历自动运行" };
    private readonly ToggleSwitch _notifications = new() { Header = "批次完成通知" };
    private readonly ToggleSwitch _allow = new() { Header = "允许此工作区执行本机程序" };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly string _server = Path.Combine(AppContext.BaseDirectory, "server");
    private Snapshot? _view;
    private bool _busy, _checkingChanges, _rendering, _connected, _allowClose;
    private bool _dirty => _taskRevision.HasValue || _slotRevision.HasValue;
    private Guid? _unconfirmed;
    private bool _acceptedAwaitingRefresh;
    private long? _taskRevision, _slotRevision;
    private string? _draftTask;

    internal WorkspaceWindow(Guid id)
    {
        _id = id;
        _homeSource = new(NavigateHome);
        Home = new(_homeSource, null);
        _client = new(id, _server);
        Title = "Yomori · 独立工作区";
        AppWindow.Resize(new Windows.Graphics.SizeInt32(880, 820));
        var body = new StackPanel { Spacing = 14, Padding = new Thickness(28), MaxWidth = 920,
            HorizontalAlignment = HorizontalAlignment.Stretch };
        Content = new ScrollViewer { Content = body };
        body.Children.Add(Text(26, "独立工作区"));
        body.Children.Add(Text(13, $"{id:N}  ·  使用单独的任务和日历。关闭此窗口后，后台仍会继续运行。"));
        AddWorkspaceSelector(body);
        body.Children.Add(_state);
        body.Children.Add(_message);
        body.Children.Add(_cancelExit);
        _cancelExit.Click += async (_, _) => await GuardAsync(CancelAutoExitAsync);
        body.Children.Add(_detailTitle);
        body.Children.Add(_detail);
        body.Children.Add(_findingText);
        _sessionActions.Content = Row(ButtonFor("重新接入", RefreshAsync), ButtonFor("查询上次操作", QueryAsync),
            ButtonFor("仅退出界面", CloseAsync));
        body.Children.Add(_sessionActions);
        _startup.Content = _launch;
        body.Children.Add(_startup);
        _launch.Children.Add(_allow);
        _launch.Children.Add(Text(13, "仅授权后端启动时 scripts 中已有的程序。请先确认整个目录可信，添加或更新程序后需重新启动后端并授权。"));
        _launch.Children.Add(_replayAccess);
        _launch.Children.Add(Text(13, "需允许本机程序。核对每个回放后，定时任务也可在界面关闭时移动鼠标并点击本机窗口。"));
        _launch.Children.Add(_agent);
        _launch.Children.Add(Text(13, "单通道需配置 agent-target.json 和 agent.key，多通道使用 agent-targets.json 和各自的 agent-通道名.key。单独启用监听仅允许向指定的本机 Windows 会话派发程序。"));
        AddLaunchPermissions();
        _launch.Children.Add(_shots);
        _launch.Children.Add(Text(13, "仍按工作区配置决定超时或日志异常时是否截图。截图可能包含桌面隐私，保存在代理会话和工作区，本次重启后需重新授权。"));
        _launch.Children.Add(_graphics);
        _launch.Children.Add(Text(13, "允许手动启动独立的 ActiveX 或 FreeRDP 图形进程。连接前核对目标，工作区没有凭据时由 Windows 询问。关闭界面只解除显示。"));
        _launch.Children.Add(_autoConnectAccess);
        _launch.Children.Add(Text(13, "需同时启用代理和图形宿主。仅连接清单明确指定且已保存工作区凭据的本机通道。"));
        _launch.Children.Add(_manualAccess);
        _launch.Children.Add(Text(13, "在单路纹理窗口中手动开启后才能发送点击和单键，可分别开启鼠标拖动、键盘长按与 Ctrl 或 Shift 组合键。多画面保持只读，失焦后需重新开启。"));
        _launch.Children.Add(_desktop);
        _launch.Children.Add(Text(13, "读取工作区 desktop-target.json。连接前显示目标，登录由系统客户端确认，关闭界面或退出后端均保留系统窗口。"));
        _launch.Children.Add(ButtonFor("启动独立后端", LaunchAsync));
        _commands.Content = _online;
        body.Children.Add(_commands);
        _online.Children.Add(Row(ButtonFor("工作区首页", OpenHomeAsync), ButtonFor("通道管理", OpenChannelsAsync), ButtonFor("工作区引导", ShowWorkspaceWizardAsync)));
        _online.Children.Add(_setupStatus);
        AddProfileControls();
        AddPackageControls();
        _online.Children.Add(Row(Text(20, "任务与日历"), ButtonFor("任务库与今日安排", () => OpenTasksAsync(false))));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_name, "工作区任务名称");
        _online.Children.Add(Row(_name, _scripts, ButtonFor("选择程序文件", PickProgramAsync)));
        _online.Children.Add(Row(ButtonFor("添加任务", () => SaveTaskAsync(false)), ButtonFor("保存所选任务", () => SaveTaskAsync(true)),
            ButtonFor("放弃草稿", DiscardAsync)));
        AddRuleControls();
        _online.Children.Add(Row(_tasks, _time, ButtonFor("复制所选任务", CopyTaskAsync)));
        _online.Children.Add(Row(_channel, ButtonFor("添加时段", AddSlotAsync), ButtonFor("追加到所选时段", () => EditEntryAsync("append-entry"))));
        _online.Children.Add(ButtonFor("检查所选通道的代理和登录任务", InspectAgentAsync));
        AddStepControls();
        AddQueueControls();
        _online.Children.Add(Row(_slots, ButtonFor("检查所选时段", CheckSlotAsync), ButtonFor("启动所选时段", StartAsync), ButtonFor("停止当前批次", StopAsync)));
        _online.Children.Add(Row(ButtonFor("撤销上次编排", UndoAsync), ButtonFor("删除所选任务", () => DeleteAsync(true)),
            ButtonFor("删除规则时段", () => DeleteAsync(false)), ButtonFor("导入 V2 副本", ImportAsync)));
        _online.Children.Add(_automatic);
        _online.Children.Add(Text(13, "启用后，后端按本机时间检查今天的安排。错过的时段不会自动补跑。"));
        body.Children.Add(ButtonFor("核实中断记录", ResolveAsync));
        _online.Children.Add(Text(20, "近期运行"));
        _online.Children.Add(Row(ButtonFor("日志页", () => OpenWorkspacePageAsync(false)), ButtonFor("耗时统计", () => OpenWorkspacePageAsync(true))));
        AddGraphicsControls();
        _online.Children.Add(_desktopState);
        _online.Children.Add(Row(ButtonFor("打开系统远程桌面", OpenDesktopAsync), ButtonFor("只读预览", PreviewAsync)));
        _online.Children.Add(_totals);
        _online.Children.Add(_steps);
        _online.Children.Add(_panelLines);
        _online.Children.Add(_history);
        _online.Children.Add(Row(_runs, ButtonFor("查看记录", async () =>
        {
            _selectedRun = _runIds.ElementAtOrDefault(_runs.SelectedIndex) ?? throw new InvalidOperationException("请先选择批次。");
            await ShowRunAsync(View.Position.Epoch);
        }), ButtonFor("收起记录", async () => { _selectedRun = _shownRun = null; _detailTitle.Text = _detail.Text = ""; await ReleaseFindingsAsync(); })));
        _online.Children.Add(Row(ButtonFor("查看异常与警告", () => ReadFindingsAsync(0)),
            ButtonFor("下一页异常", () => ReadFindingsAsync(_nextFinding)), ButtonFor("收起异常", ReleaseFindingsAsync), ButtonFor("查看异常截图", ShowShotsAsync)));
        _online.Children.Add(Text(20, "工作区通知"));
        _online.Children.Add(_notices);
        _online.Children.Add(Row(_noticePicker, ButtonFor("查看通知对应批次", OpenNoticeAsync)));
        _online.Children.Add(Row(ButtonFor("标记最早的未读通知", ReadNoticeAsync), ButtonFor("结束维护", () => SendAsync(new("resume"))), ButtonFor("退出全部", ShutdownAsync)));
        _name.TextChanging += (_, _) => MarkDirty();
        _time.TextChanging += (_, _) => { if (!_rendering && _view != null) _slotRevision ??= _view.Revision; };
        _scripts.SelectionChanged += (_, _) => MarkDirty();
        _automatic.Toggled += async (_, _) =>
        {
            if (!_rendering) await GuardAsync(() => SendAsync(new("automatic", Guid.NewGuid(), View.Revision, Enabled: _automatic.IsOn)));
        };
        _notifications.Toggled += async (_, _) =>
        {
            if (!_rendering) await GuardAsync(() => SendAsync(new("settings", Guid.NewGuid(), View.Settings.Revision, Enabled: _notifications.IsOn)));
        };
        _timer.Tick += async (_, _) => await PollAsync();
        AppWindow.Closing += async (_, e) =>
        {
            if (_allowClose || (!_dirty && !_busy && !_unconfirmed.HasValue && _channelPage?.EditingChannel != true)) return;
            e.Cancel = true;
            if (!_busy) await GuardAsync(CloseAsync);
        };
        Closed += async (_, _) => { _timer.Stop(); _closed.Cancel(); CloseWorkspacePages(); _preview?.Close(); ReleaseDisplays(); await ReleaseFindingsAsync(); };
        _timer.Start();
        _ = GuardAsync(RefreshAsync);
    }

    private Snapshot View => _view ?? throw new InvalidOperationException("请先接入后台。");
    private TaskInfo? SelectedTask => _tasks.SelectedIndex < 0 ? null : _view?.Tasks.ElementAtOrDefault(_tasks.SelectedIndex);
    private void MarkDirty()
    {
        if (_rendering || _view == null) return;
        if (_taskRevision.HasValue) return;
        _draftTask = SelectedTask?.Id;
        _taskRevision = _view.Revision;
        _tasks.IsEnabled = false;
    }
    private void LoadTaskFields()
    {
        if (_taskRevision.HasValue) return;
        bool prior = _rendering;
        _rendering = true;
        try
        {
            _name.Text = SelectedTask?.Name ?? "";
            _scripts.SelectedItem = SelectedTask?.Executable;
        }
        finally { _rendering = prior; }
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
    private WinButton ButtonFor(string label, Func<Task> action)
    {
        var button = new WinButton { Content = label, VerticalAlignment = VerticalAlignment.Bottom };
        button.Click += async (_, _) => await GuardAsync(action);
        return button;
    }
    private void DisconnectWorkspace()
    {
        _connected = false;
        _commands.IsEnabled = false;
        _channelPage?.SetWorkspaceWritable(false);
        _cancelExit.Visibility = Visibility.Collapsed;
        _launch.Visibility = Visibility.Visible;
        _state.Text = "无法确认后台连接。请核对目录、权限和版本后重新接入。";
        CloseWorkspacePages();
        _preview?.Close();
        ReleaseDisplays();
    }
    private async Task GuardAsync(Func<Task> action)
    {
        if (_busy || _closed.IsCancellationRequested) return;
        _busy = true;
        _sessionActions.IsEnabled = false;
        _commands.IsEnabled = _startup.IsEnabled = false;
        try { await action(); }
        catch (Exception ex) when (!_closed.IsCancellationRequested)
        {
            FailureLog.Write("workspace.command", ex, localOnly: true);
            if (ex is IOException or TimeoutException or OperationCanceledException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
                DisconnectWorkspace();
            _message.Text = _acceptedAwaitingRefresh
                ? $"后台已受理操作 {_unconfirmed}，界面刷新失败。请查询上次操作，勿重复提交。"
                : _unconfirmed.HasValue ? $"操作 {_unconfirmed} 未确认，请先查询，勿重复提交。" : ex.Message;
        }
        catch (Exception ex) when (_closed.IsCancellationRequested)
        {
            FailureLog.Write("workspace.closing", ex, level: FailureLog.Level.Info, localOnly: true);
        }
        finally
        {
            _busy = false;
            if (!_closed.IsCancellationRequested)
            {
                _sessionActions.IsEnabled = _startup.IsEnabled = true;
                _commands.IsEnabled = _connected && !_unconfirmed.HasValue;
                _channelPage?.SetWorkspaceWritable(_commands.IsEnabled);
                _rendering = true;
                _automatic.IsOn = _view?.Automatic ?? false;
                _notifications.IsOn = _view?.Settings.Notifications ?? false;
                if (_view?.Profile is { } profile) RenderPreferences(profile);
                _rendering = false;
            }
        }
    }
    private async Task<Reply> ReadAsync(Command c, Guid epoch)
    {
        var r = await _client.SendAsync(c, epoch, _closed.Token);
        if (r.Error?.Code is "auto-exit" or "closing" or "resync") throw new InvalidDataException("后台已退出或更换，请重新接入。");
        if (r.Error is { } f) throw new InvalidOperationException(f.Message + " " + f.Action);
        return r;
    }
    private void RequireConnected()
    {
        if (!_connected || _closed.IsCancellationRequested) throw new InvalidOperationException("请先重新接入后台。");
        if (_unconfirmed != null) throw new InvalidOperationException("请先查询上次操作。");
    }
    // Ephemeral grants have no durable operation ID. Never retry them or submit to a new Host.
    private Task<Reply> SendSessionCommandAsync(Command c, Guid epoch)
    {
        RequireConnected();
        if (epoch != View.Position.Epoch) throw new InvalidOperationException("后台已更换，请重新确认。");
        return ReadAsync(c, epoch);
    }
    private async Task CancelAutoExitAsync()
    {
        if (!_connected || View.AutoExitBatch is not { } batch) return;
        var result = await _client.SendAsync(new("cancel-auto-exit", Target: batch), View.Position.Epoch, _closed.Token);
        _cancelExit.Visibility = Visibility.Collapsed;
        _message.Text = result.Error?.Message ?? "已取消本次自动退出。";
        if (result.Error?.Code is "auto-exit" or "closing") DisconnectWorkspace();
        else await RefreshAsync();
    }
    private async Task PollAsync()
    {
        bool CanExit() => !_dirty && !_unconfirmed.HasValue && _channelPage?.EditingChannel != true && !_findingPending;
        if (!_connected || _busy || _checkingChanges || _closed.IsCancellationRequested) return;
        // An idle cursor read must not swallow a button press or overwrite the result
        // of a newer action. Apply only to the exact snapshot that started the read.
        var basis = View;
        Reply r;
        _checkingChanges = true;
        try
        {
            r = await _client.SendAsync(new("changes", After: basis.Position), basis.Position.Epoch, _closed.Token);
        }
        catch (Exception error)
        {
            if (!_closed.IsCancellationRequested && _connected && !_busy && ReferenceEquals(_view, basis))
                await GuardAsync(() => Task.FromException(error));
            else FailureLog.Write("workspace.poll-retired", error, level: FailureLog.Level.Info, localOnly: true);
            return;
        }
        finally { _checkingChanges = false; }
        if (_closed.IsCancellationRequested || !_connected || _busy || !ReferenceEquals(_view, basis)) return;
        if (r.Error?.Code == "auto-exit")
        {
            if (CanExit()) { _allowClose = true; Close(); }
            else
            {
                DisconnectWorkspace();
                _message.Text = "后台已按完成策略退出。界面仍保留，请检查草稿后重新接入。";
            }
            return;
        }
        if (r.Changes?.Any(c => c.Kind == "auto-exit-cancelled") == true)
            _message.Text = "本次自动退出已取消。";
        bool refresh = r.Error != null || r.Changes is { Length: > 0 };
        if (!refresh && (View.AutoExitBatch == null || CanExit()) && !_findingPending) return;
        await GuardAsync(async () =>
        {
            if (refresh) await RefreshAsync();
            if (View.AutoExitBatch != null && !CanExit()) await CancelAutoExitAsync();
            if (_connected && _findingPending && _findingBatch == _selectedRun) await ReadFindingsAsync(0);
        });
    }
    private async Task RefreshAsync()
    {
        var view = await _client.ReadSnapshotAsync(_closed.Token);
        if (_view != null && _view.Position.Epoch != view.Position.Epoch) CloseWorkspacePages();
        var scripts = new List<string>();
        Reply scriptPage;
        do
        {
            scriptPage = await ReadAsync(new("scripts", Offset: scripts.Count), view.Position.Epoch);
            scripts.AddRange(scriptPage.Scripts!);
        } while (scriptPage.More && scriptPage.Scripts!.Length != 0);
        var totals = (await ReadAsync(new("totals"), view.Position.Epoch)).Totals!;
        var activities = (await ReadAsync(new("activity", Target: view.Latest?.Batch), view.Position.Epoch)).Activity!;
        var lines = (await ReadAsync(new("script-lines", Target: view.Latest?.Batch), view.Position.Epoch)).Lines!;
        var history = (await ReadAsync(new("history"), view.Position.Epoch)).History!;
        var notices = (await ReadAsync(new("notices"), view.Position.Epoch)).Notices!;
        if (_findingBatch != null && (_findingEpoch != view.Position.Epoch || view.Maintenance || view.Unresolved.HasValue ||
            _view?.Profile?.AnalyzeHistory != view.Profile?.AnalyzeHistory || _view?.Profile?.LogModel != view.Profile?.LogModel)) await ReleaseFindingsAsync();
        if (_selectedRun != null) await ShowRunAsync(view.Position.Epoch);
        var rule = await ReadRuleAsync(view, _scope);
        _rendering = true;
        try
        {
            bool first = _view == null;
            var selectedTask = SelectedTask?.Id;
            var selectedScript = _scripts.SelectedItem as string;
            var channel = _channels.ElementAtOrDefault(_channel.SelectedIndex);
            var configured = view.Profile?.Channels ?? [];
            _channels = ["", .. configured.Select(c => c.Id).Concat((view.Agents ?? []).Select(a => a.Channel)).Distinct(StringComparer.Ordinal)];
            _channel.ItemsSource = _channels.Select(id => configured.FirstOrDefault(c => c.Id == id) is { } row
                ? $"{row.Name} · {id}{(row.Enabled ? "" : "（已停用）")}" : ChannelName(id)).ToArray();
            _channel.SelectedIndex = first ? 0 : Array.IndexOf(_channels, channel);
            var selectedSlot = _slots.SelectedIndex >= 0 ? _view?.Today.ElementAtOrDefault(_slots.SelectedIndex)?.Id : null;
            _view = view;
            _cancelExit.Visibility = view.AutoExitBatch == null ? Visibility.Collapsed : Visibility.Visible;
            if (view.Profile != null) RenderProfile(view.Profile);
            RenderGraphics(view);
            RenderRule(rule);
            RenderRunning(view.Active);
            if (_preview != null && !_preview.Matches(view.Desktop)) _preview.Close();
            _desktopState.Text = view.Desktop is { } d
                ? $"系统远程桌面  ·  {d.Host}:{d.Port}  ·  {d.User}  ·  " +
                  (d.Pid is int pid ? $"客户端 PID {pid}，登录状态请在系统窗口确认" : "尚未打开")
                : "系统远程桌面未启用";
            _connected = true;
            _launch.Visibility = Visibility.Collapsed;
            _state.Text = $"日历修订 {view.Revision}  ·  " + (view.Active is { } run ? $"正在执行 {run.Batch}" : "空闲") +
                string.Concat((view.Agents ?? []).Select(a => $"  ·  {a.Channel} 代理{(a.Online ? "在线" : "离线")}")) +
                (view.TrayInstalled == false ? "  ·  托盘不可用，请保留工作区标识以便重连。" : "") +
                (view.CanRunLocal ? "  ·  已授权本机执行" : "") + (view.Maintenance ? "  ·  维护中" : "") + (view.Warning == null ? "" : "  ·  " + view.Warning) +
                $"  ·  {view.Tasks.Length} 个任务，今日 {view.Today.Length} 个时段";
            _scripts.ItemsSource = scripts;
            _scripts.SelectedItem = selectedScript;
            _tasks.ItemsSource = view.Tasks.Select(t => t.Name).ToArray();
            _tasks.SelectedIndex = first && view.Tasks.Length > 0 ? 0 : Array.FindIndex(view.Tasks, t => t.Id == selectedTask);
            LoadTaskFields();
            RenderChildren();
            RenderActivity(totals, activities);
            RenderPackage(view.Package);
            _panelLines.Text = lines.Length == 0 ? "" : "最近批次的脚本日志" + Environment.NewLine +
                string.Join(Environment.NewLine, lines.Take(12).Reverse().Select(r => $"{r.Time}  {ChannelName(r.Channel)} · {r.Task}  {r.Text}"));
            _slots.Header = $"今天可执行的时段 · {view.TodayKey}";
            var captions = view.Today.Select(SlotLabel).ToArray();
            _slots.ItemsSource = captions;
            _homeSource.Update(view, captions, history, activities);
            _taskPage?.UpdateWorkspace(view);
            _channelPage?.UpdateWorkspace(view);
            _slots.SelectedIndex = first && view.Today.Length > 0 ? 0 : Array.FindIndex(view.Today, s => s.Id == selectedSlot);
            var selectedRun = _runIds.ElementAtOrDefault(_runs.SelectedIndex) ?? _selectedRun;
            _runIds = history.Select(r => r.Batch).ToArray();
            _runs.ItemsSource = history.Select(r => $"{r.Started.ToLocalTime():MM-dd HH:mm:ss} · {Label(r.State)} · {r.Batch}").ToArray();
            _runs.SelectedIndex = Array.IndexOf(_runIds, selectedRun);
            _history.Text = history.Length == 0 ? "暂无运行记录" : string.Join(Environment.NewLine, history.Take(8).Select(r =>
                $"{r.Started.ToLocalTime():MM-dd HH:mm:ss}  {Label(r.State)}  {r.Batch}  {r.Reason}" +
                string.Concat((r.Channels ?? []).Select(c => $"\n    {ChannelName(c.Channel)} · {Label(c.State)} {c.Reason}"))));
            var selectedNotice = _noticeRows.ElementAtOrDefault(_noticePicker.SelectedIndex)?.Id;
            _noticeRows = notices;
            _noticePicker.ItemsSource = notices.Select(n => (n.Read ? "" : "●  ") + n.Title + " · " + n.Message).ToArray();
            int previousNotice = Array.FindIndex(notices, n => n.Id == selectedNotice);
            _noticePicker.SelectedIndex = previousNotice >= 0 ? previousNotice : notices.Length == 0 ? -1 : 0;
            _notices.Text = notices.Length == 0 ? "暂无通知" : string.Join(Environment.NewLine, notices.Take(6).Select(n =>
                (n.Read ? "" : "●  ") + n.Title + "  " + n.Message));
        }
        finally { _rendering = false; }
        bool pending = view.Profile?.Policy?.WizardPending == true;
        _setupStatus.Text = pending ? "尚未完成引导。可查看和编辑安排，后台不会执行任务、连接画面或安装脚本。" : "";
        _setupStatus.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
        if (pending && !view.Maintenance && !view.Unresolved.HasValue && _offeredWizard != view.Position.Epoch && Content.XamlRoot != null)
        {
            _offeredWizard = view.Position.Epoch;
            await ShowWorkspaceWizardAsync();
        }
    }
    private static string Label(string state) => state switch
    {
        "launched" => "已启动，未等待退出", "started" => "已开始", "completed" => "已完成", "running" => "运行中", "stopped" => "已停止", "failed" => "失败",
        "queued" => "已投递", "rejected" => "已拒绝", "pending" => "待处理", "desktop-open" => "已打开", "desktop-exited" => "已关闭",
        "transferring" => "传输中", "interrupted" => "已中断", "timeout" => "已超时", "acknowledged" => "中断已核实", _ => "待核实"
    };
    private async Task<Reply> SendAsync(Command c)
    {
        RequireConnected();
        if (c.Operation != Guid.Empty) _unconfirmed = c.Operation;
        var reply = await _client.SendAsync(c, View.Position.Epoch, _closed.Token);
        if (reply.Error is { } failure)
        {
            if (!failure.MayHaveApplied) _unconfirmed = null;
            await RefreshAsync();
            throw new InvalidOperationException(failure.Message + " " + failure.Action);
        }
        _acceptedAwaitingRefresh = _unconfirmed.HasValue;
        _message.Text = "后台已接收操作。";
        await RefreshAsync();
        _acceptedAwaitingRefresh = false;
        _unconfirmed = null;
        return reply;
    }
    private async Task ResolveAsync()
    {
        await RefreshAsync();
        if (View.Unresolved is not Guid op) { _message.Text = "没有待核实的中断记录。"; return; }
        var epoch = View.Position.Epoch;
        var record = await _client.SendAsync(new("operation", op), epoch, _closed.Token);
        if (record.Error?.Code != "uncertain") throw new InvalidOperationException("记录已改变，请刷新。");
        if (record.Error.Stage == "process-observation") throw new InvalidOperationException(record.Error.Message);
        bool input = record.Error.Stage == "input-recovery";
        string instructions;
        if (input)
        {
            instructions = "键鼠输入可能已经生效，请勿重发。\n" +
                "请先断开原工作区画面，再核实远端所有按键和鼠标按钮均已释放，并检查这次输入的实际效果。\n" +
                "如无法确认，请取消并保留维护状态。确认后原结果仍记为未知，需手动结束维护。";
        }
        else
        {
            var remote = record.Run?.Channels?.Where(c => c.State == "uncertain" && c.Channel.Length != 0).ToArray() ?? [];
            var evidence = remote.Length == 0 ? "" : "请到以下通道核对原脚本。代理重新在线不能确认上一条命令已经结束。\n" +
                string.Join("\n", remote.Select(c => $"{ChannelName(c.Channel)} · 命令 {c.CommandId ?? "未记录"} · {c.Reason ?? "结果未知"}")) + "\n";
            instructions = $"批次 {record.Run?.Batch ?? "未记录"}\n{evidence}请先确认原进程已退出并检查保存的数据。原结果仍记为未知，不会重新启动。核实后需手动结束维护。";
        }
        var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = input ? "核实远端键鼠输入" : "确认已核实工作区和原进程",
            Content = new ScrollViewer { MaxHeight = 380, Content = new TextBlock { TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                Text = $"操作 {op}\n{instructions}" } },
            PrimaryButtonText = input ? "已核实键鼠释放和输入效果" : "已核实且原进程已退出",
            CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        if (_closed.IsCancellationRequested || !_connected || View.Position.Epoch != epoch || View.Unresolved != op)
            throw new InvalidOperationException("后台或待核实记录已改变，请重新核对。");
        var response = await _client.SendAsync(new("acknowledge-interruption", op, Target: record.Run?.Batch, Enabled: true), epoch, _closed.Token);
        if (response.Error is { } error) throw new InvalidOperationException(input ? error.Message + " " + error.Action : error.Message);
        if (_unconfirmed == op) { _unconfirmed = null; _acceptedAwaitingRefresh = false; }
        await RefreshAsync();
        _message.Text = input ? "已记录键鼠核实结果，原输入结果仍未知。请勿重发，核对后手动结束维护。" : "已保留中断记录。请核对日历后结束维护。";
    }
    private async Task QueryAsync()
    {
        if (_unconfirmed is not Guid op) { _message.Text = "没有等待确认的操作。"; return; }
        var reply = await _client.SendAsync(new("operation", op), ct: _closed.Token);
        if (reply.Error is { } error)
        {
            await RefreshAsync();
            if (error.Code is "rejected" or "interrupted") { _unconfirmed = null; _acceptedAwaitingRefresh = false; }
            _message.Text = error.Message + " " + error.Action;
            return;
        }
        _acceptedAwaitingRefresh = true;
        await RefreshAsync();
        _acceptedAwaitingRefresh = false;
        _unconfirmed = null;
        _message.Text = $"已找到原操作 {op}。" + (reply.Run == null ? "" : Label(reply.Run.State)) +
            (_dirty ? "已保留草稿，请与最新结果核对后再编辑。" : "");
    }
    private async Task LaunchAsync()
    {
        var file = Path.Combine(_server, "Yomori.Host.exe");
        if (!File.Exists(file)) throw new InvalidOperationException("缺少配套后端，请使用完整试用包。");
        var start = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = _server,
            ArgumentList = { "--workspace", _id.ToString("N") } };
        start.ArgumentList.Add("--tray");
        if (_allow.IsOn) start.ArgumentList.Add("--allow-local");
        if (_agent.IsOn) start.ArgumentList.Add("--allow-agent");
        if (_agent.IsOn && _agentReplay.IsOn) start.ArgumentList.Add("--allow-agent-replay");
        if (_agent.IsOn && _shots.IsOn) start.ArgumentList.Add("--allow-shots");
        if (_agent.IsOn && _repairAccess.IsOn) start.ArgumentList.Add("--allow-agent-repair");
        if (_agent.IsOn && _finishAccess.IsOn) start.ArgumentList.Add("--allow-session-finish");
        if (_allow.IsOn && _replayAccess.IsOn) start.ArgumentList.Add("--allow-replay");
        if (_agent.IsOn && _graphics.IsOn && _autoConnectAccess.IsOn) start.ArgumentList.Add("--allow-auto-connect");
        if (_graphics.IsOn) start.ArgumentList.Add("--allow-graphics");
        if (_manualAccess.IsOn && !_graphics.IsOn) throw new InvalidOperationException("请先允许图形宿主，或关闭手动输入授权。");
        if (_manualAccess.IsOn) start.ArgumentList.Add("--allow-input");
        if (_desktop.IsOn) start.ArgumentList.Add("--allow-desktop");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动后端。");
        _agentReplay.IsOn = _replayAccess.IsOn = _repairAccess.IsOn = _finishAccess.IsOn = _autoConnectAccess.IsOn = false;
        _allow.IsOn = _agent.IsOn = _graphics.IsOn = _desktop.IsOn = false;
        await RefreshAsync();
        _message.Text = View.Profile?.Policy?.HostPid == process.Id ? "已接入独立后端。" :
            "已接入原有后台。启动选项未应用，请在隐私与诊断中核对当前权限。";
    }
    private async Task SaveTaskAsync(bool edit)
    {
        string? id = edit ? SelectedTask?.Id ?? throw new InvalidOperationException("请先选择任务。") : null;
        if (edit && _taskRevision.HasValue && id != _draftTask) throw new InvalidOperationException("原任务已改变，请先放弃草稿再重新选择。");
        var revision = _taskRevision ?? View.Revision;
        var draft = _manual;
        if (draft != null && (edit || draft.Epoch != View.Position.Epoch || draft.Version != View.Profile?.Version ||
            draft.Scope != _scope || draft.Slot != EditingSlot?.Id || draft.Channel != TargetChannel || revision != View.Revision))
            throw new InvalidOperationException("草稿目标已改变或操作不匹配，请核对后放弃草稿并重新添加。");
        var reply = await SendAsync(draft == null
            ? new Command("save-task", Guid.NewGuid(), revision, id, _name.Text, _scripts.SelectedItem as string)
            : new Command("create-entry", Guid.NewGuid(), revision, draft.Slot, _name.Text, _scripts.SelectedItem as string,
                Channel: draft.Channel, Scope: draft.Scope, Version: draft.Version, Enabled: true));
        if (_slotRevision == revision) _slotRevision = reply.Revision;
        ClearDrafts(task: true, slot: false);
        if (!_slotRevision.HasValue) _tasks.SelectedIndex = Array.FindIndex(View.Tasks, t => t.Id == reply.ObjectId);
        LoadTaskFields();
        if (draft != null) _entries.SelectedIndex = Array.FindIndex(_items, e => e.Id == reply.ObjectId && e.Channel == draft.Channel);
        _message.Text = draft != null ? $"已保存并追加到{ChannelName(draft.Channel)}。" : edit ? "已保存所选任务。" : "已添加任务。";
    }
    private async Task CopyTaskAsync()
    {
        RequireClean();
        var task = SelectedTask ?? throw new InvalidOperationException("请先选择任务。");
        var reply = await SendAsync(new("copy-task", Guid.NewGuid(), View.Revision, task.Id));
        _tasks.SelectedIndex = Array.FindIndex(View.Tasks, t => t.Id == reply.ObjectId);
        _message.Text = "已复制到任务库，未添加到任何时段。副本的启动参数需单独授权。";
    }
    private async Task AddSlotAsync()
    {
        var task = SelectedTask ?? throw new InvalidOperationException("请先选择任务。");
        var channel = TargetChannel;
        var revision = _slotRevision ?? View.Revision;
        var reply = await SendAsync(new("save-slot", Guid.NewGuid(), revision, Name: task.Id,
            Time: string.IsNullOrWhiteSpace(_time.Text) ? null : _time.Text.Trim(), Channel: channel, Scope: _scope));
        if (_taskRevision == revision) _taskRevision = reply.Revision;
        ClearDrafts(task: false, slot: true);
        _ruleSlots.SelectedIndex = Array.FindIndex(_editing, s => s.Id == reply.ObjectId);
        int today = Array.FindIndex(View.Today, s => s.Id == reply.ObjectId);
        if (today >= 0) _slots.SelectedIndex = today;
    }
    private async Task OpenDesktopAsync()
    {
        var target = View.Desktop ?? throw new InvalidOperationException("请在启动后端时授权系统远程桌面。");
        if (target.Pid != null) throw new InvalidOperationException("已有系统客户端，请在系统窗口操作。");
        var epoch = View.Position.Epoch;
        var revision = View.Revision;
        var prompt = await _client.SendAsync(new("desktop-prompt", Revision: revision), epoch, _closed.Token);
        if (prompt.Error is { } error) throw new InvalidOperationException(error.Message + " " + error.Action);
        if (!Guid.TryParseExact(prompt.ObjectId, "N", out var operation) || operation == Guid.Empty)
            throw new InvalidOperationException("未收到远程桌面确认编号，请重新接入。");
        var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = "打开系统远程桌面？",
            Content = $"{target.Host}:{target.Port}  ·  {target.User}  ·  {target.Width} × {target.Height}\n请在 60 秒内确认，并在系统客户端核对身份。此操作可能切换现有会话。",
            PrimaryButtonText = "打开", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        if (!await ConfirmConnectionAsync(dialog, operation, epoch)) return;
        await SendAsync(new("open-desktop", operation, revision, Enabled: true));
    }
    private async Task<bool> ConfirmConnectionAsync(ContentDialog dialog, Guid operation, Guid epoch)
    {
        var expiry = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        bool expired = false;
        expiry.Tick += (_, _) => { expired = true; expiry.Stop(); dialog.Hide(); };
        ContentDialogResult decision;
        expiry.Start();
        try { decision = await dialog.ShowAsync(); }
        finally { expiry.Stop(); }
        if (expired || decision != ContentDialogResult.Primary)
        {
            await _client.SendAsync(new("dismiss-desktop", Instance: operation), epoch, _closed.Token);
            if (expired) _message.Text = "确认已超时，未打开远程桌面。请重新核对目标。";
            return false;
        }
        if (View.Position.Epoch != epoch) throw new InvalidOperationException("后台已重启，请重新核对目标。");
        return true;
    }
    private Task PreviewAsync()
    {
        if (View.Desktop is not { Pid: int pid, Created: long created }) throw new InvalidOperationException("没有可预览的系统客户端。");
        if (_preview == null)
        {
            var window = new WorkspacePreviewWindow(new(pid, created));
            _preview = window;
            window.Closed += (_, _) => { if (ReferenceEquals(window, _preview)) _preview = null; };
        }
        _preview.Activate();
        return Task.CompletedTask;
    }
    private void RequireClean()
    {
        if (_dirty) throw new InvalidOperationException("请先保存或放弃草稿。");
    }
    private Task UndoAsync()
    {
        RequireClean();
        var op = View.LastEdit ?? throw new InvalidOperationException("暂无可撤销的编排。");
        return SendAsync(new("undo", Guid.NewGuid(), View.Revision, op.ToString("N")));
    }
    private async Task DeleteAsync(bool task)
    {
        RequireClean();
        var target = task ? SelectedTask?.Id : EditingSlot?.Id;
        if (target == null) throw new InvalidOperationException("请先选择要删除的对象。");
        var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = task ? "删除所选任务？" : "删除所选规则时段？",
            Content = (task ? _tasks : _ruleSlots).SelectedItem?.ToString(), PrimaryButtonText = "删除", CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            await SendAsync(new(task ? "delete-task" : "delete-slot", Guid.NewGuid(), View.Revision, target, Scope: task ? null : _scope));
    }
    private async Task ImportAsync()
    {
        RequireClean();
        var basis = View;
        var preview = (await ReadAsync(new("preview-import"), basis.Position.Epoch)).Preview!;
        if (basis.Profile == null || preview.Version != basis.Profile.Version)
            throw new InvalidOperationException("通道配置已改变，请刷新后重新预览。");
        var targets = string.Join(Environment.NewLine, preview.Channels.Select(id =>
        {
            var target = basis.Profile.Channels.SingleOrDefault(c => c.Id == id)
                ?? throw new InvalidOperationException("未找到导入通道，请刷新后核对。");
            return $"{target.Name}（{id}） · {target.Host} · {target.Account}" + (target.Enabled ? "" : " · 已停用");
        }));
        var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = "导入到空工作区？",
            Content = $"将导入 {preview.Tasks} 个任务和 {preview.Slots} 个时段。请核对程序和下列目标。不会导入认领记录或自动开启调度。\n{targets}\nSHA-256 {preview.Digest}",
            PrimaryButtonText = "确认导入", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            if (basis.Position.Epoch != View.Position.Epoch) throw new InvalidOperationException("后台已重启，请重新预览。");
            await SendAsync(new("import-calendar", Guid.NewGuid(), basis.Revision, preview.Digest, Enabled: true, Version: preview.Version));
        }
    }
    private async Task<(bool Ready, string Text)> CheckQueuesAsync(Snapshot basis, string slot, string? channel)
    {
        var result = await ReadAsync(new("preflight", Revision: basis.Revision, Target: slot, Channel: channel,
            Scope: basis.TodayKey, Version: basis.Profile?.Version), basis.Position.Epoch);
        if (result.Checks is not { Length: > 0 } rows) throw new InvalidOperationException("没有可检查的队列。");
        var lines = rows.Select(row =>
        {
            var name = basis.Profile?.Channels.FirstOrDefault(c => c.Id == row.Channel)?.Name ?? ChannelName(row.Channel);
            return $"{name} · " + (row.Problem ?? (row.AgentWaitSeconds > 0
                ? $"{row.Steps} 步，代理离线，启动后最多等待 {row.AgentWaitSeconds} 秒" : $"{row.Steps} 步，检查通过"));
        });
        return (rows.All(row => row.Problem == null), string.Join(Environment.NewLine, lines));
    }
    private async Task InspectAgentAsync()
    {
        var channel = TargetChannel;
        var basis = View;
        if (channel.Length == 0 || basis.Agents?.Any(a => a.Channel == channel) != true)
            throw new InvalidOperationException("请选择已启用独立监听的本机代理通道。");
        var result = await ReadAsync(new("inspect-agent", Revision: basis.Revision, Channel: channel, Version: basis.Profile?.Version, Enabled: true), basis.Position.Epoch);
        if (result.Inspection is not { } check || check.Channel != channel || View.Position.Epoch != basis.Position.Epoch ||
            TargetChannel != channel || View.Profile?.Version != basis.Profile?.Version)
            throw new InvalidOperationException("所选通道或配置已改变，请重新检查。");
        var status = check.Readiness == "ready" ? "当前代理可以接收任务" : "当前代理暂不可派发，请在通道页检查状态";
        var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = ChannelName(channel) + " · 代理检查",
            Content = $"{check.Payload}\n{check.Logon}\n{status}\n\n仅检查本机部署和此通道的登录任务，不会更改配置或启动代理。",
            CloseButtonText = "关闭" };
        if (check.Confirmation.HasValue) dialog.PrimaryButtonText = "查看修复方案";
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || check.Confirmation is not Guid token) return;
        var confirm = new ContentDialog { XamlRoot = Content.XamlRoot, Title = "修复本机工作区代理？",
            Content = $"{ChannelName(channel)} · {check.RepairTarget}\n\n将为这个账户在 Program Files 下创建独立代理副本和密钥，创建或更新工作区登录任务。下次登录此账户时将以最高可用权限运行。\n\n不会立即启动代理、结束进程或修改正式版任务。旧副本保留。确认在检查后 60 秒内有效。",
            PrimaryButtonText = "确认修复", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
        if (View.Position.Epoch != basis.Position.Epoch || TargetChannel != channel || View.Revision != basis.Revision ||
            View.Profile?.Version != basis.Profile?.Version) throw new InvalidOperationException("目标已改变，请重新检查。");
        await SendAsync(new("repair-agent", Guid.NewGuid(), basis.Revision, Channel: channel, Version: basis.Profile?.Version,
            Instance: token, Enabled: true));
        _message.Text = "工作区副本和登录任务已核验。下次登录目标账户后请检查代理在线状态。";
    }
    private async Task CheckSlotAsync()
    {
        RequireClean();
        var slot = View.Today.ElementAtOrDefault(_slots.SelectedIndex) ?? throw new InvalidOperationException("请先选择时段。");
        var check = await CheckQueuesAsync(View, slot.Id, null);
        var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = check.Ready ? "所选时段检查通过" : "以下队列需要处理",
            Content = new ScrollViewer { MaxHeight = 340, Content = Text(14, check.Text + Environment.NewLine +
                "仅检查已启用的队列，未启动任务或修改配置。启动时将重新检查。") }, CloseButtonText = "关闭" };
        await dialog.ShowAsync();
    }
    private async Task StartAsync()
    {
        RequireClean();
        var basis = View;
        var slot = basis.Today.ElementAtOrDefault(_slots.SelectedIndex) ?? throw new InvalidOperationException("请先选择时段。");
        var check = await CheckQueuesAsync(basis, slot.Id, null);
        if (!check.Ready) throw new InvalidOperationException(check.Text);
        await SendAsync(new("start", Guid.NewGuid(), basis.Revision, slot.Id, Scope: basis.TodayKey, Version: basis.Profile?.Version));
    }
    private Task StopAsync() => SendAsync(new("stop", Target: View.Active?.Batch ?? throw new InvalidOperationException("当前没有活动批次。")));
    private async Task ShowRunAsync(Guid epoch)
    {
        if (_findingBatch != null && _findingBatch != _selectedRun) await ReleaseFindingsAsync();
        if (_selectedRun == null) return;
        var response = await _client.SendAsync(new("activity", Target: _selectedRun), epoch, _closed.Token);
        if (response.Run is not { } run || run.Batch != _selectedRun)
        {
            _detailTitle.Text = "";
            _shownRun = null;
            _detail.Text = response.Error?.Message ?? "未找到通知对应的运行记录。";
            return;
        }
        var rows = response.Activity ?? [];
        var logs = (await ReadAsync(new("script-lines", Target: run.Batch), epoch)).Lines ?? [];
        _detailTitle.Text = $"批次详情 · {run.Batch}";
        _detail.Text = $"{run.Started.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {Label(run.State)} {run.Reason}" +
            string.Concat((run.Channels ?? []).Select(s => $"\n{ChannelName(s.Channel)} · {Label(s.State)} {s.Reason}")) +
            string.Concat(rows.Take(12).Select(r => $"\n{r.At.ToLocalTime():HH:mm:ss} · {ChannelName(r.Channel)} · {r.Name} · {Label(r.State)}")) +
            string.Concat(logs.Take(10).Select(r => $"\n{r.Time} · {r.Task} · {r.Text}"));
        if (_shownRun != _selectedRun) _detailTitle.StartBringIntoView();
        _shownRun = _selectedRun;
    }
    private async Task OpenNoticeAsync()
    {
        var selected = _noticeRows.ElementAtOrDefault(_noticePicker.SelectedIndex);
        if (selected?.Batch is not string batch) throw new InvalidOperationException("请先选择有关联批次的通知。");
        _selectedRun = batch;
        _runs.SelectedIndex = Array.IndexOf(_runIds, batch);
        await ShowRunAsync(View.Position.Epoch);
        if (_shownRun == batch && !selected.Read)
        {
            await SendAsync(new("read-notice", Guid.NewGuid(), Target: selected.Id));
            if (_noticeRows.Any(n => n.Id == selected.Id && n.Read)) _message.Text = "已将所选通知标记为已读。";
        }
    }
    private async Task ReadNoticeAsync()
    {
        var notice = (await ReadAsync(new("notices"), View.Position.Epoch)).Notices!.LastOrDefault(n => !n.Read);
        if (notice == null) return;
        _selectedRun = notice.Batch;
        _runs.SelectedIndex = Array.IndexOf(_runIds, notice.Batch);
        await SendAsync(new("read-notice", Guid.NewGuid(), Target: notice.Id));
    }
    private void ClearDrafts(bool task, bool slot)
    {
        _rendering = true;
        try
        {
            if (task && _manual != null)
            {
                _manual = null;
                _channel.IsEnabled = _ruleSlots.IsEnabled = true;
                RenderEntries();
            }
            if (task) { _draftTask = null; _taskRevision = null; _tasks.IsEnabled = true; LoadTaskFields(); }
            if (slot) { _time.Text = ""; _slotRevision = null; }
        }
        finally { _rendering = false; }
    }
    private Task DiscardAsync()
    {
        ClearDrafts(true, true);
        return Task.CompletedTask;
    }
    private async Task<bool> ConfirmAsync()
    {
        if (!_dirty && !_unconfirmed.HasValue && _channelPage?.EditingChannel != true) return true;
        var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = "仍有未保存的草稿或未确认的操作",
            Content = "退出会丢弃当前草稿。已受理的任务仍由后台管理。", PrimaryButtonText = "继续退出", CloseButtonText = "取消" };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }
    private async Task CloseAsync()
    {
        if (!await ConfirmAsync()) return;
        _allowClose = true;
        Close();
    }
    private async Task ShutdownAsync()
    {
        if (!await ConfirmAsync()) return;
        var epoch = View.Position.Epoch;
        if (View.Surfaces is { Length: > 0 } && !await ConfirmGraphicsAsync("退出并断开工作区的图形连接？",
            "这会关闭所有工作区图形进程。选择仅退出界面可以保留连接。")) return;
        await SendAsync(new("prepare-shutdown"));
        var reply = await _client.SendAsync(new("shutdown"), epoch, _closed.Token);
        if (reply.Error != null) throw new InvalidOperationException(reply.Error.Message);
        _allowClose = true;
        Close();
    }
}
