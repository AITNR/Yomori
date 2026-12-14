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
    internal static UiThreadAwaiter ToUiThreadAsync(Window window, string? correlation = null) =>
        new(window.DispatcherQueue, correlation);

    internal readonly struct UiThreadAwaiter(DispatcherQueue? queue, string? correlation) : INotifyCompletion
    {
        public UiThreadAwaiter GetAwaiter() => this;
        public bool IsCompleted => queue is null || HasThreadAccess();
        public bool GetResult()
        {
            if (queue is null)
            {
                FailureLog.Write("dialog.dispatcher-unavailable", correlation: correlation, level: FailureLog.Level.Warning);
                return false;
            }
            return HasThreadAccess();
        }

        public void OnCompleted(Action continuation)
        {
            try
            {
                if (queue?.TryEnqueue(() => continuation()) == true) return;
                FailureLog.Write("dialog.dispatcher-rejected", correlation: correlation, level: FailureLog.Level.Warning);
            }
            catch (Exception error) { FailureLog.Write("dialog.dispatcher-enqueue", error, correlation); }

            // Let the caller finish cleanup. GetResult will report that UI access is unavailable.
            continuation();
        }

        private bool HasThreadAccess()
        {
            try { return queue?.HasThreadAccess == true; }
            catch (Exception error)
            {
                FailureLog.Write("dialog.dispatcher-thread-access", error, correlation);
                return false;
            }
        }
    }

    public static Task<string?> PickSaveFileAsync(string suggestedName, params (string Label, string Pattern)[] filters) =>
        RunPickerAsync("save", "无法打开文件选择器", async window =>
        {
            var picker = new FileSavePicker(window.AppWindow.Id)
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = suggestedName,
            };

            // 不设置 FileTypeChoices 时对话框本身就允许"所有文件 (*.*)"，通配项无需也不能显式添加
            foreach (var (label, pattern) in filters)
                if (!IsWildcard(pattern)) picker.FileTypeChoices.Add(label, new List<string> { pattern });
            return (await picker.PickSaveFileAsync())?.Path;
        });

    public static Task<string?> PickOpenFileAsync(params (string Label, string Pattern)[] filters) =>
        RunPickerAsync("open", "无法打开文件选择器", async window =>
        {
            var picker = new FileOpenPicker(window.AppWindow.Id)
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            };

            // 不设置 FileTypeFilter 时默认显示所有文件 (*.*)；通配项跳过，只保留具体扩展名的过滤
            foreach (var (_, pattern) in filters)
                if (!IsWildcard(pattern)) picker.FileTypeFilter.Add(pattern);
            return (await picker.PickSingleFileAsync())?.Path;
        });

    private static bool IsWildcard(string pattern) =>
        pattern is "." or "*" or "*.*";

    public static Task<string?> PickFolderAsync() =>
        RunPickerAsync("folder", "无法打开目录选择器", async window =>
            (await new FolderPicker(window.AppWindow.Id).PickSingleFolderAsync())?.Path);

    private static async Task<string?> RunPickerAsync(string operation, string errorTitle, Func<Window, Task<string?>> pick)
    {
        var window = App.MainWindow;
        var id = Guid.NewGuid().ToString("N");
        if (window is null)
        {
            FailureLog.Write($"dialog.picker-{operation}-no-window", correlation: id, level: FailureLog.Level.Warning);
            return null;
        }

        try
        {
            var dispatcher = ToUiThreadAsync(window, id);
            if (!await dispatcher || !IsCurrentWindow(window, id)) return null;
            var path = await pick(window).ConfigureAwait(false);
            if (!await dispatcher || !IsCurrentWindow(window, id)) return null;
            if (path is null) FailureLog.Write($"dialog.picker-{operation}-canceled", correlation: id, level: FailureLog.Level.Info);
            return path;
        }
        catch (Exception ex)
        {
            FailureLog.Write($"dialog.picker-{operation}-failed", ex, id);
            if (ReferenceEquals(App.MainWindow, window))
                await ShowCoreAsync(() => CreateMessage(errorTitle, ex.Message, "知道了", null, null), id);
            return null;
        }
    }

    public static Task<ContentDialogResult> ShowMessageAsync(
        string title,
        string message,
        string closeText = "知道了",
        string? primaryText = null,
        string? secondaryText = null) =>
        ShowCoreAsync(() => CreateMessage(title, message, closeText, primaryText, secondaryText), Guid.NewGuid().ToString("N"));

    private static ContentDialog CreateMessage(string title, string message, string closeText, string? primaryText, string? secondaryText) =>
        new()
        {
            Title = title,
            Content = message,
            CloseButtonText = closeText,
            PrimaryButtonText = primaryText,
            SecondaryButtonText = secondaryText,
        };

    /// <summary>串行显示对话框，生成 UI 线程上的结果。窗口关闭或显示失败时返回 None。</summary>
    public static Task<ContentDialogResult> ShowAsync(ContentDialog dialog) =>
        ShowCoreAsync(() => dialog, Guid.NewGuid().ToString("N"));

    private static async Task<ContentDialogResult> ShowCoreAsync(Func<ContentDialog> create, string id)
    {
        var window = App.MainWindow;
        if (window is null)
        {
            FailureLog.Write("dialog.no-window", correlation: id, level: FailureLog.Level.Warning);
            return ContentDialogResult.None;
        }

        var result = ContentDialogResult.None;
        var stage = "dialog.wait-queue";
        var held = false;
        var suspended = false;
        var dispatcher = default(UiThreadAwaiter);
        try
        {
            await Gate.WaitAsync().ConfigureAwait(false);
            held = true;
            stage = "dialog.prepare";
            dispatcher = ToUiThreadAsync(window, id);
            if (!await dispatcher || !IsCurrentWindow(window, id)) return ContentDialogResult.None;

            var dialog = create();
            if (dialog.XamlRoot is null && window.Content?.XamlRoot is { } root) dialog.XamlRoot = root;
            if (dialog.XamlRoot is null)
            {
                FailureLog.Write("dialog.no-xaml-root", correlation: id, level: FailureLog.Level.Warning);
                return ContentDialogResult.None;
            }

            suspended = true;
            MstscaxVisibilityGate.Enter(id);
            stage = "dialog.show";
            result = await dialog.ShowAsync();
            if (result == ContentDialogResult.None)
                FailureLog.Write("dialog.dismissed", correlation: id, level: FailureLog.Level.Info);
        }
        catch (Exception error)
        {
            FailureLog.Write(stage, error, id);
        }
        finally
        {
            try
            {
                if (suspended)
                {
                    var canNotify = await dispatcher && IsCurrentWindow(window, id);
                    MstscaxVisibilityGate.Exit(id, canNotify);
                    if (!canNotify) result = ContentDialogResult.None;
                }
            }
            catch (Exception error)
            {
                FailureLog.Write("dialog.release-visibility", error, id);
                result = ContentDialogResult.None;
            }
            finally { if (held) Gate.Release(); }
        }
        return result;
    }

    private static bool IsCurrentWindow(Window window, string correlation)
    {
        if (ReferenceEquals(App.MainWindow, window)) return true;
        FailureLog.Write("dialog.window-changed", correlation: correlation, level: FailureLog.Level.Warning);
        return false;
    }
}
