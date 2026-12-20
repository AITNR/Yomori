[CmdletBinding()]
param(
    [ValidateSet('Build', 'Test')]
    [string] $Mode,

    [string[]] $Filter = @(),

    [switch] $Ignored
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$script:ExistingFilters = @(
    'mas::tests::',
    'mas_transport::tests::',
    'mas_assets::tests::',
    'zip_safe::tests::',
    'mas_downloads::tests::'
)

function Resolve-RepositoryRoot {
    $root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
    $manifest = Join-Path $root 'winui3/agent-rs/Cargo.toml'
    if (-not (Test-Path -LiteralPath $manifest -PathType Leaf)) {
        throw "找不到 winui3/agent-rs/Cargo.toml：$manifest"
    }
    return $root
}

function Get-MapValue {
    param(
        $Map,
        [string] $Key
    )
    if ($Map -is [Collections.IDictionary] -and $Map.Contains($Key)) {
        return $Map[$Key]
    }
    return $null
}

function Get-CargoTargetDirectory {
    param([string] $RepositoryRoot)
    $configured = $env:CARGO_TARGET_DIR
    if (-not [string]::IsNullOrWhiteSpace($configured)) {
        $target = if ([IO.Path]::IsPathFullyQualified($configured)) {
            $configured
        } else {
            Join-Path $RepositoryRoot $configured
        }
    } else {
        $target = Join-Path $RepositoryRoot 'winui3/agent-rs/target'
    }
    return [IO.Path]::GetFullPath($target)
}

function Get-CargoCommand {
    $command = Get-Command cargo -CommandType Application -ErrorAction SilentlyContinue |
        Select-Object -First 1
    if ($null -eq $command -or [string]::IsNullOrWhiteSpace($command.Source)) {
        throw '未找到 cargo 可执行文件。'
    }
    return $command.Source
}

function Invoke-ExternalProcess {
    param(
        [Parameter(Mandatory = $true)][string] $FilePath,
        [string[]] $ArgumentList = @(),
        [Parameter(Mandatory = $true)][string] $WorkingDirectory
    )
    if (-not (Test-Path -LiteralPath $WorkingDirectory -PathType Container)) {
        throw "工作目录不存在：$WorkingDirectory"
    }

    $startInfo = [Diagnostics.ProcessStartInfo]::new()
    $startInfo.FileName = $FilePath
    $startInfo.WorkingDirectory = $WorkingDirectory
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $startInfo.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
    $startInfo.StandardErrorEncoding = [Text.UTF8Encoding]::new($false)
    foreach ($argument in $ArgumentList) {
        [void]$startInfo.ArgumentList.Add($argument)
    }

    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $startInfo
    try {
        if (-not $process.Start()) {
            throw "无法启动进程：$FilePath"
        }
        $stdoutTask = $process.StandardOutput.ReadToEndAsync()
        $stderrTask = $process.StandardError.ReadToEndAsync()
        $process.WaitForExit()
        $stdout = $stdoutTask.GetAwaiter().GetResult()
        $stderr = $stderrTask.GetAwaiter().GetResult()
        return [pscustomobject]@{
            ExitCode = $process.ExitCode
            StdOut = $stdout
            StdErr = $stderr
        }
    } finally {
        $process.Dispose()
    }
}

function Invoke-CargoTestBuild {
    param([Parameter(Mandatory = $true)][string] $RepositoryRoot)
    $cargo = Get-CargoCommand
    $arguments = @(
        'test',
        '--locked',
        '--manifest-path',
        'winui3/agent-rs/Cargo.toml',
        '--lib',
        '--no-run',
        '--message-format=json'
    )

    [Console]::Out.WriteLine('[mas-ci] 编译 Rust 测试产物（cargo test --no-run）')
    $result = Invoke-ExternalProcess -FilePath $cargo -ArgumentList $arguments -WorkingDirectory $RepositoryRoot
    if ($result.StdErr.Length -gt 0) {
        [Console]::Error.Write($result.StdErr)
    }
    if ($result.ExitCode -ne 0) {
        if ($result.StdOut.Length -gt 0) {
            [Console]::Error.Write($result.StdOut)
        }
        [Console]::Error.WriteLine("[mas-ci] cargo test --no-run 失败，退出码=$($result.ExitCode)")
        exit $result.ExitCode
    }
    return $result.StdOut
}

function Get-CargoTestExecutable {
    param(
        [AllowEmptyString()][string] $BuildOutput,
        [Parameter(Mandatory = $true)][string] $RepositoryRoot
    )

    $manifest = [IO.Path]::GetFullPath((Join-Path $RepositoryRoot 'winui3/agent-rs/Cargo.toml'))
    $artifacts = [Collections.Generic.List[object]]::new()
    $lineNumber = 0
    foreach ($line in ($BuildOutput -split "`r?`n")) {
        ++$lineNumber
        if ([string]::IsNullOrWhiteSpace($line)) {
            continue
        }
        if ($lineNumber -eq 1) {
            $line = $line.TrimStart([char]0xFEFF)
        }
        try {
            $record = $line | ConvertFrom-Json -AsHashtable -Depth 64
        } catch {
            throw "cargo JSON 第 $lineNumber 行解析失败：$($_.Exception.Message)"
        }

        $reason = Get-MapValue $record 'reason'
        if ($reason -eq 'compiler-message') {
            $compilerMessage = Get-MapValue $record 'message'
            $rendered = Get-MapValue $compilerMessage 'rendered'
            if ($rendered -is [string] -and $rendered.Length -gt 0) {
                [Console]::Error.Write($rendered)
            }
            continue
        }
        if ($reason -ne 'compiler-artifact') {
            continue
        }

        $profile = Get-MapValue $record 'profile'
        $profileTest = Get-MapValue $profile 'test'
        if ($profileTest -isnot [bool] -or -not $profileTest) {
            continue
        }
        $target = Get-MapValue $record 'target'
        $kinds = @(Get-MapValue $target 'kind')
        if (-not ($kinds -contains 'lib')) {
            continue
        }

        $executableValue = Get-MapValue $record 'executable'
        if ($executableValue -isnot [string] -or [string]::IsNullOrWhiteSpace($executableValue)) {
            continue
        }
        $artifactManifestValue = Get-MapValue $record 'manifest_path'
        if ($artifactManifestValue -isnot [string] -or [string]::IsNullOrWhiteSpace($artifactManifestValue)) {
            continue
        }
        $artifactManifest = if ([IO.Path]::IsPathFullyQualified($artifactManifestValue)) {
            [IO.Path]::GetFullPath($artifactManifestValue)
        } else {
            [IO.Path]::GetFullPath((Join-Path $RepositoryRoot $artifactManifestValue))
        }
        if (-not [string]::Equals($artifactManifest, $manifest, [StringComparison]::OrdinalIgnoreCase)) {
            continue
        }
        $artifacts.Add($record)
    }

    if ($artifacts.Count -ne 1) {
        throw "期望唯一测试产物，实际匹配 $($artifacts.Count) 个。"
    }

    $executable = [string](Get-MapValue $artifacts[0] 'executable')
    if ($executable.IndexOfAny([char[]]@("`r", "`n", [char]0)) -ge 0) {
        throw '测试产物路径包含非法字符。'
    }
    if (-not [IO.Path]::IsPathFullyQualified($executable)) {
        throw "测试产物路径不是绝对路径：$executable"
    }
    $fullExecutable = [IO.Path]::GetFullPath($executable)
    $targetDirectory = Get-CargoTargetDirectory $RepositoryRoot
    $targetPrefix = $targetDirectory.TrimEnd(
        [IO.Path]::DirectorySeparatorChar,
        [IO.Path]::AltDirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    if (-not $fullExecutable.StartsWith($targetPrefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw "测试产物不在本次 Cargo target 目录内：$fullExecutable（target：$targetDirectory）"
    }
    if (-not (Test-Path -LiteralPath $fullExecutable -PathType Leaf)) {
        throw "测试产物不存在：$fullExecutable"
    }

    [Console]::Out.WriteLine("[mas-ci] 已解析唯一测试产物：$fullExecutable")
    return $fullExecutable
}

function Get-GitHubEnvironmentFile {
    $value = $env:GITHUB_ENV
    if ([string]::IsNullOrWhiteSpace($value)) {
        throw 'Build 模式需要 GITHUB_ENV 环境变量。'
    }
    $path = [IO.Path]::GetFullPath($value)
    $parent = [IO.Path]::GetDirectoryName($path)
    if ([string]::IsNullOrEmpty($parent) -or -not (Test-Path -LiteralPath $parent -PathType Container)) {
        throw "GITHUB_ENV 所在目录不存在：$path"
    }
    return $path
}

function Write-GitHubEnvironmentValue {
    param(
        [Parameter(Mandatory = $true)][string] $Path,
        [Parameter(Mandatory = $true)][string] $Name,
        [Parameter(Mandatory = $true)][string] $Value
    )
    if ($Value.IndexOfAny([char[]]@("`r", "`n", [char]0)) -ge 0) {
        throw "$Name 的值包含非法换行或空字符，无法写入 GITHUB_ENV。"
    }
    [IO.File]::AppendAllText($Path, "$Name=$Value`n", [Text.UTF8Encoding]::new($false))
}

function Get-ExecutedTestCount {
    param(
        [AllowEmptyString()][string] $Output,
        [Parameter(Mandatory = $true)][string] $Filter
    )

    $pattern = '(?m)^test result: (ok|FAILED)\.\s+(\d+)\s+passed;\s+(\d+)\s+failed;'
    $summaryMatches = [regex]::Matches($Output, $pattern)
    if ($summaryMatches.Count -eq 0) {
        throw "过滤条件 '$Filter' 的输出中没有测试结果摘要。"
    }
    $summary = $summaryMatches[$summaryMatches.Count - 1]
    $status = $summary.Groups[1].Value
    $passed = [int]$summary.Groups[2].Value
    $failed = [int]$summary.Groups[3].Value
    if ($status -ne 'ok' -or $failed -ne 0) {
        throw "过滤条件 '$Filter' 的测试摘要报告失败。"
    }
    if ($passed -le 0) {
        throw "过滤条件 '$Filter' 未执行任何测试。"
    }
    return $passed
}

function Invoke-CargoTestBinary {
    param(
        [Parameter(Mandatory = $true)][string] $ExecutablePath,
        [Parameter(Mandatory = $true)][string] $Filter,
        [Parameter(Mandatory = $true)][string] $WorkingDirectory,
        [switch] $Ignored
    )

    $arguments = [Collections.Generic.List[string]]::new()
    $arguments.Add($Filter)
    if ($Ignored) {
        $arguments.Add('--ignored')
        $arguments.Add('--nocapture')
        $arguments.Add('--test-threads=1')
    }

    [Console]::Out.WriteLine("[mas-ci] 运行测试：filter=$Filter ignored=$([bool]$Ignored)")
    $result = Invoke-ExternalProcess -FilePath $ExecutablePath -ArgumentList $arguments.ToArray() `
        -WorkingDirectory $WorkingDirectory
    if ($result.StdOut.Length -gt 0) {
        [Console]::Out.Write($result.StdOut)
    }
    if ($result.StdErr.Length -gt 0) {
        [Console]::Error.Write($result.StdErr)
    }
    if ($result.ExitCode -ne 0) {
        [Console]::Error.WriteLine("[mas-ci] 测试失败：filter=$Filter 退出码=$($result.ExitCode)")
        exit $result.ExitCode
    }

    $combined = $result.StdOut
    if ($result.StdErr.Length -gt 0) {
        $combined = $combined + "`n" + $result.StdErr
    }
    $count = Get-ExecutedTestCount -Output $combined -Filter $Filter
    [Console]::Out.WriteLine("[mas-ci] 测试通过：filter=$Filter 执行数=$count")
    return $count
}

function Resolve-EffectiveFilters {
    param(
        [string[]] $Requested = @(),
        [switch] $Ignored
    )

    if ($null -ne $Requested -and $Requested.Count -gt 0) {
        $filters = [Collections.Generic.List[string]]::new()
        foreach ($item in $Requested) {
            if ([string]::IsNullOrWhiteSpace($item)) {
                throw '-Filter 不能为空。'
            }
            if ($item.IndexOfAny([char[]]@("`r", "`n", [char]0)) -ge 0) {
                throw '-Filter 包含非法字符。'
            }
            $filters.Add($item.Trim())
        }
        return $filters.ToArray()
    }
    if ($Ignored) {
        return @('mas::tests::')
    }
    return @($script:ExistingFilters)
}

if ($MyInvocation.InvocationName -ne '.') {
    try {
        $root = Resolve-RepositoryRoot
        if ([string]::IsNullOrWhiteSpace($Mode)) {
            throw '必须指定 -Mode Build 或 -Mode Test。'
        }

        if ($Mode -eq 'Build') {
            if ($Ignored) {
                throw 'Build 模式不接受 -Ignored。'
            }
            if ($null -ne $Filter -and $Filter.Count -gt 0) {
                throw 'Build 模式不接受 -Filter。'
            }
            $environmentFile = Get-GitHubEnvironmentFile
            $buildOutput = Invoke-CargoTestBuild -RepositoryRoot $root
            $executable = Get-CargoTestExecutable -BuildOutput $buildOutput -RepositoryRoot $root
            Write-GitHubEnvironmentValue -Path $environmentFile -Name 'MAS_TEST_EXE' -Value $executable
            $env:MAS_TEST_EXE = $executable
            [Console]::Out.WriteLine("[mas-ci] 已写入 GITHUB_ENV：MAS_TEST_EXE=$executable")
            exit 0
        }

        if ($Mode -eq 'Test') {
            $executableValue = $env:MAS_TEST_EXE
            if ([string]::IsNullOrWhiteSpace($executableValue)) {
                throw 'Test 模式需要 MAS_TEST_EXE；请先运行 -Mode Build。'
            }
            if ($executableValue.IndexOfAny([char[]]@("`r", "`n", [char]0)) -ge 0) {
                throw 'MAS_TEST_EXE 包含非法字符。'
            }
            if (-not [IO.Path]::IsPathFullyQualified($executableValue)) {
                throw "MAS_TEST_EXE 不是绝对路径：$executableValue"
            }
            $executable = [IO.Path]::GetFullPath($executableValue)
            if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) {
                throw "MAS_TEST_EXE 指向的文件不存在：$executable"
            }
            $workingDirectory = Join-Path $root 'winui3/agent-rs'
            if (-not (Test-Path -LiteralPath $workingDirectory -PathType Container)) {
                throw "测试工作目录不存在：$workingDirectory"
            }
            $filters = @(Resolve-EffectiveFilters -Requested $Filter -Ignored:$Ignored)
            foreach ($item in $filters) {
                [void](Invoke-CargoTestBinary -ExecutablePath $executable -Filter $item `
                    -WorkingDirectory $workingDirectory -Ignored:$Ignored)
            }
            exit 0
        }

        throw "不支持的 -Mode：$Mode"
    } catch {
        [Console]::Error.WriteLine("[mas-ci] 错误：$($_.Exception.Message)")
        exit 1
    }
}
