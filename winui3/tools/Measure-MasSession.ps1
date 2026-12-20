<#
.SYNOPSIS
  只读采集 MAS 会话相关进程的内存、会话归属与结束后残留，支持单至四路对照。

.DESCRIPTION
  仅读取进程元数据（PID、父 PID、会话 ID、用户 SID、镜像名、可执行文件路径用于分类）、
  Windows 进程性能计数器以及测量时间。不会读取命令行、环境变量、令牌、MAS 配置、
  日志正文或任何凭据，也不会启动、停止、连接或注销任何进程与设备。

  原始用户 SID 只在内存中用于归属与一致性核对，输出仅保留本次测量内的匿名分组
  （sid-1、sid-2... 或 sid-unknown），不会写入原始 SID、账号名、主机名或绝对路径。

  按 PID 记录角色：Controller（主控 Yomori）、Backend（独立 MAS 后端）、Agent、Worker、
  Script、Game、Unclassified。记录专用工作集、专用提交、峰值（总工作集峰值与提交峰值）、
  进程创建时间相对测量起点的偏移。load/cancel/exception 场景在观察到 Worker 全部退出
  （或等待超时）后，继续采样 -ResidualSeconds（默认 60 秒）的残留窗口。

  跨机验收时分别在主控机和各目标机运行本脚本：主控机使用 -HostRole controller，
  目标机使用 -HostRole target，并共享 -RunGroup 与各自的 -HostLabel，随后用
  -AuditPaths 合并核对。主控机在任务场景按 -DurationSeconds 固定窗口采样，避免把
  远端 Worker 误判为缺失；跨机总路数以主控摘要的 -RouteCount 为准，各目标摘要的
  -RouteCount 为分配到该目标机的本地路数。

  使用 -SelfTest 可在不访问本机进程的情况下，用内部合成数据验证分类、聚合、残留判定、
  单至四路对照和隐私字段。真实设备上的任务执行、取消与异常场景需按
  docs/mas-plugin-validation.md 由人工操作并记录。

.EXAMPLE
  # 语法与合成数据自检（不读取真实进程）
  powershell -NoProfile -ExecutionPolicy Bypass -File winui3\tools\Measure-MasSession.ps1 -SelfTest

.EXAMPLE
  # 单路负载测量：先启动脚本，再在 Yomori 派发 1 路 MAS 任务；任务结束后自动采样 60 秒残留
  powershell -NoProfile -ExecutionPolicy Bypass -File winui3\tools\Measure-MasSession.ps1 `
      -Scenario load -RouteCount 1 -TaskTimeoutSeconds 900 -OutputDirectory winui3\tests\build\mas-measure\load1

.EXAMPLE
  # 对照单路、双路、四路结果
  powershell -NoProfile -ExecutionPolicy Bypass -File winui3\tools\Measure-MasSession.ps1 `
      -ComparePaths run-load1\summary.json,run-load2\summary.json,run-load4\summary.json

.EXAMPLE
  # 合并核对主控机与目标机的跨机摘要
  powershell -NoProfile -ExecutionPolicy Bypass -File winui3\tools\Measure-MasSession.ps1 `
      -AuditPaths run-controller\summary.json,run-target-a\summary.json,run-target-b\summary.json `
      -OutputDirectory winui3\tests\build\mas-measure\cross-machine
#>
[CmdletBinding()]
param(
    [ValidateSet('disabled', 'idle', 'load', 'cancel', 'exception')]
    [string]$Scenario = 'load',
    [ValidateRange(0, 4)]
    [int]$RouteCount = 1,
    [ValidateRange(1, 3600)]
    [int]$DurationSeconds = 60,
    [ValidateRange(1, 3600)]
    [int]$TaskTimeoutSeconds = 900,
    [ValidateRange(1, 60)]
    [int]$IntervalSeconds = 1,
    [ValidateRange(0, 3600)]
    [int]$ResidualSeconds = 60,
    [string]$OutputDirectory = '',
    [string]$ControllerProcessName = 'Yomori',
    [string[]]$AgentProcessNames = @('Yomori.Agent', 'yomori-agent'),
    [string[]]$ScriptProcessNames = @('BetterGI'),
    [string[]]$GameProcessNames = @('YuanShen', 'GenshinImpact'),
    [int]$ControllerSessionId = 0,
    [bool]$ClassifyWorkerDescendantsAsScript = $true,
    [ValidateSet('standalone', 'controller', 'target')]
    [string]$HostRole = 'standalone',
    [string]$HostLabel = '',
    [string]$RunGroup = '',
    [switch]$SelfTest,
    [string[]]$ComparePaths = @(),
    [string[]]$AuditPaths = @()
)

$ErrorActionPreference = 'Stop'
$script:Schema = 'yomori.mas.measure.v2'
$script:EvidenceSchema = 'yomori.mas.evidence.v1'
$script:CrossMachineSchema = 'yomori.mas.cross-machine-audit.v1'
$script:AllRoles = @('Controller', 'Backend', 'Agent', 'Worker', 'Script', 'Game', 'Unclassified')
$script:InterestingRoles = @('Controller', 'Backend', 'Agent', 'Worker', 'Script', 'Game', 'Unclassified')
$script:TargetRouteRoles = @('Agent', 'Worker', 'Script', 'Game', 'Unclassified')
$script:TaskScenarios = @('load', 'cancel', 'exception')
$script:CsvColumns = @(
    'timestamp_utc', 'elapsed_seconds', 'phase', 'scenario', 'route_count',
    'pid', 'identity', 'role', 'role_reason', 'image_name',
    'session_id', 'owner_sid_group', 'parent_pid', 'agent_pid', 'worker_root_pid', 'route_key',
    'created_utc', 'startup_creation_offset_seconds', 'first_seen_lag_seconds',
    'private_working_set_bytes', 'working_set_bytes', 'commit_bytes',
    'peak_working_set_bytes', 'peak_commit_bytes',
    'thread_count', 'handle_count', 'metric_source', 'metric_error'
)

function Convert-UtcTicksToIso {
    param([long]$Ticks)
    if ($Ticks -le 0) { return $null }
    return ([DateTimeOffset]::new($Ticks, [TimeSpan]::Zero)).ToString('o')
}

function Convert-UtcTicksToOffset {
    param([long]$Ticks)
    if ($Ticks -le 0) { return $null }
    return [DateTimeOffset]::new($Ticks, [TimeSpan]::Zero)
}

function Convert-CimDateToUtcTicks {
    param($Value)
    if ($null -eq $Value) { return [long]0 }
    if ($Value -is [DateTimeOffset]) { return [long]$Value.UtcTicks }
    if ($Value -is [DateTime]) {
        if ($Value.Kind -eq [DateTimeKind]::Utc) { return [long]$Value.Ticks }
        return [long]$Value.ToUniversalTime().Ticks
    }
    $parsed = [DateTimeOffset]::MinValue
    if ([DateTimeOffset]::TryParse([string]$Value, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::RoundtripKind, [ref]$parsed)) {
        return [long]$parsed.UtcTicks
    }
    return [long]0
}

function Convert-NullableInt64 {
    param($Value)
    if ($null -eq $Value -or '' -eq $Value) { return $null }
    try { return [long]$Value } catch { return $null }
}

function Convert-NullableInt32 {
    param($Value)
    if ($null -eq $Value -or '' -eq $Value) { return $null }
    try { return [int]$Value } catch { return $null }
}

function Get-MasFileSha256 {
    param([string]$Path)
    if ([string]::IsNullOrWhiteSpace($Path) -or -not [IO.File]::Exists($Path)) { return $null }
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $bytes = [IO.File]::ReadAllBytes($Path)
        return ([BitConverter]::ToString($sha.ComputeHash($bytes)) -replace '-', '').ToLowerInvariant()
    }
    finally {
        $sha.Dispose()
    }
}

function Get-MasScriptSha256 {
    if ([string]::IsNullOrWhiteSpace($PSCommandPath) -or -not [IO.File]::Exists($PSCommandPath)) { return $null }
    return Get-MasFileSha256 -Path $PSCommandPath
}

function Get-MasMember {
    param($Object, [string]$Name)
    if ($null -eq $Object) { return $null }
    if ($Object -is [System.Collections.IDictionary]) {
        if ($Object.Contains($Name)) { return $Object[$Name] }
        return $null
    }
    $property = $Object.PSObject.Properties[$Name]
    if ($property) { return $property.Value }
    return $null
}

function ConvertTo-MasArray {
    param($Value)
    if ($null -eq $Value) { return ,@() }
    if ($Value -is [string]) { return ,@($Value) }
    if ($Value -is [System.Collections.IDictionary]) { return ,@($Value) }
    if ($Value -is [System.Collections.IEnumerable]) {
        $buffer = New-Object System.Collections.Generic.List[object]
        foreach ($element in $Value) { $buffer.Add($element) }
        return ,$buffer.ToArray()
    }
    return ,@($Value)
}

function Add-MasIssue {
    param($State, [string]$Stage, [string]$Detail, $Failure = $null, [string]$Severity = 'warning')
    $text = [string]$Detail
    $entry = [ordered]@{
        time_utc = [DateTimeOffset]::UtcNow.ToString('o')
        stage = $Stage
        severity = $Severity
        detail = $text
    }
    if ($Failure) {
        $cause = $Failure.Exception.GetBaseException()
        $entry['detail'] = ($text + ' ' + ($cause.Message -replace '[\r\n]+', ' ')).Trim()
        $entry['hresult'] = ('0x{0:X8}' -f $cause.HResult)
        $entry['error_id'] = $Failure.FullyQualifiedErrorId
    }
    if ($State) { $State.Issues.Add($entry) }
    $suffix = if ($entry.Contains('hresult')) { ' ' + $entry['hresult'] } else { '' }
    Write-Warning ('[mas-measure] [{0}] {1}{2}' -f $Stage, $entry['detail'], $suffix)
    return $entry
}

function Assert-MasParameters {
    param(
        [string]$Scenario,
        [int]$RouteCount,
        [int]$DurationSeconds,
        [int]$IntervalSeconds,
        [int]$TaskTimeoutSeconds,
        [int]$ResidualSeconds
    )
    if ($Scenario -notin @('disabled', 'idle', 'load', 'cancel', 'exception')) {
        throw "不支持的测量场景：$Scenario"
    }
    if ($DurationSeconds -lt 1) { throw 'DurationSeconds 必须大于等于 1' }
    if ($IntervalSeconds -lt 1 -or $IntervalSeconds -gt 60) { throw 'IntervalSeconds 必须在 1..60 之间' }
    if ($TaskTimeoutSeconds -lt 1) { throw 'TaskTimeoutSeconds 必须大于等于 1' }
    if ($ResidualSeconds -lt 0) { throw 'ResidualSeconds 必须大于等于 0' }
    if ($RouteCount -lt 0 -or $RouteCount -gt 4) { throw 'RouteCount 必须在 0..4 之间' }
    if ($Scenario -in @('disabled', 'idle')) {
        if ($RouteCount -ne 0) { throw "场景 $Scenario 应使用 RouteCount=0" }
    } else {
        if ($RouteCount -lt 1 -or $RouteCount -gt 4) {
            throw "场景 $Scenario 应使用 RouteCount=1..4"
        }
    }
}

function New-MasOptions {
    param(
        [string]$Scenario = 'load',
        [int]$RouteCount = 1,
        [string]$ControllerProcessName = 'Yomori',
        [string[]]$AgentProcessNames = @('Yomori.Agent', 'yomori-agent'),
        [string[]]$ScriptProcessNames = @('BetterGI'),
        [string[]]$GameProcessNames = @('YuanShen', 'GenshinImpact'),
        [int]$ControllerSessionId = 1,
        [int]$DurationSeconds = 60,
        [int]$IntervalSeconds = 1,
        [int]$TaskTimeoutSeconds = 900,
        [int]$ResidualSeconds = 60,
        [bool]$ClassifyWorkerDescendantsAsScript = $true,
        [string]$HostRole = 'standalone',
        [string]$HostLabel = '',
        [string]$RunGroup = ''
    )
    $effectiveLabel = if ([string]::IsNullOrWhiteSpace($HostLabel)) { $HostRole } else { $HostLabel.Trim() }
    return @{
        Scenario = $Scenario
        RouteCount = $RouteCount
        ControllerNames = @($ControllerProcessName)
        AgentNames = @($AgentProcessNames)
        ScriptNames = @($ScriptProcessNames)
        GameNames = @($GameProcessNames)
        ControllerSessionId = $ControllerSessionId
        RuntimePathPattern = '(?i)\\yomori\.components\\mas\\mas-runtime\\'
        BackendPathPattern = '(?i)\\auto-mas\\'
        AgentPathPattern = '(?i)\\yomori\\(agent|agent_b)\\'
        ClassifyWorkerDescendantsAsScript = [bool]$ClassifyWorkerDescendantsAsScript
        DurationSeconds = $DurationSeconds
        IntervalSeconds = $IntervalSeconds
        TaskTimeoutSeconds = $TaskTimeoutSeconds
        ResidualSeconds = $ResidualSeconds
        HostRole = $HostRole
        HostLabel = $effectiveLabel
        RunGroup = $RunGroup
    }
}

function ConvertTo-MasProcessLeaf {
    param([string]$Name)
    $file = [IO.Path]::GetFileName([string]$Name)
    if ($file -match '(?i)\.(exe|com|bat|cmd)$') { return [IO.Path]::GetFileNameWithoutExtension($file) }
    return $file
}

function Test-MasNameInList {
    param([string]$Leaf, [string[]]$Names)
    foreach ($name in @($Names)) {
        if ([string]::IsNullOrWhiteSpace($name)) { continue }
        if ($Leaf -ieq (ConvertTo-MasProcessLeaf $name)) { return $true }
    }
    return $false
}

function Get-MasAncestorList {
    param($ByPid, [int]$ProcessId)
    $result = New-Object System.Collections.Generic.List[object]
    $visited = @{}
    $currentPid = [int]$ProcessId
    $depth = 0
    while ($depth -lt 128) {
        $depth++
        if (-not $ByPid.ContainsKey($currentPid)) { break }
        $current = $ByPid[$currentPid]
        $parentPid = [int]$current['parent_pid']
        if ($parentPid -le 0 -or $parentPid -eq $currentPid) { break }
        if ($visited.ContainsKey($parentPid)) { break }
        $visited[$parentPid] = $true
        if (-not $ByPid.ContainsKey($parentPid)) { break }
        $parent = $ByPid[$parentPid]
        $result.Add($parent)
        $currentPid = $parentPid
    }
    return ,(ConvertTo-MasArray $result)
}

function Resolve-MasProcessRoles {
    param($Processes, $Options)
    $list = New-Object System.Collections.Generic.List[object]
    $byPid = @{}
    foreach ($item in (ConvertTo-MasArray $Processes)) {
        if ($null -eq $item) { continue }
        $pidValue = [int](Get-MasMember $item 'pid')
        $createdTicks = [long](Get-MasMember $item 'created_utc_ticks')
        if ($createdTicks -le 0) { $createdTicks = [long]0 }
        $createdIso = [string](Get-MasMember $item 'created_utc')
        if ([string]::IsNullOrWhiteSpace($createdIso)) { $createdIso = Convert-UtcTicksToIso $createdTicks }
        $ownerSid = Get-MasMember $item 'owner_sid'
        $process = [ordered]@{
            pid = $pidValue
            parent_pid = [int](Get-MasMember $item 'parent_pid')
            name = [string](Get-MasMember $item 'name')
            exe_path = [string](Get-MasMember $item 'exe_path')
            session_id = [int](Get-MasMember $item 'session_id')
            owner_sid = $ownerSid
            created_utc_ticks = $createdTicks
            created_utc = $createdIso
            role = 'Other'
            role_reason = 'other-image'
            identity = ('{0}|{1}' -f $pidValue, $createdTicks)
            session_owner_key = ''
            agent_pid = $null
            agent_session_id = $null
            agent_owner_sid = $null
            worker_root_pid = $null
            route_key = $null
        }
        $leaf = ConvertTo-MasProcessLeaf ([string]$process['name'])
        $path = $process['exe_path']
        $hasPath = -not [string]::IsNullOrWhiteSpace($path)
        $role = 'Other'
        $reason = 'other-image'
        if (Test-MasNameInList -Leaf $leaf -Names $Options['AgentNames']) {
            $role = 'Agent'; $reason = 'agent-image'
        }
        elseif (Test-MasNameInList -Leaf $leaf -Names $Options['ControllerNames']) {
            if ($hasPath -and [regex]::IsMatch($path, $Options['AgentPathPattern'])) {
                $role = 'Agent'; $reason = 'legacy-agent-path'
            }
            elseif ($hasPath) {
                $role = 'Controller'; $reason = 'controller-image'
            }
            elseif ([int]$Options['ControllerSessionId'] -gt 0 -and $process['session_id'] -eq [int]$Options['ControllerSessionId']) {
                $role = 'Controller'; $reason = 'controller-session'
            }
            else {
                $role = 'Unclassified'; $reason = 'controller-path-unavailable'
            }
        }
        elseif ($hasPath -and [regex]::IsMatch($path, $Options['RuntimePathPattern'])) {
            $role = 'Worker'; $reason = 'mas-runtime-path'
        }
        elseif ($hasPath -and [regex]::IsMatch($path, $Options['BackendPathPattern'])) {
            $role = 'Backend'; $reason = 'mas-backend-path'
        }
        elseif (Test-MasNameInList -Leaf $leaf -Names $Options['GameNames']) {
            $role = 'Game'; $reason = 'game-name'
        }
        elseif (Test-MasNameInList -Leaf $leaf -Names $Options['ScriptNames']) {
            $role = 'Script'; $reason = 'script-name'
        }
        elseif ($leaf -ieq 'python' -or $leaf -ieq 'pythonw') {
            if ($hasPath) { $role = 'Other'; $reason = 'other-python' }
            else { $role = 'Unclassified'; $reason = 'python-path-unavailable' }
        }
        $process['role'] = $role
        $process['role_reason'] = $reason
        $sidText = if ($null -eq $ownerSid -or [string]::IsNullOrWhiteSpace([string]$ownerSid)) { 'unknown' } else { [string]$ownerSid }
        $process['session_owner_key'] = ('session:{0}|sid:{1}' -f $process['session_id'], $sidText)
        $list.Add($process)
        if ($pidValue -gt 0 -and -not $byPid.ContainsKey($pidValue)) { $byPid[$pidValue] = $process }
    }

    if ($Options['ClassifyWorkerDescendantsAsScript']) {
        foreach ($process in $list) {
            if ($process['role'] -ne 'Other') { continue }
            $ancestors = Get-MasAncestorList -ByPid $byPid -ProcessId $process['pid']
            foreach ($ancestor in $ancestors) {
                if ($ancestor['role'] -eq 'Worker') {
                    $process['role'] = 'Script'
                    $process['role_reason'] = 'worker-descendant'
                    break
                }
            }
        }
    }

    foreach ($process in $list) {
        $role = $process['role']
        if ($role -in @('Controller', 'Backend', 'Other')) { continue }
        $ancestors = Get-MasAncestorList -ByPid $byPid -ProcessId $process['pid']
        $agent = $null
        if ($role -eq 'Agent') {
            $agent = $process
        }
        else {
            foreach ($candidate in $ancestors) {
                if ($candidate['role'] -eq 'Agent') { $agent = $candidate; break }
            }
        }
        if ($null -ne $agent) {
            $process['agent_pid'] = [int]$agent['pid']
            $process['agent_session_id'] = [int]$agent['session_id']
            $process['agent_owner_sid'] = $agent['owner_sid']
        }
        if ($role -eq 'Worker') {
            $rootWorker = $null
            foreach ($candidate in $ancestors) {
                if ($candidate['role'] -eq 'Worker') { $rootWorker = $candidate }
            }
            if ($null -eq $rootWorker) { $rootWorker = $process }
            $process['worker_root_pid'] = [int]$rootWorker['pid']
        }
        elseif ($role -in @('Script', 'Game', 'Unclassified')) {
            $rootWorker = $null
            foreach ($candidate in $ancestors) {
                if ($candidate['role'] -eq 'Worker') { $rootWorker = $candidate }
            }
            if ($null -ne $rootWorker) { $process['worker_root_pid'] = [int]$rootWorker['pid'] }
        }
        if ($role -in @('Agent', 'Worker', 'Script', 'Game', 'Unclassified')) {
            if ($null -ne $process['agent_pid'] -and [int]$process['agent_pid'] -gt 0) {
                $process['route_key'] = ('agent:{0}' -f $process['agent_pid'])
            }
            else {
                $process['route_key'] = ('session:{0}' -f $process['session_id'])
            }
        }
    }
    return ,(ConvertTo-MasArray $list)
}

