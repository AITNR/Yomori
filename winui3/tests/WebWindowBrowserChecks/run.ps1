# Run from a fresh pwsh process. Only cached packages and the local toolchain are used.
param([string]$CMake = 'cmake.exe')
$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
$env:MSBUILDDISABLENODEREUSE = '1'
$env:GOTELEMETRY = 'off'
$env:GOTOOLCHAIN = 'local'
$env:GOPROXY = 'off'
$env:GOSUMDB = 'off'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$stamp = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
$archive = (New-Item -ItemType Directory (Join-Path $root "winui3/tests/build/window-browser-$stamp")).FullName
Write-Host $archive
$artifacts = Join-Path $archive 'artifacts'
$empty = (New-Item -ItemType Directory (Join-Path $archive 'offline')).FullName
$native = Join-Path $archive 'native'
$bin = Join-Path $artifacts 'bin/WebWindowBrowserChecks/release'
function Get-SourceHashes {
    $folders = @('src/Yomori.Contracts', 'src/Yomori.Transport', 'src/Yomori.WebCapture',
        'src/Yomori.WebCapture.Windows', 'src/Yomori.WebMedia', 'src/Yomori.SkydiveNative',
        'tests/WebWindowBrowserChecks', 'tests/WebCaptureChecks/HarmlessCaptureWindow.cs',
        'src/Yomori.Web/StaticSite.cs', '../web/remote-client/src/observation',
        '../web/remote-client/package.json', '../web/remote-client/package-lock.json')
    foreach ($folder in $folders) {
        Get-ChildItem (Join-Path $root "winui3/$folder") -File -Recurse |
            Where-Object { $_.FullName -notmatch '[\\/](bin|obj|__pycache__)[\\/]' -and
                $_.Name -notmatch '(_test\.go|\.test\.ts|\.md)$' } |
            Sort-Object FullName | ForEach-Object {
                (Get-FileHash -LiteralPath $_.FullName).Hash + ' ' + [IO.Path]::GetRelativePath($root, $_.FullName)
            }
    }
}
# Pin the sources even when other tasks are editing the shared checkout. The JavaScript
# dependencies stay in the already installed node_modules tree (Vite alias in the fixture).
$snapshot = Join-Path $archive 'snapshot'
$before = Get-SourceHashes
foreach ($entry in $before) {
    $file = $entry.Substring(65)
    $target = Join-Path $snapshot $file
    New-Item -ItemType Directory -Force (Split-Path $target) | Out-Null
    Copy-Item -LiteralPath (Join-Path $root $file) -Destination $target
    if ((Get-FileHash -LiteralPath $target).Hash -ne $entry.Substring(0, 64)) { throw 'Input changed during snapshot' }
}
$before | Set-Content (Join-Path $archive 'sources.txt')
$test = Join-Path $snapshot 'winui3/tests/WebWindowBrowserChecks'
& $CMake -S (Join-Path $snapshot 'winui3/src/Yomori.SkydiveNative') -B $native -G 'Visual Studio 17 2022' -A x64 *> (Join-Path $archive 'configure.log')
if ($LASTEXITCODE) { throw 'Native configuration failed' }
& $CMake --build $native --config Release *> (Join-Path $archive 'native.log')
if ($LASTEXITCODE) { throw 'Native build failed' }
dotnet build $test -c Release --artifacts-path $artifacts -p:NuGetAudit=false -p:UseSharedCompilation=false "-p:RestoreSources=$empty" -m:2 --verbosity quiet *> (Join-Path $archive 'build.log')
if ($LASTEXITCODE) { throw 'Managed or Go build failed' }
$dll = Join-Path $native 'Release/YomoriSkydive.dll'
$hash = (Get-FileHash -LiteralPath $dll).Hash
Copy-Item -LiteralPath $dll -Destination $bin
Get-ChildItem $bin -File | Get-FileHash | Export-Csv -NoTypeInformation (Join-Path $archive 'binaries.csv')
py -3.13 -B (Join-Path $test 'check_browser.py') (Join-Path $bin 'WebWindowBrowserChecks.exe') $hash --client (Join-Path $root 'web/remote-client') | Tee-Object -FilePath (Join-Path $archive 'results.log')
exit $LASTEXITCODE
