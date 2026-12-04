using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Models;

namespace Yomori.Views.Controls;

/// <summary>
/// 隔离 <c>DataTemplate</c> 内 <c>x:Bind</c> 容器复用与真实用户拨动：
/// <para>
/// WinUI 3 的 <c>ListView</c> 在移动/重排（<c>Move</c> 或 <c>Clear+Add</c>）复用行容器时，
/// <c>IDataTemplateExtension.ProcessBindings</c> 会先于子元素 <c>FrameworkElement.DataContext</c> 更新，
/// 直接改写 <see cref="ToggleSwitch.IsOn"/> 并同步触发 <see cref="ToggleSwitch.Toggled"/>。
/// 若事件处理器此时读取尚未跟上的旧 <c>DataContext</c>，就会把新行的 <c>Enabled=true</c>（例如相邻已开启任务或固定开启的「收尾」项）
/// 串写回刚被移走的已关闭任务并触发落盘。
/// </para>
/// <para>
/// 通过附加属性 <see cref="ModelProperty"/> 与 <see cref="IsOnProperty"/> 承接 <c>x:Bind</c> 写入并在同步期间置位
/// <see cref="GetIsSyncing"/>，让 <c>Toggled</c> 仅响应用户的真实点击或键盘切换。
/// </para>
/// </summary>
public static class SafeToggle
{
    public static readonly DependencyProperty ModelProperty =
        DependencyProperty.RegisterAttached(
            "Model",
            typeof(object),
            typeof(SafeToggle),
            new PropertyMetadata(null, OnModelChanged));

    public static readonly DependencyProperty IsOnProperty =
        DependencyProperty.RegisterAttached(
            "IsOn",
            typeof(bool),
            typeof(SafeToggle),
            new PropertyMetadata(false, OnIsOnChanged));

    private static readonly DependencyProperty IsSyncingProperty =
        DependencyProperty.RegisterAttached(
            "IsSyncing",
            typeof(bool),
            typeof(SafeToggle),
            new PropertyMetadata(false));

    public static object? GetModel(DependencyObject element) => element.GetValue(ModelProperty);

    public static void SetModel(DependencyObject element, object? value) => element.SetValue(ModelProperty, value);

    public static bool GetIsOn(DependencyObject element) => (bool)element.GetValue(IsOnProperty);

    public static void SetIsOn(DependencyObject element, bool value) => element.SetValue(IsOnProperty, value);

    public static bool GetIsSyncing(DependencyObject element) => (bool)element.GetValue(IsSyncingProperty);

    /// <summary>解析行内开关当前绑定的数据项（优先取 <c>x:Bind</c> 实时写入的 <see cref="ModelProperty"/>）。</summary>
    public static T? ResolveModel<T>(ToggleSwitch toggle) where T : class =>
        toggle.GetValue(ModelProperty) as T ?? toggle.DataContext as T;

    /// <summary>用户真实拨动被接受后，同步附加属性缓存，避免后续复用到同值项时漏触发回写。</summary>
    public static void SyncFromControl(ToggleSwitch toggle)
    {
        toggle.SetValue(IsSyncingProperty, true);
        try
        {
            toggle.SetValue(IsOnProperty, toggle.IsOn);
        }
        finally
        {
            toggle.SetValue(IsSyncingProperty, false);
        }
    }

    /// <summary>在不触发业务 <c>Toggled</c> 写回的前提下，把开关视觉状态恢复为指定值。</summary>
    public static void SetSilently(ToggleSwitch toggle, bool value)
    {
        toggle.SetValue(IsSyncingProperty, true);
        try
        {
            toggle.SetValue(IsOnProperty, value);
            if (toggle.IsOn != value)
            {
                toggle.IsOn = value;
            }
        }
        finally
        {
            toggle.SetValue(IsSyncingProperty, false);
        }
    }

    private static void OnModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ToggleSwitch toggle)
        {
            return;
        }

        var enabled = e.NewValue switch
        {
            TaskConfig task => task.Enabled,
            ChannelScope scope => scope.Enabled,
            SubtaskConfig subtask => subtask.Enabled,
            _ => (bool?)null,
        };

        if (enabled is { } target)
        {
            SetSilently(toggle, target);
        }
    }

    private static void OnIsOnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ToggleSwitch toggle || e.NewValue is not bool target)
        {
            return;
        }

        if (toggle.IsOn == target)
        {
            return;
        }

        toggle.SetValue(IsSyncingProperty, true);
        try
        {
            toggle.IsOn = target;
        }
        finally
        {
            toggle.SetValue(IsSyncingProperty, false);
        }
    }
}