function Add-LiveOwnerSid {
    param($Processes, $SidCache)
    foreach ($process in (ConvertTo-MasArray $Processes)) {
        if ($process['role'] -eq 'Other') { continue }
        if ($null -ne $process['owner_sid'] -and -not [string]::IsNullOrWhiteSpace([string]$process['owner_sid'])) { continue }
        $pidValue = [int]$process['pid']
        if ($pidValue -le 0) { continue }
        $key = [string]$process['identity']
        if ($SidCache.ContainsKey($key) -and -not [string]::IsNullOrWhiteSpace([string]$SidCache[$key])) {
            $process['owner_sid'] = $SidCache[$key]
        }
        else {
            $sid = $null
            try {
                $cim = @(Get-CimInstance -ClassName Win32_Process -Filter ('ProcessId={0}' -f $pidValue) -OperationTimeoutSec 5 -ErrorAction Stop)
                if ($cim.Count -eq 1) {
                    $cimTicks = Convert-CimDateToUtcTicks $cim[0].CreationDate
                    if ($cimTicks -eq [long]$process['created_utc_ticks']) {
                        $methodResult = Invoke-CimMethod -InputObject $cim[0] -MethodName GetOwnerSid -ErrorAction Stop
                        if ($null -ne $methodResult -and $methodResult.ReturnValue -eq 0 -and -not [string]::IsNullOrWhiteSpace([string]$methodResult.Sid)) {
                            $sid = [string]$methodResult.Sid
                        }
                    }
                }
            }
            catch {
                $sid = $null
            }
            if (-not [string]::IsNullOrWhiteSpace([string]$sid)) {
                $SidCache[$key] = [string]$sid
                $process['owner_sid'] = [string]$sid
            }
            else {
                $process['owner_sid'] = $null
            }
        }
        $sidText = if ($null -eq $process['owner_sid'] -or [string]::IsNullOrWhiteSpace([string]$process['owner_sid'])) { 'unknown' } else { [string]$process['owner_sid'] }
        $process['session_owner_key'] = ('session:{0}|sid:{1}' -f $process['session_id'], $sidText)
    }
}

function Get-MasSidGroup {
    param($State, $Sid)
    if ($null -eq $Sid -or [string]::IsNullOrWhiteSpace([string]$Sid)) { return 'sid-unknown' }
    $raw = [string]$Sid
    if ($State.SidGroups.ContainsKey($raw)) { return [string]$State.SidGroups[$raw] }
    $label = 'sid-{0}' -f ($State.SidGroups.Count + 1)
    $State.SidGroups[$raw] = $label
    return $label
}

function New-MasMeasurementState {
    param($Options, [DateTimeOffset]$RunStartedUtc)
    return @{
        Options = $Options
        RunStartedUtc = $RunStartedUtc
        Processes = @{}
        ProcessOrder = New-Object System.Collections.Generic.List[string]
        Rows = New-Object System.Collections.Generic.List[object]
        RoleSummary = @{}
        RouteStats = @{}
        Issues = New-Object System.Collections.Generic.List[object]
        ActiveWorkerIdentities = New-Object 'System.Collections.Generic.HashSet[string]'
        AllWorkerIdentities = New-Object 'System.Collections.Generic.HashSet[string]'
        ResidualWorkerIdentities = New-Object 'System.Collections.Generic.HashSet[string]'
        ResidualNewWorkerIdentities = New-Object 'System.Collections.Generic.HashSet[string]'
        ResidualUnclassifiedIdentities = New-Object 'System.Collections.Generic.HashSet[string]'
        ResidualScriptIdentities = New-Object 'System.Collections.Generic.HashSet[string]'
        ResidualGameIdentities = New-Object 'System.Collections.Generic.HashSet[string]'
        ResidualRoleCounts = @{}
        UnclassifiedIdentities = New-Object 'System.Collections.Generic.HashSet[string]'
        WorkerSessionMismatchIdentities = New-Object 'System.Collections.Generic.HashSet[string]'
        WorkerSidMismatchIdentities = New-Object 'System.Collections.Generic.HashSet[string]'
        WorkerSidUnknownIdentities = New-Object 'System.Collections.Generic.HashSet[string]'
        PidIdentitySeen = @{}
        SidGroups = @{}
        PidReuseEvents = 0
        SnapshotFailures = 0
        ResidualSnapshotFailures = 0
        ControllerBackendPeak = 0
        TargetBackendPeak = 0
        ActiveSampleCount = 0
        ResidualSampleCount = 0
        LastObservationElapsed = $null
        MaxSampleGapSeconds = 0.0
        ResidualMaxSampleGapSeconds = 0.0
        MaxSnapshotDurationSeconds = 0.0
        SawWorker = $false
        TaskEnded = $false
        TaskEndObservedUtc = $null
        TaskEndObservedElapsedSeconds = $null
        ResidualStartedUtc = $null
        ResidualFinishedUtc = $null
        ResidualReason = $null
        ResidualElapsedSeconds = 0.0
    }
}

function Add-MasObservation {
    param(
        $State,
        $Processes,
        $Perf,
        [DateTimeOffset]$TimestampUtc,
        [double]$ElapsedSeconds,
        [string]$Phase,
        [double]$ResidualElapsedSeconds = 0.0
    )
    if ($ResidualElapsedSeconds -gt [double]$State.ResidualElapsedSeconds) {
        $State.ResidualElapsedSeconds = [double]$ResidualElapsedSeconds
    }
    if ($null -ne $State.LastObservationElapsed) {
        $gap = $ElapsedSeconds - [double]$State.LastObservationElapsed
        if ($gap -gt [double]$State.MaxSampleGapSeconds) { $State.MaxSampleGapSeconds = $gap }
        if ($Phase -eq 'residual' -and $gap -gt [double]$State.ResidualMaxSampleGapSeconds) {
            $State.ResidualMaxSampleGapSeconds = $gap
        }
    }
    $State.LastObservationElapsed = $ElapsedSeconds
    if ($Phase -eq 'active') { $State.ActiveSampleCount++ } else { $State.ResidualSampleCount++ }
    $interesting = @((ConvertTo-MasArray $Processes) | Where-Object { $script:InterestingRoles -contains $_['role'] })
    $tickRole = @{}
    $tickRoute = @{}
    $tickControllerBackend = 0
    $tickTargetBackend = 0
    $controllerSession = [int]$State.Options['ControllerSessionId']
    $hostRoleForBackend = [string]$State.Options['HostRole']
    foreach ($process in $interesting) {
        $identity = [string]$process['identity']
        $pidValue = [int]$process['pid']
        $role = [string]$process['role']
        $isNew = -not $State.Processes.ContainsKey($identity)
        $sidGroup = Get-MasSidGroup -State $State -Sid $process['owner_sid']
        $sessionOwnerKey = ('session:{0}|sid:{1}' -f [int]$process['session_id'], $sidGroup)
        if ($role -eq 'Backend') {
            if ($hostRoleForBackend -eq 'target') { $tickTargetBackend++ }
            elseif ($hostRoleForBackend -eq 'controller') { $tickControllerBackend++ }
            elseif ($controllerSession -le 0 -or [int]$process['session_id'] -eq $controllerSession) { $tickControllerBackend++ }
            else { $tickTargetBackend++ }
        }
        if ($isNew) {
            $entry = [ordered]@{
                pid = $pidValue
                identity = $identity
                role = $role
                role_reason = [string]$process['role_reason']
                image_name = [string]$process['name']
                session_id = [int]$process['session_id']
                owner_sid_group = $sidGroup
                parent_pid = [int]$process['parent_pid']
                agent_pid = $process['agent_pid']
                worker_root_pid = $process['worker_root_pid']
                route_key = $process['route_key']
                session_owner_key = $sessionOwnerKey
                created_utc_ticks = [long]$process['created_utc_ticks']
                created_utc = [string]$process['created_utc']
                startup_creation_offset_seconds = $null
                first_seen_lag_seconds = $null
                first_seen_elapsed_seconds = [math]::Round($ElapsedSeconds, 3)
                last_seen_elapsed_seconds = [math]::Round($ElapsedSeconds, 3)
                first_seen_utc = $TimestampUtc.ToString('o')
                last_seen_utc = $TimestampUtc.ToString('o')
                first_private_working_set_bytes = $null
                max_private_working_set_bytes = $null
                last_private_working_set_bytes = $null
                first_working_set_bytes = $null
                last_working_set_bytes = $null
                max_commit_bytes = $null
                last_commit_bytes = $null
                max_peak_working_set_bytes = $null
                max_peak_commit_bytes = $null
                thread_count = $null
                handle_count = $null
                sample_count = 0
                metric_missing_samples = 0
                metric_source = $null
                last_metric_error = $null
            }
            if ($entry['created_utc_ticks'] -gt 0) {
                $created = Convert-UtcTicksToOffset $entry['created_utc_ticks']
                $entry['startup_creation_offset_seconds'] = [math]::Round(($created - $State.RunStartedUtc).TotalSeconds, 3)
                $entry['first_seen_lag_seconds'] = [math]::Round(($TimestampUtc - $created).TotalSeconds, 3)
                if ([string]::IsNullOrWhiteSpace($entry['created_utc'])) { $entry['created_utc'] = $created.ToString('o') }
            }
            else {
                Add-MasIssue -State $State -Stage 'creation-time-unavailable' -Detail ('pid={0} role={1}' -f $pidValue, $role) -Severity 'warning' | Out-Null
            }
            $State.Processes[$identity] = $entry
            $State.ProcessOrder.Add($identity)
            if ($State.PidIdentitySeen.ContainsKey($pidValue) -and $State.PidIdentitySeen[$pidValue] -ne $identity) {
                $State.PidReuseEvents++
                Add-MasIssue -State $State -Stage 'pid-reuse-observed' -Detail ('pid={0} previous={1} current={2}' -f $pidValue, $State.PidIdentitySeen[$pidValue], $identity) -Severity 'warning' | Out-Null
            }
            $State.PidIdentitySeen[$pidValue] = $identity
            if ($role -eq 'Unclassified') { [void]$State.UnclassifiedIdentities.Add($identity) }
        }
        $entry = $State.Processes[$identity]
        if ($entry['owner_sid_group'] -eq 'sid-unknown' -and $sidGroup -ne 'sid-unknown') {
            $entry['owner_sid_group'] = $sidGroup
            $entry['session_owner_key'] = $sessionOwnerKey
        }
        $entry['last_seen_elapsed_seconds'] = [math]::Round($ElapsedSeconds, 3)
        $entry['last_seen_utc'] = $TimestampUtc.ToString('o')

        if ($Phase -eq 'active') {
            if ($role -eq 'Worker') {
                [void]$State.ActiveWorkerIdentities.Add($identity)
                [void]$State.AllWorkerIdentities.Add($identity)
                $State.SawWorker = $true
            }
        }
        else {
            if (-not $State.ResidualRoleCounts.ContainsKey($role)) { $State.ResidualRoleCounts[$role] = 0 }
            $State.ResidualRoleCounts[$role] = [int]$State.ResidualRoleCounts[$role] + 1
            if ($role -eq 'Worker') {
                [void]$State.ResidualWorkerIdentities.Add($identity)
                if (-not $State.ActiveWorkerIdentities.Contains($identity)) {
                    [void]$State.ResidualNewWorkerIdentities.Add($identity)
                }
            }
            elseif ($role -eq 'Unclassified') { [void]$State.ResidualUnclassifiedIdentities.Add($identity) }
            elseif ($role -eq 'Script') { [void]$State.ResidualScriptIdentities.Add($identity) }
            elseif ($role -eq 'Game') { [void]$State.ResidualGameIdentities.Add($identity) }
        }

        if ($role -eq 'Worker' -and $isNew) {
            $agentPid = $entry['agent_pid']
            if ($null -ne $agentPid -and [int]$agentPid -gt 0) {
                $agent = $null
                foreach ($candidate in (ConvertTo-MasArray $Processes)) {
                    if ($candidate['role'] -eq 'Agent' -and [int]$candidate['pid'] -eq [int]$agentPid) { $agent = $candidate; break }
                }
                if ($null -ne $agent) {
                    if ([int]$entry['session_id'] -ne [int]$agent['session_id']) {
                        [void]$State.WorkerSessionMismatchIdentities.Add($identity)
                    }
                    $agentSid = [string]$agent['owner_sid']
                    $workerSid = [string]$process['owner_sid']
                    if ([string]::IsNullOrWhiteSpace($agentSid) -or [string]::IsNullOrWhiteSpace($workerSid)) {
                        [void]$State.WorkerSidUnknownIdentities.Add($identity)
                    }
                    elseif ($agentSid -ne $workerSid) {
                        [void]$State.WorkerSidMismatchIdentities.Add($identity)
                    }
                }
            }
        }

        $metric = $null
        if ($null -ne $Perf -and $Perf.ContainsKey($pidValue)) { $metric = $Perf[$pidValue] }
        if ($null -eq $metric) {
            $entry['metric_missing_samples'] = [int]$entry['metric_missing_samples'] + 1
            if ([string]::IsNullOrWhiteSpace([string]$entry['last_metric_error'])) {
                $entry['last_metric_error'] = 'metric-unavailable'
            }
        }
        else {
            $entry['sample_count'] = [int]$entry['sample_count'] + 1
            $source = [string]$metric['source']
            if (-not [string]::IsNullOrWhiteSpace($source)) { $entry['metric_source'] = $source }
            if ($null -ne $metric['error'] -and -not [string]::IsNullOrWhiteSpace([string]$metric['error'])) {
                $entry['last_metric_error'] = [string]$metric['error']
            }
            $privateWs = $metric['private_working_set_bytes']
            $workingSet = $metric['working_set_bytes']
            $commit = $metric['commit_bytes']
            $peakWs = $metric['peak_working_set_bytes']
            $peakCommit = $metric['peak_commit_bytes']
            if ($null -ne $privateWs) {
                $value = [long]$privateWs
                if ($null -eq $entry['first_private_working_set_bytes']) { $entry['first_private_working_set_bytes'] = $value }
                $entry['last_private_working_set_bytes'] = $value
                if ($null -eq $entry['max_private_working_set_bytes'] -or $value -gt [long]$entry['max_private_working_set_bytes']) {
                    $entry['max_private_working_set_bytes'] = $value
                }
            }
            if ($null -ne $workingSet) {
                $value = [long]$workingSet
                if ($null -eq $entry['first_working_set_bytes']) { $entry['first_working_set_bytes'] = $value }
                $entry['last_working_set_bytes'] = $value
            }
            if ($null -ne $commit) {
                $value = [long]$commit
                $entry['last_commit_bytes'] = $value
                if ($null -eq $entry['max_commit_bytes'] -or $value -gt [long]$entry['max_commit_bytes']) {
                    $entry['max_commit_bytes'] = $value
                }
            }
            if ($null -ne $peakWs) {
                $value = [long]$peakWs
                if ($null -eq $entry['max_peak_working_set_bytes'] -or $value -gt [long]$entry['max_peak_working_set_bytes']) {
                    $entry['max_peak_working_set_bytes'] = $value
                }
            }
            if ($null -ne $peakCommit) {
                $value = [long]$peakCommit
                if ($null -eq $entry['max_peak_commit_bytes'] -or $value -gt [long]$entry['max_peak_commit_bytes']) {
                    $entry['max_peak_commit_bytes'] = $value
                }
            }
            if ($null -ne $metric['thread_count']) { $entry['thread_count'] = [int]$metric['thread_count'] }
            if ($null -ne $metric['handle_count']) { $entry['handle_count'] = [int]$metric['handle_count'] }
        }

        $row = [ordered]@{
            timestamp_utc = $TimestampUtc.ToString('o')
            elapsed_seconds = [math]::Round($ElapsedSeconds, 3)
            phase = $Phase
            scenario = $State.Options['Scenario']
            route_count = $State.Options['RouteCount']
            pid = $pidValue
            identity = $identity
            role = $role
            role_reason = $entry['role_reason']
            image_name = $entry['image_name']
            session_id = $entry['session_id']
            owner_sid_group = $entry['owner_sid_group']
            parent_pid = $entry['parent_pid']
            agent_pid = $entry['agent_pid']
            worker_root_pid = $entry['worker_root_pid']
            route_key = $entry['route_key']
            created_utc = $entry['created_utc']
            startup_creation_offset_seconds = $entry['startup_creation_offset_seconds']
            first_seen_lag_seconds = $entry['first_seen_lag_seconds']
            private_working_set_bytes = if ($metric) { $metric['private_working_set_bytes'] } else { $null }
            working_set_bytes = if ($metric) { $metric['working_set_bytes'] } else { $null }
            commit_bytes = if ($metric) { $metric['commit_bytes'] } else { $null }
            peak_working_set_bytes = if ($metric) { $metric['peak_working_set_bytes'] } else { $null }
            peak_commit_bytes = if ($metric) { $metric['peak_commit_bytes'] } else { $null }
            thread_count = if ($metric) { $metric['thread_count'] } else { $null }
            handle_count = if ($metric) { $metric['handle_count'] } else { $null }
            metric_source = if ($metric) { $metric['source'] } else { $null }
            metric_error = if ($metric) { $metric['error'] } else { $entry['last_metric_error'] }
        }
        $State.Rows.Add($row)

        if (-not $tickRole.ContainsKey($role)) {
            $tickRole[$role] = @{ count = 0; pws_sum = [long]0; commit_sum = [long]0; pws_avail = 0; commit_avail = 0 }
        }
        $roleSum = $tickRole[$role]
        $roleSum['count'] = [int]$roleSum['count'] + 1
        if ($null -ne $metric) {
            if ($null -ne $metric['private_working_set_bytes']) {
                $roleSum['pws_sum'] = [long]$roleSum['pws_sum'] + [long]$metric['private_working_set_bytes']
                $roleSum['pws_avail'] = [int]$roleSum['pws_avail'] + 1
            }
            if ($null -ne $metric['commit_bytes']) {
                $roleSum['commit_sum'] = [long]$roleSum['commit_sum'] + [long]$metric['commit_bytes']
                $roleSum['commit_avail'] = [int]$roleSum['commit_avail'] + 1
            }
        }

        if (($script:TargetRouteRoles -contains $role) -and $entry['route_key']) {
            $routeKey = [string]$entry['route_key']
            if (-not $tickRoute.ContainsKey($routeKey)) {
                $tickRoute[$routeKey] = @{ count = 0; pws_sum = [long]0; commit_sum = [long]0; pws_avail = 0; commit_avail = 0 }
            }
            $routeSum = $tickRoute[$routeKey]
            $routeSum['count'] = [int]$routeSum['count'] + 1
            if ($null -ne $metric) {
                if ($null -ne $metric['private_working_set_bytes']) {
                    $routeSum['pws_sum'] = [long]$routeSum['pws_sum'] + [long]$metric['private_working_set_bytes']
                    $routeSum['pws_avail'] = [int]$routeSum['pws_avail'] + 1
                }
                if ($null -ne $metric['commit_bytes']) {
                    $routeSum['commit_sum'] = [long]$routeSum['commit_sum'] + [long]$metric['commit_bytes']
                    $routeSum['commit_avail'] = [int]$routeSum['commit_avail'] + 1
                }
            }
        }
    }

    if ($tickControllerBackend -gt [int]$State.ControllerBackendPeak) {
        $State.ControllerBackendPeak = $tickControllerBackend
    }
    if ($tickTargetBackend -gt [int]$State.TargetBackendPeak) {
        $State.TargetBackendPeak = $tickTargetBackend
    }

    foreach ($role in @($tickRole.Keys)) {
        if (-not $State.RoleSummary.ContainsKey($role)) {
            $State.RoleSummary[$role] = [ordered]@{
                role = $role
                process_identities = New-Object 'System.Collections.Generic.HashSet[string]'
                peak_concurrent_processes = 0
                peak_sum_private_working_set_bytes = $null
                peak_sum_private_working_set_available = $null
                peak_sum_commit_bytes = $null
                peak_sum_commit_available = $null
                earliest_creation_offset_seconds = $null
            }
        }
        $summary = $State.RoleSummary[$role]
        $roleSum = $tickRole[$role]
        if ([int]$roleSum['count'] -gt [int]$summary['peak_concurrent_processes']) {
            $summary['peak_concurrent_processes'] = [int]$roleSum['count']
        }
        if ([int]$roleSum['pws_avail'] -gt 0) {
            $value = [long]$roleSum['pws_sum']
            if ($null -eq $summary['peak_sum_private_working_set_bytes'] -or $value -gt [long]$summary['peak_sum_private_working_set_bytes']) {
                $summary['peak_sum_private_working_set_bytes'] = $value
                $summary['peak_sum_private_working_set_available'] = [int]$roleSum['pws_avail']
            }
        }
        if ([int]$roleSum['commit_avail'] -gt 0) {
            $value = [long]$roleSum['commit_sum']
            if ($null -eq $summary['peak_sum_commit_bytes'] -or $value -gt [long]$summary['peak_sum_commit_bytes']) {
                $summary['peak_sum_commit_bytes'] = $value
                $summary['peak_sum_commit_available'] = [int]$roleSum['commit_avail']
            }
        }
    }

    foreach ($process in $interesting) {
        $identity = [string]$process['identity']
        $role = [string]$process['role']
        if (-not $State.RoleSummary.ContainsKey($role)) {
            $State.RoleSummary[$role] = [ordered]@{
                role = $role
                process_identities = New-Object 'System.Collections.Generic.HashSet[string]'
                peak_concurrent_processes = 0
                peak_sum_private_working_set_bytes = $null
                peak_sum_private_working_set_available = $null
                peak_sum_commit_bytes = $null
                peak_sum_commit_available = $null
                earliest_creation_offset_seconds = $null
            }
        }
        $summary = $State.RoleSummary[$role]
        [void]$summary['process_identities'].Add($identity)
        $entry = $State.Processes[$identity]
        if ($null -ne $entry['startup_creation_offset_seconds']) {
            $offset = [double]$entry['startup_creation_offset_seconds']
            if ($null -eq $summary['earliest_creation_offset_seconds'] -or $offset -lt [double]$summary['earliest_creation_offset_seconds']) {
                $summary['earliest_creation_offset_seconds'] = $offset
            }
        }
    }

    foreach ($routeKey in @($tickRoute.Keys)) {
        if (-not $State.RouteStats.ContainsKey($routeKey)) {
            $State.RouteStats[$routeKey] = [ordered]@{
                route_key = $routeKey
                agent_pid = $null
                session_id = $null
                owner_sid_group = $null
                role_identities = @{}
                worker_root_pids = New-Object 'System.Collections.Generic.HashSet[int]'
                peak_concurrent_processes = 0
                peak_sum_private_working_set_bytes = $null
                peak_sum_commit_bytes = $null
                earliest_worker_creation_offset_seconds = $null
            }
        }
        $routeStat = $State.RouteStats[$routeKey]
        $routeSum = $tickRoute[$routeKey]
        if ([int]$routeSum['count'] -gt [int]$routeStat['peak_concurrent_processes']) {
            $routeStat['peak_concurrent_processes'] = [int]$routeSum['count']
        }
        if ([int]$routeSum['pws_avail'] -gt 0) {
            $value = [long]$routeSum['pws_sum']
            if ($null -eq $routeStat['peak_sum_private_working_set_bytes'] -or $value -gt [long]$routeStat['peak_sum_private_working_set_bytes']) {
                $routeStat['peak_sum_private_working_set_bytes'] = $value
            }
        }
        if ([int]$routeSum['commit_avail'] -gt 0) {
            $value = [long]$routeSum['commit_sum']
            if ($null -eq $routeStat['peak_sum_commit_bytes'] -or $value -gt [long]$routeStat['peak_sum_commit_bytes']) {
                $routeStat['peak_sum_commit_bytes'] = $value
            }
        }
    }

    foreach ($process in $interesting) {
        $role = [string]$process['role']
        if (-not ($script:TargetRouteRoles -contains $role)) { continue }
        $routeKey = [string]$process['route_key']
        if ([string]::IsNullOrWhiteSpace($routeKey) -or -not $State.RouteStats.ContainsKey($routeKey)) { continue }
        $routeStat = $State.RouteStats[$routeKey]
        $identity = [string]$process['identity']
        $entry = $State.Processes[$identity]
        if ($null -eq $routeStat['session_id']) {
            $routeStat['session_id'] = [int]$entry['session_id']
            $routeStat['owner_sid_group'] = $entry['owner_sid_group']
        }
        if ($role -eq 'Agent' -and $null -eq $routeStat['agent_pid']) {
            $routeStat['agent_pid'] = [int]$entry['pid']
        }
        if (-not $routeStat['role_identities'].ContainsKey($role)) {
            $routeStat['role_identities'][$role] = [ordered]@{
                count = 0
                identities = New-Object 'System.Collections.Generic.HashSet[string]'
            }
        }
        $roleBucket = $routeStat['role_identities'][$role]
        if ($roleBucket['identities'].Add($identity)) {
            $roleBucket['count'] = [int]$roleBucket['count'] + 1
        }
        if ($role -eq 'Worker') {
            if ($null -ne $entry['worker_root_pid']) {
                [void]$routeStat['worker_root_pids'].Add([int]$entry['worker_root_pid'])
            }
            if ($null -ne $entry['startup_creation_offset_seconds']) {
                $offset = [double]$entry['startup_creation_offset_seconds']
                if ($null -eq $routeStat['earliest_worker_creation_offset_seconds'] -or $offset -lt [double]$routeStat['earliest_worker_creation_offset_seconds']) {
                    $routeStat['earliest_worker_creation_offset_seconds'] = $offset
                }
            }
        }
    }
}

