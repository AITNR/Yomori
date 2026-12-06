// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using Yomori.Services;

namespace Yomori.Helpers;

/// <summary>
/// 文件选择器与消息框封装。
/// 必须用 Windows App SDK 1.8 的新选择器（Microsoft.Windows.Storage.Pickers）：
/// 旧的 Windows.Storage.Pickers 在"以管理员身份运行"的进程里会静默失败（点了没反应），
/// 对过滤器格式也苛刻（"." 这类写法直接抛异常，被 async void 吞掉后同样表现为没反应）。
/// 新 API 通过 WindowId 关联窗口，且不设过滤器时默认显示所有文件，两个坑都没有。
///
/// 【对话框纪律】WinUI 同一时刻只允许一个 ContentDialog 打开：第二个 <c>ShowAsync</c> 直接抛
/// COMException（"Only a single ContentDialog can be open at any time"）。而工程里大量调用是
/// <c>_ = DialogHelper.ShowMessageAsync(...)</c> 这种"发了不管"的写法 —— 异常没人接，
/// 未观察异常直接掀掉进程。所以**所有** ContentDialog 都必须从 <see cref="ShowAsync"/> 走：
/// 排队进入 + 异常就地吞掉落盘，绝不再让调用方拿到异常。
/// </summary>
public static class DialogHelper
{
    /// <summary>全局对话框闸门：保证同一时刻只有一个 ContentDialog 存活。</summary>
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>直接把续体投递到 UI 队列，避免 Task 在注册续体之前已经完成。</summary>
    internal static UiThreadAwaiter ToUiThreadAsync(Window window) => new(window.DispatcherQueue);

    internal readonly struct UiThreadAwaiter(DispatcherQueue queue) : INotifyCompletion
    {
        public UiThreadAwaiter GetAwaiter() => this;
        public bool IsCompleted => queue.HasThreadAccess;
        public void GetResult() { }

        public void OnCompleted(Action continuation)
        {
            if (!queue.TryEnqueue(() => continuation())) continuation();
        }
    }

    /// <summary>
    /// 在 UI 线程上交付选择器结果。
    ///
    /// 【为什么必须有这一句】Windows App SDK 1.8 的 <c>Microsoft.Windows.Storage.Pickers</c>
    /// 返回的 awaitable **不捕获 SynchronizationContext**，所以 <c>await picker.PickSingleFileAsync()</c>
    /// 之后的续体**不保证**还在 UI 线程上（实测落在 ThreadPool 上）。而调用方拿到路径第一件事
    /// 几乎都是写 x:Bind 属性 —— 生成的 setter 就是 <c>TextBlock.set_Text</c> 这类 WinRT 调用，
    /// 只能在对象所属的 UI 线程上碰，否则 COMException 0x8001010E (RPC_E_WRONG_THREAD)；
    /// 调用方又多是 <c>async void</c> 事件处理器，异常没人接 → 直接掀进程（无对话框、无日志）。
    ///
    /// 2026-10-04 在「导入配置」那一处栽过（栈：ImportConfigAsync → Tasks.Clear() → ClearItems()
    /// → HomePage.g.cs Update_VM_Tasks_Count → TextBlock.set_Text），当时只在那个调用点包了
    /// RunOnUiThreadAsync；2026-10-23 任务页「浏览」选脚本时同一个坑又踩一次
    /// （栈：OnBrowseScript → TaskConfig.set_ScriptPath → TasksPage.g.cs Update_ScriptPath
    /// → TextBlock.set_Text）。**护栏只护一半最坑**，所以收口在这里：
    /// 本类所有选择器的返回值一律在 UI 线程上交付，调用方不必自己再包一层。
    /// </summary>
    private static Task<T> ReturnToUiThreadAsync<T>(Window window, T value)
    {
        var queue = window.DispatcherQueue;
        if (queue is null || queue.HasThreadAccess)
        {
            return Task.FromResult(value);
        }

        // 故意不用 RunContinuationsAsynchronously：SetResult 是在 UI 线程的排队回调里触发的，
        // 续体就地跑完（仍在该 UI 线程），调用方 await 之后就是 UI 线程。
        var tcs = new TaskCompletionSource<T>();
        if (!queue.TryEnqueue(() => tcs.TrySetResult(value)))
        {
            // 队列已关闭（程序正在退出）：退回原线程交付，宁可冒险也别让调用方永远挂着。
            tcs.TrySetResult(value);
        }

        return tcs.Task;
    }

