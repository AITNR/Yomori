# Run with PowerShell 7. Isolated builds and fixtures only. No installation or real desktop input.
param([string]$ArchiveRoot = (Join-Path $env:LOCALAPPDATA 'Yomori-LocalChecks'))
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
    Copy-Item -LiteralPath $PSCommandPath,'winui3/tests/conditional_queue_wire_smoke.py','winui3/tests/check_backend.py','winui3/tests/host_split_texture.cpp' -Destination $out
    $env:TEMP = $env:TMP = (New-Item -ItemType Directory -Path "$out/temp").FullName
    $env:http_proxy = $env:https_proxy = 'http://127.0.0.1:7897'
    foreach ($item in @(@('src/Yomori.Host','backend/server'), @('src/Yomori.Control','backend/client'),
                        @('tests/HostWorker','worker'), @('tests/PackageRecoveryChecks','package'),
                        @('tests/HostSplitChecks','probe/host'), @('tests/HostSplitClient','probe/client'))) {
        $project, $folder = $item
        dotnet publish "winui3/$project" -c Release --no-self-contained -o "$out/$folder" *> "$out/$(Split-Path $project -Leaf).log"
        Write-Output "Built $project"
    }
    dotnet build winui3/src/Yomori.App/Yomori.App.csproj -c Release -r win-x64 -p:PlatformTarget=x64 *> "$out/winui.log"
    Copy-Item -LiteralPath 'winui3/src/Yomori.App/bin/Release/net8.0-windows10.0.19041.0/win-x64' -Destination "$out/ui" -Recurse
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
    Write-Output "PASS $out"
} finally { Pop-Location }