function Get-MasPhaseDecision {
    param(
        [string]$Scenario,
        [string]$Phase,
        [double]$ElapsedSeconds,
        [double]$TaskTimeoutSeconds,
        [double]$DurationSeconds,
        [double]$ResidualElapsedSeconds,
        [double]$ResidualSeconds,
        [bool]$SawWorker,
        [int]$CurrentWorkerCount,
        [bool]$SnapshotSucceeded,
        [string]$HostRole = 'standalone'
    )
    $result = [ordered]@{
        Phase = $Phase
        SawWorker = $SawWorker
        TaskEnded = $false
        ResidualReason = $null
        Issue = $null
        Complete = $false
    }
    $taskScenario = (($script:TaskScenarios -contains $Scenario) -and ($HostRole -ne 'controller'))
    if ($Phase -eq 'active') {
        if ($taskScenario) {
            if ($SnapshotSucceeded -and $CurrentWorkerCount -gt 0) { $result['SawWorker'] = $true }
            if ($result['SawWorker'] -and $SnapshotSucceeded -and $CurrentWorkerCount -eq 0) {
                $result['Phase'] = 'residual'
                $result['TaskEnded'] = $true
                $result['ResidualReason'] = 'worker-exit'
            }
            elseif ($ElapsedSeconds -ge $TaskTimeoutSeconds) {
                $result['Phase'] = 'residual'
                $result['ResidualReason'] = 'task-timeout'
                if ($result['SawWorker']) { $result['Issue'] = 'task-timeout-worker-alive' }
                else { $result['Issue'] = 'worker-not-observed-timeout' }
            }
        }
        else {
            if ($ElapsedSeconds -ge $DurationSeconds) { $result['Complete'] = $true }
        }
    }
    else {
        if ($ResidualSeconds -le 0 -or $ResidualElapsedSeconds -ge $ResidualSeconds) {
            $result['Complete'] = $true
        }
    }
    return $result
}

function Update-MasPhaseTransition {
    param($State, $Decision, [DateTimeOffset]$TimestampUtc, [double]$ElapsedSeconds = 0.0)
    $State.SawWorker = [bool]$Decision['SawWorker']
    if ([string]$Decision['Phase'] -eq 'residual' -and $null -eq $State.ResidualReason) {
        $State.ResidualReason = [string]$Decision['ResidualReason']
        $State.ResidualStartedUtc = $TimestampUtc
        if ($Decision['TaskEnded']) {
            $State.TaskEnded = $true
            $State.TaskEndObservedUtc = $TimestampUtc
            $State.TaskEndObservedElapsedSeconds = $ElapsedSeconds
        }
        if ($Decision['Issue']) {
            Add-MasIssue -State $State -Stage ([string]$Decision['Issue']) -Detail ('residual_reason={0}' -f $Decision['ResidualReason']) -Severity 'error' | Out-Null
        }
    }
}

function Get-MasChecks {
    param($State)
    $options = $State.Options
    $scenario = [string]$options['Scenario']
    $expectedRoutes = [int]$options['RouteCount']
    $hostRole = [string]$options['HostRole']
    $taskScenario = (($script:TaskScenarios -contains $scenario) -and ($hostRole -ne 'controller'))
    $controllerSession = [int]$options['ControllerSessionId']
    $workerSeen = $State.AllWorkerIdentities.Count -gt 0
    $backendIdentities = @((ConvertTo-MasArray $State.Processes.Values) | Where-Object { $_['role'] -eq 'Backend' })
    if ($hostRole -eq 'target') {
        $controllerBackendCount = 0
        $targetBackendCount = $backendIdentities.Count
    }
    elseif ($hostRole -eq 'controller') {
        $controllerBackendCount = $backendIdentities.Count
        $targetBackendCount = 0
    }
    else {
        $controllerBackendCount = @($backendIdentities | Where-Object {
            $controllerSession -le 0 -or [int]$_['session_id'] -eq $controllerSession
        }).Count
        $targetBackendCount = @($backendIdentities | Where-Object {
            $controllerSession -gt 0 -and [int]$_['session_id'] -ne $controllerSession
        }).Count
    }
    $routeGroupCount = $State.RouteStats.Count
    $activeRouteGroupCount = @($State.RouteStats.Values | Where-Object {
        $_.role_identities.ContainsKey('Worker') -and [int]$_.role_identities['Worker']['count'] -gt 0
    }).Count
    $routeMatches = if ($taskScenario) { $activeRouteGroupCount -eq $expectedRoutes } else { $true }
    $residualWindowComplete = (-not $taskScenario) -or ([double]$State.ResidualElapsedSeconds -ge ([double]$options['ResidualSeconds'] - 0.001))
    $residualNoWorker = if (-not $taskScenario) {
        $null
    }
    else {
        ($State.ResidualWorkerIdentities.Count -eq 0) -and ($State.ResidualSnapshotFailures -eq 0) -and $residualWindowComplete
    }
    $residualNoNewWorker = if (-not $taskScenario) { $null } else { $State.ResidualNewWorkerIdentities.Count -eq 0 }
    $residualNoUnclassified = if (-not $taskScenario) { $null } else { $State.ResidualUnclassifiedIdentities.Count -eq 0 }
    $workerSessionOk = $State.WorkerSessionMismatchIdentities.Count -eq 0
    $workerSidOk = $State.WorkerSidMismatchIdentities.Count -eq 0

    $critical = [ordered]@{}
    $warnings = New-Object System.Collections.Generic.List[string]
    if ($taskScenario) {
        $critical['worker_observed'] = $workerSeen
        $critical['task_end_detected'] = [bool]$State.TaskEnded
        $critical['residual_window_complete'] = $residualWindowComplete
        $critical['residual_no_worker'] = [bool]$residualNoWorker
        $critical['residual_no_new_worker'] = [bool]$residualNoNewWorker
        $critical['residual_no_unclassified'] = [bool]$residualNoUnclassified
        $critical['controller_backend_single'] = ([int]$State.ControllerBackendPeak -le 1)
        $critical['target_no_full_backend'] = ($targetBackendCount -eq 0)
        $critical['route_count_matches'] = $routeMatches
        $critical['worker_session_matches_agent'] = $workerSessionOk
        $critical['worker_sid_matches_agent'] = $workerSidOk
        $critical['no_snapshot_failures'] = ($State.SnapshotFailures -eq 0 -and $State.ResidualSnapshotFailures -eq 0)
        if ($State.ResidualScriptIdentities.Count -gt 0 -or $State.ResidualGameIdentities.Count -gt 0) {
            $warnings.Add('残留窗口内仍观察到脚本或游戏进程，请核对任务收尾预期')
        }
        if ($State.WorkerSidUnknownIdentities.Count -gt 0) {
            $warnings.Add(('有 {0} 个 Worker 的 SID 不可读，仅完成了会话 ID 关联' -f $State.WorkerSidUnknownIdentities.Count))
        }
        if ($State.SnapshotFailures -gt 0) {
            $warnings.Add(('进程快照失败 {0} 次' -f $State.SnapshotFailures))
        }
    }
    else {
        $critical['worker_absent'] = (-not $workerSeen)
        $critical['controller_backend_single'] = ([int]$State.ControllerBackendPeak -le 1)
        $critical['target_no_full_backend'] = ($targetBackendCount -eq 0)
        if ($scenario -eq 'disabled') {
            $critical['backend_absent'] = ($backendIdentities.Count -eq 0)
        }
        if ($State.UnclassifiedIdentities.Count -gt 0) {
            $warnings.Add(('观察到 {0} 个无法确认角色的进程' -f $State.UnclassifiedIdentities.Count))
        }
        if ($State.SnapshotFailures -gt 0) {
            $warnings.Add(('进程快照失败 {0} 次' -f $State.SnapshotFailures))
        }
    }
    if ($controllerBackendCount -gt [int]$State.ControllerBackendPeak -and [int]$State.ControllerBackendPeak -gt 0) {
        $warnings.Add(('主控端观察到 {0} 个后端进程身份，但并发峰值为 {1}，可能存在后端重启或替换' -f $controllerBackendCount, [int]$State.ControllerBackendPeak))
    }
    $interval = [double]$options['IntervalSeconds']
    $gapThreshold = ($interval * 2.0) + 1.0
    if ([double]$State.ResidualMaxSampleGapSeconds -gt $gapThreshold) {
        $warnings.Add(('残留采样最大间隔 {0:F2}s 超过阈值 {1:F2}s，请结合采样时长核对' -f [double]$State.ResidualMaxSampleGapSeconds, $gapThreshold))
    }
    if ([double]$State.MaxSampleGapSeconds -gt $gapThreshold) {
        $warnings.Add(('全程采样最大间隔 {0:F2}s 超过阈值 {1:F2}s' -f [double]$State.MaxSampleGapSeconds, $gapThreshold))
    }
    if ([double]$State.MaxSnapshotDurationSeconds -gt $interval) {
        $warnings.Add(('单次进程快照最长 {0:F2}s，超过配置采样间隔 {1:F2}s，实际采样频率受快照耗时限制' -f [double]$State.MaxSnapshotDurationSeconds, $interval))
    }
    $failures = New-Object System.Collections.Generic.List[string]
    foreach ($key in @($critical.Keys)) {
        if (-not [bool]$critical[$key]) { $failures.Add([string]$key) }
    }
    $checks = [ordered]@{
        scenario = $scenario
        host_role = $hostRole
        host_label = [string]$options['HostLabel']
        run_group = [string]$options['RunGroup']
        route_count_expected = $expectedRoutes
        route_group_count = $routeGroupCount
        active_route_group_count = $activeRouteGroupCount
        route_count_matches = $routeMatches
        worker_observed = $workerSeen
        task_end_detected = [bool]$State.TaskEnded
        residual_applicable = $taskScenario
        residual_window_complete = $residualWindowComplete
        residual_sampled_seconds = [math]::Round([double]$State.ResidualElapsedSeconds, 3)
        residual_required_seconds = if ($taskScenario) { [int]$options['ResidualSeconds'] } else { 0 }
        residual_no_worker = $residualNoWorker
        residual_no_new_worker = $residualNoNewWorker
        residual_no_unclassified = $residualNoUnclassified
        residual_script_or_game_count = $State.ResidualScriptIdentities.Count + $State.ResidualGameIdentities.Count
        controller_backend_process_count = $controllerBackendCount
        controller_backend_peak_concurrent = [int]$State.ControllerBackendPeak
        controller_backend_single = ([int]$State.ControllerBackendPeak -le 1)
        target_full_backend_process_count = $targetBackendCount
        target_full_backend_peak_concurrent = [int]$State.TargetBackendPeak
        target_no_full_backend = ($targetBackendCount -eq 0)
        worker_session_matches_agent = $workerSessionOk
        worker_sid_matches_agent = $workerSidOk
        worker_sid_unknown_count = $State.WorkerSidUnknownIdentities.Count
        unclassified_process_count = $State.UnclassifiedIdentities.Count
        snapshot_failure_count = $State.SnapshotFailures
        residual_snapshot_failure_count = $State.ResidualSnapshotFailures
        pid_reuse_events = $State.PidReuseEvents
        critical = $critical
        critical_failures = (ConvertTo-MasArray $failures)
        warnings = (ConvertTo-MasArray $warnings)
    }
    return $checks
}

