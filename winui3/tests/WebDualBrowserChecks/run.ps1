# Run in a fresh pwsh process. Requires the remote-client dependencies and Playwright Chromium.
param([string]$BuildRoot)
$ErrorActionPreference = 'Stop'
& "$PSScriptRoot/../Invoke-WebBrowserCheck.ps1" @PSBoundParameters -Name WebDualBrowserChecks -Run {
    param($archive)
    $root = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    if ($env:GITHUB_ACTIONS -ne 'true') {
        $env:http_proxy = $env:https_proxy = 'http://127.0.0.1:7897'
    }
    $env:YomoriBuildWebMedia = $env:YomoriWebObservationVerified = $env:YomoriWebInputVerified = 'false'
    $env:YOMORI_WEB_DIST = "$archive/web/remote-client/dist"
    $env:npm_config_cache = "$archive/npm"

    # Preserve relative imports and keep Vite's config loader and caches in the archive.
    $frontend = (New-Item -ItemType Directory -Path "$archive/web/remote-client").FullName
    $fixtures = (New-Item -ItemType Directory -Path "$archive/winui3/tests/fixtures").FullName
    Copy-Item -LiteralPath "$root/winui3/tests/fixtures/remote-web-overview.json" -Destination $fixtures
    foreach ($item in 'src','index.html','package.json','package-lock.json','tsconfig.json','vite.config.ts','node_modules') {
        Copy-Item -LiteralPath "$root/web/remote-client/$item" -Destination $frontend -Recurse
    }
    Push-Location $frontend
    try {
        npm.cmd run build *> "$archive/vue.log"
        if ($LASTEXITCODE -ne 0) { throw 'Vue build failed. See vue.log.' }
    } finally { Pop-Location }

    dotnet build "$PSScriptRoot/WebDualBrowserChecks.csproj" -c Release --artifacts-path "$archive/artifacts" `
        -o "$archive/app" --disable-build-servers -p:NuGetAudit=false -p:UseSharedCompilation=false *> "$archive/build.log"
    if ($LASTEXITCODE -ne 0) { throw 'TestServer build failed. See build.log.' }
    py -3.13 -X utf8 -B "$PSScriptRoot/check_browser.py" "$archive/app/WebApiChecks.dll" |
        Tee-Object -FilePath "$archive/results.log"
    if ($LASTEXITCODE -ne 0) { throw 'Dual browser checks failed.' }
}
