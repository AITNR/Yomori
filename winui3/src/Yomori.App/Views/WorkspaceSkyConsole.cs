using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Yomori.Services;
using MicAction = Yomori.WorkspaceSkyConsoleSession.MicAction;

namespace Yomori;

/// <summary>UI-thread console. The workspace owns the connection and its cancellation.</summary>
internal sealed partial class WorkspaceSkyConsole : IDisposable
{
    private readonly Border _root = new();
    private WorkspaceSkyConsoleSession? _session;
    private Action? _detach;
    private bool _disposed;

    internal UIElement Element => _root;

    internal void Bind(SkyRunControl control, Func<bool> isCurrent, Action stop, bool external = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Unbind();
        var queue = _root.DispatcherQueue;
        void Dispatch(Action action)
        {
            if (queue.HasThreadAccess) action();
            else queue.TryEnqueue(() => action());
        }

        // Keep each set of input handlers bound to its original connection, including queued IME work.
        var session = new WorkspaceSkyConsoleSession(control, isCurrent, stop, external, Dispatch);
        _session = session;
        var grid = new Grid { Margin = new Thickness(8), ColumnSpacing = 6, RowSpacing = 4 };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < 4; ++i) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var input = new TextBox { MaxLength = 800, PlaceholderText = "输入问题或指令，回车发送" };
        AutomationProperties.SetName(input, "Skydive 文字指令");
        var status = new TextBlock { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
        Grid.SetRow(status, 1);
        Grid.SetColumnSpan(status, 5);
        grid.Children.Add(input);
        grid.Children.Add(status);

        Button Add(string label, int column)
        {
            var button = new Button { Content = label, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(button, column);
            grid.Children.Add(button);
            return button;
        }

        var send = Add("发送", 1);
        // Separate buttons keep a delayed mute click from turning into an open click.
        var open = Add("开麦", 2);
        var close = Add("关麦", 2);
        var cancel = Add("取消开麦", 2);
        var pause = Add("暂停", 3);
        var end = Add("停止", 4);
        ToolTipService.SetToolTip(pause, external ? "撤回本轮委派，继续时需要新申请和本机确认" : "撤回本轮共享，继续时重新核对并保持静音");
        ToolTipService.SetToolTip(close, "关闭麦克风，已接受的任务仍可继续");
        int composition = 0;

        void Render()
        {
            if (_session != session) return;
            input.IsReadOnly = !session.CanEdit;
            if (!session.Composing && input.Text != session.Draft) input.Text = session.Draft;
            send.IsEnabled = session.CanSend;
            pause.IsEnabled = session.CanPause;
            var mic = session.Microphone;
            open.Visibility = mic is MicAction.None or MicAction.Open ? Visibility.Visible : Visibility.Collapsed;
            open.IsEnabled = mic == MicAction.Open;
            close.Visibility = mic == MicAction.Close ? Visibility.Visible : Visibility.Collapsed;
            cancel.Visibility = mic == MicAction.Cancel ? Visibility.Visible : Visibility.Collapsed;
            end.Content = session.Preparing ? "取消准备" : "停止";
            end.IsEnabled = session.CanStop;
            status.Text = session.Status;
        }

        void Edit(object sender, object args) => session.Edit(input.Text, session.Composing);
        void BeginComposition(object sender, object args)
        {
            ++composition;
            session.Edit(input.Text, true);
        }
        void EndComposition(object sender, object args)
        {
            int version = composition;
            queue.TryEnqueue(() =>
            {
                if (_session == session && version == composition) session.Edit(input.Text, false);
            });
        }
        void Send()
        {
            session.Submit();
            Render();
            if (_session == session && session.CanEdit) input.Focus(FocusState.Programmatic);
        }
        void KeyDown(object sender, KeyRoutedEventArgs args)
        {
            if (args.Handled || args.Key != VirtualKey.Enter || session.Composing) return;
            args.Handled = true;
            if (!args.KeyStatus.WasKeyDown) Send();
        }
        void Click(object sender, RoutedEventArgs args)
        {
            if (_session != session) return;
            if (ReferenceEquals(sender, send)) Send();
            else if (ReferenceEquals(sender, pause)) session.Pause();
            else if (ReferenceEquals(sender, end)) session.Stop();
            else if (ReferenceEquals(sender, open)) session.ApplyMic(MicAction.Open);
            else if (ReferenceEquals(sender, close)) session.ApplyMic(MicAction.Close);
            else if (ReferenceEquals(sender, cancel)) session.ApplyMic(MicAction.Cancel);
            Render();
        }

        session.Updated += Render;
        input.TextChanging += Edit;
        input.TextCompositionStarted += BeginComposition;
        input.TextCompositionEnded += EndComposition;
        input.KeyDown += KeyDown;
        Button[] buttons = [send, open, close, cancel, pause, end];
        foreach (var button in buttons) button.Click += Click;
        _detach = () =>
        {
            session.Updated -= Render;
            input.TextChanging -= Edit;
            input.TextCompositionStarted -= BeginComposition;
            input.TextCompositionEnded -= EndComposition;
            input.KeyDown -= KeyDown;
            foreach (var button in buttons) button.Click -= Click;
        };
        session.Refresh();
        _root.Child = grid;
    }

    internal void Refresh() => _session?.Refresh();

    internal void Unbind()
    {
        var old = _session;
        _session = null;
        _detach?.Invoke();
        _detach = null;
        _root.Child = null;
        old?.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Unbind();
    }
}
