// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Microsoft.UI.Xaml.Controls;
using System.Threading.Tasks;
using System.Linq;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Yomori.Models;
using Yomori.Services;
using Yomori.ViewModels;

namespace Yomori.Views;

/// <summary>通道页实时日志的显示行，不改变桥接事件模型。</summary>
public sealed class RdpLogRow
{
    public RdpLogRow(RdpLiveLog source)
    {
        Seq = source.Seq;
        Time = source.Time;
        Compact = source.Compact;
        Kind = source.Kind ?? string.Empty;

        // 深度适配行：正文已是精简文本（自带符号），不再重复脚本名与级别文字，
        // 时间由界面在正文行首给一列（见计划书 §3.1 / §7）。
        if (Compact)
        {
            Task = string.Empty;
            Level = string.Empty;
            Body = source.Message;
            return;
        }

        Task = string.IsNullOrWhiteSpace(source.TaskName) ? "－" : source.TaskName;

        if (source.IsAbnormal || string.Equals(source.Level, "error", StringComparison.OrdinalIgnoreCase))
        {
            Level = "错误";
            Body = source.Message;
        }
        else if (string.Equals(source.Level, "warn", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(source.Level, "warning", StringComparison.OrdinalIgnoreCase))
        {
            Level = "警告";
            Body = source.Message;
        }
        else
        {
            Level = string.IsNullOrWhiteSpace(source.Level) ||
                    string.Equals(source.Level, "unknown", StringComparison.OrdinalIgnoreCase)
                ? "信息"
                : source.Level;
            Body = source.Message;
        }
    }

    public long Seq { get; }
    public string Time { get; }
    public string Task { get; }
    public string Level { get; }
    public string Body { get; }

    /// <summary>是否深度适配行（单行形态：时间 + 精简正文）。</summary>
    public bool Compact { get; }

    /// <summary>语义类别（TaskStart / TaskDone / Warn / TaskFail / Notice / Node / Heartbeat）。</summary>
    public string Kind { get; }

    // ---------------- 供 DataTemplate 绑定的派生属性 ----------------

    /// <summary>元信息行（时间 / 脚本名 / 级别）：只有旧形态才需要，Compact 时整行收起。</summary>
    public Visibility MetaVisibility => Compact ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>正文行首那一列时间：只有 Compact 需要（旧形态的时间在元信息行里）。</summary>
    public Visibility CompactTimeVisibility => Compact ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Compact 单行不折行，旧形态照旧折行。</summary>
    public TextWrapping BodyWrapping => Compact ? TextWrapping.NoWrap : TextWrapping.Wrap;

    /// <summary>Compact 超出栏宽用省略号截断，旧形态不截断（与原行为一致）。</summary>
    public TextTrimming BodyTrimming => Compact ? TextTrimming.CharacterEllipsis : TextTrimming.None;
}
public sealed partial class RdpChannelPage : Page, System.ComponentModel.INotifyPropertyChanged
{
    private readonly ObservableCollection<RdpTaskEvent> _events = new();
    private readonly ObservableCollection<RdpLogRow> _externalLogRows = new();
    private readonly ObservableCollection<RdpLiveLog> _scriptLines = new();
    private long _clearThroughSeq;
    private string _renderedCommandId = string.Empty;
    private string _channelId = string.Empty;

    private DispatcherQueueTimer? _refreshTimer;

    /// <summary>本页是否还挂在可视树里（弹出窗口关闭回调据此决定要不要立即刷界面）。</summary>
    private bool _pageAlive;
    private int _pageGeneration;

    /// <summary>运行信息栏展开时的宽度上限（px）。实际宽度按页面宽度比例算，见 ApplyEventsColumnWidth。</summary>
    private const double ExpandedEventsColumnWidthMax = 420;

    /// <summary>展开时的宽度下限：再窄 TabView 里的日志行就没法看了。</summary>
    private const double ExpandedEventsColumnWidthMin = 260;

    /// <summary>
    /// 收起后的宽度 = 左内边距 12 + 那个 32×32 的图标。
    /// 为什么不是更窄：图标必须停在**展开时它所在的那个位置**（x=12），
    /// 内边距一撤，图标就跟着往左跳 12px，切换时看着像"按钮挪窝了"。
    /// ⚠️ 不能收成 0 —— 展开按钮就在栏里，栏宽归零按钮跟着消失，就再也展不开了。
    /// </summary>
    private const double CollapsedEventsColumnWidth = 44;

