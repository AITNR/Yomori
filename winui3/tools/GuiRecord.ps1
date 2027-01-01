# -*- coding: utf-8 -*-
<#
.SYNOPSIS
GUI 操作录制器：录「控件身份」而不是屏幕坐标，供 GuiReplay.ps1 在不同分辨率 / DPI / 窗口位置下回放。

.DESCRIPTION
必须在**目标会话的交互式桌面**里运行（让代理把它作为一条脚本任务拉起即可）。
录制时每检测到一个鼠标按下 / 按键，就用 UI Automation 解析光标下的控件，记下：
  · 从顶层窗口一路到该控件的路径（ControlType + Name + AutomationId + 同名序号）
  · 相对窗口的百分比坐标（控件找不到时的兜底）
  · 相对上一步的毫秒间隔
按 Ctrl+Shift+F12 结束录制并写 JSON。

用法（作为代理的脚本任务）：
  powershell.exe -NoProfile -ExecutionPolicy Bypass -File <本文件> `
      -Output 'C:\ProgramData\Yomori\gui\trras.json' -TitleContains 'TRRAS'

注意：
  · PowerShell 5.1 自带 UIAutomationClient / UIAutomationTypes，无需额外安装。
  · 录制期间不要移动窗口；回放时窗口位置/大小变了没关系（控件路径优先，百分比坐标兜底）。
  · 自绘控件（UIA 看不到）只能用百分比坐标，缩放变化大时仍可能点偏 —— 那种情况看日志里的 [fallback]。
#>
param(
    [Parameter(Mandatory = $true)][string]$Output,
    [string]$TitleContains = '',
    [string]$Log = '',
    [int]$MaxMinutes = 30
)

$ErrorActionPreference = 'Stop'
$script:RecordFallbackLog = Join-Path ([System.IO.Path]::GetTempPath()) 'Yomori-GuiRecord.log'
$script:RecordLog = if ($Log) { $Log } else { $script:RecordFallbackLog }
$script:RecordLogUnavailable = $false

function Write-RecLog([string]$text) {
    $line = '[{0:O}] [record pid={1}] {2}' -f [DateTimeOffset]::Now, $PID, $text
    Write-Host $line
    try {
        $primaryLine = $line
        if ($script:RecordLogUnavailable) {
            $primaryLine = ('[{0:O}] [record pid={1}] 主录制日志恢复写入。' -f [DateTimeOffset]::Now, $PID) + [Environment]::NewLine + $line
        }
        [System.IO.File]::AppendAllText($script:RecordLog, $primaryLine + [Environment]::NewLine)
        $script:RecordLogUnavailable = $false
    } catch {
        if (-not $script:RecordLogUnavailable) {
            $writeCause = $_.Exception.GetBaseException()
            $line = ('[{0:O}] [record pid={1}] 主录制日志写入失败（HRESULT=0x{2:X8}）。' -f [DateTimeOffset]::Now, $PID, $writeCause.HResult) + [Environment]::NewLine + $line
        }
        $script:RecordLogUnavailable = $true
        if ($script:RecordLog -ne $script:RecordFallbackLog) {
            try { [System.IO.File]::AppendAllText($script:RecordFallbackLog, $line + [Environment]::NewLine); return } catch { }
        }
        try { [Console]::Error.WriteLine($line) } catch { }
    }
}

function Write-RecFailure([string]$stage, [System.Management.Automation.ErrorRecord]$failure) {
    $cause = $failure.Exception.GetBaseException()
    $native = if ($cause -is [System.ComponentModel.Win32Exception]) { '，Win32=' + $cause.NativeErrorCode } else { '' }
    Write-RecLog ('{0}失败：{1}（HRESULT=0x{2:X8}{3}），脚本行 {4}。' -f `
        $stage, $cause.GetType().Name, $cause.HResult, $native, $failure.InvocationInfo.ScriptLineNumber)
}

$script:RecordStage = '初始化 UI Automation'
trap {
    Write-RecFailure $script:RecordStage $_
    exit 1
}

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName WindowsBase

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class GuiRecNative {
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X; public int Y; }
    [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetCursorPos(out POINT p);
    public static POINT ReadCursor() {
        POINT point;
        if (!GetCursorPos(out point))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return point;
    }
    public const int VK_LBUTTON = 0x01, VK_RBUTTON = 0x02, VK_SHIFT = 0x10,
                     VK_CONTROL = 0x11, VK_MENU = 0x12, VK_F12 = 0x7B;
}
'@

