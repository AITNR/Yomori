using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Threading;
using System.Text;
using System.Windows.Automation;
using Yomori.Models;

namespace Yomori.KeywordUia;

internal static class Program
{
    private const int MaxNodes = 500;
    private const int MaximumDepth = 24;

    [MTAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 3 && args[0] == "startup-click")
            return StartupClickWorker.Run(args[1], args[2]);
        if (args.Length != 3 || args[0] is not ("preview" or "execute")) return 1;
        var result = new KeywordFallbackResult();
        var attempted = false;
        try
        {
            using var input = File.OpenRead(args[1]);
            if (input.Length > 262144) return 1;
            result.Diagnostic = "request";
            var request = (KeywordFallbackRequest)new DataContractJsonSerializer(typeof(KeywordFallbackRequest)).ReadObject(input);
            if (!Guid.TryParseExact(request.Id, "N", out _)) return 1;
            result.Id = request.Id;
            if (args[0] == "preview") Preview(request, result);
            else Execute(request, result, ref attempted);
        }
        catch (Exception exception)
        {
            // Fixed stage, exception type and HRESULT only; never messages, UI values or paths.
            result.Diagnostic += ":" + exception.GetType().Name + ":" + exception.HResult.ToString("x");
            result.Code = attempted ? "invoked-unconfirmed" : "probe-unavailable";
        }