function New-MasSummary {
    param(
        $State,
        [string]$RunId,
        [DateTimeOffset]$RunStartedUtc,
        [DateTimeOffset]$FinishedUtc,
        [string[]]$OutputFiles = @()
    )
    $processes = New-Object System.Collections.Generic.List[object]
    foreach ($identity in $State.ProcessOrder) {
        $entry = $State.Processes[$identity]
        $processes.Add([ordered]@{
            pid = [int]$entry['pid']
            identity = [string]$entry['identity']
            role = [string]$entry['role']
            role_reason = [string]$entry['role_reason']
            image_name = [string]$entry['image_name']
            session_id = [int]$entry['session_id']
            owner_sid_group = [string]$entry['owner_sid_group']
            parent_pid = [int]$entry['parent_pid']
            agent_pid = $entry['agent_pid']
            worker_root_pid = $entry['worker_root_pid']
            route_key = $entry['route_key']
            session_owner_key = [string]$entry['session_owner_key']
            created_utc = $entry['created_utc']
            startup_creation_offset_seconds = $entry['startup_creation_offset_seconds']
            first_seen_lag_seconds = $entry['first_seen_lag_seconds']
            first_seen_elapsed_seconds = $entry['first_seen_elapsed_seconds']
            last_seen_elapsed_seconds = $entry['last_seen_elapsed_seconds']
            first_seen_utc = $entry['first_seen_utc']
            last_seen_utc = $entry['last_seen_utc']
            first_private_working_set_bytes = $entry['first_private_working_set_bytes']
            max_private_working_set_bytes = $entry['max_private_working_set_bytes']
            last_private_working_set_bytes = $entry['last_private_working_set_bytes']
            first_working_set_bytes = $entry['first_working_set_bytes']
            last_working_set_bytes = $entry['last_working_set_bytes']
            max_commit_bytes = $entry['max_commit_bytes']
            last_commit_bytes = $entry['last_commit_bytes']
            max_peak_working_set_bytes = $entry['max_peak_working_set_bytes']
            max_peak_commit_bytes = $entry['max_peak_commit_bytes']
            thread_count = $entry['thread_count']
            handle_count = $entry['handle_count']
            sample_count = [int]$entry['sample_count']
            metric_missing_samples = [int]$entry['metric_missing_samples']
            metric_source = $entry['metric_source']
            last_metric_error = $entry['last_metric_error']
        })
    }

    $roleSummary = [ordered]@{}
    foreach ($role in $script:AllRoles) {
        $existing = if ($State.RoleSummary.ContainsKey($role)) { $State.RoleSummary[$role] } else { $null }
        $roleProcesses = @((ConvertTo-MasArray $processes) | Where-Object { $_['role'] -eq $role })
        $maxPrivateWs = $null
        $maxCommit = $null
        $maxPeakWs = $null
        $maxPeakCommit = $null
        foreach ($item in (ConvertTo-MasArray $roleProcesses)) {
            foreach ($field in @(
                @{ source = 'max_private_working_set_bytes'; target = 'max_single_private_working_set_bytes' },
                @{ source = 'max_commit_bytes'; target = 'max_single_commit_bytes' },
                @{ source = 'max_peak_working_set_bytes'; target = 'max_single_peak_working_set_bytes' },
                @{ source = 'max_peak_commit_bytes'; target = 'max_single_peak_commit_bytes' }
            )) {
                $value = $item[$field['source']]
                if ($null -eq $value) { continue }
                $current = $null
                switch ($field['target']) {
                    'max_single_private_working_set_bytes' { $current = $maxPrivateWs; if ($null -eq $current -or [long]$value -gt [long]$current) { $maxPrivateWs = $value } }
                    'max_single_commit_bytes' { $current = $maxCommit; if ($null -eq $current -or [long]$value -gt [long]$current) { $maxCommit = $value } }
                    'max_single_peak_working_set_bytes' { $current = $maxPeakWs; if ($null -eq $current -or [long]$value -gt [long]$current) { $maxPeakWs = $value } }
                    'max_single_peak_commit_bytes' { $current = $maxPeakCommit; if ($null -eq $current -or [long]$value -gt [long]$current) { $maxPeakCommit = $value } }
                }
            }
        }
        $roleSummary[$role] = [ordered]@{
            role = $role
            process_count = $roleProcesses.Count
            peak_concurrent_processes = if ($existing) { [int]$existing['peak_concurrent_processes'] } else { 0 }
            peak_sum_private_working_set_bytes = if ($existing) { $existing['peak_sum_private_working_set_bytes'] } else { $null }
            peak_sum_private_working_set_available = if ($existing) { $existing['peak_sum_private_working_set_available'] } else { $null }
            peak_sum_commit_bytes = if ($existing) { $existing['peak_sum_commit_bytes'] } else { $null }
            peak_sum_commit_available = if ($existing) { $existing['peak_sum_commit_available'] } else { $null }
            max_single_private_working_set_bytes = $maxPrivateWs
            max_single_commit_bytes = $maxCommit
            max_single_peak_working_set_bytes = $maxPeakWs
            max_single_peak_commit_bytes = $maxPeakCommit
            earliest_creation_offset_seconds = if ($existing) { $existing['earliest_creation_offset_seconds'] } else { $null }
        }
    }

    $routeGroups = New-Object System.Collections.Generic.List[object]
    foreach ($routeKey in @($State.RouteStats.Keys | Sort-Object)) {
        $stat = $State.RouteStats[$routeKey]
        $roleCounts = [ordered]@{}
        foreach ($role in @('Agent', 'Worker', 'Script', 'Game', 'Unclassified')) {
            $bucket = if ($stat['role_identities'].ContainsKey($role)) { $stat['role_identities'][$role] } else { $null }
            $roleCounts[$role] = if ($bucket) { [int]$bucket['count'] } else { 0 }
        }
        $total = 0
        foreach ($role in @($roleCounts.Keys)) { $total += [int]$roleCounts[$role] }
        $routeGroups.Add([ordered]@{
            route_key = [string]$routeKey
            agent_pid = $stat['agent_pid']
            session_id = $stat['session_id']
            owner_sid_group = [string]$stat['owner_sid_group']
            process_count = $total
            role_counts = $roleCounts
            has_worker = ([int]$roleCounts['Worker'] -gt 0)
            worker_root_pids = @($stat['worker_root_pids'] | Sort-Object)
            peak_concurrent_processes = [int]$stat['peak_concurrent_processes']
            peak_sum_private_working_set_bytes = $stat['peak_sum_private_working_set_bytes']
            peak_sum_commit_bytes = $stat['peak_sum_commit_bytes']
            earliest_worker_creation_offset_seconds = $stat['earliest_worker_creation_offset_seconds']
        })
    }

    $sessionMap = @{}
    foreach ($item in (ConvertTo-MasArray $processes)) {
        $key = [string]$item['session_owner_key']
        if (-not $sessionMap.ContainsKey($key)) {
            $sessionMap[$key] = [ordered]@{
                session_id = [int]$item['session_id']
                owner_sid_group = [string]$item['owner_sid_group']
                roles = New-Object 'System.Collections.Generic.HashSet[string]'
                identities = New-Object 'System.Collections.Generic.HashSet[string]'
                pids = New-Object 'System.Collections.Generic.HashSet[int]'
            }
        }
        $group = $sessionMap[$key]
        [void]$group['roles'].Add([string]$item['role'])
        [void]$group['identities'].Add([string]$item['identity'])
        [void]$group['pids'].Add([int]$item['pid'])
    }
    $sessionGroups = New-Object System.Collections.Generic.List[object]
    foreach ($key in @($sessionMap.Keys | Sort-Object)) {
        $group = $sessionMap[$key]
        $sessionGroups.Add([ordered]@{
            session_owner_key = [string]$key
            session_id = [int]$group['session_id']
            owner_sid_group = [string]$group['owner_sid_group']
            roles = @($group['roles'] | Sort-Object)
            process_count = $group['identities'].Count
            pids = @($group['pids'] | Sort-Object)
        })
    }

    $checks = Get-MasChecks -State $State
    $status = if (@($checks['critical_failures']).Count -eq 0) { 'pass' } else { 'fail' }
    $options = $State.Options
    $workerStart = $roleSummary['Worker']['earliest_creation_offset_seconds']
    $summary = [ordered]@{
        schema = $script:Schema
        run_id = $RunId
        status = $status
        scenario = [string]$options['Scenario']
        route_count = [int]$options['RouteCount']
        host_role = [string]$options['HostRole']
        host_label = [string]$options['HostLabel']
        run_group = [string]$options['RunGroup']
        started_utc = $RunStartedUtc.ToString('o')
        finished_utc = $FinishedUtc.ToString('o')
        parameters = [ordered]@{
            duration_seconds = [int]$options['DurationSeconds']
            interval_seconds = [int]$options['IntervalSeconds']
            task_timeout_seconds = [int]$options['TaskTimeoutSeconds']
            residual_seconds = [int]$options['ResidualSeconds']
            controller_session_id = [int]$options['ControllerSessionId']
            controller_process_name = [string]$options['ControllerNames'][0]
            agent_process_names = @($options['AgentNames'])
            script_process_names = @($options['ScriptNames'])
            game_process_names = @($options['GameNames'])
            classify_worker_descendants_as_script = [bool]$options['ClassifyWorkerDescendantsAsScript']
            host_role = [string]$options['HostRole']
            host_label = [string]$options['HostLabel']
            run_group = [string]$options['RunGroup']
        }
        privacy = [ordered]@{
            command_line_collected = $false
            environment_collected = $false
            tokens_collected = $false
            credentials_or_config_content_collected = $false
            log_content_collected = $false
            executable_path_persisted = $false
            original_sid_persisted = $false
            sid_pseudonymized_within_run = $true
            hostname_persisted = $false
            absolute_paths_persisted = $false
            collected_fields = @('pid', 'parent_pid', 'image_name', 'session_id', 'owner_sid_group', 'created_utc', 'role', 'process_memory_counters')
        }
        metric_definitions = [ordered]@{
            private_working_set = 'Win32_PerfRawData_PerfProc_Process.WorkingSetPrivate'
            commit = 'Win32_PerfRawData_PerfProc_Process.PrivateBytes'
            peak_working_set = 'Win32_PerfRawData_PerfProc_Process.WorkingSetPeak（总工作集峰值，非专用峰值）'
            peak_commit = 'Win32_PerfRawData_PerfProc_Process.PageFileBytesPeak（提交峰值）'
            startup_creation_offset_seconds = '进程 CreationDate 相对测量 start 时间（UTC）的偏移'
            first_seen_lag_seconds = '首次观察到该进程的时间减去 CreationDate，受采样间隔约束'
        }
        role_summary = $roleSummary
        route_groups = (ConvertTo-MasArray $routeGroups)
        session_groups = (ConvertTo-MasArray $sessionGroups)
        processes = (ConvertTo-MasArray $processes)
        sampling = [ordered]@{
            interval_seconds = [int]$options['IntervalSeconds']
            active_samples = [int]$State.ActiveSampleCount
            residual_samples = [int]$State.ResidualSampleCount
            max_gap_seconds = [math]::Round([double]$State.MaxSampleGapSeconds, 3)
            residual_max_gap_seconds = [math]::Round([double]$State.ResidualMaxSampleGapSeconds, 3)
            snapshot_duration_max_seconds = [math]::Round([double]$State.MaxSnapshotDurationSeconds, 3)
        }
        residual = [ordered]@{
            applicable = [bool]$checks['residual_applicable']
            reason = $State.ResidualReason
            started_utc = if ($State.ResidualStartedUtc) { ([DateTimeOffset]$State.ResidualStartedUtc).ToString('o') } else { $null }
            finished_utc = if ($State.ResidualFinishedUtc) { ([DateTimeOffset]$State.ResidualFinishedUtc).ToString('o') } else { $null }
            task_end_observed_utc = if ($State.TaskEndObservedUtc) { ([DateTimeOffset]$State.TaskEndObservedUtc).ToString('o') } else { $null }
            task_end_observed_elapsed_seconds = if ($null -ne $State.TaskEndObservedElapsedSeconds) { [math]::Round([double]$State.TaskEndObservedElapsedSeconds, 3) } else { $null }
            required_seconds = [int]$checks['residual_required_seconds']
            sampled_seconds = [math]::Round([double]$State.ResidualElapsedSeconds, 3)
            residual_samples = [int]$State.ResidualSampleCount
            worker_identities = @($State.ResidualWorkerIdentities | Sort-Object)
            new_worker_identities = @($State.ResidualNewWorkerIdentities | Sort-Object)
            unclassified_identities = @($State.ResidualUnclassifiedIdentities | Sort-Object)
            script_identities = @($State.ResidualScriptIdentities | Sort-Object)
            game_identities = @($State.ResidualGameIdentities | Sort-Object)
        }
        startup = [ordered]@{
            worker_earliest_creation_offset_seconds = $workerStart
            routes = @((ConvertTo-MasArray $routeGroups) | ForEach-Object {
                [ordered]@{
                    route_key = $_['route_key']
                    earliest_worker_creation_offset_seconds = $_['earliest_worker_creation_offset_seconds']
                }
            })
        }
        checks = $checks
        issues = (ConvertTo-MasArray $State.Issues)
        collector = [ordered]@{
            host_role = [string]$options['HostRole']
            host_label = [string]$options['HostLabel']
            run_group = [string]$options['RunGroup']
            script_name = 'Measure-MasSession.ps1'
            script_sha256 = Get-MasScriptSha256
        }
        output = [ordered]@{
            samples_csv = 'samples.csv'
            summary_json = 'summary.json'
            evidence_json = 'evidence.json'
        }
    }
    return $summary
}

function Convert-CsvField {
    param($Value)
    if ($null -eq $Value) { return '' }
    if ($Value -is [IFormattable]) {
        $text = $Value.ToString($null, [Globalization.CultureInfo]::InvariantCulture)
    }
    else {
        $text = [string]$Value
    }
    if ($text -match '[",\r\n]') {
        return '"' + ($text -replace '"', '""') + '"'
    }
    return $text
}

function Write-MasCsv {
    param([string]$Path, $Rows)
    $builder = New-Object System.Text.StringBuilder
    [void]$builder.AppendLine(($script:CsvColumns -join ','))
    foreach ($row in (ConvertTo-MasArray $Rows)) {
        $fields = New-Object System.Collections.Generic.List[string]
        foreach ($column in $script:CsvColumns) {
            $fields.Add((Convert-CsvField $row[$column]))
        }
        [void]$builder.AppendLine(($fields -join ','))
    }
    [IO.File]::WriteAllText($Path, $builder.ToString(), [Text.UTF8Encoding]::new($true))
}

function Write-MasSummaryJson {
    param([string]$Path, $Summary)
    $json = ($Summary | ConvertTo-Json -Depth 14) + [Environment]::NewLine
    [IO.File]::WriteAllText($Path, $json, [Text.UTF8Encoding]::new($false))
}

