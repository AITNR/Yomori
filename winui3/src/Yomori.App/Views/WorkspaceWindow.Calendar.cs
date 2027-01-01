using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Contracts;
using RuleView = Yomori.Contracts.CalendarView;

namespace Yomori;

internal sealed partial class WorkspaceWindow
{
    private readonly ComboBox _basis = new() { Header = "规则类型", Width = 140 };
    private readonly TextBox _date = new() { Header = "指定日期", PlaceholderText = "yyyy-MM-dd", Width = 160, MaxLength = 10 };
    private readonly TextBlock _ruleState = Text(14);
    private readonly ComboBox _ruleSlots = new() { Header = "正在编辑的时段", Width = 350 };
    private readonly ComboBox _entries = new() { Header = "队列中的任务", Width = 350 };
    private readonly ComboBox _running = new() { Header = "正在运行的通道", Width = 260 };
    private readonly ToggleSwitch _queueEnabled = new() { Header = "选中任务所在的队列" };
    private string[] _channels = [], _runningChannels = [];
    private string _scope = "daily";
    private SlotInfo[] _editing = [];
    private sealed record Item(string Channel, int Index, string Id, bool Enabled, int Seconds, bool Active, bool Before);
    private Item[] _items = [];
    private SlotInfo? EditingSlot => _editing.ElementAtOrDefault(_ruleSlots.SelectedIndex);
    private int _draftIndex = -1;
    private Item? SelectedEntry => _entries.SelectedIndex == _draftIndex ? null :
        _items.ElementAtOrDefault(_entries.SelectedIndex - (_draftIndex >= 0 && _entries.SelectedIndex > _draftIndex ? 1 : 0));
    private string TargetChannel => _channels.ElementAtOrDefault(_channel.SelectedIndex)
        ?? throw new InvalidOperationException("请重新选择目标通道。");
    private static string ChannelName(string id) => id.Length == 0 ? "本机" : id;
    private string TaskName(string id) => View.Tasks.FirstOrDefault(t => t.Id == id)?.Name ??
        (View.Archived?.FirstOrDefault(t => t.Id == id) is { } task ? task.Name + "（已归档，跳过）" : id);
    private string SlotLabel(SlotInfo slot) => (slot.Time ?? "手动") + " · " + string.Join(" / ",
        (slot.Queues ?? []).Select(q => ChannelName(q.Channel) + (q.Enabled ? " " : "（禁用）") + string.Join("、", q.Tasks.Select((id, i) => EntryName(id, q.Waits?[i] ?? 0, q.BeforeConnect?[i] == true)))));

