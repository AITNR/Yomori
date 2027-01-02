// -*- coding: utf-8 -*-
using System;
using System.Threading.Tasks;
using Yomori.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Views;

public sealed partial class InitWizardDialog : ContentDialog
{
    private InitWizardController? _controller;
    private bool _busy, _saving, _replay, _privacyPolicyLoaded;
    private readonly string _diagnosticId = Guid.NewGuid().ToString("N")[..12];
    private readonly ViewMotion _stepMotion = new();
    private string? _visibleStep;

    private readonly Ellipse[] _stepDots;
    private readonly FontIcon[] _stepChecks;
    private readonly Rectangle[] _stepLines;
    public event Action? Completed;

    public InitWizardDialog()
    {
        InitializeComponent();
        Unloaded += (_, _) => _stepMotion.Stop();

        _stepDots = new[] { WizardStepDot0, WizardStepDot1, WizardStepDot2, WizardStepDot3, WizardStepDot4 };
        _stepChecks = new[] { WizardStepCheck0, WizardStepCheck1, WizardStepCheck2, WizardStepCheck3, WizardStepCheck4 };
        _stepLines = new[] { WizardStepLine0, WizardStepLine1, WizardStepLine2, WizardStepLine3 };

        // 欢迎页 logo：unpackaged 运行时 XAML 的 ms-appx 取不到 exe 同级 assets，
        // 必须像 MainWindow 标题栏那样走绝对路径。缺图不阻止启动。
        try
        {
            var logoPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "logo.png");
            if (System.IO.File.Exists(logoPath))
            {
                WelcomeLogo.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(
                    new Uri(logoPath, UriKind.Absolute));
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("init-wizard.load-logo", error, _diagnosticId, level: FailureLog.Level.Warning);
        }

        Closing += (_, args) =>
        {
            // Once a settings write has been issued, wait for the authoritative reply.
            if (_saving) { args.Cancel = true; return; }
            _controller?.Dispose();
        };
        Unloaded += (_, _) => _controller?.Dispose();
    }

    public void Start(bool replay = false)
    {
        if (_controller != null) return;
        _replay = replay;
        _controller = new InitWizardController(App.Wizard);
        CloseHintText.Visibility = replay ? Visibility.Collapsed : Visibility.Visible;
        PrivacyPolicyExpander.Content = PrivacyPolicyView.CreateContent(out _privacyPolicyLoaded, _diagnosticId);
        PrivacyPolicyExpander.IsExpanded = !_privacyPolicyLoaded;
        ShowStep(InitWizardPlan.WelcomeId);
    }

    private void UpdateStepBar(string step)
    {
        var index = step switch
        {
            InitWizardPlan.WelcomeId => 0,
            InitWizardPlan.RdpConfirmId => 1,
            InitWizardPlan.DetectId => 2,
            InitWizardPlan.IniId => 3,
            InitWizardPlan.DoneId => 4,
            _ => -1,
        };

        var accent = (Brush)Application.Current.Resources["YomoriUiAccentBrush"];
        var success = (Brush)Application.Current.Resources["YomoriSuccessBrush"];
        var idle = (Brush)Application.Current.Resources["YomoriSurface2Brush"];

        for (var i = 0; i < _stepDots.Length; i++)
        {
            var done = index >= 0 && i < index;
            var active = index == i;
            _stepDots[i].Fill = done ? success : active ? accent : idle;
            _stepChecks[i].Visibility = done ? Visibility.Visible : Visibility.Collapsed;
            if (i < _stepLines.Length)
            {
                _stepLines[i].Fill = index >= 0 && i < index ? success : idle;
            }
        }
    }

