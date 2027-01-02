using System;
using System.Collections.Generic;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Views;

public sealed partial class RdpMultiViewPage
{
    private readonly Dictionary<RdpSurfaceCell, RdpFullScreenCoordinator> _embeddedFullScreens = new();
    private MstscaxFullScreenCoordinator? _nativeFullScreen;
    private string? _nativeFullScreenChannel;

    private void OnCellFullScreen(object? sender, string channelId)
    {
        if (!_pageAlive || sender is not RdpSurfaceCell cell || channelId.Length == 0) return;
        if (VM.IsMstscaxCaptureMode)
        {
            MstscaxCaptureWindow.Show(channelId, cell.CaptureView, fullScreen: true, OnSurfaceRefreshRequested);
        }
        else if (VM.IsMstscaxMode)
        {
            EnterNativeFullScreen(channelId);
        }
        else if (VM.IsEmbeddedMode)
        {
            if (cell.CurrentClient?.State == RdpClientState.Connected)
                _embeddedFullScreens[cell].Toggle();
        }
        else
        {
            if (!MstscWindowPreview.EnterFullScreen(VM.GetMultiViewMstscWindow(channelId, reportUnavailable: true), channelId))
                VM.AppendLog($"[通道：{VM.ChannelDisplayName(channelId)}] 无法切换远程桌面窗口到全屏。");
        }
    }

    private void EnterNativeFullScreen(string channelId)
    {
        _nativeFullScreen?.Exit();
        if (_nativeFullScreen?.IsFullScreen == true) return;
        if (VM.GetMstscaxSurface(channelId) is not { State: MstscaxSurfaceState.Connected } surface ||
            !VM.SetMstscaxFullScreenInput(channelId, true)) return;

        _nativeFullScreenChannel = channelId;
        _nativeFullScreen = new MstscaxFullScreenCoordinator(VM.AppendLog, entered =>
        {
            if (entered) return;
            _nativeFullScreenChannel = null;
            VM.SetMstscaxFullScreenInput(channelId, false);
            surface.InvalidateBoundsCache();
            _hostRectCache.Remove(channelId);
            if (_pageAlive) LayoutSurfaces();
        });
        if (_nativeFullScreen.Enter(surface.HostHwnd, surface.DesktopWidth, surface.DesktopHeight, surface, channelId)) return;

        _nativeFullScreenChannel = null;
        VM.SetMstscaxFullScreenInput(channelId, false);
    }

    internal void CloseCellFullScreens()
    {
        _nativeFullScreen?.Exit();
        foreach (var coordinator in _embeddedFullScreens.Values) coordinator.Exit();
    }
}
