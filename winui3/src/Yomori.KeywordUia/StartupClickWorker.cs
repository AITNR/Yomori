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
        catch (UnauthorizedAccessException) when (request.Action is "pick-window" or "pick-button")
        {
            response.Code = "access-denied";
            response.Message = "Windows 无法读取此窗口的无障碍信息，请检查主控与目标软件的运行权限。";
        }
        catch (ElementNotAvailableException) when (request.Action is "pick-window" or "pick-button")
        {
            response.Code = "target-vanished";
            response.Message = "目标窗口或控件已关闭，请打开目标软件后重新标注。";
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
        if (ReadPickedWindow(request, response, out _)) response.Code = "window";
    }

    private static void PickButton(StartupClickRequest request, StartupClickResponse response)
    {
        if (!ReadPickedWindow(request, response, out var hwnd)) return;
        var root = AutomationElement.FromHandle(hwnd);
        var hit = AutomationElement.FromPoint(new System.Windows.Point(request.X, request.Y));
        if (hit is not null && TryFindInvokable(hit, root, WindowPid(hwnd), out var button) && FillButton(button, root, response))
        {
            response.Code = "button";
            return;
        }

        response.Code = "button-unavailable";
        response.Message = "指针下没有可读取名称的 Windows 无障碍控件。请拖到目标按钮上重试。";
    }

    private static bool ReadPickedWindow(StartupClickRequest request, StartupClickResponse response, out IntPtr hwnd)
    {
        hwnd = TopWindowAt(request.X, request.Y);
        var pid = WindowPid(hwnd);
        if (!IsWindow(hwnd) || !IsWindowVisible(hwnd) || IsIconic(hwnd) || pid <= 0 || pid == request.ExcludePid
            || hwnd == GetDesktopWindow() || hwnd == GetShellWindow()
            || WindowClass(hwnd) is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "WorkerW" or "Progman")
        {
            response.Code = "no-window";
            response.Message = "请把标注拖到主控桌面上打开的目标软件窗口。";
            return false;
        }

        response.WindowTitle = StartupClickWindowTitle.Normalize(WindowTitle(hwnd));
        if (response.WindowTitle.Length == 0)
        {
            response.Code = "no-window-keyword";
            response.Message = "此窗口标题没有可用的关键词，请填写目标窗口关键词。";
            return false;
        }
        response.WindowClass = StartupClickWindowTitle.ClassKey(WindowClass(hwnd));
        response.WindowProcessPath = ImageOf(pid);
        return true;
    }

    private static void Execute(StartupClickRequest request, StartupClickResponse response)
    {
        var target = request.Target;
        var keywords = StartupClickWindowTitle.Normalize(target?.WindowKeywords ?? target?.WindowTitle);
        if (target is null || keywords.Length == 0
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
            var windows = FindWindows(target, keywords, request.TargetPid);
            if (windows.Count > 1)
            {
                response.Code = "ambiguous-window";
                response.Message = "发现多个符合条件的窗口，请补充窗口标注信息。";
                return;
            }
            if (windows.Count == 1)
            {
                var hwnd = windows[0];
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
            || !string.IsNullOrWhiteSpace(target.ButtonFrameworkId)
            || target.ButtonPath is { Count: > 0 };
        if (hasSelector)
        {
            var matches = nodes.Where(node => MatchesMarkedButton(target, node.Data, node.Path)
                && (string.IsNullOrEmpty(target.ButtonFrameworkId)
                    || string.Equals(target.ButtonFrameworkId, node.FrameworkId, StringComparison.Ordinal))).ToList();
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
                    // The root Name can mirror the versioned window title.
                    || (i != 0 && !string.Equals(marked.Name, actual.Name, StringComparison.Ordinal))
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

    private static List<IntPtr> FindWindows(StartupClickTargetData target, string keywords, int targetPid)
    {
        var matches = new List<IntPtr>();
        var launchedMatches = new List<IntPtr>();
        var hasImage = !string.IsNullOrWhiteSpace(target.WindowProcessPath);
        var expectedClass = StartupClickWindowTitle.ClassKey(target.WindowClass);
        // A controller and a channel can install the same script under different directories.
        var matchExecutableName = target.MatchExecutableName && expectedClass.Length > 0;
        var expectedImage = matchExecutableName ? Path.GetFileName(target.WindowProcessPath) : target.WindowProcessPath;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd) || GetAncestor(hwnd, GaRoot) != hwnd) return true;
            var pid = WindowPid(hwnd);
            if (pid <= 0 || (pid != targetPid && !hasImage)) return true;
            if (!StartupClickWindowTitle.Matches(WindowTitle(hwnd), keywords)) return true;
            if (expectedClass.Length > 0
                && !string.Equals(StartupClickWindowTitle.ClassKey(WindowClass(hwnd)), expectedClass, StringComparison.Ordinal)) return true;
            if (hasImage)
            {
                var image = ImageOf(pid);
                if (matchExecutableName) image = Path.GetFileName(image);
                if (!string.Equals(image, expectedImage, StringComparison.OrdinalIgnoreCase)) return true;
            }
            matches.Add(hwnd);
            if (pid == targetPid) launchedMatches.Add(hwnd);
            return launchedMatches.Count < 2;
        }, IntPtr.Zero);
        return launchedMatches.Count > 0 ? launchedMatches : matches;
    }

    private static List<(AutomationElement Element, StartupClickPathPartData Data, List<StartupClickPathPartData> Path, string FrameworkId)> ReadButtons(IntPtr hwnd, int pid)
    {
        var result = new List<(AutomationElement, StartupClickPathPartData, List<StartupClickPathPartData>, string)>();
        var root = AutomationElement.FromHandle(hwnd);
        var walker = TreeWalker.ControlViewWalker;
        var rootPath = new List<StartupClickPathPartData> { ToPathPart(root) };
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
                    result.Add((element, currentPath[currentPath.Count - 1], currentPath, info.FrameworkId ?? string.Empty));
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

    private static bool TryFindInvokable(AutomationElement hit, AutomationElement root, int pid, out AutomationElement button)
    {
        var walker = TreeWalker.ControlViewWalker;
        var current = walker.Normalize(hit);
        for (var depth = 0; depth < 23 && current is not null && !current.Equals(root); depth++)
        {
            var info = current.Current;
            if (info.ProcessId != pid) break;
            if (current.TryGetCurrentPattern(InvokePattern.Pattern, out _))
            {
                button = current;
                return info.IsEnabled && !info.IsOffscreen && !string.IsNullOrWhiteSpace(info.Name);
            }
            current = walker.GetParent(current);
        }
        button = null!;
        return false;
    }

    private static bool FillButton(AutomationElement button, AutomationElement root, StartupClickResponse response)
    {
        if (button.Current.ProcessId != root.Current.ProcessId) return false;
        var path = new List<StartupClickPathPartData>();
        var walker = TreeWalker.ControlViewWalker;
        for (var current = button; current is not null && path.Count < 24; current = walker.GetParent(current))
        {
            var part = ToPathPart(current);
            path.Add(part);
            if (!current.Equals(root)) continue;
            part.Name = string.Empty;
            response.ButtonName = path[0].Name;
            response.ButtonAutomationId = path[0].AutomationId;
            response.ButtonControlType = path[0].Type;
            response.ButtonClass = path[0].Class;
            response.ButtonFrameworkId = button.Current.FrameworkId ?? string.Empty;
            path.Reverse();
            response.ButtonPath = path;
            return !string.IsNullOrWhiteSpace(response.ButtonName);
        }
        return false;
    }

    private static IntPtr TopWindowAt(int x, int y)
    {
        var hwnd = WindowFromPhysicalPoint(new POINT { X = x, Y = y });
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
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.MainModule?.FileName ?? string.Empty;
        }
        catch (ArgumentException) { return string.Empty; }
        catch (System.ComponentModel.Win32Exception) { return string.Empty; }
        catch (InvalidOperationException) { return string.Empty; }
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
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPhysicalPoint(POINT point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, int flags);
    [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int maxCount);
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
