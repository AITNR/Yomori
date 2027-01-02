using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Yomori.ViewModels;
using FailureLog = global::Yomori.Services.FailureLog;

namespace Yomori;

public sealed partial class MainWindow
{
    private bool _headerDrive;
    private bool LocalSharing => VM.SkyBusy;
    private string? _driveChannel;
    private Guid _driveEpoch;

    private void AddSkydiveChoice()
    {
        if (!VM.SkySettings.Enabled) return;
        var generation = _channelFlyoutGeneration;
        var item = new Button
        {
            Content = (_headerDrive ? "✓　" : "　　") + "Skydive",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0), IsEnabled = App.Session.Connected && !StartBlocked
        };
        AutomationProperties.SetName(item, _headerDrive ? "Skydive，已选择" : "Skydive");
        item.Click += (_, _) =>
        {
            CurrentChannelFlyout.Hide();
            if (generation == _channelFlyoutGeneration && VM.SkySettings.Enabled && !_exiting) SetDriveHeader(true);
        };
        CurrentChannelFlyoutPanel.Children.Add(item);
    }
    private void SetDriveHeader(bool enabled)
    {
        if (!enabled) VM.StopSky();
        _headerDrive = enabled;
        UpdateCurrentChannelButton();
        SyncHeaderRunVisibility();
        UpdateHeaderSpace();
    }
    private void InitializeDriveHeader()
    {
        DriveTargetFlyout.Opening += (_, _) =>
        {
            DriveChoices.Children.Clear();
            var basis = VM.SkyBasis;
            foreach (var channel in VM.SkyChannels.Where(c => c.Enabled).OrderByDescending(c => c.Id == VM.SkyMainChannel))
            {
                var id = channel.Id;
                var button = new Button { Content = channel.DisplayName, HorizontalAlignment = HorizontalAlignment.Stretch,
                    IsEnabled = !VM.AllInputLocked(id) && !VM.SkyBusy };
                button.Click += (_, _) =>
                {
                    DriveTargetFlyout.Hide();
                    if (basis == null || VM.SkyBasis != basis || VM.AllInputLocked(id) || VM.SkyBusy) return;
                    VM.StopSky();
                    _driveChannel = id;
                    _driveEpoch = basis.Epoch;
                    RefreshDriveHeader();
                    if (App.PageModels.GraphicsControl(id) == null) NavigateTo(ChannelTagPrefix + id);
                };
                DriveChoices.Children.Add(button);
            }
            if (DriveChoices.Children.Count == 0) DriveChoices.Children.Add(new TextBlock { Text = "没有可用的本机通道。" });
        };
        DriveStart.Click += async (_, _) => await RunDriveAsync(inspect: false);
        DriveInspect.Click += async (_, _) => await RunDriveAsync(inspect: true);
        DriveStop.Click += (_, _) => VM.StopSky();
    }
    private async Task RunDriveAsync(bool inspect)
    {
        if (!_headerDrive || _driveChannel is not { } id || _driveEpoch != VM.SkyBasis?.Epoch ||
            VM.SkyBusy || VM.IsRunning || StartBlocked || VM.AllInputLocked(id)) return;
        try
        {
            if (App.PageModels.GraphicsControl(id) == null)
            {
                if (_currentTag != ChannelTagPrefix + id) NavigateTo(ChannelTagPrefix + id);
                else await VM.OpenSkyGraphicsAsync(id);
                App.PageModels.ShowMessage("请等待单路直传画面就绪，再确认开始 Skydive。");
                return;
            }
            if (inspect) await VM.InspectSkyAsync(id);
            else await VM.StartSkyAsync(id);
        }
        catch (Exception error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.window.skydive.1b2ea6df", handledRoute: true);
            ShowHostFailure("window.skydive", error, "未能确认 Skydive 状态，请检查连接和授权。");
        }
        finally { if (!_windowSubscriptionsClosed) RefreshDriveHeader(); }
    }
    private void RefreshDriveHeader()
    {
        if (!_headerDrive || _windowSubscriptionsClosed) return;
        if (!VM.SkySettings.Enabled || !App.Session.Connected)
        {
            VM.StopSky();
            _driveChannel = null;
            _headerDrive = false;
            UpdateCurrentChannelButton();
            return;
        }
        var selected = VM.SkyChannels.FirstOrDefault(c => c.Enabled && c.Id == _driveChannel);
        if (selected == null || _driveEpoch != VM.SkyBasis?.Epoch || VM.AllInputLocked(selected.Id))
        {
            VM.StopSky();
            _driveChannel = null;
            selected = null;
        }
        DriveTargetLabel.Text = selected?.DisplayName ?? "选目标";
        DriveScopeLabel.Text = "";
        DriveProgress.Text = VM.SkyBusy ? "共享中" : selected == null ? "请选择通道" :
            App.PageModels.GraphicsControl(selected.Id) == null ? "等待直传" : "已连接";
        DriveTargetButton.Visibility = VM.SkyBusy ? Visibility.Collapsed : Visibility.Visible;
        DriveStop.Visibility = VM.SkyBusy ? Visibility.Visible : Visibility.Collapsed;
        DriveStart.IsEnabled = DriveInspect.IsEnabled = selected != null && !VM.SkyBusy && !VM.IsRunning && !StartBlocked;
    }
}
