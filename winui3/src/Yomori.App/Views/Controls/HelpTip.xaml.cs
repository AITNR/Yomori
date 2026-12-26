// -*- coding: utf-8 -*-
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Controls.Primitives;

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
    private bool _mouseClick;

    public HelpTip()
    {
        InitializeComponent();
        _details = TriggerButton.Flyout;
        TriggerButton.AddHandler(PointerPressedEvent, new PointerEventHandler((_, e) =>
            _mouseClick = e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse), true);
        TriggerButton.PreviewKeyDown += (_, _) => _mouseClick = false;
        SyncText();
    }

    public bool ShowOnHover
    {
        get => _tip is not null;
        set
        {
            if (value == ShowOnHover) return;
            if (value)
            {
                TriggerButton.Flyout = null;
                _tip = new ToolTip { MaxWidth = 340 };
                ToolTipService.SetToolTip(TriggerButton, _tip);
                TriggerButton.Click += OnActivateHelp;
                Unloaded += OnHelpUnloaded;
            }
            else
            {
                ClosePreview();
                TriggerButton.Click -= OnActivateHelp;
                Unloaded -= OnHelpUnloaded;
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
        ClosePreview();
        _details.Hide();
    }

    private void ClosePreview()
    {
        _mouseClick = false;
        if (_tip is not null) _tip.IsOpen = false;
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
        }
        if (TriggerButton is not null && hasTitle)
        {
            AutomationProperties.SetName(TriggerButton, Title + "说明");
        }
    }

    private void OnPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        TriggerButton.Opacity = 1.0;
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        ClosePreview();
        TriggerButton.Opacity = 0.62;
    }
}
