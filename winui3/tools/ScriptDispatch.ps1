# Embedded in the app and agent. Only the host supplies this script.
$ErrorActionPreference = 'Stop'
function Fail([string]$message) { throw "Yomori: $message" }
function Read-Config($file) {
    if ($file.Length -gt 4MB) { Fail '配置过大，请检查配置目录。' }
    try { [IO.File]::ReadAllText($file.FullName) | ConvertFrom-Json -ErrorAction Stop }
    catch { Fail '配置不可读，请等脚本保存完成后重新识别。' }
}
function Require-LocalFile([string]$path) {
    if ($path -notmatch '^[a-zA-Z]:[\\/]' -or $path.Substring(2).Contains(':')) { Fail '请选择执行账户上的本地绝对路径。' }
    $file = Get-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue
    if (!$file -or $file.PSIsContainer -or $file.Extension -notin '.exe','.py','.cmd','.bat') { Fail '入口不存在或类型不支持，请在目标账户重新选择。' }
    for ($item = $file; $item; $item = $parent) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { Fail '入口经过文件系统链接，请直接选择实际路径。' }
        if ($item.PSIsContainer) { $parent = $item.Parent } else { $parent = $item.Directory }
    }
    $file
}
function Add-Option([string]$id,[string]$name) {
    if (!$id -or $id.Length -gt 160 -or $id -match '\p{Cc}' -or $name.Length -gt 180) { Fail '配置标识无效，请检查配置名称。' }
    if ($options.Count -ge 200 -or $options.id -contains $id) { Fail '配置数量超限或标识重复，请检查配置。' }
    $options.Add([ordered]@{id=$id; name=$name})
}
function Find-Profiles {
    $config = Join-Path $root 'config'
    if ($kind -eq 'baah') { $config = Join-Path $root 'BAAH_CONFIGS' }
    if ($kind -eq 'mfaa') { $config = Join-Path $config 'instances' }
    if ($kind -eq 'mfw') { $config = Join-Path $config 'configs' }
    if ($kind -in 'sra','sraCli') { $config = Join-Path ([Environment]::GetFolderPath('ApplicationData')) 'SRA/configs' }
    if ($kind -notin 'baah','mfaa','mxu','nikke','pilot','azurPy','nkasPy','mfw','sra','sraCli','bun') { return }
    if (!(Test-Path -LiteralPath $config -PathType Container)) { return }
    for ($dir = Get-Item -LiteralPath $config; $dir -and $dir.FullName -ne $root; $dir = $dir.Parent) {
        if ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint) { Fail '配置目录是链接，请检查安装路径。' }
    }
    $files = @(Get-ChildItem -LiteralPath $config -Filter '*.json' -File | Sort-Object Name)
    if ($kind -eq 'mxu' -and @($files | Where-Object Name -like 'mxu-*.json').Count -gt 1) { Fail '发现多个 MXU 项目配置，无法唯一确定当前项目，请核对安装目录。' }
    foreach ($f in $files) {
        if ($kind -eq 'mxu' -and $f.Name -notlike 'mxu-*.json') { continue }
        if ($kind -eq 'bun' -and $f.Name -ne 'configurations.json') { continue }
        if ($f.Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }
        switch ($kind) {
            'mxu' {
                $cfg = Read-Config $f
                foreach ($i in $cfg.instances) { if ($i.id -and $i.name) { Add-Option $i.id $i.name } }
                if ($cfg.settings.autoRunOnLaunch -and $cfg.settings.autoStartInstanceId) { $script:autoRun = $true }
            }
            'mfaa' {
                $cfg = Read-Config $f
                $label = $cfg.InstanceName
                if (!$label) { $label = $f.BaseName }
                Add-Option $f.BaseName $label
            }
            'mfw' {
                $cfg = Read-Config $f
                if ($cfg.name) { Add-Option $f.BaseName $cfg.name }
            }
            'bun' {
                $cfg = Read-Config $f
                foreach ($item in $cfg.Configurations) { Add-Option $item.Id $item.Name }
            }
            'baah' { Add-Option $f.Name $f.Name }
            default { if ($f.BaseName -notmatch '^(template|deploy|config)$') { Add-Option $f.BaseName $f.BaseName } }
        }
    }
}
# Parse only literal task rows. Stop at a dynamic expression to avoid shifting the task indices.
function Find-OkTasks {
    foreach ($sub in 'config.py','src/config.py',"data/apps/$($anchor.BaseName)/working/config.py","data/apps/$($anchor.BaseName)/working/src/config.py") {
        $candidate = Join-Path $root $sub
        if (!(Test-Path -LiteralPath $candidate -PathType Leaf)) { continue }
        $f = Require-LocalFile $candidate
        if ($f.Length -gt 1MB) { continue }
        $inside = $false
        foreach ($line in [IO.File]::ReadAllLines($f.FullName)) {
            $row = $line.Trim()
            if (!$inside) {
                if ($row -match '^[''"]onetime_tasks[''"]\s*:\s*\[') { $inside = $true }
                continue
            }
            if (!$row -or $row.StartsWith('#')) { continue }
            if ($row -notmatch '^\[\s*[''"][.a-zA-Z0-9_]+[''"]\s*,\s*[''"]([a-zA-Z0-9_]+)[''"]\s*\]') { break }
            Add-Option ([string]($options.Count + 1)) $Matches[1]
        }
        if ($inside) { return $f }
    }
}
function Get-Target {
    $anchor = Require-LocalFile ([Environment]::ExpandEnvironmentVariables($request.path))
    $script:root = $anchor.DirectoryName
    $script:project = [string]$request.project
    $script:kind = [string]$request.kind
    $script:autoRun = $false
    $script:options = New-Object 'System.Collections.Generic.List[object]'
    $entry = $anchor
    $marker = $null
    $candidates = switch ($kind) {
        'sraCli' { 'SRA-cli.exe'; 'Core/SRA-cli.exe' }
        'baas' { 'baasx.exe' }
        'maaCli' { 'maa.exe' }
        'man' { 'MaaAutoNaruto.exe'; 'MaaAutoNaruto_cli.exe' }
        { $_ -in 'asu','lalc','nkasPy','azurPy' } { '.venv/Scripts/python.exe'; 'venv/Scripts/python.exe'; 'python/python.exe'; 'python.exe' }
    }
    if ($candidates) {
        $found = @($candidates | ForEach-Object { Join-Path $root $_ } | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf })
        if ($request.entry) { $entry = Require-LocalFile $request.entry }
        elseif ($found.Count -eq 1) { $entry = Require-LocalFile $found[0] }
        else { Fail '未找到唯一配套程序，请填写执行账户上配套 CLI 或 python.exe 的完整路径。' }
        if (@($candidates | ForEach-Object { [IO.Path]::GetFileName($_) }) -notcontains $entry.Name) { Fail '配套入口文件名不匹配。' }
        if ($kind -eq 'maaCli' -and $entry.FullName -eq $anchor.FullName) { Fail '请选择独立 maa-cli，不能把参数传给 MAA 图形程序。' }
        if ($kind -eq 'man' -and !(Test-Path -LiteralPath (Join-Path $entry.DirectoryName 'interface.json'))) { Fail '缺少 interface.json，请选择火影 CLI 完整包。' }
        if ($kind -in 'asu','nkasPy','azurPy') {
            $file = 'gui.py'
            if ($kind -eq 'asu') { $file = 'diver.py'; if ($request.profile -eq 'simul') { $file = 'simul.py' } }
            $marker = Require-LocalFile (Join-Path $root $file)
        }
    }
    $version = [string]$entry.VersionInfo.FileVersion
    $detected = switch -Regex ("$($entry.Name) $($entry.VersionInfo.ProductName) $($entry.VersionInfo.OriginalFilename)") {
        'MFAAvalonia' { 'mfaa'; break }
        'mxu' { 'mxu'; break }
        'MFW|FOS.exe' { 'mfw'; break }
    }
    if ($kind -in 'mxu','mfaa','mfw') {
        if ($detected -and $detected -ne $kind) { Fail "实际前端为 $detected，请切换执行方式。" }
        if ($kind -eq 'mfaa' -and ($project -in 'maaqnzl','maaash','maanikki','maayuan' -or ($version -match '^2[.]([0-9]+)[.]' -and [int]$Matches[1] -le 10))) { Fail '此版本未确认支持主动执行。请使用已验证的前端，或保留手动设置。' }
    }
    Find-Profiles
    if ($kind -eq 'oks') { $marker = Find-OkTasks }
    if ($kind -in 'nikke','pilot','sra','zzz','maa' -and $request.launch) {
        if ($anchor.Extension -ne '.exe') { Fail '服务自动启动需要已绑定的 EXE。' }
    }
    if ($kind -eq 'mxu' -and $options.Count -eq 0) { Fail '未找到可验证的 MXU 实例，请先在脚本内保存配置，再选择正确的安装目录。' }
    $id = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $stamp = @($env:COMPUTERNAME,$id,$anchor.FullName,$anchor.LastWriteTimeUtc.Ticks,$entry.FullName,$entry.LastWriteTimeUtc.Ticks,$entry.Length,$version,$marker.FullName,$marker.LastWriteTimeUtc.Ticks,$project,$kind) -join '|'
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $token = [Convert]::ToBase64String($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($stamp))) } finally { $sha.Dispose() }
    [ordered]@{token=$token; entry=$entry.FullName; version=$version; detected=$detected; profiles=$options.ToArray(); autoRun=$autoRun}
}
function Resolve-Command {
    $p = [string]$request.profile
    if ($p.Length -gt 160 -or $p -match '[\p{Cc}"/\\]|^-' -or $p -in '.','..') { Fail '配置名称包含不支持的字符。' }
    if ($kind -notin 'man','zzz','mfw','mfaa' -and !$p.Trim()) { Fail '请选择配置或任务。' }
    if ((($options.Count -and $kind -ne 'oks') -or $request.selected -or $kind -eq 'baah') -and $p -and $options.id -cnotcontains $p) { Fail '选定配置已变更，请重新识别。' }
    # MXU stores IDs but --instance resolves by display name only. Never let it fall back to another instance.
    if ($kind -eq 'mxu' -and $options.Count) {
        $p = ($options | Where-Object { $_.id -ceq $p }).name
        if (!$p -or @($options | Where-Object { $_.name -ceq $p }).Count -ne 1 -or $p -match '[\p{Cc}"\\]|^-') {
            Fail 'MXU 只能按唯一名称执行，请先修改重名或无效的实例名称。'
        }
        if ($request.resolvedName -and $request.resolvedName -cne $p) { Fail '实例已改名，请重新核对执行目标。' }
        $target.resolvedName = $p
    }
    $quoted = '"' + $p + '"'
    $quit = if ($request.quit) { ' -q' } else { '' }
    switch ($kind) {
        { $_ -in 'mxu','mfaa','bun' } {
            if ($p) { return "--autostart -i $quoted$quit" }
            return "--autostart$quit"
        }
        'mfw' {
            $command = '--direct-run'
            if ($request.reuse) { $command += ' --reuse-existing' }
            if ($p) { $command += " --config-id $quoted" }
            return $command
        }
        'baah' { return $quoted }
        'oks' {
            if ($p -notmatch '^[1-9][0-9]{0,2}$') { Fail '请选择从 1 开始的任务序号。' }
            if ($request.quit) { return "-t $p -e" }; return "-t $p"
        }
        'sraCli' { if ($p -notmatch '^[\p{L}\p{N}_.-]+$') { Fail 'SRA 配置名不能包含命令分隔符或空格。' }; return ('-e "task run ' + $p + ' + exit"') }
        'maaCli' { return "run $quoted" }
        'baas' { return "--yes run $quoted" }
        'man' { return '-d' }
        'asu' { if ($p -notin 'simul','diver') { Fail '请选择玩法。' }; return "$p.py" }
        'lalc' { return "-m lalc run $quoted" }
        { $_ -in 'azurPy','nkasPy' } { return "gui.py --run $quoted" }
        { $_ -in 'nikke','pilot','zzz','sra','maa' } { return '' }
        default { Fail '未知执行方式，请更新应用和代理。' }
    }
}

