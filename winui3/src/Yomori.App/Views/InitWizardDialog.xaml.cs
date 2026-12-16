// -*- coding: utf-8 -*-
using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Views;

/// <summary>
/// 首次启动初始化向导弹窗（程序内 ContentDialog）。步骤切换与按钮状态都在这里；异步编排在 <see cref="InitWizardController"/>。
/// </summary>
/// <remarks>
/// <para>两种模式：<b>首次启动</b>（不可跳过，关闭弹窗 = 退出程序，完成才写 completed）；
/// <b>重新观看</b>（设置页进入，每一步都能「跳过」进下一步，不写 completed，关弹窗回设置页）。
/// 重看模式第三步照常跑真实检测 / 解锁（用户确认）。</para>
/// <para>控制器事件经 <see cref="DispatcherQueue.TryEnqueue(Action)"/> 回到 UI 线程，
/// 所以这里的事件处理器可以直接写控件 —— 不需要再自己切线程。</para>
/// </remarks>
public sealed partial class InitWizardDialog : ContentDialog
{
    private InitWizardController? _controller;
    private AppConfig? _config;
    private RdpUnlockSnapshot? _iniSnapshot;
    private bool _completing;
    private bool _replay;
    private bool _privacyPolicyLoaded;

    private readonly Ellipse[] _stepDots;
    private readonly FontIcon[] _stepChecks;
    private readonly Rectangle[] _stepLines;
    private readonly InitWizardState _state;

    /// <summary>只有点「完成」才触发（关闭弹窗走 Exit，不触发），App 据此回主窗口。重看模式不触发。</summary>
    public event Action? Completed;

    public InitWizardDialog() : this(new InitWizardState(System.IO.Path.Combine(AppPaths.BaseDir, "init-wizard.json")))
    {
    }

