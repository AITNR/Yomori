# -*- coding: utf-8 -*-
<#
.SYNOPSIS
GUI 操作回放器：读 GuiRecord.ps1 录的 JSON，按**控件身份**重新找到并点击/选中，
换分辨率、DPI、窗口位置都不依赖录时的绝对坐标。

.DESCRIPTION
必须在**目标会话的交互式桌面**里运行（作为代理的一条脚本任务即可）。
每一步的查找顺序：
  1. 按录制时的控件路径（ControlType + Name + AutomationId + 同名序号）逐层找；
  2. 找到了：优先 Invoke / Select / Toggle / ExpandCollapse（不需要管它在屏幕哪里）；
  3. 找不到：退回录制时记下的**窗口内百分比坐标**点击，并在日志里打 [fallback]。
按键步骤用 keybd_event 原样重放（含 Ctrl/Shift/Alt 修饰键状态）。

用法：
  powershell.exe -NoProfile -ExecutionPolicy Bypass -File <本文件> `
      -InputFile 'C:\ProgramData\Yomori\gui\trras.json' `
      -Log 'C:\ProgramData\Yomori\gui\replay.log'
#>
param(
    # uia（v1 录制 JSON，默认）/ annotated（v2 标注截图）/ template（v2 模板图）
    [string]$InputFile = '',
    # -Profile 是 -InputFile 的别名，子任务配置里统一写 Profile
    [string]$Profile = '',
    [ValidateSet('uia', 'annotated', 'template')][string]$Mode = 'uia',
    [string]$Log = '',
    [int]$WorkspaceProcess = 0,
    [long]$WorkspaceStarted = 0,
    [int]$WorkspaceHost = 0,
    [long]$WorkspaceHostStarted = 0
)

if ($Mode -in @('annotated', 'template') -and -not $InputFile) { $InputFile = $Profile }

$ErrorActionPreference = 'Stop'
function Assert-WorkspaceTarget {
    if (-not $WorkspaceProcess) { return }
    if ($WorkspaceProcess -le 0 -or $WorkspaceHost -le 0) { throw '独立回放目标无效。' }
    $owner = [Diagnostics.Process]::GetProcessById($WorkspaceHost)
    try {
        if ($owner.HasExited -or $owner.StartTime.ToUniversalTime().Ticks -ne $WorkspaceHostStarted) { throw '工作区后台已改变。' }
        $launcher = [Diagnostics.Process]::GetProcessById($WorkspaceProcess)
        try {
            if ($launcher.HasExited -or $launcher.StartTime.ToUniversalTime().Ticks -ne $WorkspaceStarted -or
                $launcher.SessionId -ne $owner.SessionId) { throw '回放父进程已改变。' }
        } finally { $launcher.Dispose() }
    } finally { $owner.Dispose() }
}
Assert-WorkspaceTarget
$script:ReplayRunId = if ($env:YOMORI_GUI_REPLAY_ID -cmatch '\A[0-9a-f]{12}\z') { $env:YOMORI_GUI_REPLAY_ID } else { [Guid]::NewGuid().ToString('N').Substring(0, 12) }
$script:ReplayFallbackLog = Join-Path ([System.IO.Path]::GetTempPath()) 'Yomori-GuiReplay.log'
$script:ReplayLogUnavailable = $false

# 异常必须落盘：代理用 CreateProcess 起 powershell，既没接 stdout 也没接 stderr，
# 「退出码 1」就是「脚本抛了异常」却看不到原因（2026-12-02 通道里点不成的现场）。
# 落点按「谁来跑」挑，因为 %ProgramData%\Yomori\gui 只给了管理员/AITNR 写权限，
# 普通账户（通道里的目标用户）写不进去：安装目录 → 配置 JSON 旁边 → TEMP。
if (-not $Log) {
    $logPlaces = New-Object System.Collections.Generic.List[string]
    $logPlaces.Add((Join-Path $env:ProgramData 'Yomori\gui\replay.log'))
    if ($InputFile -and (Test-Path -LiteralPath $InputFile)) {
        try { $logPlaces.Add((Join-Path (Split-Path -Parent (Resolve-Path -LiteralPath $InputFile).ProviderPath) 'GuiReplay.log')) } catch { }
    }
    $logPlaces.Add($script:ReplayFallbackLog)
    foreach ($place in $logPlaces) {
        try { [System.IO.File]::AppendAllText($place, ''); $Log = $place; break } catch { }
    }
    if (-not $Log) { $Log = $logPlaces[0] }
}
$script:RplLog = $Log
function Write-ReplayEvidence([string]$line) {
    try {
        $primaryLine = $line
        if ($script:ReplayLogUnavailable) {
            $recovery = '[{0:O}] [replay {1} pid={2}] 已恢复主回放日志写入。{3}' -f [DateTimeOffset]::Now, $script:ReplayRunId, $PID, [Environment]::NewLine
            $primaryLine = $recovery + $line
        }
        [System.IO.File]::AppendAllText($script:RplLog, $primaryLine)
        $script:ReplayLogUnavailable = $false
    } catch {
        $errorCode = $_.Exception.GetBaseException().HResult
        $prefix = ''
        if (-not $script:ReplayLogUnavailable) {
            $prefix = '[{0:O}] [replay {1} pid={2}] 主回放日志写入失败（HRESULT=0x{3:X8}）。{4}' -f [DateTimeOffset]::Now, $script:ReplayRunId, $PID, $errorCode, [Environment]::NewLine
        }
        $script:ReplayLogUnavailable = $true
        if ($script:RplLog -ne $script:ReplayFallbackLog) {
            try { [System.IO.File]::AppendAllText($script:ReplayFallbackLog, $prefix + $line); return } catch { }
        }
        try { [Console]::Error.Write($prefix + $line) } catch { }
    }
}