function Write-MasEvidence {
    param(
        [string]$Path,
        $Summary,
        [string]$SummaryPath,
        [string]$CsvPath
    )
    $files = New-Object System.Collections.Generic.List[object]
    foreach ($pair in @(
        @{ name = 'summary.json'; path = $SummaryPath },
        @{ name = 'samples.csv'; path = $CsvPath }
    )) {
        $filePath = [string]$pair['path']
        if (-not [IO.File]::Exists($filePath)) { continue }
        $item = Get-Item -LiteralPath $filePath
        $files.Add([ordered]@{
            name = [string]$pair['name']
            bytes = [long]$item.Length
            sha256 = Get-MasFileSha256 -Path $filePath
        })
    }
    $evidence = [ordered]@{
        schema = $script:EvidenceSchema
        generated_utc = [DateTimeOffset]::UtcNow.ToString('o')
        run_id = [string](Get-MasMember $Summary 'run_id')
        run_group = [string](Get-MasMember $Summary 'run_group')
        host_role = [string](Get-MasMember $Summary 'host_role')
        host_label = [string](Get-MasMember $Summary 'host_label')
        scenario = [string](Get-MasMember $Summary 'scenario')
        route_count = [int](Get-MasMember $Summary 'route_count')
        status = [string](Get-MasMember $Summary 'status')
        script = [ordered]@{
            name = 'Measure-MasSession.ps1'
            sha256 = Get-MasScriptSha256
        }
        files = (ConvertTo-MasArray $files)
        privacy = Get-MasMember $Summary 'privacy'
    }
    Write-MasSummaryJson -Path $Path -Summary $evidence
}

function Compare-MasSummaries {
    param([object[]]$Summaries)
    $rows = New-Object System.Collections.Generic.List[object]
    foreach ($summary in (ConvertTo-MasArray $Summaries)) {
        if ($null -eq $summary) { continue }
        $schema = [string](Get-MasMember $summary 'schema')
        if ($schema -ne $script:Schema) { throw '不是有效的 MAS 会话测量摘要' }
        $roleSummary = Get-MasMember $summary 'role_summary'
        $worker = Get-MasMember $roleSummary 'Worker'
        $agent = Get-MasMember $roleSummary 'Agent'
        $controller = Get-MasMember $roleSummary 'Controller'
        $scriptRole = Get-MasMember $roleSummary 'Script'
        $game = Get-MasMember $roleSummary 'Game'
        $checks = Get-MasMember $summary 'checks'
        $residual = Get-MasMember $summary 'residual'
        $rows.Add([ordered]@{
            run_id = [string](Get-MasMember $summary 'run_id')
            host_role = [string](Get-MasMember $summary 'host_role')
            host_label = [string](Get-MasMember $summary 'host_label')
            run_group = [string](Get-MasMember $summary 'run_group')
            scenario = [string](Get-MasMember $summary 'scenario')
            route_count = [int](Get-MasMember $summary 'route_count')
            active_route_group_count = [int](Get-MasMember $checks 'active_route_group_count')
            status = [string](Get-MasMember $summary 'status')
            controller_process_count = if ($controller) { [int](Get-MasMember $controller 'process_count') } else { 0 }
            controller_backend_process_count = [int](Get-MasMember $checks 'controller_backend_process_count')
            controller_backend_peak_concurrent = [int](Get-MasMember $checks 'controller_backend_peak_concurrent')
            target_full_backend_process_count = [int](Get-MasMember $checks 'target_full_backend_process_count')
            target_full_backend_peak_concurrent = [int](Get-MasMember $checks 'target_full_backend_peak_concurrent')
            agent_process_count = if ($agent) { [int](Get-MasMember $agent 'process_count') } else { 0 }
            worker_process_count = if ($worker) { [int](Get-MasMember $worker 'process_count') } else { 0 }
            script_process_count = if ($scriptRole) { [int](Get-MasMember $scriptRole 'process_count') } else { 0 }
            game_process_count = if ($game) { [int](Get-MasMember $game 'process_count') } else { 0 }
            worker_peak_sum_private_working_set_bytes = if ($worker) { Get-MasMember $worker 'peak_sum_private_working_set_bytes' } else { $null }
            worker_peak_sum_commit_bytes = if ($worker) { Get-MasMember $worker 'peak_sum_commit_bytes' } else { $null }
            worker_max_single_private_working_set_bytes = if ($worker) { Get-MasMember $worker 'max_single_private_working_set_bytes' } else { $null }
            worker_max_single_commit_bytes = if ($worker) { Get-MasMember $worker 'max_single_commit_bytes' } else { $null }
            worker_earliest_creation_offset_seconds = if ($worker) { Get-MasMember $worker 'earliest_creation_offset_seconds' } else { $null }
            residual_no_worker = Get-MasMember $checks 'residual_no_worker'
            residual_sampled_seconds = if ($residual) { Get-MasMember $residual 'sampled_seconds' } else { $null }
        })
    }
    return ,(ConvertTo-MasArray ($rows | Sort-Object @{ Expression = { $_.scenario } }, @{ Expression = { [int]$_.route_count } }))
}

function Format-BytesMB {
    param($Bytes)
    if ($null -eq $Bytes) { return 'n/a' }
    return ([math]::Round(([double]$Bytes) / 1MB, 1)).ToString('F1', [Globalization.CultureInfo]::InvariantCulture)
}

function Format-MasComparisonTable {
    param([object[]]$Rows)
    $header = ('{0,-14} {1,-16} {2,-9} {3,-5} {4,-5} {5,-6} {6,-7} {7,-6} {8,-7} {9,-8} {10,-8} {11,-8} {12,-9} {13,-8} {14,-9}' -f
        'run_id', 'host', 'scenario', 'rt', 'aRt', 'status', 'ctrlBk', 'ctrlPk', 'tgtBk', 'agents', 'workers', 'wPrivMB', 'wCmtMB', 'wStartS', 'residOk')
    $lines = New-Object System.Collections.Generic.List[string]
    $lines.Add($header)
    foreach ($row in (ConvertTo-MasArray $Rows)) {
        $residualOk = $row['residual_no_worker']
        $residualText = if ($null -eq $residualOk) { 'n/a' } elseif ([bool]$residualOk) { 'yes' } else { 'no' }
        $start = $row['worker_earliest_creation_offset_seconds']
        $startText = if ($null -eq $start) { 'n/a' } else { ([double]$start).ToString('F2', [Globalization.CultureInfo]::InvariantCulture) }
        $residualSec = $row['residual_sampled_seconds']
        $residualSecText = if ($null -eq $residualSec) { 'n/a' } else { ([double]$residualSec).ToString('F1', [Globalization.CultureInfo]::InvariantCulture) }
        $hostText = ('{0}/{1}' -f $row['host_role'], $row['host_label'])
        $lines.Add(('{0,-14} {1,-16} {2,-9} {3,-5} {4,-5} {5,-6} {6,-7} {7,-6} {8,-7} {9,-8} {10,-8} {11,-8} {12,-9} {13,-8} {14,-9}' -f
            $row['run_id'], $hostText, $row['scenario'], $row['route_count'], $row['active_route_group_count'], $row['status'],
            $row['controller_backend_process_count'], $row['controller_backend_peak_concurrent'], $row['target_full_backend_process_count'],
            $row['agent_process_count'], $row['worker_process_count'],
            (Format-BytesMB $row['worker_peak_sum_private_working_set_bytes']),
            (Format-BytesMB $row['worker_peak_sum_commit_bytes']),
            $startText, $residualText))
    }
    return ($lines -join [Environment]::NewLine)
}

function Test-MasEvidenceFiles {
    param([string]$SummaryPath)
    $directory = [IO.Path]::GetDirectoryName($SummaryPath)
    $issues = New-Object System.Collections.Generic.List[string]
    $result = [ordered]@{
        evidence_present = $false
        evidence_verified = $false
        issues = @()
    }
    $evidencePath = Join-Path $directory 'evidence.json'
    if (-not [IO.File]::Exists($evidencePath)) {
        $issues.Add('evidence-missing')
        $result['issues'] = (ConvertTo-MasArray $issues)
        return $result
    }
    $result['evidence_present'] = $true
    try {
        $evidence = [IO.File]::ReadAllText($evidencePath, [Text.UTF8Encoding]::new($false)) | ConvertFrom-Json
    }
    catch {
        $issues.Add('evidence-unreadable')
        $result['issues'] = (ConvertTo-MasArray $issues)
        return $result
    }
    if ([string](Get-MasMember $evidence 'schema') -ne $script:EvidenceSchema) {
        $issues.Add('evidence-schema-mismatch')
    }
    foreach ($fileName in @('summary.json', 'samples.csv')) {
        $filePath = Join-Path $directory $fileName
        $expected = @((ConvertTo-MasArray (Get-MasMember $evidence 'files')) | Where-Object {
            [string](Get-MasMember $_ 'name') -eq $fileName
        }) | Select-Object -First 1
        if ($null -eq $expected) {
            $issues.Add(('evidence-file-missing:{0}' -f $fileName))
            continue
        }
        if (-not [IO.File]::Exists($filePath)) {
            $issues.Add(('output-missing:{0}' -f $fileName))
            continue
        }
        $item = Get-Item -LiteralPath $filePath
        $actualBytes = [long](Get-MasMember $expected 'bytes')
        $actualSha = Get-MasFileSha256 -Path $filePath
        $expectedSha = [string](Get-MasMember $expected 'sha256')
        if ($item.Length -ne $actualBytes) {
            $issues.Add(('evidence-size-mismatch:{0}' -f $fileName))
        }
        if ([string]::IsNullOrWhiteSpace($expectedSha) -or $expectedSha -ne $actualSha) {
            $issues.Add(('evidence-hash-mismatch:{0}' -f $fileName))
        }
    }
    $result['evidence_verified'] = ($issues.Count -eq 0)
    $result['issues'] = (ConvertTo-MasArray $issues)
    return $result
}

function Invoke-MasCrossMachineAudit {
    param(
        [string[]]$Paths,
        [string]$ExpectedRunGroup = '',
        [string]$OutputDirectory = ''
    )
    $entries = New-Object System.Collections.Generic.List[object]
    $failures = New-Object System.Collections.Generic.List[string]
    $warnings = New-Object System.Collections.Generic.List[string]
    $resolvedPaths = New-Object System.Collections.Generic.List[string]

    foreach ($pathValue in @($Paths)) {
        foreach ($part in ([string]$pathValue -split '[,;]')) {
            if (-not [string]::IsNullOrWhiteSpace($part)) { $resolvedPaths.Add($part.Trim()) }
        }
    }
    if ($resolvedPaths.Count -eq 0) { throw '没有可审计的摘要文件' }

    foreach ($pathValue in $resolvedPaths) {
        $resolvedPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($pathValue)
        if (-not [IO.File]::Exists($resolvedPath)) { throw "找不到摘要文件：$pathValue" }
        try {
            $summary = [IO.File]::ReadAllText($resolvedPath, [Text.UTF8Encoding]::new($false)) | ConvertFrom-Json
        }
        catch {
            $failures.Add(('summary-unreadable:{0}' -f [IO.Path]::GetFileName($resolvedPath)))
            continue
        }
        if ([string](Get-MasMember $summary 'schema') -ne $script:Schema) {
            $failures.Add(('summary-schema-mismatch:{0}' -f [IO.Path]::GetFileName($resolvedPath)))
            continue
        }
        $entries.Add([ordered]@{
            path = $resolvedPath
            summary = $summary
            evidence = Test-MasEvidenceFiles -SummaryPath $resolvedPath
        })
    }
    if ($entries.Count -lt 2) { $failures.Add('need-at-least-two-hosts') }

    $controllerEntries = @((ConvertTo-MasArray $entries) | Where-Object {
        [string](Get-MasMember $_['summary'] 'host_role') -eq 'controller'
    })
    $targetEntries = @((ConvertTo-MasArray $entries) | Where-Object {
        [string](Get-MasMember $_['summary'] 'host_role') -eq 'target'
    })
    foreach ($entry in (ConvertTo-MasArray $entries)) {
        $summary = $entry['summary']
        $role = [string](Get-MasMember $summary 'host_role')
        if ($role -notin @('controller', 'target')) {
            $failures.Add(('host-role-not-cross-machine:{0}:{1}' -f [string](Get-MasMember $summary 'host_label'), $role))
        }
        if ([string]::IsNullOrWhiteSpace([string](Get-MasMember $summary 'host_label'))) {
            $failures.Add(('host-label-missing:{0}' -f [string](Get-MasMember $summary 'run_id')))
        }
        if ([string]::IsNullOrWhiteSpace([string](Get-MasMember $summary 'run_group'))) {
            $failures.Add(('run-group-missing:{0}' -f [string](Get-MasMember $summary 'host_label')))
        }
        if ([string](Get-MasMember $summary 'status') -ne 'pass') {
            $failures.Add(('summary-not-pass:{0}' -f [string](Get-MasMember $summary 'host_label')))
        }
        if (-not [bool]$entry['evidence']['evidence_verified']) {
            $failures.Add(('evidence-not-verified:{0}:{1}' -f [string](Get-MasMember $summary 'host_label'), (@($entry['evidence']['issues']) -join '+')))
        }
    }
    if ($controllerEntries.Count -ne 1) {
        $failures.Add(('controller-count:{0}' -f $controllerEntries.Count))
    }
    if ($targetEntries.Count -lt 1) {
        $failures.Add('target-count:0')
    }

    $runGroups = @((ConvertTo-MasArray $entries) | ForEach-Object { [string](Get-MasMember $_['summary'] 'run_group') } | Where-Object { $_ } | Sort-Object -Unique)
    if ($runGroups.Count -gt 1) { $failures.Add('run-group-mismatch') }
    if (-not [string]::IsNullOrWhiteSpace($ExpectedRunGroup) -and $runGroups.Count -eq 1 -and $runGroups[0] -ne $ExpectedRunGroup) {
        $failures.Add('run-group-unexpected')
    }
    $scenarios = @((ConvertTo-MasArray $entries) | ForEach-Object { [string](Get-MasMember $_['summary'] 'scenario') } | Sort-Object -Unique)
    if ($scenarios.Count -ne 1) { $failures.Add('scenario-mismatch') }
    $intervals = @((ConvertTo-MasArray $entries) | ForEach-Object {
        [string](Get-MasMember (Get-MasMember $_['summary'] 'parameters') 'interval_seconds')
    } | Sort-Object -Unique)
    if ($intervals.Count -ne 1) { $failures.Add('interval-mismatch') }
    $residualRequirements = @((ConvertTo-MasArray $entries) | ForEach-Object {
        [string](Get-MasMember (Get-MasMember $_['summary'] 'parameters') 'residual_seconds')
    } | Sort-Object -Unique)
    if ($residualRequirements.Count -ne 1) { $failures.Add('residual-seconds-mismatch') }

    $labels = @((ConvertTo-MasArray $entries) | ForEach-Object { [string](Get-MasMember $_['summary'] 'host_label') } | Sort-Object -Unique)
    if ($labels.Count -ne $entries.Count) { $failures.Add('host-label-not-unique') }
    $runIds = @((ConvertTo-MasArray $entries) | ForEach-Object { [string](Get-MasMember $_['summary'] 'run_id') } | Sort-Object -Unique)
    if ($runIds.Count -ne $entries.Count) { $failures.Add('run-id-not-unique') }

    $maxStart = [DateTimeOffset]::MinValue
    $minFinish = [DateTimeOffset]::MaxValue
    foreach ($entry in (ConvertTo-MasArray $entries)) {
        $summary = $entry['summary']
        $start = [DateTimeOffset]::Parse([string](Get-MasMember $summary 'started_utc'), [Globalization.CultureInfo]::InvariantCulture)
        $finish = [DateTimeOffset]::Parse([string](Get-MasMember $summary 'finished_utc'), [Globalization.CultureInfo]::InvariantCulture)
        if ($start -gt $maxStart) { $maxStart = $start }
        if ($finish -lt $minFinish) { $minFinish = $finish }
    }
    $windowsOverlap = ($maxStart -lt $minFinish)
    if (-not $windowsOverlap) { $failures.Add('measurement-windows-not-overlapping') }

    $expectedTotalRoutes = $null
    if ($controllerEntries.Count -eq 1) {
        $controller = $controllerEntries[0]['summary']
        $expectedTotalRoutes = [int](Get-MasMember $controller 'route_count')
        $checks = Get-MasMember $controller 'checks'
        if ([int](Get-MasMember $checks 'controller_backend_peak_concurrent') -gt 1) { $failures.Add('controller-backend-over-one') }
        if ([int](Get-MasMember $checks 'target_full_backend_process_count') -ne 0) { $failures.Add('controller-host-has-target-backend') }
        if ([int](Get-MasMember $checks 'active_route_group_count') -ne 0) { $failures.Add('controller-host-has-worker-routes') }
        if ($scenarios.Count -eq 1 -and ($script:TaskScenarios -contains $scenarios[0]) -and [int]$expectedTotalRoutes -lt 1) {
            $failures.Add('controller-total-routes-must-be-positive')
        }
    }

    $activeRouteKeys = New-Object 'System.Collections.Generic.HashSet[string]'
    $sumTargetActiveRoutes = 0
    foreach ($entry in $targetEntries) {
        $summary = $entry['summary']
        $label = [string](Get-MasMember $summary 'host_label')
        $checks = Get-MasMember $summary 'checks'
        $activeCount = [int](Get-MasMember $checks 'active_route_group_count')
        $sumTargetActiveRoutes += $activeCount
        foreach ($group in (ConvertTo-MasArray (Get-MasMember $summary 'route_groups'))) {
            if (-not [bool](Get-MasMember $group 'has_worker')) { continue }
            $routeKey = [string](Get-MasMember $group 'route_key')
            $combinedKey = $label + '|' + $routeKey
            if (-not $activeRouteKeys.Add($combinedKey)) {
                $failures.Add(('duplicate-active-route:{0}' -f $combinedKey))
            }
        }
        if ([int](Get-MasMember $checks 'controller_backend_peak_concurrent') -ne 0) {
            $failures.Add(('target-has-controller-backend:{0}' -f $label))
        }
        if ([int](Get-MasMember $checks 'target_full_backend_process_count') -ne 0) {
            $failures.Add(('target-has-full-backend:{0}' -f $label))
        }
        if ($scenarios.Count -eq 1 -and ($script:TaskScenarios -contains $scenarios[0])) {
            if (-not [bool](Get-MasMember $checks 'residual_window_complete')) {
                $failures.Add(('residual-window-incomplete:{0}' -f $label))
            }
            if (-not [bool](Get-MasMember $checks 'residual_no_worker')) {
                $failures.Add(('residual-worker-present:{0}' -f $label))
            }
            if (-not [bool](Get-MasMember $checks 'residual_no_new_worker')) {
                $failures.Add(('residual-new-worker:{0}' -f $label))
            }
        }
    }
    if ($scenarios.Count -eq 1 -and ($script:TaskScenarios -contains $scenarios[0]) -and $null -ne $expectedTotalRoutes) {
        if ($sumTargetActiveRoutes -ne $expectedTotalRoutes) {
            $failures.Add(('target-route-sum-mismatch:actual={0},expected={1}' -f $sumTargetActiveRoutes, $expectedTotalRoutes))
        }
    }

    $rows = New-Object System.Collections.Generic.List[object]
    foreach ($entry in (ConvertTo-MasArray $entries)) {
        $summary = $entry['summary']
        $checks = Get-MasMember $summary 'checks'
        $residual = Get-MasMember $summary 'residual'
        $rows.Add([ordered]@{
            run_id = [string](Get-MasMember $summary 'run_id')
            run_group = [string](Get-MasMember $summary 'run_group')
            host_role = [string](Get-MasMember $summary 'host_role')
            host_label = [string](Get-MasMember $summary 'host_label')
            scenario = [string](Get-MasMember $summary 'scenario')
            route_count = [int](Get-MasMember $summary 'route_count')
            active_route_group_count = [int](Get-MasMember $checks 'active_route_group_count')
            status = [string](Get-MasMember $summary 'status')
            controller_backend_peak_concurrent = [int](Get-MasMember $checks 'controller_backend_peak_concurrent')
            target_full_backend_process_count = [int](Get-MasMember $checks 'target_full_backend_process_count')
            residual_no_worker = Get-MasMember $checks 'residual_no_worker'
            residual_sampled_seconds = if ($residual) { Get-MasMember $residual 'sampled_seconds' } else { $null }
            evidence_present = [bool]$entry['evidence']['evidence_present']
            evidence_verified = [bool]$entry['evidence']['evidence_verified']
            evidence_issues = @($entry['evidence']['issues'])
        })
    }
    $status = if ($failures.Count -eq 0) { 'pass' } else { 'fail' }
    $audit = [ordered]@{
        schema = $script:CrossMachineSchema
        status = $status
        generated_utc = [DateTimeOffset]::UtcNow.ToString('o')
        run_group = if ($runGroups.Count -eq 1) { $runGroups[0] } else { $null }
        expected_total_routes = $expectedTotalRoutes
        sum_target_active_routes = $sumTargetActiveRoutes
        measurement_windows_overlap = $windowsOverlap
        controller_count = $controllerEntries.Count
        target_count = $targetEntries.Count
        rows = (ConvertTo-MasArray $rows)
        failures = (ConvertTo-MasArray $failures)
        warnings = (ConvertTo-MasArray $warnings)
    }
    if (-not [string]::IsNullOrWhiteSpace($OutputDirectory)) {
        $resolvedOut = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
        [void][IO.Directory]::CreateDirectory($resolvedOut)
        Write-MasSummaryJson -Path (Join-Path $resolvedOut 'cross-machine-audit.json') -Summary $audit
        $lines = New-Object System.Collections.Generic.List[string]
        $lines.Add(('status={0} run_group={1} expected_total_routes={2} target_active_sum={3} overlap={4}' -f
            $status, $audit['run_group'], $expectedTotalRoutes, $sumTargetActiveRoutes, $windowsOverlap))
        foreach ($row in (ConvertTo-MasArray $rows)) {
            $lines.Add(('{0,-12} {1,-10} {2,-9} {3,-5} {4,-5} {5,-6} {6,-3} {7,-3} {8,-6} {9,-6}' -f
                $row['host_label'], $row['host_role'], $row['scenario'], $row['route_count'], $row['active_route_group_count'],
                $row['status'], $row['controller_backend_peak_concurrent'], $row['target_full_backend_process_count'],
                $row['evidence_verified'], $row['residual_sampled_seconds']))
        }
        foreach ($failure in @($failures)) { $lines.Add(('FAIL: ' + [string]$failure)) }
        [IO.File]::WriteAllText((Join-Path $resolvedOut 'cross-machine-audit.md'), (($lines -join [Environment]::NewLine) + [Environment]::NewLine), [Text.UTF8Encoding]::new($false))
    }
    return $audit
}

