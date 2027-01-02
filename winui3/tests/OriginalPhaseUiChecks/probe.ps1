# Called only by the hosted UIA probe after its candidate path and PID checks.
function Invoke-PhaseProbe {
    if ($Mode -in @('phase-confirm','phase-cancel')) {
        if ($Batch) { throw 'Unexpected preflight batch' }
        if ($Mode -eq 'phase-confirm') {
            # Reuse only the read-only worker build and byte comparison.
            . (Join-Path $PSScriptRoot '../OriginalPlanUiChecks/dialog.ps1')
            $image = Join-Path $env:LOCALAPPDATA "Yomori/HostWorkspaces/$Workspace/scripts/HostWorker.exe"
            $null = Get-PlanImage $image
            Invoke-Control '今日安排'
        }
        # The modal is shown after preflight and before a start can be submitted.
        $null = Wait-Control '执行今日安排 · 手动时段？' -Contains
        $null = Wait-Control '本机 · 2 步' 'Text'
        $null = Wait-Control '开始执行' 'Button'
        if ($Mode -eq 'phase-cancel') {
            Invoke-Control '取消'
            $null = Wait-Control '今日安排' 'Button'
        }
        return
    }
    if ($Batch) {
        if ($Batch -cnotmatch '^[a-f0-9]{32}$') { throw 'Invalid active batch' }
        $null = Wait-Control ("批次 · " + $Batch) 'Text'
    }
    $button = if ($Mode -eq 'phase-paused') { 'ResumeButton' } else { 'PauseButton' }
    $null = Wait-Control $button 'Button' -ById
    $null = Wait-Control 'StopButton' 'Button' -ById
}