    // ---- 步骤切换 ----
    private void ShowStep(string step)
    {
        var shouldAnimate = _visibleStep is not null && _visibleStep != step;
        _visibleStep = step;
        if (step == InitWizardPlan.WelcomeId)
        {
            RestoreWelcomeUploadChoice();
            TelemetrySaveErrorText.Visibility = Visibility.Collapsed;
        }
        UpdateStepBar(step);
        PageWelcome.Visibility = step == InitWizardPlan.WelcomeId ? Visibility.Visible : Visibility.Collapsed;
        PageRdpConfirm.Visibility = step == InitWizardPlan.RdpConfirmId ? Visibility.Visible : Visibility.Collapsed;
        PageDetect.Visibility = step == InitWizardPlan.DetectId ? Visibility.Visible : Visibility.Collapsed;
        PageIni.Visibility = step == InitWizardPlan.IniId ? Visibility.Visible : Visibility.Collapsed;
        PageDone.Visibility = step == InitWizardPlan.DoneId ? Visibility.Visible : Visibility.Collapsed;
        PageFailure.Visibility = Visibility.Collapsed;

        SubtitleText.Text = step switch
        {
            InitWizardPlan.WelcomeId => "第 1 步 · 欢迎",
            InitWizardPlan.RdpConfirmId => "第 2 步 · 确认变更",
            InitWizardPlan.DetectId => "第 3 步 · 自动初始化",
            InitWizardPlan.IniId => "第 3.5 步 · 补充配置",
            InitWizardPlan.DoneId => "第 4 步 · 完成",
            _ => "首次启动初始化",
        };

        // 跳过按钮只在「重新观看」模式显示；首次启动坚决不给跳过的入口
        SkipButton.Visibility = _replay ? Visibility.Visible : Visibility.Collapsed;

        // 欢迎页检查政策同意状态，下一页检查远程桌面变更确认状态。
        NextButton.Visibility = step == InitWizardPlan.WelcomeId || step == InitWizardPlan.RdpConfirmId
            ? Visibility.Visible
            : Visibility.Collapsed;
        FinishButton.Visibility = step == InitWizardPlan.DoneId ? Visibility.Visible : Visibility.Collapsed;

        if (step == InitWizardPlan.WelcomeId)
        {
            UpdateWelcomeConsent();
        }
        else if (step == InitWizardPlan.RdpConfirmId)
        {
            NextButton.IsEnabled = RdpChangeConfirm.IsOn;
        }
        if (step != InitWizardPlan.WelcomeId) SkipButton.IsEnabled = true;

        if (shouldAnimate)
        {
            FrameworkElement? panel = step switch
            {
                InitWizardPlan.WelcomeId => PageWelcome,
                InitWizardPlan.RdpConfirmId => PageRdpConfirm,
                InitWizardPlan.DetectId => PageDetect,
                InitWizardPlan.IniId => PageIni,
                InitWizardPlan.DoneId => PageDone,
                _ => null,
            };
            if (panel is not null) _stepMotion.Show(panel);
        }
    }

    private void ShowDone()
    {
        var view = _controller!.Basis;
        var policy = view.Profile!.Policy!;
        static string Flag(bool enabled) => enabled ? "已开启" : "已关闭";
        HostRightsText.Text = $"本机执行{Flag(view.CanRunLocal)}，通道代理{Flag(policy.AgentEnabled)}，" +
            $"图形{Flag(view.AllowGraphics)}，手动输入{Flag(view.AllowInput)}。完成引导不会增加这些权限。";
        ScheduleText.Text = view.Automatic
            ? "日历自动运行已开启。已授权的后台可按计划执行任务。仅退出界面不会停止后台。"
            : "日历自动运行已关闭。完成引导不会启动脚本。";
        FinishButton.Content = _replay ? "关闭引导" : view.Automatic ? "完成并允许按日历运行" : "完成引导";
        ShowStep(InitWizardPlan.DoneId);
    }

