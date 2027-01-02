using namespace System.Windows.Automation
# Dot-sourced only after check_workspace_ui.ps1 has checked the runner and candidate PID.
function Get-PlanPanel([AutomationElement]$Button) {
    # Anchor at this dialog's own action. Include the offscreen children of its ScrollViewer.
    $node = $Button
    $main = Get-Main
    $walker = [TreeWalker]::ControlViewWalker
    $text = [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Text)
    while ($node -and ![Automation]::Compare($node, $main) -and $node.Current.ProcessId -eq $Frontend) {
        $rows = @($node.FindAll([TreeScope]::Descendants, $text) | Where-Object {
            $_.Current.ProcessId -eq $Frontend -and $_.Current.Name -eq '允许的程序'
        })
        if ($rows.Count -eq 1) { return $node }
        $node = $walker.GetParent($node)
    }
    throw 'Missing plan selection panel'
}

function Get-PlanImage([string]$Path) {
    if ($env:GITHUB_SHA -cnotmatch '^[0-9a-f]{40}$') { throw 'Missing checkout identity' }
    $source = Join-Path $env:RUNNER_TEMP 'ui-worker'
    $scripts = Split-Path -Parent $Path
    $version = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $source 'HostWorker.dll')).ProductVersion
    if (!$version.EndsWith('+' + $env:GITHUB_SHA, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Unexpected worker build'
    }
    foreach ($name in @('HostWorker.exe','HostWorker.dll','HostWorker.runtimeconfig.json','HostWorker.deps.json')) {
        $expected = (Get-FileHash -LiteralPath (Join-Path $source $name) -Algorithm SHA256).Hash
        $actual = (Get-FileHash -LiteralPath (Join-Path $scripts $name) -Algorithm SHA256).Hash
        if ($actual -cne $expected) { throw 'Worker differs from the hosted build' }
        if ($name -eq 'HostWorker.exe') { $hash = $actual }
    }
    return $hash
}

function Get-PlanKey([string]$Name, [string]$First, [string]$Second, [string]$Path, [string]$Hash, [long]$Bytes) {
    $parts = $Name -split '\r?\n'
    if ($parts.Count -eq 2 -and $parts[1] -ceq '本机 · 长期计划校验 · 程序 1') {
        if ($parts[0] -ceq "每日 $First") { return 'skip' }
        elseif ($parts[0] -ceq "每日 $Second") { return 'allow' }
        else { throw 'Unexpected plan' }
    } elseif ($Name -ceq '本机') { return 'local' }
    elseif ($parts.Count -eq 3 -and $parts[0] -eq "1. $Path" -and $parts[2] -ceq "SHA-256 $Hash" -and
            $parts[1] -cmatch '^文件 ID [0-9A-F]{8}-[0-9A-F]{16} · ([0-9,]+) 字节$' -and
            ($Matches[1] -replace ',', '') -ceq [string]$Bytes) { return 'worker' }
    else { throw 'Unexpected scope' }
}

