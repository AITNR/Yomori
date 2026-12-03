// -*- coding: utf-8 -*-
using System;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Views;

/// <summary>
/// 首次启动初始化向导窗口。步骤切换与按钮状态都在这里；异步编排在 <see cref="InitWizardController"/>。
/// </summary>
/// <remarks>
/// <para>关闭键 = 退出程序（用户确认）：<c>AppWindow.Closing</c> 里不 Cancel，走 <c>Application.Current.Exit()</c>；
/// 不写 completed，下次启动仍弹。<c>Esc</c> 不响应，没有「跳过 / 取消」按钮。</para>
/// <para>控制器事件经 <see cref="DispatcherQueue.TryEnqueue(Action)"/> 回到本窗口线程，
/// 所以这里的事件处理器可以直接写控件 —— 不需要再自己切线程。</para>
/// </remarks>
public sealed partial class InitWizardWindow : Window
{
    private InitWizardController? _controller;
    private AppConfig? _config;
    private RdpUnlockSnapshot? _iniSnapshot;
    private bool _completing;

    /// <summary>只有点「完成」才触发（关闭键退出程序不触发），App 据此回主窗口。</summary>
    public event Action? Completed;

    public InitWizardWindow()
    {
        InitializeComponent();

        // 关闭键 = 退出程序：不 Cancel、不写 completed，下次启动仍弹
        AppWindow.Closing += (_, _) =>
        {
            if (!_completing)
            {
                Application.Current.Exit();
            }
        };
    }

    /// <summary>由 App 在配置读完后调用，把当前配置交给控制器。</summary>
    public void Start(AppConfig config)
    {
        _config = config;
        var queue = DispatcherQueue;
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
            ShowStep(InitWizardPlan.IniId);
        };
        _controller.Failed += (title, reasons) => ShowFailure(title, reasons);
        _controller.IniRejected += message => IniErrorText.Text = message;

        ShowStep(InitWizardPlan.WelcomeId);
        // 检测链只在用户真正走到第三页时才启动（欢迎页不能提前跑）
    }

    // ---- 步骤切换 ----
    private void ShowStep(string step)
    {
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

        // 底部按钮：欢迎页「下一步」由勾选状态决定；检测页禁用；完成页「完成」；其余隐藏
        NextButton.Visibility = step == InitWizardPlan.WelcomeId || step == InitWizardPlan.AntivirusId
            ? Visibility.Visible
            : Visibility.Collapsed;
        FinishButton.Visibility = step == InitWizardPlan.DoneId ? Visibility.Visible : Visibility.Collapsed;
        CloseHintText.Visibility = step == InitWizardPlan.DoneId ? Visibility.Collapsed : Visibility.Visible;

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
        FailureTitle.Text = string.IsNullOrEmpty(title) ? InitWizardPlan.FailureTitle : title;
        FailureReasons.Text = string.Join(Environment.NewLine, reasons);
        SubtitleText.Text = "初始化未完成";
        NextButton.Visibility = Visibility.Collapsed;
        FinishButton.Visibility = Visibility.Collapsed;  // 失败页不给「完成」（用户确认）
        CloseHintText.Visibility = Visibility.Visible;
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

    /// <summary>写 completed 标记并关窗（唯一出口）。</summary>
    private void Complete()
    {
        if (_completing)
        {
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

        Close();
        Completed?.Invoke();
    }
}
