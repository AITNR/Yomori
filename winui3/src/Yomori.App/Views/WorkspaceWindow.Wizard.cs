using Microsoft.UI.Xaml.Controls;
using Yomori.Contracts;

namespace Yomori;

internal sealed partial class WorkspaceWindow
{
    private readonly TextBlock _setupStatus = Text(14);
    private Guid _offeredWizard;

    private async Task ShowWorkspaceWizardAsync()
    {
        var view = View;
        if (view.Profile is not { Policy: { } policy } profile)
            throw new InvalidOperationException("缺少工作区状态，请重新接入配套后台。");
        bool pending = policy.WizardPending;
        string Flag(bool on) => on ? "已开启" : "关闭";
        var choice = policy.UploadChoice switch { true => "曾允许上传", false => "已拒绝上传", _ => "未选择" };
        var steps = new (string Title, string Body)[]
        {
            ("核对当前工作区", $"工作区 {_id:N}\n后台进程 {policy.HostPid}，已配置 {profile.Channels.Length} 条通道。\n\n本机程序执行{Flag(view.CanRunLocal)}，会话代理{Flag(policy.AgentEnabled)}，图形宿主{Flag(view.AllowGraphics)}，手动输入{Flag(view.AllowInput)}。额外权限为 {AdditionalRights(policy)}。\n\n完成引导不会增加这些权限。如启动权限有误，请退出全部并重新选择。"),
            ("确认隐私范围", $"配置副本中的选择为「{choice}」。此工作区不上传统计或脚本日志。完成引导不会授予上传权限，也不会修改原程序选择。\n\n如需撤销副本中原有许可，请从工作区设置的「隐私与诊断」操作。"),
            ("确认运行安排", (view.Automatic ? "日历自动运行已开启。" + (pending ? "完成后，已授权的后台可在到点时执行任务。若不希望自动执行，请先返回工作区关闭日历自动运行。" : "已授权的后台可继续按日历执行。")
                : "日历自动运行已关闭。完成引导不会自动启动脚本。") + "\n\n仅退出界面会保留后台及其已受理任务。退出全部前请等待批次完成，并核对仍在使用的画面。")
        };
        for (int step = 0; step < steps.Length; )
        {
            bool last = step == steps.Length - 1;
            var content = new StackPanel { Spacing = 16 };
            content.Children.Add(new ProgressBar { Maximum = steps.Length, Value = step + 1 });
            content.Children.Add(Text(15, steps[step].Body));
            var dialog = new ContentDialog
            {
                XamlRoot = Content.XamlRoot, Title = steps[step].Title, Content = content,
                PrimaryButtonText = !last ? "下一步" : !pending ? "返回工作区" : view.Automatic ? "完成并允许按日历运行" : "完成引导",
                SecondaryButtonText = step > 0 ? "上一步" : "", CloseButtonText = pending ? "稍后核对" : "关闭",
                DefaultButton = ContentDialogButton.Close
            };
            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.None || _closed.IsCancellationRequested) return;
            step += result == ContentDialogResult.Primary ? 1 : -1;
        }
        if (!pending) return;
        if (View.Position.Epoch != view.Position.Epoch) throw new InvalidOperationException("后台已更换，请重新核对权限。");
        await SendAsync(new Command("complete-wizard", Guid.NewGuid(), view.Revision,
            Name: view.Automatic ? "automatic" : "manual", Enabled: true, Version: profile.Version));
        _message.Text = "工作区引导已完成，原有权限和隐私选择保持不变。";
    }
}
