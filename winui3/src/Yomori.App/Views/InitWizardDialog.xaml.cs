// -*- coding: utf-8 -*-
using System;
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

    private readonly Ellipse[] _stepDots;
    private readonly FontIcon[] _stepChecks;
    private readonly TextBlock[] _stepLabels;
    private readonly Rectangle[] _stepLines;

    /// <summary>只有点「完成」才触发（关闭弹窗走 Exit，不触发），App 据此回主窗口。重看模式不触发。</summary>
    public event Action? Completed;

    public InitWizardDialog()
    {
        InitializeComponent();

        _stepDots = new[] { WizardStepDot0, WizardStepDot1, WizardStepDot2, WizardStepDot3, WizardStepDot4 };
        _stepChecks = new[] { WizardStepCheck0, WizardStepCheck1, WizardStepCheck2, WizardStepCheck3, WizardStepCheck4 };
        _stepLabels = new[] { WizardStepLabel0, WizardStepLabel1, WizardStepLabel2, WizardStepLabel3, WizardStepLabel4 };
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
        catch
        {
            // 图标缺失不应阻止向导
        }

        // ContentDialog 的 Closing 拦 Esc / 关闭键：
        // 首次启动 = 退出程序（不写 completed，下次仍弹）；点「完成」与重看模式放行。
        Closing += (_, args) =>
        {
            if (_completing || _replay)
            {
                return;
            }

            // 留住弹窗避免一闪而过，然后退出整个进程
            args.Cancel = true;
            Application.Current.Exit();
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
        ApplyBackdropPreference();
        // ContentDialog 用 GetForCurrentThread（与 CloseConfirmDialog 一致）；Start 由 UI 线程调用
        var queue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread()
                    ?? throw new InvalidOperationException("初始化向导必须在 UI 线程 Start。");
        _controller = new InitWizardController(queue, config);
        _controller.StatusChanged += text => StatusText.Text = text;
        _controller.ProgressChanged += (step, total, text) =>
            ProgressText.Text = $"第 {step}/{total} 步 —— {text}";
        _controller.NodeSelected += text => NodeText.Text = text;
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
        _controller.Failed += (title, reasons) => ShowFailure(title, reasons);
        _controller.IniRejected += message =>
        {
            IniErrorText.Text = message;
            IniErrorRow.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
        };

        ShowStep(InitWizardPlan.WelcomeId);
        // 检测链只在用户真正走到第三页时才启动（欢迎页不能提前跑）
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
            InitWizardPlan.AntivirusId => 1,
            InitWizardPlan.DetectId => 2,
            InitWizardPlan.IniId => 3,
            InitWizardPlan.DoneId => 4,
            _ => -1,
        };

        var accent = (Brush)Application.Current.Resources["YomoriUiAccentBrush"];
        var success = (Brush)Application.Current.Resources["YomoriSuccessBrush"];
        var idle = (Brush)Application.Current.Resources["YomoriSurface2Brush"];
        var primary = (Brush)Application.Current.Resources["YomoriTextPrimaryBrush"];
        var tertiary = (Brush)Application.Current.Resources["YomoriTextTertiaryBrush"];

        for (var i = 0; i < _stepDots.Length; i++)
        {
            var done = index >= 0 && i < index;
            var active = index == i;
            _stepDots[i].Fill = done ? success : active ? accent : idle;
            _stepChecks[i].Visibility = done ? Visibility.Visible : Visibility.Collapsed;
            _stepLabels[i].Foreground = done || active ? primary : tertiary;
            if (i < _stepLines.Length)
            {
                _stepLines[i].Fill = index >= 0 && i < index ? success : idle;
            }
        }
    }

    // ---- 步骤切换 ----
    private void ShowStep(string step)
    {
        UpdateStepBar(step);
        PageWelcome.Visibility = step == InitWizardPlan.WelcomeId ? Visibility.Visible : Visibility.Collapsed;
        PageAntivirus.Visibility = step == InitWizardPlan.AntivirusId ? Visibility.Visible : Visibility.Collapsed;
        PageDetect.Visibility = step == InitWizardPlan.DetectId ? Visibility.Visible : Visibility.Collapsed;
        PageIni.Visibility = step == InitWizardPlan.IniId ? Visibility.Visible : Visibility.Collapsed;
        PageDone.Visibility = step == InitWizardPlan.DoneId ? Visibility.Visible : Visibility.Collapsed;
        PageFailure.Visibility = Visibility.Collapsed;

        SubtitleText.Text = step switch
        {
            InitWizardPlan.WelcomeId => "第 1 步 · 欢迎",
            InitWizardPlan.AntivirusId => "第 2 步 · 安全软件",
            InitWizardPlan.DetectId => "第 3 步 · 自动初始化",
            InitWizardPlan.IniId => "第 3.5 步 · 补充配置",
            InitWizardPlan.DoneId => "第 4 步 · 完成",
            _ => "首次启动初始化",
        };

        // 跳过按钮只在「重新观看」模式显示；首次启动坚决不给跳过的入口
        SkipButton.Visibility = _replay ? Visibility.Visible : Visibility.Collapsed;

        // 底部按钮：欢迎页「下一步」由勾选状态决定；检测页禁用；完成页「完成」；其余隐藏
        NextButton.Visibility = step == InitWizardPlan.WelcomeId || step == InitWizardPlan.AntivirusId
            ? Visibility.Visible
            : Visibility.Collapsed;
        FinishButton.Visibility = step == InitWizardPlan.DoneId ? Visibility.Visible : Visibility.Collapsed;
        CloseHintText.Visibility = step == InitWizardPlan.DoneId ? Visibility.Collapsed : Visibility.Visible;
        CloseHintText.Text = _replay
            ? "关闭窗口将返回设置页。"
            : "关闭窗口将退出程序，下次启动会重新初始化。";

        if (step == InitWizardPlan.WelcomeId)
        {
            NextButton.IsEnabled = true;
        }
        else if (step == InitWizardPlan.AntivirusId)
        {
            NextButton.IsEnabled = AntivirusConfirm.IsOn;
        }
    }

    private void ShowDone()
    {
        ShowStep(InitWizardPlan.DoneId);
    }

    private void ShowFailure(string title, System.Collections.Generic.IReadOnlyList<string> reasons)
    {
        PageWelcome.Visibility = Visibility.Collapsed;
        PageAntivirus.Visibility = Visibility.Collapsed;
        PageDetect.Visibility = Visibility.Collapsed;
        PageIni.Visibility = Visibility.Collapsed;
        PageDone.Visibility = Visibility.Collapsed;
        PageFailure.Visibility = Visibility.Visible;
        UpdateStepBar("failure");
        FailureTitle.Text = string.IsNullOrEmpty(title) ? InitWizardPlan.FailureTitle : title;
        FailureReasons.Text = string.Join(Environment.NewLine, reasons);
        SubtitleText.Text = "初始化未完成";
        NextButton.Visibility = Visibility.Collapsed;
        FinishButton.Visibility = Visibility.Collapsed;  // 失败页不给「完成」（用户确认）
        SkipButton.Visibility = _replay ? Visibility.Visible : Visibility.Collapsed;
        CloseHintText.Visibility = Visibility.Visible;
        CloseHintText.Text = _replay
            ? "关闭窗口将返回设置页。"
            : "关闭窗口将退出程序，下次启动会重新初始化。";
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
            ShowStep(InitWizardPlan.AntivirusId);
        }
        else if (PageAntivirus.Visibility == Visibility.Visible)
        {
            // 跳过安全软件页也照常走真实检测（用户确认重看时第三步真跑）
            ShowStep(InitWizardPlan.DetectId);
            _ = _controller!.RunAsync(_config!);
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
    private void OnAntivirusToggled(object sender, RoutedEventArgs e)
    {
        if (PageAntivirus.Visibility == Visibility.Visible)
        {
            NextButton.IsEnabled = AntivirusConfirm.IsOn;
        }
    }

    private void OnNextClick(object sender, RoutedEventArgs e)
    {
        if (PageWelcome.Visibility == Visibility.Visible)
        {
            ShowStep(InitWizardPlan.AntivirusId);
            return;
        }

        if (PageAntivirus.Visibility == Visibility.Visible && AntivirusConfirm.IsOn)
        {
            // 第二页勾选 = AntivirusConfirmed=true 的人工确认门禁
            ShowStep(InitWizardPlan.DetectId);
            _ = _controller!.RunAsync(_config!);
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
        _ = _controller!.RunAsync(_config!);
    }

    private void OnFinishClick(object sender, RoutedEventArgs e) => Complete();

    /// <summary>写 completed 标记并关窗（首次启动唯一出口）。重看模式不写状态、不触发 Completed。</summary>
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

        var baseDir = AppPaths.BaseDir;
        var state = new InitWizardState(System.IO.Path.Combine(baseDir, "init-wizard.json"));
        if (!state.MarkCompleted(DateTimeOffset.Now))
        {
            // 写失败不阻塞导航 —— 下次启动会再弹，但用户这次能用
            App.ViewModel.AppendLog("[初始化向导] 写 init-wizard.json 失败，下次启动会重新初始化。");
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
