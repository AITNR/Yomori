<#
.SYNOPSIS
  Capture normalized per-process CPU and optional WPR CPU stacks for an active embedded session.
.DESCRIPTION
  Does not start/stop Yomori, reconnect a channel, change quality, or change server policy.
  Run against the controller while the same moving scene remains visible.
.EXAMPLE
  ./winui3/tools/profile_rdp_cpu.ps1 -DurationSeconds 30
.EXAMPLE
  # From an already elevated PowerShell; never prompts for elevation itself:
  ./winui3/tools/profile_rdp_cpu.ps1 -TargetProcessId 1234 -RecordStacks
#>
[CmdletBinding()]
param(
    [int]$TargetProcessId = 0,
    [ValidateRange(5, 120)][int]$DurationSeconds = 30,
    [ValidateRange(1, 5)][int]$IntervalSeconds = 1,
    [string]$OutputDirectory = '',
    [switch]$RecordStacks
)
$ErrorActionPreference = 'Stop'
$runId = [Guid]::NewGuid().ToString('N').Substring(0, 12)
$issues = New-Object System.Collections.Generic.List[object]
$rows = New-Object System.Collections.Generic.List[object]
$metadata = [ordered]@{
    capture_id = $runId
    target_process_id = $TargetProcessId
    started = [DateTimeOffset]::Now.ToString('o')
    logical_processors = $null
    counter_process_start = $null
    cpu_percent_definition = '100 * delta(process CPU 100ns) / delta(wall 100ns) / logical processors'
    requested_seconds = $DurationSeconds
    interval_seconds = $IntervalSeconds
    stacks_requested = [bool]$RecordStacks
    stacks_saved = $false
    process_path = $null
    modules = @()
    samples = 0
    samples_saved = 0
    samples_skipped = 0
    csv_path = $null
}

function Write-CpuIssue([string]$Stage, [string]$Detail, [System.Management.Automation.ErrorRecord]$Failure) {
    $entry = [ordered]@{ time = [DateTimeOffset]::Now.ToString('o'); stage = $Stage; detail = $Detail; hresult = $null }
    if ($Failure) {
        $cause = $Failure.Exception.GetBaseException()
        $entry.detail = $cause.Message -replace '[\r\n]+', ' '
        $entry.hresult = '0x{0:X8}' -f $cause.HResult
        $entry.error_id = $Failure.FullyQualifiedErrorId
        if ($cause -is [System.ComponentModel.Win32Exception]) { $entry.native_error = $cause.NativeErrorCode }
    }
    $issues.Add($entry)
    Write-Warning ('[{0}] PID {1} [{2}] {3} {4}' -f $runId, $TargetProcessId, $Stage, $entry.detail, $entry.hresult)
}

function Get-RawCpu {
    $items = @(Get-CimInstance Win32_PerfRawData_PerfProc_Process -Filter "IDProcess=$TargetProcessId" -OperationTimeoutSec 5 -ErrorAction Stop)
    if ($items.Count -eq 0) {
        $process = Get-Process -Id $TargetProcessId -ErrorAction Stop
        throw "CPU counters are unavailable for PID $TargetProcessId ($($process.ProcessName))."
    }
    if ($items.Count -ne 1) { throw "Expected one CPU counter instance for PID $TargetProcessId, found $($items.Count)." }
    if (-not $items[0].ElapsedTime -or -not $items[0].Timestamp_Sys100NS -or $null -eq $items[0].PercentProcessorTime) {
        throw "The CPU counter instance for PID $TargetProcessId is missing the process start stamp or a timing counter."
    }
    return $items[0]
}

function Invoke-CpuWpr([string[]]$Arguments) {
    $command = Get-Command wpr.exe -CommandType Application -ErrorAction Stop
    $text = New-Object System.Text.StringBuilder
    $ErrorActionPreference = 'Continue'
    & $command.Source @Arguments 2>&1 | ForEach-Object {
        if ($text.Length -lt 2048) {
            $line = [string]$_ -replace '[\r\n]+', ' '
            [void]$text.AppendLine($line.Substring(0, [Math]::Min($line.Length, 2048 - $text.Length)))
        }
    }
    [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = $text.ToString().Trim() }
}

