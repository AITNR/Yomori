using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Yomori.ViewModels;

namespace Yomori.Views;

public sealed partial class RdpMultiViewPage
{
    private bool _loggingOff;
    private (string Id, MainViewModel.ConnectedSurfaceTarget Target)[] _logoffTargets = [];

    private void RefreshLogoffButton(IReadOnlyList<string> ids)
    {
        _logoffTargets = _loggingOff ? [] : ids.Select(id => (Id: id, Target: VM.GetConnectedSurfaceTarget(id)))
            .Where(item => item.Target is not null).Select(item => (item.Id, item.Target!)).ToArray();
        var count = _logoffTargets.Length;
        var label = _loggingOff ? "正在注销…" : count > 1 ? "注销全部" : "注销";
        LogoffButton.Content = label;
        AutomationProperties.SetName(LogoffButton, label);
        LogoffButton.IsEnabled = count > 0;
    }

    private async void OnLogoffClicked(SplitButton sender, SplitButtonClickEventArgs e)
        => await LogoffChannelsAsync(_logoffTargets);

    private void OnLogoffMenuOpening(object sender, object e)
    {
        if (sender is not MenuFlyout menu) return;
        menu.Items.Clear();
        foreach (var id in VM.SurfaceGridChannelIds)
        {
            if (VM.GetConnectedSurfaceTarget(id) is not { } target) continue;
            var item = new MenuFlyoutItem { Text = $"{VM.ChannelDisplayName(id)} · {target.User}@{target.Host}" };
            item.Click += async (_, _) => await LogoffChannelsAsync([(id, target)]);
            menu.Items.Add(item);
        }
    }

    private async Task LogoffChannelsAsync(IReadOnlyList<(string Id, MainViewModel.ConnectedSurfaceTarget Target)> targets)
    {
        if (_loggingOff || !_pageAlive) return;
        _loggingOff = true;
        RefreshLogoffButton(VM.SurfaceGridChannelIds);
        try
        {
            await VM.LogoffConnectedSurfacesAsync(targets);
        }
        finally
        {
            _loggingOff = false;
            if (_pageAlive) LayoutSurfaces();
        }
    }
}