        try
        {
            using var output = new FileStream(args[2], FileMode.CreateNew, FileAccess.Write, FileShare.None);
            new DataContractJsonSerializer(typeof(KeywordFallbackResult)).WriteObject(output, result);
            return 0;
        }
        catch (IOException) { return 2; }
        catch (UnauthorizedAccessException) { return 2; }
    }

    private static void Preview(KeywordFallbackRequest request, KeywordFallbackResult result)
    {
        var hwnd = Foreground();
        var pid = WindowPid(hwnd);
        var windowStatus = WindowStatus(hwnd, pid);
        if (windowStatus != "OK") { result.Code = windowStatus; return; }
        if (!SameUserAndSession(pid, out var integrity, out var admin))
        { result.Code = "identity-unavailable"; return; }

        if (!string.Equals(ImageOf(pid), request.ImagePath, StringComparison.OrdinalIgnoreCase))
        {
            result.Code = "wrong-window";
            return;
        }
        var nodes = ReadTree(hwnd, pid, out var windowClass, out var windowName, out _);
        if (!ValidWindow(hwnd, pid)) { result.Code = "foreground-unavailable"; return; }
        result.ImageSha256 = ComputeHash(request.ImagePath);
        result.WindowClass = windowClass;
        result.WindowName = windowName;
        result.LimitedTarget = integrity == 0x2000 && !admin;
        result.Buttons = Enumerable.Range(0, nodes.Length).Where(i => KeywordFallbackRule.MatchesButton(nodes[i])
            && KeywordFallbackMatch.Unique(nodes[i], nodes) == i).Select(i => nodes[i])
            .OrderByDescending(n => KeywordFallbackRule.KeywordRank(n.Name)).Take(40).ToArray();
        result.Markers = Enumerable.Range(0, nodes.Length).Where(i => KeywordFallbackRule.IsMarker(nodes[i])
            && KeywordFallbackMatch.Unique(nodes[i], nodes) == i).Select(i => nodes[i]).Take(120).ToArray();
        result.Code = nodes.Length == 0 ? "no-controls" : "preview";
    }

    private static void Execute(KeywordFallbackRequest request, KeywordFallbackResult result, ref bool attempted)
    {
        var rule = request.Rule;
        if (rule == null || !rule.IsComplete() || request.TargetPid <= 0 || request.OwnerPid <= 0 ||
            !string.Equals(rule.ImagePath, request.ImagePath, StringComparison.OrdinalIgnoreCase))
        { result.Code = "invalid-rule"; return; }

        using var current = Process.GetCurrentProcess();
        result.Diagnostic = "privilege";
        if (!SameUserAndSession(current.Id, out var selfIntegrity, out var selfAdmin) || selfIntegrity != 0x2000 || selfAdmin ||
            !SameUserAndSession(request.TargetPid, out var targetIntegrity, out var targetAdmin) || targetIntegrity != 0x2000 || targetAdmin)
        { result.Code = "requires-standard-permissions"; return; }
        result.Diagnostic = "owner";
        var owner = OpenProcess(0x100000 /* SYNCHRONIZE */, false, request.OwnerPid);
        if (owner == IntPtr.Zero) { result.Code = "owner-unavailable"; return; }
        try { RunWithOwner(owner, request, result, rule, ref attempted); }
        finally { CloseHandle(owner); }
    }

    private static void RunWithOwner(IntPtr owner, KeywordFallbackRequest request, KeywordFallbackResult result,
        KeywordFallbackRule rule, ref bool attempted)
    {
        result.Diagnostic = "target-image";
        bool OwnerAlive() => WaitForSingleObject(owner, 0) == 258;
        using var target = Process.GetProcessById(request.TargetPid);
        if (!OwnerAlive() || target.HasExited || target.StartTime.ToUniversalTime().Ticks != request.TargetStarted ||
            !string.Equals(ImageOf(target.Id), rule.ImagePath, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(rule.ImageSha256, ComputeHash(rule.ImagePath), StringComparison.OrdinalIgnoreCase))
        { result.Code = "identity-changed"; return; }

        result.Diagnostic = "desktop";
        var watch = Stopwatch.StartNew();
        IntPtr hwnd = IntPtr.Zero;
        // Do not activate any window. Wait briefly for the exact new program to show its own main UI.
        while (watch.ElapsedMilliseconds < 8000 && OwnerAlive() && !target.HasExited && !File.Exists(request.CancelPath))
        {
            target.Refresh();
            var candidate = target.MainWindowHandle;
            if (ValidWindow(candidate, request.TargetPid)) { hwnd = candidate; break; }
            Thread.Sleep(100);
        }
        if (hwnd == IntPtr.Zero) { result.Code = "foreground-unavailable"; return; }
        // An early loading response is not evidence that the app is idle. Retry observation only.
        while (watch.ElapsedMilliseconds < 8000 && !File.Exists(request.CancelPath))
        {
            result.Diagnostic = "uia-tree";
            var nodes = ReadTree(hwnd, request.TargetPid, out var windowClass, out var windowName, out var elements);
            if (!OwnerAlive() || target.HasExited || !ValidWindow(hwnd, request.TargetPid) ||
                !string.Equals(windowClass, rule.WindowClass, StringComparison.Ordinal))
            { result.Code = "foreground-unavailable"; return; }

            var decision = windowName == rule.WindowName
                ? KeywordFallbackMatch.Initial(rule, nodes, out _)
                : "wrong-window";
            if (decision == "already-running") { result.Code = decision; return; }
            if (decision is "wrong-window" or "not-idle" or "button-unavailable")
            {
                Thread.Sleep(120);
                continue;
            }
            if (decision != "ready") { result.Code = decision; return; }

            // Fully re-enumerate immediately before attempting so stale elements, changed state,
            // duplicates and activation changes never nominate another control.
            nodes = ReadTree(hwnd, request.TargetPid, out windowClass, out windowName, out elements);
            if (!OwnerAlive() || target.HasExited || !ValidWindow(hwnd, request.TargetPid) ||
                windowClass != rule.WindowClass || windowName != rule.WindowName)
            { result.Code = "foreground-unavailable"; return; }
            decision = KeywordFallbackMatch.Initial(rule, nodes, out var index);
            if (decision != "ready") { result.Code = decision; return; }
            if (!elements[index].TryGetCurrentPattern(InvokePattern.Pattern, out var invoke) || !(invoke is InvokePattern button))
            { result.Code = "button-unavailable"; return; }

            if (File.Exists(request.CancelPath)) { result.Code = "cancelled"; return; }
            // FileMode.CreateNew is an independent second gate. Flush the record before Invoke.
            result.Diagnostic = "attempt-record";
            using (var marker = new FileStream(request.AttemptPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            {
                var bytes = System.Text.Encoding.ASCII.GetBytes(request.Id);
                marker.Write(bytes, 0, bytes.Length);
                marker.Flush(true);
            }
            attempted = true;
            if (!OwnerAlive() || target.HasExited || !ValidWindow(hwnd, request.TargetPid) || File.Exists(request.CancelPath))
            { result.Code = "invoked-unconfirmed"; return; }
            result.Diagnostic = "invoke";
            button.Invoke();
            result.Diagnostic = "verify-running";

            watch.Restart();
            while (watch.ElapsedMilliseconds < 10000)
            {
                if (!OwnerAlive() || target.HasExited || !ValidWindow(hwnd, request.TargetPid) || File.Exists(request.CancelPath)) break;
                nodes = ReadTree(hwnd, request.TargetPid, out windowClass, out _, out _);
                if (windowClass != rule.WindowClass || !ValidWindow(hwnd, request.TargetPid)) break;
                if (KeywordFallbackMatch.Started(rule, nodes)) { result.Code = "confirmed"; return; }
                Thread.Sleep(180);
            }
            result.Code = "invoked-unconfirmed";
            return;
        }
        result.Code = "idle-not-confirmed";
    }

    private static KeywordFallbackNode[] ReadTree(IntPtr hwnd, int pid, out string windowClass, out string windowName,
        out AutomationElement[] elements)
    {
        var root = AutomationElement.FromHandle(hwnd);
        var info = root.Current;
        if (info.ProcessId != pid) throw new InvalidOperationException();
        windowClass = info.ClassName;
        windowName = info.Name;
        var walker = TreeWalker.ControlViewWalker;
        var nodes = new List<KeywordFallbackNode>();
        var refs = new List<AutomationElement>();
        for (var child = walker.GetFirstChild(root); child != null; child = walker.GetNextSibling(child))
            Visit(child, Array.Empty<KeywordFallbackPart>());
        elements = refs.ToArray();
        return nodes.ToArray();

        void Visit(AutomationElement node, KeywordFallbackPart[] parent)
        {
            if (nodes.Count >= MaxNodes || parent.Length >= MaximumDepth) throw new InvalidOperationException();
            var item = node.Current;
            if (item.ProcessId != pid) return;
            var type = item.ControlType.ProgrammaticName.Replace("ControlType.", "");
            // Do not read any values, document content or editable text; exclude shell title-bar controls.
            if (type == "TitleBar" || type == "MenuBar" || type == "Edit" || type == "Document" || type == "List" ||
                type == "DataGrid" || item.IsPassword) return;
            var name = item.Name;
            if (type != "Button" && new[] { "日志", "console", "log viewer", "账号", "password" }
                .Any(needle => name.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0)) return;
            var path = parent.Concat(new[] { new KeywordFallbackPart
                { Type = type, Id = item.AutomationId, Name = name, Class = item.ClassName } }).ToArray();
            nodes.Add(new KeywordFallbackNode
            {
                Name = item.Name, Type = type, Path = path, Enabled = item.IsEnabled, Visible = !item.IsOffscreen,
                Invokable = type == "Button" && node.TryGetCurrentPattern(InvokePattern.Pattern, out _),
            });
            refs.Add(node);
            for (var next = walker.GetFirstChild(node); next != null; next = walker.GetNextSibling(next))
                Visit(next, path);
        }
    }

    private static string ComputeHash(string path)
    {
        using var stream = File.OpenRead(path);
        using var sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
    }

    private static string ImageOf(int pid)
    {
        var process = OpenProcess(0x1000, false, pid);
        if (process == IntPtr.Zero) return "";
        try
        {
            var image = new StringBuilder(32768);
            var length = image.Capacity;
            return QueryFullProcessImageNameW(process, 0, image, ref length) ? image.ToString() : "";
        }
        finally { CloseHandle(process); }
    }

    private static IntPtr Foreground() => GetForegroundWindow();
    private static int WindowPid(IntPtr hwnd)
    {
        GetWindowThreadProcessId(hwnd, out var pid);
        return pid;
    }

    private static bool ValidWindow(IntPtr hwnd, int pid) => WindowStatus(hwnd, pid) == "OK";

    private static string WindowStatus(IntPtr hwnd, int pid)
    {
        if (!Environment.UserInteractive || hwnd == IntPtr.Zero || pid <= 0 || WindowPid(hwnd) != pid || Foreground() != hwnd)
            return "foreground-unavailable";
        if (GetAncestor(hwnd, 2) != hwnd || GetWindow(hwnd, 4) != IntPtr.Zero) return "not-main-window";
        if (!IsWindowVisible(hwnd) || !IsWindowEnabled(hwnd) || IsIconic(hwnd)) return "inactive-window";
        // Accessibility frameworks can own enabled, hidden utility HWNDs that are not blockers.
        // Refuse every visible owned top-level window, even when a hidden one appears first in Z order.
        var blocked = false;
        var scan = EnumWindows((other, _) =>
        {
            if (other == hwnd || !IsWindowVisible(other) || GetAncestor(other, 3 /* GA_ROOTOWNER */) != hwnd)
                return true;
            blocked = true;
            return false;
        }, IntPtr.Zero);
        return blocked || !scan ? "blocking-popup" : "OK";
    }

    private static bool SameUserAndSession(int pid, out int integrity, out bool administrator)
    {
        integrity = -1;
        administrator = true;
        using var process = Process.GetProcessById(pid);
        using var current = Process.GetCurrentProcess();
        if (current.SessionId == 0 || current.SessionId != process.SessionId) return false;
        var handle = OpenProcess(0x1000, false, pid);
        if (handle == IntPtr.Zero) return false;
        try
        {
            // WindowsPrincipal may need to duplicate a primary token to check group membership;
            // this access is only used for identity and the administrator deny gate, never to launch.
            if (!OpenProcessToken(handle, 0x0A /* TOKEN_QUERY | TOKEN_DUPLICATE */, out var token)) return false;
            try
            {
                using var caller = WindowsIdentity.GetCurrent();
                using var target = new WindowsIdentity(token);
                if (caller.User == null || !caller.User.Equals(target.User)) return false;
                GetTokenInformation(token, 25, IntPtr.Zero, 0, out var size);
                if (size <= 0 || size > 1024) return false;
                var data = Marshal.AllocHGlobal(size);
                try
                {
                    if (!GetTokenInformation(token, 25, data, size, out _)) return false;
                    var sid = Marshal.ReadIntPtr(data);
                    var count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
                    if (count < 1) return false;
                    administrator = new WindowsPrincipal(target).IsInRole(WindowsBuiltInRole.Administrator);
                    integrity = Marshal.ReadInt32(GetSidSubAuthority(sid, count - 1));
                    return true;
                }
                finally { Marshal.FreeHGlobal(data); }
            }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(handle); }
    }

    private delegate bool EnumerateWindow(IntPtr window, IntPtr payload);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumerateWindow callback, IntPtr payload);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int process);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, StringBuilder name, ref int length);
    [DllImport("advapi32.dll")] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll")] private static extern bool GetTokenInformation(IntPtr token, int kind, IntPtr data, int length, out int written);
    [DllImport("advapi32.dll")] private static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);
    [DllImport("advapi32.dll")] private static extern IntPtr GetSidSubAuthority(IntPtr sid, int index);
}