# -------------------- 合成数据自检 --------------------

function Assert-MasTrue {
    param($Condition, [string]$Message)
    if (-not $Condition) { throw "SelfTest 失败：$Message" }
}

function Assert-MasNear {
    param([double]$Actual, [double]$Expected, [double]$Tolerance, [string]$Message)
    if ([math]::Abs($Actual - $Expected) -gt $Tolerance) {
        throw "SelfTest 失败：$Message（实际 $Actual，期望 $Expected）"
    }
}

function Assert-MasThrows {
    param([scriptblock]$Action, [string]$Message)
    $threw = $false
    try { & $Action | Out-Null } catch { $threw = $true }
    if (-not $threw) { throw "SelfTest 失败：$Message 未抛出异常" }
}

function New-SyntheticProcess {
    param(
        [int]$ProcessId,
        [int]$ParentPid,
        [string]$Name,
        [string]$Path,
        [int]$SessionId,
        [string]$OwnerSid,
        [long]$CreatedUtcTicks
    )
    return [ordered]@{
        pid = $ProcessId
        parent_pid = $ParentPid
        name = $Name
        exe_path = $Path
        session_id = $SessionId
        owner_sid = $OwnerSid
        created_utc_ticks = $CreatedUtcTicks
        created_utc = Convert-UtcTicksToIso $CreatedUtcTicks
    }
}

function New-SyntheticPerf {
    param(
        [long]$PrivateWs,
        [long]$Commit,
        [long]$PeakWs,
        [long]$PeakCommit,
        [int]$Threads = 8,
        [int]$Handles = 120
    )
    return [ordered]@{
        private_working_set_bytes = $PrivateWs
        working_set_bytes = ($PrivateWs + 16MB)
        commit_bytes = $Commit
        peak_working_set_bytes = $PeakWs
        peak_commit_bytes = $PeakCommit
        thread_count = $Threads
        handle_count = $Handles
        source = 'synthetic'
        error = $null
    }
}

