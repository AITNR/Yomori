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
    [string]$Mode = 'uia',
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

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class GuiRplNative {
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
    [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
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
    $root = [System.Windows.Automation.AutomationElement]::RootElement
    $windows = $root.FindAll(
        [System.Windows.Automation.TreeScope]::Children,
        [System.Windows.Automation.Condition]::TrueCondition)
    foreach ($w in $windows) {
        $proc = ''
        try { $proc = (Get-Process -Id $w.Current.ProcessId -ErrorAction SilentlyContinue).ProcessName } catch {}
        $titleOk = -not $titleContains -or $w.Current.Name -like "*$titleContains*"
        $procOk = -not $processName -or $proc -like "*$processName*"
        if ($titleOk -and $procOk) {
            # 两个条件都给了就都要满足；只有一个给了就按那一个找（放宽召回）
            if ($titleContains -and $processName) {
                if ($titleOk -and $procOk) { return $w }
            }
            else { return $w }
        }
    }
    return $null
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

$doc = Get-Content -LiteralPath $InputFile -Raw -Encoding UTF8 | ConvertFrom-Json
$title = ''
$proc = ''
if ($doc.window) {
    $title = [string]$doc.window.titleContains
    $proc = [string]$doc.window.process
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

if ($Mode -eq 'annotated') {
    # 阶段 1：标注截图定位 —— 用窗口内比例坐标，不依赖 UIA、不依赖绝对屏幕坐标。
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
        Click-Point $x $y 'left'
        Write-RplLog ('[annotated] ' + [string]$step.label + ' → (' + [int]$x + ',' + [int]$y + ')（+' + $sw.ElapsedMilliseconds + 'ms）')
    }
    Write-RplLog ('annotated 回放完成：' + @($doc.steps).Count + ' 步。')
    exit 0
}

if ($Mode -eq 'template') {
    Write-RplLog '✗ template 模式在 G2 阶段实现（本期只做标注截图）。'
    exit 3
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
