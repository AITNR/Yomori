// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.Services;
using Yomori.Contracts;
using Yomori.ViewModels;

namespace Yomori.Views;

/// <summary>
/// 只在界面持有编辑草稿。连接和授权由当前 Host 会话核对并执行。
/// </summary>
public sealed partial class ChannelsPage : Page
{
    /// <summary>「已保存 HH:MM」状态定时收起（字段持有防 GC）。</summary>
    private DispatcherQueueTimer? _saveStatusTimer;

    private RdpChannel? _resolutionChannel;
    private bool _syncingChannelResolution;

    public ChannelsPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        CustomResolutionWidthBox.TextChanged += OnCustomResolutionTextChanged;
        CustomResolutionHeightBox.TextChanged += OnCustomResolutionTextChanged;

        ChannelHostBox.TextChanged += (_, _) => ChannelPasswordInput.Password = string.Empty;
        ChannelUserTextBox.TextChanged += (_, _) => ChannelPasswordInput.Password = string.Empty;
    }

    internal IChannelsPage VM => App.Channels;

    // ---------------- 生命周期 ----------------

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        VM.PropertyChanged += OnViewModelPropertyChanged;

        VM.RefreshChannelReadiness();
        // 这里只刷「每通道预检」—— 编辑卡里的凭据 / 授权状态也由它带出来。

        SyncChannelResolution();
        SyncChannelChrome();

        // 目标账户下拉的数据源：只读扫描本机账户（放后台，回来后自己切回 UI 线程）
        ReloadLocalUsers();

    }

    // Text boxes update the shared draft on each keystroke. Navigation never commits it.
    public void CommitAndFlushBeforeLeaving() => ChannelPasswordInput.Password = string.Empty;

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ++_localUserScanSequence;
        ChannelPasswordInput.Password = string.Empty;
        // 页面卸载后动画回调不能再碰控件
        CancelChannelEditorAnimation();
        _saveStatusTimer?.Stop();

        // 页面切换（Frame.Navigate 每次新建实例）：解除订阅。
        // 内嵌连接归 VM 持有，不受页面生命周期影响。
        VM.PropertyChanged -= OnViewModelPropertyChanged;
    }

    /// <summary>通道编辑卡入场动画挂字段保活（Storyboard 不自持引用）。</summary>
    private Storyboard? _channelEditorBoard;

    /// <summary>VM 里的通道状态变了就同步一次界面装饰（空列表提示、编辑卡可用态）。</summary>
    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(IChannelsPage.SelectedChannel):
                ChannelPasswordInput.Password = string.Empty;
                if (!ReferenceEquals(_resolutionChannel, VM.SelectedChannel))
                {
                    SyncChannelResolution();
                }

                SyncChannelChrome();
                // 换了通道 = 换了主机：本机账户列表要不要给，得按新通道重算一遍
                ApplyLocalUserItems();
                // 只有真正换选中通道才播；Channels / ActiveSession 那些 1Hz 刷新别反复闪
                PlayChannelEditorEntrance();
                break;
            case nameof(IChannelsPage.ChannelResolutionKey):
                SyncChannelResolution();
                break;
            case nameof(IChannelsPage.ChannelBusy):
            case nameof(IChannelsPage.ChannelGrantText):
            case nameof(IChannelsPage.Channels):
            case nameof(IChannelsPage.ChannelCredentialText):
            case nameof(PageChange.ActiveSession):
                SyncChannelChrome();
                break;
        }
    }

    /// <summary>
    /// 切换通道后给右侧编辑卡播入场动画（淡入 + 轻微上移，200ms）。
    /// Opacity 终值沿用 SyncChannelChrome 的语义：没选中通道时是 0.5（变灰），不是 1。
    /// </summary>
    private void PlayChannelEditorEntrance()
    {
        CancelChannelEditorAnimation();

        if (!ChannelEditorCard.IsLoaded)
        {
            return;
        }

        var targetOpacity = VM.SelectedChannel is null ? 0.5 : 1.0;
        var duration = new Duration(TimeSpan.FromMilliseconds(200));
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var transform = new CompositeTransform { TranslateY = 10 };
        ChannelEditorCard.RenderTransform = transform;
        ChannelEditorCard.Opacity = 0;

        var board = new Storyboard();

        var fade = new DoubleAnimation
        {
            To = targetOpacity,
            Duration = duration,
            EasingFunction = ease,
        };
        Storyboard.SetTarget(fade, ChannelEditorCard);
        Storyboard.SetTargetProperty(fade, "Opacity");

        var slide = new DoubleAnimation
        {
            To = 0,
            Duration = duration,
            EasingFunction = ease,
            EnableDependentAnimation = true,
        };
        Storyboard.SetTarget(slide, transform);
        Storyboard.SetTargetProperty(slide, "TranslateY");

        board.Children.Add(fade);
        board.Children.Add(slide);
        board.Completed += OnChannelEditorAnimationCompleted;

        _channelEditorBoard = board;
        board.Begin();
    }

    /// <summary>停掉编辑卡动画并复原：撤 HoldEnd、摘掉动画专用的 RenderTransform。</summary>
    private void CancelChannelEditorAnimation()
    {
        if (_channelEditorBoard is Storyboard board)
        {
            board.Completed -= OnChannelEditorAnimationCompleted;
            board.Stop();
            _channelEditorBoard = null;
        }

        if (ChannelEditorCard.IsLoaded)
        {
            ChannelEditorCard.Opacity = VM.SelectedChannel is null ? 0.5 : 1.0;
            ChannelEditorCard.RenderTransform = null;
        }
    }

    private void OnChannelEditorAnimationCompleted(object? sender, object e) => CancelChannelEditorAnimation();

    /// <summary>把空列表提示、编辑卡可用态这些"装饰性"状态刷一遍。预检结果归设置页。</summary>
    private void SyncChannelChrome()
    {
        var selected = VM.SelectedChannel;

        ChannelEmptyBar.IsOpen = VM.Channels.Count == 0;

        // Border 没有 IsEnabled（那是 Control 上的），用「点不动 + 变灰」表达同一件事
        ChannelEditorCard.IsHitTestVisible = VM.HasSelectedChannel;
        ChannelList.IsEnabled = !VM.ChannelBusy;
        AddButton.IsEnabled = !VM.ChannelBusy;
        ChannelForm.IsEnabled = VM.HasSelectedChannel;
        AdminGrantInfoBar.IsOpen = VM.ChannelGrantText == "未授予管理员权限";
        ChannelEditorCard.Opacity = selected is null ? 0.5 : 1.0;

        ChannelEditorHint.Text = selected is null
            ? "未选择通道"
            : $"正在编辑：{selected.DisplayName}";

        // 账户状态提示与凭据状态绑在一起（保存凭据后要立刻从「未保存」变成「已保存」）
        RefreshChannelUserHint();
    }

    // ---------------- 新建（通道 / 账户） ----------------

    /// <summary>「新建」点下去之后走哪条路。</summary>
    private enum CreateMode
    {
        None,
        ReuseAccount,    // 本机已有账户 → 建通道
        CreateAccount,   // 本机没有账户 → 先建账户
    }

    /// <summary>
    /// 唯一的「新建」入口：先问本机有没有现成账户，再决定走哪条路。
    /// </summary>
    /// <remarks>
    /// 合并的理由：建账户与建通道本来是同一件事的前后两步。分成两个按钮之后，
    /// 用户点了「新建通道」才发现没有账户可用，还得退回来点另一个按钮 ——
    /// 问一次比让人自己判断该点哪个更省事，而且对话框里直接列出本机现有可用账户。
    /// </remarks>
    private async void OnCreate(object sender, RoutedEventArgs e)
    {
        try
        {
            switch (await AskCreateModeAsync())
            {
                case CreateMode.ReuseAccount:
                    VM.NewChannel();
                    break;

                case CreateMode.CreateAccount:
                    await CreateLocalUserFlowAsync();
                    break;
            }
        }
        catch (Exception error)
        {
            if (IsLoaded && error is not OperationCanceledException { CancellationToken.IsCancellationRequested: true })
                FailureLog.Write("channels.create", code: error.HResult, localOnly: true, coalesce: true);
            VM.AppendLog("未能完成新建流程，请刷新后核对本机账户和通道。");
        }
    }

    /// <summary>问"有没有现成账户"。取消返回 <see cref="CreateMode.None"/>。</summary>
    private async Task<CreateMode> AskCreateModeAsync()
    {
        if (App.MainWindow?.Content?.XamlRoot is null)
        {
            return CreateMode.None;
        }

        var available = _localUserScanCode switch
        {
            null => "正在扫描本机账户…",
            0 when _localUserPartialDetails => _localUserSummary,
            0 when _localUsers.Count == 0 => "本机没有可选的通道账户。",
            0 => $"本机可用账户 {_localUsers.Count} 个："
              + string.Join("、", _localUsers.Take(6).Select(u => u.Name))
              + (_localUsers.Count > 6 ? " 等" : "") + "。",
            _ => _localUserSummary,
        };

        var panel = new StackPanel { Spacing = 10, MinWidth = 380 };
        panel.Children.Add(new TextBlock
        {
            Text = "这台电脑上已经有可以当通道目标的 Windows 账户了吗？",
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(new TextBlock
        {
            Text = available,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.7,
        });
        panel.Children.Add(new TextBlock
        {
            Text = "有：直接建一条通道，然后在「目标账户」里选它。\n"
                   + "没有：先建一个 Windows 本地账户（可顺手设管理员、在登录界面隐藏、存凭据），建完还会顺带把通道建好。",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.7,
        });

        var dialog = new ContentDialog
        {
            Title = "新建",
            Content = panel,
            PrimaryButtonText = "已有账户，新建通道",
            SecondaryButtonText = "还没有，先建账户",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = App.MainWindow.Content.XamlRoot,
        };

        return await DialogHelper.ShowAsync(dialog) switch
        {
            ContentDialogResult.Primary => CreateMode.ReuseAccount,
            ContentDialogResult.Secondary => CreateMode.CreateAccount,
            _ => CreateMode.None,
        };
    }

    private async Task CreateLocalUserFlowAsync()
    {
        if (!IsLoaded || VM.ChannelBusy) return;
        var dialog = new CreateLocalUserDialog(true) { XamlRoot = XamlRoot };
        if (await DialogHelper.ShowAsync(dialog) != ContentDialogResult.Primary || dialog.Request is not { } request || !IsLoaded) return;
        await VM.CreateChannelAccountAsync(request.Name, request.Password, request.MakeAdmin, request.HideFromLogon, request.AutoSaveCredential);
        if (IsLoaded) ReloadLocalUsers();
    }

    /// <summary>适合用作通道目标的本机账户。</summary>
    private List<ChannelAccount> _localUsers = new();

    /// <summary>扫描到的**全部**本机账户。只用于解释"为什么某个账户不在下拉里"，不进下拉。</summary>
    private List<ChannelAccount> _allLocalUsers = new();

    /// <summary>上一轮扫描的一句话概况，供提示行与运行日志使用。</summary>
    private string _localUserSummary = "尚未扫描本机账户。";
    private int? _localUserScanCode;
    private bool _localUserPartialDetails;
    private int _localUserScanSequence;

    /// <summary>正在按模型回填下拉选中项：此时 SelectionChanged 不算用户操作。</summary>
    private bool _syncingUserBox;

    /// <summary>重新扫描本机账户（只读：不建、不删、不改密码、不改组）。</summary>
    private void ReloadLocalUsers() => _ = LoadLocalUsersAsync();

    private async Task LoadLocalUsersAsync()
    {
        var sequence = ++_localUserScanSequence;
        var details = await VM.InspectChannelsAsync();
        if (sequence != _localUserScanSequence || !IsLoaded || !ChannelUserBox.IsLoaded) return;
        _allLocalUsers = details?.Accounts?.ToList() ?? new();
        _localUsers = _allLocalUsers.Where(a => a.Usable).ToList();
        _localUserScanCode = details?.Accounts == null ? -1 : 0;
        _localUserPartialDetails = details?.Partial == true;
        _localUserSummary = _localUserScanCode != 0 ? "暂时无法读取本机账户" : _localUserPartialDetails
            ? "部分账户信息未能核实" : $"本机可用账户 {_localUsers.Count} 个";
        ApplyLocalUserItems();
        RefreshChannelUserHint();

    }

    /// <summary>
    /// 把扫描结果灌进下拉，并按主机类型切换"下拉 / 输入框"。
    /// </summary>
    /// <remarks>
    /// 本机通道**只能从下拉里选**：手打账户名要同时记住它启没启用、是不是管理员、在不在远程桌面组，
    /// 填错唯一的表现是连接阶段报一个看起来毫不相干的错。
    /// 远程主机例外 —— 本机账户列表对对方机器毫无意义，而远程通道又必须能填账户，所以那里留一个输入框。
    /// </remarks>
    private void ApplyLocalUserItems()
    {
        var channel = VM.SelectedChannel;
        var local = channel is not null && RdpTargets.IsLocal(channel.Host);

        ChannelUserBox.Visibility = local ? Visibility.Visible : Visibility.Collapsed;
        ChannelUserTextBox.Visibility = local ? Visibility.Collapsed : Visibility.Visible;

        if (!local)
        {
            ChannelUserBox.ItemsSource = null;
            return;
        }

        // 整体替换 ItemsSource 会清掉选中项，所以换完立刻按模型回填
        ChannelUserBox.ItemsSource = _localUsers;
        SyncChannelUserBox();
    }

    /// <summary>按当前通道的账户回填下拉选中项（模型 → 控件方向）。</summary>
    private void SyncChannelUserBox()
    {
        var channel = VM.SelectedChannel;
        if (channel is null || !RdpTargets.IsLocal(channel.Host))
        {
            return;
        }

        var name = (channel.User ?? string.Empty).Trim();
        var match = _localUsers.FirstOrDefault(
            u => string.Equals(u.Name, name, StringComparison.OrdinalIgnoreCase));

        // 值不在可用列表里（远程账户残留 / 账户已被禁用）时 match 为 null：
        // 这里**故意不清空 channel.User**，也不硬塞一个假选项 —— 原值保留，由提示行说明，
        // 等用户自己从下拉里选了新的再覆盖。清空会静默丢掉用户填过的东西。
        if (ReferenceEquals(ChannelUserBox.SelectedItem, match))
        {
            return;
        }

        _syncingUserBox = true;
        try
        {
            ChannelUserBox.SelectedItem = match;
        }
        finally
        {
            _syncingUserBox = false;
        }
    }

    /// <summary>用户在下拉里选了账户，更新通道草稿。</summary>
    private void OnChannelUserSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingUserBox || ChannelUserBox.SelectedItem is not ChannelAccount entry)
        {
            return;
        }

        var channel = VM.SelectedChannel;
        if (channel is null
            || string.Equals(channel.User, entry.Name, StringComparison.Ordinal))
        {
            RefreshChannelUserHint();
            return;
        }

        ChannelPasswordInput.Password = string.Empty;
        channel.User = entry.Name;


        SyncChannelChrome();
    }

    private void OnRefreshLocalUsers(object sender, RoutedEventArgs e) => ReloadLocalUsers();

    /// <summary>
    /// 把"这个账户在本机到底什么状态"讲清楚：启用与否、是不是管理员、能否远程登录、密码策略，
    /// 以及还差哪一步（填密码 / 保存凭据）。这些信息全部来自只读扫描，不猜。
    /// </summary>
    private void RefreshChannelUserHint()
    {
        var channel = VM.SelectedChannel;
        if (channel is null)
        {
            ChannelUserHint.Visibility = Visibility.Collapsed;
            return;
        }

        ChannelUserHint.Visibility = Visibility.Visible;

        if (!RdpTargets.IsLocal(channel.Host))
        {
            ChannelUserHint.Text =
                $"目标主机不是本机：账户要按对方计算机上的实际情况填（本机账户列表帮不上忙）。（{_localUserSummary}）";
            return;
        }

        if (_localUserScanCode is null)
        {
            ChannelUserHint.Text = "正在扫描本机账户…";
            return;
        }

        if (_localUserScanCode != 0)
        {
            ChannelUserHint.Text = $"{_localUserSummary}。请点击刷新重试。";
            return;
        }

        var selectionHint = _localUserPartialDetails ? _localUserSummary : _localUsers.Count == 0
            ? "本机没有可选的通道账户，可通过「新建」创建 Windows 账户。"
            : "请从下拉列表选择可用账户。";
        var name = (channel.User ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            ChannelUserHint.Text = selectionHint;
            return;
        }

        // 在**全量**里找：账户可能因为"已禁用 / 系统内置 / 纯服务身份"没进下拉，
        // 这时要能说清是哪一种，而不是含糊地来一句"名字可能打错了"。
        var entry = _allLocalUsers.FirstOrDefault(
            u => string.Equals(u.Name, name, StringComparison.OrdinalIgnoreCase));

        if (entry?.IsCurrentUser == true)
        {
            ChannelUserHint.Text = $"当前通道使用的是主控账户「{name}」。{selectionHint}";
            return;
        }

        if (entry is null || !entry.Usable)
        {
            var why = entry is null
                ? _localUserPartialDetails ? "这次扫描没有确认该账户" : "本机没有这个账户（可能是域账户，或名字打错了）"
                : $"它不在可选列表里：{entry.Detail}";
            ChannelUserHint.Text = $"当前通道填的是「{name}」，但{why}。已保留原账户。{selectionHint}";
            return;
        }

        var note = entry.Note.Length > 0 ? $"　{entry.Note}" : string.Empty;
        var partial = _localUserPartialDetails ? $"　{_localUserSummary}" : string.Empty;
        ChannelUserHint.Text = $"{entry.Detail}{note}　凭据：{VM.ChannelCredentialText}{partial}";
    }

    // ---------------- 通道增删改 ----------------

    private async void OnRemoveChannel(object sender, RoutedEventArgs e) => await VM.RemoveChannelAsync();
    private void OnDiscardChannel(object sender, RoutedEventArgs e)
    {
        ChannelPasswordInput.Password = string.Empty;
        VM.DiscardChannel();
        SyncChannelResolution();
        ApplyLocalUserItems();
    }
    private async void OnChannelEnabledChanged(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch { IsLoaded: true } toggle || VM.SelectedChannel is not { } channel ||
            channel.Enabled == toggle.IsOn || VM.ChannelBusy) return;
        await VM.ChangeChannelEnabledAsync(toggle.IsOn);
        if (IsLoaded && VM.SelectedChannel is { } current) toggle.IsOn = current.Enabled;
    }
    private async void OnConnectChannel(object sender, RoutedEventArgs e) => await VM.ConnectChannelAsync();
    private async void OnSaveChannelEdits(object sender, RoutedEventArgs e)
    {
        _saveStatusTimer?.Stop();
        SaveStatusText.Visibility = Visibility.Collapsed;

        if (_resolutionChannel is not { } channel || !ReferenceEquals(channel, VM.SelectedChannel))
        {
            return;
        }


        if (CustomResolutionEditor.Visibility == Visibility.Visible)
        {
            if (!TryReadResolutionDimension(CustomResolutionWidthBox, "宽度", RdpResolutions.MinWidth, RdpResolutions.MaxWidth, out var width)
                || !TryReadResolutionDimension(CustomResolutionHeightBox, "高度", RdpResolutions.MinHeight, RdpResolutions.MaxHeight, out var height))
            {
                return;
            }

            channel.DesktopWidth = width;
            channel.DesktopHeight = height;
        }

        if (!await VM.SaveChannelAsync(channel) || !IsLoaded)
        {
            return;
        }

        SyncChannelResolution();
        SyncChannelChrome();
        ShowSaveStatus();
    }

    private void SyncChannelResolution()
    {
        _resolutionChannel = VM.SelectedChannel;
        _syncingChannelResolution = true;
        try
        {
            ChannelResolutionBox.IsEnabled = _resolutionChannel is not null;
            ChannelResolutionBox.SelectedValue = _resolutionChannel is null ? null : VM.ChannelResolutionKey;
            UpdateCustomResolutionEditor();
        }
        finally
        {
            _syncingChannelResolution = false;
        }
    }

    private void OnChannelResolutionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingChannelResolution || _resolutionChannel is not { } channel
            || !ReferenceEquals(channel, VM.SelectedChannel) || ChannelResolutionBox.SelectedValue is not string key)
        {
            return;
        }

        if (key == RdpResolutions.CustomKey)
        {
            UpdateCustomResolutionEditor();
            return;
        }

        var dimensions = RdpResolutions.Parse(key);
        channel.DesktopWidth = dimensions.Width;
        channel.DesktopHeight = dimensions.Height;
        SyncChannelResolution();
    }

    private void UpdateCustomResolutionEditor()
    {
        CustomResolutionError.Visibility = Visibility.Collapsed;
        if (_resolutionChannel is not { } channel || ChannelResolutionBox.SelectedValue is not RdpResolutions.CustomKey)
        {
            CustomResolutionEditor.Visibility = Visibility.Collapsed;
            return;
        }

        var (width, height) = channel.DesktopWidth > 0 && channel.DesktopHeight > 0
            ? (channel.DesktopWidth, channel.DesktopHeight)
            : (RdpResolutions.DefaultWidth, RdpResolutions.DefaultHeight);
        CustomResolutionWidthBox.Text = width.ToString(CultureInfo.InvariantCulture);
        CustomResolutionHeightBox.Text = height.ToString(CultureInfo.InvariantCulture);
        CustomResolutionEditor.Visibility = Visibility.Visible;
    }

    private void OnCustomResolutionTextChanged(object sender, TextChangedEventArgs e)
    {
        CustomResolutionError.Visibility = Visibility.Collapsed;
        if (!_syncingChannelResolution && _resolutionChannel is { } row && ReferenceEquals(row, VM.SelectedChannel) &&
            CustomResolutionEditor.Visibility == Visibility.Visible && int.TryParse(CustomResolutionWidthBox.Text, out int width) &&
            int.TryParse(CustomResolutionHeightBox.Text, out int height) &&
            width is >= RdpResolutions.MinWidth and <= RdpResolutions.MaxWidth && height is >= RdpResolutions.MinHeight and <= RdpResolutions.MaxHeight)
        { row.DesktopWidth = width; row.DesktopHeight = height; }
    }

    private bool TryReadResolutionDimension(TextBox input, string label, int min, int max, out int value)
    {
        if (int.TryParse(input.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value)
            && value >= min && value <= max)
        {
            return true;
        }

        CustomResolutionError.Text = $"{label}须为 {min}–{max} 之间的整数。";
        CustomResolutionError.Visibility = Visibility.Visible;
        input.Focus(FocusState.Programmatic);
        return false;
    }

    private readonly Yomori.Helpers.ViewMotion _saveStatusMotion = new();

    private void ShowSaveStatus()
    {
        _saveStatusTimer?.Stop();
        SaveStatusText.Text = $"已保存 {DateTime.Now:HH:mm}";
        SaveStatusText.Visibility = Visibility.Visible;
        _saveStatusMotion.Show(SaveStatusText);
        _saveStatusTimer = DispatcherQueue.CreateTimer();
        _saveStatusTimer.Interval = TimeSpan.FromSeconds(2);
        _saveStatusTimer.IsRepeating = false;
        _saveStatusTimer.Tick += (timer, _) =>
        {
            timer.Stop();
            SaveStatusText.Visibility = Visibility.Collapsed;
        };
        _saveStatusTimer.Start();
    }

    private async void OnConfirmAdminGrant(object sender, RoutedEventArgs e)
    {
        await VM.GrantChannelAsync();
        if (IsLoaded) ReloadLocalUsers();
    }

    private async void OnControlLockChanged(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch { IsLoaded: true } toggle || VM.SelectedChannel is not { } channel ||
            toggle.IsOn == channel.AllInputLocked || VM.ChannelBusy) return;
        await VM.ChangeChannelLockAsync(channel, toggle.IsOn);
        if (IsLoaded && VM.SelectedChannel is { } current) toggle.IsOn = current.AllInputLocked;
    }

    private void OnChannelFieldLostFocus(object sender, RoutedEventArgs e)
    {
        // 目标主机：把环回写法当场纠正成 127.0.0.2 并回显。
        // 只靠 Host 的 setter 不够 —— 用户原本就填着 127.0.0.2 时手打 127.0.0.1，
        // 归一化结果与原值相等，SetProperty 认为没变化、不会通知绑定，框里会一直留着 127.0.0.1。
        if (ReferenceEquals(sender, ChannelHostBox))
        {
            var canonical = RdpTargets.Normalize(ChannelHostBox.Text);
            if (!string.Equals(ChannelHostBox.Text, canonical, StringComparison.Ordinal))
            {
                ChannelHostBox.Text = canonical;
            }

            if (VM.SelectedChannel is { } current)
            {
                current.Host = canonical;
            }
        }


        SyncChannelChrome();

        // 主机在「本机 ↔ 远程」之间切换时，账户下拉的来源要跟着变（远程主机上没有本机账户）
        ApplyLocalUserItems();
    }

    /// <summary>把该通道的主机填回本机环回别名（127.0.0.2 —— RDP 客户端不接受自连 127.0.0.1）。</summary>
    private void OnUseLocalHost(object sender, RoutedEventArgs e)
    {
        var channel = VM.SelectedChannel;
        if (channel is null)
        {
            return;
        }

        channel.Host = RdpTargets.MstscLoopbackAlias;
        ChannelHostBox.Text = channel.Host;


        SyncChannelChrome();
        ApplyLocalUserItems();
    }

    private async void OnOpenChannelBridgeFolder(object sender, RoutedEventArgs e) => await VM.OpenChannelBridgeAsync();
    private async void OnSaveChannelCredential(object sender, RoutedEventArgs e)
    {
        var password = ChannelPasswordInput.Password;
        ChannelPasswordInput.Password = string.Empty;
        await VM.UpdateCredentialAsync(password);
    }
    private async void OnClearChannelCredential(object sender, RoutedEventArgs e)
    {
        ChannelPasswordInput.Password = string.Empty;
        await VM.UpdateCredentialAsync(null);
    }

    /// <summary>跳到任务执行页 —— 那边才是"哪条通道跑哪些任务"的地方（本页只管配通道）。</summary>
    private void OnOpenTasks(object sender, RoutedEventArgs e) => VM.Navigate("daily-orchestration");
}