$wprInstance = "YomoriCpu-$runId"
$ownRecording = $false
$stage = 'output-directory'
$metadataPath = $null
$primaryFailure = $null
try {
    if (-not $OutputDirectory) {
        $OutputDirectory = Join-Path $PSScriptRoot ('../tests/build/cpu-profile/' + (Get-Date -Format 'yyyyMMdd-HHmmss') + "-$runId")
    }
    $OutputDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
    [void][IO.Directory]::CreateDirectory($OutputDirectory)
    $metadataPath = Join-Path $OutputDirectory 'metadata.json'
    $csv = Join-Path $OutputDirectory 'cpu.csv'
    $etl = Join-Path $OutputDirectory 'cpu-stacks.etl'

    $stage = 'select-process'
    if (-not $TargetProcessId) {
        $candidate = Get-Process Yomori -ErrorAction Stop | Sort-Object WorkingSet64 -Descending | Select-Object -First 1
        $TargetProcessId = $candidate.Id
        $metadata.target_process_id = $TargetProcessId
    }
    $target = Get-Process -Id $TargetProcessId -ErrorAction Stop
    if ($target.ProcessName -ne 'Yomori') { throw "PID $TargetProcessId is not Yomori." }

    try { $metadata.process_path = $target.MainModule.FileName } catch { Write-CpuIssue 'read-process-path' '' $_ }
    try {
        $metadata.modules = @($target.Modules | Where-Object {
            $_.ModuleName -in @('ycn_rdp.dll', 'freerdp3.dll', 'freerdp-client3.dll', 'avcodec-63.dll')
        } | ForEach-Object { [ordered]@{ name = $_.ModuleName; path = $_.FileName } })
    } catch { Write-CpuIssue 'read-process-modules' '' $_ }

    $logicalCpus = 0
    try { $logicalCpus = [int](Get-CimInstance Win32_ComputerSystem -OperationTimeoutSec 5 -ErrorAction Stop).NumberOfLogicalProcessors }
    catch { Write-CpuIssue 'read-logical-cpu-count' '' $_ }
    if ($logicalCpus -le 0) {
        $logicalCpus = [Environment]::ProcessorCount
        Write-CpuIssue 'logical-cpu-count-fallback' "Using Environment.ProcessorCount ($logicalCpus)." $null
    }
    $metadata.logical_processors = $logicalCpus
    $stage = 'read-counter-baseline'
    $previous = Get-RawCpu
    $processStart = $previous.ElapsedTime
    $metadata.counter_process_start = $processStart

    if ($RecordStacks) {
        $stage = 'wpr-elevation'
        $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
        try {
            $principal = New-Object Security.Principal.WindowsPrincipal($identity)
            if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
                throw '-RecordStacks requires an already elevated shell. CPU-only capture works without elevation.'
            }
        } finally { $identity.Dispose() }
        if (Test-Path -LiteralPath $etl) {
            $etl = Join-Path $OutputDirectory "cpu-stacks-$runId.etl"
        }
        $metadata.wpr_instance = $wprInstance
        $metadata.wpr_etl_path = $etl
        $stage = 'wpr-start'
        $result = Invoke-CpuWpr @('-start', 'CPU', '-filemode', '-instancename', $wprInstance)
        $metadata.wpr_start_exit_code = $result.ExitCode
        $metadata.wpr_start_output = $result.Output
        if ($result.ExitCode -ne 0) { throw "WPR CPU start failed (exit $($result.ExitCode)). $($result.Output)" }
        $ownRecording = $true
        $stage = 'read-counter-baseline-after-wpr'
        $previous = Get-RawCpu
        if ($previous.ElapsedTime -ne $processStart) { throw "PID $TargetProcessId changed identity before CPU sampling began." }
    }

    $clock = [Diagnostics.Stopwatch]::StartNew()
    while ($clock.Elapsed.TotalSeconds -lt $DurationSeconds) {
        $stage = 'read-cpu-sample'
        $remainingMs = [int][Math]::Ceiling(1000 * $DurationSeconds - $clock.Elapsed.TotalMilliseconds)
        if ($remainingMs -le 0) { break }
        Start-Sleep -Milliseconds ([Math]::Min(1000 * $IntervalSeconds, $remainingMs))
        $current = Get-RawCpu
        if ($current.ElapsedTime -ne $processStart) {
            $stage = 'target-process-changed'
            throw "PID $TargetProcessId changed identity during capture. Earlier CPU samples were preserved."
        }
        $wall = [double]([decimal]$current.Timestamp_Sys100NS - [decimal]$previous.Timestamp_Sys100NS)
        $cpu = [double]([decimal]$current.PercentProcessorTime - [decimal]$previous.PercentProcessorTime)
        $previous = $current
        if ($wall -le 0 -or $cpu -lt 0) {
            $metadata.samples_skipped++
            Write-CpuIssue 'invalid-counter-delta' "Skipped interval (wall_100ns=$wall, cpu_100ns=$cpu)." $null
            continue
        }

        $sample = [pscustomobject]@{
            time = [DateTimeOffset]::Now.ToString('o')
            elapsed_seconds = [math]::Round($clock.Elapsed.TotalSeconds, 3)
            process_id = $TargetProcessId
            cpu_percent = [math]::Round(100 * $cpu / $wall / $logicalCpus, 3)
            cpu_core_equivalents = [math]::Round($cpu / $wall, 3)
            private_bytes = $current.PrivateBytes
            working_set = $current.WorkingSet
            thread_count = $current.ThreadCount
        }
        $rows.Add($sample)
        $stage = 'write-cpu-sample'
        $sample | Export-Csv -LiteralPath $csv -Append:($metadata.samples_saved -gt 0) -NoTypeInformation -Encoding UTF8
        $metadata.samples_saved++
        $metadata.csv_path = $csv
    }
    if ($rows.Count -eq 0) {
        $stage = 'no-cpu-samples'
        throw 'No valid CPU intervals were collected.'
    }
} catch {
    $primaryFailure = $_
    Write-CpuIssue $stage '' $_
} finally {
    if ($ownRecording) {
        try {
            $result = Invoke-CpuWpr @('-stop', $etl, '-instancename', $wprInstance)
            $metadata.wpr_stop_exit_code = $result.ExitCode
            $metadata.wpr_stop_output = $result.Output
            if ($result.ExitCode -ne 0) { throw "WPR CPU stop failed (exit $($result.ExitCode), instance $wprInstance). $($result.Output)" }
            if (-not [IO.File]::Exists($etl) -or [IO.FileInfo]::new($etl).Length -eq 0) {
                throw "WPR acknowledged stop for $wprInstance without producing a readable trace."
            }
            $metadata.stacks_saved = $true
        } catch {
            Write-CpuIssue 'wpr-stop' '' $_
            if ($null -eq $primaryFailure) { $primaryFailure = $_ }
        }
    }
    $metadata.samples = $rows.Count
    if ($rows.Count) {
        if ($metadata.samples_saved -ne $rows.Count) {
            try {
                $fallbackCsv = Join-Path ([IO.Path]::GetTempPath()) "YomoriCpu-$runId.csv"
                $rows | Export-Csv -LiteralPath $fallbackCsv -NoTypeInformation -Encoding UTF8
                $metadata.csv_path = $fallbackCsv
                $metadata.samples_saved = $rows.Count
                Write-CpuIssue 'csv-fallback' "Saved collected samples to $fallbackCsv." $null
            } catch { Write-CpuIssue 'csv-fallback-failed' '' $_ }
        }
        $metadata.average_cpu_percent = [math]::Round(($rows | Measure-Object cpu_percent -Average).Average, 3)
        $metadata.maximum_cpu_percent = ($rows | Measure-Object cpu_percent -Maximum).Maximum
    }
    $metadata.finished = [DateTimeOffset]::Now.ToString('o')
    $metadata.status = if ($primaryFailure) { 'failed' } else { 'completed' }
    $metadata.issues = $issues.ToArray()
    if ($metadataPath) {
        try { $metadata | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $metadataPath -Encoding UTF8 }
        catch {
            Write-CpuIssue 'write-metadata' '' $_
            if ($null -eq $primaryFailure) { $primaryFailure = $_ }
            $metadata.status = 'failed'
            $metadata.issues = $issues.ToArray()
            try {
                $altMetadata = Join-Path ([IO.Path]::GetTempPath()) "YomoriCpu-$runId.metadata.json"
                $metadata | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $altMetadata -Encoding UTF8
                Write-CpuIssue 'metadata-fallback' "Saved metadata to $altMetadata." $null
            } catch { Write-CpuIssue 'metadata-fallback-failed' '' $_ }
        }
    }
}
if ($metadata.csv_path) { Write-Output "CPU capture: $($metadata.csv_path) ($($metadata.samples_saved) samples)" }
if ($metadata.samples) { Write-Output "Average normalized CPU: $($metadata.average_cpu_percent)%" }
if ($metadata.stacks_saved) { Write-Output "CPU stack trace: $etl" }
if ($primaryFailure) { throw $primaryFailure }