function Format-ReplayFailure([System.Management.Automation.ErrorRecord]$failure, [switch]$IncludeMessage) {
    $cause = $failure.Exception.GetBaseException()
    $native = if ($cause -is [System.ComponentModel.Win32Exception]) { '，Win32=' + $cause.NativeErrorCode } else { '' }
    $detail = '{0}（HRESULT=0x{1:X8}{2}）' -f $cause.GetType().FullName, $cause.HResult, $native
    if ($IncludeMessage) { $detail += '：' + ($cause.Message -replace '[\r\n]+', ' ') }
    return $detail
}

trap {
    $why = Format-ReplayFailure $_ -IncludeMessage
    if ($_.InvocationInfo) {
        $why += ' @ ' + $_.InvocationInfo.ScriptName + ':' + $_.InvocationInfo.ScriptLineNumber
    }
    if ($_.ScriptStackTrace) { $why += ' ← ' + (($_.ScriptStackTrace -split "`r?`n") -join ' ← ') }
    $text = '[{0:O}] [replay {1} pid={2}] ✗ 脚本异常：{3}{4}' -f [DateTimeOffset]::Now, $script:ReplayRunId, $PID, $why, [Environment]::NewLine
    Write-ReplayEvidence $text
    try { [Console]::Error.Write($text) } catch { }
    exit 1
}

Write-ReplayEvidence ('[{0:O}] [replay {1} pid={2}] 已进入回放脚本，模式 {3}。{4}' -f `
    [DateTimeOffset]::Now, $script:ReplayRunId, $PID, $Mode, [Environment]::NewLine)
if ($env:YOMORI_GUI_REPLAY_ID -ceq $script:ReplayRunId) {
    try { [Console]::Error.WriteLine('[Yomori-GuiReplay] entered ' + $script:ReplayRunId) }
    catch {
        Write-ReplayEvidence ('[{0:O}] [replay {1} pid={2}] 向启动器确认已进入脚本失败。{3}{4}' -f `
            [DateTimeOffset]::Now, $script:ReplayRunId, $PID, (Format-ReplayFailure $_), [Environment]::NewLine)
    }
}

if (-not $InputFile) { throw '请给 -InputFile（或 -Profile）指定 JSON 路径。' }

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName WindowsBase

# 标注点 → 屏幕坐标的换算与主控标注工具、冒烟共用同一份实现。
# 已加载过就别重复 Add-Type（同一进程里跑两次会报类型已存在）。
$mathSource = Join-Path $PSScriptRoot 'GuiLocatorMath.cs'
if ((Test-Path $mathSource) -and -not ('Yomori.Tools.GuiLocatorMath' -as [type])) {
    Add-Type -Path $mathSource
}
if (-not ('Yomori.Tools.GuiLocatorMath' -as [type])) {
    throw ('找不到坐标换算实现：' + $mathSource)
}

# G2：模板小图匹配（同一份实现给冒烟与标注工具用）
if ($Mode -eq 'template' -and -not ('Yomori.Tools.GuiTemplateMatch' -as [type])) {
    Add-Type -Path (Join-Path $PSScriptRoot 'GuiTemplateMatch.cs')
}

