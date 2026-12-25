using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;
using Yomori.Services;

namespace Yomori.Views;

public sealed partial class RdpMultiViewPage
{
    private static int _codexActive;
    private CodexDialog? _codexDialog;

    private async void OnCodexRequested(object? sender, string id)
    {
        if (!_pageAlive || sender is not RdpSurfaceCell cell || cell.ChannelId != id ||
            Interlocked.CompareExchange(ref _codexActive, 1, 0) != 0) return;
        try
        {
            var target = VM.CodexTargetFor(id);
            if (target == null || Environment.GetEnvironmentVariable("YOMORI_SKYDIVE_PROBE") == "1")
            {
                await new ContentDialog { XamlRoot = XamlRoot, Title = "暂时无法使用 Codex", CloseButtonText = "知道了",
                    Content = "请选择本机已连接的显存直连通道，等待代理在线、画面就绪且任务结束。请先关闭弹出窗口，勿同时启用输入验证模式。" }.ShowAsync();
                return;
            }
            using var grant = CodexObservationGuard.TryObserve(ViewModels.MainViewModel.SharingTarget(id, target.User, true, target.Server));
            if (grant == null)
            {
                await new ContentDialog { XamlRoot = XamlRoot, Title = "通道正忙", Content = "同一目标正在准备任务或处理输入，请稍后再试。", CloseButtonText = "知道了" }.ShowAsync();
                return;
            }
            _codexDialog = new CodexDialog(XamlRoot, target, grant, () => _pageAlive && cell.ChannelId == id && VM.CodexTargetFor(id) == target);
            await _codexDialog.ShowAsync();
        }
        catch { FailureLog.Write("codex.dialog"); VM.AppendLog("Codex 面板未能打开或已关闭。"); }
        finally { _codexDialog = null; Interlocked.Exchange(ref _codexActive, 0); }
    }

