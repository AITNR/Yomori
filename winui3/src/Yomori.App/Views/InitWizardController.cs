// -*- coding: utf-8 -*-
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Views;

/// <summary>
/// 首次启动初始化向导的编排器。检查系统与随包组件，缺少匹配配置时进入 INI 补充页。
/// </summary>
/// <remarks>
/// <para>🔑 线程纪律：所有探测 / 下载 / 解锁都在 <c>Task.Run</c> 里起步（解锁含注册表写入与
/// SCM 停启，最长两轮 45 秒等待，留在 UI 线程等于卡死）；事件回投一律走
/// <see cref="DispatcherQueue.TryEnqueue(Action)"/>，绝不依赖「await 后自然回 UI 线程」。</para>
/// <para>进度不用 <c>Progress&lt;T&gt;</c>：WinUI 3 的 UI 线程没有 SynchronizationContext，
/// 它会退回线程池，回调直接写控件就是 RPC_E_WRONG_THREAD → 原生 AV（既有真机事故）。</para>
/// </remarks>
internal sealed class InitWizardController
{
    private readonly DispatcherQueue _queue;
    private readonly AppConfig _config;
    private readonly string _diagnosticId;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly IProgress<RdpProgressInfo> _progress;
    private int _detecting;

    public InitWizardController(DispatcherQueue queue, AppConfig config, string diagnosticId)
    {
        _queue = queue;
        _config = config;
        _diagnosticId = diagnosticId;
        _progress = new DispatcherProgress(info => Fire("progress", () => ProgressChanged?.Invoke(info.Step, info.Total, info.Text)));
    }

    // ---- 抛给窗口的事件（都在 UI 线程触发）----
    /// <summary>状态文案更新：阶段描述。</summary>
    public event Action<string>? StatusChanged;

    /// <summary>进度更新：当前步 / 总步 / 描述。</summary>
    public event Action<int, int, string>? ProgressChanged;

    /// <summary>解锁成功，进入完成页。</summary>
    public event Action<RdpUnlockSnapshot>? Succeeded;

    /// <summary>当前构建缺少 INI 配置，带当前快照。</summary>
    public event Action<RdpUnlockSnapshot>? NeedIni;

    /// <summary>初始化失败时供向导显示的简要报告。</summary>
    public event Action<InitWizardFailureReport>? Failed;

    /// <summary>提交的 INI 未通过校验或服务回读，返回原因。</summary>
    public event Action<string>? IniRejected;

    /// <summary>取消（窗口关闭）。</summary>
    public void Cancel()
    {
        try { _lifetime.Cancel(); }
        catch (Exception error) { FailureLog.Write("init-wizard.cancel", error, _diagnosticId); }
    }

