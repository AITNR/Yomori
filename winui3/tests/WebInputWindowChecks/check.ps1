# Run in a fresh pwsh process. Keep the SDK, NuGet and all generated files out of the checkout.
param([Parameter(Mandatory)][string]$BuildRoot)
$ErrorActionPreference = 'Stop'
$parent = Get-Item -LiteralPath $BuildRoot
if (-not $parent.PSIsContainer -or $parent.FullName -notmatch '^[A-Za-z]:[\\/]') {
    throw 'A local build directory is required.'
}
$run = New-Item -ItemType Directory -Path (Join-Path $parent.FullName ("WebInputWindowChecks-" + [guid]::NewGuid().ToString('N')))
Write-Output "Build directory $($run.FullName)"
Set-Location -LiteralPath $run.FullName
foreach ($dir in 'source','tmp','home','cli','roaming','local','packages','cache','plugins','scratch') {
    New-Item -ItemType Directory -Path $dir | Out-Null
}
foreach ($name in 'WebInputWindowChecks.csproj','Program.cs','CheckWindow.cs','InputRecord.cs','SelfTest.cs') {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $name) -Destination source
}
Set-Content -LiteralPath NuGet.Config -Encoding utf8NoBOM -Value '<configuration><packageSources><clear /></packageSources></configuration>'
$env:TEMP = $env:TMP = Join-Path $run.FullName tmp
$env:USERPROFILE = Join-Path $run.FullName home
$env:APPDATA = Join-Path $run.FullName roaming
$env:LOCALAPPDATA = Join-Path $run.FullName local
$env:DOTNET_CLI_HOME = Join-Path $run.FullName cli
$env:NUGET_PACKAGES = Join-Path $run.FullName packages
$env:NUGET_HTTP_CACHE_PATH = Join-Path $run.FullName cache
$env:NUGET_PLUGINS_CACHE_PATH = Join-Path $run.FullName plugins
$env:NUGET_SCRATCH = Join-Path $run.FullName scratch
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
$env:DOTNET_NOLOGO = '1'
$env:MSBuildEnableWorkloadResolver = 'false'
$env:MSBUILDDISABLENODEREUSE = '1'

dotnet build source/WebInputWindowChecks.csproj -c Release --artifacts-path out --disable-build-servers `
    --configfile NuGet.Config -p:NuGetAudit=false -p:UseSharedCompilation=false -warnaserror
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$exe = Join-Path $run.FullName 'out/bin/WebInputWindowChecks/release/WebInputWindowChecks.exe'
& $exe --self-test
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Write-Output "Checked $exe"
