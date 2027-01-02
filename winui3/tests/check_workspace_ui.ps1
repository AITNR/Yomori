using namespace System.Windows.Automation
param([int]$Frontend, [string]$Workspace, [string]$Mode, [string]$Batch)
$ErrorActionPreference = 'Stop'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:GITHUB_ACTIONS -ne 'true' -or
    $env:GITHUB_REF_NAME -notlike 'codex/host-split-*' -or $env:GH_TOKEN -or $Frontend -le 0 -or
    $env:GITHUB_RUN_ID -notmatch '^[0-9]+$' -or $env:GITHUB_RUN_ATTEMPT -notmatch '^[0-9]+$' -or
    $Workspace -cnotmatch '^[a-f0-9]{32}$' -or $Mode -notin @('normal','crash','reopen','ready','save','draft','conflict',
        'veto','notice','undo','undo-fault','refresh-failed','query-undo','preview','review','revert','legacy','expired','authorize',
        'plan-select','plan-close','plan-revoke','phase-confirm','phase-cancel','phase-running','phase-paused')) {
    throw 'Requires the isolated UI workflow'
}
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms
$process = Get-Process -Id $Frontend
$scratch = Join-Path $env:RUNNER_TEMP ("rollback-" + $env:GITHUB_RUN_ID + '-' + $env:GITHUB_RUN_ATTEMPT)
$installed = Join-Path $scratch '工作区 installed'
$root = Split-Path -Parent $process.Path
if ($process.Path -ne (Join-Path $root 'Yomori.exe') -or $process.ProcessName -ne 'Yomori' -or
    $process.Path -ne $env:YOMORI_UI_EXE -or ((Split-Path -Parent $root) -ne (Join-Path $scratch 'candidate') -and
    !($root -eq $installed -and $Mode -in @('preview','review','revert')))) { throw 'Wrong UI executable' }
