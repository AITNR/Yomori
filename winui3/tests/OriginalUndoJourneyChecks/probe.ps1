using namespace System.Windows.Automation
param([int]$Owner, [string]$WorkspaceId,
      [ValidateSet('move-out','move-back','child-a','child-b','undo','exhausted','close')][string]$Action,
      [string]$SlotId, [string]$ChannelId)
$ErrorActionPreference = 'Stop'
if (!$Action -or $SlotId -cnotmatch '^[0-9a-f]{32}$' -or $ChannelId -cnotmatch '^[0-9a-f]{32}$') {
    throw 'Invalid calendar identity'
}
# Reuse the hosted guard, candidate path check, PID-scoped Get-Main and exact control helpers.
. (Join-Path $PSScriptRoot '../check_workspace_ui.ps1') -Frontend $Owner -Workspace $WorkspaceId -Mode ready
if ($process.HasExited -or $process.Id -ne $Owner -or (Split-Path -Parent $root) -ne (Join-Path $scratch 'candidate')) {
    throw 'Wrong candidate'
}

function Get-VisibleUndoControl([string]$Label, [switch]$ById) {
    $property = if ($ById) { [AutomationElement]::AutomationIdProperty } else { [AutomationElement]::NameProperty }
    $condition = [PropertyCondition]::new($property, $Label)
    $end = [DateTime]::UtcNow.AddSeconds(8)
    do {
        try {
            $main = Get-Main
            $elements = @($main.FindAll([TreeScope]::Descendants, $condition) | Where-Object {
                $_.Current.ProcessId -eq $Owner -and $_.Current.IsEnabled -and
                ($ById -or $_.Current.ControlType -eq [ControlType]::Button)
            })
            if ($elements.Count -eq 1) {
                $element = $elements[0]
                if (!$element.Current.IsOffscreen) { return $element }
                $node = $element
                while ($node -and ![Automation]::Compare($node, $main)) {
                    $pattern = $null
                    if ($node.TryGetCurrentPattern([ScrollItemPattern]::Pattern, [ref]$pattern)) {
                        $pattern.ScrollIntoView()
                        break
                    }
                    if ($node.TryGetCurrentPattern([ScrollPattern]::Pattern, [ref]$pattern) -and $pattern.Current.VerticallyScrollable) {
                        $direction = if ($element.Current.BoundingRectangle.Top -lt $node.Current.BoundingRectangle.Top) {
                            [ScrollAmount]::SmallDecrement
                        } else { [ScrollAmount]::SmallIncrement }
                        $pattern.Scroll([ScrollAmount]::NoAmount, $direction)
                        break
                    }
                    $node = [TreeWalker]::ControlViewWalker.GetParent($node)
                }
            }
        } catch [ElementNotAvailableException] { }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $end)
    throw 'Required control unavailable or ambiguous'
}

function Get-UndoTaskRow([string]$Id, [string]$Label) {
    $row = Get-VisibleUndoControl "BoardEntry-daily-$SlotId-$Id-1" -ById
    if ($row.Current.Name -cne ($Label + '第 2 项 撤销测试任务，参与本时段执行') -or
        $row.GetCurrentPattern([TogglePattern]::Pattern).Current.ToggleState -ne [ToggleState]::On) {
        throw 'Wrong task or channel'
    }
    return $row
}

function Move-UndoTask {
    Open-Page '编排'
    $daily = (Wait-Control 'BoardDailyMode' -ById).GetCurrentPattern([SelectionItemPattern]::Pattern)
    if (!$daily.Current.IsSelected) { $daily.Select() }
    $source, $target = 'local', $ChannelId
    $from, $to = '本地执行', '撤销测试通道'
    if ($Action -eq 'move-back') { $source, $target = $target, $source; $from, $to = $to, $from }
    $row = Get-UndoTaskRow $source $from
    # The move button is repeated for waits too. Match the same UIA row as the exact task toggle.
    # Invoke the unique button through its own pattern. Never click a guessed screen point.
    $bounds = $row.Current.BoundingRectangle
    if ($bounds.IsEmpty -or $bounds.Height -le 0) { throw 'Missing task row bounds' }
    $condition = [PropertyCondition]::new([AutomationElement]::NameProperty, '移动到其他通道')
    $moves = @((Get-Main).FindAll([TreeScope]::Descendants, $condition) | Where-Object {
        $rect = $_.Current.BoundingRectangle
        $_.Current.ProcessId -eq $Owner -and $_.Current.ControlType -eq [ControlType]::Button -and
        $_.Current.IsEnabled -and !$_.Current.IsOffscreen -and !$rect.IsEmpty -and $rect.Height -gt 0 -and
        $rect.Right -le $bounds.Left -and $rect.Top + $rect.Height / 2 -gt $bounds.Top -and
        $rect.Top + $rect.Height / 2 -lt $bounds.Bottom
    })
    if ($moves.Count -ne 1) { throw 'Ambiguous move action' }
    $moves[0].GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    Invoke-Control $to 'MenuItem'
    $null = Get-UndoTaskRow $target $to
    (Wait-Control 'BoardSave' 'Button' -ById).GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    $null = Wait-Control '已保存' 'Text'
    $null = Get-UndoTaskRow $target $to
}

function Move-UndoChild {
    Open-Page '任务设置'
    $null = Wait-Control '用于 1 条安排' 'Button'
    (Get-VisibleUndoControl '子任务').GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    $name = if ($Action -eq 'child-a') { '步骤甲 · 开始后等 1 秒 · 脚本' } else { '步骤乙 · 开始后等 2 秒 · 脚本' }
    (Get-VisibleUndoControl $name).GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    $null = Wait-Control '子任务 1' 'Text'
    (Get-VisibleUndoControl '下移').GetCurrentPattern([InvokePattern]::Pattern).Invoke()
    $null = Wait-Control '子任务 2' 'Text'
    Invoke-Control '保存更改'
    $null = Wait-Control '更新共享任务？'
    Invoke-Control '保存'
    $null = Wait-Control '任务已保存' -Contains
    $null = Wait-Control '撤销上次保存的编排或任务调整' 'Button'
}

$savedUndo = '撤销上次保存的编排或任务调整'
switch ($Action) {
    'move-out'  { Move-UndoTask }
    'move-back' { Move-UndoTask }
    'child-a'   { Move-UndoChild }
    'child-b'   { Move-UndoChild }
    'undo' {
        Open-Page '任务设置'
        $null = Wait-Control '用于 1 条安排' 'Button'
        Invoke-Control $savedUndo
        $null = Wait-Control '撤销上次保存的调整？'
        Invoke-Control '撤销'
    }
    'exhausted' {
        # Reopen the page to rule out temporary busy/disabled state after the twentieth confirmation.
        Open-Page '编排'
        $null = Wait-Control 'BoardDateMode' -ById
        Open-Page '任务设置'
        $null = Wait-Control '用于 1 条安排' 'Button'
        $null = Wait-Control '保存更改' 'Button'
        $button = Wait-Control $savedUndo 'Button' -DisabledOK
        if ($button.Current.IsEnabled) { throw 'A twenty-first saved undo is available' }
    }
    'close' { Close-Frontend }
    default { throw 'Unknown undo mode' }
}
[Console]::WriteLine('A09-' + $Action)