    private void ShowFailure(InitWizardFailureReport report)
    {
        _stepMotion.Stop();
        _visibleStep = null;
        PageWelcome.Visibility = Visibility.Collapsed;
        PageRdpConfirm.Visibility = Visibility.Collapsed;
        PageDetect.Visibility = Visibility.Collapsed;
        PageIni.Visibility = Visibility.Collapsed;
        PageDone.Visibility = Visibility.Collapsed;
        PageFailure.Visibility = Visibility.Visible;
        UpdateStepBar("failure");
        FailureTitle.Text = report.ExhaustedRetries > 0
            ? $"{InitWizardPlan.FailureTitle} · 已重试 {report.ExhaustedRetries} 次"
            : InitWizardPlan.FailureTitle;
        FailureLocation.Text = report.Location;
        FailureReason.Text = report.Reason;
        FailureDetails.Text = report.KeyDetails;
        FailureDetails.Visibility = string.IsNullOrWhiteSpace(report.KeyDetails) ? Visibility.Collapsed : Visibility.Visible;
        FailureRecommendation.Text = report.Recommendation;
        SubtitleText.Text = "初始化未完成";
        NextButton.Visibility = Visibility.Collapsed;
        FinishButton.Visibility = Visibility.Collapsed;  // 失败页不给「完成」（用户确认）
        SkipButton.Visibility = _replay ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSkipClick(object sender, RoutedEventArgs e)
    {
        if (!_replay || _saving) return;
        if (PageWelcome.Visibility == Visibility.Visible && PrivacyConsentCheckBox.IsChecked == true)
            ShowStep(InitWizardPlan.RdpConfirmId);
        else Hide();
    }

    private void RestoreWelcomeUploadChoice()
    {
        PrivacyConsentCheckBox.IsChecked = false;
        TelemetrySwitch.IsOn = _privacyPolicyLoaded && _controller?.Basis.Profile?.Policy?.UploadChoice == true;
    }

    private void OnPrivacyConsentChanged(object sender, RoutedEventArgs e)
    {
        if (NextButton is not null && PageWelcome.Visibility == Visibility.Visible) UpdateWelcomeConsent();
    }

    private void UpdateWelcomeConsent()
    {
        var agreed = _privacyPolicyLoaded && PrivacyConsentCheckBox.IsChecked == true;
        NextButton.IsEnabled = agreed;
        SkipButton.IsEnabled = agreed;
        TelemetrySwitch.IsEnabled = _privacyPolicyLoaded && agreed;
        if (!_privacyPolicyLoaded) TelemetrySwitch.IsOn = false;
    }

    private void OnRdpChangeToggled(object sender, RoutedEventArgs e)
    {
        if (PageRdpConfirm.Visibility == Visibility.Visible)
        {
            NextButton.IsEnabled = RdpChangeConfirm.IsOn;
        }
    }

    private async void OnNextClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _controller is not { Closed: false } controller) return;
        if (PageWelcome.Visibility == Visibility.Visible)
        {
            if (PrivacyConsentCheckBox.IsChecked != true || !_privacyPolicyLoaded) return;
            _saving = _busy = true;
            NextButton.IsEnabled = PrivacyConsentCheckBox.IsEnabled = TelemetrySwitch.IsEnabled = false;
            try
            {
                if (!await controller.ChooseAsync(TelemetrySwitch.IsOn)) throw new InvalidOperationException();
                if (!controller.Closed) ShowStep(InitWizardPlan.RdpConfirmId);
            }
            catch (Exception error)
            {
                if (controller.Closed) return;
                if (error is not OperationCanceledException { CancellationToken.IsCancellationRequested: true })
                    FailureLog.Write("init-wizard.save-choice", code: error.HResult, localOnly: true, coalesce: true);
                TelemetrySwitch.IsOn = App.Wizard.WizardSnapshot?.Profile?.Policy?.UploadChoice == true;
                TelemetrySaveErrorText.Text = "未能确认上报选择，请检查后台状态后重新打开引导。";
                TelemetrySaveErrorText.Visibility = Visibility.Visible;
            }
            finally
            {
                _saving = _busy = false;
                if (!controller.Closed && PageWelcome.Visibility == Visibility.Visible)
                {
                    PrivacyConsentCheckBox.IsEnabled = true;
                    UpdateWelcomeConsent();
                }
            }
        }
        else if (PageRdpConfirm.Visibility == Visibility.Visible && RdpChangeConfirm.IsOn)
            await RunSetupAsync(null);
    }

    private async Task RunSetupAsync(string? text)
    {
        if (_busy || !RdpChangeConfirm.IsOn || _controller is not { Closed: false } controller) return;
        _busy = true;
        ShowStep(InitWizardPlan.DetectId);
        StatusText.Text = "正在核对本机配置…";
        ProgressText.Text = "";
        try
        {
            var progress = new Progress<WizardProgress>(status =>
            {
                if (controller.Closed || _visibleStep != InitWizardPlan.DetectId) return;
                StatusText.Text = status.Message;
                ProgressText.Text = status.Total > 0 ? $"第 {status.Step}/{status.Total} 步" : "";
            });
            var result = await controller.RunAsync(text, progress);
            if (controller.Closed) return;
            if (result.State == "ready") ShowDone();
            else if (controller.CanSubmitIni)
            {
                IniVersionText.Text = InitWizardPlan.IniVersionLabel + result.Version;
                IniErrorText.Text = result.Message;
                IniErrorRow.Visibility = Visibility.Visible;
                ShowStep(InitWizardPlan.IniId);
            }
            else ShowFailure(new("本机检查", result.Message, "核对系统状态后重新确认。"));
        }
        catch (Exception error)
        {
            if (!controller.Closed)
            {
                if (error is not OperationCanceledException { CancellationToken.IsCancellationRequested: true })
                    FailureLog.Write("init-wizard.run-setup", code: error.HResult, localOnly: true, coalesce: true);
                ShowFailure(new("核对后台结果", "初始化结果尚未确认。", "请重新接入并核对原操作，勿重复提交。"));
            }
        }
        finally { _busy = false; }
    }

    private void OnGetIniClick(object sender, RoutedEventArgs e) =>
        _ = Launcher.LaunchUriAsync(new Uri(InitWizardPlan.GetIniUrl));

    private async void OnSubmitIniClick(object sender, RoutedEventArgs e)
    {
        if (_controller?.CanSubmitIni != true || _busy) return;
        if (string.IsNullOrWhiteSpace(IniBox.Text) || IniBox.Text.Length > 65536)
        {
            IniErrorText.Text = "请粘贴对应版本的配置，最多 65536 个字符。";
            IniErrorRow.Visibility = Visibility.Visible;
            return;
        }
        await RunSetupAsync(IniBox.Text);
    }

    private void OnRetryClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _controller is not { Closed: false }) return;
        RdpChangeConfirm.IsOn = false;
        ShowStep(InitWizardPlan.RdpConfirmId);
    }

    private void OnExitClick(object sender, RoutedEventArgs e)
    {
        if (!_saving) Hide();
    }

    private async void OnFinishClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _controller is not { Closed: false } controller) return;
        if (_replay) { Hide(); return; }
        _busy = _saving = true;
        bool confirmed = false;
        try { confirmed = await controller.CompleteAsync(); }
        catch (Exception error)
        {
            if (!controller.Closed && error is not OperationCanceledException { CancellationToken.IsCancellationRequested: true })
                FailureLog.Write("init-wizard.complete", code: error.HResult, localOnly: true, coalesce: true);
            confirmed = false;
        }
        finally { _busy = _saving = false; }
        if (controller.Closed) return;
        if (!confirmed)
        {
            ShowFailure(new("保存初始化结果", "后台未确认引导已完成。", "请核对后台、隐私选择和日历状态后重新打开引导。"));
            return;
        }
        Completed?.Invoke();
        Hide();
    }
}
