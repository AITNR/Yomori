using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Contracts;

namespace Yomori;

internal sealed partial class WorkspaceWindow
{
    private readonly ToggleSwitch _stepEnabled = new() { Header = "在所选时段执行这一步" };
    private readonly TextBlock _panelLines = Text(14);
    private readonly TextBlock _steps = Text(14);
    private readonly TextBlock _totals = Text(14);
    private readonly ComboBox _children = new() { Header = "子任务", Width = 330 };
    private ChildInfo[] _childRows = [];
    private string EntryName(string id, int seconds, bool before) => id.Length == 0 ? $"{(before ? "连接前" : "")}等待 {seconds} 秒" : TaskName(id);
    private ChildInfo SelectedChild => _childRows.ElementAtOrDefault(_children.SelectedIndex)
        ?? throw new InvalidOperationException("请选择子任务。");
    private void AddStepControls()
    {
        var panel = new StackPanel { Spacing = 10 };
        _online.Children.Add(new Expander { Header = "等待、超时和脚本子任务", Content = panel,
            HorizontalAlignment = HorizontalAlignment.Stretch });
        panel.Children.Add(Row(ButtonFor("设置脚本日志", EditLogAsync), ButtonFor("主任务参数", () => ArgumentsAsync(false)),
            ButtonFor("子任务参数", () => ArgumentsAsync(true))));
        panel.Children.Add(Row(ButtonFor("向目标通道追加等待", () => DurationAsync(true)),
            ButtonFor("修改已有等待", () => DurationAsync(true, true)), ButtonFor("设置所选任务超时", () => DurationAsync(false))));
        panel.Children.Add(Row(ButtonFor("设置脚本等待方式", WaitModeAsync), ButtonFor("设置通道路径", TaskPathsAsync), ButtonFor("通道静止提醒", PictureTaskAsync), ButtonFor("授权静止强停", StallTaskAsync)));
        panel.Children.Add(Row(ButtonFor("退出清理", GameCleanupAsync), ButtonFor("移除旧版看门狗", RemoveWatchdogAsync)));
        panel.Children.Add(Text(13, "脚本子任务从父任务启动时计时。同一秒到期时按列表顺序执行，父任务结束后取消尚未完成的子任务。"));
        panel.Children.Add(Row(_children, ButtonFor("添加", () => ChildDialogAsync(false)), ButtonFor("编辑", () => ChildDialogAsync(true))));
        panel.Children.Add(Row(ButtonFor("添加回放", () => ReplayDialogAsync(null)), ButtonFor("核对回放授权", ReplayGrantAsync)));
        panel.Children.Add(Row(ButtonFor("子任务上移", () => ChangeChildAsync(-1)), ButtonFor("子任务下移", () => ChangeChildAsync(1)),
            ButtonFor("移除子任务", () => ChangeChildAsync(null))));
        _tasks.SelectionChanged += (_, _) => { if (!_rendering) { LoadTaskFields(); RenderChildren(); } };
    }
    private void RenderChildren()
    {
        var old = _childRows.ElementAtOrDefault(_children.SelectedIndex)?.Id;
        _childRows = SelectedTask?.Children ?? [];
        _children.ItemsSource = _childRows.Select(c => $"{c.DelaySeconds} 秒 · {c.Name}{(c.Enabled ? "" : "（停用）")}").ToArray();
        _children.SelectedIndex = Array.FindIndex(_childRows, c => c.Id == old);
    }
    private async Task ArgumentsAsync(bool child)
    {
        RequireClean();
        var task = SelectedTask ?? throw new InvalidOperationException("请先选择任务。");
        string? sub = child ? SelectedChild.Id : null;
        var channel = TargetChannel;
        var request = new Command("read-arguments", Revision: View.Revision, Target: task.Id, Child: sub, Channel: channel);
        var args = (await ReadAsync(request, View.Position.Epoch)).Arguments ?? throw new InvalidOperationException("未取得启动参数。");
        var field = new TextBox { Header = "启动参数（留空清除）", MaxLength = 2048, Text = args.Text, TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap };
        var form = new StackPanel { Spacing = 10 };
        form.Children.Add(Text(14, $"{ChannelName(channel)} · {args.Program}"));
        form.Children.Add(field);
        form.Children.Add(Text(13, "参数保存在日历与撤销记录中，脚本和代理可能记录参数。请勿填写密码或令牌。保存后请再次打开核对并授权。修改任务或重启后台后需重新授权。"));
        var confirm = new ContentDialog { XamlRoot = Content.XamlRoot, Title = child ? SelectedChild.Name : task.Name, Content = form,
            PrimaryButtonText = "保存参数", CloseButtonText = "取消", SecondaryButtonText = args.Text.Length == 0 ? "" :
                args.Approved ? "撤销此通道授权" : "授权此通道本次使用", DefaultButton = ContentDialogButton.Close };
        var result = await confirm.ShowAsync();
        if (result == ContentDialogResult.Primary)
        {
            if (field.Text != args.Text) await SendAsync(request with { Method = "arguments", Operation = Guid.NewGuid(), Name = field.Text });
        }
        else if (result == ContentDialogResult.Secondary)
        {
            if (field.Text != args.Text) throw new InvalidOperationException("请先保存修改，再核对授权。");
            var reply = await SendSessionCommandAsync(request with { Method = "grant-arguments", Name = args.Text,
                Executable = args.Program, Enabled = !args.Approved }, View.Position.Epoch);
            _message.Text = reply.Arguments?.Approved == true ? "已授权本次使用此程序和参数。" : "已撤销参数授权。";
        }
    }
    private async Task TaskPathsAsync()
    {
        RequireClean();
        var task = SelectedTask ?? throw new InvalidOperationException("请先选择任务。");
        var channel = TargetChannel;
        var basis = View;
        var request = new Command("read-task-paths", Target: task.Id, Channel: channel,
            Revision: basis.Revision, Version: basis.Profile?.Version);
        var paths = (await ReadAsync(request, basis.Position.Epoch)).Paths ?? throw new InvalidOperationException("未取得通道路径。");
        var programs = new List<string> { "使用任务默认程序" };
        if (_scripts.ItemsSource is IEnumerable<string> scripts) programs.AddRange(scripts);
        if (paths.Program != null && !programs.Contains(paths.Program)) programs.Add(paths.Program);
        var program = new ComboBox { Header = "程序", ItemsSource = programs,
            SelectedIndex = paths.Program == null ? 0 : programs.IndexOf(paths.Program) };
        var log = new TextBox { Header = "日志相对路径（留空使用默认值）", Text = paths.Log ?? "", MaxLength = 120 };
        var panel = new StackPanel { Spacing = 8 };
        var endpoint = basis.Profile?.Channels.FirstOrDefault(c => c.Id == channel);
        panel.Children.Add(Text(13, endpoint == null ? "本机" : $"{endpoint.Name} · {endpoint.Host} · {endpoint.Account}"));
        panel.Children.Add(Text(13, "影响此通道中引用该任务的全部时段。日志路径仅在任务启用日志时生效。保存后请重新核对参数授权。"));
        if (paths.Changed) panel.Children.Add(Text(13, "原目标已改变或旧设置无法使用。保存会替换此通道的原路径设置。"));
        panel.Children.Add(program);
        panel.Children.Add(log);
        var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = task.Name + " · 通道路径", Content = panel,
            PrimaryButtonText = "确认保存", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        if (View.Position.Epoch != basis.Position.Epoch || TargetChannel != channel || program.SelectedIndex < 0)
            throw new InvalidOperationException("通道或后台已改变，请重新核对。");
        await SendAsync(request with { Method = "task-paths", Operation = Guid.NewGuid(), Enabled = true,
            Executable = program.SelectedIndex == 0 ? null : programs[program.SelectedIndex], Name = log.Text.Trim() });
    }
    private async Task RemoveWatchdogAsync()
    {
        RequireClean();
        var task = SelectedTask ?? throw new InvalidOperationException("请先选择任务。");
        var revision = View.Revision;
        if (!task.LegacyWatchdog) throw new InvalidOperationException("此任务没有开启旧版看门狗。");
        var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = task.Name,
            Content = "工作区不支持旧版看门狗。移除后，所有引用该任务的时段都将不再要求此监控。超时和画面静止设置保持原样。",
            PrimaryButtonText = "确认移除", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            await SendAsync(new("remove-watchdog", Guid.NewGuid(), revision, task.Id, "confirm-remove", Enabled: false));
    }
    private async Task StallTaskAsync()
    {
        RequireClean();
        var task = SelectedTask ?? throw new InvalidOperationException("请先选择脚本。");
        var basis = View;
        var channel = TargetChannel;
        var agent = basis.Agents?.FirstOrDefault(item => item.Channel == channel);
        var surface = basis.Surfaces?.FirstOrDefault(s => s.Channel == channel && s.Mode == "embedded" && s.PictureFresh);
        if (channel == "" || agent?.CleanupGeneration == null || agent.CleanupTarget == null || agent.Readiness != "ready" ||
            surface == null || surface.Observation == Guid.Empty || task.WaitMode != "direct_process")
            throw new InvalidOperationException("请选择等待退出的脚本，连接独立会话工作区代理和 FreeRDP AVC444，打开后台监测并等待新样本。");
        var paths = (await ReadAsync(new Command("read-task-paths", Target: task.Id, Channel: channel,
            Revision: basis.Revision, Version: basis.Profile?.Version), basis.Position.Epoch)).Paths;
        if (paths == null || paths.Changed) throw new InvalidOperationException("请先核对当前通道脚本路径。");
        var seconds = new TextBox { Header = "连续静止秒数（60 至 3600）", Text = (task.PictureSeconds ?? 60).ToString() };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(Text(14, $"{ChannelName(channel)} · {agent.CleanupTarget} · {paths.Program ?? task.Executable}"));
        panel.Children.Add(seconds);
        panel.Children.Add(Text(13, "正常菜单静止也可能误触发。达到阈值并核实任务后，代理将停止本项脚本进程树并记为失败，未保存的数据可能丢失。结果不明时不会自动重发。此设置影响使用该任务的所有通道，每个通道需单独授权。重连或关闭监测后需重新授权。可在通道静止提醒中移除强停。"));
        var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = task.Name, Content = panel,
            PrimaryButtonText = "保存并授权强停", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        if (!int.TryParse(seconds.Text, out var value) || value is < 60 or > 3600 || View.Position.Epoch != basis.Position.Epoch || TargetChannel != channel)
            throw new InvalidOperationException("请重新核对通道及静止秒数。");
        await SendAsync(new("task-stall", Guid.NewGuid(), basis.Revision, task.Id, "confirm-task-stall", Channel: channel,
            Enabled: true, Seconds: value, Version: basis.Profile?.Version, CleanupGeneration: agent.CleanupGeneration,
            Instance: surface.Instance, Binding: surface.Observation));
    }
    private async Task PictureTaskAsync()
    {
        RequireClean();
        var task = SelectedTask ?? throw new InvalidOperationException("请先选择任务。");
        var revision = View.Revision;
        var enabled = new ToggleSwitch { Header = "该任务在通道运行时提醒", IsOn = task.PictureEnabled };
        var value = new TextBox { Header = "连续静止秒数（60 至 3600）", Text = (task.PictureSeconds ?? 60).ToString(), IsEnabled = enabled.IsOn };
        enabled.Toggled += (_, _) => value.IsEnabled = enabled.IsOn;
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(enabled);
        content.Children.Add(Text(13, "仅提醒一次，不停止脚本。通道启动前须先连接 FreeRDP AVC444 并打开后台画面静止提醒。本机队列和启动后立即继续的任务不计时。"));
        content.Children.Add(value);
        if (task.PictureForceStop)
            content.Children.Add(Text(13, "此任务保存了自动强停选项。确认保存将移除强停设置，取消会保留原设置。"));
        var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = task.Name, Content = content,
            PrimaryButtonText = task.PictureForceStop ? "移除强停并保存" : "保存", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        int seconds = 0;
        if (enabled.IsOn && (!int.TryParse(value.Text, out seconds) || seconds is < 60 or > 3600))
            throw new InvalidOperationException("请输入 60 至 3600 的整数秒数。");
        if (!task.PictureForceStop && enabled.IsOn == task.PictureEnabled && (!enabled.IsOn || seconds == (task.PictureSeconds ?? 60))) return;
        await SendAsync(new("task-picture", Guid.NewGuid(), revision, task.Id, task.PictureForceStop ? "replace-force-stop" : null,
            Enabled: enabled.IsOn, Seconds: enabled.IsOn ? seconds : null));
    }
    private async Task GameCleanupAsync()
    {
        RequireClean();
        var task = SelectedTask ?? throw new InvalidOperationException("请先选择脚本。");
        var basis = View;
        var channel = TargetChannel;
        var agent = basis.Agents?.FirstOrDefault(item => item.Channel == channel);
        if (task.WaitMode != "direct_process" || (channel == "" && !basis.CanRunLocal))
            throw new InvalidOperationException("请选择已授权的执行环境，并设置为等待脚本退出。");
        if (channel != "" && (agent?.CleanupGeneration == null || agent.CleanupTarget == null || agent.Readiness != "ready"))
            throw new InvalidOperationException("请连接独立会话的 Rust 3.2.36 或更高版本工作区代理，再核对清理目标。");
        var request = new Command("read-task-paths", Target: task.Id, Channel: channel, Revision: basis.Revision, Version: basis.Profile?.Version);
        var paths = (await ReadAsync(request, basis.Position.Epoch)).Paths;
        if (paths == null || paths.Changed) throw new InvalidOperationException("请先核对当前通道脚本路径。");
        var script = paths.Program ?? task.Executable;
        var choices = (_scripts.ItemsSource as IEnumerable<string> ?? Array.Empty<string>())
            .Where(s => System.IO.Path.GetFileName(s) == s && !string.Equals(s, script, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (choices.Length == 0) throw new InvalidOperationException("未找到其他工作区程序。请核对 scripts 目录并重启后台。");
        var game = new ComboBox { Header = "脚本退出后要结束的程序", ItemsSource = choices, SelectedIndex = -1 };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(Text(14, $"{ChannelName(channel)} · {agent?.CleanupTarget ?? "本机"} · {script}"));
        panel.Children.Add(game);
        panel.Children.Add(Text(13, "确认会替换任务的游戏进程设置。脚本退出后，后台强制结束本次脚本进程树中路径匹配的程序，未保存的数据会丢失。每个通道需单独授权。编辑任务、重启后台或重连代理后需重新授权。保存后请重新核对参数和回放授权。"));
        var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = task.Name, Content = panel,
            PrimaryButtonText = "保存并授权", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close, IsPrimaryButtonEnabled = false };
        game.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = game.SelectedItem is string;
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        if (View.Position.Epoch != basis.Position.Epoch || TargetChannel != channel || game.SelectedItem is not string executable)
            throw new InvalidOperationException("后台或通道已改变，请重新核对。");
        await SendAsync(new("task-game", Guid.NewGuid(), basis.Revision, task.Id, "confirm-owned-game", Channel: channel,
            Executable: executable, Enabled: true, Version: basis.Profile?.Version, CleanupGeneration: agent?.CleanupGeneration));
    }
    private async Task WaitModeAsync()
    {
        RequireClean();
        var task = SelectedTask ?? throw new InvalidOperationException("请先选择任务。");
        if (task.WaitMode is not ("direct_process" or "fire_and_continue" or "process_name" or "window_title" or "cmdline_keyword"))
            throw new InvalidOperationException("此任务使用目标监控，请在原任务编辑器中调整。");
        var revision = View.Revision;
        bool convert = task.LegacyOk || task.LegacyProcesses > 0 || task.LegacyWindows > 0;
        var detach = new ToggleSwitch { Header = "确认启动后立即继续", IsOn = !convert && task.WaitMode == "fire_and_continue", IsEnabled = !convert };
        var content = new StackPanel { Spacing = 8 };
        if (convert)
            content.Children.Add(Text(13, $"旧版监控包含 {task.LegacyWindows} 个窗口关键词、{task.LegacyProcesses} 个进程关键词{(task.LegacyOk ? "和 OK 脚本窗口规则" : "")}。请选择新的等待目标。转换前不会启动。"));
        else content.Children.Add(detach);
        var programs = new List<string> { "不额外监控" };
        if (_scripts.ItemsSource is IEnumerable<string> scripts)
            programs.AddRange(scripts.Where(s => System.IO.Path.GetFileName(s) == s));
        if (task.MonitorProgram != null && !programs.Contains(task.MonitorProgram)) programs.Add(task.MonitorProgram);
        var monitor = new ComboBox { Header = "工作区目标进程", ItemsSource = programs, IsEnabled = !detach.IsOn,
            SelectedIndex = task.MonitorProgram == null ? 0 : programs.IndexOf(task.MonitorProgram) };
        var filter = new ComboBox { Header = "等待目标", ItemsSource = new[] { "程序退出或目标进程", "本脚本窗口标题", "本脚本启动命令" },
            SelectedIndex = task.WaitMode switch { "window_title" => 1, "cmdline_keyword" => 2, _ => 0 } };
        var keyword = new TextBox { Header = "关键词（忽略大小写）", MaxLength = 100, Text = task.MonitorKeyword ?? "" };
        void UpdateFilter()
        {
            filter.IsEnabled = !detach.IsOn;
            monitor.Visibility = !detach.IsOn && filter.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
            keyword.Visibility = !detach.IsOn && filter.SelectedIndex > 0 ? Visibility.Visible : Visibility.Collapsed;
            monitor.IsEnabled = !detach.IsOn;
        }
        detach.Toggled += (_, _) => UpdateFilter();
        filter.SelectionChanged += (_, _) => UpdateFilter();
        UpdateFilter();
        content.Children.Add(filter);
        content.Children.Add(monitor);
        content.Children.Add(keyword);
        content.Children.Add(Text(13, "关键词只检查本次启动的脚本。命令匹配程序路径或授权参数，标题匹配可见窗口。关键词会保存在工作区，请勿填写密码。"));
        content.Children.Add(Text(13, "关键词支持本机和 Rust 3.2.32 以上的通道代理，目标进程支持本机和 Rust 3.2.33 以上的通道代理。请先停用子任务。目标须先出现再连续消失 15 秒，启动程序也须退出。"));
        content.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap,
            Text = "开启后只确认启动，不等待执行结果。脚本可能与后续任务同时运行，之后停止队列不会结束该脚本。请先停用子任务。关闭后等待脚本退出。" });
        var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = task.Name, Content = new ScrollViewer { Content = content, MaxHeight = 420 },
            PrimaryButtonText = "确认保存", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || monitor.SelectedIndex < 0) return;
        var program = detach.IsOn || monitor.SelectedIndex == 0 ? null : programs[monitor.SelectedIndex];
        var mode = detach.IsOn ? "fire_and_continue" : filter.SelectedIndex switch
        {
            1 => "window_title", 2 => "cmdline_keyword", _ => program != null ? "process_name" : "direct_process"
        };
        if (mode is "window_title" or "cmdline_keyword") program = keyword.Text.Trim();
        if (convert)
        {
            bool preserve = mode == "direct_process" && task.CloseGameOnScriptExit;
            var description = mode switch
            {
                "process_name" => $"等待工作区程序 {program}",
                "window_title" => $"仅检查本次脚本的窗口标题，关键词为 {program}",
                "cmdline_keyword" => $"仅检查本次脚本的启动命令，关键词为 {program}",
                _ => preserve ? "仅等待本次脚本退出，移除原有退出清理并保留游戏" : "仅等待本次脚本进程退出"
            };
            var confirm = new ContentDialog { XamlRoot = Content.XamlRoot, Title = "替换旧版目标监控？",
                Content = $"{task.Name} 将改为{description}。此操作会清除旧窗口、进程关键词和 OK 规则，影响所有引用该任务的通道，可能改变结束时间。可以撤销。取消会保留全部原设置。",
                PrimaryButtonText = preserve ? "替换并保留游戏" : "确认替换监控", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
            if (await confirm.ShowAsync() == ContentDialogResult.Primary)
                await SendAsync(new(preserve ? "replace-monitor-keep" : "replace-monitor", Guid.NewGuid(), revision, task.Id, mode, Executable: program, Enabled: true));
            return;
        }
        if (mode == "direct_process" && task.CloseGameOnScriptExit)
        {
            var keep = new ContentDialog { XamlRoot = Content.XamlRoot, Title = "脚本退出后保留游戏？",
                Content = "该任务原本要求脚本退出后关闭游戏。若需关闭游戏，请取消并在「退出清理」核对目标。确认后，该任务在工作区的所有通道都会等待脚本退出并保留游戏。可撤销。取消将保留原设置。",
                PrimaryButtonText = "保留游戏并保存", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
            if (await keep.ShowAsync() == ContentDialogResult.Primary)
                await SendAsync(new("wait-keep-game", Guid.NewGuid(), revision, task.Id, mode, Enabled: true));
            return;
        }
        if (mode == task.WaitMode && program == (task.MonitorKeyword ?? task.MonitorProgram)) return;
        await SendAsync(new("wait-mode", Guid.NewGuid(), revision, task.Id, mode, Executable: program, Enabled: true));
    }
    private async Task DurationAsync(bool wait, bool edit = false)
    {
        RequireClean();
        var id = (wait ? EditingSlot?.Id : SelectedTask?.Id) ?? throw new InvalidOperationException("请选择时段或任务。");
        var entry = edit ? SelectedEntry : null;
        if (edit && entry?.Id != "") throw new InvalidOperationException("请先在队列中选择等待项。");
        var channel = entry?.Channel ?? (wait ? TargetChannel : null);
        var revision = View.Revision;
        var scope = wait ? _scope : null;
        var value = new TextBox { Header = wait ? "等待秒数（1 至 3600）" : "超时分钟数（0 为不限时，最多 10080）",
            Text = wait ? (entry?.Seconds ?? 30).ToString() : SelectedTask!.TimeoutMinutes.ToString() };
        var before = new ToggleSwitch { Header = "连接前等待", IsOn = entry?.Before == true };
        var timeout = new ComboBox { Header = "超时处理", ItemsSource = new[] { "结束脚本并继续", "保留脚本并继续", "结束脚本并停止本通道队列" },
            SelectedIndex = SelectedTask?.TimeoutAction switch { "skip_and_continue" => 1, "stop_all" => 2, _ => 0 } };
        var fields = new StackPanel { Spacing = 8 };
        fields.Children.Add(value);
        if (wait)
        {
            fields.Children.Add(before);
            fields.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap,
                Text = "开启后放在首个启用位置，后台等待结束再核对目标。已有代理须保持在线，不会自动建立连接。" });
        }
        else
        {
            fields.Children.Add(timeout);
            fields.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap,
                Text = "保留脚本会让它在队列之外继续运行，可能与下一任务同时运行。之后停止队列不会结束已跳过的脚本。" });
        }
        var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = entry != null ? $"{ChannelName(entry.Channel)} · 修改第 {entry.Index + 1} 步等待" : wait ? "追加等待" : "设置任务超时",
            Content = fields, PrimaryButtonText = "保存", CloseButtonText = "取消" };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        if (!int.TryParse(value.Text, out int number) || number < (wait ? 1 : 0) || number > (wait ? 3600 : 10080))
            throw new InvalidOperationException("请填写范围内的整数。");
        if (entry?.Seconds == number && entry.Before == before.IsOn) return;
        var policy = timeout.SelectedIndex switch { 1 => "skip_and_continue", 2 => "stop_all", _ => "kill_and_continue" };
        await SendAsync(new(edit ? "edit-wait" : wait ? "append-wait" : "timeout", Guid.NewGuid(), revision, id, wait ? entry?.Id : policy,
            FromChannel: entry?.Channel, Index: entry?.Index,
            Channel: channel, Scope: scope, Seconds: wait ? number : 60 * number,
            Enabled: wait ? before.IsOn : null, Destination: wait && !edit && before.IsOn ? 0 : null));
    }
    private async Task ReplayDialogAsync(ChildInfo? child)
    {
        RequireClean();
        var task = SelectedTask ?? throw new InvalidOperationException("请先选择父任务。");
        var basis = View;
        if (child != null && child.Locator is not ("annotated" or "template" or "uia"))
            throw new InvalidOperationException("此回放使用其他定位方式，请在原编辑器中调整。");
        var name = new TextBox { Header = "回放名称", MaxLength = 120, Text = child?.Name ?? "" };
        var profile = new TextBox { Header = "scripts 内的 JSON 文件名", MaxLength = 120, Text = child?.Executable ?? "" };
        var mode = new ComboBox { Header = "定位方式", ItemsSource = new[] { "窗口内标注坐标", "PNG 模板匹配", "UIA 左键控件（v1）" },
            SelectedIndex = child?.Locator switch { "template" => 1, "uia" => 2, _ => 0 } };
        var delay = new TextBox { Header = "父任务启动后的秒数", Text = (child?.DelaySeconds ?? 0).ToString() };
        var enabled = new ToggleSwitch { Header = "启用回放", IsOn = child?.Enabled ?? false };
        var form = new StackPanel { Spacing = 8 };
        form.Children.Add(name); form.Children.Add(profile); form.Children.Add(mode); form.Children.Add(delay); form.Children.Add(enabled);
        form.Children.Add(Text(13, "开启后需要另行核对授权，关闭后跳过。仅操作本次启动的父程序窗口。通道回放需独立代理 3.2.35 以上，且只能启用一个回放子任务。"));
        var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = task.Name + " · 回放",
            Content = new ScrollViewer { Content = form, MaxHeight = 420 }, PrimaryButtonText = "保存", CloseButtonText = "取消" };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        if (View.Position.Epoch != basis.Position.Epoch || !int.TryParse(delay.Text, out int seconds) || seconds is < 0 or > 3600)
            throw new InvalidOperationException("请重新核对任务及延时（0 至 3600 秒）。");
        await SendAsync(new("save-replay", Guid.NewGuid(), basis.Revision, task.Id, name.Text, profile.Text,
            Enabled: enabled.IsOn, Seconds: seconds, Child: child?.Id, Destination: mode.SelectedIndex));
    }
    private async Task ReplayGrantAsync()
    {
        RequireClean();
        var parent = SelectedTask ?? throw new InvalidOperationException("请先选择父任务。");
        var child = SelectedChild;
        if (child.Kind != "gui_click" || !child.Enabled)
            throw new InvalidOperationException("请选择队列及已启用的回放子任务。");
        var basis = View;
        var request = new Command("preview-replay", Revision: basis.Revision, Target: parent.Id, Child: child.Id, Channel: TargetChannel);
        var view = (await ReadAsync(request, basis.Position.Epoch)).Arguments ?? throw new InvalidOperationException("未取得回放预览。");
        if (view.Confirmation is not Guid token) throw new InvalidOperationException("回放确认已失效。");
        var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = parent.Name + " · " + child.Name,
            Content = $"{view.Program} · {(child.Locator == "uia" ? "UIA 左键控件" : child.Locator == "template" ? "模板" : "标注")} · 延时 {child.DelaySeconds} 秒\n{view.Text}\n\n回放会切换前台窗口。UIA 直接操作控件，找不到时停止。标注和模板会移动鼠标并点击。授权期间定时任务也可执行，关闭界面后仍有效。请先核对配置文件和目标。修改任务、重启后台或重连代理后需重新授权。",
            PrimaryButtonText = view.Approved ? "撤销授权" : "授权本次后台运行期间回放", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        await SendSessionCommandAsync(request with { Method = "grant-replay", Instance = token, Enabled = !view.Approved }, basis.Position.Epoch);
        _message.Text = view.Approved ? "已撤销此回放授权。" : "已授权所选队列的回放。";
    }
    private async Task ChildDialogAsync(bool edit)
    {
        RequireClean();
        var parent = SelectedTask ?? throw new InvalidOperationException("请先选择任务。");
        var child = edit ? SelectedChild : null;
        if (child?.Kind == "gui_click") { await ReplayDialogAsync(child); return; }
        var name = new TextBox { Header = "子任务名称", MaxLength = 120, Text = child?.Name ?? "" };
        var delay = new TextBox { Header = "父任务开始后的秒数（0 至 3600）", Text = (child?.DelaySeconds ?? 0).ToString() };
        var file = new ComboBox { Header = "工作区程序", ItemsSource = _scripts.ItemsSource, SelectedItem = child?.Executable };
        var enabled = new ToggleSwitch { Header = "启用子任务", IsOn = child?.Enabled ?? true };
        var form = new StackPanel { Spacing = 8 };
        form.Children.Add(name); form.Children.Add(file); form.Children.Add(delay); form.Children.Add(enabled);
        form.Children.Add(Text(13, "关闭后保留此项，运行父任务时跳过。"));
        var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = $"{parent.Name} · 子任务", Content = form,
            PrimaryButtonText = "保存", CloseButtonText = "取消" };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        if (!int.TryParse(delay.Text, out int seconds) || seconds is < 0 or > 3600 || file.SelectedItem is not string program)
            throw new InvalidOperationException("请核对延时并选择程序。");
        await SendAsync(new("save-child", Guid.NewGuid(), View.Revision, parent.Id, name.Text, program,
            Enabled: enabled.IsOn, Seconds: seconds, Child: child?.Id));
    }
    private Task ChangeChildAsync(int? move)
    {
        RequireClean();
        var child = SelectedChild;
        var destination = _children.SelectedIndex + move;
        if (destination < 0 || destination >= _childRows.Length) throw new InvalidOperationException("已在列表边界。");
        return SendAsync(new(move == null ? "delete-child" : "move-child", Guid.NewGuid(), View.Revision,
            SelectedTask!.Id, Child: child.Id, Destination: destination));
    }
    private async Task EditLogAsync()
    {
        RequireClean();
        var task = SelectedTask ?? throw new InvalidOperationException("请先选择任务。");
        var revision = View.Revision;
        var enabled = new ToggleSwitch { Header = "读取脚本日志", IsOn = task.Log != null };
        var filename = new TextBox { Header = "日志相对路径", Text = task.Log ?? "", PlaceholderText = "logs/example.log", MaxLength = 120 };
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(enabled);
        content.Children.Add(Text(13, "读取工作区 scripts 中已有的单个 .log 文件。原始归档保留在工作区。"));
        content.Children.Add(filename);
        var options = task.LogOptions;
        var encoding = new ComboBox { Header = "编码", ItemsSource = new[] { "自动识别", "UTF-8", "GBK" },
            SelectedIndex = options?.Encoding switch { "utf8" => 1, "gbk" => 2, _ => 0 } };
        var mode = new ComboBox { Header = "显示内容", ItemsSource = new[] { "面板", "节点", "原文" },
            SelectedIndex = options?.View switch { "node" => 1, "raw" => 2, _ => 0 } };
        var words = new TextBox { Header = "关键词（用逗号分隔）", MaxLength = 1024, Text = options?.Keywords ?? "" };
        var follow = new ToggleSwitch { Header = "只读新增内容", IsOn = options?.FollowTail ?? true };
        content.Children.Add(encoding);
        content.Children.Add(mode);
        content.Children.Add(words);
        content.Children.Add(follow);
        content.Children.Add(Text(13, "关闭后也会读取已有日志，可能显示上一次任务的内容。"));
        var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = task.Name, Content = content,
            PrimaryButtonText = "保存", CloseButtonText = "取消" };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            await SendAsync(new("task-log", Guid.NewGuid(), revision, task.Id, filename.Text.Trim(), Enabled: enabled.IsOn,
                LogOptions: new LogSettings(encoding.SelectedIndex switch { 1 => "utf8", 2 => "gbk", _ => "auto" },
                    mode.SelectedIndex switch { 1 => "node", 2 => "raw", _ => "panel" }, words.Text, follow.IsOn)));
    }
    private void RenderActivity(ChannelTotals[] totals, ActivityInfo[] rows)
    {
        _totals.Text = string.Join(Environment.NewLine, totals.Select(t =>
            $"{ChannelName(t.Channel)} · 完成 {t.Completed} · 异常 {t.Failed} · 停止 {t.Stopped} · 待核实 {t.Uncertain} · 累计 {t.DurationMs / 1000.0:F1} 秒"));
        _steps.Text = rows.Length == 0 ? "暂无步骤记录" : "最近批次的步骤" + Environment.NewLine +
            string.Join(Environment.NewLine, rows.Take(12).Select(r =>
                $"{r.At.ToLocalTime():HH:mm:ss}  {ChannelName(r.Channel)} · {r.Index}  {(r.Child != null ? "子任务 · " : "")}{r.Name}  {Label(r.State)}" +
                (r.DurationMs is long duration ? $" · {duration / 1000.0:F1} 秒" : "") + (r.ExitCode is int code ? $" · 退出码 {code}" : "")));
    }
}
