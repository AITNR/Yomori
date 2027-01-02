using Yomori.Domain.Skydive;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Yomori.Client;
using Yomori.Contracts;
using Yomori.Services;

namespace Yomori;

// A tile never crosses XamlRoots. Promotion only changes geometry in this window.
internal sealed partial class WorkspaceDisplay : Window
{
    private readonly Canvas _canvas = new();
    private readonly List<WorkspaceTile> _tiles = [];
    private readonly HostClient _client;
    private readonly bool _multi;
    private bool _closed;
    internal Guid Epoch { get; }
    internal bool Has(Guid id) => _tiles.Any(t => t.Target.Instance == id);
    internal int Count => _tiles.Count;
    internal WorkspaceDisplay(HostClient client, Guid epoch, SurfaceView target, bool multi = false, bool allowInput = false, Guid workspace = default)
    {
        (_client, Epoch, _multi) = (client, epoch, multi);
        var root = new Grid();
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Margin = new Thickness(8) };
        var toggle = new Button { Content = "全屏 (F11)" };
        void FullScreen(bool enabled)
        {
            try
            {
                AppWindow.SetPresenter(enabled ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Default);
                toggle.Content = enabled ? "退出全屏 (Esc)" : "全屏 (F11)";
            }
            catch (Exception error) { FailureLog.Write("workspace.fullscreen", error, localOnly: true); }
        }
        bool Full() => AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;
        toggle.Click += (_, _) => FullScreen(!Full());
        bar.Children.Add(toggle);
        if (multi) bar.Children.Add(new TextBlock { Text = "只读 · 点击小画面切换主画面", VerticalAlignment = VerticalAlignment.Center });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.Children.Add(new ScrollViewer { Content = bar, HorizontalScrollMode = ScrollMode.Enabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollMode = ScrollMode.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled });
        Grid.SetRow(_canvas, 1);
        root.Children.Add(_canvas);
        root.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.F11) { FullScreen(!Full()); e.Handled = true; }
            else if (e.Key == Windows.System.VirtualKey.Escape && Full()) { FullScreen(false); e.Handled = true; }
        };
        _canvas.SizeChanged += (_, _) => Layout(false);
        Content = root;
        AppWindow.Resize(target.Mode == "mstscax" ? new Windows.Graphics.SizeInt32(540, 220) : new Windows.Graphics.SizeInt32(1120, 760));
        Add(target);
        if (!multi && target.Mode == "direct_gpu")
        {
            var visual = new ToggleSwitch { OffContent = "静止提醒关", OnContent = "静止提醒开", MinWidth = 0 };
            ToolTipService.SetToolTip(visual, "此窗口每 5 秒抽查直传画面。持续 60 秒基本未变时同步提醒到工作区通道列表。仅上报帧序号、时间和稳定区域数量，不保存画面、不停止任务。");
            visual.Toggled += (_, _) => { if (!_closed && _tiles.Count == 1) _tiles[0].MonitorPicture(visual.IsOn); };
            bar.Children.Add(visual);
            if (workspace != Guid.Empty) AttachLiveConsole(root, bar, _tiles[0], workspace);
            var inspect = new Button { Content = "检查 Skydive 目标" };
            ToolTipService.SetToolTip(inspect, "先检查副会话前台程序和窗口尺寸。共享一张或最多五张缩略图、连续视频、单次鼠标操作、单次按键或固定顺序的多步方向键均需单独确认。");
            bar.Children.Add(inspect);
            var navigationStatus = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
            bar.Children.Add(navigationStatus);
            Guid? observation = null;
            int focus = 0;
            Guid? revoking = null;
            async Task RevokeAsync(Guid ticket)
            {
                if (_closed || observation != ticket || revoking == ticket) return;
                revoking = ticket;
                inspect.Content = "正在撤回授权";
                try
                {
                    var window = WinRT.Interop.WindowNative.GetWindowHandle(this).ToInt64();
                    var tile = _tiles[0];
                    await tile.ReviewSkyAsync(window, ticket, false);
                    if (_closed || observation != ticket) return;
                    inspect.Content = "等待停止回执";
                    var state = await SkyStop.WaitAsync(() => tile.SkyProgressAsync(window, ticket),
                        () => !_closed && observation == ticket, () => Task.Delay(250));
                    if (_closed || observation != ticket) return;
                    navigationStatus.Text = SkyStop.Message(state);
                    if (state == "timeout") { inspect.Content = "重新核对停止结果"; return; }
                }
                catch (Exception error)
                {
                    FailureLog.Write("workspace.sky-revoke", code: error.HResult, localOnly: true);
                    if (!_closed && observation == ticket)
                    {
                        inspect.Content = "重试停止核对";
                        navigationStatus.Text = "停止结果未确认，请核对远端状态。";
                    }
                    return;
                }
                finally { if (revoking == ticket) revoking = null; }
                if (!_closed && observation == ticket) { observation = null; inspect.Content = "检查 Skydive 目标"; }
            }
            async Task ResetAsync(Guid ticket)
            {
                var started = Environment.TickCount64;
                while (!_closed && observation == ticket && Environment.TickCount64 - started < 30000)
                {
                    await Task.Delay(1000);
                    if (_closed || observation != ticket || revoking == ticket) return;
                    try
                    {
                        var state = await _tiles[0].SkyProgressAsync(WinRT.Interop.WindowNative.GetWindowHandle(this).ToInt64(), ticket);
                        if (_closed || observation != ticket || revoking == ticket) return;
                        if (SkyStop.Terminal(state))
                        {
                            navigationStatus.Text = SkyStop.Message(state);
                            observation = null;
                            inspect.Content = "检查 Skydive 目标";
                            return;
                        }
                        inspect.Content = state switch
                        {
                            _ when state.StartsWith("armed:", StringComparison.Ordinal) => $"已投递 {state[6..]}，点击交还",
                            "armed" => "撤销输入授权",
                            "executing" => "停止并释放输入",
                            "releasing" => "等待释放回执",
                            _ when state.StartsWith("frames:", StringComparison.Ordinal) => $"已共享 {state[7..]}，点击撤销",
                            "video" => "停止连续画面共享",
                            "sharing" => "撤销图片共享",
                            "paused" => "已暂停，点击停止核对",
                            _ => "停止限时核对"
                        };
                    }
                    catch (Exception error)
                    {
                        FailureLog.Write("workspace.sky-progress", code: error.HResult, localOnly: true);
                        if (!_closed && observation == ticket) await RevokeAsync(ticket);
                        return;
                    }
                }
                await RevokeAsync(ticket);
            }
            Activated += (_, args) =>
            {
                if (args.WindowActivationState != WindowActivationState.Deactivated) return;
                focus++;
                if (observation is Guid ticket) _ = RevokeAsync(ticket);
            };
            inspect.Click += async (_, _) =>
            {
                var basis = focus;
                inspect.IsEnabled = false;
                try
                {
                    if (observation is Guid current) { await RevokeAsync(current); return; }
                    bool observe = false, preview = false, frames = false;
                    int readerPid = 0;
                    string? navigation = null;
                    string text;
                    Guid? review = null;
                    try
                    {
                        var view = await _tiles[0].InspectSkyAsync(WinRT.Interop.WindowNative.GetWindowHandle(this).ToInt64());
                        review = view.Review;
                        observe = view.Observe;
                        preview = view.Preview;
                        frames = view.Frames;
                        readerPid = view.ReaderPid;
                        navigation = view.Navigation;
                        text = $"{view.Program} · {view.Width} × {view.Height}\n仅显示检查时的前台程序和客户区尺寸。未开启 AI 会话或授予控制权。";
                    }
                    catch (Exception error)
                    {
                        FailureLog.Write("workspace.sky-check", code: error.HResult, level: FailureLog.Level.Warning, localOnly: true);
                        text = error is InvalidOperationException ? error.Message : "检查失败，请重新确认当前画面。";
                    }
                    if (_closed || focus != basis || root.XamlRoot == null) return;
                    var prompt = new ContentDialog { XamlRoot = root.XamlRoot, Title = "Skydive 目标检查", Content = text,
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
                    var decision = await prompt.ShowAsync();
                    if (review is Guid ticket && !_closed && focus == basis)
                    {
                        try
                        {
                            if (observe && decision == ContentDialogResult.Primary)
                            {
                                observation = ticket;
                                navigationStatus.Text = "";
                                inspect.Content = readerPid > 0 ? "停止连续画面共享" : navigation != null ? "撤销输入授权" : preview ? "撤销图片共享" : "停止限时核对";
                            }
                            await _tiles[0].ReviewSkyAsync(WinRT.Interop.WindowNative.GetWindowHandle(this).ToInt64(), ticket,
                                decision == ContentDialogResult.Primary, preview, navigation, frames, readerPid);
                            if (!_closed && observation == ticket) _ = ResetAsync(ticket);
                        }
                        catch (InvalidOperationException error)
                        {
                            if (!_closed && observation == ticket) await RevokeAsync(ticket);
                            FailureLog.Write("workspace.sky-review", code: error.HResult, localOnly: true);
                            if (!_closed && focus == basis && root.XamlRoot != null)
                                await new ContentDialog { XamlRoot = root.XamlRoot, Title = "目标确认未生效", Content = error.Message, CloseButtonText = "关闭" }.ShowAsync();
                        }
                    }
                }
                catch (Exception error) { FailureLog.Write("workspace.sky-dialog", error, localOnly: true); }
                finally { if (!_closed) inspect.IsEnabled = true; }
            };
        }
        if (allowInput && !multi && target.Mode is "mstscax_capture" or "embedded" or "direct_gpu")
            AttachManualControl(bar, root, _tiles[0]);
        Closed += (_, _) =>
        {
            _closed = true;
            foreach (var tile in _tiles) _ = tile.DetachAsync();
            _tiles.Clear();
        };
    }
    internal void Add(SurfaceView target)
    {
        if (_closed || Has(target.Instance) || _tiles.Count >= (_multi ? WorkspaceLayout.Limit : 1)) throw new InvalidOperationException("请核对现有画面。");
        var tile = new WorkspaceTile(_client, Epoch, target, _multi);
        _tiles.Add(tile);
        _canvas.Children.Add(tile.Body);
        tile.Body.Tapped += (_, e) =>
        {
            var index = _tiles.IndexOf(tile);
            if (index <= 0 || _closed) return;
            (_tiles[0], _tiles[index]) = (_tiles[index], _tiles[0]);
            Layout(true);
            e.Handled = true;
        };
        Layout(false);
    }
    internal Task RemoveAsync(Guid instance)
    {
        var tile = _tiles.SingleOrDefault(t => t.Target.Instance == instance);
        if (tile == null) return Task.CompletedTask;
        _tiles.Remove(tile);
        var released = tile.DetachAsync();
        _canvas.Children.Remove(tile.Body);
        if (_tiles.Count == 0) Close(); else Layout(false);
        return released;
    }
    internal void Reconcile(SurfaceView[] surfaces)
    {
        foreach (var tile in _tiles.ToArray())
            if (!surfaces.Any(s => s.Instance == tile.Target.Instance && s.Pid == tile.Target.Pid && s.Channel == tile.Target.Channel))
                _ = RemoveAsync(tile.Target.Instance);
    }
    private void Layout(bool animate)
    {
        if (_closed || _tiles.Count == 0) return;
        Title = "Yomori · " + (_multi ? "多画面 · " : "") + _tiles[0].Target.Channel;
        double w = _canvas.ActualWidth, h = _canvas.ActualHeight;
        if (w < 1 || h < 1) return;
        for (int i = 0; i < _tiles.Count; i++)
        {
            var body = _tiles[i].Body;
            var (left, top, width, height) = WorkspaceLayout.Place(w, h, i);
            var dx = Canvas.GetLeft(body) - left;
            var dy = Canvas.GetTop(body) - top;
            var oldWidth = body.Width;
            var oldHeight = body.Height;
            Canvas.SetLeft(body, left);
            Canvas.SetTop(body, top);
            Canvas.SetZIndex(body, i);
            body.Width = width;
            body.Height = height;
            if (!animate || !double.IsFinite(oldWidth) || Math.Abs(oldWidth - width) < 1) continue;
            var visual = ElementCompositionPreview.GetElementVisual(body);
            var motion = visual.Compositor.CreateVector3KeyFrameAnimation();
            motion.Duration = TimeSpan.FromMilliseconds(210);
            motion.InsertKeyFrame(0, new System.Numerics.Vector3((float)dx, (float)dy, 0));
            motion.InsertKeyFrame(1, System.Numerics.Vector3.Zero);
            ElementCompositionPreview.SetIsTranslationEnabled(body, true);
            visual.StartAnimation("Translation", motion);
            var scale = visual.Compositor.CreateVector3KeyFrameAnimation();
            scale.Duration = motion.Duration;
            float ratio = (float)(oldWidth / width);
            scale.InsertKeyFrame(0, new System.Numerics.Vector3(ratio, (float)(oldHeight / height), 1));
            scale.InsertKeyFrame(1, System.Numerics.Vector3.One);
            visual.StartAnimation("Scale", scale);
        }
    }
}
