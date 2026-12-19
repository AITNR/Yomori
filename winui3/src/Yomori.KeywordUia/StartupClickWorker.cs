using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Windows.Automation;
using Yomori.Models;

namespace Yomori.KeywordUia;

internal static class StartupClickWorker
{
    private const int GaRoot = 2;
    private const uint GwOwner = 4;
    private const int SwRestore = 9;
    private const uint MouseMove = 0x0001;
    private const uint MouseLeftDown = 0x0002;
    private const uint MouseLeftUp = 0x0004;
    private const uint MouseAbsolute = 0x8000;
    private const uint MouseVirtualDesk = 0x4000;
    private const uint InputMouse = 0;
    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;

    internal static int Run(string inputPath, string outputPath)
    {
        EnsurePerMonitorDpiAwareness();
        var response = new StartupClickResponse();
        var request = new StartupClickRequest();
        try
        {
            using var input = File.OpenRead(inputPath);
            if (input.Length > 262144) return 1;
            request = (StartupClickRequest)new DataContractJsonSerializer(typeof(StartupClickRequest)).ReadObject(input);
            response.Id = request.Id;
            if (!Guid.TryParseExact(request.Id, "N", out _)) return 1;
            switch (request.Action)
            {
                case "pick-window": PickWindow(request, response); break;
                case "pick-button": PickButton(request, response); break;
                case "execute": Execute(request, response); break;
                default: response.Code = "invalid-request"; break;
            }
        }
        catch (Exception error)
        {
            // Keep UI text and process paths out of diagnostics. The result carries only a fixed code.
            response.Code = File.Exists(request.AttemptPath) ? "sent-unconfirmed" : "read-failed";
            response.Message = "读取目标或执行点击时遇到系统错误。";
            _ = error.HResult;
        }

        try
        {
            using var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            new DataContractJsonSerializer(typeof(StartupClickResponse)).WriteObject(output, response);
            return 0;
        }
        catch (IOException) { return 2; }
        catch (UnauthorizedAccessException) { return 2; }
    }

    private static void PickWindow(StartupClickRequest request, StartupClickResponse response)
    {
        var hwnd = TopWindowAt(request.X, request.Y);
        if (!ReadWindow(hwnd, response))
        {
            response.Code = "no-window";
            response.Message = "指针下没有可读取的窗口。";
            return;
        }
        response.Code = "window";
    }

    private static void PickButton(StartupClickRequest request, StartupClickResponse response)
    {
        var hwnd = TopWindowAt(request.X, request.Y);
        if (!ReadWindow(hwnd, response))
        {
            response.Code = "no-window";
            response.Message = "指针下没有可读取的窗口。";
            return;
        }

        SaveRelativeLocation(hwnd, request.X, request.Y, response);
        try
        {
            var element = AutomationElement.FromPoint(new System.Windows.Point(request.X, request.Y));
            if (element is not null && TryFindInvokable(element, WindowPid(hwnd), out var button))
            {
                FillButton(button, hwnd, response);
                response.Code = "button";
                return;
            }
        }
        catch (ElementNotAvailableException) { }
        catch (InvalidOperationException) { }
        catch (COMException) { }

        response.Code = "position";
        response.Message = "此处没有可调用的 UI 自动化按钮，已记录窗口内点击落点。";
    }

