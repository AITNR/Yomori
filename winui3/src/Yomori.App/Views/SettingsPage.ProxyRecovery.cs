using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Helpers;
using Yomori.Services;

namespace Yomori.Views;

public sealed partial class SettingsPage
{
    private bool _checkingProxyRecovery;

    private async void OnResetProxy(object sender, RoutedEventArgs args)
    {
        var generation = _loadGeneration;
        if (_checkingProxyRecovery || !IsCurrentLoad(generation)) return;
        if (_proxyDraft) { SetProxyHint("请先处理尚未保存的代理地址。"); return; }
        _checkingProxyRecovery = true;
        try
        {
            async Task<(bool Accepted, string? Value)> InputAsync()
            {
                if (!IsCurrentLoad(generation)) return (false, null);
                var field = new PasswordBox { PlaceholderText = "协议://用户名:密码@主机:端口", MaxLength = 1280 };
                var panel = new StackPanel { Spacing = 8 };
                panel.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap,
                    Text = "输入完整地址。即使地址相同也请重新填写。无需认证时只填地址，原认证将清除。" });
                panel.Children.Add(field);
                var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "重新设置代理", Content = panel,
                    PrimaryButtonText = "使用输入的地址", SecondaryButtonText = "清空地址和认证", CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close };
                try
                {
                    var choice = await DialogHelper.ShowAsync(dialog);
                    if (!IsCurrentLoad(generation)) return (false, null);
                    return choice switch
                    {
                        ContentDialogResult.Primary => (true, field.Password.Trim()),
                        ContentDialogResult.Secondary => (true, null),
                        _ => (false, null)
                    };
                }
                finally { field.Password = ""; }
            }
            var message = await VM.ResetProxyAsync(InputAsync, async detail => IsCurrentLoad(generation) &&
                await ConfirmHostSettingsAsync("确认重设并恢复联网？", detail) && IsCurrentLoad(generation));
            if (message != null && IsCurrentLoad(generation)) await DialogHelper.ShowMessageAsync("重新设置代理", message);
        }
        catch (Exception error)
        {
            if (IsCurrentLoad(generation))
            {
                FailureLog.Write("settings.ui-proxy-reset", code: error.HResult, localOnly: true, coalesce: true);
                SetProxyHint("重设结果尚未核实，请重新核对。");
            }
        }
        finally { _checkingProxyRecovery = false; }
    }

    private async void OnCheckProxyRecovery(object sender, RoutedEventArgs args)
    {
        var generation = _loadGeneration;
        if (_checkingProxyRecovery || !IsCurrentLoad(generation)) return;
        _checkingProxyRecovery = true;
        try
        {
            var message = await VM.CheckProxyRecoveryAsync(async detail => IsCurrentLoad(generation) &&
                await ConfirmHostSettingsAsync("处理上次代理更改？", detail) && IsCurrentLoad(generation));
            if (message != null && IsCurrentLoad(generation)) await DialogHelper.ShowMessageAsync("代理设置核对", message);
        }
        catch (Exception error)
        {
            if (IsCurrentLoad(generation))
            {
                FailureLog.Write("settings.proxy-recovery-check", code: error.HResult, localOnly: true, coalesce: true);
                SetProxyHint("代理设置尚未核实，请稍后重新核对。");
            }
        }
        finally { _checkingProxyRecovery = false; }
    }
}