$owned = [PropertyCondition]::new([AutomationElement]::ProcessIdProperty, $Frontend)
function Get-Main {
    if ($process.HasExited) { throw 'Frontend exited unexpectedly' }
    $windows = [AutomationElement]::RootElement.FindAll([TreeScope]::Children, $owned)
    $main = @($windows | Where-Object { $_.Current.Name -eq 'Yomori' })
    if ($main.Count -gt 1 -or ($windows | Where-Object { $_.Current.Name -match '工作区' })) { throw 'Unexpected second desktop' }
    if ($main.Count -eq 1) { return $main[0] }
}
function Wait-Control([string]$Name, [string]$Kind = '', [switch]$ById, [switch]$DisabledOK, [switch]$Contains) {
    $timeout = if ($Mode -in @('review','revert')) { 150 } else { 30 }
    $end = [DateTime]::UtcNow.AddSeconds($timeout)
    $property = if ($ById) { [AutomationElement]::AutomationIdProperty } else { [AutomationElement]::NameProperty }
    $condition = if ($Contains) { [Condition]::TrueCondition } else { [PropertyCondition]::new($property, $Name) }
    do {
        try {
            $main = Get-Main
            if ($main) {
                $found = @($main.FindAll([TreeScope]::Descendants, $condition) | Where-Object {
                    $_.Current.ProcessId -eq $Frontend -and !$_.Current.IsOffscreen -and
                    ($DisabledOK -or $_.Current.IsEnabled) -and (!$Kind -or $_.Current.ControlType.ProgrammaticName -eq "ControlType.$Kind") -and
                    (!$Contains -or $_.Current.Name.Contains($Name))
                })
                if ($found.Count -eq 1) { return $found[0] }
            }
        } catch [ElementNotAvailableException] { }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $end)
    throw "Missing or ambiguous control in $Mode"
}
function Invoke-Control([string]$Name, [string]$Kind = 'Button') {
    $control = Wait-Control $Name $Kind
    $control.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
}
function Open-Page([string]$Label, [switch]$Keyboard) {
    $item = Wait-Control $Label 'ListItem'
    if (!$Keyboard) { $item.GetCurrentPattern([SelectionItemPattern]::Pattern).Select(); return }
    $item.SetFocus()
    $focus = [AutomationElement]::FocusedElement
    if ($process.HasExited -or $focus.Current.ProcessId -ne $Frontend -or ![Automation]::Compare($focus, $item)) {
        throw 'Keyboard target changed'
    }
    [System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
}
function Close-Frontend {
    Invoke-Control '后台状态与退出选项'
    Invoke-Control '仅退出界面' 'MenuItem'
}
function Check-Desktop {
    $main = Get-Main
    foreach ($control in $main.FindAll([TreeScope]::Descendants, [Condition]::TrueCondition)) {
        if ($control.Current.Name -in @('选择工作区','启动独立后端','工作区首页','工作区编号') -or
            $control.Current.Name.Contains($Workspace)) { throw 'Legacy operation or identifier exposed' }
    }
}
function Confirm-TaskName([string]$Expected, [string]$Replacement = '') {
    Invoke-Control '重命名'
    $null = Wait-Control '修改名称'
    $field = Wait-Control '任务名称' 'Edit'
    $value = $field.GetCurrentPattern([ValuePattern]::Pattern)
    if ($value.Current.Value -cne $Expected) { throw 'Unexpected draft' }
    if ($Replacement) {
        $value.SetValue($Replacement)
        if ($value.Current.Value -cne $Replacement) { throw 'Rename input rejected' }
    }
    Invoke-Control '确定'
    $null = Wait-Control '重命名' 'Button'
}
if ($Mode -in @('preview','review')) {
    # The portable run follows installation. Upgrade runs also have earlier Host workspaces.
    # Only the clean installation fixture expects one source. Never infer this from missing controls.
    $fixture = Get-Content -Raw -LiteralPath (Join-Path $scratch 'eligibility.json') | ConvertFrom-Json
    if ($fixture.head -cne $env:GITHUB_SHA -or $fixture.run -ne [long]$env:GITHUB_RUN_ID -or
        $fixture.role -cnotin 'previous','upgrade-source','none') { throw 'Unexpected migration fixture' }
    $multiple = $root -ne $installed -or $fixture.role -cne 'none'
    $location = $root
    if ($location.StartsWith($env:USERPROFILE + '\', [StringComparison]::OrdinalIgnoreCase)) {
        $location = '%USERPROFILE%' + $location.Substring($env:USERPROFILE.Length)
    }
    $location = '原程序 · ' + $location
    if ($Mode -eq 'preview') {
        $null = Wait-Control '找回原数据'
        Check-Desktop
        if ($multiple) {
            $null = Wait-Control '查看来源差异' 'Button' -DisabledOK
            $condition = [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::RadioButton)
            $radios = @((Get-Main).FindAll([TreeScope]::Descendants, $condition) | Where-Object {
                $_.Current.ProcessId -eq $Frontend -and $_.Current.AutomationId -cmatch '^MigrationSource[1-9][0-9]*$'
            })
            $source = @($radios | Where-Object { [string]::Equals($_.Current.Name, $location, [StringComparison]::Ordinal) })
            if ($radios.Count -lt 2 -or $source.Count -ne 1 -or !$source[0].Current.IsEnabled) { throw 'Missing or ambiguous migration source' }
            $number = $source[0].Current.AutomationId.Substring('MigrationSource'.Length)
            # The radio elements expire when the first dialog closes. Snapshot only their display labels.
            $retained = @(foreach ($radio in $radios) {
                $index = $radio.Current.AutomationId.Substring('MigrationSource'.Length)
                if ($index -cne $number) { "保留原件 $index · $($radio.Current.Name)" }
            })
            $selection = $source[0].GetCurrentPattern([SelectionItemPattern]::Pattern)
            $selection.Select()
            $null = Wait-Control '查看来源差异' 'Button'
            if (!$selection.Current.IsSelected) { throw 'Migration source not selected' }
            Invoke-Control '查看来源差异'
        }
    }
    # Both probes verify the selected path before the review probe may confirm the cutover.
    if ($multiple) {
        $null = Wait-Control '核对来源差异'
        $null = Wait-Control ('主来源 · ' + $location) 'Text'
        $null = Wait-Control '返回重选' 'Button'
        $null = Wait-Control '取消' 'Button'
        # Rows can be below the fold. Require the fixture summary and real comparison text, not just the headings.
        $condition = [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Text)
        $lines = @((Get-Main).FindAll([TreeScope]::Descendants, $condition) | Where-Object {
            $_.Current.ProcessId -eq $Frontend
        } | ForEach-Object { $_.Current.Name })
        if ($lines -cnotcontains '任务 0 项，已有认领 1 条，未决 0 条' -or
            !($lines -cmatch '^已有认领\s+主来源 1 条 / 原件 [0-9]+ 条')) { throw 'Missing source comparison details' }
        $others = @($lines -cmatch '^保留原件 [1-9][0-9]* · .+')
        if (!$others.Count) { throw 'Missing retained sources' }
        if ($Mode -eq 'preview') {
            if ($others.Count -ne $radios.Count - 1) { throw 'Incomplete source comparison' }
            foreach ($label in $retained) {
                if ($others -cnotcontains $label) { throw 'Wrong retained source' }
            }
            $null = Wait-Control "只接入来源 $number。其余 $($others.Count) 份原件保留在原处，不合并、不覆盖。" 'Text'
        }
        Check-Desktop
    } else { $null = Wait-Control $location 'Text' }
    $null = Wait-Control '确认并准备切换' 'Button'
    if ($Mode -eq 'review') {
        Invoke-Control '确认并准备切换'
        $null = Wait-Control '核对接回的数据'
        $null = Wait-Control '任务 0 项，已有认领 1 条，未决 0 条'
        $null = Wait-Control '确认并保持暂停' 'Button'
    }
} elseif ($Mode -eq 'revert') {
    $null = Wait-Control '核对接回的数据'
    Invoke-Control '撤回切换'
    $null = Wait-Control '已撤回切换'
    Invoke-Control '关闭'
    $null = Wait-Control '尚未确认数据来源。可重试接入或退出。' 'Text' -Contains
    Close-Frontend
} elseif ($Mode -eq 'expired') {
    $null = Wait-Control '这条通知已过期或属于其他数据来源。' 'Text' -Contains
    Check-Desktop
    Close-Frontend
} elseif ($Mode -eq 'refresh-failed') {
    $null = Wait-Control '后台已受理操作，刷新失败。' 'Text' -Contains
    $null = Wait-Control '重试接入' 'Button'
} else {
    if ($Mode -ne 'phase-cancel') { $null = Wait-Control '主舞台' 'ListItem' }
    Check-Desktop
    if ($Mode -like 'phase-*') {
        . (Join-Path $PSScriptRoot 'OriginalPhaseUiChecks/probe.ps1')
        Invoke-PhaseProbe
        return
    }
    if ($Mode -in @('plan-select','plan-close','plan-revoke')) {
        . (Join-Path $PSScriptRoot 'OriginalPlanUiChecks/dialog.ps1')
        Invoke-PlanDialog
        return
    }
    switch ($Mode) {
        'authorize' {
            # This is the real SettingsPage. No approval manifest, ticket, or fixture is injected.
            Open-Page '设置'
            $developer = Wait-Control '开发者' 'ListItem' -Contains
            $developer.GetCurrentPattern([SelectionItemPattern]::Pattern).Select()
            Invoke-Control '管理本次后台授权'
            $scope = Wait-Control '执行已核准的本机程序'
            $toggle = $scope.GetCurrentPattern([TogglePattern]::Pattern)
            if ($toggle.Current.ToggleState -ne [ToggleState]::Off) { throw 'Unexpected grant' }
            $toggle.Toggle()
            if ($toggle.Current.ToggleState -ne [ToggleState]::On) { throw 'Local grant unavailable' }
            Invoke-Control '重启并核对授权'
            $null = Wait-Control '核对本次可执行程序'
            $null = Wait-Control '本次允许在本机执行勾选的程序。' 'Text' -Contains
            $path = Join-Path $env:LOCALAPPDATA "Yomori\HostWorkspaces\$Workspace\scripts\HostWorker.exe"
            $reference = Join-Path $env:RUNNER_TEMP 'ui-worker\HostWorker.exe'
            $hash = (Get-FileHash -LiteralPath $reference -Algorithm SHA256).Hash
            $row = Wait-Control $path 'CheckBox' -Contains
            $lines = $row.Current.Name -split '[\r\n]+'
            if ($lines.Count -ne 3 -or $lines[0] -ne $path -or $lines[2] -cne "SHA-256 $hash" -or
                (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -cne $hash) { throw 'Unexpected offered image' }
            $pick = $row.GetCurrentPattern([TogglePattern]::Pattern)
            if ($pick.Current.ToggleState -ne [ToggleState]::Off) { throw 'Unexpected preselection' }
            $pick.Toggle()
            if ($pick.Current.ToggleState -ne [ToggleState]::On) { throw 'Selection unavailable' }
            Invoke-Control '确认选中项并重启'
        }
        'legacy' { $null = Wait-Control '旧快捷方式已合并到当前界面。' 'Text' -Contains }
        'save' {
            Open-Page '任务设置'
            Confirm-TaskName '界面重接测试' '界面已保存'
            Invoke-Control '保存更改'
            $null = Wait-Control '后续执行会使用新配置，已启动的任务不受影响。' 'Text'
            Confirm-TaskName '界面已保存'
            Open-Page '日志'
            $null = Wait-Control 'FollowTailSwitch' -ById
        }
        'draft' {
            Open-Page '任务设置'
            Confirm-TaskName '界面重接测试' '保留的草稿'
            Confirm-TaskName '保留的草稿'
        }
        'conflict' {
            Confirm-TaskName '保留的草稿'
            Invoke-Control '保存更改'
            $null = Wait-Control '保存冲突，后台、通道或日历修订已变化。请核对草稿并重新读取。' 'Text'
            Confirm-TaskName '保留的草稿'
        }
        'veto' {
            $null = Wait-Control '有草稿或未决操作，已取消本次自动退出。' 'Text' -Contains
            Confirm-TaskName '保留的草稿'
        }
        'undo' {
            Open-Page '任务设置'
            Confirm-TaskName '已保存的任务'
            Invoke-Control '撤销上次保存的编排或任务调整'
            $null = Wait-Control '撤销上次保存的调整？'
        }
        'undo-fault' { Invoke-Control '撤销' }
        'query-undo' {
            $null = Wait-Control '操作结果待核实，请查询原操作，勿重复提交。' 'Text' -Contains
            Invoke-Control '核对操作'
            $null = Wait-Control '已核对原操作。' 'Text' -Contains
            Open-Page '任务设置'
            Confirm-TaskName '界面重接测试'
        }
        'notice' {
            if ($Batch -cnotmatch '^[0-9a-f]{32}$') { throw 'Missing notification batch' }
            $null = Wait-Control ("批次 · " + $Batch) 'Text'
            Invoke-Control '通知'
            $row = Wait-Control '批次已完成' 'ListItem' -Contains
            $row.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
            $body = Wait-Control '通知正文'
            $match = @($body.FindAll([TreeScope]::Descendants, [Condition]::TrueCondition) | Where-Object {
                $_.Current.ProcessId -eq $Frontend -and $_.Current.Name.Contains("批次 · " + $Batch)
            })
            if (!$match.Count) { throw 'Wrong notification details' }
            Invoke-Control '查看批次日志'
            $null = Wait-Control ("批次 · " + $Batch) 'Text'
        }
        'normal' {
            foreach ($page in @(@('multiview','画面','通道管理…'), @('tasks','任务设置','切换任务与日历页面'),
                @('board','编排','BoardDateMode'), @('channels','通道','AddButton'), @('stats','统计','打开后台统计归档目录'),
                @('logs','日志','FollowTailSwitch'), @('settings','设置','SectionNav'), @('home','主舞台','会话通道'))) {
                $main = Get-Main
                [Console]::WriteLine("BEGIN $($page[0]) $($main.Current.NativeWindowHandle)")
                if ([Console]::ReadLine() -ne 'go') { throw 'Capture unavailable' }
                Open-Page $page[1] -Keyboard:($page[0] -eq 'multiview')
                $byId = $page[0] -in @('board','channels','settings','logs')
                $markerKind = if ($page[0] -eq 'home') { 'Button' } else { '' }
                $null = Wait-Control $page[2] $markerKind -ById:$byId -DisabledOK
                Start-Sleep -Milliseconds 550
                Check-Desktop
                [Console]::WriteLine("END $($page[0])")
                if ([Console]::ReadLine() -ne 'saved') { throw 'Missing evidence' }
            }
        }
    }
    if ($Mode -in @('conflict','veto')) {
        Open-Page '日志'
        $null = Wait-Control '保存任务修改？'
        Invoke-Control '放弃'
        $null = Wait-Control 'FollowTailSwitch' -ById
    }
    if ($Mode -in @('normal','reopen','notice','query-undo')) { Close-Frontend }
}
