# Offline label parser only. No automation assembly, process, or window.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'dialog.ps1')
$line = [Environment]::NewLine
$task = '本机 · 长期计划校验 · 程序 1'
$path = 'X:\fixture\scripts\HostWorker.exe'
$hash = 'A' * 64
$image = "1. $path$line" + "文件 ID 12345678-ABCDEF0012345678 · 43,210 字节$line" + "SHA-256 $hash"
$sample = @{First='23:59'; Second='00:00'; Path=$path; Hash=$hash; Bytes=43210}
$cases = @{'本机'='local'; "每日 23:59$line$task"='skip'; "每日 00:00$line$task"='allow'; $image='worker'}
foreach ($label in $cases.Keys) {
    if ((Get-PlanKey -Name $label @sample) -cne $cases[$label]) { throw 'Wrong selection' }
}
$invalid = @('通道', "每日 00:01$line$task", "每周一 00:00$line$task", "每日 00:00$line$task、2",
    "每日 00:00$line$task$line$task", $image.Replace('HostWorker','Other'), $image.Replace('scripts','elsewhere'),
    $image.Replace($hash, ('B' * 64)), $image.Replace('43,210','43,211'), $image.Replace('文件 ID','?'))
foreach ($label in $invalid) {
    try { $null = Get-PlanKey -Name $label @sample } catch {
        if ($_.Exception.Message -notin @('Unexpected scope','Unexpected plan')) { throw }
        continue
    }
    throw 'Unexpected scope accepted'
}
Write-Output ('PASS plan labels {0}' -f ($cases.Count + $invalid.Count))