    public static async Task<string?> PickSaveFileAsync(string suggestedName, params (string Label, string Pattern)[] filters)
    {
        var window = App.MainWindow;
        if (window is null)
        {
            return null;
        }

        try
        {
            var picker = new FileSavePicker(window.AppWindow.Id)
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = suggestedName,
            };

            // 不设置 FileTypeChoices 时对话框本身就允许"所有文件 (*.*)"，通配项无需也不能显式添加
            foreach (var (label, pattern) in filters)
            {
                if (IsWildcard(pattern))
                {
                    continue;
                }

                picker.FileTypeChoices.Add(label, new List<string> { pattern });
            }

            var file = await picker.PickSaveFileAsync();
            return await ReturnToUiThreadAsync(window, file?.Path);
        }
        catch (Exception ex)
        {
            var detail = ex.Message;
            await ToUiThreadAsync(window);   // ContentDialog 也必须在 UI 线程上开
            await ShowMessageAsync("无法打开文件选择器", $"保存对话框出错：{detail}");
            return null;
        }
    }

    public static async Task<string?> PickOpenFileAsync(params (string Label, string Pattern)[] filters)
    {
        var window = App.MainWindow;
        if (window is null)
        {
            return null;
        }

        try
        {
            var picker = new FileOpenPicker(window.AppWindow.Id)
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            };

            // 不设置 FileTypeFilter 时默认显示所有文件 (*.*)；通配项跳过，只保留具体扩展名的过滤
            foreach (var (_, pattern) in filters)
            {
                if (IsWildcard(pattern))
                {
                    continue;
                }

                picker.FileTypeFilter.Add(pattern);
            }

            var file = await picker.PickSingleFileAsync();
            return await ReturnToUiThreadAsync(window, file?.Path);
        }
        catch (Exception ex)
        {
            var detail = ex.Message;
            await ToUiThreadAsync(window);   // ContentDialog 也必须在 UI 线程上开
            await ShowMessageAsync("无法打开文件选择器", $"打开对话框出错：{detail}");
            return null;
        }
    }

    private static bool IsWildcard(string pattern) =>
        pattern is "." or "*" or "*.*";

    public static async Task<string?> PickFolderAsync()
    {
        var window = App.MainWindow;
        if (window is null)
        {
            return null;
        }

        try
        {
            var picker = new FolderPicker(window.AppWindow.Id);
            var folder = await picker.PickSingleFolderAsync();
            return await ReturnToUiThreadAsync(window, folder?.Path);
        }
        catch (Exception ex)
        {
            await ToUiThreadAsync(window);
            await ShowMessageAsync("无法打开目录选择器", ex.Message);
            return null;
        }
    }

    public static async Task<ContentDialogResult> ShowMessageAsync(
        string title,
        string message,
        string closeText = "知道了",
        string? primaryText = null,
        string? secondaryText = null)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = message,
            CloseButtonText = closeText,
            PrimaryButtonText = primaryText,
            SecondaryButtonText = secondaryText,
        };

        return await ShowAsync(dialog);
    }

    /// <summary>
    /// 唯一允许打开 ContentDialog 的入口：补 XamlRoot → 排队 → 显示 → 吞异常。
    /// 调用方拿到的永远是结果（失败时是 <see cref="ContentDialogResult.None"/>），不会拿到异常。
    /// </summary>
    /// <remarks>
    /// <para>【结果必须在 UI 线程上交付】只有"关掉对话框"这一步天然在 UI 线程，<c>await dialog.ShowAsync()</c>
    /// 的续体落在线程池（本工程界面线程没有 SynchronizationContext），于是**方法的 Task 在线程池上完成**，
    /// 调用方的 <c>await ShowAsync(...)</c> 也跟着在线程池上继续 —— 下一句写控件就是 0x8001010E。</para>
    /// <para>2026-12-04 的致命崩溃正是这条链（<c>OnShuffleWallpaperClicked → ShowWallpaperToast
    /// → InfoBar.set_Message</c>）；另外三处（指定 INI 读 <c>box.Text</c>、诊断弹窗读剪贴板、
    /// 清空通知写侧栏）也是同一个形状。选择器那条路早就用 <see cref="ReturnToUiThreadAsync{T}"/>
    /// 收口了，对话框这条路当时漏了 —— 护栏只护一半最坑，这里补齐。</para>
    /// </remarks>
    public static async Task<ContentDialogResult> ShowAsync(ContentDialog dialog)
    {
        var window = App.MainWindow;
        if (window is null) return ContentDialogResult.None;

        await ToUiThreadAsync(window);
        if (dialog.XamlRoot is null && window.Content?.XamlRoot is { } root)
        {
            dialog.XamlRoot = root;
        }

        // 窗口还没建好 / 已经关掉：直接放弃，别让调用方因为"没反应"再抛一次
        if (dialog.XamlRoot is null)
        {
            return ContentDialogResult.None;
        }

        await Gate.WaitAsync();
        await ToUiThreadAsync(window);

        // 原生子窗口（mstscax 宿主）恒在 XAML 之上，不先藏起来对话框会被画面压住。
        // 嵌套弹窗由闸门自己按引用计数处理。
        ContentDialogResult result;
        MstscaxVisibilityGate.Enter();
        try
        {
            result = await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            // 关键：吞掉。调用方多是 fire-and-forget，抛出去就是未观察异常 = 崩溃。
            AppPaths.WriteStartupError(ex);
            result = ContentDialogResult.None;
        }
        finally
        {
            await ToUiThreadAsync(window);
            MstscaxVisibilityGate.Exit();
            // 闸门先放：下一个排队的对话框可以立刻进来，别等调用方跑完
            Gate.Release();
        }

        // 收口：让本方法的 Task 在 UI 线程上完成，调用方的续体才会回到界面线程。
        // 拿不到窗口（正在退出）就按原线程交付，宁可冒险也不让调用方永远挂着。
        return result;
    }
}
