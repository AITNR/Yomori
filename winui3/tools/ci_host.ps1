# WinUI build and self-contained publish deliberately produce different layouts.
$ErrorActionPreference = 'Stop'
if (!$env:YOMORI_BUILD_VERSION -or $env:YOMORI_SELF_CONTAINED -notin 'true', 'false') {
    throw '缺少主控构建版本或发布模式'
}
$outDir = (Join-Path $env:GITHUB_WORKSPACE 'ci-build').Replace('\', '/') + '/'
dotnet build winui3/src/Yomori.App/Yomori.App.csproj `
    -c Release -p:Platform=x64 -p:Version=$env:YOMORI_BUILD_VERSION -p:OutDir=$outDir
if ($LASTEXITCODE -ne 0) { throw '主控构建失败' }

# The watchdog must remain a separate executable without an administrator manifest.
dotnet build winui3/src/Yomori.Watchdog/Yomori.Watchdog.csproj `
    -c Release -p:Platform=x64 -p:Version=$env:YOMORI_BUILD_VERSION -p:OutDir=$outDir
if ($LASTEXITCODE -ne 0) { throw '外置看门狗构建失败' }
& (Join-Path $outDir 'Yomori.Watchdog.exe') --dump-self-test
if ($LASTEXITCODE -ne 0) { throw '小型转储现场自测失败' }

if ($env:YOMORI_SELF_CONTAINED -eq 'true') {
    $pub = Join-Path $env:GITHUB_WORKSPACE 'ci-publish'
    dotnet publish winui3/src/Yomori.App/Yomori.App.csproj `
        -c Release -p:Platform=x64 -p:Version=$env:YOMORI_BUILD_VERSION `
        -r win-x64 --self-contained true -o $pub
    if ($LASTEXITCODE -ne 0) { throw '主控自包含发布失败' }
}