    /// <summary>
    /// 展开态的内边距（与 XAML 里 <c>Padding="12,8"</c> 一致）。
    /// 收起时改成只留左边 12px —— 图标位置不变，右半边整块省掉。
    /// </summary>
    private static readonly Thickness ExpandedEventsPanelPadding = new(12, 8, 12, 8);

    /// <summary>收起态的内边距：左右不对称，就为了让图标停在展开时那个 x 上。</summary>
    private static readonly Thickness CollapsedEventsPanelPadding = new(12, 8, 0, 8);

    /// <summary>
    /// 右栏宽度的动画时长（秒）。再长显得拖沓，再短就看不出是"滑"过去的。
    /// 动画的是列宽本身（逐帧写 <see cref="EventsColumn"/>），不是视觉变换 ——
    /// 因为要让画面真的跟着变宽，只动 Visual 会溢出到画面上去。
    /// </summary>
    private const double EventsWidthAnimationSeconds = 0.18;

    /// <summary>右栏宽度动画的计时器。<b>必须挂字段</b> —— 局部变量会被 GC，Tick 就再也不来了。</summary>
    private DispatcherQueueTimer? _eventsWidthAnimator;

    private double _animFromWidth;
    private double _animToWidth;
    private DateTimeOffset _animStartedAt;
    private Action? _animCompleted;

    /// <summary>运行信息栏是否收起（收起后整栏只剩一个图标，画面多占约 332px）。</summary>
    private bool _eventsCollapsed;

    /// <summary>拖动分隔条：按下那一刻的右栏宽度（null = 当前没在拖）。</summary>
    private double? _dragStartWidth;

