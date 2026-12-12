// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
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
    private CancellationTokenSource? _cts;

    public InitWizardController(DispatcherQueue queue, AppConfig config)
    {
        _queue = queue;
        _config = config;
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

    /// <summary>精简系统 / 重试耗尽 / 不可恢复失败，带原因列表。</summary>
    public event Action<string, IReadOnlyList<string>>? Failed;

    /// <summary>提交的 INI 未通过校验或服务回读，返回原因。</summary>
    public event Action<string>? IniRejected;

    /// <summary>取消（窗口关闭）。</summary>
    public void Cancel() => _cts?.Cancel();

    /// <summary>完成本机预检并按需启用随包组件。</summary>
    public async Task RunAsync(AppConfig config)
    {
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        try
        {
            // ---- 1. 精简检测（只读，毫秒级，但同样丢后台保持一律）----
            ReportStatus("正在检测系统 RDP 组件…");
            var integrity = await Task.Run(() => RdpSystemIntegrity.Check(), token);
            if (integrity.IsStripped)
            {
                FireFailed("系统 RDP 组件被精简，无法自动解锁",
                    integrity.Reasons.Count > 0
                        ? integrity.Reasons
                        : new[] { "缺少远程桌面所需组件，请先修复系统后再运行初始化。" });
                return;
            }

            // ---- 2. 四项检测：初始就全绿直接完成 ----
            ReportStatus("正在检测远程桌面解锁状态…");
            var initial = await Task.Run(() => RdpReadOnlyDetector.Detect(), token);
            if (initial.AllPass)
            {
                Fire(() => Succeeded?.Invoke(initial));
                return;
            }

            // ---- 3. 首次 + 3 次重试 ----
            var network = UpdateNetworkSettings.FromConfig(_config);
            for (var attempt = 1; attempt <= InitWizardPlan.MaxUnlockAttempts; attempt++)
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }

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

                var progress = new DispatcherProgress<RdpProgressInfo>(_queue, info =>
                    ProgressChanged?.Invoke(info.Step, info.Total, info.Text));
                var result = await Task.Run(
                    () => RdpUnlockService.UnlockAsync(request, network, progress, token), token);
                var snapshot = result.Final ?? await Task.Run(() => RdpReadOnlyDetector.Detect(), token);

                if (snapshot.AllPass)
                {
                    Fire(() => Succeeded?.Invoke(snapshot));
                    return;
                }

                // 仅第四项未过 → 交给 3.5 步
                if (FirstThreePass(snapshot) || result.Steps.Any(step => step.Key == "ini-required"))
                {
                    Fire(() => NeedIni?.Invoke(snapshot));
                    return;
                }

                if (IsNonRecoverable(result))
                {
                    FireFailed("初始化未完成：", DescribeFailures(result, snapshot));
                    return;
                }

                if (attempt == InitWizardPlan.MaxUnlockAttempts)
                {
                    FireFailed("初始化未完成：已重试 3 次仍未通过", DescribeFailures(result, snapshot));
                    return;
                }

                await Task.Delay(InitWizardPlan.RetryDelayMs, token);
            }
        }
        catch (OperationCanceledException)
        {
            // 窗口关闭 = 退出程序，无需回传
        }
        catch (Exception ex)
        {
            FireFailed("初始化过程中出现未预期错误", new[] { ex.GetType().Name + ": " + ex.Message });
        }
    }

    /// <summary>用户粘贴 INI 后提交：先校验版本，再合并写盘，最后判定。</summary>
    public async Task SubmitIniAsync(string text, RdpUnlockSnapshot snapshot, CancellationToken token)
    {
        try
        {
            var submission = RdpIniMerge.ValidateSubmitted(text, snapshot.TermsrvVersion);
            if (!submission.Ok)
            {
                Fire(() => IniRejected?.Invoke(submission.Message));
                return;
            }

            ReportStatus("正在写入 INI 配置…");
            var progress = new DispatcherProgress<RdpProgressInfo>(_queue, info =>
                ProgressChanged?.Invoke(info.Step, info.Total, info.Text));
            var result = await Task.Run(() => snapshot.WrapperState == RdpWrapperState.NotInstalled
                ? RdpUnlockService.UnlockAsync(new RdpUnlockRequest { ManualIniText = text },
                    UpdateNetworkSettings.FromConfig(_config), progress, token)
                : RdpUnlockService.ApplyManualIniAsync(text, progress, token), token);
            var final = result.Final ?? await Task.Run(() => RdpReadOnlyDetector.Detect(), token);

            if (final.AllPass)
            {
                Fire(() => Succeeded?.Invoke(final));
            }
            else if (FirstThreePass(final) || snapshot.WrapperState == RdpWrapperState.NotInstalled)
            {
                // 版本对上了但仍没覆盖 —— 留在 3.5 步让用户改文本重试
                Fire(() => IniRejected?.Invoke(
                    "INI 已写入，但检测仍未通过：" + result.Summary + " " + result.Detail));
            }
            else
            {
                // 前三项变了（不该发生，但要防）：回第三页重走解锁
                await RunAsyncFromDetect();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Fire(() => IniRejected?.Invoke(ex.GetType().Name + ": " + ex.Message));
        }
    }

    private Task RunAsyncFromDetect() => RunAsync(_config);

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

    private static IReadOnlyList<string> DescribeFailures(
        RdpOperationResult result, RdpUnlockSnapshot snapshot)
    {
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(result.Summary))
        {
            lines.Add(result.Summary);
        }

        foreach (var step in result.Steps.Where(s => s.Outcome == RdpStepOutcome.Fail))
        {
            lines.Add($"[{step.Title}] {step.Detail}");
        }

        foreach (var item in snapshot.Items.Where(i => i.Level != RdpProbeLevel.Pass))
        {
            lines.Add($"{item.Title}：{item.ValueText} —— {item.Advice}");
        }

        foreach (var error in snapshot.Errors)
        {
            lines.Add(error);
        }

        if (lines.Count == 0)
        {
            lines.Add("解锁流程未报告具体原因，请查看运行日志。");
        }

        return lines;
    }

    private void ReportStatus(string text) => Fire(() => StatusChanged?.Invoke(text));

    private void Fire(Action action)
    {
        if (_queue.HasThreadAccess)
        {
            action();
        }
        else
        {
            _queue.TryEnqueue(() => action());
        }
    }

    private void FireFailed(string title, IReadOnlyList<string> reasons) =>
        Fire(() => Failed?.Invoke(title, reasons));

    /// <summary>UI 线程安全的进度接收器（与 SettingsPage 里那套同构，避免 Progress&lt;T&gt; 掀进程）。</summary>
    private sealed class DispatcherProgress<T> : IProgress<T>
    {
        private readonly DispatcherQueue _queue;
        private readonly Action<T> _action;

        public DispatcherProgress(DispatcherQueue queue, Action<T> action)
        {
            _queue = queue;
            _action = action;
        }

        public void Report(T value)
        {
            if (_queue.HasThreadAccess)
            {
                SafeInvoke(() => _action(value));
            }
            else
            {
                _queue.TryEnqueue(() => SafeInvoke(() => _action(value)));
            }
        }

        private static void SafeInvoke(Action action)
        {
            try
            {
                action();
            }
            catch
            {
                // 一条进度没画出来可忽略，进程消失不行
            }
        }
    }
}
