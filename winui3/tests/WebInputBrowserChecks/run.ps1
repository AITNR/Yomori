# Run in a fresh PowerShell 7 process. Use installed dependencies only.
param([string]$BuildRoot)
$ErrorActionPreference = 'Stop'
& "$PSScriptRoot/../Invoke-WebBrowserCheck.ps1" @PSBoundParameters -Name WebInputBrowserChecks -Run {
    param($archive)
    if ($env:GITHUB_ACTIONS -ne 'true') {
        $env:http_proxy = $env:https_proxy = 'http://127.0.0.1:7897'
    }
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_NOLOGO = '1'
    $env:YomoriBuildWebMedia = $env:YomoriWebObservationVerified = $env:YomoriWebInputVerified = 'false'
    $project = Join-Path $PSScriptRoot 'WebInputBrowserChecks.csproj'
    dotnet build $project -c Release --artifacts-path $archive --disable-build-servers -p:UseSharedCompilation=false -p:NuGetAudit=false *> (Join-Path $archive 'build.log')
    if ($LASTEXITCODE -ne 0) { throw 'Build failed. See build.log.' }
    $bin = Join-Path $archive 'bin/WebInputBrowserChecks/release'
    $web = Join-Path $bin 'input fixture/web'
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'check_browser.py') -Destination $web
    node (Join-Path $PSScriptRoot 'bundle.mjs') $web *> (Join-Path $archive 'vue.log')
    if ($LASTEXITCODE -ne 0) { throw 'Vue bundle failed. See vue.log.' }
    $log = Join-Path $archive 'test.log'
    $image = Join-Path $bin 'WebInputEndToEndChecks.exe'
    try {
        if ($env:GITHUB_ACTIONS -eq 'true') {
            & "$PSScriptRoot/../../../.github/actions/remote-web-checks/Invoke-WebFixture.ps1" -Image $image -Browser |
                Tee-Object -FilePath $log
        } else {
            & $image 2>&1 | Tee-Object -FilePath $log
            if ($LASTEXITCODE) { throw 'Browser checks failed. See test.log.' }
        }
    } finally {
        foreach ($scenario in 'clean', 'unknown') {
            $details = Join-Path $web "$scenario.log"
            if (Test-Path -LiteralPath $details) { Get-Content -LiteralPath $details | Tee-Object -FilePath $log -Append }
        }
    }
}