    private sealed class CodexDialog
    {
        private readonly ContentDialog _dialog;
        private readonly Func<bool> _current;
        private readonly CodexObservationGuard _grant;
        private readonly CodexTarget _target;
        private readonly Button _login = new() { Content = "登录 ChatGPT" }, _logout = new() { Content = "注销" },
            _refresh = new() { Content = "刷新窗口" }, _preview = new() { Content = "本地预览" },
            _start = new() { Content = "同意共享并开始本轮" }, _stop = new() { Content = "立即停止" };
        private readonly ComboBox _windows = new() { PlaceholderText = "选择窗口", HorizontalAlignment = HorizontalAlignment.Stretch },
            _models = new() { PlaceholderText = "视觉模型", HorizontalAlignment = HorizontalAlignment.Stretch };
        private readonly TextBox _task = new() { PlaceholderText = "例如：标出菜单按钮的位置", MaxLength = 1000, TextWrapping = TextWrapping.Wrap };
        private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        private readonly Image _image = new() { Stretch = Stretch.Uniform, Height = 164 };
        private readonly Border _marker = new() { Width = 16, Height = 16, BorderThickness = new Thickness(3), CornerRadius = new CornerRadius(8),
            BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.OrangeRed), Visibility = Visibility.Collapsed, IsHitTestVisible = false };
        private readonly DispatcherTimer _watch = new() { Interval = TimeSpan.FromMilliseconds(400) };
        private CancellationTokenSource? _busy;
        private Task _pending = Task.CompletedTask;
        private WindowGpuCapture? _slot;
        private string? _account;
        private bool _closed;
        internal CodexDialog(XamlRoot root, CodexTarget target, CodexObservationGuard grant, Func<bool> current)
        {
            _grant = grant;
            _target = target;
            _current = current;
            var overlay = new Canvas { IsHitTestVisible = false, Children = { _marker } };
            var content = new StackPanel { Spacing = 9, Children = {
                Row(_login, _logout), _models, _windows, Row(_refresh, _preview),
                new Grid { Children = { _image, overlay } }, _task,
                new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = .8,
                    Text = "仅本轮将任务和此窗口的最新画面按需发给所选模型。请避开登录、支付等敏感内容。当前仅看图和预览下一步，不发送键鼠。停止不能撤回已发送的内容。" },
                Row(_start, _stop), _status } };
            _dialog = new ContentDialog { XamlRoot = root, Title = $"Codex · {target.Name}", CloseButtonText = "关闭",
                Content = new ScrollViewer { Content = content, MaxHeight = Math.Max(230, root.Size.Height - 220), HorizontalScrollMode = ScrollMode.Disabled } };
            _dialog.Closing += (_, _) => Revoke();
            _dialog.Opened += (_, _) => { _watch.Start(); Begin(RefreshAsync); };
            _watch.Tick += (_, _) => { if (_grant.Token.IsCancellationRequested || !_current()) Close(); };
            _windows.SelectionChanged += (_, _) => { if (_busy == null) { Clear(); Update(); } };
            _models.SelectionChanged += (_, _) => Update();
            _task.TextChanged += (_, _) => Update();
            _login.Click += (_, _) => Begin(LoginAsync);
            _logout.Click += (_, _) => Begin(LogoutAsync);
            _refresh.Click += (_, _) => Begin(RefreshAsync);
            _preview.Click += (_, _) => Begin(PreviewAsync);
            _start.Click += (_, _) => Begin(RunAsync);
            _stop.Click += (_, _) => { _busy?.Cancel(); _stop.IsEnabled = false; _status.Text = "正在停止…"; };
            _status.Text = "预览仅在本机显示。";
            Update();
        }

        private static StackPanel Row(params UIElement[] controls)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            foreach (var control in controls) row.Children.Add(control);
            return row;
        }

        internal async Task ShowAsync()
        {
            _target.Client.InputStarting += _grant.Revoke;
            try { await _dialog.ShowAsync(); }
            finally
            {
                _target.Client.InputStarting -= _grant.Revoke;
                Revoke();
                await _pending;
                Clear();
            }
        }
        private void Revoke() { _closed = true; _busy?.Cancel(); _watch.Stop(); }
        internal void Close() { if (!_closed) { Revoke(); _dialog.Hide(); } }
        private void Validate()
        {
            if (_closed || _grant.Token.IsCancellationRequested || !_current() || !_target.Current) throw new CodexFailure("目标已改变或其他操作已接管，本轮停止。");
        }
        private void Clear(bool retainImage = false)
        {
            var old = _slot;
            _slot = null;
            if (!retainImage) { _image.Source = null; _marker.Visibility = Visibility.Collapsed; }
            old?.Dispose();
        }
        private void Update()
        {
            bool idle = !_closed && _busy == null;
            _login.IsEnabled = _refresh.IsEnabled = _windows.IsEnabled = _models.IsEnabled = _task.IsEnabled = idle;
            _logout.IsEnabled = idle;
            _preview.IsEnabled = idle && _windows.SelectedItem is CodexWindow;
            _start.IsEnabled = idle && _slot != null && _slot.Window == _windows.SelectedItem as CodexWindow && _account != null &&
                _models.SelectedItem is string && !string.IsNullOrWhiteSpace(_task.Text);
            _stop.IsEnabled = !idle && !_closed;
        }
        private void Begin(Func<CancellationToken, Task> operation)
        {
            if (_closed || _busy != null) return;
            _pending = ExecuteAsync(operation);
        }
        private async Task ExecuteAsync(Func<CancellationToken, Task> operation)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_grant.Token);
            cts.CancelAfter(TimeSpan.FromMinutes(5));
            _busy = cts;
            Update();
            try { Validate(); await operation(cts.Token); cts.Token.ThrowIfCancellationRequested(); }
            catch (Exception ex)
            {
                // Never journal RPC bodies, model output, account details or browser arguments.
                if (!cts.IsCancellationRequested) FailureLog.Write("codex.operation", code: ex.HResult, level: FailureLog.Level.Warning);
                Clear();
                _status.Text = ex switch
                {
                    CodexFailure known => known.Message,
                    OperationCanceledException => cts.IsCancellationRequested ? "已停止。" : "Codex 超时或退出，本轮已停止。",
                    _ => "无法完成操作，请检查 Codex、代理和显存直连状态，刷新窗口后重新预览。"
                };
            }
            finally { _busy = null; Update(); }
        }
        private async Task LoginAsync(CancellationToken ct)
        {
            Clear();
            _account = null;
            _models.ItemsSource = null;
            _status.Text = "正在检查专用账户；如需登录，请在浏览器中完成。";
            using var client = await CodexAppServerClient.StartAsync(ct);
            _account = await client.LoginAsync(uri => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }), ct);
            var models = await client.ModelsAsync(ct);
            _models.ItemsSource = models;
            _models.SelectedIndex = models.Length == 0 ? -1 : 0;
            _login.Content = "刷新登录状态";
            _status.Text = models.Length == 0 ? "已登录，但账户没有可用视觉模型。" : "已登录 ChatGPT，请刷新窗口并在本地预览。";
        }
        private async Task LogoutAsync(CancellationToken ct)
        {
            Clear();
            _account = null;
            _models.ItemsSource = null;
            _login.Content = "登录 ChatGPT";
            _status.Text = "正在注销专用账户…";
            using var client = await CodexAppServerClient.StartAsync(ct);
            await client.LogoutAsync(ct);
            _status.Text = "已注销 Yomori 使用的 ChatGPT 账户。";
        }
        private async Task RefreshAsync(CancellationToken ct)
        {
            Clear();
            _windows.ItemsSource = null;
            _status.Text = "正在读取窗口列表，不上传画面…";
            var windows = await Task.Run(() => WindowGpuCapture.ListAsync(_target, ct), ct);
            Validate();
            _windows.ItemsSource = windows;
            _windows.SelectedIndex = -1;
            _status.Text = windows.Count == 0 ? "没有可用游戏窗口，请打开游戏后刷新。" : "选择窗口后点本地预览。引用过期时请刷新。";
        }
        private async Task PreviewAsync(CancellationToken ct)
        {
            Clear();
            if (_windows.SelectedItem is not CodexWindow window || window.Target != _target) return;
            _status.Text = "正在读取本地窗口…";
            _slot = await Task.Run(() => WindowGpuCapture.OpenAsync(window, ct), ct);
            await CaptureAsync(ct);
            _status.Text = "本地预览，尚未共享。请确认目标和任务。";
        }
        private async Task<CodexFrame> CaptureAsync(CancellationToken ct)
        {
            Validate();
            var slot = _slot ?? throw new CodexFailure("请重新预览。");
            var frame = await Task.Run(() => slot.ReadAsync(ct), ct);
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream))
            {
                writer.WriteBytes(Convert.FromBase64String(frame.Png));
                await writer.StoreAsync();
                writer.DetachStream();
            }
            stream.Seek(0);
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);
            Validate();
            ct.ThrowIfCancellationRequested();
            _image.Source = bitmap;
            return frame;
        }
        private async Task RunAsync(CancellationToken ct)
        {
            if (_slot == null || _slot.Window != _windows.SelectedItem as CodexWindow || _account is not string account ||
                _models.SelectedItem is not string model || string.IsNullOrWhiteSpace(_task.Text)) return;
            _status.Text = "正在核实模型和工具权限…";
            using var client = await CodexAppServerClient.StartAsync(ct);
            client.Rpc.SharingRevoked = _grant.Token;
            CodexFrame? frame = null;
            var session = new CodexChannelSession(client, async token => frame = await CaptureAsync(token), Validate, message => _status.Text = message);
            var proposal = await session.RunAsync(account, model, _task.Text.Trim(), ct);
            Validate();
            if (proposal is { X: int x, Y: int y } && frame != null)
            {
                double scale = Math.Min(_image.ActualWidth / frame.Width, _image.ActualHeight / frame.Height);
                Canvas.SetLeft(_marker, (_image.ActualWidth - frame.Width * scale) / 2 + (x + .5) * scale - 8);
                Canvas.SetTop(_marker, (_image.ActualHeight - frame.Height * scale) / 2 + (y + .5) * scale - 8);
                _marker.Visibility = Visibility.Visible;
            }
            Clear(retainImage: true);
        }
    }
}