function Invoke-SyntheticScenario {
    param(
        [string]$Scenario,
        [int]$RouteCount,
        [int]$DurationSeconds = 3,
        [int]$TaskTimeoutSeconds = 20,
        [int]$ResidualSeconds = 60,
        [switch]$NoWorkerEver,
        [switch]$LeaveWorkerThroughResidual,
        [switch]$NewWorkerInResidual,
        [switch]$BreakWorkerSession,
        [switch]$NoSid,
        [string]$HostRole = 'standalone',
        [string]$HostLabel = '',
        [string]$RunGroup = '',
        [int]$ExtraIdleAgents = 0
    )
    $runStart = [DateTimeOffset]::Parse('2026-01-01T00:00:00Z', [Globalization.CultureInfo]::InvariantCulture)
    $options = New-MasOptions -Scenario $Scenario -RouteCount $RouteCount -ControllerSessionId 1 `
        -DurationSeconds $DurationSeconds -IntervalSeconds 1 -TaskTimeoutSeconds $TaskTimeoutSeconds -ResidualSeconds $ResidualSeconds `
        -HostRole $HostRole -HostLabel $HostLabel -RunGroup $RunGroup
    $state = New-MasMeasurementState -Options $options -RunStartedUtc $runStart
    $taskScenario = (($script:TaskScenarios -contains $Scenario) -and ($HostRole -ne 'controller'))
    $phase = 'active'
    $sawWorker = $false
    $residualStartElapsed = $null
    $t = 0
    $maxTicks = 500
    while ($t -lt $maxTicks) {
        $timestamp = $runStart.AddSeconds($t)
        $elapsed = [double]$t
        $residualElapsed = if ($null -ne $residualStartElapsed) { [double]($elapsed - $residualStartElapsed) } else { 0.0 }
        $baseTicks = $runStart.UtcTicks
        $all = New-Object System.Collections.Generic.List[object]
        $controllerSid = if ($NoSid) { $null } else { 'S-1-5-21-1000-1001' }
        $all.Add((New-SyntheticProcess -ProcessId 100 -ParentPid 4 -Name 'Yomori.exe' -Path 'C:\SYNTHETIC-PATH-MARKER\Program Files\Yomori\Yomori.exe' -SessionId 1 -OwnerSid $controllerSid -CreatedUtcTicks ($baseTicks - 10 * 10000000)))
        $agentAlive = (($taskScenario -or $Scenario -eq 'idle') -and ($HostRole -ne 'controller'))
        if ($agentAlive) {
            $routeTotal = if ($taskScenario) { $RouteCount } else { 1 }
            for ($index = 0; $index -lt $routeTotal; $index++) {
                $sessionId = 2 + $index
                $sid = if ($NoSid) { $null } else { 'S-1-5-21-2000-{0}' -f (2001 + $index) }
                $agentPid = 200 + $index
                $all.Add((New-SyntheticProcess -ProcessId $agentPid -ParentPid 1 -Name 'Yomori.Agent.exe' -Path 'C:\SYNTHETIC-PATH-MARKER\ProgramData\Yomori\agent\Yomori.Agent.exe' -SessionId $sessionId -OwnerSid $sid -CreatedUtcTicks ($baseTicks - 5 * 10000000)))
            }
            for ($idleIndex = 0; $idleIndex -lt $ExtraIdleAgents; $idleIndex++) {
                $idleSession = 50 + $idleIndex
                $idleSid = if ($NoSid) { $null } else { 'S-1-5-21-9000-{0}' -f (9001 + $idleIndex) }
                $all.Add((New-SyntheticProcess -ProcessId (700 + $idleIndex) -ParentPid 1 -Name 'Yomori.Agent.exe' -Path 'C:\SYNTHETIC-PATH-MARKER\ProgramData\Yomori\agent\Yomori.Agent.exe' -SessionId $idleSession -OwnerSid $idleSid -CreatedUtcTicks ($baseTicks - 5 * 10000000)))
            }
        }
        if ($taskScenario) {
            $workerAlive = $true
            if (-not $NoWorkerEver) {
                if ($LeaveWorkerThroughResidual) {
                    # 超时后仍保留 Worker：通过 TaskTimeoutSeconds 触发进入残留窗口
                    $workerAlive = $true
                }
                elseif ($t -ge 3) {
                    $workerAlive = $false
                }
            }
            else {
                $workerAlive = $false
            }
            if ($workerAlive) {
                for ($index = 0; $index -lt $RouteCount; $index++) {
                    $sessionId = 2 + $index
                    $sid = if ($NoSid) { $null } else { 'S-1-5-21-2000-{0}' -f (2001 + $index) }
                    $agentPid = 200 + $index
                    $workerSession = if ($BreakWorkerSession -and $index -eq 0) { 99 } else { $sessionId }
                    $workerPid = 300 + $index * 10
                    $limitedPid = 350 + $index * 10
                    $scriptPid = 400 + $index * 10
                    $gamePid = 500 + $index * 10
                    $workerCreated = $baseTicks + [long](0.5 * 10000000)
                    $all.Add((New-SyntheticProcess -ProcessId $workerPid -ParentPid $agentPid -Name 'python.exe' -Path 'C:\SYNTHETIC-PATH-MARKER\Program Files\Yomori.Components\MAS\mas-runtime\HASH\python.exe' -SessionId $workerSession -OwnerSid $sid -CreatedUtcTicks $workerCreated))
                    $all.Add((New-SyntheticProcess -ProcessId $limitedPid -ParentPid $workerPid -Name 'python.exe' -Path 'C:\SYNTHETIC-PATH-MARKER\Program Files\Yomori.Components\MAS\mas-runtime\HASH\python.exe' -SessionId $workerSession -OwnerSid $sid -CreatedUtcTicks ($workerCreated + 2000000)))
                    $all.Add((New-SyntheticProcess -ProcessId $scriptPid -ParentPid $limitedPid -Name 'BetterGI.exe' -Path 'C:\SYNTHETIC-PATH-MARKER\Tools\BetterGI.exe' -SessionId $workerSession -OwnerSid $sid -CreatedUtcTicks ($workerCreated + 4000000)))
                    $all.Add((New-SyntheticProcess -ProcessId $gamePid -ParentPid $scriptPid -Name 'YuanShen.exe' -Path 'C:\SYNTHETIC-PATH-MARKER\Game\YuanShen.exe' -SessionId $workerSession -OwnerSid $sid -CreatedUtcTicks ($workerCreated + 6000000)))
                }
            }
            elseif ($NewWorkerInResidual -and $phase -eq 'residual' -and $t -ge 5) {
                $sid = if ($NoSid) { $null } else { 'S-1-5-21-2000-2001' }
                $newCreated = $baseTicks + 5 * 10000000
                $all.Add((New-SyntheticProcess -ProcessId 390 -ParentPid 200 -Name 'python.exe' -Path 'C:\SYNTHETIC-PATH-MARKER\Program Files\Yomori.Components\MAS\mas-runtime\HASH\python.exe' -SessionId 2 -OwnerSid $sid -CreatedUtcTicks $newCreated))
            }
        }
        $resolved = Resolve-MasProcessRoles -Processes $all -Options $options
        $currentWorkers = @((ConvertTo-MasArray $resolved) | Where-Object { $_['role'] -eq 'Worker' })
        $decision = Get-MasPhaseDecision -Scenario $Scenario -Phase $phase -ElapsedSeconds $elapsed `
            -TaskTimeoutSeconds $TaskTimeoutSeconds -DurationSeconds $DurationSeconds `
            -ResidualElapsedSeconds $residualElapsed -ResidualSeconds $ResidualSeconds `
            -SawWorker $sawWorker -CurrentWorkerCount $currentWorkers.Count -SnapshotSucceeded $true -HostRole $HostRole
        $wasPhase = $phase
        $phase = [string]$decision['Phase']
        $sawWorker = [bool]$decision['SawWorker']
        if ($wasPhase -eq 'active' -and $phase -eq 'residual') { $residualStartElapsed = $elapsed }
        Update-MasPhaseTransition -State $state -Decision $decision -TimestampUtc $timestamp -ElapsedSeconds $elapsed
        $perf = @{}
        foreach ($process in $resolved) {
            if ($script:InterestingRoles -notcontains $process['role']) { continue }
            $role = [string]$process['role']
            $base = switch ($role) {
                'Controller' { 20MB }
                'Agent' { 15MB }
                'Worker' { 100MB }
                'Script' { 30MB }
                'Game' { 40MB }
                default { 10MB }
            }
            $isLimitedWorker = ($process['pid'] -ge 350 -and $process['pid'] -lt 400)
            if ($isLimitedWorker) { $base = 50MB }
            $delta = if ($role -eq 'Worker' -and -not $isLimitedWorker -and $t -ge 2) { 30MB } else { 0 }
            $privateWs = [long]($base + $delta)
            $perf[[int]$process['pid']] = New-SyntheticPerf -PrivateWs $privateWs -Commit ([long]($privateWs * 2)) -PeakWs ([long]($privateWs + 20MB)) -PeakCommit ([long]($privateWs * 2 + 10MB))
        }
        $residualElapsedForObs = if ($null -ne $residualStartElapsed) { [double]($elapsed - $residualStartElapsed) } else { 0.0 }
        Add-MasObservation -State $state -Processes $resolved -Perf $perf -TimestampUtc $timestamp -ElapsedSeconds $elapsed -Phase $phase -ResidualElapsedSeconds $residualElapsedForObs
        if ($decision['Complete']) { break }
        $t++
    }
    $finished = $runStart.AddSeconds($t)
    if ($null -ne $state.ResidualStartedUtc) { $state.ResidualFinishedUtc = $finished }
    $labelPart = if ([string]::IsNullOrWhiteSpace($HostLabel)) { '' } else { '-' + $HostLabel }
    $summary = New-MasSummary -State $state -RunId ('synthetic-{0}-{1}{2}' -f $Scenario, $RouteCount, $labelPart) -RunStartedUtc $runStart -FinishedUtc $finished
    return [ordered]@{ Summary = $summary; State = $state }
}

function Invoke-MasSelfTest {
    Write-Output 'Measure-MasSession self-test: 合成数据验证（不读取真实进程）'
    Assert-MasThrows { Assert-MasParameters -Scenario 'disabled' -RouteCount 1 -DurationSeconds 1 -IntervalSeconds 1 -TaskTimeoutSeconds 1 -ResidualSeconds 1 } 'disabled 非 0 路'
    Assert-MasThrows { Assert-MasParameters -Scenario 'load' -RouteCount 0 -DurationSeconds 1 -IntervalSeconds 1 -TaskTimeoutSeconds 1 -ResidualSeconds 1 } 'load 0 路'
    Assert-MasThrows { Assert-MasParameters -Scenario 'load' -RouteCount 5 -DurationSeconds 1 -IntervalSeconds 1 -TaskTimeoutSeconds 1 -ResidualSeconds 1 } 'load 5 路'
    Assert-MasThrows { Assert-MasParameters -Scenario 'unknown' -RouteCount 1 -DurationSeconds 1 -IntervalSeconds 1 -TaskTimeoutSeconds 1 -ResidualSeconds 1 } '未知场景'
    Assert-MasParameters -Scenario 'load' -RouteCount 4 -DurationSeconds 1 -IntervalSeconds 1 -TaskTimeoutSeconds 1 -ResidualSeconds 60

    $runStart = [DateTimeOffset]::Parse('2026-01-01T00:00:00Z', [Globalization.CultureInfo]::InvariantCulture)
    $ticks = $runStart.UtcTicks
    $options = New-MasOptions -Scenario 'load' -RouteCount 1 -ControllerSessionId 1
    $processes = New-Object System.Collections.Generic.List[object]
    $processes.Add((New-SyntheticProcess -ProcessId 10 -ParentPid 4 -Name 'Yomori.exe' -Path 'C:\SYNTHETIC-PATH-MARKER\Program Files\Yomori\Yomori.exe' -SessionId 1 -OwnerSid 'S-1-5-21-1000-1001' -CreatedUtcTicks ($ticks - 10000000)))
    $processes.Add((New-SyntheticProcess -ProcessId 11 -ParentPid 4 -Name 'Yomori.exe' -Path 'C:\SYNTHETIC-PATH-MARKER\ProgramData\Yomori\agent_b\Yomori.exe' -SessionId 2 -OwnerSid 'S-1-5-21-2000-2001' -CreatedUtcTicks ($ticks - 5000000)))
    $processes.Add((New-SyntheticProcess -ProcessId 12 -ParentPid 11 -Name 'Yomori.Agent.exe' -Path 'C:\SYNTHETIC-PATH-MARKER\ProgramData\Yomori\agent\Yomori.Agent.exe' -SessionId 2 -OwnerSid 'S-1-5-21-2000-2001' -CreatedUtcTicks ($ticks - 4000000)))
    $processes.Add((New-SyntheticProcess -ProcessId 13 -ParentPid 12 -Name 'python.exe' -Path 'C:\SYNTHETIC-PATH-MARKER\Program Files\Yomori.Components\MAS\mas-runtime\HASH\python.exe' -SessionId 2 -OwnerSid 'S-1-5-21-2000-2001' -CreatedUtcTicks ($ticks + 5000000)))
    $processes.Add((New-SyntheticProcess -ProcessId 14 -ParentPid 13 -Name 'python.exe' -Path 'C:\SYNTHETIC-PATH-MARKER\Program Files\Yomori.Components\MAS\mas-runtime\HASH\python.exe' -SessionId 2 -OwnerSid 'S-1-5-21-2000-2001' -CreatedUtcTicks ($ticks + 6000000)))
    $processes.Add((New-SyntheticProcess -ProcessId 15 -ParentPid 14 -Name 'BetterGI.exe' -Path 'C:\SYNTHETIC-PATH-MARKER\Tools\BetterGI.exe' -SessionId 2 -OwnerSid 'S-1-5-21-2000-2001' -CreatedUtcTicks ($ticks + 7000000)))
    $processes.Add((New-SyntheticProcess -ProcessId 16 -ParentPid 15 -Name 'Helper.exe' -Path 'C:\SYNTHETIC-PATH-MARKER\Tools\Helper.exe' -SessionId 2 -OwnerSid 'S-1-5-21-2000-2001' -CreatedUtcTicks ($ticks + 8000000)))
    $processes.Add((New-SyntheticProcess -ProcessId 17 -ParentPid 15 -Name 'YuanShen.exe' -Path 'C:\SYNTHETIC-PATH-MARKER\Game\YuanShen.exe' -SessionId 2 -OwnerSid 'S-1-5-21-2000-2001' -CreatedUtcTicks ($ticks + 9000000)))
    $processes.Add((New-SyntheticProcess -ProcessId 18 -ParentPid 4 -Name 'python.exe' -Path 'C:\SYNTHETIC-PATH-MARKER\AUTO-MAS\python.exe' -SessionId 1 -OwnerSid 'S-1-5-21-1000-1001' -CreatedUtcTicks ($ticks - 3000000)))
    $processes.Add((New-SyntheticProcess -ProcessId 19 -ParentPid 4 -Name 'python.exe' -Path '' -SessionId 2 -OwnerSid 'S-1-5-21-2000-2001' -CreatedUtcTicks ($ticks - 2000000)))
    $processes.Add((New-SyntheticProcess -ProcessId 20 -ParentPid 4 -Name 'notepad.exe' -Path 'C:\Windows\System32\notepad.exe' -SessionId 1 -OwnerSid 'S-1-5-21-1000-1001' -CreatedUtcTicks ($ticks - 1000000)))
    $resolved = Resolve-MasProcessRoles -Processes $processes -Options $options
    $byPid = @{}
    foreach ($item in $resolved) { $byPid[[int]$item['pid']] = $item }
    Assert-MasTrue ($byPid[10]['role'] -eq 'Controller') 'Controller 分类'
    Assert-MasTrue ($byPid[11]['role'] -eq 'Agent' -and $byPid[11]['role_reason'] -eq 'legacy-agent-path') '旧式代理路径分类'
    Assert-MasTrue ($byPid[12]['role'] -eq 'Agent') 'Agent 分类'
    Assert-MasTrue ($byPid[13]['role'] -eq 'Worker' -and $byPid[14]['role'] -eq 'Worker') 'Worker 分类'
    Assert-MasTrue ($byPid[15]['role'] -eq 'Script' -and $byPid[15]['role_reason'] -eq 'script-name') 'Script 名称分类'
    Assert-MasTrue ($byPid[16]['role'] -eq 'Script' -and $byPid[16]['role_reason'] -eq 'worker-descendant') 'Worker 后代分类'
    Assert-MasTrue ($byPid[17]['role'] -eq 'Game') 'Game 分类'
    Assert-MasTrue ($byPid[18]['role'] -eq 'Backend') 'Backend 分类'
    Assert-MasTrue ($byPid[19]['role'] -eq 'Unclassified') '未知 Python 分类'
    Assert-MasTrue ($byPid[20]['role'] -eq 'Other') '无关进程分类'
    Assert-MasTrue ($byPid[13]['agent_pid'] -eq 12 -and $byPid[14]['agent_pid'] -eq 12) 'Worker 的 Agent 归属'
    Assert-MasTrue ($byPid[13]['worker_root_pid'] -eq 13 -and $byPid[14]['worker_root_pid'] -eq 13) 'Worker 根进程归属'
    Assert-MasTrue ($byPid[15]['worker_root_pid'] -eq 13 -and $byPid[17]['worker_root_pid'] -eq 13) '脚本/游戏根进程归属'
    Assert-MasTrue ($byPid[13]['route_key'] -eq 'agent:12' -and $byPid[17]['route_key'] -eq 'agent:12') '路由分组归属'
    Assert-MasTrue ($byPid[19]['route_key'] -eq 'session:2') '无 Agent 时回退会话分组'

    $load1 = Invoke-SyntheticScenario -Scenario 'load' -RouteCount 1
    $s1 = $load1['Summary']
    Assert-MasTrue ($s1['status'] -eq 'pass') ('load 1 路应通过，失败项：' + (@($s1['checks']['critical_failures']) -join ','))
    Assert-MasTrue ($s1['checks']['worker_observed'] -eq $true) 'load 1 路应观察到 Worker'
    Assert-MasTrue ($s1['checks']['task_end_detected'] -eq $true) 'load 1 路应检测到任务结束'
    Assert-MasTrue ($s1['checks']['residual_no_worker'] -eq $true) 'load 1 路残留窗口无 Worker'
    Assert-MasTrue ($s1['checks']['residual_no_new_worker'] -eq $true) 'load 1 路残留窗口无新 Worker'
    Assert-MasTrue ($s1['checks']['route_group_count'] -eq 1 -and $s1['checks']['route_count_matches'] -eq $true) 'load 1 路分组数'
    Assert-MasNear ([double]$s1['residual']['sampled_seconds']) 60 0.001 '残留采样应覆盖 60 秒'
    Assert-MasTrue ($s1['role_summary']['Worker']['process_count'] -eq 2) '每路应有初始与受限两个 Worker'
    Assert-MasNear ([double]$s1['role_summary']['Worker']['earliest_creation_offset_seconds']) 0.5 0.001 'Worker 创建偏移'
    Assert-MasTrue ($s1['role_summary']['Worker']['peak_sum_private_working_set_bytes'] -eq (180MB)) 'Worker 峰值专用工作集合计'
    Assert-MasTrue ($s1['role_summary']['Worker']['peak_sum_commit_bytes'] -eq (360MB)) 'Worker 峰值提交合计'
    Assert-MasTrue ($s1['role_summary']['Worker']['max_single_private_working_set_bytes'] -eq (130MB)) 'Worker 单 PID 峰值专用工作集'
    Assert-MasTrue ($s1['route_groups'].Count -eq 1 -and $s1['route_groups'][0]['role_counts']['Worker'] -eq 2) '路由组 Worker 计数'
    Assert-MasTrue ($s1['route_groups'][0]['session_id'] -eq 2 -and $s1['route_groups'][0]['owner_sid_group'] -eq 'sid-2') '路由组会话与匿名 SID 分组'
    Assert-MasTrue ($s1['route_groups'][0]['has_worker'] -eq $true) '路由组 has_worker'
    Assert-MasTrue ($s1['checks']['active_route_group_count'] -eq 1) 'load 1 路活动路由数'
    Assert-MasTrue ($s1['checks']['controller_backend_process_count'] -eq 0) '主控后端进程计数'
    Assert-MasTrue ($s1['checks']['target_no_full_backend'] -eq $true) '目标端无完整后端'
    Assert-MasTrue ($s1['checks']['worker_session_matches_agent'] -eq $true) 'Worker 会话关联'
    Assert-MasTrue ($s1['checks']['worker_sid_matches_agent'] -eq $true) 'Worker SID 关联'

    $withIdle = Invoke-SyntheticScenario -Scenario 'load' -RouteCount 1 -ExtraIdleAgents 3
    Assert-MasTrue ($withIdle['Summary']['status'] -eq 'pass') '存在空闲 Agent 时 1 路负载仍应通过'
    Assert-MasTrue ($withIdle['Summary']['checks']['route_group_count'] -eq 4 -and $withIdle['Summary']['checks']['active_route_group_count'] -eq 1) '空闲 Agent 不应计入活动任务路数'
    Assert-MasTrue ($withIdle['Summary']['checks']['route_count_matches'] -eq $true) '活动路数匹配'

    $cancel1 = Invoke-SyntheticScenario -Scenario 'cancel' -RouteCount 1
    Assert-MasTrue ($cancel1['Summary']['status'] -eq 'pass') 'cancel 1 路应通过'
    Assert-MasTrue ($cancel1['Summary']['checks']['residual_no_new_worker'] -eq $true) 'cancel 不得自动重跑'

    $exceptionNewWorker = Invoke-SyntheticScenario -Scenario 'exception' -RouteCount 1 -NewWorkerInResidual
    $se = $exceptionNewWorker['Summary']
    Assert-MasTrue ($se['status'] -eq 'fail') '残留窗口出现新 Worker 应失败'
    Assert-MasTrue ($se['checks']['residual_no_worker'] -eq $false -and $se['checks']['residual_no_new_worker'] -eq $false) '残留新 Worker 判定'

    $linger = Invoke-SyntheticScenario -Scenario 'exception' -RouteCount 1 -LeaveWorkerThroughResidual -TaskTimeoutSeconds 3
    $sl = $linger['Summary']
    Assert-MasTrue ($sl['status'] -eq 'fail') '超时仍有 Worker 应失败'
    Assert-MasTrue ($sl['checks']['task_end_detected'] -eq $false) '超时场景不应判定任务结束'
    Assert-MasTrue ($sl['checks']['residual_no_worker'] -eq $false) '超时后残留窗口仍见 Worker'
    Assert-MasTrue (@($sl['issues'] | Where-Object { $_['stage'] -eq 'task-timeout-worker-alive' }).Count -eq 1) '应记录超时问题'

    $never = Invoke-SyntheticScenario -Scenario 'load' -RouteCount 1 -NoWorkerEver -TaskTimeoutSeconds 3
    Assert-MasTrue ($never['Summary']['status'] -eq 'fail') '未观察到 Worker 应失败'
    Assert-MasTrue ($never['Summary']['checks']['worker_observed'] -eq $false -and $never['Summary']['checks']['task_end_detected'] -eq $false) '未观察到 Worker 判定'

    $brokenSession = Invoke-SyntheticScenario -Scenario 'load' -RouteCount 1 -BreakWorkerSession
    Assert-MasTrue ($brokenSession['Summary']['status'] -eq 'fail') 'Worker 会话与 Agent 不一致应失败'
    Assert-MasTrue ($brokenSession['Summary']['checks']['worker_session_matches_agent'] -eq $false) '会话语义不一致检测'

    $disabled = Invoke-SyntheticScenario -Scenario 'disabled' -RouteCount 0
    $sd = $disabled['Summary']
    Assert-MasTrue ($sd['status'] -eq 'pass') 'disabled 基线应通过'
    Assert-MasTrue ($sd['checks']['worker_observed'] -eq $false -and $sd['checks']['residual_applicable'] -eq $false) 'disabled 基线判定'
    Assert-MasTrue ($sd['role_summary']['Controller']['process_count'] -eq 1) 'disabled 仍记录主控进程'

    $idle = Invoke-SyntheticScenario -Scenario 'idle' -RouteCount 0
    $si = $idle['Summary']
    Assert-MasTrue ($si['status'] -eq 'pass') 'idle 基线应通过'
    Assert-MasTrue ($si['checks']['worker_observed'] -eq $false) 'idle 不应有 Worker'
    Assert-MasTrue ($si['role_summary']['Agent']['process_count'] -eq 1) 'idle 记录在线 Agent'

    $load2 = Invoke-SyntheticScenario -Scenario 'load' -RouteCount 2
    $load4 = Invoke-SyntheticScenario -Scenario 'load' -RouteCount 4
    Assert-MasTrue ($load2['Summary']['checks']['route_group_count'] -eq 2) 'load 2 路分组数'
    Assert-MasTrue ($load4['Summary']['checks']['route_group_count'] -eq 4) 'load 4 路分组数'
    Assert-MasTrue ($load2['Summary']['role_summary']['Worker']['peak_sum_private_working_set_bytes'] -eq (360MB)) '2 路 Worker 峰值合计'
    Assert-MasTrue ($load4['Summary']['role_summary']['Worker']['peak_sum_private_working_set_bytes'] -eq (720MB)) '4 路 Worker 峰值合计'

    $comparisonRows = Compare-MasSummaries -Summaries @($s1, $load2['Summary'], $load4['Summary'], $sd, $si)
    Assert-MasTrue ($comparisonRows.Count -eq 5) '对照行数'
    $table = Format-MasComparisonTable -Rows $comparisonRows
    Assert-MasTrue ($table -match 'wPrivMB' -and $table -match 'load') '对照表输出'

    $jsonText = $s1 | ConvertTo-Json -Depth 14
    Assert-MasTrue ($jsonText -notmatch 'SYNTHETIC-PATH-MARKER') '摘要不得包含可执行文件路径'
    Assert-MasTrue ($jsonText -notmatch '"(exe_path|command_line|CommandLine|password|secret|token)"\s*:') '摘要不得包含凭据或命令行字段'
    Assert-MasTrue ($jsonText -notmatch 'S-1-5-21-') '摘要不得包含原始 SID'
    Assert-MasTrue ($jsonText -notmatch 'sid-unknown') '已知 SID 不应被标为未知'
    foreach ($processEntry in @($s1['processes'])) {
        Assert-MasTrue (-not $processEntry.Contains('exe_path')) '进程条目不得持久化路径'
        Assert-MasTrue (-not $processEntry.Contains('owner_sid')) '进程条目不得持久化原始 SID'
    }
    $roundTrip = $jsonText | ConvertFrom-Json
    $roundTripRows = Compare-MasSummaries -Summaries @($roundTrip)
    Assert-MasTrue ($roundTripRows.Count -eq 1 -and $roundTripRows[0]['status'] -eq 'pass') '摘要 JSON 往返对照'

    $tempDir = Join-Path ([IO.Path]::GetTempPath()) ('YomoriMasMeasureSelfTest-' + [Guid]::NewGuid().ToString('N').Substring(0, 10))
    try {
        [void][IO.Directory]::CreateDirectory($tempDir)
        $csvPath = Join-Path $tempDir 'samples.csv'
        $jsonPath = Join-Path $tempDir 'summary.json'
        Write-MasCsv -Path $csvPath -Rows $load1['State'].Rows
        Write-MasSummaryJson -Path $jsonPath -Summary $s1
        $csvLines = @([IO.File]::ReadAllLines($csvPath))
        Assert-MasTrue ($csvLines.Count -eq ($load1['State'].Rows.Count + 1)) 'CSV 行数'
        Assert-MasTrue ($csvLines[0] -eq ($script:CsvColumns -join ',')) 'CSV 表头'
        Assert-MasTrue (($csvLines -join "`n") -notmatch 'SYNTHETIC-PATH-MARKER') 'CSV 不得包含可执行文件路径'
        Assert-MasTrue (($csvLines -join "`n") -notmatch 'S-1-5-21-') 'CSV 不得包含原始 SID'
        $loaded = Get-Content -LiteralPath $jsonPath -Raw -Encoding UTF8 | ConvertFrom-Json
        Assert-MasTrue ($loaded.schema -eq $script:Schema -and $loaded.status -eq 'pass') 'JSON 文件往返'
        $loadedRows = Compare-MasSummaries -Summaries @($loaded)
        Assert-MasTrue ($loadedRows.Count -eq 1) 'JSON 文件对照'

        Write-MasEvidence -Path (Join-Path $tempDir 'evidence.json') -Summary $s1 -SummaryPath $jsonPath -CsvPath $csvPath
        $evidenceCheck = Test-MasEvidenceFiles -SummaryPath $jsonPath
        Assert-MasTrue ($evidenceCheck['evidence_verified'] -eq $true) '证据文件哈希校验'

        $controllerDir = Join-Path $tempDir 'controller'
        $targetADir = Join-Path $tempDir 'target-a'
        $targetBDir = Join-Path $tempDir 'target-b'
        foreach ($dir in @($controllerDir, $targetADir, $targetBDir)) { [void][IO.Directory]::CreateDirectory($dir) }
        $crossController = Invoke-SyntheticScenario -Scenario 'load' -RouteCount 2 -DurationSeconds 3 -HostRole 'controller' -HostLabel 'ctrl' -RunGroup 'cg-1'
        $crossTargetA = Invoke-SyntheticScenario -Scenario 'load' -RouteCount 1 -HostRole 'target' -HostLabel 'tgt-a' -RunGroup 'cg-1'
        $crossTargetB = Invoke-SyntheticScenario -Scenario 'load' -RouteCount 1 -HostRole 'target' -HostLabel 'tgt-b' -RunGroup 'cg-1'
        foreach ($pair in @(
            @{ dir = $controllerDir; run = $crossController },
            @{ dir = $targetADir; run = $crossTargetA },
            @{ dir = $targetBDir; run = $crossTargetB }
        )) {
            $dir = [string]$pair['dir']
            $run = $pair['run']
            $csvFile = Join-Path $dir 'samples.csv'
            $summaryFile = Join-Path $dir 'summary.json'
            Write-MasCsv -Path $csvFile -Rows $run['State'].Rows
            Write-MasSummaryJson -Path $summaryFile -Summary $run['Summary']
            Write-MasEvidence -Path (Join-Path $dir 'evidence.json') -Summary $run['Summary'] -SummaryPath $summaryFile -CsvPath $csvFile
        }
        $crossPaths = @((Join-Path $controllerDir 'summary.json'), (Join-Path $targetADir 'summary.json'), (Join-Path $targetBDir 'summary.json'))
        $auditDir = Join-Path $tempDir 'audit'
        $audit = Invoke-MasCrossMachineAudit -Paths $crossPaths -ExpectedRunGroup 'cg-1' -OutputDirectory $auditDir
        Assert-MasTrue ($audit['status'] -eq 'pass') ('跨机审计应通过，失败项：' + (@($audit['failures']) -join ','))
        Assert-MasTrue ($audit['controller_count'] -eq 1 -and $audit['target_count'] -eq 2) '跨机审计主机计数'
        Assert-MasTrue ($audit['expected_total_routes'] -eq 2 -and $audit['sum_target_active_routes'] -eq 2) '跨机路由汇总'
        Assert-MasTrue ([IO.File]::Exists((Join-Path $auditDir 'cross-machine-audit.json')) -and [IO.File]::Exists((Join-Path $auditDir 'cross-machine-audit.md'))) '跨机审计输出'
        Assert-MasTrue ((Get-Content -LiteralPath (Join-Path $auditDir 'cross-machine-audit.json') -Raw) -notmatch 'SYNTHETIC-PATH-MARKER') '跨机审计不得包含路径标记'

        Add-Content -LiteralPath (Join-Path $targetADir 'samples.csv') -Value 'tampered'
        $tamperedAudit = Invoke-MasCrossMachineAudit -Paths $crossPaths -ExpectedRunGroup 'cg-1'
        Assert-MasTrue ($tamperedAudit['status'] -eq 'fail') '证据被篡改时跨机审计应失败'
        Assert-MasTrue (@($tamperedAudit['failures'] | Where-Object { $_ -match 'evidence-not-verified:tgt-a' }).Count -eq 1) '应指出证据校验失败主机'
    }
    finally {
        if ([IO.Directory]::Exists($tempDir)) {
            try { [IO.Directory]::Delete($tempDir, $true) } catch { }
        }
    }
    Write-Output 'Measure-MasSession self-test: PASS'
}