    /// <summary>完成本机预检并按需启用随包组件。</summary>
    public async Task RunAsync()
    {
        if (Interlocked.CompareExchange(ref _detecting, 1, 0) != 0)
        {
            FailureLog.Write("init-wizard.detect-already-running", correlation: _diagnosticId, level: FailureLog.Level.Info);
            return;
        }
        var token = _lifetime.Token;

        try
        {
            // ---- 1. 精简检测（只读，毫秒级，但同样丢后台保持一律）----
            ReportStatus("正在检测系统 RDP 组件…");
            var integrity = await Task.Run(() => RdpSystemIntegrity.Check(_diagnosticId), token);
            if (integrity.IsStripped)
            {
                var missingComponents = string.Join(Environment.NewLine, integrity.Reasons);
                FireFailed(new InitWizardFailureReport("检查系统远程桌面组件", "Windows 缺少远程桌面所需的系统组件。",
                    "修复 Windows 的远程桌面组件后，再运行初始化。", missingComponents), missingComponents);
                return;
            }

            // ---- 2. 四项检测：初始就全绿直接完成 ----
            ReportStatus("正在检测远程桌面解锁状态…");
            var initial = await Task.Run(() => RdpReadOnlyDetector.Detect(_diagnosticId), token);
            if (initial.AllPass)
            {
                Fire("succeeded", () => Succeeded?.Invoke(initial));
                return;
            }

            // ---- 3. 首次 + 3 次重试 ----
            var network = UpdateNetworkSettings.FromConfig(_config);
            for (var attempt = 1; attempt <= InitWizardPlan.MaxUnlockAttempts; attempt++)
            {
                token.ThrowIfCancellationRequested();

                if (attempt == 1)
                {
                    ReportStatus("正在检查本机 RDP 配置…");
                }
                else
                {
                    ReportStatus(InitWizardPlan.RetryingPrefix + (attempt - 1) + InitWizardPlan.RetryingSuffix);
                }

                var request = new RdpUnlockRequest
                {
                    Acceleration = RdpAccelerationSettings.Disabled,
                };

                var result = await Task.Run(
                    () => RdpUnlockService.UnlockAsync(request, network, _progress, token), token);
                var snapshot = result.Final ?? await Task.Run(() => RdpReadOnlyDetector.Detect(_diagnosticId), token);

                if (snapshot.AllPass)
                {
                    Fire("succeeded", () => Succeeded?.Invoke(snapshot));
                    return;
                }

                FailureLog.Write("init-wizard.unlock-attempt-unconfirmed", correlation: _diagnosticId,
                    level: FailureLog.Level.Warning, observations: attempt);

                // 仅第四项未过 → 交给 3.5 步
                if (FirstThreePass(snapshot) || result.Steps.Any(step => step.Key == "ini-required"))
                {
                    Fire("ini-required", () => NeedIni?.Invoke(snapshot));
                    return;
                }

                if (IsNonRecoverable(result))
                {
                    ReportUnlockFailure(result, snapshot);
                    return;
                }

                if (attempt == InitWizardPlan.MaxUnlockAttempts)
                {
                    ReportUnlockFailure(result, snapshot, exhaustedRetries: attempt - 1);
                    return;
                }

                await Task.Delay(InitWizardPlan.RetryDelayMs, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            FailureLog.Write("init-wizard.detect-cancelled", correlation: _diagnosticId, level: FailureLog.Level.Info);
        }
        catch (Exception ex)
        {
            FailureLog.Write("init-wizard.execute", ex, _diagnosticId);
            FireFailed(InitWizardFailureReport.Unknown, ex.ToString());
        }
        finally { Volatile.Write(ref _detecting, 0); }
    }

    /// <summary>用户粘贴 INI 后提交：先校验版本，再合并写盘，最后判定。</summary>
    public async Task SubmitIniAsync(string text, RdpUnlockSnapshot snapshot, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, token);
        token = linked.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            var submission = RdpIniMerge.ValidateSubmitted(text, snapshot.TermsrvVersion);
            if (!submission.Ok)
            {
                FailureLog.Write("init-wizard.ini-rejected", correlation: _diagnosticId, level: FailureLog.Level.Warning);
                Fire("ini-rejected", () => IniRejected?.Invoke(submission.Message));
                return;
            }

            ReportStatus("正在写入 INI 配置…");
            var result = await Task.Run(() => snapshot.WrapperState == RdpWrapperState.NotInstalled
                ? RdpUnlockService.UnlockAsync(new RdpUnlockRequest { ManualIniText = text },
                    UpdateNetworkSettings.FromConfig(_config), _progress, token)
                : RdpUnlockService.ApplyManualIniAsync(text, _progress, token), token);
            var final = result.Final ?? await Task.Run(() => RdpReadOnlyDetector.Detect(_diagnosticId), token);

            if (final.AllPass)
            {
                Fire("succeeded", () => Succeeded?.Invoke(final));
            }
            else if (FirstThreePass(final) || snapshot.WrapperState == RdpWrapperState.NotInstalled)
            {
                // 版本对上了但仍没覆盖 —— 留在 3.5 步让用户改文本重试
                FailureLog.Write("init-wizard.ini-readback-unconfirmed", correlation: _diagnosticId, level: FailureLog.Level.Warning);
                Fire("ini-rejected", () => IniRejected?.Invoke(
                    "INI 已写入，但检测仍未通过：" + result.Summary + " " + result.Detail));
            }
            else
            {
                FailureLog.Write("init-wizard.ini-redetect-required", correlation: _diagnosticId, level: FailureLog.Level.Warning);
                await RunAsync();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            FailureLog.Write("init-wizard.submit-cancelled", correlation: _diagnosticId, level: FailureLog.Level.Info);
        }
        catch (Exception ex)
        {
            FailureLog.Write("init-wizard.submit-ini", ex, _diagnosticId);
            Fire("ini-rejected", () => IniRejected?.Invoke(ex.GetType().Name + ": " + ex.Message));
        }
    }

    private static bool FirstThreePass(RdpUnlockSnapshot snapshot) =>
        snapshot.Items.Count >= 3
        && snapshot.Items[0].Level == RdpProbeLevel.Pass
        && snapshot.Items[1].Level == RdpProbeLevel.Pass
        && snapshot.Items[2].Level == RdpProbeLevel.Pass;

    private static bool IsNonRecoverable(RdpOperationResult result)
    {
        if (result.Success)
        {
            return false;
        }
        if (result.Blocker != RdpOperationBlocker.None) return true;

        foreach (var step in result.Steps)
        {
            if (step.Outcome != RdpStepOutcome.Fail)
            {
                continue;
            }

            var key = step.Key ?? "";
            if (key.StartsWith("lock", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("precheck", StringComparison.OrdinalIgnoreCase)
                || key.Equals("bundled-install", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("elevat", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("backup", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private void ReportUnlockFailure(RdpOperationResult result, RdpUnlockSnapshot snapshot, int exhaustedRetries = 0)
    {
        var diagnostic = result.FormatReport();
        if (string.IsNullOrWhiteSpace(result.Detail))
        {
            diagnostic += RdpUnlockDiagnostics.FormatDetail(snapshot);
        }

        var report = InitWizardFailureReport.FromUnlockResult(result, snapshot) with { ExhaustedRetries = exhaustedRetries };
        FireFailed(report, diagnostic);
    }

    private void ReportStatus(string text) => Fire("status", () => StatusChanged?.Invoke(text));

    private void Fire(string stage, Action action)
    {
        if (_lifetime.IsCancellationRequested) return;
        try
        {
            if (_queue.HasThreadAccess) Invoke();
            else if (!_queue.TryEnqueue(Invoke))
                FailureLog.Write("init-wizard.enqueue-" + stage, correlation: _diagnosticId, level: FailureLog.Level.Warning);
        }
        catch (Exception error)
        {
            FailureLog.Write("init-wizard.enqueue-" + stage, error, _diagnosticId);
        }

        void Invoke()
        {
            if (_lifetime.IsCancellationRequested) return;
            try { action(); }
            catch (Exception error) { FailureLog.Write("init-wizard.callback-" + stage, error, _diagnosticId); }
        }
    }

    private void FireFailed(InitWizardFailureReport report, string diagnostic)
    {
        FailureLog.Write("init-wizard.failure-reported", correlation: _diagnosticId, observations: report.ExhaustedRetries);
        Fire("failure-log", () => App.ViewModel.AppendLog(
            $"[初始化向导] {report.Location}失败。{report.Reason} 诊断编号 {_diagnosticId}。{Environment.NewLine}{diagnostic.TrimEnd()}"));
        Fire("failed", () => Failed?.Invoke(report));
    }

    /// <summary>UI 线程安全的进度接收器（与 SettingsPage 里那套同构，避免 Progress&lt;T&gt; 掀进程）。</summary>
    private sealed class DispatcherProgress(Action<RdpProgressInfo> report) : IProgress<RdpProgressInfo>
    {
        public void Report(RdpProgressInfo value) => report(value);
    }
}