    private void AddRuleControls()
    {
        _basis.ItemsSource = new[] { "每日", "每周一", "每周二", "每周三", "每周四", "每周五", "每周六", "每周日", "指定日期" };
        _basis.SelectedIndex = 0;
        _date.IsEnabled = false;
        _basis.SelectionChanged += (_, _) => _date.IsEnabled = _basis.SelectedIndex == 8;
        _online.Children.Add(Row(_basis, _date, ButtonFor("载入规则", LoadRuleAsync)));
        _online.Children.Add(_ruleState);
        _online.Children.Add(Row(_ruleSlots, ButtonFor("设为休息日", () => OverrideAsync(true)),
            ButtonFor("恢复继承", () => OverrideAsync(false))));
        _ruleSlots.SelectionChanged += (_, _) => { if (!_rendering) RenderEntries(); };
        _online.Children.Add(Row(ButtonFor("修改时刻", RetimeSlotAsync), ButtonFor("时段上移", () => MoveSlotAsync(-1)),
            ButtonFor("时段下移", () => MoveSlotAsync(1)), ButtonFor("复制时段", CopySlotAsync)));
    }
    private Task MoveSlotAsync(int delta)
    {
        RequireClean();
        var slot = EditingSlot ?? throw new InvalidOperationException("请先选择时段。");
        int index = _ruleSlots.SelectedIndex + delta;
        if (index < 0 || index >= _editing.Length) throw new InvalidOperationException("已在时段列表边界。");
        return SendAsync(new("move-slot", Guid.NewGuid(), View.Revision, slot.Id, Scope: _scope, Destination: index));
    }
    private async Task RetimeSlotAsync()
    {
        RequireClean();
        var slot = EditingSlot ?? throw new InvalidOperationException("请先选择时段。");
        var time = new TextBox { Header = "新时刻（HH:mm，留空改为手动启动）", MaxLength = 5, Text = slot.Time ?? "" };
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(Text(14, _ruleState.Text));
        panel.Children.Add(Text(14, SlotLabel(slot)));
        panel.Children.Add(time);
        panel.Children.Add(Text(13, "所有通道一起改时，保留队列顺序。已过的时刻不会自动补跑。"));
        var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = "修改所选时段", Content = panel,
            PrimaryButtonText = "保存时刻", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        string? value = string.IsNullOrWhiteSpace(time.Text) ? null : time.Text.Trim();
        if (value != slot.Time)
            await SendAsync(new("retime-slot", Guid.NewGuid(), View.Revision, slot.Id, Time: value, Enabled: true, Scope: _scope));
    }
    private void AddQueueControls()
    {
        _online.Children.Add(Row(_entries, _queueEnabled, ButtonFor("通道收尾", QueueFinishAsync)));
        _online.Children.Add(_stepEnabled);
        _online.Children.Add(Text(13, "关闭后只跳过选中的这一步，其他时段引用的任务仍按原安排运行。"));
        _stepEnabled.Toggled += async (_, _) =>
        {
            if (_rendering) return;
            await GuardAsync(() => EditEntryAsync("toggle-entry"));
            RenderQueue();
        };
        _online.Children.Add(Text(13, "关闭后，该通道不参加所选时段。其他通道的任务不受影响。"));
        _online.Children.Add(Row(ButtonFor("上移", () => EditEntryAsync("move-entry", -1)),
            ButtonFor("下移", () => EditEntryAsync("move-entry", 1)),
            ButtonFor("移至目标通道末尾", () => EditEntryAsync("move-entry")),
            ButtonFor("拖放排序", ReorderAsync),
            ButtonFor("移除任务", () => EditEntryAsync("remove-entry"))));
        _online.Children.Add(Text(20, "今天的执行安排"));
        _online.Children.Add(Row(_running, ButtonFor("仅停脚本", StopScriptAsync), ButtonFor("停止所选通道", StopChannelAsync)));
        _entries.SelectionChanged += (_, _) => { if (!_rendering) RenderQueue(); };
        _queueEnabled.Toggled += async (_, _) =>
        {
            if (_rendering) return;
            await GuardAsync(() => EditEntryAsync("toggle-queue"));
            RenderQueue();
        };
    }
    private async Task<RuleView> ReadRuleAsync(Snapshot view, string scope)
    {
        var slots = new List<SlotInfo>();
        while (true)
        {
            var response = await ReadAsync(new("calendar-rule", Scope: scope, Offset: slots.Count), view.Position.Epoch);
            var rule = response.Calendar;
            if (rule == null || rule.Revision != view.Revision || rule.Scope != scope || (response.More && rule.Slots.Length == 0))
                throw new InvalidOperationException("规则已改变，请刷新后重试。");
            slots.AddRange(rule.Slots);
            if (!response.More) return rule with { Slots = slots.ToArray() };
        }
    }
    private static string ChosenScope(int index, string date) => index switch
    {
        0 => "daily", 8 => date.Trim(), >= 1 and <= 7 => $"week-{index - 1}",
        _ => throw new InvalidOperationException("请选择规则类型。")
    };
    private async Task CopySlotAsync()
    {
        RequireClean();
        var slot = EditingSlot ?? throw new InvalidOperationException("请先载入规则并选择时段。");
        var revision = View.Revision;
        var source = _scope;
        var basis = new ComboBox { Header = "复制到", ItemsSource = _basis.ItemsSource };
        basis.SelectedIndex = source == "daily" ? 0 : source.StartsWith("week-", StringComparison.Ordinal) ? source[5] - '0' + 1 : 8;
        var date = new TextBox { Header = "指定日期（yyyy-MM-dd）", MaxLength = 10,
            Text = basis.SelectedIndex == 8 ? source : View.TodayKey ?? "", IsEnabled = basis.SelectedIndex == 8 };
        basis.SelectionChanged += (_, _) => date.IsEnabled = basis.SelectedIndex == 8;
        var time = new TextBox { Header = "副本时刻（HH:mm，留空仅手动启动）", MaxLength = 5 };
        var form = new StackPanel { Spacing = 8 };
        form.Children.Add(Text(14, SlotLabel(slot)));
        form.Children.Add(basis); form.Children.Add(date); form.Children.Add(time);
        form.Children.Add(Text(13, "保留队列和任务引用。若目标沿用上级安排，复制后仅使用新时段。若目标是休息日，复制后将恢复安排。"));
        var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = "复制整个时段", Content = form,
            PrimaryButtonText = "确认复制", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var scope = ChosenScope(basis.SelectedIndex, date.Text);
        var reply = await SendAsync(new("copy-slot", Guid.NewGuid(), revision, slot.Id, scope,
            Time: string.IsNullOrWhiteSpace(time.Text) ? null : time.Text.Trim(), Enabled: true, Scope: source));
        var target = await ReadRuleAsync(View, scope);
        _basis.SelectedIndex = basis.SelectedIndex;
        if (basis.SelectedIndex == 8) _date.Text = date.Text;
        RenderRule(target);
        _ruleSlots.SelectedIndex = Array.FindIndex(_editing, s => s.Id == reply.ObjectId);
    }
    private async Task LoadRuleAsync()
    {
        RequireClean();
        var scope = ChosenScope(_basis.SelectedIndex, _date.Text);
        RenderRule(await ReadRuleAsync(View, scope));
    }
    private void RenderRule(RuleView rule)
    {
        var old = EditingSlot?.Id;
        var initial = _scope != rule.Scope || _editing.Length == 0;
        _scope = rule.Scope;
        string name = _scope == "daily" ? "每日" : _scope.StartsWith("week-", StringComparison.Ordinal)
            ? "每周" + "一二三四五六日"[_scope[5] - '0'] : _scope;
        _ruleState.Text = $"正在编辑 {name} · " + (!rule.Defined ? "沿用上层安排，添加时段将单独设置该规则" :
            rule.Slots.Length == 0 ? (_scope == "daily" ? "暂无时段" : "休息日") : $"{rule.Slots.Length} 个时段");
        _editing = rule.Slots;
        _ruleSlots.ItemsSource = _editing.Select(SlotLabel).ToArray();
        _ruleSlots.SelectedIndex = initial && _editing.Length > 0 ? 0 : Array.FindIndex(_editing, s => s.Id == old);
        RenderEntries();
    }
    private void RenderEntries()
    {
        var old = SelectedEntry;
        _items = (EditingSlot?.Queues ?? []).SelectMany(q => q.Tasks.Select((id, i) => new Item(q.Channel, i, id, q.Enabled,
            q.Waits?[i] ?? 0, q.EnabledEntries?[i] ?? true, q.BeforeConnect?[i] == true))).ToArray();
        var labels = _items.Select(e => $"{ChannelName(e.Channel)} · {e.Index + 1}. {EntryName(e.Id, e.Seconds, e.Before)}{(e.Active ? "" : "（已停用）")}").ToList();
        _draftIndex = -1;
        if (_manual is { } draft && draft.Scope == _scope && draft.Slot == EditingSlot?.Id)
        {
            int last = Array.FindLastIndex(_items, e => e.Channel == draft.Channel);
            _draftIndex = last < 0 ? labels.Count : last + 1;
            labels.Insert(_draftIndex, $"{ChannelName(draft.Channel)} · 未保存的新任务");
        }
        _entries.ItemsSource = labels;
        _entries.SelectedIndex = _draftIndex >= 0 ? _draftIndex : old == null && _items.Length > 0 ? 0 :
            Array.FindIndex(_items, e => e.Channel == old?.Channel && e.Id == old.Id && e.Index == old.Index);
        RenderQueue();
    }
    private void RenderQueue()
    {
        var prior = _rendering;
        _rendering = true;
        _stepEnabled.IsEnabled = SelectedEntry != null;
        _stepEnabled.IsOn = SelectedEntry?.Active == true;
        _queueEnabled.IsEnabled = SelectedEntry != null;
        _queueEnabled.IsOn = SelectedEntry?.Enabled == true;
        _rendering = prior;
    }
    private async Task OverrideAsync(bool rest)
    {
        RequireClean();
        if (_scope == "daily") throw new InvalidOperationException("请先载入每周或指定日期规则。");
        var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = rest ? "清空这条规则并设为休息日？" : "删除这条规则并恢复继承？",
            Content = _ruleState.Text, PrimaryButtonText = "确认", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            await SendAsync(new(rest ? "rest-day" : "reset-rule", Guid.NewGuid(), View.Revision, Enabled: true, Scope: _scope));
    }
    private async Task QueueFinishAsync()
    {
        RequireClean();
        var channel = SelectedEntry?.Channel;
        if (string.IsNullOrEmpty(channel)) throw new InvalidOperationException("请选择代理通道中的任务。");
        var slot = EditingSlot ?? throw new InvalidOperationException("请先选择时段。");
        var queue = slot.Queues?.SingleOrDefault(q => q.Channel == channel) ?? throw new InvalidOperationException("请先刷新队列。");
        var basis = View;
        var scope = _scope;
        var agent = basis.Agents?.FirstOrDefault(a => a.Channel == channel);
        string[] choices = ["keep", "disconnect", "logoff"];
        var mode = new ComboBox { Header = "队列结束后", ItemsSource = new[] { "保留连接", "断开，保留会话", "注销，结束会话及其程序" },
            SelectedIndex = Array.IndexOf(choices, queue.Finish) };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(Text(14, $"{slot.Time} · {channel} · {agent?.FinishTarget ?? "未授权会话收尾"}"));
        panel.Children.Add(mode);
        panel.Children.Add(Text(13, "断开或注销将用于本时段的手动和自动执行。注销会丢失未保存的工作。更改编排、代理重连或后台重启后需重新确认。任务完成不代表 Windows 已执行收尾。"));
        var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = "确认通道收尾", Content = panel,
            PrimaryButtonText = "确认并保存", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || mode.SelectedIndex < 0) return;
        if (basis.Position.Epoch != View.Position.Epoch || scope != _scope || slot.Id != EditingSlot?.Id || SelectedEntry?.Channel != channel)
            throw new InvalidOperationException("请重新核对时段和通道。");
        await SendAsync(new("queue-finish", Guid.NewGuid(), basis.Revision, slot.Id, choices[mode.SelectedIndex],
            FinishGeneration: agent?.FinishGeneration, Channel: channel, Scope: scope, Enabled: true, Version: basis.Profile?.Version));
    }
    private async Task EditEntryAsync(string method, int? delta = null)
    {
        RequireClean();
        var slot = EditingSlot ?? throw new InvalidOperationException("请先选择要编辑的时段。");
        var source = method == "append-entry" ? null : SelectedEntry ?? throw new InvalidOperationException("请先选择队列中的任务。");
        var task = source?.Id ?? SelectedTask?.Id ?? throw new InvalidOperationException("请先从任务库选择任务。");
        var channel = delta.HasValue || method is "remove-entry" or "toggle-queue" or "toggle-entry" ? source!.Channel : TargetChannel;
        int? position = source?.Index + delta;
        if (position < 0 || position >= _items.Count(i => i.Channel == channel)) throw new InvalidOperationException("已在队列边界。");
        await SendAsync(new(method, Guid.NewGuid(), View.Revision, slot.Id, task,
            Enabled: method == "toggle-queue" ? _queueEnabled.IsOn : method == "toggle-entry" ? _stepEnabled.IsOn : null, Channel: channel, Scope: _scope,
            FromChannel: source?.Channel, Index: source?.Index, Destination: position));
        if (method is "move-entry" or "append-entry")
            _entries.SelectedIndex = Array.FindLastIndex(_items, e => e.Channel == channel && e.Id == task && (position == null || e.Index == position));
    }
    private void RenderRunning(RunInfo? run)
    {
        var old = _runningChannels.ElementAtOrDefault(_running.SelectedIndex);
        _runningChannels = (run?.Channels ?? []).Where(c => c.State == "running").Select(c => c.Channel).ToArray();
        _running.ItemsSource = _runningChannels.Select(ChannelName).ToArray();
        _running.SelectedIndex = Array.IndexOf(_runningChannels, old);
    }
    private async Task StopScriptAsync()
    {
        var channel = _runningChannels.ElementAtOrDefault(_running.SelectedIndex);
        var run = View.Active;
        var command = run?.Channels?.SingleOrDefault(c => c.Channel == channel && c.State == "running")?.CommandId;
        if (string.IsNullOrEmpty(channel) || run == null || command == null)
            throw new InvalidOperationException("请选择正在运行的远程代理通道。本机队列不支持仅停脚本。");
        var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = "仅停止所选通道的脚本？",
            Content = $"{ChannelName(channel)} · 停止当前脚本并取消该通道后续步骤，保留游戏进程。其他通道继续运行。需要 Rust 3.2.29 或更新的代理。",
            PrimaryButtonText = "仅停脚本", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        await SendAsync(new("stop-script", Target: run.Batch, Channel: channel, Name: command, Enabled: true));
        _message.Text = "已请求仅停脚本，请等待代理返回通道终态。";
    }
    private Task StopChannelAsync()
    {
        var channel = _runningChannels.ElementAtOrDefault(_running.SelectedIndex) ?? throw new InvalidOperationException("请选择正在运行的通道。");
        var batch = View.Active?.Batch ?? throw new InvalidOperationException("批次已结束。");
        return SendAsync(new("stop", Target: batch, Channel: channel));
    }
}