# -------------------- 入口 --------------------

if ($SelfTest) {
    try {
        Invoke-MasSelfTest
        exit 0
    }
    catch {
        Write-Error ($_.Exception.GetBaseException().ToString() + [Environment]::NewLine + $_.ScriptStackTrace)
        exit 1
    }
}

if (@($AuditPaths).Count -gt 0) {
    $audit = Invoke-MasCrossMachineAudit -Paths $AuditPaths -ExpectedRunGroup $RunGroup -OutputDirectory $OutputDirectory
    Write-Output ('Cross-machine audit {0}: run_group={1} controller={2} targets={3} expected_routes={4} target_active_routes={5}' -f
        $audit['status'], $audit['run_group'], $audit['controller_count'], $audit['target_count'],
        $audit['expected_total_routes'], $audit['sum_target_active_routes'])
    foreach ($failure in @($audit['failures'])) { Write-Output ('FAIL: ' + [string]$failure) }
    foreach ($warning in @($audit['warnings'])) { Write-Warning $warning }
    if (-not [string]::IsNullOrWhiteSpace($OutputDirectory)) {
        Write-Output ('Audit: ' + (Join-Path $OutputDirectory 'cross-machine-audit.json'))
    }
    if ($audit['status'] -ne 'pass') { exit 1 }
    exit 0
}

if (@($ComparePaths).Count -gt 0) {
    $summaries = New-Object System.Collections.Generic.List[object]
    $pathInputs = New-Object System.Collections.Generic.List[string]
    foreach ($pathValue in @($ComparePaths)) {
        foreach ($part in ([string]$pathValue -split '[,;]')) {
            if (-not [string]::IsNullOrWhiteSpace($part)) { $pathInputs.Add($part.Trim()) }
        }
    }
    foreach ($pathValue in $pathInputs) {
        $resolvedPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($pathValue)
        if (-not [IO.File]::Exists($resolvedPath)) { throw "找不到摘要文件：$pathValue" }
        $loaded = [IO.File]::ReadAllText($resolvedPath, [Text.UTF8Encoding]::new($false)) | ConvertFrom-Json
        $summaries.Add($loaded)
    }
    if ($summaries.Count -eq 0) { throw '没有可对照的摘要文件' }
    $rows = Compare-MasSummaries -Summaries (ConvertTo-MasArray $summaries)
    $table = Format-MasComparisonTable -Rows $rows
    Write-Output $table
    if (-not [string]::IsNullOrWhiteSpace($OutputDirectory)) {
        $resolvedOut = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
        [void][IO.Directory]::CreateDirectory($resolvedOut)
        Write-MasSummaryJson -Path (Join-Path $resolvedOut 'comparison.json') -Summary ([ordered]@{ schema = 'yomori.mas.compare.v1'; rows = @($rows) })
        [IO.File]::WriteAllText((Join-Path $resolvedOut 'comparison.md'), ('```text' + [Environment]::NewLine + $table + [Environment]::NewLine + '```' + [Environment]::NewLine), [Text.UTF8Encoding]::new($false))
        Write-Output ('Comparison: ' + (Join-Path $resolvedOut 'comparison.md'))
    }
    exit 0
}

Assert-MasParameters -Scenario $Scenario -RouteCount $RouteCount -DurationSeconds $DurationSeconds `
    -IntervalSeconds $IntervalSeconds -TaskTimeoutSeconds $TaskTimeoutSeconds -ResidualSeconds $ResidualSeconds

$runId = [Guid]::NewGuid().ToString('N').Substring(0, 12)
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $PSScriptRoot ('../tests/build/mas-measure/' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + $runId)
}
$resolvedOutput = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
[void][IO.Directory]::CreateDirectory($resolvedOutput)
$csvPath = Join-Path $resolvedOutput 'samples.csv'
$summaryPath = Join-Path $resolvedOutput 'summary.json'
$evidencePath = Join-Path $resolvedOutput 'evidence.json'

function Resolve-LiveControllerSessionId {
    param([int]$Requested, [string]$ControllerName)
    if ($Requested -gt 0) { return $Requested }
    try {
        $processes = @(Get-CimInstance -ClassName Win32_Process -OperationTimeoutSec 5 -ErrorAction Stop)
        $sessions = @($processes | Where-Object {
            [IO.Path]::GetFileNameWithoutExtension([string]$_.Name) -ieq [IO.Path]::GetFileNameWithoutExtension($ControllerName)
        } | ForEach-Object { [int]$_.SessionId } | Sort-Object -Unique)
        if ($sessions.Count -eq 1) { return [int]$sessions[0] }
    }
    catch { }
    return [int][Diagnostics.Process]::GetCurrentProcess().SessionId
}

function Get-LiveProcessSnapshot {
    $items = @(Get-CimInstance -ClassName Win32_Process -OperationTimeoutSec 5 -ErrorAction Stop)
    $result = New-Object System.Collections.Generic.List[object]
    foreach ($item in $items) {
        $createdTicks = Convert-CimDateToUtcTicks $item.CreationDate
        $result.Add([ordered]@{
            pid = [int]$item.ProcessId
            parent_pid = [int]$item.ParentProcessId
            name = [string]$item.Name
            exe_path = [string]$item.ExecutablePath
            session_id = [int]$item.SessionId
            owner_sid = $null
            created_utc_ticks = $createdTicks
            created_utc = Convert-UtcTicksToIso $createdTicks
        })
    }
    return ,(ConvertTo-MasArray $result)
}

function Get-LivePerfSnapshot {
    param([int[]]$Pids)
    $map = @{}
    $wanted = @{}
    foreach ($pidValue in @($Pids)) {
        if ($pidValue -gt 0) { $wanted[$pidValue] = $true }
    }
    if ($wanted.Count -eq 0) { return $map }
    $cimFailure = $null
    try {
        $items = @(Get-CimInstance -ClassName Win32_PerfRawData_PerfProc_Process -OperationTimeoutSec 5 -ErrorAction Stop)
        foreach ($item in $items) {
            $pidValue = [int]$item.IDProcess
            if (-not $wanted.ContainsKey($pidValue)) { continue }
            $map[$pidValue] = [ordered]@{
                private_working_set_bytes = Convert-NullableInt64 $item.WorkingSetPrivate
                working_set_bytes = Convert-NullableInt64 $item.WorkingSet
                commit_bytes = Convert-NullableInt64 $item.PrivateBytes
                peak_working_set_bytes = Convert-NullableInt64 $item.WorkingSetPeak
                peak_commit_bytes = Convert-NullableInt64 $item.PageFileBytesPeak
                thread_count = Convert-NullableInt32 $item.ThreadCount
                handle_count = Convert-NullableInt32 $item.HandleCount
                source = 'perfproc'
                error = $null
            }
        }
    }
    catch {
        $cimFailure = $_
    }
    foreach ($pidValue in @($wanted.Keys)) {
        if ($map.ContainsKey($pidValue)) { continue }
        if ($null -eq $cimFailure) { continue }
        try {
            $process = Get-Process -Id $pidValue -ErrorAction Stop
            $map[$pidValue] = [ordered]@{
                private_working_set_bytes = $null
                working_set_bytes = [long]$process.WorkingSet64
                commit_bytes = [long]$process.PrivateMemorySize64
                peak_working_set_bytes = [long]$process.PeakWorkingSet64
                peak_commit_bytes = [long]$process.PeakPagedMemorySize64
                thread_count = [int]$process.Threads.Count
                handle_count = [int]$process.HandleCount
                source = 'process-fallback'
                error = ('perfproc-unavailable: ' + $cimFailure.Exception.GetBaseException().Message)
            }
        }
        catch { }
    }
    return $map
}

$resolvedControllerSession = Resolve-LiveControllerSessionId -Requested $ControllerSessionId -ControllerName $ControllerProcessName
$options = New-MasOptions -Scenario $Scenario -RouteCount $RouteCount `
    -ControllerProcessName $ControllerProcessName -AgentProcessNames $AgentProcessNames `
    -ScriptProcessNames $ScriptProcessNames -GameProcessNames $GameProcessNames `
    -ControllerSessionId $resolvedControllerSession -DurationSeconds $DurationSeconds `
    -IntervalSeconds $IntervalSeconds -TaskTimeoutSeconds $TaskTimeoutSeconds `
    -ResidualSeconds $ResidualSeconds -ClassifyWorkerDescendantsAsScript $ClassifyWorkerDescendantsAsScript `
    -HostRole $HostRole -HostLabel $HostLabel -RunGroup $RunGroup

$runStartedUtc = [DateTimeOffset]::UtcNow
$state = New-MasMeasurementState -Options $options -RunStartedUtc $runStartedUtc
$sidCache = @{}
$clock = [Diagnostics.Stopwatch]::StartNew()
$phase = 'active'
$sawWorker = $false
$residualClock = $null
$taskScenario = (($script:TaskScenarios -contains $Scenario) -and ($HostRole -ne 'controller'))

Write-Output ('MAS measurement start: run_id={0} scenario={1} routes={2} host_role={3} host_label={4} run_group={5} controller_session={6} residual_seconds={7}' -f
    $runId, $Scenario, $RouteCount, $HostRole, $options['HostLabel'], $RunGroup, $resolvedControllerSession, $ResidualSeconds)

while ($true) {
    $snapshotStartElapsed = $clock.Elapsed.TotalSeconds
    $snapshotOk = $true
    $resolved = @()
    $perf = @{}
    try {
        $raw = Get-LiveProcessSnapshot
        $resolvedAll = Resolve-MasProcessRoles -Processes $raw -Options $options
        Add-LiveOwnerSid -Processes $resolvedAll -SidCache $sidCache
        $resolved = @($resolvedAll | Where-Object { $script:InterestingRoles -contains $_['role'] })
        $interestingPids = @($resolved | ForEach-Object { [int]$_['pid'] } | Sort-Object -Unique)
        $perf = Get-LivePerfSnapshot -Pids $interestingPids
    }
    catch {
        $snapshotOk = $false
        if ($phase -eq 'residual') { $state.ResidualSnapshotFailures++ }
        $state.SnapshotFailures++
        Add-MasIssue -State $state -Stage 'snapshot-failed' -Detail ('phase={0} elapsed={1:F1}' -f $phase, $snapshotStartElapsed) -Failure $_ -Severity 'error' | Out-Null
    }
    $snapshotDuration = $clock.Elapsed.TotalSeconds - $snapshotStartElapsed
    if ($snapshotDuration -gt [double]$state.MaxSnapshotDurationSeconds) { $state.MaxSnapshotDurationSeconds = $snapshotDuration }
    $sampleUtc = [DateTimeOffset]::UtcNow
    $elapsed = $clock.Elapsed.TotalSeconds
    $residualElapsed = if ($residualClock) { $residualClock.Elapsed.TotalSeconds } else { 0.0 }
    $currentWorkers = @($resolved | Where-Object { $_['role'] -eq 'Worker' })
    $decision = Get-MasPhaseDecision -Scenario $Scenario -Phase $phase -ElapsedSeconds $elapsed `
        -TaskTimeoutSeconds $TaskTimeoutSeconds -DurationSeconds $DurationSeconds `
        -ResidualElapsedSeconds $residualElapsed -ResidualSeconds $ResidualSeconds `
        -SawWorker $sawWorker -CurrentWorkerCount $currentWorkers.Count -SnapshotSucceeded $snapshotOk -HostRole $HostRole
    $wasPhase = $phase
    $phase = [string]$decision['Phase']
    $sawWorker = [bool]$decision['SawWorker']
    if ($wasPhase -eq 'active' -and $phase -eq 'residual') {
        $residualClock = [Diagnostics.Stopwatch]::StartNew()
    }
    Update-MasPhaseTransition -State $state -Decision $decision -TimestampUtc $sampleUtc -ElapsedSeconds $elapsed
    if ($snapshotOk) {
        $residualElapsedForObs = if ($residualClock) { $residualClock.Elapsed.TotalSeconds } else { 0.0 }
        try {
            Add-MasObservation -State $state -Processes $resolved -Perf $perf -TimestampUtc $sampleUtc -ElapsedSeconds $elapsed -Phase $phase -ResidualElapsedSeconds $residualElapsedForObs
        }
        catch {
            $state.SnapshotFailures++
            if ($phase -eq 'residual') { $state.ResidualSnapshotFailures++ }
            Add-MasIssue -State $state -Stage 'observation-failed' -Detail ('phase={0} elapsed={1:F1}' -f $phase, $elapsed) -Failure $_ -Severity 'error' | Out-Null
        }
    }
    if ($decision['Complete']) { break }
    $sleepMs = 0.0
    if ($phase -eq 'active' -and $taskScenario) {
        $remaining = $TaskTimeoutSeconds - $clock.Elapsed.TotalSeconds
        $sleepMs = [Math]::Min([double]$IntervalSeconds * 1000.0, [Math]::Max(0.0, $remaining * 1000.0))
    }
    elseif ($phase -eq 'active') {
        $remaining = $DurationSeconds - $clock.Elapsed.TotalSeconds
        $sleepMs = [Math]::Min([double]$IntervalSeconds * 1000.0, [Math]::Max(0.0, $remaining * 1000.0))
    }
    else {
        $remaining = $ResidualSeconds - $residualClock.Elapsed.TotalSeconds
        $sleepMs = [Math]::Min([double]$IntervalSeconds * 1000.0, [Math]::Max(0.0, $remaining * 1000.0))
    }
    if ($sleepMs -gt 0) { Start-Sleep -Milliseconds ([int][Math]::Ceiling($sleepMs)) }
    else { Start-Sleep -Milliseconds 10 }
}

$finishedUtc = [DateTimeOffset]::UtcNow
if ($null -ne $state.ResidualStartedUtc) { $state.ResidualFinishedUtc = $finishedUtc }
$summary = New-MasSummary -State $state -RunId $runId -RunStartedUtc $runStartedUtc -FinishedUtc $finishedUtc -OutputFiles @($csvPath, $summaryPath)
try {
    Write-MasCsv -Path $csvPath -Rows $state.Rows
    Write-MasSummaryJson -Path $summaryPath -Summary $summary
    Write-MasEvidence -Path $evidencePath -Summary $summary -SummaryPath $summaryPath -CsvPath $csvPath
}
catch {
    Add-MasIssue -State $state -Stage 'write-output' -Detail ('dir={0}' -f $resolvedOutput) -Failure $_ -Severity 'error' | Out-Null
    throw
}
$totalSampleCount = [int]$summary['sampling']['active_samples'] + [int]$summary['sampling']['residual_samples']
Write-Output ('MAS measurement {0}: run_id={1} scenario={2} routes={3} rows={4} samples={5}' -f $summary['status'], $runId, $Scenario, $RouteCount, $state.Rows.Count, $totalSampleCount)
Write-Output ('Checks: worker_observed={0} task_end={1} residual_no_worker={2} residual_seconds={3} route_groups={4} backend={5} target_backend={6}' -f
    $summary['checks']['worker_observed'], $summary['checks']['task_end_detected'], $summary['checks']['residual_no_worker'],
    $summary['residual']['sampled_seconds'], $summary['checks']['route_group_count'],
    $summary['checks']['controller_backend_process_count'], $summary['checks']['target_full_backend_process_count'])
if (@($summary['checks']['critical_failures']).Count -gt 0) {
    Write-Output ('Critical failures: ' + (@($summary['checks']['critical_failures']) -join ', '))
}
foreach ($warning in @($summary['checks']['warnings'])) { Write-Warning $warning }
Write-Output ('Summary: ' + $summaryPath)
Write-Output ('Samples: ' + $csvPath)
Write-Output ('Evidence: ' + $evidencePath)
if ($summary['status'] -ne 'pass') { exit 1 }