Add-Type -TypeDefinition @'
using System;
using System.Text;
using System.Runtime.InteropServices;
public static class GuiRplNative {
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
    [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);

    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT point);
    public static bool CursorAt(int x, int y) {
        POINT point;
        return GetCursorPos(out point) && point.X == x && point.Y == y;
    }
    public static void MoveCursor(int x, int y) {
        if (!SetCursorPos(x, y))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "SetCursorPos failed");
    }

    public static RECT GetPhysicalWindowRect(IntPtr hwnd) {
        IntPtr previous = SetThreadDpiAwarenessContext(new IntPtr(-4)); // Per Monitor V2
        if (previous == IntPtr.Zero)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "SetThreadDpiAwarenessContext failed");
        RECT rect;
        bool read;
        int readError;
        bool restored;
        int restoreError;
        try {
            read = GetWindowRect(hwnd, out rect);
            readError = read ? 0 : Marshal.GetLastWin32Error();
        } finally {
            restored = SetThreadDpiAwarenessContext(previous) != IntPtr.Zero;
            restoreError = restored ? 0 : Marshal.GetLastWin32Error();
        }
        if (!read)
            throw new System.ComponentModel.Win32Exception(readError, restored ? "GetWindowRect failed" :
                "GetWindowRect failed and restoring DPI awareness failed with Win32=" + restoreError);
        if (!restored)
            throw new System.ComponentModel.Win32Exception(restoreError, "Restoring thread DPI awareness failed");
        if (rect.Right <= rect.Left || rect.Bottom <= rect.Top)
            throw new InvalidOperationException("目标窗口边界为空。");
        return rect;
    }
    [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT point);
    [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [DllImport("user32.dll")] public static extern void SwitchToThisWindow(IntPtr hWnd, bool fAltTab);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr hWnd, StringBuilder text, int count);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);
    [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();

    public static bool OwnsPoint(IntPtr hwnd, int x, int y) {
        return hwnd != IntPtr.Zero && GetForegroundWindow() == hwnd &&
            GetAncestor(WindowFromPoint(new POINT { X = x, Y = y }), 2) == hwnd;
    }

    /// <summary>落点处最顶层的窗口（不是"前台窗口"）—— 点击真正会落到它身上。</summary>
    public static IntPtr RootAt(int x, int y) {
        IntPtr hwnd = WindowFromPoint(new POINT { X = x, Y = y });
        return hwnd == IntPtr.Zero ? IntPtr.Zero : GetAncestor(hwnd, 2);
    }

    public static int PidOf(IntPtr hwnd) {
        uint pid;
        GetWindowThreadProcessId(hwnd, out pid);
        return (int)pid;
    }

    /// <summary>把窗口顶到前台。进程在后台时 SetForegroundWindow 常被前台锁拒掉，
    /// 所以按"还原 → SwitchToThisWindow → AttachThreadInput 重试"三步走。</summary>
    public static bool Focus(IntPtr hwnd) {
        if (hwnd == IntPtr.Zero) return false;
        if (GetForegroundWindow() == hwnd) return true;
        if (IsIconic(hwnd)) ShowWindow(hwnd, 9);   // SW_RESTORE
        ShowWindow(hwnd, 5);                        // SW_SHOW
        // SwitchToThisWindow 是"未文档化但一直存在"的导出口，早于 Win10 的机器上可能没有 ——
        // 少了它只是少一条顶前台的路径，不能让整个点击崩掉。
        try { SwitchToThisWindow(hwnd, true); } catch { }
        if (GetForegroundWindow() == hwnd) return true;

        IntPtr fg = GetForegroundWindow();
        uint fgThread = 0;
        if (fg != IntPtr.Zero) { uint ignored; fgThread = GetWindowThreadProcessId(fg, out ignored); }
        uint myThread = GetCurrentThreadId();
        bool attached = fgThread != 0 && fgThread != myThread && AttachThreadInput(fgThread, myThread, true);
        SetForegroundWindow(hwnd);
        if (attached) AttachThreadInput(fgThread, myThread, false);
        if (GetForegroundWindow() == hwnd) return true;
        System.Threading.Thread.Sleep(120);
        return GetForegroundWindow() == hwnd;
    }

    /// <summary>日志用：类名 + 标题。前台/落点窗口到底是谁，一眼能看出来。</summary>
    public static string Describe(IntPtr hwnd) {
        if (hwnd == IntPtr.Zero) return "（没有窗口）";
        StringBuilder cls = new StringBuilder(256);
        GetClassName(hwnd, cls, cls.Capacity);
        StringBuilder title = new StringBuilder(512);
        GetWindowText(hwnd, title, title.Capacity);
        return "类名 " + cls.ToString() + " 标题「" + title.ToString() + "」";
    }

    public const uint LEFTDOWN = 0x0002, LEFTUP = 0x0004, RIGHTDOWN = 0x0008, RIGHTUP = 0x0010;
    public const uint KEYUP = 0x0002;
}
'@

function Write-RplLog([string]$text) {
    $line = '[{0:O}] [replay {1} pid={2}] {3}' -f [DateTimeOffset]::Now, $script:ReplayRunId, $PID, $text
    Write-Host $line
    Write-ReplayEvidence ($line + [Environment]::NewLine)
}