    internal InitWizardDialog(InitWizardState state)
    {
        _state = state;
        InitializeComponent();

        _stepDots = new[] { WizardStepDot0, WizardStepDot1, WizardStepDot2, WizardStepDot3, WizardStepDot4 };
        _stepChecks = new[] { WizardStepCheck0, WizardStepCheck1, WizardStepCheck2, WizardStepCheck3, WizardStepCheck4 };
        _stepLines = new[] { WizardStepLine0, WizardStepLine1, WizardStepLine2, WizardStepLine3 };

        // 欢迎页 logo：unpackaged 运行时 XAML 的 ms-appx 取不到 exe 同级 assets，
        // 必须像 MainWindow 标题栏那样走绝对路径。缺图不阻止启动。
        try
        {
            var logoPath = System.IO.Path.Combine(AppPaths.AssetsDir, "logo.png");
            if (System.IO.File.Exists(logoPath))
            {
                WelcomeLogo.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(
                    new Uri(logoPath, UriKind.Absolute));
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("init-wizard.load-logo", error, _state.DiagnosticId, level: FailureLog.Level.Warning);
        }

        // 退出按钮和 Esc 都走 Closing；首次启动退出程序，重看模式返回设置页。
        Closing += (_, args) =>
        {
            if (_completing)
            {
                return;
            }

            _controller?.Cancel();
            if (!_replay)
            {
                // 留住弹窗避免一闪而过，然后退出整个进程
                args.Cancel = true;
                Application.Current.Exit();
            }
        };
    }

    /// <summary>
    /// 由 App（首次启动）或设置页（重新观看）在配置读完后调用。
    /// </summary>
    /// <param name="config">当前配置，交给控制器。</param>
    /// <param name="replay">true = 设置页「重新观看引导」：不写 completed、每步可跳过、关窗回设置页。</param>
    public void Start(AppConfig config, bool replay = false)
    {
        _config = config;
        _replay = replay;
        ExitButton.Content = replay ? "关闭引导" : "退出 Yomori";
        CloseHintText.Visibility = replay ? Visibility.Collapsed : Visibility.Visible;
        ApplyBackdropPreference();
        _privacyPolicyLoaded = LoadPrivacyPolicy();
        // ContentDialog 用 GetForCurrentThread（与 CloseConfirmDialog 一致）；Start 由 UI 线程调用
        var queue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread()
                    ?? throw new InvalidOperationException("初始化向导必须在 UI 线程 Start。");
        _controller = new InitWizardController(queue, config, _state.DiagnosticId);
        _controller.StatusChanged += text => StatusText.Text = text;
        _controller.ProgressChanged += (step, total, text) =>
            ProgressText.Text = $"第 {step}/{total} 步 —— {text}";
        _controller.Succeeded += _ => ShowDone();
        _controller.NeedIni += snapshot =>
        {
            _iniSnapshot = snapshot;
            IniVersionText.Text = InitWizardPlan.IniVersionLabel
                + (string.IsNullOrEmpty(snapshot.TermsrvVersion)
                    ? "（读取失败）"
                    : snapshot.TermsrvVersion)
                + (string.IsNullOrEmpty(snapshot.TermsrvVersionText)
                    ? ""
                    : "；版本字符串：" + snapshot.TermsrvVersionText);
            IniErrorText.Text = "";
            IniErrorRow.Visibility = Visibility.Collapsed;
            ShowStep(InitWizardPlan.IniId);
        };
        _controller.Failed += ShowFailure;
        _controller.IniRejected += message =>
        {
            IniErrorText.Text = message;
            IniErrorRow.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
        };

        ShowStep(InitWizardPlan.WelcomeId);
        // 检测链只在用户真正走到第三页时才启动（欢迎页不能提前跑）
    }

    private bool LoadPrivacyPolicy()
    {
        PrivacyPolicyContent.Children.Clear();
        try
        {
            using var stream = typeof(InitWizardDialog).Assembly.GetManifestResourceStream("Yomori.PrivacyPolicy.md")
                ?? throw new InvalidDataException("找不到内嵌的隐私政策。");
            using var reader = new StreamReader(stream);

            while (reader.ReadLine() is { } line)
            {
                line = line.Trim();
                if (line.Length == 0) continue;

                // 仓库正文使用标题、段落和列表，按行在引导里展示。
                var heading = line.StartsWith('#');
                var text = line.TrimStart('#', ' ').Replace("**", string.Empty, StringComparison.Ordinal);
                if (text.StartsWith("- ", StringComparison.Ordinal)) text = "• " + text[2..];
                PrivacyPolicyContent.Children.Add(new TextBlock
                {
                    Text = text,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true,
                    FontWeight = heading ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                });
            }

            if (PrivacyPolicyContent.Children.Count == 0) throw new InvalidDataException("内嵌的隐私政策为空。");
            PrivacyPolicyFallback.Visibility = Visibility.Collapsed;
            PrivacyPolicyExpander.IsExpanded = false;
            return true;
        }
        catch (Exception error)
        {
            FailureLog.Write("init-wizard.load-privacy-policy", error, _state.DiagnosticId, level: FailureLog.Level.Warning);
            PrivacyPolicyContent.Children.Clear();
            PrivacyPolicyErrorText.Text = $"无法读取本地隐私政策。诊断编号 {_state.DiagnosticId}";
            PrivacyPolicyFallback.Visibility = Visibility.Visible;
            PrivacyPolicyExpander.IsExpanded = true;
            return false;
        }
    }

    // ---- 进度条与背景 ----

    private void ApplyBackdropPreference()
    {
        if (_config?.Backdrop == WindowBackdrops.Solid)
        {
            Root.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x1C, 0x1C, 0x1E));
        }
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

        // 欢迎页可直接下一步，远程桌面变更页须明确确认。
        NextButton.Visibility = step == InitWizardPlan.WelcomeId || step == InitWizardPlan.RdpConfirmId
            ? Visibility.Visible
            : Visibility.Collapsed;
        FinishButton.Visibility = step == InitWizardPlan.DoneId ? Visibility.Visible : Visibility.Collapsed;

