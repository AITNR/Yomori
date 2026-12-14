using System;
using System.Collections.Generic;
using System.Linq;

namespace Yomori.Models;

internal sealed record InitWizardFailureReport(
    string Location,
    string Reason,
    string Recommendation,
    string KeyDetails = "",
    int ExhaustedRetries = 0)
{
    private const string CheckLog = "查看运行日志，处理原因后再重试初始化。";
    private const string Retry = "点「重试初始化」重新检测。";
    private const string RunAsAdmin = "以管理员身份重新打开 Yomori，再运行初始化。";

    public static InitWizardFailureReport Unknown { get; } = new(
        "初始化", "未能确认具体原因。", CheckLog);

    public static InitWizardFailureReport FromUnlockResult(RdpOperationResult result, RdpUnlockSnapshot snapshot)
    {
        switch (result.Blocker)
        {
            case RdpOperationBlocker.OperationLock:
                return new("开始 RDP 解锁", "无法取得远程桌面操作锁。",
                    "确认其他远程桌面操作已结束后重试。仍失败时，按诊断编号查看运行日志。", result.Summary);
            case RdpOperationBlocker.PendingRecovery:
                return new("确认上一次操作的状态", "上一次远程桌面操作尚未收尾。",
                    "查看运行日志，确认上一次操作已收尾后再试。");
            case RdpOperationBlocker.RecoveryStorage:
                return new("保存恢复记录", "无法安全创建或写入远程桌面的恢复记录。",
                    "检查系统盘空间和 Yomori 数据目录权限，并查看日志确认恢复状态。");
        }

        // 优先使用当次失败的步骤。服务层可能已经恢复过系统，此时快照是恢复后的状态。
        var failedStep = result.Steps.FirstOrDefault(step => step.Outcome == RdpStepOutcome.Fail && step.Key != "verify");
        if (failedStep is not null)
        {
            var reason = failedStep.Key switch
            {
                "snapshot" => "读取远程桌面注册表备份所需的值失败。",
                "registry" => "未能应用远程桌面的注册表配置。",
                "service" => "未能完成远程桌面服务的重启。",
                "ini" => "无法确认 INI 配置已更新。",
                "restore" or "restore-ini" => "操作失败后，未能完成恢复。",
                "bundled-install" => "未能完成随包组件的启用或配置。",
                _ => "未能确认该步骤失败的具体原因。",
            };
            var location = string.IsNullOrWhiteSpace(failedStep.Title) ? "初始化" : failedStep.Title;
            var details = string.IsNullOrWhiteSpace(failedStep.ErrorCode) ? "" : $"错误代码　{failedStep.ErrorCode}";
            return new(location, reason, CheckLog, details);
        }

        if (result.Final is { IsElevated: false })
        {
            return new("检查管理员权限", "当前进程缺少运行初始化所需的管理员权限。",
                RunAsAdmin, "管理员权限　无");
        }

        if (result.Final is { WrapperState: RdpWrapperState.ThirdParty })
        {
            return new("检查远程桌面组件", "远程桌面服务已由第三方组件接管。",
                "先确认接管组件及用途，再决定是否继续初始化。", "RDP Wrapper　第三方接管");
        }

        // 提前退出时的快照可能只是预检结果，无法据此判断启用后的监听。
        if (!result.Success && !result.Steps.Any(step => step.Key == "verify"))
        {
            return result.Final is { WrapperState: RdpWrapperState.Unknown }
                ? new("检查远程桌面组件", "无法确认远程桌面服务由哪个组件接管。", RunAsAdmin)
                : Unknown;
        }

        InitWizardFailureReport report = snapshot switch
        {
            { WrapperState: RdpWrapperState.NotInstalled } => new(
                "启用远程桌面组件", "检测时远程桌面组件仍未启用。", CheckLog),
            { ServiceState: RdpServiceState.Stopped or RdpServiceState.Paused } => new(
                "启动远程桌面服务", "检测时远程桌面服务未运行。", CheckLog),
            { ServiceState: RdpServiceState.Pending } => new(
                "检查远程桌面服务", "远程桌面服务仍在切换状态。", "等待服务状态稳定后，点「重试初始化」。"),
            { ServiceState: RdpServiceState.Unknown } => new(
                "检查远程桌面服务", "无法确认远程桌面服务的运行状态。", Retry),
            { IniState: RdpSupportState.NotSupported or RdpSupportState.Ambiguous } => new(
                "检查 INI 配置", "当前 INI 缺少与系统版本匹配的配置段。", "检查网络后重试初始化，以重新获取适配配置。"),
            { ListenerState: RdpListenerState.Absent, WrapperState: RdpWrapperState.Installed, IniState: RdpSupportState.FullySupported } => new(
                "启动远程桌面监听", "远程桌面监听未启动，暂时无法远程登录。", "重启电脑后，重新打开 Yomori 再试。"),
            { ListenerState: RdpListenerState.Absent } => new(
                "启动远程桌面监听", "远程桌面监听未启动，暂时无法远程登录。", CheckLog),
            { ListenerState: RdpListenerState.Unknown } => new(
                "检查远程桌面监听", "无法确认远程桌面监听状态。", Retry),
            _ => Unknown,
        };
        return report with { KeyDetails = FormatSnapshotDetails(snapshot) };
    }

    private static string FormatSnapshotDetails(RdpUnlockSnapshot snapshot)
    {
        var details = new List<string>
        {
            $"RDP Wrapper　{RdpProbeText.WrapperLabel(snapshot.WrapperState)} · TermService　{RdpProbeText.ServiceLabel(snapshot.ServiceState)}",
            $"RDP-Tcp　{RdpProbeText.ListenerLabel(snapshot.ListenerState)} · INI　{RdpProbeText.SupportLabel(snapshot.IniState)}",
        };

        var versions = new List<string>();
        if (!string.IsNullOrWhiteSpace(snapshot.TermsrvVersion))
        {
            versions.Add($"termsrv.dll　{snapshot.TermsrvVersion}");
        }

        if (!string.IsNullOrWhiteSpace(snapshot.IniUpdated))
        {
            versions.Add($"INI 更新于 {snapshot.IniUpdated}");
        }

        if (versions.Count > 0)
        {
            details.Add(string.Join(" · ", versions));
        }

        return string.Join(Environment.NewLine, details);
    }
}
