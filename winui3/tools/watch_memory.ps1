<#
.SYNOPSIS
  外部采样 Yomori 进程的内存 / 线程 / 句柄曲线，用来判定「是不是泄漏」。

.DESCRIPTION
  程序自己每分钟打一行 [memory] 采样，但它只有瞬时值，看不出趋势；而且它跑在提权
  上下文里，外部工具读不到线程起始地址。这个脚本解决第一件事：把瞬时值连成曲线，
  并给出**线性增长斜率**。

  判读方法（重要，别只看绝对值）：
    · 线程数随时间单调上升 → 线程泄漏。正常应在一个水位上下波动。
    · Private 单调上升且不是台阶式（台阶 = 一次分配一颗大缓冲，正常）
      → 累积型泄漏。
    · 断开全部连接后 Private / 线程应回落到接近连接前的水平；不回落就是没回收。

  为什么不读 GPU committed：Get-Counter 的 GPU 计数器在非提权的 shell 里对提权进程
  经常返回空，脚本会尽力读、读不到就留空，不要把空值当成 0。

.EXAMPLE
  # 常规用法：先连上两路 1080p，再跑 30 分钟
  powershell -ExecutionPolicy Bypass -File winui3\tools\watch_memory.ps1 -DurationMinutes 30

.EXAMPLE
  # 快速确认「断开后有没有回落」：跑 5 分钟，中途手动断开连接
  powershell -ExecutionPolicy Bypass -File winui3\tools\watch_memory.ps1 -DurationMinutes 5 -IntervalSeconds 5
#>
[CmdletBinding()]
param(
    [string]$ProcessName = 'Yomori',
    [int]$IntervalSeconds = 15,
    [int]$DurationMinutes = 30,
    [string]$OutFile = ''
)

$ErrorActionPreference = 'Stop'
$watchId = [Guid]::NewGuid().ToString('N').Substring(0, 12)

if ([string]::IsNullOrWhiteSpace($OutFile)) {
    $stamp = Get-Date -Format 'yyyyMMdd_HHmmss'
    $OutFile = Join-Path (Get-Location) "memory_watch_${stamp}_$watchId.csv"
}
$OutFile = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutFile)
$diagnosticPath = "$OutFile.diagnostics.log"
$fallbackDiagnosticPath = Join-Path ([IO.Path]::GetTempPath()) "Yomori-memory-watch-$watchId.log"
$script:WatchLogUnavailable = $false

function Write-WatchDiagnostic([string]$Stage, [string]$Detail, [System.Management.Automation.ErrorRecord]$Failure, [switch]$Warning) {
    if ($Failure) {
        $cause = $Failure.Exception.GetBaseException()
        $Detail += (' HRESULT=0x{0:X8} error_id={1}' -f $cause.HResult, $Failure.FullyQualifiedErrorId)
        if ($cause -is [System.ComponentModel.Win32Exception]) { $Detail += ' Win32=' + $cause.NativeErrorCode }
        $Detail += ' ' + ($cause.Message -replace '[\r\n]+', ' ')
    }
    $Detail = $Detail -replace '[\p{Cc}]+', ' '
    $line = '[{0:O}] [memory-watch {1}] {2} {3}' -f [DateTimeOffset]::Now, $watchId, $Stage, $Detail
    if ($Warning) { Write-Warning $line } else { Write-Host $line }
    try {
        $primaryLine = $line
        if ($script:WatchLogUnavailable) {
            $primaryLine = ('[{0:O}] [memory-watch {1}] diagnostics-write-recovered' -f [DateTimeOffset]::Now, $watchId) + [Environment]::NewLine + $line
        }
        [IO.File]::AppendAllText($diagnosticPath, $primaryLine + [Environment]::NewLine)
        $script:WatchLogUnavailable = $false
    } catch {
        if (-not $script:WatchLogUnavailable) {
            $writeFailure = 'diagnostics-write-failed HRESULT=0x{0:X8}; fallback {1}' -f $_.Exception.GetBaseException().HResult, $fallbackDiagnosticPath
            Write-Warning $writeFailure
            $line = ('[{0:O}] [memory-watch {1}] {2}' -f [DateTimeOffset]::Now, $watchId, $writeFailure) + [Environment]::NewLine + $line
        }
        $script:WatchLogUnavailable = $true
        try { [IO.File]::AppendAllText($fallbackDiagnosticPath, $line + [Environment]::NewLine) } catch { }
    }
}

