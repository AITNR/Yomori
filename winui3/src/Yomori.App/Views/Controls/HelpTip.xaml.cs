// -*- coding: utf-8 -*-
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Yomori.Views.Controls;

/// <summary>
/// 渐进式披露（Progressive Disclosure）问号气泡组件：
/// 平时仅显示 20×20 克制小问号，点击弹出圆角卡片气泡展示详细说明，彻底消除页面大段说明文字。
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

    public HelpTip()
    {
        InitializeComponent();
        SyncText();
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
        TriggerButton.Opacity = 0.62;
    }
}