function Get-Identity($el) {
    $type = $el.Current.ControlType.ProgrammaticName -replace '^ControlType\.', ''
    return "$type|" + $el.Current.Name + '|' + $el.Current.AutomationId
}

function Get-ElementPath($el) {
    $chain = @()
    $cur = $el
    for ($depth = 0; $null -ne $cur -and $depth -lt 30; $depth++) {
        $parent = [System.Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($cur)
        if ($null -eq $parent) { break }
        $index = 0
        if (-not [System.Windows.Automation.Automation]::Compare($parent, [System.Windows.Automation.AutomationElement]::RootElement)) {
            $siblings = $parent.FindAll(
                [System.Windows.Automation.TreeScope]::Children,
                [System.Windows.Automation.Condition]::TrueCondition)
            $mine = Get-Identity $cur
            foreach ($s in $siblings) {
                if ((Get-Identity $s) -eq $mine) {
                    if ([System.Windows.Automation.Automation]::Compare($s, $cur)) { break }
                    $index++
                }
            }
        }
        $chain += [pscustomobject]@{
            c = $cur.Current.ControlType.ProgrammaticName -replace '^ControlType\.', ''
            n = $cur.Current.Name
            a = $cur.Current.AutomationId
            i = $index
        }
        $cur = $parent
    }
    [array]::Reverse($chain)
    return $chain
}

function Get-TopWindow($el) {
    $top = $el
    for ($i = 0; $i -lt 20; $i++) {
        $parent = [System.Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($top)
        if ($null -eq $parent -or [System.Windows.Automation.Automation]::Compare($parent, [System.Windows.Automation.AutomationElement]::RootElement)) { break }
        $top = $parent
    }
    return $top
}

Write-RecLog ('开始录制。请把鼠标移到要录的控件上点击；按 Ctrl+Shift+F12 结束。输出：' + $Output)

$script:RecordStage = '轮询键鼠录制'
$actions = New-Object System.Collections.Generic.List[object]
$start = [System.Diagnostics.Stopwatch]::StartNew()
$recordedProcess = $null
$prevLeft = $false
$prevRight = $false
$prevKeys = @{}
$watchKeys = @(0x08,0x09,0x0D,0x1B,0x20,0x25,0x26,0x27,0x28,0x30,0x31,0x32,0x33,0x34,
               0x35,0x36,0x37,0x38,0x39,0x41,0x42,0x43,0x44,0x45,0x46,0x47,0x48,0x49,
               0x4A,0x4B,0x4C,0x4D,0x4E,0x4F,0x50,0x51,0x52,0x53,0x54,0x55,0x56,0x57,
               0x58,0x59,0x5A,0x70,0x71,0x72,0x73,0x74,0x75,0x76,0x77,0x78,0x79,0x7A)
$deadline = (Get-Date).AddMinutes($MaxMinutes)
$stoppedByHotkey = $false

while ((Get-Date) -lt $deadline) {
    $ctrl = [GuiRecNative]::GetAsyncKeyState([GuiRecNative]::VK_CONTROL) -ne 0
    $shift = [GuiRecNative]::GetAsyncKeyState([GuiRecNative]::VK_SHIFT) -ne 0
    $alt = [GuiRecNative]::GetAsyncKeyState([GuiRecNative]::VK_MENU) -ne 0
    $f12 = [GuiRecNative]::GetAsyncKeyState([GuiRecNative]::VK_F12) -ne 0

    if ($ctrl -and $shift -and $f12) {
        $stoppedByHotkey = $true
        Write-RecLog '收到 Ctrl+Shift+F12，结束录制。'
        break
    }

    $left = [GuiRecNative]::GetAsyncKeyState([GuiRecNative]::VK_LBUTTON) -ne 0
    $right = [GuiRecNative]::GetAsyncKeyState([GuiRecNative]::VK_RBUTTON) -ne 0
    $click = $null
    if ($left -and -not $prevLeft) { $click = 'left' }
    if ($right -and -not $prevRight) { $click = 'right' }
    $prevLeft = $left
    $prevRight = $right

    if ($click) {
        try { $point = [GuiRecNative]::ReadCursor() }
        catch {
            Write-RecFailure '读取点击位置' $_
            Write-RecLog '坐标不可用，跳过这次点击。'
            $point = $null
        }
    }
    if ($click -and $null -ne $point) {
        $el = $null
        try {
            $wp = New-Object System.Windows.Point($point.X, $point.Y)
            $el = [System.Windows.Automation.AutomationElement]::FromPoint($wp)
        } catch { Write-RecFailure '读取点击位置的 UI Automation 控件' $_ }
        $rec = [ordered]@{
            ms = [int]$start.ElapsedMilliseconds
            kind = 'click'
            button = $click
            path = @()
            xRel = 0.5
            yRel = 0.5
            note = ''
        }
        if ($null -ne $el) {
            $readStage = '读取顶层窗口'
            try {
                $top = Get-TopWindow $el
                $procName = ''
                try { $procName = (Get-Process -Id $top.Current.ProcessId -ErrorAction Stop).ProcessName }
                catch { Write-RecFailure '读取窗口进程' $_ }
                if (-not $TitleContains -or $top.Current.Name -like "*$TitleContains*") {
                    $readStage = '读取窗口边界'
                    $rect = $top.Current.BoundingRectangle
                    if ($rect.Width -gt 0) { $rec.xRel = [math]::Round(($point.X - $rect.X) / $rect.Width, 4) }
                    if ($rect.Height -gt 0) { $rec.yRel = [math]::Round(($point.Y - $rect.Y) / $rect.Height, 4) }
                    if ($rect.Width -le 0 -or $rect.Height -le 0) { Write-RecLog '窗口边界无效，缺失的比例坐标使用默认值。' }
                    $readStage = '读取控件路径'
                    $rec.path = @(Get-ElementPath $el)
                    $readStage = '读取控件标识'
                    if ($procName -and $null -eq $recordedProcess) { $recordedProcess = $procName }
                    $rec.note = (Get-Identity $el)
                    if (-not $procName) { $rec.note = '[窗口进程名读不到] ' + $rec.note }
                }
                else {
                    $rec.note = '[不属于目标窗口] ' + $top.Current.Name
                }
            } catch {
                Write-RecFailure $readStage $_
                $rec.note = '[' + $readStage + '失败，保留已取得的定位信息]'
            }
        }
        else {
            $rec.note = '[UIA 解析不到控件，百分比坐标使用默认值]'
        }
        $actions.Add([pscustomobject]$rec)
        Write-RecLog ('点击 ' + $click + ' -> ' + $rec.note)
    }

    foreach ($vk in $watchKeys) {
        $down = [GuiRecNative]::GetAsyncKeyState($vk) -ne 0
        $was = $false
        if ($prevKeys.ContainsKey($vk)) { $was = $prevKeys[$vk] }
        $prevKeys[$vk] = $down
        if ($down -and -not $was) {
            $actions.Add([pscustomobject][ordered]@{
                ms = [int]$start.ElapsedMilliseconds
                kind = 'key'
                vk = $vk
                ctrl = $ctrl
                shift = $shift
                alt = $alt
                note = '按键 ' + $vk
            })
            Write-RecLog ('按键 vk=' + $vk + (' shift=' + $shift) + (' ctrl=' + $ctrl))
        }
    }

    Start-Sleep -Milliseconds 40
}

if (-not $stoppedByHotkey) { Write-RecLog ('达到录制时限（' + $MaxMinutes + ' 分钟），保存已录制步骤。') }
$script:RecordStage = '生成录制配置'
$windowName = ''
$windowProcess = [string]$recordedProcess
if ($TitleContains) {
    $windowName = $TitleContains
}
$doc = [ordered]@{
    version = 1
    recordedAt = (Get-Date).ToString('o')
    window = [ordered]@{ titleContains = $windowName; process = $windowProcess }
    # List[object] 直接塞进 @() 在 PS 5.1 的 ConvertTo-Json 会抛 "Argument types do not match"，
    # 必须先 ToArray()（实测，不是顺序问题）。
    actions = $actions.ToArray()
}
$dir = Split-Path -Parent $Output
$script:RecordStage = '写入录制配置'
if ($dir -and -not (Test-Path $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
[System.IO.File]::WriteAllText($Output, ($doc | ConvertTo-Json -Depth 12), (New-Object System.Text.UTF8Encoding($false)))
Write-RecLog ('录制完成：' + $Output + '（' + $actions.Count + ' 步）')
