// -*- coding: utf-8 -*-
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Yomori.Services;

namespace Yomori.Views.Controls;

/// <summary>
/// 渐进式披露（Progressive Disclosure）问号气泡组件：
/// 默认点击查看。设置页显式启用悬停阅读，键盘和触屏仍可打开详细卡片。
/// </summary>
public sealed partial class HelpTip : UserControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title),
        typeof(string),
        typeof(HelpTip),
        new PropertyMetadata(string.Empty, OnContentChanged));

    public static readonly DependencyProperty BodyProperty = DependencyProperty.Register(
        nameof(Body),
        typeof(string),
        typeof(HelpTip),
        new PropertyMetadata(string.Empty, OnContentChanged));

    private readonly FlyoutBase _details;
    private ToolTip? _tip;
    private DispatcherQueueTimer? _previewTimer;
    private readonly List<(UIElement Element, long Token)> _visibilityWatch = new();
    private bool _mouseClick;

    public HelpTip()
    {
        InitializeComponent();
        _details = TriggerButton.Flyout;
        TriggerButton.AddHandler(PointerPressedEvent, new PointerEventHandler((_, e) =>
            _mouseClick = e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse), true);
        TriggerButton.PreviewKeyDown += (_, _) => _mouseClick = false;
        TriggerButton.AddHandler(PointerCanceledEvent, new PointerEventHandler((sender, e) =>
        {
            if (ShowOnHover) OnPointerExited(sender, e);
        }), true);
        SyncText();
    }

    public bool ShowOnHover
    {
        get => _tip is not null;
        set
        {
            if (value == ShowOnHover) return;
            _mouseClick = false;
            if (value)
            {
                TriggerButton.Flyout = null;
                // WinUI 手动打开 ToolTip 也需要宿主。问号文字不参与命中，避免系统再计时。
                ToolTipService.SetToolTip(TriggerButton, null);
                PreviewOwner.IsHitTestVisible = false;
                _tip = new ToolTip { MaxWidth = 340, PlacementTarget = TriggerButton };
                ToolTipService.SetToolTip(PreviewOwner, _tip);
                TriggerButton.Click += OnActivateHelp;
                Unloaded += OnHelpUnloaded;
            }
            else
            {
                ClosePreview();
                TriggerButton.Click -= OnActivateHelp;
                Unloaded -= OnHelpUnloaded;
                ToolTipService.SetToolTip(PreviewOwner, null);
                PreviewOwner.IsHitTestVisible = true;
                _tip = null;
                ToolTipService.SetToolTip(TriggerButton, "点击查看说明");
                TriggerButton.Flyout = _details;
            }
            SyncText();
        }
    }

    private void OnActivateHelp(object sender, RoutedEventArgs e)
    {
        // 鼠标不打开需要额外关闭的浮层；触屏轻点、键盘激活仍能阅读和复制。
        if (_mouseClick)
        {
            _mouseClick = false;
            return;
        }
        ClosePreview();
        _details.ShowAt(TriggerButton);
    }

    private void OnHelpUnloaded(object sender, RoutedEventArgs e)
    {
        _mouseClick = false;
        ClosePreview();
        _details.Hide();
    }

    private void ClosePreview()
    {
        if (_previewTimer is { } timer)
        {
            _previewTimer = null;
            timer.Tick -= OnPreviewTick;
            timer.Stop();
        }
        foreach (var (element, token) in _visibilityWatch)
            element.UnregisterPropertyChangedCallback(VisibilityProperty, token);
        _visibilityWatch.Clear();
        if (_tip is { IsOpen: true }) _tip.IsOpen = false;
    }

    private void OnPreviewVisibilityChanged(DependencyObject sender, DependencyProperty property)
    {
        if (sender is UIElement { Visibility: Visibility.Collapsed }) ClosePreview();
    }

    private void OnPreviewTick(DispatcherQueueTimer timer, object args)
    {
        if (!ReferenceEquals(timer, _previewTimer)) return;
        _previewTimer = null;
        timer.Tick -= OnPreviewTick;
        if (_tip is not { } tip || _details.IsOpen || !TriggerButton.IsLoaded ||
            !TriggerButton.IsPointerOver || TriggerButton.XamlRoot is not { } root ||
            _visibilityWatch.Any(w => w.Element.Visibility != Visibility.Visible) ||
            (string.IsNullOrWhiteSpace(Title) && string.IsNullOrWhiteSpace(Body)))
        {
            ClosePreview();
            return;
        }

        try
        {
            tip.XamlRoot ??= root;
            tip.IsOpen = true;
        }
        catch (Exception error)
        {
            FailureLog.Write("help-tip.open-preview", error, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            ClosePreview();
        }
    }

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string Body
    {
        get => (string)GetValue(BodyProperty);
        set => SetValue(BodyProperty, value);
    }

    private static void OnContentChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is HelpTip tip)
        {
            tip.SyncText();
        }
    }

    private void SyncText()
    {
        if (TitleText is null || BodyText is null || TitleRow is null)
        {
            return;
        }

        var hasTitle = !string.IsNullOrWhiteSpace(Title);
        TitleRow.Visibility = hasTitle ? Visibility.Visible : Visibility.Collapsed;
        TitleText.Text = Title ?? string.Empty;
        BodyText.Text = Body ?? string.Empty;
        if (_tip is not null)
        {
            _tip.Content = new TextBlock
            {
                Text = hasTitle ? $"{Title}\n{Body}" : Body,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 308,
            };
            AutomationProperties.SetHelpText(TriggerButton, Body ?? string.Empty);
            if (!hasTitle && string.IsNullOrWhiteSpace(Body)) ClosePreview();
        }
        if (TriggerButton is not null && hasTitle)
        {
            AutomationProperties.SetName(TriggerButton, Title + "说明");
        }
    }

    private void OnPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        TriggerButton.Opacity = 1.0;
        if (_tip is null || e.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse ||
            _details.IsOpen || _previewTimer is not null || _tip.IsOpen) return;

        // 设置分类只折叠父面板，不一定触发 Unloaded。仅在等待或显示时监听祖先。
        for (DependencyObject? node = TriggerButton; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is UIElement element)
            {
                var token = element.RegisterPropertyChangedCallback(VisibilityProperty, OnPreviewVisibilityChanged);
                _visibilityWatch.Add((element, token));
            }
        }
        _previewTimer = DispatcherQueue.CreateTimer();
        _previewTimer.Interval = TimeSpan.FromMilliseconds(250);
        _previewTimer.IsRepeating = false;
        _previewTimer.Tick += OnPreviewTick;
        _previewTimer.Start();
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        ClosePreview();
        TriggerButton.Opacity = 0.62;
    }
}
