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
    [string]$Log = ''
)

if ($Mode -in @('annotated', 'template') -and -not $InputFile) { $InputFile = $Profile }
if (-not $InputFile) { throw '请给 -InputFile（或 -Profile）指定 JSON 路径。' }

$ErrorActionPreference = 'Stop'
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
using System.Runtime.InteropServices;
public static class GuiRplNative {
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
    [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT point);
    [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    public static bool OwnsPoint(IntPtr hwnd, int x, int y) {
        return hwnd != IntPtr.Zero && GetForegroundWindow() == hwnd &&
            GetAncestor(WindowFromPoint(new POINT { X = x, Y = y }), 2) == hwnd;
    }
    public const uint LEFTDOWN = 0x0002, LEFTUP = 0x0004, RIGHTDOWN = 0x0008, RIGHTUP = 0x0010;
    public const uint KEYUP = 0x0002;
}
'@

function Write-RplLog([string]$text) {
    $line = '[{0:HH:mm:ss}] {1}' -f (Get-Date), $text
    Write-Host $line
    if ($Log) {
        [System.IO.File]::AppendAllText($Log, $line + [Environment]::NewLine)
    }
}

function Find-Window($titleContains, $processName) {
    $matched = $null
    $root = [System.Windows.Automation.AutomationElement]::RootElement
    $windows = $root.FindAll(
        [System.Windows.Automation.TreeScope]::Children,
        [System.Windows.Automation.Condition]::TrueCondition)
    foreach ($w in $windows) {
        $proc = ''
        try { $proc = (Get-Process -Id $w.Current.ProcessId -ErrorAction SilentlyContinue).ProcessName } catch {}
        if ($Mode -eq 'uia') {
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
        if ($matches.Count -le $index) { return $null }
        $cur = $matches[$index]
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
            $pattern = $el.GetCurrentPattern($t.p)
            switch ($t.n) {
                'Invoke'         { $pattern.Invoke() }
                'SelectionItem'  { $pattern.Select() }
                'Toggle'         { $pattern.Toggle() }
                'ExpandCollapse' { $pattern.Expand() }
            }
            return $t.n
        }
        catch { }
    }
    return ''
}

function Click-Point($x, $y, $button) {
    [void][GuiRplNative]::SetCursorPos([int]$x, [int]$y)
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
Write-RplLog ('开始回放（' + $Mode + '）：' + $InputFile + '（' + $stepCount + ' 步）')
$window = Find-Window $title $proc
if ($null -eq $window) {
    Write-RplLog ('✗ 找不到目标窗口：标题含「' + $title + '」/ 进程含「' + $proc + '」。请先运行录制时那个程序。')
    exit 2
}
Write-RplLog ('已找到窗口：「' + $window.Current.Name + '」，把控件查找锚在它上面。')
try { [void][GuiRplNative]::SetForegroundWindow([IntPtr]$window.Current.NativeWindowHandle) } catch {}

function Invoke-ImageClick([IntPtr]$hwnd, [int]$x, [int]$y) {
    if (-not [GuiRplNative]::OwnsPoint($hwnd, $x, $y) -or
        -not [GuiRplNative]::SetCursorPos($x, $y) -or
        -not [GuiRplNative]::OwnsPoint($hwnd, $x, $y)) {
        Write-RplLog '命中点不属于当前前台目标窗口，已停止回放。'
        exit 3
    }
    [GuiRplNative]::mouse_event([GuiRplNative]::LEFTDOWN, 0, 0, 0, [UIntPtr]::Zero)
    [GuiRplNative]::mouse_event([GuiRplNative]::LEFTUP, 0, 0, 0, [UIntPtr]::Zero)
}

if ($Mode -eq 'annotated') {
    # 阶段 1：使用按截图标注的窗口内比例坐标。
    $hwnd = [IntPtr]$window.Current.NativeWindowHandle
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

        $rect = $window.Current.BoundingRectangle
        $x = 0.0
        $y = 0.0
        $ok = [Yomori.Tools.GuiLocatorMath]::TryResolveAnnotated(
            [double]$rect.X, [double]$rect.Y, [double]$rect.Width, [double]$rect.Height,
            [double]$step.xRel, [double]$step.yRel, [ref]$x, [ref]$y)
        if (-not $ok) {
            Write-RplLog ('✗ 坐标非法，放弃点击：' + [string]$step.label)
            exit 3
        }
        Invoke-ImageClick $hwnd ([int][Math]::Floor($x)) ([int][Math]::Floor($y))
        Write-RplLog ('[annotated] ' + [string]$step.label + ' → (' + [int]$x + ',' + [int]$y + ')（+' + $sw.ElapsedMilliseconds + 'ms）')
    }
    Write-RplLog ('annotated 回放完成：' + @($doc.steps).Count + ' 步。')
    exit 0
}

if ($Mode -eq 'template') {
    # 阶段 2：每一步截取目标窗口的可见范围，多尺度找模板，命中才点中心。
    Add-Type -AssemblyName System.Drawing
    Add-Type -AssemblyName System.Windows.Forms

    $hwnd = [IntPtr]$window.Current.NativeWindowHandle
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
        if ($hwnd -eq [IntPtr]::Zero -or [GuiRplNative]::GetForegroundWindow() -ne $hwnd) {
            throw '目标窗口未处于前台，已停止回放。'
        }
        $rect = $window.Current.BoundingRectangle
        $desktop = [System.Windows.Forms.SystemInformation]::VirtualScreen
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
        Invoke-ImageClick $hwnd $clickX $clickY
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

    if ($act.kind -eq 'key') {
        Replay-Key $act
        Write-RplLog ('按键 vk=' + $act.vk + '（+' + $sw.ElapsedMilliseconds + 'ms）')
        continue
    }

    $path = @($act.path)
    $el = $null
    if ($path.Count -gt 1) {
        try { $el = Resolve-ByPath $window $path } catch { $el = $null }
    }

    $patternUsed = ''
    if ($null -ne $el) {
        $patternUsed = Invoke-Element $el
    }

    if ($patternUsed) {
        Write-RplLog ('控件 ' + $el.Current.Name + ' → ' + $patternUsed + '（+' + $sw.ElapsedMilliseconds + 'ms）')
        continue
    }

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
