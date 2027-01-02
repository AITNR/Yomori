using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.ViewModels;

namespace Yomori.Views;

public sealed partial class RdpChannelPage
{
    private async void OnReviewGraphicsInviteClicked(object sender, RoutedEventArgs e)
    {
        if (!_pageAlive || !IsLoaded || _lifetime == null || XamlRoot == null) return;
        if (VM is not IGraphicsInvitePage page)
        {
            VM.AppendLog("当前后台不支持核对外部连接。");
            return;
        }

        using var scope = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        void Leave(object _, RoutedEventArgs args) => scope.Cancel();
        Unloaded += Leave;
        try { await page.ReviewGraphicsInviteAsync(_channelId, XamlRoot, scope.Token); }
        finally { Unloaded -= Leave; }
    }
}