function Find-Window($titleContains, $processName) {
    $matched = $null
    $root = [System.Windows.Automation.AutomationElement]::RootElement
    $windows = $root.FindAll(
        [System.Windows.Automation.TreeScope]::Children,
        [System.Windows.Automation.Condition]::TrueCondition)
    foreach ($w in $windows) {
        if ($WorkspaceProcess -and $w.Current.ProcessId -ne $WorkspaceProcess) { continue }
        $proc = ''
        try { $proc = (Get-Process -Id $w.Current.ProcessId -ErrorAction SilentlyContinue).ProcessName } catch {}
        if ($Mode -eq 'uia' -and -not $WorkspaceProcess) {
            if ((-not $titleContains -or $w.Current.Name -like "*$titleContains*") -and
                (-not $processName -or $proc -like "*$processName*")) { return $w }
            continue
        }
        $titleOk = -not $titleContains -or $w.Current.Name.IndexOf($titleContains, [StringComparison]::OrdinalIgnoreCase) -ge 0
        if ($titleOk -and $proc -eq [System.IO.Path]::GetFileNameWithoutExtension($processName) -and
            $w.Current.NativeWindowHandle -ne 0 -and -not $w.Current.IsOffscreen) {
            if ($null -ne $matched) { throw '找到多个目标窗口，请在配置里填写更具体的窗口标题。' }
            $matched = $w
        }
    }
    return $matched
}

function Same-Step($el, $step) {
    $type = $el.Current.ControlType.ProgrammaticName -replace '^ControlType\.', ''
    return ($type -eq $step.c -and $el.Current.Name -eq $step.n -and $el.Current.AutomationId -eq $step.a)
}

function Resolve-ByPath($window, $path) {
    if ($WorkspaceProcess -and -not (Same-Step $window $path[0])) { throw '录制窗口已改变。' }
    $cur = $window
    # path[0] 是录制时的顶层窗口本身；回放已经拿到窗口，从第二层开始往下走。
    for ($i = 1; $i -lt $path.Count; $i++) {
        $step = $path[$i]
        $children = $cur.FindAll(
            [System.Windows.Automation.TreeScope]::Children,
            [System.Windows.Automation.Condition]::TrueCondition)
        $matches = @()
        foreach ($child in $children) {
            if (Same-Step $child $step) { $matches += $child }
        }
        $index = [int]$step.i
        if ($WorkspaceProcess -and ($matches.Count -ne 1 -or $index -ne 0)) { throw '无法唯一定位控件。' }
        if ($matches.Count -le $index) { return $null }
        $cur = $matches[$index]
        if ($WorkspaceProcess -and $cur.Current.ProcessId -ne $WorkspaceProcess) { throw '控件进程已改变。' }
    }
    return $cur
}

function Invoke-Element($el) {
    $tries = @(
        @{ n = 'Invoke';        p = [System.Windows.Automation.InvokePattern]::Pattern },
        @{ n = 'SelectionItem'; p = [System.Windows.Automation.SelectionItemPattern]::Pattern },
        @{ n = 'Toggle';        p = [System.Windows.Automation.TogglePattern]::Pattern },
        @{ n = 'ExpandCollapse';p = [System.Windows.Automation.ExpandCollapsePattern]::Pattern }
    )
    foreach ($t in $tries) {
        try {
            $pattern = $null
            if (-not $el.TryGetCurrentPattern($t.p, [ref]$pattern)) { continue }
            if ($WorkspaceProcess) {
                if ($el.Current.ProcessId -ne $WorkspaceProcess -or $el.Current.IsOffscreen -or -not $el.Current.IsEnabled -or
                    $el.Current.IsPassword -or $window.Current.NativeWindowHandle -ne $targetHwnd.ToInt32()) { throw '控件状态已改变。' }
                $again = Resolve-ByPath $window $path
                if ($null -eq $again -or -not [System.Windows.Automation.Automation]::Compare($again, $el)) { throw '控件已改变。' }
                Assert-WorkspaceTarget
                if ([GuiRplNative]::PidOf($targetHwnd) -ne $WorkspaceProcess -or
                    [GuiRplNative]::GetForegroundWindow() -ne $targetHwnd) { throw '前台窗口已改变。' }
            }
            switch ($t.n) {
                'Invoke'         { $pattern.Invoke() }
                'SelectionItem'  { $pattern.Select() }
                'Toggle'         { $pattern.Toggle() }
                'ExpandCollapse' { $pattern.Expand() }
            }
            return $t.n
        }
        catch { if ($WorkspaceProcess) { throw }; Write-RplLog ('[uia] {0} 失败：{1}' -f $t.n, (Format-ReplayFailure $_)) }
    }
    return ''
}

function Click-Point($x, $y, $button) {
    [GuiRplNative]::MoveCursor([int]$x, [int]$y)
    Start-Sleep -Milliseconds 60
    if ($button -eq 'right') {
        [GuiRplNative]::mouse_event([GuiRplNative]::RIGHTDOWN, 0, 0, 0, [UIntPtr]::Zero)
        [GuiRplNative]::mouse_event([GuiRplNative]::RIGHTUP, 0, 0, 0, [UIntPtr]::Zero)
    }
    else {
        [GuiRplNative]::mouse_event([GuiRplNative]::LEFTDOWN, 0, 0, 0, [UIntPtr]::Zero)
        [GuiRplNative]::mouse_event([GuiRplNative]::LEFTUP, 0, 0, 0, [UIntPtr]::Zero)
    }
}