function Get-WatchFailureKey([System.Management.Automation.ErrorRecord]$Failure) {
    if (-not $Failure) { return '' }
    $cause = $Failure.Exception.GetBaseException()
    $native = if ($cause -is [System.ComponentModel.Win32Exception]) { $cause.NativeErrorCode } else { '' }
    return ('/{0}/{1}/{2}' -f $Failure.FullyQualifiedErrorId, $cause.HResult, $native)
}

function Get-GpuLocalSample([int]$TargetId) {
    $memory = [ordered]@{ Value = ''; State = 'gpu-instance-missing'; Detail = ''; Failure = $null }
    try {
        $counter = Get-Counter '\GPU Process Memory(*)\Local Usage' -ErrorAction Stop
        $matchingSamples = @($counter.CounterSamples | Where-Object { $_.InstanceName -match "^pid_${TargetId}_" })
        if ($matchingSamples.Count -eq 0) { return $memory }

        $invalid = @($matchingSamples | Where-Object {
            $_.Status -notin @(0, 1) -or $null -eq $_.CookedValue -or $_.CookedValue -lt 0 -or
            [double]::IsNaN($_.CookedValue) -or [double]::IsInfinity($_.CookedValue)
        })
        if ($invalid.Count -gt 0) {
            $memory.State = 'gpu-counter-invalid'
            $memory.Detail = 'Status=0x{0:X8} invalid_samples={1}' -f $invalid[0].Status, $invalid.Count
            return $memory
        }

        $sum = ($matchingSamples | Measure-Object -Property CookedValue -Sum).Sum
        $memory.Value = [math]::Round($sum / 1MB, 1)
        $memory.State = 'gpu-counter-ready'
    } catch {
        $memory.State = 'gpu-counter-read-failed'
        $memory.Failure = $_
    }
    return $memory
}

function Get-ProcessSample {
    param([string]$Name)

    # 主控是 requireAdministrator，非提权 shell 读不到 StartTime / 线程起始地址，
    # 但 WS / Private / ThreadCount / HandleCount 这些计数是可读的（实测确认）。
    try { $procs = @(Get-Process -Name $Name -ErrorAction Stop) }
    catch {
        if ($_.CategoryInfo.Category -eq 'ObjectNotFound') { return $null }
        throw
    }
    if ($procs.Count -eq 0) { return $null }

    # 多个实例时取占用最大的那个（多画面 / 代理副本都在同一个 exe 名下）。
    $p = $procs | Sort-Object -Property WorkingSet64 -Descending | Select-Object -First 1

    $sample = [pscustomobject]@{
        Time       = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
        Pid        = $p.Id
        PrivateMB  = [math]::Round($p.PrivateMemorySize64 / 1MB, 1)
        WorkingMB  = [math]::Round($p.WorkingSet64 / 1MB, 1)
        Threads    = $p.Threads.Count
        Handles    = $p.HandleCount
        GpuLocalMB = ''
        Instances  = $procs.Count
        StartStamp = $null
        IdentityFailure = $null
        Gpu = $null
        Segment = 0
        ElapsedSeconds = 0.0
    }
    try { $sample.StartStamp = $p.StartTime.ToUniversalTime().Ticks }
    catch { $sample.IdentityFailure = $_ }
    $sample.Gpu = Get-GpuLocalSample $sample.Pid
    if ($sample.Gpu.State -eq 'gpu-counter-ready' -and $null -ne $sample.StartStamp) {
        try {
            $observed = Get-Process -Id $sample.Pid -ErrorAction Stop
            if ($observed.StartTime.ToUniversalTime().Ticks -ne $sample.StartStamp) {
                $sample.Gpu = @{ Value = ''; State = 'gpu-process-changed'; Detail = 'Process start stamp changed during sampling.'; Failure = $null }
            }
        } catch {
            $sample.Gpu = @{ Value = ''; State = 'gpu-process-identity-unavailable'; Detail = ''; Failure = $_ }
        }
    }
    $sample.GpuLocalMB = $sample.Gpu.Value
    return $sample
}

