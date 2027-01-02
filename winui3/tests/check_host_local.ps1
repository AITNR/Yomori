# Legacy build suite for GitHub Actions only. The offline soak preparer never builds or launches binaries.
param([string]$ArchiveRoot = (Join-Path $env:LOCALAPPDATA 'Yomori-LocalChecks'))
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:GITHUB_RUN_ID -notmatch '^[1-9][0-9]*$') {
    throw '禁止本机编译。请在可信提交下运行 py -3.11 -B winui3/tests/prepare_host_soak.py --help 查看离线准备和复核方法。'
}
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:PYTHONUTF8 = '1'
$env:NO_PROXY = '127.0.0.1,localhost'
Push-Location (Join-Path $PSScriptRoot '../..')
try {
    $sha = git rev-parse HEAD
    $name = (Get-Date -Format 'yyyyMMdd-HHmmss-fff') + '-' + $sha.Substring(0,9)
    $out = (New-Item -ItemType Directory -Path (Join-Path $ArchiveRoot $name)).FullName
    Write-Output "Archive $out"
    $sha | Set-Content "$out/source.txt"
    git status --porcelain | Add-Content "$out/source.txt"
    git diff HEAD --binary --output="$out/working.patch"
    Copy-Item -LiteralPath $PSCommandPath,'winui3/tests/conditional_queue_wire_smoke.py','winui3/tests/check_backend.py','winui3/tests/backend_programs.py','winui3/tests/host_split_texture.cpp' -Destination $out
    $env:TEMP = $env:TMP = (New-Item -ItemType Directory -Path "$out/temp").FullName
    $env:http_proxy = $env:https_proxy = 'http://127.0.0.1:7897'
    # LocalPipe compares the full entry assembly version, including the Git revision.
    $version = dotnet msbuild winui3/src/Yomori.App/Yomori.App.csproj -nologo -p:Configuration=Release -p:RuntimeIdentifier=win-x64 -getProperty:Version
    if (!$version -or $version -is [array]) { throw 'Cannot resolve the local WinUI version.' }
    # npm ci replaces node_modules. Build an isolated copy with the same fixture-relative paths.
    $frontend = (New-Item -ItemType Directory -Path "$out/web/remote-client").FullName
    $fixtures = (New-Item -ItemType Directory -Path "$out/winui3/tests/fixtures").FullName
    Copy-Item -LiteralPath 'winui3/tests/fixtures/remote-web-overview.json' -Destination $fixtures
    foreach ($name in 'package.json','package-lock.json','tsconfig.json','vite.config.ts','index.html','src') {
        Copy-Item -LiteralPath "web/remote-client/$name" -Destination $frontend -Recurse
    }
    Push-Location $frontend
    try {
        npm.cmd ci --no-audit --no-fund *> "$out/web-restore.log"
        npm.cmd test *> "$out/web-tests.log"
        npm.cmd run build *> "$out/web-build.log"
    } finally { Pop-Location }
    foreach ($item in @(@('src/Yomori.Host','backend/server'), @('src/Yomori.Control','backend/client'),
                        @('src/Yomori.WebBridge','backend/webbridge'), @('src/Yomori.Web','backend/web'),
                        @('tests/HostWorker','worker'), @('tests/PackageRecoveryChecks','package'),
                        @('tests/HostSplitChecks','probe/host'), @('tests/HostSplitClient','probe/client'))) {
        $project, $folder = $item
        $properties = @(if ($folder.StartsWith('backend/')) { "-p:Version=$version" })
        dotnet publish "winui3/$project" -c Release @properties --no-self-contained -o "$out/$folder" *> "$out/$(Split-Path $project -Leaf).log"
        Write-Output "Built $project"
    }
    py -3.11 -B winui3/tools/stage_remote_web.py "$frontend/dist" "$out/backend/web/wwwroot"
    dotnet build winui3/src/Yomori.App/Yomori.App.csproj -c Release -r win-x64 -p:PlatformTarget=x64 -p:Version=$version *> "$out/winui.log"
    Copy-Item -LiteralPath 'winui3/src/Yomori.App/bin/Release/net8.0-windows10.0.19041.0/win-x64' -Destination "$out/ui" -Recurse
    $entryPoints = Get-Item -LiteralPath "$out/ui/Yomori.exe", "$out/ui/Yomori.dll", "$out/ui/Yomori.Core.dll",
        "$out/ui/Yomori.Client.dll", "$out/ui/Yomori.Contracts.dll", "$out/ui/Yomori.Transport.dll", "$out/ui/Yomori.Shared.Windows.dll",
        "$out/ui/Yomori.Lan.dll", "$out/backend/server/Yomori.Host.dll",
        "$out/backend/client/Yomori.Control.dll", "$out/backend/webbridge/Yomori.WebBridge.dll", "$out/backend/web/Yomori.Web.dll"
    $versions = @($entryPoints.VersionInfo.ProductVersion | Sort-Object -Unique)
    if ($versions.Count -ne 1 -or !$versions[0].EndsWith("+$sha")) {
        throw "Unpaired workspace builds: $versions"
    }
    foreach ($folder in 'server','client','webbridge','web') {
        if (Test-Path -LiteralPath "$out/ui/$folder") { throw "Unexpected pre-existing $folder in WinUI output" }
        Copy-Item -Recurse -LiteralPath "$out/backend/$folder" -Destination "$out/ui/$folder"
    }
    Write-Output "Paired workspace $versions"
    cargo build --locked --manifest-path winui3/agent-rs/Cargo.toml --target-dir "$out/rust" *> "$out/cargo.log"
    cargo test --locked --manifest-path winui3/agent-rs/Cargo.toml --target-dir "$out/rust" --lib -- session::tests proto::tests task::tests stall::tests proc::stall_job::tests *> "$out/agent-unit.log"
    cargo test --locked --manifest-path winui3/agent-rs/Cargo.toml --target-dir "$out/rust" --test golden *> "$out/agent-golden.log"
    $agent = "$out/rust/debug/yomori-agent.exe"
    & "$out/package/PackageRecoveryChecks.exe" --local-fixture | Tee-Object -FilePath "$out/packages.log"
    py -3.11 -B "$out/conditional_queue_wire_smoke.py" $agent "$out/agent-wire.json"
    py -3.11 -B "$out/conditional_queue_wire_smoke.py" $agent "$out/agent-process.json" --worker "$out/worker/HostWorker.exe"
    py -3.11 -B "$out/conditional_queue_wire_smoke.py" $agent "$out/agent-replay.json" --worker "$out/worker/HostWorker.exe" --replay
    py -3.11 -B "$out/conditional_queue_wire_smoke.py" $agent "$out/agent-stall.json" --stall
    py -3.11 -B "$out/check_backend.py" --local-replay $out | Tee-Object -FilePath "$out/backend-fixture.log"
    $locator = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
    $vs = & $locator -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    & (Join-Path $vs 'Common7/Tools/Launch-VsDevShell.ps1') -Arch amd64 -HostArch amd64 -SkipAutomaticLocation | Out-Null
    & cl.exe /nologo /std:c++17 /EHsc /W4 /O2 /MT /LD "/Fo$out/temp/texture.obj" "/Fe$out/probe/host/HostSplitTexture.dll" "$out/host_split_texture.cpp" /link "/IMPLIB:$out/temp/texture.lib" dxgi.lib d3d11.lib
    Copy-Item -LiteralPath "$out/probe/host/HostSplitTexture.dll" -Destination "$out/probe/client/HostSplitTexture.dll"
    & "$out/probe/host/HostSplitChecks.exe" > "$out/probe.log"
    Get-Content "$out/probe.log" -Tail 2
    Get-FileHash -Algorithm SHA256 -LiteralPath $agent,"$out/ui/Yomori.dll","$out/backend/server/Yomori.Host.dll","$out/backend/client/Yomori.Control.dll" | Export-Csv "$out/hashes.csv" -NoTypeInformation
    # Open ui/Yomori.exe directly. The default workspace is bound to this directory.
    $site = @(Get-ChildItem -LiteralPath "$out/ui/web/wwwroot" -Recurse -File).FullName
    $images = "$out/ui/Yomori.exe", "$out/ui/Yomori.dll", "$out/ui/Yomori.Core.dll",
        "$out/ui/Yomori.Client.dll", "$out/ui/Yomori.Contracts.dll", "$out/ui/Yomori.Transport.dll", "$out/ui/Yomori.Shared.Windows.dll",
        "$out/ui/Yomori.Lan.dll", "$out/ui/QRCoder.dll",
        "$out/ui/server/Yomori.Host.exe", "$out/ui/server/Yomori.Host.dll",
        "$out/ui/client/Yomori.Control.exe", "$out/ui/client/Yomori.Control.dll",
        "$out/ui/webbridge/Yomori.WebBridge.exe", "$out/ui/webbridge/Yomori.WebBridge.dll",
        "$out/ui/web/Yomori.Web.exe", "$out/ui/web/Yomori.Web.dll"
    Get-FileHash -Algorithm SHA256 -LiteralPath ($images + $site) |
        Export-Csv "$out/workspace-hashes.csv" -NoTypeInformation
    Write-Output "PASS $out"
} finally { Pop-Location }