function Replay-Key($act) {
    $vk = [byte][int]$act.vk
    $flags = 0
    foreach ($m in @(@{ on=[bool]$act.ctrl; vk=0x11 }, @{ on=[bool]$act.shift; vk=0x10 }, @{ on=[bool]$act.alt; vk=0x12 })) {
        if ($m.on) { [GuiRplNative]::keybd_event([byte]$m.vk, 0, 0, [UIntPtr]::Zero) }
    }
    [GuiRplNative]::keybd_event($vk, 0, 0, [UIntPtr]::Zero)
    [GuiRplNative]::keybd_event($vk, 0, [GuiRplNative]::KEYUP, [UIntPtr]::Zero)
    foreach ($m in @(@{ on=[bool]$act.ctrl; vk=0x11 }, @{ on=[bool]$act.shift; vk=0x10 }, @{ on=[bool]$act.alt; vk=0x12 })) {
        if ($m.on) { [GuiRplNative]::keybd_event([byte]$m.vk, 0, [GuiRplNative]::KEYUP, [UIntPtr]::Zero) }
    }
}

function Get-BgraFromBitmap($bmp) {
    $rect = New-Object System.Drawing.Rectangle(0, 0, $bmp.Width, $bmp.Height)
    $data = $bmp.LockBits($rect, [System.Drawing.Imaging.ImageLockMode]::ReadOnly,
                          [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    try {
        # ToGray 只接收从上到下、每行紧贴的位图；先验证跨距再读内存。
        if ($data.Stride -ne ($bmp.Width * 4)) { throw ('位图行跨距 ' + $data.Stride + ' 与宽度不符') }
        $bytes = New-Object byte[] ($data.Stride * $data.Height)
        [System.Runtime.InteropServices.Marshal]::Copy($data.Scan0, $bytes, 0, $bytes.Length)
        return ,$bytes
    }
    finally { $bmp.UnlockBits($data) }
}

$doc = Get-Content -LiteralPath $InputFile -Raw -Encoding UTF8 | ConvertFrom-Json
$title = ''
$proc = ''
if ($doc.window) {
    $title = [string]$doc.window.titleContains
    $proc = [string]$doc.window.process
}

if ($Mode -ne 'uia') {
    if ($doc.version -ne 2 -or [string]::IsNullOrWhiteSpace($proc) -or
        -not $doc.steps -or @($doc.steps | Where-Object { $_.kind -ne $Mode }).Count) {
        throw '图像回放要求 v2 配置、目标进程名及与模式一致的步骤。'
    }
    [void][GuiRplNative]::SetProcessDPIAware()
}
$stepCount = if ($Mode -eq 'uia') { @($doc.actions).Count } else { @($doc.steps).Count }
Write-RplLog ('开始回放（' + $Mode + '）：' + $InputFile + '（' + $stepCount + ' 步）；日志：' + $Log)
$window = Find-Window $title $proc
if ($null -eq $window) {
    if ($WorkspaceProcess) { throw '未找到本次启动的父程序窗口。' }
    Write-RplLog ('✗ 找不到目标窗口：标题含「' + $title + '」/ 进程含「' + $proc + '」。请先运行录制时那个程序。')
    # 顺手把当前会话的顶层窗口列出来：跨账户/跨会话时最常见的原因就是
    # 「窗口在，但归另一个进程（launcher/壳）所有」，没有这份清单只能靠猜。
    try {
        $all = [System.Windows.Automation.AutomationElement]::RootElement.FindAll(
            [System.Windows.Automation.TreeScope]::Children,
            [System.Windows.Automation.Condition]::TrueCondition)
        foreach ($w in $all) {
            $procName = ''
            try { $procName = (Get-Process -Id $w.Current.ProcessId -ErrorAction SilentlyContinue).ProcessName } catch { }
            Write-RplLog ('  · 顶层窗口：进程「' + $procName + '」标题「' + [string]$w.Current.Name + '」句柄 ' + $w.Current.NativeWindowHandle)
        }
    }
    catch { Write-RplLog ('  · 枚举顶层窗口时又出错：' + $_.Exception.Message) }
    exit 2
}
Write-RplLog ('已找到窗口：「' + $window.Current.Name + '」，把控件查找锚在它上面。')

# 日志用的窗口描述：句柄 → 进程 / 类名 / 标题。出问题时能立刻看出是「前台被谁占着」。
function Describe-Window([IntPtr]$hwnd) {
    if ($hwnd -eq [IntPtr]::Zero) { return '（没有窗口）' }
    $ownerPid = 0
    $procName = ''
    try {
        $ownerPid = [GuiRplNative]::PidOf($hwnd)
        $procName = (Get-Process -Id $ownerPid -ErrorAction SilentlyContinue).ProcessName
    } catch { }
    return ('句柄 ' + $hwnd + ' 进程「' + $procName + '」' + [GuiRplNative]::Describe($hwnd))
}

$targetHwnd = [IntPtr]$window.Current.NativeWindowHandle
Assert-WorkspaceTarget
if ($WorkspaceProcess -and [GuiRplNative]::PidOf($targetHwnd) -ne $WorkspaceProcess) { throw '回放窗口已改变。' }
$focused = [GuiRplNative]::Focus($targetHwnd)
if (-not $focused) {
    # 图像模式在每步计算和输入前都会重新核对前台窗口。
    Write-RplLog ('⚠ 没能把目标窗口顶到前台；当前前台是 ' + (Describe-Window ([GuiRplNative]::GetForegroundWindow())))
}
else { Write-RplLog '目标窗口已在前台。' }

# 每步按计算落点时的坐标系复核。屏幕坐标可落在移动后的同一窗口内，单查 HWND 不够。
function Get-ImageGeometry([bool]$useWindowRect) {
    $current = Find-Window $title $proc
    if ($null -eq $current -or [IntPtr]$current.Current.NativeWindowHandle -ne $targetHwnd -or
        $current.Current.ProcessId -ne $imageOwnerPid -or
        -not [System.Windows.Automation.Automation]::Compare($current, $window)) {
        throw '图像回放目标窗口已改变。'
    }
    Assert-WorkspaceTarget
    $dpi = [GuiRplNative]::GetDpiForWindow($targetHwnd)
    $bounds = Get-AnnotatedBounds $current $targetHwnd $useWindowRect
    $desktop = [System.Windows.Forms.SystemInformation]::VirtualScreen
    if ($dpi -eq 0 -or $bounds.IsEmpty -or $bounds.Width -le 0 -or $bounds.Height -le 0 -or
        [double]::IsNaN($bounds.Left) -or [double]::IsInfinity($bounds.Left) -or
        [double]::IsNaN($bounds.Top) -or [double]::IsInfinity($bounds.Top) -or
        [double]::IsNaN($bounds.Right) -or [double]::IsInfinity($bounds.Right) -or
        [double]::IsNaN($bounds.Bottom) -or [double]::IsInfinity($bounds.Bottom) -or
        $desktop.Width -le 0 -or $desktop.Height -le 0 -or
        [GuiRplNative]::PidOf($targetHwnd) -ne $imageOwnerPid -or
        [GuiRplNative]::GetForegroundWindow() -ne $targetHwnd) {
        throw '无法核实图像回放窗口、进程或前台。'
    }
    return [pscustomobject]@{ Bounds = $bounds; Desktop = $desktop; Dpi = $dpi; UseWindowRect = $useWindowRect }
}

function Assert-ClickPoint($expected, [int]$x, [int]$y) {
    $now = Get-ImageGeometry $expected.UseWindowRect
    if (-not $now.Bounds.Equals($expected.Bounds) -or $now.Dpi -ne $expected.Dpi -or
        -not $now.Desktop.Equals($expected.Desktop) -or -not $now.Desktop.Contains($x, $y) -or
        $x -lt $now.Bounds.Left -or $x -ge $now.Bounds.Right -or
        $y -lt $now.Bounds.Top -or $y -ge $now.Bounds.Bottom -or
        [GuiRplNative]::RootAt($x, $y) -ne $targetHwnd) {
        throw '窗口、缩放、桌面或落点已改变，取消本次回放。'
    }
}

function Invoke-ImageClick($geometry, [int]$x, [int]$y) {
    Assert-ClickPoint $geometry $x $y
    try { [GuiRplNative]::MoveCursor($x, $y) }
    catch {
        Write-RplLog ('✗ 无法把光标移到 ({0},{1})，放弃点击。{2}' -f $x, $y, (Format-ReplayFailure $_))
        exit 3
    }
    Start-Sleep -Milliseconds 40
    Assert-ClickPoint $geometry $x $y
    if (-not [GuiRplNative]::CursorAt($x, $y)) { throw '实际光标已偏离目标。' }
    # 按下后即使焦点改变，也必须配对释放。
    try { [GuiRplNative]::mouse_event([GuiRplNative]::LEFTDOWN, 0, 0, 0, [UIntPtr]::Zero) }
    finally { [GuiRplNative]::mouse_event([GuiRplNative]::LEFTUP, 0, 0, 0, [UIntPtr]::Zero) }
}

function Get-AnnotatedBounds($element, [IntPtr]$hwnd, [bool]$useWindowRect) {
    if (-not $useWindowRect) { return $element.Current.BoundingRectangle }
    $outer = [GuiRplNative]::GetPhysicalWindowRect($hwnd)
    return [System.Windows.Rect]::new($outer.Left, $outer.Top, ($outer.Right - $outer.Left), ($outer.Bottom - $outer.Top))
}

function Assert-AnnotatedAspect($rect, [double]$markedW, [double]$markedH) {
    if ($markedW -le 0 -or $markedH -le 0) { return }
    $markedAspect = $markedW / $markedH
    $nowAspect = [double]$rect.Width / [double]$rect.Height
    $drift = [Math]::Abs($nowAspect - $markedAspect) / $markedAspect
    if ($drift -gt 0.02) {
        if ($WorkspaceProcess) { throw '回放窗口宽高比与标注不符。' }
        Write-RplLog ('⚠ 宽高比不一致（差 {0:P1}）：截图 {1:F3} / 当前窗口 {2:F3}。界面很可能已重排，比例坐标不一定落在原控件上。' -f $drift, $markedAspect, $nowAspect)
    }
}

if ($Mode -ne 'uia') {
    Add-Type -AssemblyName System.Windows.Forms
    $imageOwnerPid = $window.Current.ProcessId
    if ($imageOwnerPid -le 0 -or ($WorkspaceProcess -and $imageOwnerPid -ne $WorkspaceProcess)) {
        throw '图像回放进程已改变。'
    }
}

if ($Mode -eq 'annotated') {
    # 每步等待结束后重新投影，移光标和按下前须与投影时几何一致。
    $useWindowRect = $doc.PSObject.Properties['coordinateSpace'] -and $doc.coordinateSpace -eq 'windowRect'
    $probe = (Get-ImageGeometry $useWindowRect).Bounds
    $markedW = 0.0; $markedH = 0.0
    if ($doc.imageSize) { $markedW = [double]$doc.imageSize.w; $markedH = [double]$doc.imageSize.h }
    Write-RplLog ('[annotated] 当前窗口 (' + [int]$probe.X + ',' + [int]$probe.Y + ') ' + [int]$probe.Width + '×' + [int]$probe.Height +
                  '；标注图 ' + [int]$markedW + '×' + [int]$markedH)
    Assert-AnnotatedAspect $probe $markedW $markedH
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $lastMs = 0
    foreach ($step in @($doc.steps)) {
        if ($step.kind -ne 'annotated') {
            Write-RplLog ('跳过非标注步骤：' + $step.kind)
            continue
        }
        $waitMs = [int]$step.ms - $lastMs
        $lastMs = [int]$step.ms
        if ($waitMs -gt 0) { Start-Sleep -Milliseconds $waitMs }

        $geometry = Get-ImageGeometry $useWindowRect
        $rect = $geometry.Bounds
        Assert-AnnotatedAspect $rect $markedW $markedH
        $x = 0.0
        $y = 0.0
        $ok = [Yomori.Tools.GuiLocatorMath]::TryResolveAnnotated(
            [double]$rect.X, [double]$rect.Y, [double]$rect.Width, [double]$rect.Height,
            [double]$step.xRel, [double]$step.yRel, [ref]$x, [ref]$y)
        if (-not $ok) {
            Write-RplLog ('✗ 坐标非法，放弃点击：' + [string]$step.label)
            exit 3
        }
        Invoke-ImageClick $geometry ([int][Math]::Floor($x)) ([int][Math]::Floor($y))
        Write-RplLog ('[annotated] ' + [string]$step.label + ' → (' + [int]$x + ',' + [int]$y + ')（+' + $sw.ElapsedMilliseconds + 'ms）')
    }
    Write-RplLog ('annotated 回放完成：' + @($doc.steps).Count + ' 步。')
    exit 0
}

if ($Mode -eq 'template') {
    # 阶段 2：每一步截取目标窗口的可见范围，多尺度找模板，命中才点中心。
    Add-Type -AssemblyName System.Drawing
    $profilePath = (Resolve-Path -LiteralPath $InputFile).ProviderPath

    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $lastMs = 0
    $profileDir = Split-Path -Parent $profilePath
    foreach ($step in @($doc.steps)) {
        if ($step.kind -ne 'template') {
            Write-RplLog ('跳过非模板步骤：' + $step.kind)
            continue
        }
        $waitMs = [int]$step.ms - $lastMs
        $lastMs = [int]$step.ms
        if ($waitMs -gt 0) { Start-Sleep -Milliseconds $waitMs }

        $imageFile = [string]$step.imageFile
        if (-not [System.IO.Path]::IsPathRooted($imageFile)) {
            $imageFile = Join-Path $profileDir $imageFile
        }
        if (-not (Test-Path -LiteralPath $imageFile)) {
            Write-RplLog ('✗ 模板图不存在：' + $imageFile)
            exit 3
        }

        $templateBmp = [System.Drawing.Bitmap]::FromFile($imageFile)
        try {
            $templateGray = [Yomori.Tools.GuiTemplateMatch]::ToGray((Get-BgraFromBitmap $templateBmp), $templateBmp.Width, $templateBmp.Height)
            $tw = $templateBmp.Width
            $th = $templateBmp.Height
        }
        finally { $templateBmp.Dispose() }

        # 每一步重新抓取目标窗口与虚拟桌面的交集（含负坐标副屏）。
        $geometry = Get-ImageGeometry $false
        $rect = $geometry.Bounds
        $desktop = $geometry.Desktop
        $sx = [int][Math]::Ceiling([Math]::Max($rect.Left, $desktop.Left))
        $sy = [int][Math]::Ceiling([Math]::Max($rect.Top, $desktop.Top))
        $swid = [int][Math]::Floor([Math]::Min($rect.Right, $desktop.Right)) - $sx
        $shei = [int][Math]::Floor([Math]::Min($rect.Bottom, $desktop.Bottom)) - $sy
        if ($swid -le 0 -or $shei -le 0) { throw '目标窗口不在可见桌面内。' }
        $screenBmp = New-Object System.Drawing.Bitmap($swid, $shei)
        try {
            $graphics = [System.Drawing.Graphics]::FromImage($screenBmp)
            try { $graphics.CopyFromScreen($sx, $sy, 0, 0, $screenBmp.Size) }
            finally { $graphics.Dispose() }
            $screenGray = [Yomori.Tools.GuiTemplateMatch]::ToGray((Get-BgraFromBitmap $screenBmp), $swid, $shei)
        }
        finally { $screenBmp.Dispose() }

        $scaleMin = 0.8; $scaleMax = 1.2
        if ($step.scaleMin) { $scaleMin = [double]$step.scaleMin }
        if ($step.scaleMax) { $scaleMax = [double]$step.scaleMax }

        $mx = -1; $my = -1; $mw = 0; $mh = 0; $mscore = 0.0
        $found = [Yomori.Tools.GuiTemplateMatch]::TryMatchBounds(
            $screenGray, $swid, $shei, $templateGray, $tw, $th,
            0, 0, $swid, $shei, $scaleMin, $scaleMax, 0.1, 2, 0.85,
            [ref]$mx, [ref]$my, [ref]$mw, [ref]$mh, [ref]$mscore)

        if (-not $found) {
            Write-RplLog ('✗ 模板没命中（score=' + [math]::Round($mscore, 3) + '）：' + $imageFile + '；不点击，避免乱点。')
            exit 3
        }

        $clickX = $sx + $mx + [int][Math]::Floor($mw / 2)
        $clickY = $sy + $my + [int][Math]::Floor($mh / 2)
        Invoke-ImageClick $geometry $clickX $clickY
        Write-RplLog ('[template] {0} score={1:F3} → ({2},{3})（+{4}ms）' -f $step.label, $mscore, $clickX, $clickY, $sw.ElapsedMilliseconds)
    }
    Write-RplLog ('template 回放完成：' + @($doc.steps).Count + ' 步。')
    exit 0
}

$sw = [System.Diagnostics.Stopwatch]::StartNew()
$lastMs = 0
$fallbacks = 0
foreach ($act in $doc.actions) {
    $waitMs = [int]$act.ms - $lastMs
    $lastMs = [int]$act.ms
    if ($waitMs -gt 0) { Start-Sleep -Milliseconds $waitMs }

    if ($WorkspaceProcess -and ($act.kind -ne 'click' -or $act.button -ne 'left')) { throw '仅支持 UIA 左键控件操作。' }
    if ($act.kind -eq 'key') {
        Replay-Key $act
        Write-RplLog ('按键 vk=' + $act.vk + '（+' + $sw.ElapsedMilliseconds + 'ms）')
        continue
    }

    $path = @($act.path)
    $el = $null
    if ($path.Count -gt 1) {
        try { $el = Resolve-ByPath $window $path }
        catch {
            Write-RplLog ('[uia] 解析控件路径失败：' + (Format-ReplayFailure $_))
            $el = $null
        }
    }

    $patternUsed = ''
    if ($null -ne $el) {
        $patternUsed = Invoke-Element $el
    }

    if ($patternUsed) {
        if ($WorkspaceProcess) { Write-RplLog ('已执行控件操作 ' + $patternUsed); continue }
        Write-RplLog ('控件 ' + $el.Current.Name + ' → ' + $patternUsed + '（+' + $sw.ElapsedMilliseconds + 'ms）')
        continue
    }

    if ($WorkspaceProcess) { throw '控件不可操作，已禁止坐标兜底。' }
    # 控件路径找不到 / 不支持任何 pattern：退回录制时的窗口内百分比坐标。
    $rect = $window.Current.BoundingRectangle
    $x = $rect.X + $rect.Width * [double]$act.xRel
    $y = $rect.Y + $rect.Height * [double]$act.yRel
    Click-Point $x $y ([string]$act.button)
    $fallbacks++
    Write-RplLog ('[fallback] 控件路径没命中，按窗口内百分比点击 (' + [math]::Round([double]$act.xRel,3) + ', ' +
                  [math]::Round([double]$act.yRel,3) + ')（+' + $sw.ElapsedMilliseconds + 'ms）')
}

Write-RplLog ('回放完成：' + @($doc.actions).Count + ' 步，其中坐标兜底 ' + $fallbacks + ' 步。')
if ($fallbacks -gt 0) {
    Write-RplLog '提示：兜底步数不为 0，说明这些控件 UIA 认不出来。若换分辨率后点错，请重新录制或改用固定分辨率。'
}