function Show-Slope {
    param($Rows, [string]$Field, [string]$Unit)

    $valid = @($Rows | Where-Object { $null -ne $_.$Field -and '' -ne $_.$Field })
    if ($valid.Count -lt 3) { return }
    $values = @($valid | ForEach-Object { [double]$_.$Field })

    $first = [double]$values[0]
    $last = [double]$values[$values.Count - 1]
    $delta = $last - $first
    $seconds = $valid[-1].ElapsedSeconds - $valid[0].ElapsedSeconds
    if ($seconds -le 0) { return }
    $perHour = [math]::Round($delta / $seconds * 3600, 1)

    $peak = ($values | Measure-Object -Maximum).Maximum
    $trough = ($values | Measure-Object -Minimum).Minimum

    "{0,-10} first={1}{2} last={3}{2} peak={4}{2} min={5}{2} delta={6}{2} (per hour: {7}{2})" -f `
        $Field, $first, $Unit, $last, $peak, $trough, $delta, $perHour
}

# ---------------- 主循环 ----------------

$rows = New-Object System.Collections.Generic.List[object]
$segment = 0
$lastPid = $null
$lastStartStamp = $null
$lastGpuState = ''
$lastIdentityFailure = ''
$lastProcessState = ''
$missing = 0
$unavailableGpu = 0
$failedSamples = 0
$stage = 'validate-interval'
try {
    if ($IntervalSeconds -le 0 -or $DurationMinutes -le 0) { throw 'Sampling interval and duration must be positive.' }
    Write-WatchDiagnostic 'start' "name=$ProcessName interval_seconds=$IntervalSeconds duration_minutes=$DurationMinutes csv=$OutFile" $null

    $stage = 'open-csv'
    $header = 'time,pid,private_mb,working_mb,threads,handles,gpu_local_mb,instances'
    [IO.File]::WriteAllText($OutFile, $header + [Environment]::NewLine, [Text.UTF8Encoding]::new($true))
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $duration = [TimeSpan]::FromMinutes($DurationMinutes)

    while ($clock.Elapsed -lt $duration) {
        $stage = 'read-process-sample'
        $sample = $null
        $sampleFailure = $null
        try { $sample = Get-ProcessSample -Name $ProcessName }
        catch { $sampleFailure = $_; $failedSamples++ }

        if ($null -eq $sample) {
            $state = if ($sampleFailure) { 'process-read-failed' } else { 'process-missing' }
            if (-not $sampleFailure) { $missing++ }
            $stateKey = $state + (Get-WatchFailureKey $sampleFailure)
            if ($lastProcessState -ne $stateKey) {
                Write-WatchDiagnostic $state "name=$ProcessName" $sampleFailure -Warning:([bool]$sampleFailure)
            }
            $lastProcessState = $stateKey
            $lastPid = $null
            $lastStartStamp = $null
            $lastGpuState = ''
            $lastIdentityFailure = ''
        } else {
            $changedIdentity = $sample.Pid -eq $lastPid -and $null -ne $lastStartStamp -and
                $null -ne $sample.StartStamp -and $lastStartStamp -ne $sample.StartStamp
            if ($sample.Pid -ne $lastPid -or $changedIdentity) {
                $segment++
                Write-WatchDiagnostic 'process-segment' "previous_pid=$lastPid pid=$($sample.Pid) segment=$segment changed_identity=$changedIdentity" $null
                $lastPid = $sample.Pid
                $lastStartStamp = $null
                $lastGpuState = ''
                $lastIdentityFailure = ''
            }
            if ($null -ne $sample.StartStamp) { $lastStartStamp = $sample.StartStamp }
            $identityFailure = Get-WatchFailureKey $sample.IdentityFailure
            if ($identityFailure -and $identityFailure -ne $lastIdentityFailure) {
                Write-WatchDiagnostic 'process-start-unavailable' "pid=$($sample.Pid)" $sample.IdentityFailure -Warning
            } elseif (-not $identityFailure -and $lastIdentityFailure) {
                Write-WatchDiagnostic 'process-start-recovered' "pid=$($sample.Pid)" $null
            }
            $lastIdentityFailure = $identityFailure
            $lastProcessState = 'ready'

            $gpuState = $sample.Gpu.State + $sample.Gpu.Detail + (Get-WatchFailureKey $sample.Gpu.Failure)
            if ($gpuState -ne $lastGpuState) {
                Write-WatchDiagnostic $sample.Gpu.State ("pid=$($sample.Pid) " + $sample.Gpu.Detail) $sample.Gpu.Failure `
                    -Warning:($sample.Gpu.State -notin @('gpu-counter-ready', 'gpu-instance-missing'))
                $lastGpuState = $gpuState
            }
            if ($sample.Gpu.State -ne 'gpu-counter-ready') { $unavailableGpu++ }
            $sample.Segment = $segment
            $sample.ElapsedSeconds = $clock.Elapsed.TotalSeconds
            $line = [string]::Format([Globalization.CultureInfo]::InvariantCulture, '{0},{1},{2},{3},{4},{5},{6},{7}',
                [object[]]@($sample.Time, $sample.Pid, $sample.PrivateMB, $sample.WorkingMB, $sample.Threads, $sample.Handles, $sample.GpuLocalMB, $sample.Instances))
            $stage = 'append-csv'
            [IO.File]::AppendAllText($OutFile, $line + [Environment]::NewLine)
            $rows.Add($sample)
            $gpuText = if ($sample.Gpu.State -eq 'gpu-counter-ready') { "$($sample.GpuLocalMB) MiB" } else { 'n/a' }
            Write-Host ("[{0}] pid={1} private={2} MiB ws={3} MiB threads={4} handles={5} gpu_local={6}" -f `
                $sample.Time, $sample.Pid, $sample.PrivateMB, $sample.WorkingMB, $sample.Threads, $sample.Handles, $gpuText)
        }

        $remaining = ($duration - $clock.Elapsed).TotalMilliseconds
        if ($remaining -gt 0) { Start-Sleep -Milliseconds ([int][Math]::Min([int]::MaxValue, [Math]::Min(1000.0 * $IntervalSeconds, [Math]::Ceiling($remaining)))) }
    }
} catch {
    Write-WatchDiagnostic $stage "csv=$OutFile samples_saved=$($rows.Count)" $_ -Warning
    throw
} finally {
    Write-WatchDiagnostic 'sampling-ended' "samples_saved=$($rows.Count) process_missing=$missing process_read_failed=$failedSamples gpu_unavailable=$unavailableGpu csv=$OutFile" $null
}

if ($rows.Count -eq 0) { exit 1 }

foreach ($group in ($rows | Group-Object Segment)) {
    Write-Host "--- PID $($group.Group[0].Pid), segment $($group.Name), samples $($group.Count) ---"
    Show-Slope -Rows $group.Group -Field 'PrivateMB' -Unit ' MiB'
    Show-Slope -Rows $group.Group -Field 'WorkingMB' -Unit ' MiB'
    Show-Slope -Rows $group.Group -Field 'Threads' -Unit ''
    Show-Slope -Rows $group.Group -Field 'Handles' -Unit ''
    Show-Slope -Rows $group.Group -Field 'GpuLocalMB' -Unit ' MiB'
}
Write-Host "CSV: $OutFile"
