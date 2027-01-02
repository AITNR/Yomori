param([Parameter(Mandatory)][int]$CapturePid)
# The filter is strictly per fixture PID. Never record other processes or adapter names.
$ErrorActionPreference = 'Stop'
$worker = Get-Process -Id $CapturePid
$byPid = "Name LIKE 'pid_" + $CapturePid + "_%'"
$prefix = "pid_" + $CapturePid + '_*'
while (-not $worker.HasExited) {
    $memory = @(Get-CimInstance -ClassName Win32_PerfFormattedData_GPUPerformanceCounters_GPUProcessMemory -Filter $byPid |
        Where-Object { $_.Name -like $prefix })
    $engine = @(Get-CimInstance -ClassName Win32_PerfRawData_GPUPerformanceCounters_GPUEngine -Filter $byPid |
        Where-Object { $_.Name -like $prefix -and $_.Name -like '*engtype_VideoEncode*' })
    if ($worker.HasExited) { break }
    $worker.Refresh()
    [ordered]@{
        ms = [Diagnostics.Stopwatch]::GetTimestamp() * 1000.0 / [Diagnostics.Stopwatch]::Frequency
        privateBytes = $worker.PrivateMemorySize64
        workingSetBytes = $worker.WorkingSet64
        cpuMs = $worker.TotalProcessorTime.TotalMilliseconds
        gpuInstances = $memory.Count
        dedicatedBytes = ($memory | Measure-Object -Property DedicatedUsage -Sum).Sum
        sharedBytes = ($memory | Measure-Object -Property SharedUsage -Sum).Sum
        encodeEngines = $engine.Count
        videoEncodeRunning100ns = ($engine | Measure-Object -Property RunningTime -Sum).Sum
        engineClock100ns = ($engine | Select-Object -First 1 -ExpandProperty Timestamp_Sys100NS)
    } | ConvertTo-Json -Compress
    Start-Sleep -Milliseconds 500
}
Start-Sleep -Milliseconds 1500
$remaining = @(Get-CimInstance -ClassName Win32_PerfFormattedData_GPUPerformanceCounters_GPUProcessMemory -Filter $byPid |
    Where-Object { $_.Name -like $prefix })
@{ exitGpuInstances = $remaining.Count } | ConvertTo-Json -Compress