# Fixed loopback endpoints. Refuse a listener outside the selected installation/session.
function Confirm-Owner([int]$localPort, [int]$remotePort = 0) {
    $socket = if ($remotePort) {
        Get-NetTCPConnection -LocalPort $localPort -RemotePort $remotePort -State Established -ErrorAction SilentlyContinue
    } else { Get-NetTCPConnection -LocalPort $localPort -State Listen -ErrorAction SilentlyContinue }
    $owners = @($socket | Where-Object { $_.LocalAddress -in '127.0.0.1','0.0.0.0','::','::ffff:127.0.0.1' } | Select-Object -ExpandProperty OwningProcess -Unique)
    if (!$owners.Count) { return $false }
    if ($owners.Count -ne 1) { Fail '服务端口归属不明确，请更换独立端口。' }
    $proc = Get-Process -Id $owners[0] -ErrorAction Stop
    if (!$proc.Path -or $proc.SessionId -ne [Diagnostics.Process]::GetCurrentProcess().SessionId -or !$proc.Path.StartsWith(($root.TrimEnd([char]92) + [char]92),[StringComparison]::OrdinalIgnoreCase)) {
        Fail '端口不属于当前会话的脚本目录，请检查服务、端口和脚本路径。'
    }
    return $true
}
function Invoke-Maa {
    if ($profile -notmatch '^[a-zA-Z0-9_-]{1,100}$' -or $request.task -notin 'LinkStart','LinkStart-Combat','LinkStart-Recruiting','LinkStart-Base','LinkStart-Mall','LinkStart-Mission','LinkStart-WakeUp','LinkStart-AutoRoguelike') { Fail '请填写 MAA 用户标识符并选择允许的任务。' }
    $server = New-Object Net.HttpListener
    $server.Prefixes.Add("$base/maa/")
    $taskId = [guid]::NewGuid().ToString()
    $device = $null
    try {
        $server.Start()
        Start-ServiceHost
        $timer = [Diagnostics.Stopwatch]::StartNew()
        while ($true) {
            $wait = $server.GetContextAsync()
            if (!$device -and ($timer.ElapsedMilliseconds -ge 60000 -or !$wait.Wait([int](60000 - [Math]::Min(60000L,$timer.ElapsedMilliseconds))))) { Fail '60 秒内未收到匹配的 MAA 轮询，请核对端点与用户标识。' }
            $ctx = $wait.GetAwaiter().GetResult()
            $q = $ctx.Request
            $response = $ctx.Response
            try {
                if ($q.HttpMethod -ne 'POST' -or $q.ContentLength64 -lt 1 -or $q.ContentLength64 -gt 65536 -or !(Confirm-Owner $q.RemoteEndPoint.Port $port)) { $response.StatusCode = 403; continue }
                $body = (New-Object IO.StreamReader($q.InputStream)).ReadToEnd() | ConvertFrom-Json
                if ($body.user -cne $profile -or !$body.device -or ($device -and $device -cne $body.device)) { $response.StatusCode = 403; continue }
                $reply = @{tasks=@()}
                if ($q.Url.AbsolutePath -eq '/maa/getTask' -and !$device) {
                    $device = $body.device
                    $reply.tasks = @(@{id=$taskId;type=$request.task})
                    $script:sent = $true
                } elseif ($q.Url.AbsolutePath -eq '/maa/report' -and $device -and $body.task -ceq $taskId) {
                    if ($body.status -ne 'SUCCESS') { Fail 'MAA 报告执行失败。' }
                    return 'MAA 已返回 SUCCESS，请以脚本日志核对游戏结果。'
                }
                $bytes = [Text.Encoding]::UTF8.GetBytes(($reply | ConvertTo-Json -Depth 6 -Compress))
                $response.ContentType = 'application/json'
                $response.ContentLength64 = $bytes.Length
                $response.OutputStream.Write($bytes,0,$bytes.Length)
            } finally { $response.Close() }
        }
    } finally { $server.Close() }
}
function Open-Http($path, $payload, [int]$timeout = 10000) {
    $web = [Net.HttpWebRequest]::Create("$base$path")
    $web.Proxy = $null
    $web.AllowAutoRedirect = $false
    $web.Timeout = $timeout
    $web.ReadWriteTimeout = $timeout
    $web.Accept = 'application/json, text/event-stream'
    if ($session) { $web.Headers['Mcp-Session-Id'] = $session }
    if ($protocol) { $web.Headers['MCP-Protocol-Version'] = $protocol }
    if ($auth) { $web.Headers['Authorization'] = 'Bearer ' + $auth }
    if ($null -ne $payload) {
        $web.Method = 'POST'
        $web.ContentType = 'application/json; charset=utf-8'
        $bytes = [Text.Encoding]::UTF8.GetBytes(($payload | ConvertTo-Json -Compress -Depth 12))
        $web.ContentLength = $bytes.Length
        $stream = $web.GetRequestStream()
        try { $stream.Write($bytes,0,$bytes.Length) } finally { $stream.Dispose() }
    }
    $resp = $web.GetResponse()
    if ([int]$resp.StatusCode -ge 300 -or $resp.ContentLength -gt 2MB) { $resp.Dispose(); Fail '服务返回重定向或响应过大。' }
    return $resp
}
function Read-Json($resp) {
    $reader = New-Object IO.StreamReader($resp.GetResponseStream())
    try {
        $buffer = New-Object char[] 1048577
        $n = $reader.ReadBlock($buffer,0,$buffer.Length)
        if ($n -eq $buffer.Length) { Fail '服务响应过大。' }
        if ($n) { (-join $buffer[0..($n-1)]) | ConvertFrom-Json }
    } finally { $reader.Dispose(); $resp.Dispose() }
}
function Get-NikkeState {
    $items = @(Read-Json (Open-Http '/api/instances' $null) | ForEach-Object { $_ } | Where-Object { $_.name -ceq $profile })
    if ($items.Count -ne 1 -or $null -eq $items[0].state) { Fail 'NIKKE 实例不存在或状态不可读。' }
    [int]$items[0].state
}
function Invoke-Nikke {
    if ($profile -eq 'all') { Fail '禁止批量启动全部实例，请指定单个实例。' }
    if ((Get-NikkeState) -ne 2) { Fail '实例忙碌或异常，请先检查 NIKKE 状态。' }
    $path = '/api/' + [Uri]::EscapeDataString($profile)
    if ($request.task) {
        if ($request.task -notmatch '^[A-Za-z0-9_-]+$') { Fail '工具 ID 无效。' }
        $path += '/tool/' + $request.task
    }
    if ($cancelEvent.WaitOne(0)) { Fail '已取消派发。' }
    $script:sent = $true
    $answer = Read-Json (Open-Http ($path + '/start') @{})
    if ($answer.status -eq 'error') { Fail 'NIKKE 拒绝启动。' }
    $seen = $false
    for ($i=0; $true; $i++) {
        Start-Sleep -Milliseconds 900
        $state = Get-NikkeState
        if ($state -eq 1) { $seen = $true }
        elseif ($state -ne 2) { Fail 'NIKKE 实例异常退出。' }
        elseif ($seen) { return 'NIKKE 实例运行后已停止，具体结果请核对脚本日志。' }
        elseif ($i -gt 30) { Fail '未确认 NIKKE 开始，结果未知，请检查脚本日志。' }
    }
}
function Read-Event($reader) {
    for ($i=0; $i -lt 256; $i++) {
        $line = $reader.ReadLine()
        if ($null -eq $line -or $line.Length -gt 1048576) { Fail 'MCP 事件流中断或超限。' }
        if ($line.StartsWith('data:')) { return $line.Substring(5).Trim() }
    }
    Fail 'MCP 未返回有效事件。'
}
function Invoke-Rpc($method,$params,[int]$limit = 10000) {
    $rpc = @{jsonrpc='2.0';method=$method;params=$params}
    $notify = $method -eq 'notifications/initialized'
    if (!$notify) { $rpc.id = [guid]::NewGuid().ToString('N') }
    $resp = Open-Http $endpoint $rpc $limit
    try {
        if ($resp.Headers['Mcp-Session-Id']) { $script:session = $resp.Headers['Mcp-Session-Id'] }
        if ($notify) { return }
        if ($events) { $reader = $events }
        elseif ($resp.ContentType -like 'text/event-stream*') { $reader = New-Object IO.StreamReader($resp.GetResponseStream()) }
        else { $reader = $null }
        if ($reader) {
            do { $obj = Read-Event $reader | ConvertFrom-Json } while (!$obj.id)
        } else { $obj = Read-Json $resp }
        if ($obj.id -cne $rpc.id -or $obj.error -or !$obj.result) { Fail 'MCP 返回错误或请求 ID 不符，请检查服务权限和版本。' }
        return $obj.result
    } finally { $resp.Dispose() }
}
function Invoke-Tool($name,$values,[int]$limit = 10000) {
    $tool = @($tools | Where-Object { $_.name -ceq $name })
    if ($tool.Count -ne 1 -or $tool[0].inputSchema.type -ne 'object') { Fail "MCP 缺少兼容工具 $name。" }
    $schema = $tool[0].inputSchema
    foreach ($field in $schema.required) { if (!$values.ContainsKey($field)) { Fail 'MCP 工具必填项已变化。' } }
    foreach ($field in $values.Keys) { if ($field -notin $schema.properties.PSObject.Properties.Name) { Fail 'MCP 工具参数不匹配。' } }
    if ($cancelEvent.WaitOne(0) -and $name -notin 'sra_task_status','sra_task_stop') { Fail '已取消派发。' }
    if ($name -in 'sra_task_single','sra_task_run','run_one_dragon','run_standalone_app','azurpilot_start_instance') { $script:sent = $true }
    $result = Invoke-Rpc 'tools/call' @{name=$name;arguments=$values} $limit
    if ($result.isError) { Fail "MCP 工具 $name 执行失败，请查看脚本日志。" }
    if ($result.structuredContent) { return $result.structuredContent }
    $value = [string]$result.content[0].text
    if ($value.TrimStart().StartsWith('{')) { return ($value | ConvertFrom-Json) }
    return $value
}
function Invoke-Mcp {
    $endpoint = '/mcp'
    $events = $null
    if ($kind -eq 'pilot') {
        $path = '/sse'
        if ($auth) { $path += '?key=' + [Uri]::EscapeDataString($auth) }
        $stream = Open-Http $path $null
        $events = New-Object IO.StreamReader($stream.GetResponseStream())
        $endpoint = Read-Event $events
        if ($endpoint -notmatch '^/mcp/messages/?[?]session_id=[a-f0-9-]+$') { Fail 'AzurPilot SSE 端点不匹配。' }
    }
    try {
        $hello = Invoke-Rpc 'initialize' @{protocolVersion='2025-03-26'; capabilities=@{};clientInfo=@{name='Yomori';version='1.0'}}
        if ($hello.protocolVersion -notin '2024-11-05','2025-03-26','2025-06-18','2025-11-25') { Fail 'MCP 协议版本不兼容。' }
        $script:protocol = $hello.protocolVersion
        Invoke-Rpc 'notifications/initialized' @{}
        $tools = (Invoke-Rpc 'tools/list' @{}).tools
        switch ($kind) {
            'sra' {
                if ($profile -match '\s') { Fail 'SRA 会将空格拆成多个配置，请重命名。' }
                $before = (Invoke-Tool 'sra_task_status' @{}).data
                if ($before.status -notin 'idle','completed','stopped','failed') { Fail 'SRA 正在运行或状态未知。' }
                if ($request.task) { $ack = Invoke-Tool 'sra_task_single' @{task=$request.task;configName=$profile} }
                else { $ack = Invoke-Tool 'sra_task_run' @{configNames=$profile} }
                if ($ack -notlike 'Successfully started*') { Fail 'SRA 未确认受理。' }
                $runId = $null
                for ($i=0; $true; $i++) {
                    Start-Sleep -Milliseconds 900
                    $state = (Invoke-Tool 'sra_task_status' @{}).data
                    if (!$state.session_id -or $state.session_id -eq $before.session_id) {
                        if ($i -gt 30 -or $runId) { Fail 'SRA 运行标识无法确认。' }; continue
                    }
                    $match = if ($request.task) { $state.mode -eq 'single' -and $state.unit -ceq $request.task } else { $profile -cin $state.configs }
                    if (!$match -or ($runId -and $state.session_id -ne $runId)) { Fail 'SRA 运行目标发生变化。' }
                    $runId = $state.session_id
                    if ($state.status -eq 'running' -and $cancelEvent.WaitOne(0)) {
                        $current = (Invoke-Tool 'sra_task_status' @{}).data
                        if ($current.session_id -ceq $runId -and $current.status -eq 'running') {
                            [void](Invoke-Tool 'sra_task_stop' @{})
                        }
                        Fail '已取消等待，请在 SRA 中核对停止结果。'
                    }
                    if ($state.status -eq 'completed') { return 'SRA 已完成指定配置。' }
                    if ($state.status -ne 'running') { Fail 'SRA 任务停止或失败。' }
                }
            }
            'zzz' {
                if ($profile) { $result = Invoke-Tool 'run_standalone_app' @{app_id=$profile;block=$true} -1 }
                else { $result = Invoke-Tool 'run_one_dragon' @{block=$true} -1 }
                if ($result.success -ne $true) { Fail '一条龙未返回成功结果。' }
                return '绝区零任务已完成。'
            }
            'pilot' {
                $state = Invoke-Tool 'azurpilot_get_context' @{instance=$profile}
                if ($state.instance_status -ne 'stopped') { Fail 'AzurPilot 实例忙碌或状态不明确。' }
                $result = Invoke-Tool 'azurpilot_start_instance' @{instance=$profile;request_id=[guid]::NewGuid().ToString('N')}
                if ($result.instance -cne $profile -or $result.instance_status -ne 'running') { Fail 'AzurPilot 未确认实例启动。' }
                return 'AzurPilot 实例已启动，本任务仅控制实例启动，不代表日常完成。'
            }
        }
    } finally { if ($events) { $events.Dispose(); $stream.Dispose() } }
}
function Start-ServiceHost {
    if (!$request.launch) { return }
    $exe = Require-LocalFile $target.entry
    if ($exe.Extension -ne '.exe') { Fail '只允许从已绑定的程序启动服务。' }
    foreach ($process in Get-Process -Name $exe.BaseName -ErrorAction SilentlyContinue) {
        if ($process.SessionId -eq [Diagnostics.Process]::GetCurrentProcess().SessionId -and $process.Path -eq $exe.FullName) { return }
    }
    $info = New-Object Diagnostics.ProcessStartInfo
    $info.FileName = $exe.FullName
    $info.WorkingDirectory = $exe.DirectoryName
    $info.UseShellExecute = $true
    $child = [Diagnostics.Process]::Start($info)
    if ($child) { $child.Dispose() }
}
function Invoke-Service {
    $port = [int]$request.port
    if ($port -lt 1024 -or $port -gt 65535) { Fail '服务端口必须为 1024 至 65535。' }
    $base = "http://127.0.0.1:$port"
    $profile = [string]$request.profile
    $script:session = $null
    $script:protocol = $null
    if ($kind -eq 'maa') { return Invoke-Maa }
    $auth = $null
    if ($request.credential) {
        try {
            $vault = [Windows.Security.Credentials.PasswordVault,Windows.Security.Credentials,ContentType=WindowsRuntime]::new()
            $record = $vault.Retrieve("Yomori/$kind/$port", 'local')
            $record.RetrievePassword()
            $auth = $record.Password
            if (!$auth) { Fail '没有凭据。' }
        } catch { Fail '无法读取执行账户的服务凭据，请检查 Windows 凭据保管库。' }
    }
    $deadline = [DateTime]::UtcNow.AddSeconds(60)
    if (!(Confirm-Owner $port)) { Start-ServiceHost }
    while (!(Confirm-Owner $port)) {
        if ([DateTime]::UtcNow -gt $deadline) { Fail '服务未就绪，请在目标账户开启对应的本地服务并核对端口。' }
        Start-Sleep -Milliseconds 800
    }
    if ($kind -eq 'nikke') { return Invoke-Nikke }
    return Invoke-Mcp
}
function Reserve-Attempt {
    if (!$packet.attempt) { return }
    $folder = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Yomori/dispatch'
    [void][IO.Directory]::CreateDirectory($folder)
    $hash = [Security.Cryptography.SHA256]::Create()
    try { $key = [BitConverter]::ToString($hash.ComputeHash([Text.Encoding]::UTF8.GetBytes([string]$packet.attempt))).Replace('-','') }
    finally { $hash.Dispose() }
    $record = Join-Path $folder ($key + '.sent')
    try { [IO.File]::Open($record, 'CreateNew', 'Write', 'None').Dispose() }
    catch { Fail '本次派发已经登记或登记失败，请先核实原任务状态。' }
    Get-ChildItem -LiteralPath $folder -File -Filter '*.sent' -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -match '^[A-F0-9]{64}[.]sent$' -and $_.LastWriteTimeUtc -lt [DateTime]::UtcNow.AddDays(-7) } |
        Select-Object -First 10 | ForEach-Object { Remove-Item -LiteralPath $_.FullName -ErrorAction SilentlyContinue }
}
function Invoke-Dispatch {
    $target = Get-Target
    if ($operation -eq 'probe') {
        if ($request.preview) {
            if ($kind -notin 'nikke','maa','sra','zzz','pilot' -and $target.entry -notlike '*.exe' -and !($kind -eq 'oks' -and $target.entry -like '*ok-ap.cmd')) { Fail '此执行方式需要 EXE 入口。' }
            if ($request.token -cne $target.token) { Fail '入口或账户发生变化，请重新读取。' }
            $target.arguments = Resolve-Command
            if ($kind -eq 'maa' -and ($request.task -notin 'LinkStart','LinkStart-Combat','LinkStart-Recruiting','LinkStart-Base','LinkStart-Mall','LinkStart-Mission','LinkStart-WakeUp','LinkStart-AutoRoguelike' -or $request.profile -notmatch '^[A-Za-z0-9_-]{1,100}$')) { Fail '请检查 MAA 标识符和任务类型。' }
            if ($kind -eq 'nikke' -and ($request.profile -eq 'all' -or ($request.task -and $request.task -notmatch '^[A-Za-z0-9_-]+$'))) { Fail '请指定一个实例和有效的工具 ID。' }
            if ($kind -eq 'sra' -and $request.profile -match '\s') { Fail 'SRA 实例名称不能包含空白字符。' }
        }
        return $target
    }
    if ($request.schema -ne 1 -or $request.token -cne $target.token) { Fail '目标账户、安装文件或版本已变化，请重新识别并保存。' }
    $command = Resolve-Command
    Reserve-Attempt
    if ($kind -eq 'mxu' -and $request.resolvedName -and !$options.Count) { Fail '无法再次读取 MXU 配置，请检查安装目录。' }
    if ($request.service -ne ($kind -in 'nikke','maa','sra','zzz','pilot') -and $null -ne $request.service) { Fail '执行类型不匹配，请重新绑定。' }
    if ($kind -in 'nikke','maa','sra','zzz','pilot') {
        if ($operation -ne 'run') { Fail '不允许在探测时启动服务任务。' }
        return @{message=(Invoke-Service)}
    }
    if ($target.entry -notlike '*.exe' -and !($kind -eq 'oks' -and $target.entry -like '*ok-ap.cmd')) { Fail '此方式需要对应的 EXE 入口。' }
    if ($kind -eq 'man') { $script:root = Split-Path $target.entry }
    return @{entry=$target.entry;arguments=$command;directory=$root}
}
try {
    $cancelEvent = [Threading.EventWaitHandle]::new($false,[Threading.EventResetMode]::ManualReset,"Yomori.Dispatch.$PID")
    $result = Invoke-Dispatch
    $result | ConvertTo-Json -Depth 8 -Compress
} catch {
    $reason = '探测或服务请求失败，请检查运行账户、服务权限、端口和日志。'
    if ($_.Exception.Message.StartsWith('Yomori: ')) { $reason = $_.Exception.Message.Substring(8) }
    if ($sent) { $reason += ' 已发送执行请求，未自动重试，请核实实际运行状态。' }
    @{error=$reason} | ConvertTo-Json -Compress
}
