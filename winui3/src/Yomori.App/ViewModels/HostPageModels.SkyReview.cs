using Microsoft.UI.Xaml.Controls;
using Yomori.Contracts;
using Yomori.Domain.Skydive;
using Yomori.Services;

namespace Yomori.ViewModels;

internal sealed partial class HostPageModels
{
    private static ContentDialog SkyReviewPrompt(SkyInspection view)
    {
        var (review, observe, preview, frames, readerPid, navigation) =
            (view.Review, view.Observe, view.Preview, view.Frames, view.ReaderPid, view.Navigation);
        var text = $"{view.Program} · {view.Width} × {view.Height}\n仅显示检查时的前台程序和客户区尺寸。未开启 AI 会话或授予控制权。";
        var prompt = new ContentDialog { Title = "Skydive 目标检查", Content = text,
            CloseButtonText = "关闭", DefaultButton = ContentDialogButton.Close };
        if (review is Guid code)
        {
            prompt.Content = $"{text}\n\nMCP 确认码 {code:N}\n请与发起方核对完整确认码。{(observe ? "允许后可核对同一程序名和尺寸最多五次，点「停止限时核对」撤回。" : "允许后仅返回一次上面的程序名和尺寸。")}请保持窗口在前台，请求发起 30 秒后失效。";
            prompt.PrimaryButtonText = observe ? "允许限时核对" : "允许读取一次";
            if (preview)
            {
                prompt.Title = "向 MCP 调用方共享一张窗口缩略图？";
                prompt.Content = $"{text}\n\n确认码 {code:N}\n请核对完整确认码。允许后 30 秒时限内的下一次查询会读取此窗口当时的画面，可能包含个人信息。仅发送一张 PNG，不授予键盘或鼠标权限。离开前台即撤销。";
                prompt.PrimaryButtonText = "允许共享一张";
            }
            if (frames)
            {
                prompt.Title = "向 MCP 调用方共享最多五张窗口缩略图？";
                prompt.Content = $"{text}\n\n确认码 {code:N}\n请核对完整确认码。申请发起后 30 秒内，对方可分次查看当前窗口，最多五张 PNG，可能包含个人信息。每次间隔至少一秒。离开前台即撤销，无键盘或鼠标权限。";
                prompt.PrimaryButtonText = "允许最多五张";
            }
            if (readerPid > 0)
            {
                prompt.Title = "允许本机进程连续读取前台窗口画面？";
                prompt.Content = $"{text}\n\n确认码 {code:N}\n本机读者进程 PID {readerPid}。请核对程序、读者和确认码。对方可以读取并保存原尺寸画面，可能包含个人信息。申请发起后最多 30 秒，可随时停止。失焦即撤销，不授予输入权限。";
                prompt.PrimaryButtonText = "允许连续共享";
            }
            if (ReviewedPointer.TryRead(navigation, out var point))
            {
                string action = point.Gesture switch
                {
                    "click" => "左键单击", "right_click" => "右键单击", "middle_click" => "中键单击",
                    "move" => "不按任何按钮", "scroll_up" => "向上滚动一格", "scroll_down" => "向下滚动一格",
                    "drag" => $"按住左键直线拖动到 ({point.EndX}, {point.EndY})，用时 300 毫秒",
                    _ => throw new InvalidOperationException()
                };
                prompt.Title = "允许这一次鼠标操作？";
                prompt.Content = $"{text}\n\n确认码 {code:N}\n请核对程序和完整确认码。以客户区左上角为 (0,0)，移动到 ({point.X}, {point.Y})，{action}。界面内容可能变化，操作可能提交或更改内容。申请发起后 30 秒内有效，尺寸变化或失焦即取消。不会共享图片。";
                prompt.PrimaryButtonText = "允许执行一次";
            }
            else if (navigation != null)
            {
                var keys = navigation.Split(',');
                if (keys.Length is < 1 or > 5) throw new InvalidOperationException();
                string direction = string.Join(" → ", keys.Select(key => key switch
                {
                    "up" => "上", "down" => "下", "left" => "左", "right" => "右",
                    _ when keys.Length == 1 && ReviewedKey.Allowed(key) => key.ToUpperInvariant(),
                    _ => throw new InvalidOperationException()
                }));
                bool chord = navigation.Contains('+');
                prompt.Title = chord ? $"允许同时按下「{direction}」？" : $"允许按一次「{direction}」？";
                prompt.Content = $"{text}\n\n确认码 {code:N}\n核对完整确认码和当前程序。发起后 30 秒内允许调用方按一次「{direction}」，可能输入文字、提交或删除内容。后台会核对画面，不向调用方发送图片。投递后立即释放，回执不明时请人工检查。";
                if (chord) prompt.Content += "\n这是一次组合键，可能触发当前程序的快捷操作。按下后逆序释放。";
                prompt.PrimaryButtonText = $"允许一次「{direction}」";
                if (keys.Length > 1)
                {
                    prompt.Title = $"允许按顺序执行 {keys.Length} 次方向键？";
                    prompt.Content = $"{text}\n\n确认码 {code:N}\n方向顺序为 {direction}。发起后 30 秒内，调用方可逐步改变当前选择。每步重新核对窗口并释放输入，不向调用方共享画面。离开前台或交还后不能继续。";
                    prompt.PrimaryButtonText = $"允许这 {keys.Length} 步";
                }
            }
            prompt.CloseButtonText = "拒绝";
        }
        return prompt;
    }

