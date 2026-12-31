using namespace System.Windows.Automation
param([int]$Frontend, [string]$Workspace, [string]$Mode, [string]$Batch)
$ErrorActionPreference = 'Stop'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:GITHUB_ACTIONS -ne 'true' -or
    $env:GITHUB_REF_NAME -notlike 'codex/host-split-*' -or $env:GH_TOKEN -or $Frontend -le 0 -or
    $Workspace -notmatch '^[a-f0-9]{32}$' -or $Mode -notin @('normal', 'crash', 'reopen', 'ready', 'draft', 'winner', 'conflict', 'veto', 'notice', 'undo-fault', 'refresh-failed', 'query-undo')) { throw 'Requires the isolated UI workflow' }
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$process = Get-Process -Id $Frontend
$expectedRoot = Join-Path $env:RUNNER_TEMP ("rollback-" + $env:GITHUB_RUN_ID + '-' + $env:GITHUB_RUN_ATTEMPT + '\candidate\')
if (!$process.Path.StartsWith($expectedRoot, [StringComparison]::OrdinalIgnoreCase) -or $process.ProcessName -ne 'Yomori') { throw 'Wrong UI executable' }
$owned = [PropertyCondition]::new([AutomationElement]::ProcessIdProperty, $Frontend)
function Wait-WorkspaceElement([string]$Title, [string]$Button = '') {
    $end = [DateTime]::UtcNow.AddSeconds(30)
    do {
        if ($process.HasExited) { throw "UI exited $($process.ExitCode) waiting for $Title $Button" }
        $windows = [AutomationElement]::RootElement.FindAll([TreeScope]::Children, $owned)
        $titles = @()
        foreach ($window in $windows) {
            try {
                $titles += $window.Current.Name
                if ($window.Current.Name -ne $Title) { continue }
                if (!$Button) { return $window }
                $name = [PropertyCondition]::new([AutomationElement]::NameProperty, $Button)
                $control = $window.FindFirst([TreeScope]::Descendants, $name)
                if ($control -and $control.Current.IsEnabled -and $control.Current.ProcessId -eq $Frontend) { return $control }
            } catch [ElementNotAvailableException] { continue }
        }
        Start-Sleep -Milliseconds 180
    } while ([DateTime]::UtcNow -lt $end)
    throw "Missing owned UI element [$Title] [$Button]. Windows: $($titles -join ', ')"
}
$main = 'Yomori · 独立工作区'
function Invoke-WorkspaceButton([string]$Label) {
    $control = Wait-WorkspaceElement $main $Label
    $control.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
}
if ($Mode -notin @('refresh-failed', 'query-undo')) { $null = Wait-WorkspaceElement $main '工作区首页' }
if ($Mode -in @('draft', 'winner', 'conflict')) {
    $field = Wait-WorkspaceElement $main '工作区任务名称'
    $value = $field.GetCurrentPattern([ValuePattern]::Pattern)
    if ($Mode -eq 'conflict') {
        if ($value.Current.Value -ne '保留的草稿') { throw 'Draft lost before save' }
        Invoke-WorkspaceButton '保存所选任务'
        $null = Wait-WorkspaceElement $main '数据已改变，草稿未覆盖。 请重新获取当前修订。'
        if ($value.Current.Value -ne '保留的草稿') { throw 'Draft lost after conflict' }
        Invoke-WorkspaceButton '放弃草稿'
    } else {
        if ($value.Current.Value -ne '界面重接测试') { throw 'Wrong initial selection' }
        if ($Mode -eq 'draft') { $value.SetValue('保留的草稿') }
        else {
            $value.SetValue('已保存的任务')
            Invoke-WorkspaceButton '保存所选任务'
            $null = Wait-WorkspaceElement $main '已保存所选任务。'
        }
    }
}
if ($Mode -eq 'veto') {
    $null = Wait-WorkspaceElement $main '已取消本次自动退出。'
    $field = Wait-WorkspaceElement $main '工作区任务名称'
    if ($field.GetCurrentPattern([ValuePattern]::Pattern).Current.Value -ne '保留的草稿') { throw 'Auto-exit lost draft' }
    Invoke-WorkspaceButton '放弃草稿'
}
if ($Mode -eq 'normal') {
    foreach ($pair in @(@('工作区首页','首页'), @('任务库与今日安排','任务与日历'), @('通道管理','通道管理'), @('日志页','日志'), @('耗时统计','耗时统计'))) {
        Invoke-WorkspaceButton $pair[0]
        $window = Wait-WorkspaceElement ("Yomori · 工作区 " + $Workspace + ' · ' + $pair[1])
        if ($pair[1] -eq '通道管理') { $null = Wait-WorkspaceElement $window.Current.Name '刷新通道状态' }
        if ($pair[1] -eq '任务与日历') {
            $title = $window.Current.Name
            $null = Wait-WorkspaceElement $title '在工作区编辑'
            $today = Wait-WorkspaceElement $title '今日安排'
            $today.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
            $library = Wait-WorkspaceElement $title '工作区任务库'
            $library.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
            $null = Wait-WorkspaceElement $title '复制到任务库'
        }
        Write-Host "PASS page $($pair[1]) pid $Frontend"
    }
}
if ($Mode -eq 'undo-fault') { Invoke-WorkspaceButton '撤销上次编排' }
if ($Mode -in @('refresh-failed', 'query-undo')) {
    $operation = [guid]::ParseExact($Batch, 'D').ToString('D')
    if ($Mode -eq 'refresh-failed') {
        # Commands are disabled while the original write is unresolved. The query
        # and the status text are outside the disabled commands panel.
        $null = Wait-WorkspaceElement $main ("后台已受理操作 " + $operation + "，界面刷新失败。请查询上次操作，勿重复提交。")
    } else {
        Invoke-WorkspaceButton '查询上次操作'
        $null = Wait-WorkspaceElement $main ("已找到原操作 " + $operation + "。")
        $null = Wait-WorkspaceElement $main '撤销上次编排'
    }
}
if ($Mode -eq 'notice') {
    if ($Batch -notmatch '^[a-f0-9]{32}$') { throw 'Missing notification batch' }
    $null = Wait-WorkspaceElement $main ("批次详情 · " + $Batch)
    Invoke-WorkspaceButton '收起记录'
    Invoke-WorkspaceButton '查看通知对应批次'
    $null = Wait-WorkspaceElement $main '已将所选通知标记为已读。'
    $null = Wait-WorkspaceElement $main ("批次详情 · " + $Batch)
}
if ($Mode -in @('normal', 'reopen', 'notice')) { Invoke-WorkspaceButton '仅退出界面' }
Write-Host "PASS owned frontend $Mode pid $Frontend"
