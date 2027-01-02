# The hosted runner can be an administrator without a linked UAC token.
# Run the whole fixture (including Host and Bridge) under one standard identity.
param([Parameter(Mandatory)][string]$Image, [switch]$Browser)
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or $env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'Web fixture accounts are restricted to GitHub-hosted Windows runners.'
}
$root = (Get-Item -LiteralPath $env:RUNNER_TEMP).FullName.TrimEnd('\') + '\'
$exe = Get-Item -LiteralPath $Image
if (!$exe.FullName.StartsWith($root, [StringComparison]::OrdinalIgnoreCase) -or
    $exe.Name -notin 'WebObservationPipeChecks.exe','WebInputEndToEndChecks.exe','WebIdentityChecks.exe') {
    throw 'Expected a staged Web test executable under RUNNER_TEMP.'
}

function Grant-FixtureAccess([string]$Path, [string]$Rights) {
    & icacls.exe $Path /grant "*$($account.SID.Value):$Rights" /Q | Out-Null
    if ($LASTEXITCODE) { throw 'Could not grant fixture access.' }
}

$name = 'webtest' + [guid]::NewGuid().ToString('N').Substring(0, 12)
$password = ConvertTo-SecureString -AsPlainText -Force -String (
    'T9!a' + [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)))
$account = $null
try {
    $account = New-LocalUser -Name $name -Password $password
    $users = Get-LocalGroup -SID 'S-1-5-32-545'
    if ($account.SID -notin (Get-LocalGroupMember -Group $users).SID) {
        Add-LocalGroupMember -Group $users -Member $account
    }
    Grant-FixtureAccess $exe.DirectoryName '(OI)(CI)RX'
    $scratch = (New-Item -ItemType Directory -Path (Join-Path $root $name)).FullName
    Grant-FixtureAccess $scratch '(OI)(CI)M'

    $start = [Diagnostics.ProcessStartInfo]::new($exe.FullName)
    $start.UseShellExecute = $false
    $start.UserName = $name
    $start.Domain = '.'
    $start.Password = $password
    $start.LoadUserProfile = $true
    $start.WorkingDirectory = $exe.DirectoryName
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $start.RedirectStandardOutput = $start.RedirectStandardError = $true
    # Do not inherit runner credentials, workflow command files or the admin profile.
    $start.Environment.Clear()
    foreach ($key in 'SystemRoot','SystemDrive','windir','ComSpec','ProgramData','ProgramFiles','ProgramFiles(x86)','DOTNET_ROOT') {
        $value = [Environment]::GetEnvironmentVariable($key)
        if ($value) { $start.Environment[$key] = $value }
    }
    $start.Environment['PATH'] = "$env:SystemRoot\System32;$env:SystemRoot;$env:DOTNET_ROOT"
    foreach ($key in 'TEMP','TMP','USERPROFILE','APPDATA','LOCALAPPDATA') { $start.Environment[$key] = $scratch }
    if ($Browser) {
        $start.Environment['YOMORI_WEB_TEST_PYTHON'] = (Get-Item -LiteralPath $env:YOMORI_WEB_TEST_PYTHON).FullName
        $browsers = (Get-Item -LiteralPath (Join-Path $root 'web-check-chromium')).FullName
        Grant-FixtureAccess $browsers '(OI)(CI)RX'
        $start.Environment['PLAYWRIGHT_BROWSERS_PATH'] = $browsers
        foreach ($scenario in 'clean','unknown') {
            $log = Join-Path $exe.DirectoryName "input fixture/web/$scenario.log"
            New-Item -ItemType File -Path $log | Out-Null
            Grant-FixtureAccess $log 'W'
        }
    }

    Write-Output "Running $($exe.Name) as a temporary standard user"
    $process = [Diagnostics.Process]::Start($start)
    try {
        $process.StandardInput.Close()
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(150000)) {
            $process.Kill($true)
            throw 'Web fixture timeout.'
        }
        foreach ($stream in $stdout, $stderr) {
            $stream.GetAwaiter().GetResult() -split '\r?\n' | Where-Object { $_ }
        }
        if ($process.ExitCode -ne 0) { throw "$($exe.Name) failed ($($process.ExitCode))." }
    } finally { $process.Dispose() }
} finally {
    $password.Dispose()
    if ($account) { Remove-LocalUser -SID $account.SID }
}