    /// <summary>拖动分隔条：按下那一刻的指针 X（页面坐标）。</summary>
    private double _dragStartPointerX;
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    private static IRdpChannelPage VM => App.RemoteChannel;
    private CancellationTokenSource? _lifetime;
    private bool _reading;
    private long _sequence;
    private Yomori.Contracts.ActivityInfo[] _previousEvents = [];
    private Yomori.Contracts.ScriptLine[] _previous = [];
    public string ChannelName => VM.ChannelDisplayName(_channelId);
    public string TargetText => VM.Channel(_channelId) is { } channel
        ? $"{channel.Host}  /  {channel.Account}     {channel.Width} × {channel.Height}" : "通道不可用";
    public ObservableCollection<RdpTaskEvent> Events => _events;
    public ObservableCollection<RdpLogRow> ExternalLogRows => _externalLogRows;
    public string LiveLogStatusText { get; private set; } = "开始执行后显示本通道的脚本日志。";
    public RdpChannelPage()
    {
        InitializeComponent();
        SizeChanged += (_, _) => ApplyEventsColumnWidth();
        Cell0.SetSwapEnabled(false);
        Cell0.ConnectRequested += async (_, id) => await VM.ConnectChannelSurfaceAsync(id);
        Cell0.DisconnectRequested += async (_, id) => await VM.DisconnectAsync(id, XamlRoot);
        Cell0.FullScreenRequested += (_, id) => VM.OpenWindow(id, true);
        Cell0.PopOutRequested += (_, id) => VM.OpenWindow(id, false);
    }
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _channelId = e.Parameter as string ?? string.Empty;
        _pageAlive = true;
        ++_pageGeneration;
        _lifetime = new CancellationTokenSource();
        VM.SurfaceRefreshRequested -= RefreshSurface;
        VM.SurfaceRefreshRequested += RefreshSurface;
        _refreshTimer = DispatcherQueue.CreateTimer();
        _refreshTimer.Interval = TimeSpan.FromSeconds(1);
        _refreshTimer.Tick += OnRefreshTick;
        _refreshTimer.Start();
        RefreshSurface();
        RefreshLogs();
    }
    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _pageAlive = false;
        ++_pageGeneration;
        _lifetime?.Cancel();
        _lifetime?.Dispose();
        _lifetime = null;
        VM.SurfaceRefreshRequested -= RefreshSurface;
        if (_refreshTimer != null) { _refreshTimer.Stop(); _refreshTimer.Tick -= OnRefreshTick; _refreshTimer = null; }
        StopEventsWidthAnimation();
        Cell0.Detach();
        base.OnNavigatedFrom(e);
    }
    private void OnRefreshTick(DispatcherQueueTimer sender, object args)
    {
        if (!_pageAlive) return;
        RefreshSurface();
        RefreshLogs();
    }
    private void RefreshSurface()
    {
        if (!_pageAlive) return;
        var missing = VM.Channel(_channelId) == null && App.SurfaceCell.Surface(_channelId) == null;
        SurfaceEmptyText.Text = "通道不可用，请检查后台连接和通道配置。";
        SurfaceEmptyHint.Visibility = missing ? Visibility.Visible : Visibility.Collapsed;
        Cell0.Visibility = missing ? Visibility.Collapsed : Visibility.Visible;
        if (missing) Cell0.Detach();
        else if (App.MainWindow is { } window)
        {
            Cell0.Assign(_channelId, ChannelName);
            Cell0.ShowSurface(window);
        }
        var run = VM.Run(_channelId);
        if (_renderedCommandId != (run?.Batch ?? ""))
        {
            _renderedCommandId = run?.Batch ?? "";
            _clearThroughSeq = _sequence = 0;
            _scriptLines.Clear();
            _externalLogRows.Clear();
            _previous = [];
            _previousEvents = [];
            Events.Clear();
            LiveLogStatusText = run == null ? "开始执行后显示本通道的脚本日志。" : "正在读取脚本日志…";
        }
        PropertyChanged?.Invoke(this, new(null));
    }
    private async void RefreshLogs()
    {
        if (_reading || _lifetime == null || _renderedCommandId.Length == 0) return;
        var generation = _pageGeneration;
        var batch = _renderedCommandId;
        _reading = true;
        try
        {
            var (events, lines) = await VM.ReadChannelHistoryAsync(batch, _channelId, _lifetime.Token);
            if (!_pageAlive || generation != _pageGeneration || _renderedCommandId != batch) return;
            if (!_previousEvents.SequenceEqual(events))
            {
                Events.Clear();
                foreach (var row in events)
                    Events.Add(new RdpTaskEvent { Time = row.At.LocalDateTime.ToString("HH:mm:ss"), TaskName = row.Name,
                        Message = $"{row.Name} · {HistoryReader.State(row.State)}", Index = row.Index, ExitCode = row.ExitCode });
                _previousEvents = events;
            }
            // The Host returns a bounded tail. Retain the sequence of its overlapping suffix.
            var overlap = HistoryReader.NewStart(_previous, lines);
            while (_scriptLines.Count > overlap) _scriptLines.RemoveAt(0);
            foreach (var line in lines.Skip(overlap))
            {
                var kind = line.Kind.ToLowerInvariant();
                _scriptLines.Add(new RdpLiveLog { Seq = ++_sequence, CommandId = batch, TaskName = line.Task,
                    Time = line.Time, Message = line.Text, Kind = line.Kind, Level = kind is "error" or "exception" or "taskfail" or "nodefail" or "fail" ? "error" : kind is "warn" or "warning" ? "warn" : "info" });
            }
            _previous = lines;
            LiveLogStatusText = lines.Length == 0 ? "本通道暂无脚本日志。" : $"最近 {lines.Length} 条";
            SyncExternalLogs();
        }
        catch (OperationCanceledException) when (generation != _pageGeneration)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.graphics.retired-history.71d7c8f8", handledRoute: true);
        }
        catch (Exception ex)
        {
            FailureLog.Write("graphics.script-lines", ex, localOnly: true, coalesce: true);
            if (_pageGeneration == generation) LiveLogStatusText = "暂时无法读取脚本日志。";
        }
        finally { _reading = false; }
    }
    private async void OnConnectPreviewClicked(object sender, RoutedEventArgs e) => await VM.ConnectChannelSurfaceAsync(_channelId);
    private async void OnOpenBridgeClicked(object sender, RoutedEventArgs e) => await VM.OpenBridgeAsync(_channelId);
    private async void OnShowShotsClicked(object sender, RoutedEventArgs e) => await VM.ShowShotsAsync(_channelId, XamlRoot);


    /// <summary>
    /// 运行信息栏的收起 / 展开。
    ///
    /// 收起时**整栏一起收窄**（不只是隐藏列表）：这个栏在画面右边，留着 360px 的空白
    /// 等于白占画面宽度。窄栏里只留一个图标 —— 所以宽度不能收成 0，
    /// 否则那个图标跟着消失，就再也点不回来了。
    ///
    /// 宽度变化走动画（<see cref="AnimateEventsColumnWidth"/>），收起 / 展开两个图标
    /// 都固定在同一格里，切换时位置不动，只换箭头方向。
    /// </summary>
    private void OnToggleEventsClicked(object sender, RoutedEventArgs e)
    {
        _eventsCollapsed = !_eventsCollapsed;

        EventsTabs.Visibility = _eventsCollapsed ? Visibility.Collapsed : Visibility.Visible;
        EventsTitle.Visibility = _eventsCollapsed ? Visibility.Collapsed : Visibility.Visible;
        FollowExternalLogsToggle.Visibility = _eventsCollapsed ? Visibility.Collapsed : Visibility.Visible;
        CollapseEventsButton.Visibility = _eventsCollapsed ? Visibility.Collapsed : Visibility.Visible;
        ExpandEventsButton.Visibility = _eventsCollapsed ? Visibility.Visible : Visibility.Collapsed;

        if (_eventsCollapsed)
        {
            // 先让栏滑到窄位，到位后再撤卡片底与内边距 ——
            // 反过来做的话，那一条会先"空掉"再慢慢收，看着像闪了一下。
            AnimateEventsColumnWidth(CollapsedEventsColumnWidth, ApplyCollapsedPanelChrome);
            return;
        }

        // 展开：卡片样式先装回去（否则长出来的是一块透明区域），再让宽度长出来
        ApplyExpandedPanelChrome();
        EventsSplitter.Visibility = Visibility.Visible;
        AnimateEventsColumnWidth(ClampExpandedWidth(ExpandedEventsTargetWidth()));
    }

    /// <summary>展开态的目标宽度：用户拖过的值优先，否则按页面宽度取约 1/3。</summary>
    private double ExpandedEventsTargetWidth()
    {
        var saved = VM.RdpChannelEventsWidth;
        return saved > 0 ? saved : ActualWidth * 0.34;
    }

    /// <summary>把展开宽度钳到有效区间：下限保日志可读，上限保画面不被压没。</summary>
    private double ClampExpandedWidth(double width) => Math.Clamp(
        width,
        ExpandedEventsColumnWidthMin,
        Math.Min(ExpandedEventsColumnWidthMax, Math.Max(ExpandedEventsColumnWidthMin, ActualWidth * 0.6)));

    /// <summary>展开态的外观：卡片底 + 边框 + 对称内边距，全部交给 YomoriCardStyle 与本地的 Padding。</summary>
    private void ApplyExpandedPanelChrome()
    {
        EventsPanel.Padding = ExpandedEventsPanelPadding;
        EventsPanel.ClearValue(Border.BackgroundProperty);
        EventsPanel.ClearValue(Border.BorderThicknessProperty);
    }

    /// <summary>收起态的外观：只留左边 12px 内边距（图标位置与展开态一致），卡片底与边框撤掉。</summary>
    private void ApplyCollapsedPanelChrome()
    {
        EventsPanel.Padding = CollapsedEventsPanelPadding;
        EventsPanel.Background = null;
        EventsPanel.BorderThickness = new Thickness(0);

        // 分隔条此刻拖不动（见 OnSplitterPointerPressed），留着只是多占 8px
        EventsSplitter.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 按当前状态把右栏宽度落到列定义上（无动画）。
    ///
    /// 三个来源按优先级：收起（固定窄条）→ 用户拖过的宽度（存配置里）→ 页面宽度的约 1/3。
    /// 挂在 SizeChanged 上，所以窗口缩放时不会跑出有效范围。**只在页面里生效的前提**是：
    /// 拖动过程中的中间值不走这里（否则每次 SizeChanged 都会被"用户宽度"覆盖回去，
    /// 手指一拖就弹回原位）。
    /// </summary>
    private void ApplyEventsColumnWidth()
    {
        // 窗口缩放 / 重新布局时以最终值为准，进行中的动画让位（否则它会和新的目标值打架）
        StopEventsWidthAnimation();

        if (_eventsCollapsed)
        {
            ApplyCollapsedPanelChrome();
            SetEventsColumnWidth(CollapsedEventsColumnWidth);
            return;
        }

        ApplyExpandedPanelChrome();
        EventsSplitter.Visibility = Visibility.Visible;
        SetEventsColumnWidth(ExpandedEventsTargetWidth());
    }

    /// <summary>
    /// 逐帧把列宽从当前值动画到目标值（ease-out cubic，180ms）。
    ///
    /// <para>为什么逐帧写列宽而不做 XAML 动画：<c>ColumnDefinition.Width</c> 不是依赖属性，
    /// Storyboard 动不了；而动画 Visual 的尺寸只会让内容溢出到画面上 —— 这里要的是
    /// **画面真的变宽**，只能改布局。</para>
    ///
    /// <para>逐帧写 <see cref="GridLength"/> 会触发布局，但一次动画只有十来帧、
    /// 每次只算一列，代价可以忽略。</para>
    /// </summary>
    /// <param name="target">目标宽度（px）。</param>
    /// <param name="onCompleted">动画到位后执行（放在这里是为了"缩完再撤样式"）。</param>
    private void AnimateEventsColumnWidth(double target, Action? onCompleted = null)
    {
        StopEventsWidthAnimation();

        var from = EventsColumn?.Width.IsAbsolute == true ? EventsColumn.Width.Value : 0;
        if (Math.Abs(target - from) < 1)
        {
            SetEventsColumnWidthRaw(target);
            onCompleted?.Invoke();
            return;
        }

        _animFromWidth = from;
        _animToWidth = target;
        _animStartedAt = DateTimeOffset.UtcNow;
        _animCompleted = onCompleted;

        var timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(16);
        timer.IsRepeating = true;
        timer.Tick += (_, _) => OnEventsWidthAnimationTick();
        _eventsWidthAnimator = timer;
        timer.Start();
    }

    private void OnEventsWidthAnimationTick()
    {
        var elapsed = (DateTimeOffset.UtcNow - _animStartedAt).TotalSeconds;
        var progress = Math.Clamp(elapsed / EventsWidthAnimationSeconds, 0, 1);
        var eased = 1 - Math.Pow(1 - progress, 3);

        SetEventsColumnWidthRaw(_animFromWidth + (_animToWidth - _animFromWidth) * eased);

        if (progress < 1)
        {
            return;
        }

        var completed = _animCompleted;
        StopEventsWidthAnimation();
        completed?.Invoke();
    }

    /// <summary>停掉进行中的宽度动画（重复点击、窗口缩放、页面离开都要停）。</summary>
    private void StopEventsWidthAnimation()
    {
        if (_eventsWidthAnimator is { } timer)
        {
            timer.Stop();
            _eventsWidthAnimator = null;
        }

        _animCompleted = null;
    }

    /// <summary>动画专用的写入口：绕过钳制，保留帧间的小数宽度。</summary>
    private void SetEventsColumnWidthRaw(double width)
    {
        if (EventsColumn is null)
        {
            return;
        }

        if (Math.Abs(EventsColumn.Width.Value - width) >= 0.1)
        {
            EventsColumn.Width = new GridLength(width);
        }
    }

    /// <summary>
    /// 右栏宽度的唯一出口：先按窗口实际宽度钳制再写列定义。
    /// 下限保底是为了 TabView 里的日志行不至于挤成一列字，
    /// 上限取「页面宽度的 60%」与绝对上限的较小值 —— 窗口窄的时候不能把画面压没。
    /// </summary>
    private void SetEventsColumnWidth(double width)
    {
        if (EventsColumn is null)
        {
            return;
        }

        var clamped = _eventsCollapsed ? CollapsedEventsColumnWidth : ClampExpandedWidth(width);

        if (Math.Abs(EventsColumn.Width.Value - clamped) >= 0.5)
        {
            EventsColumn.Width = new GridLength(clamped);
        }
    }

    private void OnSplitterPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        // 收起状态下不拖：右栏只剩一条窄条，拖动没有意义，还会和「展开」按钮抢事件
        if (_eventsCollapsed || !EventsSplitter.CapturePointer(e.Pointer))
        {
            return;
        }

        _dragStartWidth = EventsColumn.Width.Value;
        _dragStartPointerX = e.GetCurrentPoint(this).Position.X;
        e.Handled = true;
    }

    private void OnSplitterPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_dragStartWidth is not double start)
        {
            return;
        }

        // 指针往右 = 分隔条往右 = 右栏变窄，所以是"起点宽度 - 位移"
        var x = e.GetCurrentPoint(this).Position.X;
        SetEventsColumnWidth(start - (x - _dragStartPointerX));
        e.Handled = true;
    }

    private async void OnSplitterPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_dragStartWidth is null)
        {
            return;
        }

        _dragStartWidth = null;
        EventsSplitter.ReleasePointerCapture(e.Pointer);
        e.Handled = true;

        // 松手才落盘：拖动过程中每一帧都写 config.json 是不可接受的（每帧一次磁盘 IO）
        var width = (int)Math.Round(EventsColumn.Width.Value);
        if (!await VM.SaveEventsWidthAsync(width))
            SetEventsColumnWidth(ExpandedEventsTargetWidth());
    }

    private void OnClearExternalLogsClicked(object sender, RoutedEventArgs e)
    {
        _clearThroughSeq = _scriptLines.Select(l => l.Seq).DefaultIfEmpty(0).Max();
        _externalLogRows.Clear();
    }

    private void OnFollowExternalLogsChanged(object sender, RoutedEventArgs e)
    {
        if (FollowExternalLogsToggle?.IsOn == true)
        {
            ScrollExternalLogsToBottom();
        }
    }

    private void OnEventsTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.OfType<TabViewItem>().Contains(ExternalLogsTab) && FollowExternalLogsToggle?.IsOn == true)
        {
            ScrollExternalLogsToBottom();
        }
    }

    private void OnLogPointerWheel(object sender, PointerRoutedEventArgs e)
    {
        if (e.GetCurrentPoint(ExternalLogList).Properties.MouseWheelDelta > 0)
            FollowExternalLogsToggle.IsOn = false;
    }

    private void OnLogKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is Windows.System.VirtualKey.Up or Windows.System.VirtualKey.PageUp or Windows.System.VirtualKey.Home)
            FollowExternalLogsToggle.IsOn = false;
    }

    private void OnLogLevelChanged(object sender, SelectionChangedEventArgs e) => SyncExternalLogs();

    private void SyncExternalLogs()
    {
        if (ExternalLogList is null) return;
        var source = _scriptLines;
        var level = (LogLevelFilter?.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";
        var rows = source.Where(l => l.Seq > _clearThroughSeq &&
            (level == "all" || l.Level == level || level == "warn" && l.Level == "error"))
            .Select(l => new RdpLogRow(l)).ToList();
        // Incremental reconciliation preserves the user's scroll position while following is off.
        var desired = rows.Select(r => r.Seq).ToHashSet();
        for (var i = _externalLogRows.Count - 1; i >= 0; i--)
            if (!desired.Contains(_externalLogRows[i].Seq)) _externalLogRows.RemoveAt(i);
        for (var i = 0; i < rows.Count; i++)
            if (i >= _externalLogRows.Count || _externalLogRows[i].Seq != rows[i].Seq)
                _externalLogRows.Insert(i, rows[i]);
        if (FollowExternalLogsToggle?.IsOn == true && ReferenceEquals(EventsTabs?.SelectedItem, ExternalLogsTab))
            ScrollExternalLogsToBottom();
    }

    private void ScrollExternalLogsToBottom()
    {
        if (ExternalLogList is null || ExternalLogList.Items.Count == 0)
        {
            return;
        }

        var generation = _pageGeneration;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_pageAlive || generation != _pageGeneration || ExternalLogList is null) return;
            if (ExternalLogList.Items.Count > 0)
            {
                ExternalLogList.ScrollIntoView(ExternalLogList.Items[ExternalLogList.Items.Count - 1]);
            }
        });
    }
}
