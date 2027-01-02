# Run in a fresh PowerShell 7 process, with the existing Vue and Playwright dependencies.
param([string]$BuildRoot, [switch]$WithInput)
$null = $PSBoundParameters.Remove('WithInput')
$ErrorActionPreference = 'Stop'
& "$PSScriptRoot/../Invoke-WebBrowserCheck.ps1" @PSBoundParameters -Name WebPairedBrowserChecks -Run {
    param($archive)
    $root = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
    $dist = Join-Path $archive 'bin/WebPairedBrowserChecks/release/paired/web/wwwroot'
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:GOTELEMETRY = 'off'
    if ($env:GITHUB_ACTIONS -ne 'true') {
        $env:http_proxy = $env:https_proxy = 'http://127.0.0.1:7897'
    }
    $env:YomoriWebObservationVerified = 'false'
    $env:YomoriWebInputVerified = 'false'
    $project = Join-Path $PSScriptRoot 'WebPairedBrowserChecks.csproj'
    dotnet build $project -c Release "-p:PairedInput=$($WithInput.IsPresent)" --artifacts-path $archive -p:YomoriBuildWebMedia=true -p:NuGetAudit=false -p:UseSharedCompilation=false --disable-build-servers *> (Join-Path $archive 'build.log')
    if ($LASTEXITCODE -ne 0) { throw 'Build failed. See build.log in this archive.' }
    Push-Location (Join-Path $root 'web/remote-client')
    try {
        npm.cmd run build -- --outDir $dist *> (Join-Path $archive 'vue.log')
        if ($LASTEXITCODE -ne 0) { throw 'Vue build failed. See vue.log in this archive.' }
    } finally { Pop-Location }
    $extra = @()
    if ($WithInput) { $extra += '--with-input' }
    py -3.13 -X utf8 -B (Join-Path $PSScriptRoot 'check_browser.py') $archive @extra
    if ($LASTEXITCODE -ne 0) { throw 'Paired browser checks failed.' }
}