function Select-PlanRows([string]$First, [string]$Second, [string]$Path, [string]$Hash) {
    $null = Wait-Control '核对长期计划授权'
    $button = Wait-Control '保存所选范围' 'Button' -DisabledOK
    if ($button.Current.IsEnabled) { throw 'Unexpected default selection' }
    $panel = Get-PlanPanel $button
    $condition = [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::CheckBox)
    $boxes = $panel.FindAll([TreeScope]::Descendants, $condition)
    if ($boxes.Count -ne 4) { throw 'Unexpected scope count' }
    $picks = @{}
    foreach ($box in $boxes) {
        if ($box.Current.ProcessId -ne $Frontend -or !$box.Current.IsEnabled) { throw 'Unexpected checkbox' }
        $pick = $box.GetCurrentPattern([TogglePattern]::Pattern)
        if ($pick.Current.ToggleState -ne [ToggleState]::Off) { throw 'Unexpected preselection' }
        $name = $box.Current.Name
        if (!$name) {
            $text = [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Text)
            $labels = $box.FindAll([TreeScope]::Descendants, $text)
            if ($labels.Count -ne 1 -or $labels[0].Current.ProcessId -ne $Frontend) { throw 'Missing scope name' }
            $name = $labels[0].Current.Name
        }
        $key = Get-PlanKey $name $First $Second $Path $Hash (Get-Item -LiteralPath $Path).Length
        if ($picks.ContainsKey($key)) { throw 'Duplicate scope' }
        $picks[$key] = $pick
    }
    foreach ($key in @('allow','local','worker')) {
        if ($process.HasExited -or $picks[$key].Current.ToggleState -ne [ToggleState]::Off) { throw 'Scope changed' }
        $picks[$key].Toggle()
        if ($picks[$key].Current.ToggleState -ne [ToggleState]::On) { throw 'Selection unavailable' }
    }
    if ($picks.skip.Current.ToggleState -ne [ToggleState]::Off -or !$button.Current.IsEnabled -or
        (Get-PlanImage $Path) -cne $Hash) { throw 'Scope changed before confirmation' }
    $button.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    $null = Wait-Control '长期计划授权已保存，当前未生效。' 'Text' -Contains
}

function Invoke-PlanDialog {
    $window = (Get-Main).GetCurrentPattern([WindowPattern]::Pattern)
    if ($Mode -eq 'plan-close') {
        if ($window.Current.WindowVisualState -ne [WindowVisualState]::Normal -or !$window.Current.CanMaximize) {
            throw 'Expected original normal window'
        }
        $window.SetWindowVisualState([WindowVisualState]::Maximized)
        $end = [DateTime]::UtcNow.AddSeconds(5)
        while ($window.Current.WindowVisualState -ne [WindowVisualState]::Maximized) {
            if ($process.HasExited -or [DateTime]::UtcNow -ge $end) { throw 'Maximize failed' }
            Start-Sleep -Milliseconds 50
        }
        Close-Frontend
        return
    }
    $parts = $Batch.Split(',')
    if ($parts.Count -ne $(if ($Mode -eq 'plan-revoke') { 3 } else { 2 })) { throw 'Expected exact slots' }
    $first, $second = $parts[0], $parts[1]
    $minute = [DateTime]::ParseExact($first, 'HH:mm', [Globalization.CultureInfo]::InvariantCulture)
    if ($minute.AddMinutes(1).ToString('HH:mm', [Globalization.CultureInfo]::InvariantCulture) -cne $second) {
        throw 'Expected adjacent minutes'
    }
    $path = Join-Path $env:LOCALAPPDATA "Yomori\HostWorkspaces\$Workspace\scripts\HostWorker.exe"
    $hash = Get-PlanImage $path
    if ($Mode -eq 'plan-revoke') {
        if ($parts[2] -cnotmatch '^[0-9a-f]{32}$') { throw 'Unexpected batch' }
        $null = Wait-Control ("批次 · " + $parts[2]) 'Text'
        if ($window.Current.WindowVisualState -ne [WindowVisualState]::Maximized) { throw 'Placement not restored' }
    }
    Open-Page '设置'
    $developer = Wait-Control '开发者' 'ListItem' -Contains
    $developer.GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
    Invoke-Control '管理长期计划授权'
    if ($Mode -eq 'plan-select') {
        $null = Wait-Control '长期计划授权 · 未生效'
        Invoke-Control '选择计划'
        Select-PlanRows $first $second $path $hash
        return
    }
    $null = Wait-Control '长期计划授权 · 已生效'
    $null = Wait-Control "每日 $second" 'Text' -Contains
    $null = Wait-Control "SHA-256 $hash" 'Text' -Contains
    Invoke-Control '撤销长期授权'
    $null = Wait-Control '撤销全部长期计划授权？'
    Invoke-Control '确认'
    $null = Wait-Control '长期计划授权已关闭。' 'Text' -Contains
    Close-Frontend
}