    private static void Execute(StartupClickRequest request, StartupClickResponse response)
    {
        var target = request.Target;
        if (target is null || string.IsNullOrWhiteSpace(target.WindowTitle)
            || (string.IsNullOrWhiteSpace(target.ButtonName) && !HasLocation(target)))
        {
            response.Code = "invalid-config";
            response.Message = "启动后点击缺少窗口名称或按钮目标。";
            return;
        }

        var timeout = Math.Max(1000, Math.Min(60000, request.TimeoutMs));
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeout)
        {
            if (IsCancelled(request)) { response.Code = "cancelled"; return; }
            var windows = FindWindows(target, request.TargetPid);
            if (windows.Count > 1)
            {
                response.Code = "ambiguous-window";
                response.Message = "发现多个符合条件的窗口，请补充窗口标注信息。";
                return;
            }
            if (windows.Count == 1)
            {
                var hwnd = windows[0];
                var pid = WindowPid(hwnd);
                var resolution = ResolveTarget(hwnd, target);
                if (resolution.Code == "ready")
                {
                    if (IsCancelled(request)) { response.Code = "cancelled"; return; }
                    if (resolution.Element is not null)
                    {
                        if (!resolution.Element.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern)
                            || pattern is not InvokePattern invoke)
                        {
                            response.Code = "button-unavailable";
                            response.Message = "目标控件当前不可调用，请重新标注。";
                            return;
                        }
                        if (!WriteAttempt(request)) { response.Code = "cancelled"; return; }
                        try
                        {
                            invoke.Invoke();
                            response.Code = "sent";
                            response.Message = "启动点击已发送。";
                        }
                        catch
                        {
                            response.Code = "sent-unconfirmed";
                            response.Message = "点击已尝试发送，结果无法确认；任务继续按原完成判断监控。";
                        }
                        return;
                    }

                    if (resolution.UsePosition && TryClickPosition(hwnd, target, request))
                    {
                        response.Code = File.Exists(request.AttemptPath) ? "sent" : "position-not-ready";
                        response.Message = response.Code == "sent" ? "启动点击已发送。" : "目标窗口位置或遮挡状态暂不满足，正在等待。";
                        if (response.Code == "sent") return;
                    }
                    else if (resolution.UsePosition && File.Exists(request.AttemptPath))
                    {
                        response.Code = "sent-unconfirmed";
                        response.Message = "点击已尝试发送，结果无法确认；不会重复发送。";
                        return;
                    }
                }
                else if (resolution.Code is "ambiguous-button" or "target-changed")
                {
                    response.Code = resolution.Code;
                    response.Message = resolution.Code == "ambiguous-button"
                        ? "窗口中有多个相同按钮，请重新标注具体控件。"
                        : "窗口控件布局已变化，请重新标注目标。";
                    return;
                }
            }
            Thread.Sleep(100);
        }

        response.Code = IsCancelled(request) ? "cancelled" : "timeout";
        response.Message = response.Code == "timeout" ? "等待目标窗口或按钮超时。" : "启动点击已取消。";
    }

    private static (string Code, AutomationElement? Element, bool UsePosition) ResolveTarget(IntPtr hwnd, StartupClickTargetData target)
    {
        var pid = WindowPid(hwnd);
        var nodes = ReadButtons(hwnd, pid);
        var hasSelector = !string.IsNullOrWhiteSpace(target.ButtonAutomationId)
            || !string.IsNullOrWhiteSpace(target.ButtonControlType)
            || !string.IsNullOrWhiteSpace(target.ButtonClass)
            || target.ButtonPath is { Count: > 0 };
        if (hasSelector)
        {
            var matches = nodes.Where(node => MatchesMarkedButton(target, node.Data, node.Path)).ToList();
            if (matches.Count > 1) return ("ambiguous-button", null, false);
            if (matches.Count == 1) return ("ready", matches[0].Element, false);
            return ("not-ready", null, false);
        }

        var name = (target.ButtonName ?? string.Empty).Trim();
        if (name.Length == 0)
            return HasLocation(target) ? ("ready", null, true) : ("not-ready", null, false);
        var named = nodes.Where(node => string.Equals((node.Data.Name ?? string.Empty).Trim(), name,
            StringComparison.OrdinalIgnoreCase)).ToList();
        if (named.Count > 1) return ("ambiguous-button", null, false);
        if (named.Count == 1) return ("ready", named[0].Element, false);
        return HasLocation(target) ? ("ready", null, true) : ("not-ready", null, false);
    }

    private static bool MatchesMarkedButton(StartupClickTargetData target, StartupClickPathPartData data,
        IReadOnlyList<StartupClickPathPartData> path)
    {
        if (target.ButtonName.Length > 0 && !string.Equals(target.ButtonName.Trim(), data.Name.Trim(), StringComparison.OrdinalIgnoreCase)) return false;
        if (target.ButtonAutomationId.Length > 0 && !string.Equals(target.ButtonAutomationId, data.AutomationId, StringComparison.Ordinal)) return false;
        if (target.ButtonControlType.Length > 0 && !string.Equals(target.ButtonControlType, data.Type, StringComparison.Ordinal)) return false;
        if (target.ButtonClass.Length > 0 && !string.Equals(target.ButtonClass, data.Class, StringComparison.Ordinal)) return false;
        if (target.ButtonPath is { Count: > 0 } markedPath)
        {
            if (markedPath.Count != path.Count) return false;
            for (var i = 0; i < markedPath.Count; i++)
            {
                var marked = markedPath[i];
                var actual = path[i];
                if (!string.Equals(marked.Type, actual.Type, StringComparison.Ordinal)
                    || !string.Equals(marked.AutomationId, actual.AutomationId, StringComparison.Ordinal)
                    || !string.Equals(marked.Name, actual.Name, StringComparison.Ordinal)
                    || !string.Equals(marked.Class, actual.Class, StringComparison.Ordinal)) return false;
            }
        }
        return true;
    }

    private static bool TryClickPosition(IntPtr hwnd, StartupClickTargetData target, StartupClickRequest request)
    {
        if (!IsWindow(hwnd) || !IsWindowVisible(hwnd) || IsCancelled(request)) return false;
        ShowWindow(hwnd, SwRestore);
        BringWindowToTop(hwnd);
        SetForegroundWindow(hwnd);
        if (GetForegroundWindow() != hwnd || IsCancelled(request)
            || !IsWindow(hwnd) || !IsWindowVisible(hwnd) || IsIconic(hwnd)
            || !GetClientRect(hwnd, out var client) || client.Right <= client.Left || client.Bottom <= client.Top)
            return false;
        var width = client.Right - client.Left;
        var height = client.Bottom - client.Top;
        var sourceRatio = (double)target.ClientWidth / target.ClientHeight;
        var currentRatio = (double)width / height;
        if (Math.Abs(sourceRatio - currentRatio) > Math.Max(0.02, sourceRatio * 0.04)) return false;

        var point = new POINT
        {
            X = (int)Math.Round(target.LocationX!.Value * width),
            Y = (int)Math.Round(target.LocationY!.Value * height),
        };
        if (point.X < 0 || point.Y < 0 || point.X >= width || point.Y >= height) return false;
        // Recompute after activation/restoration: the window may have moved or changed DPI.
        if (!ClientToScreen(hwnd, ref point) || TopWindowAt(point.X, point.Y) != hwnd) return false;
        if (GetForegroundWindow() != hwnd || IsCancelled(request)) return false;
        if (!WriteAttempt(request)) return false;

        var left = GetSystemMetrics(SmXVirtualScreen);
        var top = GetSystemMetrics(SmYVirtualScreen);
        var virtualWidth = Math.Max(1, GetSystemMetrics(SmCxVirtualScreen));
        var virtualHeight = Math.Max(1, GetSystemMetrics(SmCyVirtualScreen));
        var ax = (int)Math.Round((point.X - left) * 65535.0 / Math.Max(1, virtualWidth - 1));
        var ay = (int)Math.Round((point.Y - top) * 65535.0 / Math.Max(1, virtualHeight - 1));
        var inputs = new[]
        {
            new INPUT { Type = InputMouse, Mouse = new MOUSEINPUT { X = ax, Y = ay, Flags = MouseMove | MouseAbsolute | MouseVirtualDesk | MouseLeftDown } },
            new INPUT { Type = InputMouse, Mouse = new MOUSEINPUT { X = ax, Y = ay, Flags = MouseMove | MouseAbsolute | MouseVirtualDesk | MouseLeftUp } },
        };
        var sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        if (sent == (uint)inputs.Length) return true;
        if (sent == 1)
        {
            // LEFTDOWN 已送达时只补一个 LEFTUP，不能再发一组完整点击。
            var release = new[]
            {
                new INPUT { Type = InputMouse, Mouse = new MOUSEINPUT { X = ax, Y = ay, Flags = MouseMove | MouseAbsolute | MouseVirtualDesk | MouseLeftUp } },
            };
            _ = SendInput(1, release, Marshal.SizeOf<INPUT>());
        }
        return false;
    }

    private static bool HasLocation(StartupClickTargetData target) => target.LocationX is >= 0 and <= 1
        && target.LocationY is >= 0 and <= 1 && target.ClientWidth > 0 && target.ClientHeight > 0;

    private static bool WriteAttempt(StartupClickRequest request)
    {
        if (IsCancelled(request)) return false;
        try
        {
            using var marker = new FileStream(request.AttemptPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            var bytes = Encoding.ASCII.GetBytes(request.Id);
            marker.Write(bytes, 0, bytes.Length);
            marker.Flush(true);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static bool IsCancelled(StartupClickRequest request) =>
        request.CancelPath.Length > 0 && File.Exists(request.CancelPath);

    private static List<IntPtr> FindWindows(StartupClickTargetData target, int targetPid)
    {
        var identityMatches = new List<IntPtr>();
        var titleMatches = new List<IntPtr>();
        var hasIdentity = !string.IsNullOrWhiteSpace(target.WindowProcessPath) || !string.IsNullOrWhiteSpace(target.WindowClass);
        var expectedTitle = (target.WindowTitle ?? string.Empty).Trim();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd) || GetAncestor(hwnd, GaRoot) != hwnd) return true;
            var pid = WindowPid(hwnd);
            if (pid <= 0) return true;
            if (!string.IsNullOrWhiteSpace(target.WindowProcessPath)
                && !string.Equals(ImageOf(pid), target.WindowProcessPath, StringComparison.OrdinalIgnoreCase)) return true;
            if (!string.IsNullOrWhiteSpace(target.WindowClass)
                && !string.Equals(WindowClass(hwnd), target.WindowClass, StringComparison.Ordinal)) return true;
            var title = WindowTitle(hwnd);
            if (title.Length == 0) return true;
            identityMatches.Add(hwnd);
            if (string.Equals(title, expectedTitle, StringComparison.OrdinalIgnoreCase)) titleMatches.Add(hwnd);
            return identityMatches.Count < 64;
        }, IntPtr.Zero);

        // Prefer the exact process that launched this task when it owns a title-matched window.
        if (targetPid > 0)
        {
            var pidTitleMatches = titleMatches.Where(hwnd => WindowPid(hwnd) == targetPid).ToList();
            if (pidTitleMatches.Count > 0) return pidTitleMatches;
        }
        if (titleMatches.Count > 0) return titleMatches;
        if (!hasIdentity) return new();

        // A title change is tolerated only when one unowned top-level window uniquely matches
        // the saved process/class identity. This prevents selecting a settings dialog or popup.
        var uniqueRoots = identityMatches.Where(hwnd => GetWindow(hwnd, GwOwner) == IntPtr.Zero).ToList();
        if (targetPid > 0)
        {
            var pidRoots = uniqueRoots.Where(hwnd => WindowPid(hwnd) == targetPid).ToList();
            if (pidRoots.Count == 1) return pidRoots;
        }
        return uniqueRoots.Count == 1 ? uniqueRoots : new();
    }

    private static List<(AutomationElement Element, StartupClickPathPartData Data, List<StartupClickPathPartData> Path)> ReadButtons(IntPtr hwnd, int pid)
    {
        var result = new List<(AutomationElement, StartupClickPathPartData, List<StartupClickPathPartData>)>();
        var root = AutomationElement.FromHandle(hwnd);
        var walker = TreeWalker.ControlViewWalker;
        var rootPath = new List<StartupClickPathPartData> { ToPathPart(root) };
        var depth = 0;
        for (var element = walker.GetFirstChild(root); element is not null; element = walker.GetNextSibling(element))
            Visit(element, 0, rootPath);
        return result;

        void Visit(AutomationElement element, int level, List<StartupClickPathPartData> parentPath)
        {
            if (result.Count >= 500 || level >= 24) return;
            try
            {
                var info = element.Current;
                if (info.ProcessId != pid || info.IsOffscreen || !info.IsEnabled) return;
                var currentPath = new List<StartupClickPathPartData>(parentPath) { ToPathPart(info) };
                if (element.TryGetCurrentPattern(InvokePattern.Pattern, out _))
                    result.Add((element, currentPath[currentPath.Count - 1], currentPath));
                for (var child = walker.GetFirstChild(element); child is not null; child = walker.GetNextSibling(child))
                    Visit(child, level + 1, currentPath);
            }
            catch (ElementNotAvailableException) { }
            catch (InvalidOperationException) { }
            catch (COMException) { }
        }
    }

    private static StartupClickPathPartData ToPathPart(AutomationElement element) => ToPathPart(element.Current);

    private static StartupClickPathPartData ToPathPart(AutomationElement.AutomationElementInformation info) => new()
    {
        Type = info.ControlType.ProgrammaticName.Replace("ControlType.", string.Empty),
        AutomationId = info.AutomationId ?? string.Empty,
        Name = info.Name ?? string.Empty,
        Class = info.ClassName ?? string.Empty,
    };

    private static bool TryFindInvokable(AutomationElement hit, int pid, out AutomationElement button)
    {
        var current = hit;
        for (var depth = 0; depth < 16 && current is not null; depth++)
        {
            try
            {
                var info = current.Current;
                if (info.ProcessId != pid) break;
                if (info.IsEnabled && !info.IsOffscreen && current.TryGetCurrentPattern(InvokePattern.Pattern, out _))
                {
                    button = current;
                    return true;
                }
                current = TreeWalker.ControlViewWalker.GetParent(current);
            }
            catch (ElementNotAvailableException) { break; }
            catch (InvalidOperationException) { break; }
            catch (COMException) { break; }
        }
        button = null!;
        return false;
    }

    private static void FillButton(AutomationElement button, IntPtr hwnd, StartupClickResponse response)
    {
        var pid = WindowPid(hwnd);
        response.ButtonPath.Clear();
        var walker = TreeWalker.ControlViewWalker;
        var current = button;
        for (var depth = 0; depth < 24 && current is not null; depth++)
        {
            var info = current.Current;
            if (info.ProcessId != pid) break;
            response.ButtonPath.Insert(0, new StartupClickPathPartData
            {
                Type = info.ControlType.ProgrammaticName.Replace("ControlType.", string.Empty),
                AutomationId = info.AutomationId,
                Name = info.Name,
                Class = info.ClassName,
            });
            if (current.Equals(AutomationElement.FromHandle(hwnd))) break;
            current = walker.GetParent(current);
        }
        var selected = button.Current;
        response.ButtonName = selected.Name ?? string.Empty;
        response.ButtonAutomationId = selected.AutomationId ?? string.Empty;
        response.ButtonControlType = selected.ControlType.ProgrammaticName.Replace("ControlType.", string.Empty);
        response.ButtonClass = selected.ClassName ?? string.Empty;
    }

    private static void SaveRelativeLocation(IntPtr hwnd, int x, int y, StartupClickResponse response)
    {
        if (!GetClientRect(hwnd, out var client) || client.Right <= client.Left || client.Bottom <= client.Top) return;
        var point = new POINT { X = x, Y = y };
        if (!ScreenToClient(hwnd, ref point)) return;
        var width = client.Right - client.Left;
        var height = client.Bottom - client.Top;
        if (point.X < 0 || point.Y < 0 || point.X >= width || point.Y >= height) return;
        response.LocationX = Math.Max(0, Math.Min(1, (double)point.X / width));
        response.LocationY = Math.Max(0, Math.Min(1, (double)point.Y / height));
        response.ClientWidth = width;
        response.ClientHeight = height;
        response.Dpi = GetDpiForWindow(hwnd);
    }

    private static bool ReadWindow(IntPtr hwnd, StartupClickResponse response)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return false;
        var pid = WindowPid(hwnd);
        if (pid <= 0) return false;
        response.WindowTitle = WindowTitle(hwnd);
        response.WindowClass = WindowClass(hwnd);
        response.WindowProcessPath = ImageOf(pid);
        return response.WindowTitle.Length > 0;
    }

    private static IntPtr TopWindowAt(int x, int y)
    {
        var hwnd = WindowFromPoint(new POINT { X = x, Y = y });
        return hwnd == IntPtr.Zero ? IntPtr.Zero : GetAncestor(hwnd, GaRoot);
    }

    private static int WindowPid(IntPtr hwnd)
    {
        GetWindowThreadProcessId(hwnd, out var pid);
        return unchecked((int)pid);
    }

    private static string WindowTitle(IntPtr hwnd)
    {
        var text = new StringBuilder(1024);
        var length = GetWindowText(hwnd, text, text.Capacity);
        return length > 0 ? text.ToString(0, length).Trim() : string.Empty;
    }

    private static string WindowClass(IntPtr hwnd)
    {
        var text = new StringBuilder(512);
        var length = GetClassName(hwnd, text, text.Capacity);
        return length > 0 ? text.ToString(0, length) : string.Empty;
    }

    private static string ImageOf(int pid)
    {
        using var process = Process.GetProcessById(pid);
        try { return process.MainModule?.FileName ?? string.Empty; }
        catch { return string.Empty; }
    }

    private static void EnsurePerMonitorDpiAwareness()
    {
        try
        {
            if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return; // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2
        }
        catch (EntryPointNotFoundException) { }
        try
        {
            if (SetProcessDpiAwareness(2) == 0) return; // PROCESS_PER_MONITOR_DPI_AWARE
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
        try { SetProcessDPIAware(); }
        catch (EntryPointNotFoundException) { }
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X; public int Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MOUSEINPUT { public int X; public int Y; public uint Data; public uint Flags; public uint Time; public UIntPtr ExtraInfo; }
    [StructLayout(LayoutKind.Explicit)] private struct INPUTUNION { [FieldOffset(0)] public MOUSEINPUT Mouse; }
    [StructLayout(LayoutKind.Sequential)] private struct INPUT { public uint Type; public INPUTUNION Union; public MOUSEINPUT Mouse { get => Union.Mouse; set => Union.Mouse = value; } }
    private delegate bool EnumWindowProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowProc callback, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, int flags);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint command);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll")] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int maxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder className, int maxCount);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hwnd, ref POINT point);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr hwnd, ref POINT point);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int command);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("shcore.dll")] private static extern int SetProcessDpiAwareness(int value);
    [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, INPUT[] inputs, int size);
}
