using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Controls;
using Yomori.Contracts;
using Yomori.Helpers;
using Yomori.Models;
using Yomori.Services;
using Yomori.ViewModels;

namespace Yomori.Views;

public sealed partial class SettingsPage
{
    private (Snapshot Basis, RdpUnlockSnapshot Component)? _rdpUninstallReview;

    private void ResetRdpUninstallReview()
    {
        _rdpUninstallReview = null;
        if (!_unloaded) RdpUninstallConfirmBar.IsOpen = false;
    }

    private void UpdateRdpUninstallButton()
    {
        var reason = _rdpBusy || _rdpDetecting ? "正在检查或处理远程桌面组件。" :
            !VM.SettingsOnline || VM is not IRdpUninstallPage ? "请先连接配套后台。" :
            _rdpSnapshot?.WrapperState == RdpWrapperState.NotInstalled ? "本机未安装远程桌面解锁组件。" :
            _rdpSnapshot is not { WrapperState: RdpWrapperState.Installed, IsElevated: true } ?
                "无法确认组件来源或管理员权限，请重新检测。" : null;
        RdpUninstallButton.IsEnabled = reason == null;
        ToolTipService.SetToolTip(RdpUninstallButton, reason ?? "核对本机随包组件，确认后还原原有远程桌面服务。");
        if (reason != null) ResetRdpUninstallReview();
    }

    private async Task ReviewRdpUninstallAsync(object sender, long generation)
    {
        if (!VM.SettingsOnline || VM is not IRdpUninstallPage page || VM.SettingsState is not { } current ||
            _rdpSnapshot is not { WrapperState: RdpWrapperState.Installed, IsElevated: true } component) return;
        var installation = Path.GetFileName(component.InstallDirectory);
        if (!RdpTransactionStore.IsValidId(installation) || !Version.TryParse(component.TermsrvVersion, out var version) ||
            version.Revision < 0)
        {
            ResetRdpUninstallReview();
            SetRdpAction("无法确认随包安装编号或系统版本。旧版和第三方组件不支持在此卸载。");
            return;
        }
        if (ReferenceEquals(sender, RdpUninstallButton))
        {
            _rdpUninstallReview = (current, component);
            RdpResultBar.IsOpen = false;
            RdpUninstallConfirmBar.Message = $"将核对本机随包组件和系统版本 {version}。还原服务可能中断远程会话，请先保存工作并断开连接。";
            RdpUninstallConfirmBar.IsOpen = true;
            return;
        }
        if (!ReferenceEquals(sender, RdpUninstallConfirmBar.ActionButton) || !RdpUninstallConfirmBar.IsOpen ||
            _rdpUninstallReview is not { } review || !ReferenceEquals(review.Component, component)) return;
        ResetRdpUninstallReview();
        bool CurrentPage() => IsCurrentLoad(generation) && ReferenceEquals(_rdpSnapshot, component);
        async Task<bool> ConfirmAsync()
        {
            if (!CurrentPage()) return false;
            var answer = await DialogHelper.ShowAsync(new ContentDialog
            {
                Title = "确认卸载本机 RDP 解锁组件？",
                Content = $"系统远程桌面版本 {version}，随包安装编号 {installation}。" + Environment.NewLine +
                    "后台将备份配置，按安装记录还原远程桌面服务和相关设置。远程会话可能断开，之后可能无法再用多账户连接。" +
                    Environment.NewLine + "保留 Windows 账户、通道和凭据。不会下载工具。",
                PrimaryButtonText = "确认卸载", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
            });
            if (!CurrentPage() || answer != ContentDialogResult.Primary) return false;
            SetRdpAction("正在等待后台卸载和复查，请勿重复操作。");
            return true;
        }

        _rdpBusy = true;
        RdpUninstallOutcome outcome;
        try
        {
            SetRdpBusy(true);
            SetRdpAction("正在核对随包安装记录、组件版本和系统占用情况…");
            outcome = await page.UninstallRdpAsync(review.Basis, component.TermsrvVersion + ":" + installation,
                ConfirmAsync, CurrentPage);
        }
        finally
        {
            _rdpBusy = false;
            if (IsCurrentLoad(generation)) SetRdpBusy(false);
        }
        if (!IsCurrentLoad(generation)) return;
        if (outcome is RdpUninstallOutcome.Completed or RdpUninstallOutcome.Partial or RdpUninstallOutcome.Uncertain)
        {
            _iniRequest = null;
            var actual = await RefreshRdpSectionAsync(false, generation);
            if (!IsCurrentLoad(generation)) return;
            if (actual?.WrapperState != RdpWrapperState.NotInstalled || actual.TermsrvVersion != component.TermsrvVersion ||
                VM.SettingsState?.Position.Epoch != review.Basis.Position.Epoch || !VM.SettingsOnline)
                outcome = RdpUninstallOutcome.Uncertain;
        }
        var (title, message, severity) = outcome switch
        {
            RdpUninstallOutcome.Completed => ("已解除组件接管", "已复查原生远程桌面服务配置。账户、通道和凭据已保留，登录能力需另行验证。", InfoBarSeverity.Success),
            RdpUninstallOutcome.Partial => ("已解除接管，仍需核对", "部分设置有变化或组件目录仍有残留。请核对设置和备份记录，勿重复卸载。", InfoBarSeverity.Warning),
            RdpUninstallOutcome.Cancelled => ("已取消卸载", "未提交卸载操作。", InfoBarSeverity.Informational),
            RdpUninstallOutcome.Busy => ("后台正忙", "请等任务和维护操作结束，并关闭远程画面后再确认。", InfoBarSeverity.Warning),
            RdpUninstallOutcome.Stale => ("本次确认已失效", "后台、版本或目标已变化，或确认已超时。请重新检测。", InfoBarSeverity.Warning),
            RdpUninstallOutcome.Rejected => ("未开始还原服务", "请检查系统占用、组件版本和安装记录，再重新检测。", InfoBarSeverity.Warning),
            RdpUninstallOutcome.Unverified => ("未能核实随包组件", "请检查后台、原安装记录、未完成事务和随包文件。无法核实来源时不会调用其他卸载器。", InfoBarSeverity.Warning),
            _ => ("卸载结果待核实", "请查看后台原操作和系统事务记录，并重新检测远程桌面状态。请勿重复卸载。", InfoBarSeverity.Warning)
        };
        RdpResultBar.Title = title;
        RdpResultBar.Severity = severity;
        RdpResultBar.Message = message;
        RdpResultBar.IsOpen = true;
        SetRdpAction(message);
    }
}
