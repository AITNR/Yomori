// -*- coding: utf-8 -*-
using System;
using System.Threading.Tasks;
using System.Windows.Input;
using Yomori.Services;

namespace Yomori.Helpers;

public sealed class RelayCommand : ICommand
{
    private readonly Action<object?> _execute;
    private readonly Func<object?, bool>? _canExecute;

    public RelayCommand(Action execute, Func<bool>? canExecute = null)
        : this(_ => execute(), canExecute is null ? null : _ => canExecute())
    {
    }

    public RelayCommand(Action<object?> execute, Func<object?, bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => _canExecute?.Invoke(parameter) ?? true;

    public void Execute(object? parameter) => _execute(parameter);

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

public sealed class AsyncRelayCommand : ICommand
{
    private readonly Func<object?, Task> _execute;
    private readonly Func<object?, bool>? _canExecute;
    private bool _isRunning;

    public AsyncRelayCommand(Func<Task> execute, Func<bool>? canExecute = null)
        : this(_ => execute(), canExecute is null ? null : _ => canExecute())
    {
    }

    public AsyncRelayCommand(Func<object?, Task> execute, Func<object?, bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => !_isRunning && (_canExecute?.Invoke(parameter) ?? true);

    public async void Execute(object? parameter)
    {
        if (_isRunning)
        {
            return;
        }

        _isRunning = true;
        RaiseCanExecuteChanged();
        try
        {
            await _execute(parameter);
        }
        catch (Exception ex)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.relay-command.execute.94a3cbec", handledRoute: true);
            // 🔑 async void 里的异常没有 Task 可以承载，会直接冒到 UI 同步上下文，
            //    表现为"进程无日志地消失"——崩在哪条命令全靠猜。
            //    这里是全项目所有异步命令的统一出口，异常必须就地接住并落盘：
            //    让用户看到一次操作没成功，远好过整个程序静默退出。
            CrashLog.WriteManaged("异步命令执行失败", ex);

            // 落盘只解决"查得到"，用户眼前还得有个交代。
            // 走 UiBridge 而不是直接调 NotificationService：本文件与代理工程共用，
            // 代理里没有 NotificationService（连编译范围都不含），直接引用会让代理工期 CS0103。
            var detail = string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message;
            UiBridge.Notify("操作没完成", detail);
        }
        finally
        {
            _isRunning = false;
            RaiseCanExecuteChanged();
        }
    }

    /// <summary>
    /// 通知界面重查 <see cref="CanExecute"/>。
    /// <para>不能直接 <c>Invoke</c>：<see cref="Execute"/> 的续体落在线程池（本工程界面线程没有
    /// SynchronizationContext），XAML 收到事件后会当场调 <c>CanExecute</c> 并刷新命令状态 ——
    /// 在非 UI 线程上做这件事同样是 0x8001010E。所以这里统一切回 UI 线程再抛。</para>
    /// </summary>
    public void RaiseCanExecuteChanged()
    {
        var handler = CanExecuteChanged;
        if (handler is null)
        {
            return;
        }

        // 走 UiBridge 拿界面线程（主控端挂的是 DispatcherQueue，代理里就是就地执行）：
        // 本文件与代理共用一个源，直接写 App.MainWindow 会让代理工程编译失败。
        UiBridge.Post(() => handler(this, EventArgs.Empty));
    }
}