    private static async Task SkyInspectAsync(WorkspaceTile tile, long window, Guid binding,
        CancellationTokenSource stop, Func<bool> current, Action<string> status,
        Func<ContentDialog, Task<ContentDialogResult>> confirm)
    {
        var ct = stop.Token;
        var view = await tile.InspectSkyAsync(window);
        if (view.Review is not Guid ticket)
        {
            await confirm(SkyReviewPrompt(view));
            status("目标检查结束，未授权共享或控制。");
            return;
        }
        var queue = tile.Body.DispatcherQueue;
        Task? revocation = null;
        Task Revoke() => revocation ??= tile.RevokeLiveAsync(window, ticket, binding);
        using var cancel = ct.Register(() =>
        {
            if (queue.HasThreadAccess) _ = Revoke();
            else queue.TryEnqueue(() => { _ = Revoke(); });
        });
        bool approved = false, terminal = false;
        try
        {
            var decision = await confirm(SkyReviewPrompt(view));
            if (decision != ContentDialogResult.Primary || !current()) { status("已拒绝本次请求。"); return; }
            approved = true;
            await tile.ReviewSkyAsync(window, ticket, true, view.Preview, view.Navigation, view.Frames, view.ReaderPid);
            if (!view.Observe && current())
            {
                // A single metadata query is not a progress stream. Keep the original foreground
                // binding alive until expiry so a focus loss can still cancel an unclaimed query.
                status("已授权读取一次目标名称与尺寸，最多 30 秒，随时可撤回。");
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                return;
            }
            var started = Environment.TickCount64;
            while (current() && Environment.TickCount64 - started < 30000)
            {
                var state = await tile.SkyProgressAsync(window, ticket);
                if (!current()) break;
                if (SkyStop.Terminal(state)) { terminal = true; status(SkyStop.Message(state)); return; }
                status(state switch
                {
                    "armed" => "已授权一次输入，可立即撤销。",
                    "executing" => "正在执行，点击停止并释放输入。",
                    "releasing" => "等待释放回执…",
                    "video" => "正在连续共享，可立即停止。",
                    "sharing" => "等待对方读取图片，可立即撤销。",
                    "paused" => "已暂停，可立即撤销。",
                    _ when state.StartsWith("armed:", StringComparison.Ordinal) => $"已投递 {state[6..]} 步，可立即撤销。",
                    _ when state.StartsWith("frames:", StringComparison.Ordinal) => $"已共享 {state[7..]} 张，可立即撤销。",
                    _ => "正在限时核对，可立即停止。"
                });
                await Task.Delay(600, ct);
            }
        }
        catch (OperationCanceledException)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.sky.inspect-cancel.15235aca", handledRoute: true);
            status("正在撤回本轮授权…");
        }
        catch (Exception error)
        {
            FailureLog.Write("sky.review", code: error.HResult, localOnly: true);
            status("目标核对未完成，请检查原窗口状态。");
        }
        finally
        {
            if (!terminal || revocation != null)
            {
                try
                {
                    await Revoke();
                    if (approved)
                    {
                        var state = await SkyStop.WaitAsync(() => tile.SkyProgressAsync(window, ticket),
                            () => tile.LiveBinding == binding, () => Task.Delay(250));
                        status(SkyStop.Message(state));
                    }
                }
                catch (Exception error)
                {
                    FailureLog.Write("sky.review-revoke", code: error.HResult, localOnly: true);
                    status("后台未确认撤权，请检查原窗口和远端输入，勿重复操作。");
                }
            }
        }
    }
}