        if (step == InitWizardPlan.WelcomeId)
        {
            NextButton.IsEnabled = true;
        }
        else if (step == InitWizardPlan.RdpConfirmId)
        {
            NextButton.IsEnabled = RdpChangeConfirm.IsOn;
        }
    }

    private void ShowDone()
    {
        ShowStep(InitWizardPlan.DoneId);
    }

    private void ShowFailure(InitWizardFailureReport report)
    {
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

    /// <summary>
    /// 重新观看模式：跳过当前步，进入下一步。
    /// 顺序与状态机一致：欢迎 → 安全软件 → 检测 → INI → 完成；
    /// 完成页与原因页的「跳过」= 关窗回设置页（不再往下走）。
    /// </summary>
    private void OnSkipClick(object sender, RoutedEventArgs e)
    {
        if (!_replay)
        {
            return;
        }

        if (PageWelcome.Visibility == Visibility.Visible)
        {
            ShowStep(InitWizardPlan.RdpConfirmId);
        }
        else if (PageRdpConfirm.Visibility == Visibility.Visible)
        {
            CloseReplay();
        }
        else if (PageDetect.Visibility == Visibility.Visible)
        {
            // 检测还在跑就先取消，避免跳过之后它在后台继续改系统
            _controller?.Cancel();
            ShowStep(InitWizardPlan.DoneId);
        }
        else
        {
            // INI 页 / 原因页 / 完成页的跳过都直接关窗回设置页
            CloseReplay();
        }
    }

    // ---- 事件 ----
    private void RestoreWelcomeUploadChoice()
    {
        PrivacyConsentCheckBox.IsEnabled = _privacyPolicyLoaded;
        PrivacyConsentCheckBox.IsChecked = _privacyPolicyLoaded;
        TelemetrySwitch.IsEnabled = _privacyPolicyLoaded;
        TelemetrySwitch.IsOn = _privacyPolicyLoaded && (_config?.TelemetryUploadChoice ?? !_replay);
    }

    private void OnPrivacyConsentChanged(object sender, RoutedEventArgs e)
    {
        if (TelemetrySwitch is null) return;
        TelemetrySwitch.IsEnabled = _privacyPolicyLoaded && PrivacyConsentCheckBox.IsChecked == true;
        if (!TelemetrySwitch.IsEnabled) TelemetrySwitch.IsOn = false;
    }

    private void OnRdpChangeToggled(object sender, RoutedEventArgs e)
    {
        if (PageRdpConfirm.Visibility == Visibility.Visible)
        {
            NextButton.IsEnabled = RdpChangeConfirm.IsOn;
        }
    }

    private void OnNextClick(object sender, RoutedEventArgs e)
    {
        if (PageWelcome.Visibility == Visibility.Visible)
        {
            var upload = _privacyPolicyLoaded && PrivacyConsentCheckBox.IsChecked == true && TelemetrySwitch.IsOn;
            if (App.ViewModel?.TrySetTelemetryUpload(upload, uploadOnStartup: !_replay,
                    correlation: _state.DiagnosticId) != true)
            {
                RestoreWelcomeUploadChoice();
                TelemetrySaveErrorText.Text = $"保存上报设置失败，请重试。诊断编号 {_state.DiagnosticId}";
                TelemetrySaveErrorText.Visibility = Visibility.Visible;
                return;
            }
            ShowStep(InitWizardPlan.RdpConfirmId);
            return;
        }

        if (PageRdpConfirm.Visibility == Visibility.Visible && RdpChangeConfirm.IsOn)
        {
            // 第二页勾选 = RdpChangeConfirmed=true 的人工确认门禁
            ShowStep(InitWizardPlan.DetectId);
            _ = _controller!.RunAsync();
        }
    }

    private void OnGetIniClick(object sender, RoutedEventArgs e) =>
        _ = Launcher.LaunchUriAsync(new Uri(InitWizardPlan.GetIniUrl));

    private void OnSubmitIniClick(object sender, RoutedEventArgs e)
    {
        if (_iniSnapshot is null)
        {
            return;
        }

        IniSubmitButton.IsEnabled = false;
        IniErrorText.Text = "";
        IniErrorRow.Visibility = Visibility.Collapsed;
        _ = SubmitIniThenRestoreAsync();
    }

    private async Task SubmitIniThenRestoreAsync()
    {
        try
        {
            await _controller!.SubmitIniAsync(IniBox.Text, _iniSnapshot!, default);
        }
        finally
        {
            IniSubmitButton.IsEnabled = true;
        }
    }

    private void OnRetryClick(object sender, RoutedEventArgs e)
    {
        ShowStep(InitWizardPlan.DetectId);
        _ = _controller!.RunAsync();
    }

    private void OnExitClick(object sender, RoutedEventArgs e) => Hide();

    private void OnFinishClick(object sender, RoutedEventArgs e) => Complete();

    /// <summary>首次启动时写 completed 标记、关窗并触发 Completed。重看模式只关窗。</summary>
    private void Complete()
    {
        if (_completing)
        {
            return;
        }

        if (_replay)
        {
            CloseReplay();
            return;
        }

        _completing = true;
        _controller?.Cancel();

        if (!_state.MarkCompleted(DateTimeOffset.Now))
        {
            // 写失败不阻塞导航 —— 下次启动会再弹，但用户这次能用
            App.ViewModel.AppendLog($"[初始化向导] 未能保存完成标记，下次启动会再次显示向导。诊断编号 {_state.DiagnosticId}。");
        }

        Hide();
        Completed?.Invoke();
    }

    /// <summary>重看模式关弹窗：不写 completed、不触发 Completed（回设置页即可）。</summary>
    private void CloseReplay()
    {
        if (_completing)
        {
            return;
        }

        _completing = true;
        _controller?.Cancel();
        Hide();
    }
}
